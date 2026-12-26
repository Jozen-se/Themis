using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Themis.Integration.Tests.MasterData;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Persistence.UnitOfWork;
using Themis.Kernel.Pipeline.Dispatch;
using Themis.Kernel.Pipeline.Http;
using Themis.Kernel.Primitives;
using static Themis.Integration.Tests.Posting.ReversalTestData;
using static Themis.Integration.Tests.Posting.StatusChangeTestData;

namespace Themis.Integration.Tests.Posting;

/// <summary>
/// Lots on the lines, entries and balances of INVENTORY_ADJUSTMENT and STOCK_STATUS_CHANGE (milestone 2 step 12; P12-7 to P12-10, D-76):
/// what a draft and POST refuse, stock kept per lot (R-INV-03), the lot of both reversals, the cost that stays per item (R-INV-05) and
/// the step 12 part of SC-08: a lot is blocked, seen in the reporting view, adjusted and released.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class LotPostingTests : IAsyncLifetime
{
    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;
    private StatusChangeTestData _data = null!;
    private LotTestData _lots = null!;

    public LotPostingTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ReversalTestData Adjustments => _data.Adjustments;

    public async ValueTask InitializeAsync()
    {
        await _db.TruncateAsync(Ct);
        _host = await PipelineTestHost.StartAsync(_db);
        _data = new StatusChangeTestData(_db, _host, Ct);
        _lots = new LotTestData(_host, Ct);
    }

    public async ValueTask DisposeAsync()
    {
        _host.PostingLockSeam.BeforeCompanyLock = null;
        await _host.DisposeAsync();
        await _db.TruncateAsync(CancellationToken.None);
    }

    // ---- drafts (P12-7) ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task P12_7_D_76_a_draft_of_either_type_stores_returns_audits_and_changes_the_lot_of_a_line_and_may_leave_it_out()
    {
        (Guid item, Guid first, Guid second) = await ItemWithTwoLotsAsync("DRAFT");

        Guid adjustment = await Adjustments.DraftAsync("d-adjustment", [Line(1, item, "5", "1.00", lot: first), Line(2, item, "5", "1.00")]);
        Guid change = await _data.DraftAsync("d-change", Move(1, item, "5", lot: first), Move(2, item, "5"));
        foreach ((Guid id, string route, object[] lines) in new[]
                 {
                     (adjustment, LifecycleTestData.Adjustments, new[] { Line(1, item, "5", "1.00", lot: second), Line(2, item, "5", "1.00", lot: first) }),
                     (change, Changes, [Move(1, item, "5", lot: second), Move(2, item, "5", lot: first)]),
                 })
        {
            string read = route.Replace("/kernel/", $"/kernel/companies/{LifecycleTestData.Se01}/", StringComparison.Ordinal) + $"/{id}";
            Assert.Equal([first, null], LotsOf(await _host.GetAsync(read, cancellationToken: Ct)));

            CommandReply updated = await _host.PostAsync($"{route}/{id}/update", new { documentDate = LifecycleTestData.June, warehouseId = LifecycleTestData.DefaultWarehouse, postingDate = LifecycleTestData.June, lines }, $"d-update-{id}", ifMatch: "\"1\"", cancellationToken: Ct);
            Assert.True(updated.Status == 200, updated.Body);
            Assert.Equal([second, first], LotsOf(updated));
            Assert.Equal([second, first], LotsOf(await _host.GetAsync(read, cancellationToken: Ct)));
            Guid line = updated.Json!["lines"]![0]!["id"]!.GetValue<Guid>();
            Assert.Equal($"{first}|{second}", await _host.ScalarAsync("SELECT (changes->'lotId'->>'before') || '|' || (changes->'lotId'->>'after') FROM kernel.audit_event WHERE entity_id = @id AND command_name LIKE '%.UPDATE'", Ct, ("id", line)));
        }
    }

    [Fact]
    public async Task P12_7_D_76_a_draft_of_either_type_that_names_an_unknown_lot_or_a_lot_of_another_item_is_400_on_CREATE_and_UPDATE()
    {
        (Guid item, Guid lot, _) = await ItemWithTwoLotsAsync("OWN");
        (_, Guid foreign, _) = await ItemWithTwoLotsAsync("FOREIGN");
        Guid plain = await _lots.ItemAsync("PLAIN", lotTracking: "None");
        Guid adjustment = await Adjustments.DraftAsync("u-adjustment", [Line(1, item, "5", "1.00", lot: lot)]);
        Guid change = await _data.DraftAsync("u-change", Move(1, item, "5", lot: lot));

        int number = 0;
        foreach ((Guid lineItem, Guid named, string code) in new[] { (item, Guid.NewGuid(), "line_lot_unknown"), (item, foreign, "line_lot_other_item"), (plain, lot, "line_lot_other_item") })
        {
            object adjustmentBody = new { companyId = LifecycleTestData.Se01, documentDate = LifecycleTestData.June, warehouseId = LifecycleTestData.DefaultWarehouse, lines = new[] { Line(7, lineItem, "5", "1.00", lot: named) } };
            object changeBody = new { companyId = LifecycleTestData.Se01, documentDate = LifecycleTestData.June, warehouseId = LifecycleTestData.DefaultWarehouse, lines = new[] { Move(7, lineItem, "5", lot: named) } };
            string key = $"u-{++number}";
            CommandReply[] replies =
            [
                await _host.PostAsync(LifecycleTestData.Adjustments, adjustmentBody, key + "-a", cancellationToken: Ct),
                await _host.PostAsync($"{LifecycleTestData.Adjustments}/{adjustment}/update", adjustmentBody, key + "-b", ifMatch: "\"1\"", cancellationToken: Ct),
                await _host.PostAsync(Changes, changeBody, key + "-c", cancellationToken: Ct),
                await _host.PostAsync($"{Changes}/{change}/update", changeBody, key + "-d", ifMatch: "\"1\"", cancellationToken: Ct),
            ];
            Assert.All(replies, reply => Assert.Equal((400, code, "7"), (reply.Status, reply.Code, reply.Json!["errors"]![0]!["details"]!["lineNumber"]!.GetValue<string>())));
        }

        Assert.Equal(2L, await _host.CountAsync("kernel.document", Ct));
    }

    // ---- POST (P12-8, P12-9) -----------------------------------------------------------------------------------------

    [Fact]
    public async Task R_DOC_01_P12_8_D_76_POST_of_either_type_refuses_a_lot_tracked_item_without_a_lot_with_lot_required_and_names_the_line()
    {
        (Guid item, Guid lot, _) = await ItemWithTwoLotsAsync("REQUIRED");
        await Adjustments.PostedAsync("r-stock", Line(1, item, "10", "1.00", lot: lot));
        Guid adjustment = await Adjustments.DraftAsync("r-adjustment", [Line(1, item, "5", "1.00", lot: lot), Line(2, item, "5", "1.00")]);
        Guid change = await _data.DraftAsync("r-change", Move(1, item, "1", lot: lot), Move(2, item, "1"));

        await _data.AssertRefusedAsync(await _data.MasterData.PostAsync(adjustment, "r-1"), adjustment, "R-DOC-01", "lot_required", 2);
        await _data.AssertRefusedAsync(await _data.PostAsync(change, "r-2"), change, "R-DOC-01", "lot_required", 2);
        await _data.AssertInvariantsAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task R_DOC_01_P12_8_D_76_POST_of_either_type_refuses_a_lot_on_an_item_that_is_not_lot_tracked_before_and_after_the_company_row_lock(bool afterTheHandlersRead)
    {
        (Guid item, Guid lot, _) = await ItemWithTwoLotsAsync("NOTALLOWED");
        Guid adjustment = await Adjustments.DraftAsync("n-adjustment", [Line(1, item, "5", "1.00", lot: lot)]);
        Guid change = await _data.DraftAsync("n-change", Move(1, item, "1", lot: lot));
        // The commands refuse this with a lot there (R-MD-06), so the change is test data. Made at the seam, only the posting service's own read sees it.
        string sql = $"UPDATE kernel.item SET lot_tracking = 'None' WHERE id = '{item}'";
        if (afterTheHandlersRead)
        {
            _host.PostingLockSeam.BeforeCompanyLock = (_, _, ct) => _db.ExecuteAsMigratorAsync(sql, ct);
        }
        else
        {
            await _db.ExecuteAsMigratorAsync(sql, Ct);
        }

        await _data.AssertRefusedAsync(await _data.MasterData.PostAsync(adjustment, "n-1"), adjustment, "R-DOC-01", "lot_not_allowed", 1);
        await _db.ExecuteAsMigratorAsync(afterTheHandlersRead ? $"UPDATE kernel.item SET lot_tracking = 'Required' WHERE id = '{item}'" : sql, Ct);
        await _data.AssertRefusedAsync(await _data.PostAsync(change, "n-2"), change, "R-DOC-01", "lot_not_allowed", 1);
    }

    [Fact]
    public async Task R_DOC_01_P12_8_D_76_the_posting_service_refuses_a_movement_with_a_lot_of_another_item_or_an_unknown_lot_with_lot_not_of_item()
    {
        (Guid item, Guid lot, _) = await ItemWithTwoLotsAsync("SERVICE");
        (_, Guid foreign, _) = await ItemWithTwoLotsAsync("SERVICE-B");
        Guid adjustment = await Adjustments.DraftAsync("s-adjustment", [Line(1, item, "5", "1.00", lot: lot)]);
        Guid change = await _data.DraftAsync("s-change", Move(1, item, "1", lot: lot));
        Guid adjustmentLine = await LineIdAsync(adjustment);
        Guid changeLine = await LineIdAsync(change);

        // No command can bring such a line here: the draft refuses it and fk_document_line_lot_item holds it. So the service is called itself.
        foreach (Guid named in new[] { foreign, Guid.NewGuid() })
        {
            PostingMovement costed = new(adjustmentLine, 1, item, LifecycleTestData.DefaultWarehouse, StockStatus.Available, UnitCode.From("H87"), 5m, MovementType.AdjustmentIn, 1.00m, new PostingRole(AccountRoles.Inventory), new PostingRole(AccountRoles.InventoryAdjustment, ReasonCode.CountDifference), named);
            StatusMovement moved = new(changeLine, 1, item, LifecycleTestData.DefaultWarehouse, StockStatus.Available, StockStatus.Blocked, UnitCode.From("H87"), 1m, named);
            foreach ((Guid document, string type, StockMovement movement) in new (Guid, string, StockMovement)[] { (adjustment, DocumentTypes.InventoryAdjustment, costed), (change, DocumentTypes.StockStatusChange, moved) })
            {
                Error error = Assert.Single((await PostToServiceAsync(document, type, movement)).Errors);
                Assert.Equal(("R-DOC-01", "lot_not_of_item"), (error.RuleId, error.Code));
                Assert.Contains("Line 1", error.Message, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public async Task R_INV_03_P12_9_D_76_stock_is_kept_per_lot_and_an_outbound_line_and_a_move_are_refused_when_the_stock_is_in_another_lot()
    {
        (Guid item, Guid first, Guid second) = await ItemWithTwoLotsAsync("PERLOT");
        Guid inbound = await Adjustments.PostedAsync("p-in", Line(1, item, "10", "2.00", lot: first), Line(2, item, "4", "2.00", lot: second));
        Assert.Equal([first, second], await EntryLotsAsync(inbound));
        Assert.Equal((10m, 4m), (await _lots.OnHandAsync(item, first), await _lots.OnHandAsync(item, second)));

        Guid outbound = await Adjustments.DraftAsync("p-out", [Line(1, item, "-5", lot: second)]);
        CommandReply refused = await _data.MasterData.PostAsync(outbound, "p-out");
        await _data.AssertRefusedAsync(refused, outbound, "R-INV-03", "stock_insufficient", 1);
        Assert.Contains($"lot {second}", refused.Body, StringComparison.Ordinal);
        Guid move = await _data.DraftAsync("p-move", Move(1, item, "5", lot: second));
        await _data.AssertRefusedAsync(await _data.PostAsync(move, "p-move"), move, "R-INV-03", "stock_insufficient", 1);

        // The lots of one document are separate rows, each worked in line order.
        await Adjustments.PostedAsync("p-both", Line(1, item, "-10", lot: first), Line(2, item, "-4", lot: second));
        Assert.Equal((0m, 0m), (await _lots.OnHandAsync(item, first), await _lots.OnHandAsync(item, second)));
        Assert.Equal((0m, 0m), ((await Adjustments.CostStateAsync(item)).Quantity, (await Adjustments.CostStateAsync(item)).Value));
        await _data.AssertInvariantsAsync();
    }

    [Fact]
    public async Task R_INV_08_P12_9_D_76_a_status_change_moves_one_lot_and_both_entries_and_balances_carry_it()
    {
        (Guid item, Guid first, Guid second) = await ItemWithTwoLotsAsync("STATUS");
        await Adjustments.PostedAsync("m-in", Line(1, item, "10", "2.00", lot: first), Line(2, item, "10", "2.00", lot: second));
        string cost = await _data.CostStateRowAsync(item);

        Guid change = await _data.PostedAsync("m-move", Move(1, item, "3", lot: first));

        Assert.Equal([first, first], await EntryLotsAsync(change));
        Assert.Equal((7m, 3m, 10m, 0m), (await _lots.OnHandAsync(item, first), await _lots.OnHandAsync(item, first, "Blocked"), await _lots.OnHandAsync(item, second), await _lots.OnHandAsync(item, second, "Blocked")));
        Assert.Equal(cost, await _data.CostStateRowAsync(item));
        await _data.AssertInvariantsAsync();
    }

    // ---- REVERSE (P12-10) --------------------------------------------------------------------------------------------

    [Fact]
    public async Task R_LED_01_P12_10_D_74_D_76_both_reversals_carry_the_lots_of_their_original_entries_and_bring_each_lot_back()
    {
        (Guid item, Guid first, Guid second) = await ItemWithTwoLotsAsync("REVERSE");
        await Adjustments.PostedAsync("v-in", Line(1, item, "10", "2.00", lot: first), Line(2, item, "10", "2.00", lot: second));
        Guid change = await _data.PostedAsync("v-move", Move(1, item, "3", lot: first), Move(2, item, "4", lot: second));
        Guid adjustment = await Adjustments.PostedAsync("v-out", Line(1, item, "-5", lot: second), Line(2, item, "-6", lot: first));
        // Blocking the lot has no effect on a posting or a reversal in Phase 0.
        Assert.Equal(200, (await _lots.TransitionAsync(first, "block", 1, "v")).Status);

        await Adjustments.ReversedAsync(adjustment, "v-out");
        await _data.ReversedAsync(change, "v-move");

        Assert.Equal([second, first, second, first], await EntryLotsAsync(adjustment));
        Assert.Equal([first, first, second, second, first, first, second, second], await EntryLotsAsync(change));
        Assert.Equal((10m, 0m, 10m, 0m), (await _lots.OnHandAsync(item, first), await _lots.OnHandAsync(item, first, "Blocked"), await _lots.OnHandAsync(item, second), await _lots.OnHandAsync(item, second, "Blocked")));
        await _data.AssertInvariantsAsync();
    }

    [Fact]
    public async Task R_INV_03_P12_10_D_76_a_reversal_is_refused_when_its_lot_was_used_since_though_another_lot_holds_enough()
    {
        (Guid item, Guid first, Guid second) = await ItemWithTwoLotsAsync("USED");
        Guid inbound = await Adjustments.PostedAsync("w-in", Line(1, item, "5", "2.00", lot: first));
        await Adjustments.PostedAsync("w-other", Line(1, item, "50", "2.00", lot: second));
        await Adjustments.PostedAsync("w-out", Line(1, item, "-1", lot: first));

        await Adjustments.AssertRefusedAsync(await Adjustments.ReverseAsync(inbound, "w-in"), inbound, "R-INV-03", "stock_insufficient", 1);
    }

    // ---- cost (R-INV-05) ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task R_INV_05_P12_9_D_76_the_cost_state_and_every_entry_cost_equal_those_of_the_same_movements_without_lots()
    {
        (Guid tracked, Guid first, Guid second) = await ItemWithTwoLotsAsync("COST");
        Guid plain = await _lots.ItemAsync("COST-PLAIN", lotTracking: "None");
        (string Quantity, string? Cost, Guid Lot)[] movements = [("3", "1.00", first), ("3", "1.01", second), ("-1", null, first), ("7", "0.3333", first), ("-3", null, second), ("-2", null, first), ("4", null, second)];

        List<Guid> withLots = [];
        List<Guid> without = [];
        foreach ((string quantity, string? cost, Guid lot) in movements)
        {
            withLots.Add(await Adjustments.PostedAsync($"c-lot-{withLots.Count}", Line(1, tracked, quantity, cost, lot: lot)));
            without.Add(await Adjustments.PostedAsync($"c-plain-{without.Count}", Line(1, plain, quantity, cost)));
            Assert.Equal(await Adjustments.CostStateAsync(plain), await Adjustments.CostStateAsync(tracked));
        }

        await Adjustments.ReversedAsync(withLots[3], "c-lot");
        await Adjustments.ReversedAsync(without[3], "c-plain");
        Assert.Equal(await Adjustments.CostStateAsync(plain), await Adjustments.CostStateAsync(tracked));
        for (int i = 0; i < movements.Length; i++)
        {
            Assert.Equal((await Adjustments.EntriesAsync(without[i])).Select(entry => (entry.Quantity, entry.Cost, entry.UnitCost)), (await Adjustments.EntriesAsync(withLots[i])).Select(entry => (entry.Quantity, entry.Cost, entry.UnitCost)));
        }

        await _data.AssertInvariantsAsync();
    }

    // ---- SC-08, step 12 part -----------------------------------------------------------------------------------------

    [Fact]
    public async Task SC_08_D_76_I_18_a_lot_is_blocked_seen_in_the_reporting_view_still_adjusted_and_moved_and_released_again()
    {
        (Guid item, Guid lot, _) = await ItemWithTwoLotsAsync("SC08");
        await Adjustments.PostedAsync("sc-in", Line(1, item, "10", "2.00", lot: lot));
        Assert.Equal(["Released|Available|10"], await ViewAsync(item));

        Assert.Equal(200, (await _lots.TransitionAsync(lot, "block", 1, "sc")).Status);
        // The lot's own status and the stock status are two things: the stock stays Available (D-76).
        Assert.Equal(["Blocked|Available|10"], await ViewAsync(item));

        await _data.PostedAsync("sc-move", Move(1, item, "4", lot: lot));
        await Adjustments.PostedAsync("sc-out", Line(1, item, "-1", lot: lot), Line(2, item, "2", "2.00", lot: lot));
        Assert.Equal(["Blocked|Available|7", "Blocked|Blocked|4"], await ViewAsync(item));

        Assert.Equal(200, (await _lots.TransitionAsync(lot, "release", 2, "sc", "Retested")).Status);
        Assert.Equal(["Released|Available|7", "Released|Blocked|4"], await ViewAsync(item));
        await _data.AssertInvariantsAsync();
    }

    // ---- helpers -----------------------------------------------------------------------------------------------------

    private async Task<(Guid Item, Guid First, Guid Second)> ItemWithTwoLotsAsync(string number)
    {
        Guid item = await _lots.ItemAsync(number);
        return (item, await _lots.LotAsync(item, "L-1"), await _lots.LotAsync(item, "L-2"));
    }

    private static IEnumerable<Guid?> LotsOf(CommandReply reply)
    {
        Assert.True(reply.Status == 200, reply.Body);
        return reply.Json!["lines"]!.AsArray().Select(line => line!["lotId"] is JsonValue lot ? lot.GetValue<Guid>() : (Guid?)null);
    }

    /// <summary>The lots of the document's entries, "none" never expected: the originals first, each group by line number and quantity.</summary>
    private async Task<IEnumerable<Guid>> EntryLotsAsync(Guid document) =>
        ((string)(await _host.ScalarAsync("SELECT string_agg(coalesce(e.lot_id, '00000000-0000-0000-0000-000000000000'::uuid)::text, ',' ORDER BY e.reversal_of_entry_id IS NOT NULL, l.line_number, e.quantity_base) FROM kernel.inventory_entry e JOIN kernel.document_line l ON l.id = e.source_line_id WHERE l.document_id = @id", Ct, ("id", document)))!)
            .Split(',').Select(Guid.Parse);

    private async Task<IEnumerable<string>> ViewAsync(Guid item) =>
        ((string)(await _host.ScalarAsync("SELECT string_agg(lot_status || '|' || stock_status || '|' || trim_scale(on_hand), ',' ORDER BY stock_status) FROM reporting.stock_by_lot WHERE item_id = @item", Ct, ("item", item)))!).Split(',');

    private async Task<Guid> LineIdAsync(Guid document) => (Guid)(await _host.ScalarAsync("SELECT id FROM kernel.document_line WHERE document_id = @id", Ct, ("id", document)))!;

    /// <summary>The posting service itself on a unit of work of its own, which rolls back.</summary>
    private async Task<Result<PostingOutcome>> PostToServiceAsync(Guid document, string documentType, StockMovement movement)
    {
        await using AsyncServiceScope scope = _host.Services.CreateAsyncScope();
        IServiceProvider services = scope.ServiceProvider;
        await using NpgsqlDataSource dataSource = NpgsqlDataSource.Create(_db.ConnectionStringFor("themis_app"));
        await using NpgsqlUnitOfWork unitOfWork = await NpgsqlUnitOfWork.BeginAsync(dataSource, Ct, installationContext: true);
        Result<Principal> clerk = await services.GetRequiredService<IAccessControl>().ResolvePrincipalAsync(unitOfWork, new AuthenticatedSubject(TestUsers.ClerkSubject), Ct);
        Assert.True(IdempotencyKey.TryFrom("lot-service", out IdempotencyKey key));
        CommandContext context = new(CommandId.New(), CorrelationIds.Fresh(), clerk.Value, key, TimeProvider.System.GetUtcNow(), unitOfWork);
        BusinessDate june = new(DateOnly.Parse(LifecycleTestData.June, CultureInfo.InvariantCulture));
        Result<PostingOutcome> outcome = await services.GetRequiredService<IPostingService>().PostAsync(
            new NewPosting(document, LifecycleTestData.Se01, CurrencyCode.From("SEK"), june, june, MayPostSoftClosed: false, documentType, "Lot test", [movement]), context, Ct);
        await unitOfWork.RollbackAsync(Ct);
        return outcome;
    }
}
