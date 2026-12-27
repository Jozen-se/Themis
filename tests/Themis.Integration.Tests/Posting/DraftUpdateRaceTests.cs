using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;
using static Themis.Integration.Tests.MasterData.LifecycleTestData;

namespace Themis.Integration.Tests.Posting;

/// <summary>
/// UPDATE of a Draft that adds a line, against the deactivation of that line's item or warehouse (RR-149; P7-5, P10-3, P10-13), for the
/// two documents with stock lines. CREATE is raced in the tests of each document. The tests assert what is promised: a Draft that names
/// an Inactive item or warehouse cannot be posted. Today both commands answer 200 in either order: the open_documents guard of the
/// deactivation does not see a line that is not committed, and UPDATE, unlike CREATE, holds nothing on the company row that the
/// deactivation waits for. No assertion depends on that, so a guard that closes the gap needs no change here.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class DraftUpdateRaceTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;
    private StatusChangeTestData _data = null!;

    public DraftUpdateRaceTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _db.TruncateAsync(Ct);
        _host = await PipelineTestHost.StartAsync(_db);
        _data = new StatusChangeTestData(_db, _host, Ct);
    }

    public async ValueTask DisposeAsync()
    {
        _host.ItemCompanyLifecycleSeam.AfterLocks = null;
        _host.OrganisationLifecycleSeam.AfterLocks = null;
        await _host.DisposeAsync();
        await _db.TruncateAsync(CancellationToken.None);
    }

    [Theory]
    [InlineData("INVENTORY_ADJUSTMENT", "item", true)]
    [InlineData("INVENTORY_ADJUSTMENT", "item", false)]
    [InlineData("INVENTORY_ADJUSTMENT", "warehouse", true)]
    [InlineData("INVENTORY_ADJUSTMENT", "warehouse", false)]
    [InlineData("STOCK_STATUS_CHANGE", "item", true)]
    [InlineData("STOCK_STATUS_CHANGE", "item", false)]
    [InlineData("STOCK_STATUS_CHANGE", "warehouse", true)]
    [InlineData("STOCK_STATUS_CHANGE", "warehouse", false)]
    public async Task RR_149_P7_5_P10_13_R_DOC_01_an_UPDATE_that_adds_a_line_against_the_deactivation_of_its_item_or_warehouse_never_leads_to_a_posting(string type, string what, bool updateFirst)
    {
        Guid warehouse = await _data.MasterData.WarehouseAsync("W2");
        (Guid kept, _) = await _data.StockedItemAsync("UPDATE-KEPT");
        (Guid added, Guid row) = await _data.MasterData.ItemAsync("UPDATE-ADDED");
        bool adjustment = type == "INVENTORY_ADJUSTMENT";
        string route = adjustment ? Adjustments : StatusChangeTestData.Changes;
        object first = adjustment ? ReversalTestData.Line(1, kept, "1") : StatusChangeTestData.Move(1, kept, "1");
        object second = adjustment ? ReversalTestData.Line(2, added, "4", "2.00", warehouse) : StatusChangeTestData.Move(2, added, "4", warehouse: warehouse);
        Guid id = adjustment ? await _data.Adjustments.DraftAsync("update", [first]) : await _data.DraftAsync("update", first);
        Task<CommandReply> Update() => _host.PostAsync($"{route}/{id}/update", new { documentDate = June, reasonCode = adjustment ? "CountDifference" : "QualityHold", warehouseId = DefaultWarehouse, postingDate = June, lines = new[] { first, second } }, "race-update", ifMatch: "\"1\"", subject: TestUsers.ClerkSubject, cancellationToken: Ct);
        Task<CommandReply> Deactivate() => what == "item" ? _data.MasterData.ItemCompanyAsync(row, "deactivate", 1, "race-deactivate") : _data.MasterData.WarehouseCommandAsync(warehouse, "deactivate", 1, "race-deactivate");

        Task<CommandReply> updating;
        Task<CommandReply> deactivating;
        if (updateFirst)
        {
            // UPDATE has no seam: it has read its line's item and warehouse and is held at the line's insert by a table lock that readers pass.
            await using HeldStatus held = await HoldAsync(_db, "LOCK TABLE kernel.document_line IN EXCLUSIVE MODE", Ct);
            updating = Update();
            await _host.WaitForLockWaiterAsync(Ct);
            deactivating = Deactivate();
            await WaitsOrEndsAsync(deactivating, waiting: 2);
            await held.CommitAsync(Ct);
        }
        else
        {
            Gate gate = new();
            _host.ItemCompanyLifecycleSeam.AfterLocks = (_, _, ct) => gate.HoldAsync(ct);
            _host.OrganisationLifecycleSeam.AfterLocks = (_, _, _, ct) => gate.HoldAsync(ct);
            deactivating = Deactivate();
            await gate.Paused.WaitAsync(Wait, Ct);
            updating = Update();
            await WaitsOrEndsAsync(updating, waiting: 1);
            gate.Release();
        }

        CommandReply updated = await updating.WaitAsync(Wait, Ct);
        CommandReply deactivated = await deactivating.WaitAsync(Wait, Ct);
        Assert.True(updated.Status is 200 or 422, updated.Body);
        Assert.True(deactivated.Status is 200 or 422, deactivated.Body);
        Assert.False(updated.Status == 422 && deactivated.Status == 422, "Each of the two refused because of the other.");

        // The promise: a Draft that names an Inactive item or warehouse cannot be posted, whichever command came first.
        if (deactivated.Status == 200 && updated.Status == 200)
        {
            CommandReply posted = await _host.PostAsync($"{route}/{id}/post", null, "race-post", ifMatch: "\"2\"", subject: TestUsers.ClerkSubject, cancellationToken: Ct);
            Assert.Equal((422, "R-DOC-01", what == "item" ? "item_not_active" : "warehouse_not_active"), (posted.Status, posted.RuleId, posted.Code));
            Assert.Equal("2", posted.Json!["errors"]![0]!["details"]!["lineNumber"]!.GetValue<string>());
        }

        Assert.Equal("Draft|f", await _host.ScalarAsync("SELECT concat_ws('|', status, document_number IS NOT NULL) FROM kernel.document WHERE id = @id", Ct, ("id", id)));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.inventory_entry WHERE item_id = @item", Ct, ("item", added)));
        await _data.AssertInvariantsAsync();
        Assert.Equal(0L, _host.Retries);
    }

    /// <summary>Until <paramref name="waiting"/> backends wait on a lock, or the command has ended without waiting.</summary>
    private async Task WaitsOrEndsAsync(Task<CommandReply> command, long waiting)
    {
        for (int attempt = 0; attempt < 600; attempt++)
        {
            if (command.IsCompleted || (long)(await _host.ScalarAsync("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'", Ct))! >= waiting)
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(25), Ct);
        }

        Assert.Fail("The second command neither waited on a lock nor ended within 15 seconds.");
    }
}
