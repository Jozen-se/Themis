using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Documents;
using Themis.Kernel.Organisation;

namespace Themis.Integration.Tests.Documents;

/// <summary>
/// The race tests of the number series commands (milestone 2 step 6 brief, Tests; P6-2, P6-6, P6-13; RR-45; Lock order, classes
/// 1b and Last): two CREATEs of one company and type, an UPDATE against a posting that numbers from the same series, and a CREATE
/// against a posting that needs the series, the last two in both orders. One side is held at its seam (the number series command
/// seam while the command holds its locks, the posting lock seam while the posting holds the company row FOR SHARE), the other is
/// started and proven to wait on a lock (pg_stat_activity, never a fixed sleep), then the first is released and both outcomes are
/// asserted, with no whole-command retry and no deadlock (D-41, R-LED-08).
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class NumberSeriesRaceTests : IAsyncLifetime
{
    private const string Series = "/v1/kernel/number-series";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
    private static readonly Guid Se01 = Milestone1OrganisationFixture.CompanyId;
    private static readonly Guid IaSeries = Milestone1NumberSeriesFixture.InventoryAdjustmentSeriesId;

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;

    public NumberSeriesRaceTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _db.TruncateAsync(Ct);
        _host = await PipelineTestHost.StartAsync(_db);
    }

    public async ValueTask DisposeAsync()
    {
        _host.NumberSeriesCommandSeam.AfterLocks = null;
        _host.PostingLockSeam.AfterCompanyLock = null;
        await _host.DisposeAsync();
        await NumberSeriesTestData.RestoreAsync(_db, CancellationToken.None);
    }

    [Fact]
    public async Task R_MD_05_RR_45_P6_6_P6_13_two_concurrent_CREATEs_of_one_company_and_type_end_with_one_series_and_the_second_answers_422_number_series_exists()
    {
        await NumberSeriesTestData.RemoveInventoryAdjustmentSeriesAsync(_db, Ct);
        Gate gate = new();
        _host.NumberSeriesCommandSeam.AfterLocks = (verb, _, ct) => verb == "CREATE" ? gate.HoldOnceAsync(ct) : Task.CompletedTask;

        Task<CommandReply> first = Create("FIRST-", "ns-race-first");
        await gate.WaitPausedAsync(Ct);
        // The second CREATE's FOR UPDATE of the company row (class 1b) waits behind the first, which passed its pre-check.
        Task<CommandReply> second = Create("SECOND-", "ns-race-second");
        await _host.WaitForLockWaiterAsync(Ct);
        Assert.False(second.IsCompleted);
        gate.Release();
        CommandReply won = await first.WaitAsync(Patience, Ct);
        CommandReply lost = await second.WaitAsync(Patience, Ct);

        Assert.True(won.Status == 200, won.Body);
        Assert.Equal(422, lost.Status);
        Assert.Equal(("R-MD-05", "number_series_exists"), (lost.RuleId, lost.Code));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.number_series WHERE company_id = @company AND document_type = 'INVENTORY_ADJUSTMENT'", Ct, ("company", Se01)));
        Assert.Equal("FIRST-", await _host.ScalarAsync("SELECT prefix FROM kernel.number_series WHERE company_id = @company AND document_type = 'INVENTORY_ADJUSTMENT'", Ct, ("company", Se01)));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE event_type = 'NUMBER_SERIES_CREATED'", Ct));
        Assert.Equal(0L, _host.Retries);
        // Stored like any other rejection (R-API-03, R-API-01).
        CommandReply replay = await Create("SECOND-", "ns-race-second");
        Assert.Equal(422, replay.Status);
        Assert.True(replay.Replayed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task P6_2_R_LED_08_P6_13_NUMBER_SERIES_UPDATE_racing_a_posting_on_the_same_series_ends_without_deadlock_and_the_number_has_the_format_of_whichever_committed_first(bool postingFirst)
    {
        Guid draft = await NumberSeriesTestData.DraftAdjustmentAsync(_host, postingFirst ? "NS-RACE-UA" : "NS-RACE-UB", "race-update", Ct);
        Gate gate = new();
        Task<CommandReply> posting;
        Task<CommandReply> updating;
        if (postingFirst)
        {
            // The posting holds the company row FOR SHARE (class 1b) until commit; UPDATE's FOR UPDATE of it waits.
            _host.PostingLockSeam.AfterCompanyLock = (_, _, ct) => gate.HoldOnceAsync(ct);
            posting = NumberSeriesTestData.PostDraftAsync(_host, draft, "race-update", Ct);
            await gate.WaitPausedAsync(Ct);
            updating = Update("NEW-", 3, "ns-race-update");
            await _host.WaitForLockWaiterAsync(Ct);
            Assert.False(updating.IsCompleted);
        }
        else
        {
            // UPDATE holds the company row FOR UPDATE (class 1b) and its series row (class Last); the posting's FOR SHARE waits.
            _host.NumberSeriesCommandSeam.AfterLocks = (verb, _, ct) => verb == "UPDATE" ? gate.HoldOnceAsync(ct) : Task.CompletedTask;
            updating = Update("NEW-", 3, "ns-race-update");
            await gate.WaitPausedAsync(Ct);
            posting = NumberSeriesTestData.PostDraftAsync(_host, draft, "race-update", Ct);
            await _host.WaitForLockWaiterAsync(Ct);
            Assert.False(posting.IsCompleted);
        }

        gate.Release();
        CommandReply posted = await posting.WaitAsync(Patience, Ct);
        CommandReply updated = await updating.WaitAsync(Patience, Ct);

        Assert.True(posted.Status == 200, posted.Body);
        // P6-2: the version read before the posting took its number still holds, in either order.
        Assert.True(updated.Status == 200, updated.Body);
        Assert.Equal(postingFirst ? "IA-000001" : "NEW-001", posted.Json!["documentNumber"]!.GetValue<string>());
        Assert.Equal(("NEW-", 3, 2L, 2L), ((string)(await SeriesValueAsync("prefix"))!, (int)(await SeriesValueAsync("padding"))!, (long)(await SeriesValueAsync("next_number"))!, (long)(await SeriesValueAsync("version"))!));
        Assert.Equal(0L, _host.Retries);
        Assert.False(_host.RetriesBySqlState.ContainsKey("40P01"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task P6_2_R_DOC_08_R_LED_08_NUMBER_SERIES_CREATE_racing_a_posting_that_needs_the_series_the_posting_finds_it_only_when_CREATE_committed_first(bool postingFirst)
    {
        // SE01 without an INVENTORY_ADJUSTMENT series: the draft is made first, the series removed before the race.
        Guid draft = await NumberSeriesTestData.DraftAdjustmentAsync(_host, postingFirst ? "NS-RACE-CA" : "NS-RACE-CB", "race-create", Ct);
        await NumberSeriesTestData.RemoveInventoryAdjustmentSeriesAsync(_db, Ct);
        Gate gate = new();
        Task<CommandReply> posting;
        Task<CommandReply> creating;
        if (postingFirst)
        {
            _host.PostingLockSeam.AfterCompanyLock = (_, _, ct) => gate.HoldOnceAsync(ct);
            posting = NumberSeriesTestData.PostDraftAsync(_host, draft, "race-create", Ct);
            await gate.WaitPausedAsync(Ct);
            // CREATE's FOR UPDATE of the company row (class 1b) waits behind the posting's FOR SHARE.
            creating = Create("RACE-", "ns-race-create");
            await _host.WaitForLockWaiterAsync(Ct);
            Assert.False(creating.IsCompleted);
        }
        else
        {
            _host.NumberSeriesCommandSeam.AfterLocks = (verb, _, ct) => verb == "CREATE" ? gate.HoldOnceAsync(ct) : Task.CompletedTask;
            creating = Create("RACE-", "ns-race-create");
            await gate.WaitPausedAsync(Ct);
            // The posting's FOR SHARE of the company row waits behind CREATE's FOR UPDATE, so it numbers after the insert commits.
            posting = NumberSeriesTestData.PostDraftAsync(_host, draft, "race-create", Ct);
            await _host.WaitForLockWaiterAsync(Ct);
            Assert.False(posting.IsCompleted);
        }

        gate.Release();
        CommandReply posted = await posting.WaitAsync(Patience, Ct);
        CommandReply created = await creating.WaitAsync(Patience, Ct);

        Assert.True(created.Status == 200, created.Body);
        if (postingFirst)
        {
            // R-DOC-08: the series did not exist when the posting numbered, so it is rejected and leaves nothing behind.
            Assert.Equal(422, posted.Status);
            Assert.Equal(("R-DOC-08", NumberSeriesService.SeriesMissing), (posted.RuleId, posted.Code));
            Assert.Equal(0L, await _host.CountAsync("kernel.journal_entry", Ct));
            Assert.Equal(1L, await _host.ScalarAsync("SELECT next_number FROM kernel.number_series WHERE company_id = @company AND document_type = 'INVENTORY_ADJUSTMENT'", Ct, ("company", Se01)));
        }
        else
        {
            Assert.True(posted.Status == 200, posted.Body);
            Assert.Equal("RACE-000001", posted.Json!["documentNumber"]!.GetValue<string>());
            Assert.Equal(2L, await _host.ScalarAsync("SELECT next_number FROM kernel.number_series WHERE company_id = @company AND document_type = 'INVENTORY_ADJUSTMENT'", Ct, ("company", Se01)));
        }

        Assert.Equal(0L, _host.Retries);
        Assert.False(_host.RetriesBySqlState.ContainsKey("40P01"));
    }

    private Task<CommandReply> Create(string prefix, string key) =>
        _host.PostAsync(Series, new { companyId = Se01, documentType = "INVENTORY_ADJUSTMENT", prefix, padding = 6, seriesScope = "Continuous", startNumber = 1 }, key, cancellationToken: Ct);

    private Task<CommandReply> Update(string prefix, int padding, string key) =>
        _host.PostAsync($"{Series}/{IaSeries}/update", new { prefix, padding }, key, ifMatch: "\"1\"", cancellationToken: Ct);

    private Task<object?> SeriesValueAsync(string column) =>
        _host.ScalarAsync($"SELECT {column} FROM kernel.number_series WHERE id = @id", Ct, ("id", IaSeries));

    /// <summary>Holds the first command that reaches its seam until the test releases it; later ones pass through.</summary>
    private sealed class Gate
    {
        private readonly TaskCompletionSource _paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _taken;

        public Task HoldOnceAsync(CancellationToken cancellationToken) =>
            Interlocked.Exchange(ref _taken, 1) == 0 ? HoldAsync(cancellationToken) : Task.CompletedTask;

        public Task WaitPausedAsync(CancellationToken cancellationToken) => _paused.Task.WaitAsync(Patience, cancellationToken);

        public void Release() => _released.TrySetResult();

        private async Task HoldAsync(CancellationToken cancellationToken)
        {
            _paused.TrySetResult();
            await _released.Task.WaitAsync(Patience, cancellationToken);
        }
    }
}
