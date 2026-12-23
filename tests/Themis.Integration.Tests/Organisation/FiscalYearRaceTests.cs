using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Documents;
using Themis.Kernel.Posting;

namespace Themis.Integration.Tests.Organisation;

/// <summary>
/// The race tests of FISCAL_YEAR.CREATE (milestone 2 step 6 brief, Tests; P6-1, P6-5, P6-13; D-52, D-71, R-MD-06; Lock order,
/// class 1b): the command against a posting dated in the new year, against a rule END and an ITEM.CREATE when the company had no
/// period that is not Closed, and against COMPANY.UPDATE of fiscal_year_start_month, each in both orders. One side is held at its
/// test seam (FISCAL_YEAR.CREATE after its company row FOR UPDATE, the posting after its company row FOR SHARE and before its
/// period read, the rule END after its locks, ITEM.CREATE after its profile check, COMPANY.UPDATE after its versioned update),
/// the other is started and proven to wait on a lock (pg_stat_activity, never a fixed sleep), then the first is released and both
/// outcomes are asserted, with no whole-command retry (D-41).
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class FiscalYearRaceTests : IAsyncLifetime
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
    private static readonly Guid Se01 = FiscalYearTestData.Se01;

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;

    public FiscalYearRaceTests(PostgresFixture db)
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
        _host.FiscalYearSeam.AfterCompanyLock = null;
        _host.NumberSeriesCommandSeam.AfterLocks = null;
        _host.PostingLockSeam.AfterCompanyLock = null;
        _host.PostingProfileRuleSeam.AfterLocks = null;
        _host.ItemCreateSeam.AfterProfileCheck = null;
        _host.CompanyUpdateSeam.AfterVersionedUpdate = null;
        await _host.DisposeAsync();
        await _db.TruncateAsync(CancellationToken.None);
    }

    // ---- P6-1, D-52: a posting dated in the new year ---------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task P6_1_R_LED_04_R_LED_08_D_52_FISCAL_YEAR_CREATE_against_a_posting_dated_in_the_new_year_the_posting_finds_the_new_period_and_its_journal_entry_series_or_is_fiscal_period_not_found(bool yearFirst)
    {
        Guid item = await FiscalYearTestData.CreateItemAsync(_host, "FYR-POST", Milestone1GeneralLedgerFixture.TradeGoods, Ct);
        Guid draft = await FiscalYearTestData.DraftAsync(_host, item, "2027-02-15", "fyr-post", Ct);
        Gate gate = new();

        Task<CommandReply> create;
        Task<CommandReply> posting;
        if (yearFirst)
        {
            _host.FiscalYearSeam.AfterCompanyLock = (_, ct) => gate.HoldOnceAsync(ct);
            create = CreateAsync("2027", "fyr-post-year");
            await gate.WaitPausedAsync(Ct);
            // The posting's company row FOR SHARE (class 1b) waits behind FISCAL_YEAR.CREATE's FOR UPDATE.
            posting = FiscalYearTestData.PostAdjustmentAsync(_host, draft, "fyr-post", Ct);
            await _host.WaitForLockWaiterAsync(Ct);
            Assert.False(posting.IsCompleted);
        }
        else
        {
            _host.PostingLockSeam.AfterCompanyLock = (_, _, ct) => gate.HoldOnceAsync(ct);
            posting = FiscalYearTestData.PostAdjustmentAsync(_host, draft, "fyr-post", Ct);
            await gate.WaitPausedAsync(Ct);
            // The posting holds the company row FOR SHARE before its period read; FISCAL_YEAR.CREATE's FOR UPDATE waits.
            create = CreateAsync("2027", "fyr-post-year");
            await _host.WaitForLockWaiterAsync(Ct);
            Assert.False(create.IsCompleted);
        }

        gate.Release();
        CommandReply created = await create.WaitAsync(Patience, Ct);
        CommandReply posted = await posting.WaitAsync(Patience, Ct);

        Assert.True(created.Status == 200, created.Body);
        if (yearFirst)
        {
            Assert.True(posted.Status == 200, posted.Body);
            Guid period2 = created.Json!["periods"]![1]!["id"]!.GetValue<Guid>();
            Assert.Equal("JE2027-000001", await _host.ScalarAsync("SELECT entry_number FROM kernel.journal_entry WHERE fiscal_period_id = @period", Ct, ("period", period2)));
        }
        else
        {
            FiscalYearTestData.AssertRejected(posted, "R-LED-04", FiscalPeriodCodes.NotFound);
            Assert.Equal(0L, await _host.CountAsync("kernel.journal_entry", Ct));
        }

        Assert.Equal(0L, _host.Retries);
    }

    // ---- R-PP-05, D-71: a rule END and an ITEM.CREATE when the company had no period that is not Closed ---------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R_PP_05_D_71_P6_5_R_LED_08_FISCAL_YEAR_CREATE_against_a_rule_END_exactly_the_later_one_is_rejected_and_no_gap_is_left(bool yearFirst)
    {
        await FiscalYearTestData.CreateItemAsync(_host, "FYR-END", Milestone1GeneralLedgerFixture.TradeGoods, Ct);
        await FiscalYearTestData.CloseAllSe01PeriodsAsync(_db, Ct);
        Guid inventoryRule = Milestone1GeneralLedgerFixture.InventoryRuleId;
        Gate gate = new();

        Task<CommandReply> create;
        Task<CommandReply> end;
        if (yearFirst)
        {
            _host.FiscalYearSeam.AfterCompanyLock = (_, ct) => gate.HoldOnceAsync(ct);
            create = CreateAsync("2027", "fyr-end-year");
            await gate.WaitPausedAsync(Ct);
            // END's versioned update of its rule (class 1) passes; its company row FOR UPDATE (class 1b) waits.
            end = EndAsync(inventoryRule, "2027-06-01", "fyr-end");
            await _host.WaitForLockWaiterAsync(Ct);
            Assert.False(end.IsCompleted);
        }
        else
        {
            _host.PostingProfileRuleSeam.AfterLocks = (verb, _, ct) => verb == "END" ? gate.HoldOnceAsync(ct) : Task.CompletedTask;
            end = EndAsync(inventoryRule, "2027-06-01", "fyr-end");
            await gate.WaitPausedAsync(Ct);
            create = CreateAsync("2027", "fyr-end-year");
            await _host.WaitForLockWaiterAsync(Ct);
            Assert.False(create.IsCompleted);
        }

        gate.Release();
        CommandReply created = await create.WaitAsync(Patience, Ct);
        CommandReply ended = await end.WaitAsync(Patience, Ct);

        // The year first: END's check then sees the new Open periods and rejects. END first: with every period Closed END has an
        // empty horizon and commits, and the year's own check finds the gap.
        CommandReply winner = yearFirst ? created : ended;
        CommandReply loser = yearFirst ? ended : created;
        Assert.True(winner.Status == 200, winner.Body);
        FiscalYearTestData.AssertRejected(loser, PostingProfileIncomplete.RuleId, PostingProfileIncomplete.Code);
        Assert.Equal(yearFirst ? 2L : 1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.fiscal_year WHERE company_id = @id", Ct, ("id", Se01)));
        Assert.Empty(await FiscalYearTestData.GapsAsync(_host, Ct));
        Assert.Equal(0L, _host.Retries);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R_PP_05_D_71_P6_5_R_LED_08_FISCAL_YEAR_CREATE_against_ITEM_CREATE_in_a_group_no_rule_covers_exactly_the_later_one_is_rejected_and_no_gap_is_left(bool yearFirst)
    {
        string group = await FiscalYearTestData.CreateGroupAsync(_host, "FYRITEM", Ct);
        await FiscalYearTestData.CloseAllSe01PeriodsAsync(_db, Ct);
        Gate gate = new();

        Task<CommandReply> create;
        Task<CommandReply> item;
        if (yearFirst)
        {
            _host.FiscalYearSeam.AfterCompanyLock = (_, ct) => gate.HoldOnceAsync(ct);
            create = CreateAsync("2027", "fyr-item-year");
            await gate.WaitPausedAsync(Ct);
            // ITEM.CREATE's company row FOR SHARE (class 1b) waits behind FISCAL_YEAR.CREATE's FOR UPDATE.
            item = FiscalYearTestData.PostItemAsync(_host, "FYR-ITEM", group, "fyr-item", Ct);
            await _host.WaitForLockWaiterAsync(Ct);
            Assert.False(item.IsCompleted);
        }
        else
        {
            _host.ItemCreateSeam.AfterProfileCheck = (_, ct) => gate.HoldOnceAsync(ct);
            item = FiscalYearTestData.PostItemAsync(_host, "FYR-ITEM", group, "fyr-item", Ct);
            await gate.WaitPausedAsync(Ct);
            create = CreateAsync("2027", "fyr-item-year");
            await _host.WaitForLockWaiterAsync(Ct);
            Assert.False(create.IsCompleted);
        }

        gate.Release();
        CommandReply created = await create.WaitAsync(Patience, Ct);
        CommandReply itemCreated = await item.WaitAsync(Patience, Ct);

        CommandReply winner = yearFirst ? created : itemCreated;
        CommandReply loser = yearFirst ? itemCreated : created;
        Assert.True(winner.Status == 200, winner.Body);
        FiscalYearTestData.AssertRejected(loser, PostingProfileIncomplete.RuleId, PostingProfileIncomplete.Code);
        Assert.Equal(yearFirst ? 0L : 1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.item WHERE item_number = 'FYR-ITEM'", Ct));
        Assert.Empty(await FiscalYearTestData.GapsAsync(_host, Ct));
        Assert.Equal(0L, _host.Retries);
    }

    // ---- P6-21: the equal-prefix check of FISCAL_YEAR.CREATE against a JOURNAL_ENTRY template change ----------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task P6_21_R_DOC_01_R_LED_08_FISCAL_YEAR_CREATE_against_a_template_change_that_makes_its_prefix_equal_an_existing_one_exactly_one_succeeds_and_no_two_series_share_a_prefix(bool yearFirst)
    {
        // SE01's 2026 series has given a number (the counter as a posting leaves it; taking a number does not change the version,
        // P6-2), so its prefix JE2026- stays and a new template applies to later years only. The template JE20{fiscal_year}- with
        // year code 26 gives JE2026- again: the year sees the change only if it reads the template and the prefixes after the
        // company row lock that the template change also holds (RR-149).
        Guid series2026 = Milestone1NumberSeriesFixture.JournalEntrySeriesId;
        await _db.CleanupAsync($"UPDATE kernel.number_series SET next_number = 2 WHERE id = '{series2026}'", Ct);
        Gate gate = new();

        Task<CommandReply> create;
        Task<CommandReply> update;
        if (yearFirst)
        {
            _host.FiscalYearSeam.AfterCompanyLock = (_, ct) => gate.HoldOnceAsync(ct);
            create = CreateAsync("26", "fyr-prefix-year");
            await gate.WaitPausedAsync(Ct);
            // The template change's company row FOR UPDATE (class 1b) waits behind FISCAL_YEAR.CREATE's.
            update = TemplateAsync(series2026, "fyr-prefix-template");
            await _host.WaitForLockWaiterAsync(Ct);
            Assert.False(update.IsCompleted);
        }
        else
        {
            _host.NumberSeriesCommandSeam.AfterLocks = (verb, _, ct) => verb == "UPDATE" ? gate.HoldOnceAsync(ct) : Task.CompletedTask;
            update = TemplateAsync(series2026, "fyr-prefix-template");
            await gate.WaitPausedAsync(Ct);
            create = CreateAsync("26", "fyr-prefix-year");
            await _host.WaitForLockWaiterAsync(Ct);
            Assert.False(create.IsCompleted);
        }

        gate.Release();
        CommandReply created = await create.WaitAsync(Patience, Ct);
        CommandReply changed = await update.WaitAsync(Patience, Ct);

        if (yearFirst)
        {
            // The year copies the old template (JE26-); the 2026 series is then no longer the latest and keeps its template (P6-6).
            Assert.True(created.Status == 200, created.Body);
            FiscalYearTestData.AssertInvalid(changed, "prefix_template_not_allowed", "prefixTemplate");
            Assert.Equal("JE26-", await _host.ScalarAsync("SELECT s.prefix FROM kernel.number_series s JOIN kernel.fiscal_year y ON y.id = s.fiscal_year_id WHERE y.company_id = @id AND y.code = '26'", Ct, ("id", Se01)));
        }
        else
        {
            // The template change commits first; the year then reads JE20{fiscal_year}- and its prefix JE2026- is taken.
            Assert.True(changed.Status == 200, changed.Body);
            FiscalYearTestData.AssertRejected(created, "R-DOC-01", "number_series_prefix_taken");
            Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.fiscal_year WHERE company_id = @id", Ct, ("id", Se01)));
        }

        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM (SELECT prefix FROM kernel.number_series WHERE company_id = @id AND document_type = 'JOURNAL_ENTRY' GROUP BY prefix HAVING count(*) > 1) shared", Ct, ("id", Se01)));
        Assert.Equal(0L, _host.Retries);
    }

    // ---- R-MD-06: FISCAL_YEAR.CREATE racing COMPANY.UPDATE of fiscal_year_start_month ----------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R_MD_06_R_DOC_01_P6_5_R_LED_08_FISCAL_YEAR_CREATE_racing_COMPANY_UPDATE_of_fiscal_year_start_month_either_the_month_is_fixed_or_the_year_reads_the_new_month(bool yearFirst)
    {
        Guid company = await FiscalYearTestData.CreateCompanyAsync(_host, "FYRMD6", "556100-0701", Ct);
        object toJuly = FiscalYearTestData.CompanyUpdate("FYRMD6", "556100-0701", 7);
        Gate gate = new();

        Task<CommandReply> create;
        Task<CommandReply> update;
        if (yearFirst)
        {
            _host.FiscalYearSeam.AfterCompanyLock = (_, ct) => gate.HoldOnceAsync(ct);
            create = FirstYearAsync(company, "fyr-md06-year");
            await gate.WaitPausedAsync(Ct);
            // COMPANY.UPDATE's versioned update of the company row waits behind FISCAL_YEAR.CREATE's FOR UPDATE.
            update = _host.PostAsync(OrganisationBodies.CompanyUpdate(company), toJuly, "fyr-md06-update", ifMatch: "\"1\"", cancellationToken: Ct);
            await _host.WaitForLockWaiterAsync(Ct);
            Assert.False(update.IsCompleted);
        }
        else
        {
            _host.CompanyUpdateSeam.AfterVersionedUpdate = (_, ct) => gate.HoldOnceAsync(ct);
            update = _host.PostAsync(OrganisationBodies.CompanyUpdate(company), toJuly, "fyr-md06-update", ifMatch: "\"1\"", cancellationToken: Ct);
            await gate.WaitPausedAsync(Ct);
            // FISCAL_YEAR.CREATE's FOR UPDATE waits behind the uncommitted change of the month; it reads the month afterwards.
            create = FirstYearAsync(company, "fyr-md06-year");
            await _host.WaitForLockWaiterAsync(Ct);
            Assert.False(create.IsCompleted);
        }

        gate.Release();
        CommandReply created = await create.WaitAsync(Patience, Ct);
        CommandReply updated = await update.WaitAsync(Patience, Ct);

        if (yearFirst)
        {
            Assert.True(created.Status == 200, created.Body);
            FiscalYearTestData.AssertRejected(updated, "R-MD-06", "company_fiscal_year_start_month_fixed");
            Assert.Equal(1, await _host.ScalarAsync("SELECT fiscal_year_start_month FROM kernel.company WHERE id = @id", Ct, ("id", company)));
        }
        else
        {
            Assert.True(updated.Status == 200, updated.Body);
            // The calendar year ends before January, but the month is now July (P6-5: read after the lock).
            FiscalYearTestData.AssertRejected(created, "R-DOC-01", "fiscal_year_end_not_aligned");
            Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.fiscal_year WHERE company_id = @id", Ct, ("id", company)));
        }

        Assert.Equal(0L, _host.Retries);
    }

    // ---- helpers ---------------------------------------------------------------------------------------------------------

    private Task<CommandReply> CreateAsync(string code, string key) =>
        _host.PostAsync(FiscalYearTestData.Years, new { companyId = Se01, code }, key, cancellationToken: Ct);

    /// <summary>A calendar first year 2027, aligned with fiscal_year_start_month 1.</summary>
    private Task<CommandReply> FirstYearAsync(Guid company, string key) =>
        _host.PostAsync(FiscalYearTestData.Years, new { companyId = company, code = "2027", startDate = "2027-01-01", months = 12, journalEntryPrefixTemplate = "JE{fiscal_year}-", journalEntryPadding = 6 }, key, cancellationToken: Ct);

    private Task<CommandReply> TemplateAsync(Guid series, string key) =>
        _host.PostAsync($"/v1/kernel/number-series/{series}/update", new { prefixTemplate = "JE20{fiscal_year}-", padding = 6 }, key, ifMatch: "\"1\"", cancellationToken: Ct);

    private Task<CommandReply> EndAsync(Guid rule, string validTo, string key) =>
        _host.PostAsync($"/v1/kernel/posting-profile-rules/{rule}/end", new { validTo }, key, ifMatch: "\"1\"", cancellationToken: Ct);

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
