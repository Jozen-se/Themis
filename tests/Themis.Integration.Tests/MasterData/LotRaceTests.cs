using Themis.Integration.Tests.Pipeline;
using Themis.Integration.Tests.Posting;
using static Themis.Integration.Tests.MasterData.LifecycleTestData;

namespace Themis.Integration.Tests.MasterData;

/// <summary>
/// The races of the lot commands (milestone 2 step 12; P12-4, P12-11, D-76): two LOT.CREATE of one number meet the unique index, LOT.CREATE
/// holds the item row FOR SHARE against an ITEM.UPDATE of its lot tracking in both orders, and LOT.BLOCK_LOT and a posting of the lot do not
/// wait for each other. Each test holds one side at a seam (docs/development/test-seams.md).
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class LotRaceTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;
    private ReversalTestData _data = null!;
    private LotTestData _lots = null!;

    public LotRaceTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _db.TruncateAsync(Ct);
        _host = await PipelineTestHost.StartAsync(_db);
        _data = new ReversalTestData(_db, _host, Ct);
        _lots = new LotTestData(_host, Ct);
    }

    public async ValueTask DisposeAsync()
    {
        _host.LotCreateSeam.AfterChecks = null;
        _host.ItemUpdateSeam.AfterLocks = null;
        _host.PostingFailures.AfterLedgerWrites = null;
        await _host.DisposeAsync();
        await _db.TruncateAsync(CancellationToken.None);
    }

    [Fact]
    public async Task R_MD_05_RR_45_D_76_of_two_LOT_CREATE_with_the_same_number_past_the_check_the_second_to_commit_meets_the_unique_index_and_is_422()
    {
        Guid item = await _lots.ItemAsync("RACE-L1");
        Gate gate = new();
        _host.LotCreateSeam.AfterChecks = (_, ct) => gate.HoldAsync(ct);
        Task<CommandReply> held = _lots.CreateAsync(item, "L-1", "race-1");
        await gate.Paused.WaitAsync(Wait, Ct);
        _host.LotCreateSeam.AfterChecks = null;

        // Both hold the item FOR SHARE, so the second passes its check and commits first.
        CommandReply winner = await _lots.CreateAsync(item, "L-1", "race-2").WaitAsync(Wait, Ct);
        Assert.False(held.IsCompleted);
        gate.Release();
        CommandReply loser = await held.WaitAsync(Wait, Ct);

        Assert.True(winner.Status == 200, winner.Body);
        Assert.Equal((422, "R-MD-05", "lot_number_duplicate"), (loser.Status, loser.RuleId, loser.Code));
        Assert.Equal((1L, 0L), (await _host.CountAsync("kernel.lot", Ct), _host.Retries));
    }

    [Fact]
    public async Task R_MD_06_R_LED_08_D_76_LOT_CREATE_holds_the_item_and_ITEM_UPDATE_that_switches_lot_tracking_off_waits_and_is_refused()
    {
        Guid item = await _lots.ItemAsync("RACE-L2");
        Gate gate = new();
        _host.LotCreateSeam.AfterChecks = (_, ct) => gate.HoldAsync(ct);
        Task<CommandReply> create = _lots.CreateAsync(item, "L-1", "race-3");
        await gate.Paused.WaitAsync(Wait, Ct);

        Task<CommandReply> update = _data.MasterData.UpdateItemAsync(item, 1, "race-3-update", lotTracking: "None");
        await _host.WaitForLockWaiterAsync(Ct);
        Assert.False(update.IsCompleted);
        gate.Release();
        CommandReply created = await create.WaitAsync(Wait, Ct);
        CommandReply updated = await update.WaitAsync(Wait, Ct);

        Assert.True(created.Status == 200, created.Body);
        Assert.Equal((422, "R-MD-06", "lot_tracking_fixed"), (updated.Status, updated.RuleId, updated.Code));
        Assert.Equal(("Required", 0L), ((string)(await TrackingAsync(item))!, _host.Retries));
    }

    [Fact]
    public async Task R_MD_06_R_LED_08_D_76_ITEM_UPDATE_that_switches_lot_tracking_off_holds_the_item_and_LOT_CREATE_waits_and_is_refused()
    {
        Guid item = await _lots.ItemAsync("RACE-L3");
        Gate gate = new();
        _host.ItemUpdateSeam.AfterLocks = (_, ct) => gate.HoldAsync(ct);
        Task<CommandReply> update = _data.MasterData.UpdateItemAsync(item, 1, "race-4-update", lotTracking: "None");
        await gate.Paused.WaitAsync(Wait, Ct);

        Task<CommandReply> create = _lots.CreateAsync(item, "L-1", "race-4");
        await _host.WaitForLockWaiterAsync(Ct);
        Assert.False(create.IsCompleted);
        gate.Release();
        CommandReply updated = await update.WaitAsync(Wait, Ct);
        CommandReply created = await create.WaitAsync(Wait, Ct);

        Assert.True(updated.Status == 200, updated.Body);
        Assert.Equal((422, "R-DOC-01", "item_not_lot_tracked"), (created.Status, created.RuleId, created.Code));
        Assert.Equal(("None", 0L, 0L), ((string)(await TrackingAsync(item))!, await _host.CountAsync("kernel.lot", Ct), _host.Retries));
    }

    [Fact]
    public async Task R_LED_08_P12_11_D_76_LOT_BLOCK_LOT_and_LOT_UPDATE_do_not_wait_for_a_posting_that_has_written_entries_of_the_lot()
    {
        Guid item = await _lots.ItemAsync("RACE-L4");
        Guid lot = await _lots.LotAsync(item, "L-1");
        Guid draft = await _data.DraftAsync("race-5", [ReversalTestData.Line(1, item, "5", "2.00", lot: lot)]);
        Gate gate = new();
        _host.PostingFailures.AfterLedgerWrites = (_, _, ct) => gate.HoldAsync(ct);
        Task<CommandReply> posting = _data.MasterData.PostAsync(draft, "race-5-post");
        await gate.Paused.WaitAsync(Wait, Ct);

        // The posting's entries hold the lot row FOR KEY SHARE through their foreign key, which an update of no key column passes.
        CommandReply blocked = await _lots.TransitionAsync(lot, "block", 1, "race-5").WaitAsync(Wait, Ct);
        CommandReply updated = await _lots.UpdateAsync(lot, 2, "race-5", heatNumber: "H1").WaitAsync(Wait, Ct);
        Assert.False(posting.IsCompleted);
        gate.Release();
        CommandReply posted = await posting.WaitAsync(Wait, Ct);

        Assert.Equal((200, 200, 200), (blocked.Status, updated.Status, posted.Status));
        Assert.Equal((5m, 0L), (await _lots.OnHandAsync(item, lot), _host.Retries));
        await _data.AssertInvariantsAsync();
    }

    private Task<object?> TrackingAsync(Guid item) => _host.ScalarAsync("SELECT lot_tracking FROM kernel.item WHERE id = @id", Ct, ("id", item));
}
