using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Organisation;
using Themis.Kernel.Posting;

namespace Themis.Integration.Tests.Posting;

/// <summary>
/// The race tests of the period lock (milestone 2 step 6 brief, Tests; P6-1, P6-8, P6-9; R-LED-04, R-LED-08, R-PP-05, I-06). The
/// lock is the company row: a period command takes its period row by its versioned update (class 1), then the company row FOR
/// UPDATE (class 1b); a posting takes its document row (class 1), then the company row FOR SHARE (class 1b) until commit, and
/// reads its period in its own statement after that lock, locking no fiscal_period row beyond the journal entry's foreign key
/// (KEY SHARE). Each race holds one side at a named seam (the posting between class 1 and class 1b, or between class 1b and its
/// period read; the period command between class 1 and class 1b, or after both), starts the other and, where it must wait,
/// proves it waits on a lock (pg_stat_activity, never a fixed sleep), then releases the first and asserts both outcomes, with no
/// whole-command retry (D-41). No line lands in a SoftClosed period without FISCAL_PERIOD.POST_SOFT_CLOSED or in a Closed period
/// after the period command committed; a posting that commits first is included in CLOSE's I-06 check.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class FiscalPeriodPostingRaceTests : IAsyncLifetime
{
    // The orders of a race: which side is held, and where.
    private const string PostingBeforeCompanyLock = "posting-before-company-lock";
    private const string PostingAfterCompanyLock = "posting-after-company-lock";
    private const string PeriodBetweenLocks = "period-between-locks";
    private const string PeriodAfterLocks = "period-after-locks";

    private const string SoftClose = "SOFT_CLOSE";
    private const string Reopen = "REOPEN";
    private const string Close = "CLOSE";

    private const string Adjustments = "/v1/kernel/inventory-adjustments";
    private const string Periods = "/v1/kernel/fiscal-periods";
    private const string Rules = "/v1/kernel/posting-profile-rules";
    private const string February = "2026-02-10";
    private const string LockNotAvailable = "55P03";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private static readonly Guid Se01 = Milestone1OrganisationFixture.CompanyId;
    private static readonly Guid Warehouse = Milestone1OrganisationFixture.WarehouseId;
    private static readonly Guid Inventory1460 = Milestone1GeneralLedgerFixture.InventoryAccountId;
    private static readonly Guid TestAdj = Milestone1GeneralLedgerFixture.AdjustmentAccountId;
    private static readonly string SystemUser = WellKnownUsers.System.Value.ToString();

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;
    private SoftClosedPosters _posters = null!;
    private int _sequence;

    public FiscalPeriodPostingRaceTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Guid Period(int number) => Milestone1OrganisationFixture.PeriodId(number);

    public async ValueTask InitializeAsync()
    {
        await _db.TruncateAsync(Ct);
        _host = await PipelineTestHost.StartAsync(_db);
        _posters = await SoftClosedPosters.CreateAsync(_db, Ct);
    }

    public async ValueTask DisposeAsync()
    {
        _host.PostingLockSeam.BeforeCompanyLock = null;
        _host.PostingLockSeam.AfterCompanyLock = null;
        _host.FiscalPeriodSeam.BetweenLocks = null;
        _host.FiscalPeriodSeam.AfterLocks = null;
        _host.PostingProfileRuleSeam.AfterLocks = null;
        _host.PostingFailures.AfterLedgerWrites = null;
        await _host.DisposeAsync();
        await _db.TruncateAsync(CancellationToken.None);
        await _posters.DisposeAsync();
    }

    // ---- R-LED-04, P6-1: a posting without the permission against SOFT_CLOSE and CLOSE of its period ----------------------

    [Theory]
    [InlineData(SoftClose, PostingBeforeCompanyLock, FiscalPeriodCodes.SoftClosed)]
    [InlineData(SoftClose, PostingAfterCompanyLock, null)]
    [InlineData(SoftClose, PeriodBetweenLocks, null)]
    [InlineData(SoftClose, PeriodAfterLocks, FiscalPeriodCodes.SoftClosed)]
    [InlineData(Close, PostingBeforeCompanyLock, FiscalPeriodCodes.NotOpen)]
    [InlineData(Close, PostingAfterCompanyLock, FiscalPeriodCodes.SoftClosed)]
    [InlineData(Close, PeriodBetweenLocks, FiscalPeriodCodes.SoftClosed)]
    [InlineData(Close, PeriodAfterLocks, FiscalPeriodCodes.NotOpen)]
    public async Task R_LED_04_P6_1_R_LED_08_a_posting_without_POST_SOFT_CLOSED_against_SOFT_CLOSE_or_CLOSE_of_its_period_lands_no_line_in_a_SoftClosed_or_Closed_period(string verb, string order, string? refusal)
    {
        Guid item = await CreateItemAsync();
        // SOFT_CLOSE races on Open period 2; CLOSE races on period 2 soft-closed first (period 1 is Closed in the fixture).
        long version = 1;
        if (verb == Close)
        {
            Assert.Equal(200, (await PeriodCommandAsync(SoftClose, Period(2), "setup-sc", 1)).Status);
            version = 2;
        }

        Guid draft = await DraftAsync("race", item, February);

        (CommandReply posted, CommandReply changed) = await RaceAsync(order, verb,
            () => PostAsync(draft, "race-post", TestUsers.ClerkSubject),
            () => PeriodCommandAsync(verb, Period(2), "race-period", version));

        Assert.True(changed.Status == 200, changed.Body);
        Assert.Equal((verb == SoftClose ? "SoftClosed" : "Closed", version + 1), await StatusAsync(Period(2)));
        if (refusal is null)
        {
            // The posting committed while period 2 was still Open (RaceAsync proved the period command was held or waiting).
            Assert.True(posted.Status == 200, posted.Body);
            Assert.Equal(Period(2), await _host.ScalarAsync("SELECT fiscal_period_id FROM kernel.journal_entry WHERE source_document_id = @id", Ct, ("id", draft)));
        }
        else
        {
            Assert.True(posted.Status == 422, posted.Body);
            Assert.Equal(("R-LED-04", refusal), (posted.RuleId, posted.Code));
            await AssertNothingPostedAsync(draft);
            Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.journal_entry WHERE fiscal_period_id = @period", Ct, ("period", Period(2))));
        }

        Assert.Equal(0L, _host.Retries);
    }

    // ---- P6-1, P6-9: a permitted posting into a SoftClosed period against CLOSE ---------------------------------------------

    [Theory]
    [InlineData(PostingBeforeCompanyLock, false)]
    [InlineData(PostingAfterCompanyLock, false)]
    [InlineData(PostingAfterCompanyLock, true)]
    [InlineData(PeriodBetweenLocks, false)]
    [InlineData(PeriodBetweenLocks, true)]
    [InlineData(PeriodAfterLocks, false)]
    public async Task P6_1_P6_9_I_06_R_LED_04_a_permitted_posting_into_a_SoftClosed_period_against_CLOSE_is_refused_after_CLOSE_and_included_in_its_I_06_check_when_it_commits_first(string order, bool plantDifference)
    {
        string permitted = await _posters.AddPosterAsync(Se01, Ct);
        Guid item = await CreateItemAsync();
        Assert.Equal(200, (await PeriodCommandAsync(SoftClose, Period(2), "setup-sc", 1)).Status);
        Guid draft = await DraftAsync("close-race", item, February);
        if (plantDifference)
        {
            // In the posting's own transaction: a balanced entry with an INVENTORY line and no inventory cost behind it, so I-06 fails
            // at the posting date once, and only once, this posting has committed.
            _host.PostingFailures.AfterLedgerWrites = (unitOfWork, document, ct) => PlantDifferenceAsync(unitOfWork, document, ct);
        }

        bool postingFirst = order is PostingAfterCompanyLock or PeriodBetweenLocks;
        (CommandReply posted, CommandReply closed) = await RaceAsync(order, Close,
            () => PostAsync(draft, "close-race-post", permitted),
            () => PeriodCommandAsync(Close, Period(2), "close-race-close", 2));

        if (postingFirst)
        {
            Assert.True(posted.Status == 200, posted.Body);
            Assert.Equal(Period(2), await _host.ScalarAsync("SELECT fiscal_period_id FROM kernel.journal_entry WHERE source_document_id = @id AND entry_number NOT LIKE 'PLANT-%'", Ct, ("id", draft)));
            if (plantDifference)
            {
                // CLOSE's bounded I-06 check ran after the posting committed and saw it (P6-9).
                Assert.True(closed.Status == 422, closed.Body);
                Assert.Equal(("R-DOC-01", "reconciliation_failed"), (closed.RuleId, closed.Code));
                Assert.Equal(("I-06", February, "5.0000"), (Detail(closed, "invariant"), Detail(closed, "date"), Detail(closed, "difference")));
                Assert.Equal(("SoftClosed", 2L), await StatusAsync(Period(2)));
            }
            else
            {
                Assert.True(closed.Status == 200, closed.Body);
                Assert.Equal(("Closed", 3L), await StatusAsync(Period(2)));
            }
        }
        else
        {
            // CLOSE committed first: the posting's period read after its company row lock sees Closed, permission or not.
            Assert.True(closed.Status == 200, closed.Body);
            Assert.Equal(("Closed", 3L), await StatusAsync(Period(2)));
            Assert.True(posted.Status == 422, posted.Body);
            Assert.Equal(("R-LED-04", FiscalPeriodCodes.NotOpen), (posted.RuleId, posted.Code));
            await AssertNothingPostedAsync(draft);
        }

        Assert.Equal(0L, _host.Retries);
    }

    // ---- P6-1: no deadlock between a period command's two locks and a posting's journal entry --------------------------

    [Theory]
    [InlineData(SoftClose)]
    [InlineData(Reopen)]
    [InlineData(Close)]
    public async Task P6_1_R_LED_08_a_period_command_holding_its_period_row_waits_for_the_company_row_while_a_posting_holding_the_company_row_inserts_its_journal_entry_for_that_period_and_both_finish(string verb)
    {
        Guid item = await CreateItemAsync();
        string poster = TestUsers.ClerkSubject;
        long version = 1;
        if (verb != SoftClose)
        {
            // REOPEN and CLOSE start from a SoftClosed period, where only a user with the permission posts (P6-8).
            Assert.Equal(200, (await PeriodCommandAsync(SoftClose, Period(2), "setup-sc", 1)).Status);
            poster = await _posters.AddPosterAsync(Se01, Ct);
            version = 2;
        }

        Guid draft = await DraftAsync("deadlock", item, February);
        Gate gate = new();
        _host.PostingLockSeam.AfterCompanyLock = (_, _, ct) => gate.HoldOnceAsync(ct);

        Task<CommandReply> posting = PostAsync(draft, "deadlock-post", poster);
        await gate.WaitPausedAsync(Ct);
        Task<CommandReply> command = PeriodCommandAsync(verb, Period(2), "deadlock-period", version);
        await _host.WaitForLockWaiterAsync(Ct);
        Assert.False(command.IsCompleted);

        // The period command holds its period row (class 1) and waits on the company row FOR UPDATE (class 1b).
        Assert.Equal(LockNotAvailable, await TryLockAsync($"SELECT 1 FROM kernel.fiscal_period WHERE id = '{Period(2)}' FOR SHARE NOWAIT"));
        string waiting = (string)(await _host.ScalarAsync("SELECT string_agg(query, ' | ') FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'", Ct))!;
        Assert.Contains("kernel.company", waiting, StringComparison.Ordinal);
        Assert.Contains("FOR UPDATE", waiting, StringComparison.Ordinal);

        // The posting reads the period, inserts its journal entry (the foreign key's KEY SHARE passes the period row) and commits.
        gate.Release();
        CommandReply posted = await posting.WaitAsync(Patience, Ct);
        CommandReply changed = await command.WaitAsync(Patience, Ct);

        Assert.True(posted.Status == 200, posted.Body);
        Assert.True(changed.Status == 200, changed.Body);
        Assert.Equal(Period(2), await _host.ScalarAsync("SELECT fiscal_period_id FROM kernel.journal_entry WHERE source_document_id = @id", Ct, ("id", draft)));
        Assert.Equal((verb switch { SoftClose => "SoftClosed", Reopen => "Open", _ => "Closed" }, version + 1), await StatusAsync(Period(2)));
        Assert.Equal(0L, _host.Retries);
    }

    // ---- R-PP-05 on SOFT_CLOSE: a rule END racing SOFT_CLOSE ------------------------------------------------------------

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task R_PP_05_D_71_P6_1_a_POSTING_PROFILE_RULE_END_racing_SOFT_CLOSE_leaves_no_SoftClosed_period_over_a_gap(bool endFirst, bool withFallback)
    {
        // An active Stocked item of TRADE_GOODS makes the group's INVENTORY rule count (D-71).
        await CreateItemAsync();
        if (withFallback)
        {
            // An INVENTORY rule for any item posting group: ending the TRADE_GOODS rule then leaves no gap.
            CommandReply fallback = await _host.PostAsync(Rules, new { companyId = Se01, accountRole = AccountRoles.Inventory, accountId = Inventory1460, validFrom = "2026-01-01" }, "fallback-rule", cancellationToken: Ct);
            Assert.True(fallback.Status == 200, fallback.Body);
        }

        Gate gate = new();
        Func<Task<CommandReply>> end = () => _host.PostAsync($"{Rules}/{Milestone1GeneralLedgerFixture.InventoryRuleId}/end", new { validTo = "2026-09-01" }, "race-end", ifMatch: "\"1\"", cancellationToken: Ct);
        Func<Task<CommandReply>> softClose = () => PeriodCommandAsync(SoftClose, Period(6), "race-sc", 1);
        CommandReply ended;
        CommandReply softClosed;
        if (endFirst)
        {
            // END holds its rule row and the company row FOR UPDATE; SOFT_CLOSE takes its period row and waits on the company row.
            _host.PostingProfileRuleSeam.AfterLocks = (verb, _, ct) => verb == "END" ? gate.HoldOnceAsync(ct) : Task.CompletedTask;
            Task<CommandReply> ending = end();
            await gate.WaitPausedAsync(Ct);
            Task<CommandReply> closing = softClose();
            await _host.WaitForLockWaiterAsync(Ct);
            Assert.False(closing.IsCompleted);
            gate.Release();
            ended = await ending.WaitAsync(Patience, Ct);
            softClosed = await closing.WaitAsync(Patience, Ct);
        }
        else
        {
            // SOFT_CLOSE holds its period row and the company row FOR UPDATE; END takes its rule row and waits on the company row.
            _host.FiscalPeriodSeam.AfterLocks = (verb, _, ct) => verb == SoftClose ? gate.HoldOnceAsync(ct) : Task.CompletedTask;
            Task<CommandReply> closing = softClose();
            await gate.WaitPausedAsync(Ct);
            Task<CommandReply> ending = end();
            await _host.WaitForLockWaiterAsync(Ct);
            Assert.False(ending.IsCompleted);
            gate.Release();
            softClosed = await closing.WaitAsync(Patience, Ct);
            ended = await ending.WaitAsync(Patience, Ct);
        }

        // Each checks the profile under the company row lock, after the other committed or rolled back: the END that would leave a gap
        // is refused in both orders, and SOFT_CLOSE never commits over one.
        Assert.True(softClosed.Status == 200, softClosed.Body);
        Assert.Equal(("SoftClosed", 2L), await StatusAsync(Period(6)));
        if (withFallback)
        {
            Assert.True(ended.Status == 200, ended.Body);
        }
        else
        {
            Assert.True(ended.Status == 422, ended.Body);
            Assert.Equal((PostingProfileIncomplete.RuleId, PostingProfileIncomplete.Code), (ended.RuleId, ended.Code));
            Assert.Null(await _host.ScalarAsync("SELECT valid_to FROM kernel.posting_profile_rule WHERE id = @id", Ct, ("id", Milestone1GeneralLedgerFixture.InventoryRuleId)));
        }

        Assert.Empty(await GapsAsync());
        Assert.Equal(0L, _host.Retries);
    }

    // ---- helpers ----------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Runs a posting and a period command in the named order and returns both replies. The held side waits at its seam; the other
    /// either runs to its end while the first is held (it needs no lock the first holds) or is proven to wait on a lock.
    /// </summary>
    private async Task<(CommandReply Posting, CommandReply Period)> RaceAsync(string order, string verb, Func<Task<CommandReply>> posting, Func<Task<CommandReply>> periodCommand)
    {
        Gate gate = new();
        Task<CommandReply> posted;
        Task<CommandReply> changed;
        switch (order)
        {
            case PostingBeforeCompanyLock:
                // The posting holds its document row (class 1) only; the period command takes both its locks and commits meanwhile.
                _host.PostingLockSeam.BeforeCompanyLock = (_, _, ct) => gate.HoldOnceAsync(ct);
                posted = posting();
                await gate.WaitPausedAsync(Ct);
                changed = periodCommand();
                await changed.WaitAsync(Patience, Ct);
                Assert.False(posted.IsCompleted);
                break;
            case PostingAfterCompanyLock:
                // The posting holds the company row FOR SHARE (class 1b) before its period read; the period command waits on it.
                _host.PostingLockSeam.AfterCompanyLock = (_, _, ct) => gate.HoldOnceAsync(ct);
                posted = posting();
                await gate.WaitPausedAsync(Ct);
                changed = periodCommand();
                await _host.WaitForLockWaiterAsync(Ct);
                Assert.False(changed.IsCompleted);
                break;
            case PeriodBetweenLocks:
                // The period command holds its period row (class 1) only; the posting's foreign key KEY SHARE passes it, so the
                // posting reads the committed status and finishes meanwhile.
                _host.FiscalPeriodSeam.BetweenLocks = (v, _, ct) => v == verb ? gate.HoldOnceAsync(ct) : Task.CompletedTask;
                changed = periodCommand();
                await gate.WaitPausedAsync(Ct);
                posted = posting();
                await posted.WaitAsync(Patience, Ct);
                Assert.False(changed.IsCompleted);
                break;
            case PeriodAfterLocks:
                // The period command holds the company row FOR UPDATE (class 1b); the posting's FOR SHARE waits and reads the period after.
                _host.FiscalPeriodSeam.AfterLocks = (v, _, ct) => v == verb ? gate.HoldOnceAsync(ct) : Task.CompletedTask;
                changed = periodCommand();
                await gate.WaitPausedAsync(Ct);
                posted = posting();
                await _host.WaitForLockWaiterAsync(Ct);
                Assert.False(posted.IsCompleted);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(order), order, "Unknown order.");
        }

        gate.Release();
        return (await posted.WaitAsync(Patience, Ct), await changed.WaitAsync(Patience, Ct));
    }

    private Task<CommandReply> PeriodCommandAsync(string verb, Guid period, string key, long version)
    {
        (string route, object? body) = verb switch
        {
            SoftClose => ("soft-close", (object?)null),
            Reopen => ("reopen", new { reason = "Race test" }),
            Close => ("close", null),
            _ => throw new ArgumentOutOfRangeException(nameof(verb), verb, "Unknown period command."),
        };
        return _host.PostAsync($"{Periods}/{period}/{route}", body, key, ifMatch: $"\"{version}\"", cancellationToken: Ct);
    }

    private async Task<(string Status, long Version)> StatusAsync(Guid id) =>
        ((string)(await _host.ScalarAsync("SELECT status FROM kernel.fiscal_period WHERE id = @id", Ct, ("id", id)))!,
            (long)(await _host.ScalarAsync("SELECT version FROM kernel.fiscal_period WHERE id = @id", Ct, ("id", id)))!);

    private static string Detail(CommandReply reply, string name) => reply.Json!["errors"]![0]!["details"]![name]!.GetValue<string>();

    private async Task<Guid> CreateItemAsync()
    {
        string number = $"FPR-ITEM-{++_sequence}";
        CommandReply reply = await _host.PostAsync("/v1/kernel/items", new { companyId = Se01, itemNumber = number, description = $"Item {number}", itemType = "Stocked", baseUnit = "H87", lotTracking = "None", itemPostingGroup = "TRADE_GOODS", taxClass = "Standard", costingMethod = "MovingAverage", salesAllowed = true, purchaseAllowed = true }, "item-" + number, subject: TestUsers.ClerkSubject, cancellationToken: Ct);
        Assert.True(reply.Status == 200, reply.Body);
        return reply.Json!["id"]!.GetValue<Guid>();
    }

    private async Task<Guid> DraftAsync(string key, Guid item, string date)
    {
        object[] lines = [new { lineNumber = 1, itemId = item, quantity = "10", warehouseId = Warehouse, stockStatus = "Available", enteredUnitCost = "2.00" }];
        CommandReply draft = await _host.PostAsync(Adjustments, new { companyId = Se01, documentDate = date, reasonCode = "CountDifference", warehouseId = Warehouse, postingDate = date, lines }, key + "-draft", subject: TestUsers.ClerkSubject, cancellationToken: Ct);
        Assert.True(draft.Status == 200, draft.Body);
        return draft.Json!["id"]!.GetValue<Guid>();
    }

    private Task<CommandReply> PostAsync(Guid id, string key, string subject) =>
        _host.PostAsync($"{Adjustments}/{id}/post", null, key, ifMatch: "\"1\"", subject: subject, cancellationToken: Ct);

    private async Task AssertNothingPostedAsync(Guid id)
    {
        Assert.Equal("Draft", await _host.ScalarAsync("SELECT status FROM kernel.document WHERE id = @id", Ct, ("id", id)));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT version FROM kernel.document WHERE id = @id", Ct, ("id", id)));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.journal_entry WHERE source_document_id = @id", Ct, ("id", id)));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.inventory_entry e JOIN kernel.document_line l ON l.id = e.source_line_id WHERE l.document_id = @id", Ct, ("id", id)));
    }

    /// <summary>In the posting's transaction, as the kernel role: a balanced entry of the document with a 5.00 INVENTORY line and no inventory cost behind it.</summary>
    private static async Task PlantDifferenceAsync(IUnitOfWork unitOfWork, Guid document, CancellationToken cancellationToken)
    {
        Guid entry = Guid.NewGuid();
        Dictionary<string, object?> parameters = new(StringComparer.Ordinal) { ["entry"] = entry, ["document"] = document };
        await unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            "INSERT INTO kernel.journal_entry (id, company_id, entry_number, fiscal_period_id, posting_date, document_date, source_document_id, command_id, description, recorded_at, recorded_by) " +
            $"VALUES (@entry, '{Se01}', 'PLANT-{entry.ToString("N")[..12]}', '{Period(2)}', '{February}', '{February}', @document, gen_random_uuid(), 'Planted entry', now(), '{SystemUser}')",
            parameters, cancellationToken);
        await unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            "INSERT INTO kernel.journal_line (id, journal_entry_id, company_id, line_number, account_id, account_role, amount, txn_currency, txn_amount) VALUES " +
            $"(gen_random_uuid(), @entry, '{Se01}', 1, '{Inventory1460}', 'INVENTORY', 5.00, 'SEK', 5.00), " +
            $"(gen_random_uuid(), @entry, '{Se01}', 2, '{TestAdj}', 'INVENTORY_ADJUSTMENT', -5.00, 'SEK', -5.00)",
            parameters, cancellationToken);
    }

    /// <summary>The completeness check with no pending change, on a fresh unit of work, after both commands finished (D-71).</summary>
    private async Task<IReadOnlyList<PostingProfileGap>> GapsAsync()
    {
        IPostingProfileCompleteness completeness = _host.Services.GetRequiredService<IPostingProfileCompleteness>();
        await using IKernelUnitOfWork unitOfWork = await _host.Services.GetRequiredService<IUnitOfWorkFactory>().BeginAsync(Ct);
        return await completeness.FindGapsAsync(unitOfWork, Se01, change: null, Ct);
    }

    /// <summary>From a second connection with NOWAIT, so the probe never waits: "ok" or the lock_not_available state.</summary>
    private async Task<string> TryLockAsync(string sql)
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_host.SuperuserConnectionString, Ct);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(Ct);
        try
        {
            await using NpgsqlCommand command = new(sql, connection, transaction);
            await command.ExecuteNonQueryAsync(Ct);
            return "ok";
        }
        catch (PostgresException exception) when (exception.SqlState == LockNotAvailable)
        {
            return exception.SqlState;
        }
    }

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
