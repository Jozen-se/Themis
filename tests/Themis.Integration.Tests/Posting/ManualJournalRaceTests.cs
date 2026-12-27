using Themis.Integration.Tests.MasterData;
using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Organisation;
using static Themis.Integration.Tests.MasterData.LifecycleTestData;
using static Themis.Integration.Tests.Posting.ManualJournalTestData;

namespace Themis.Integration.Tests.Posting;

/// <summary>
/// The races of MANUAL_JOURNAL (milestone 2 step 11; P11-7, R-LED-08, D-69, D-75): POST and REVERSE take the document row, the company
/// row, the accounts of their lines FOR SHARE and last the number series. Each test holds one side at an existing seam or behind a
/// table lock (docs/development/test-seams.md), proves that the other waits on a lock where the design makes it wait, releases it and
/// checks both outcomes, every invariant and that no command was retried (D-41).
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class ManualJournalRaceTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;
    private ManualJournalTestData _data = null!;
    private SoftClosedPosters _posters = null!;

    public ManualJournalRaceTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _db.TruncateAsync(Ct);
        _host = await PipelineTestHost.StartAsync(_db);
        _data = new ManualJournalTestData(_db, _host, Ct);
        _posters = await SoftClosedPosters.CreateAsync(_db, Ct);
    }

    public async ValueTask DisposeAsync()
    {
        _host.PostingLockSeam.AfterCompanyLock = null;
        _host.CompanyUpdateSeam.AfterVersionedUpdate = null;
        _host.OrganisationLifecycleSeam.AfterLocks = null;
        _host.FiscalPeriodSeam.AfterLocks = null;
        _host.PostingFailures.AfterLedgerWrites = null;
        await _host.DisposeAsync();
        await _db.TruncateAsync(CancellationToken.None);
        await _posters.DisposeAsync();
    }

    // ---- the account rows ------------------------------------------------------------------------------------------

    /// <summary>
    /// POST first: it holds the accounts FOR SHARE until it commits, so the account command waits. BLOCK then succeeds, DEACTIVATE sees
    /// the balance and UPDATE of the control flag the journal line (R-MD-06), so I-17 holds.
    /// </summary>
    [Theory]
    [InlineData("block", null)]
    [InlineData("deactivate", "account_balance_not_zero")]
    [InlineData("control", "account_control_fixed")]
    public async Task R_LED_08_D_69_R_ACC_01_P11_7_an_account_command_waits_for_the_POST_that_holds_its_account_and_then_decides_on_the_posted_line(string command, string? refusal)
    {
        (Guid debit, Guid credit) = await _data.AccountsAsync();
        Guid id = await _data.DraftAsync("account", Pair(debit, credit));

        (CommandReply posted, CommandReply changed) = await RaceAsync(HoldAfterWrites, () => _data.PostAsync(id, "account"), () => AccountCommandAsync(debit, command));

        Assert.True(posted.Status == 200, posted.Body);
        Assert.Equal((refusal is null ? 200 : 422, refusal), (changed.Status, changed.Code));
        await AssertCleanAsync();
    }

    /// <summary>
    /// The account command first: it holds its account row and waits at its audit insert behind a table lock; POST waits on the account
    /// row and then decides on what the command committed (P11-5, P11-7).
    /// </summary>
    [Theory]
    [InlineData("block", "R-DOC-01", "account_not_active")]
    [InlineData("control", "R-ACC-01", "control_account_not_allowed")]
    public async Task R_LED_08_D_69_R_ACC_01_P11_7_POST_waits_for_the_ACCOUNT_BLOCK_or_UPDATE_that_holds_its_account_and_is_then_refused(string command, string ruleId, string code)
    {
        (Guid debit, Guid credit) = await _data.AccountsAsync();
        Guid id = await _data.DraftAsync("account", Pair(debit, credit));
        await using HeldStatus held = await LifecycleTestData.HoldAsync(_db, "LOCK TABLE kernel.audit_event IN EXCLUSIVE MODE", Ct);
        Task<CommandReply> changing = AccountCommandAsync(debit, command);
        await _host.WaitForLockWaiterAsync(Ct);
        Task<CommandReply> posting = _data.PostAsync(id, "account");
        await WaitForLockWaitersAsync(2);
        Assert.False(changing.IsCompleted);
        Assert.False(posting.IsCompleted);
        await held.CommitAsync(Ct);

        CommandReply changed = await changing.WaitAsync(Wait, Ct);
        Assert.True(changed.Status == 200, changed.Body);
        await _data.AssertRefusedAsync(await posting.WaitAsync(Wait, Ct), id, ruleId, code, line: 1);
        Assert.Equal((1L, 1L), await _data.NextNumbersAsync());
        await AssertCleanAsync();
    }

    /// <summary>
    /// ACCOUNT.DEACTIVATE first, held at its rule guard after it took the account row: the draft that POST wants to post refuses the
    /// deactivation (P11-12), and POST, which waited, posts.
    /// </summary>
    [Fact]
    public async Task R_LED_08_P11_7_P11_12_ACCOUNT_DEACTIVATE_that_holds_the_account_first_is_refused_by_the_draft_and_the_waiting_POST_posts()
    {
        (Guid debit, Guid credit) = await _data.AccountsAsync();
        Guid id = await _data.DraftAsync("deactivate", Pair(debit, credit));
        await using HeldStatus held = await LifecycleTestData.HoldAsync(_db, "LOCK TABLE kernel.posting_profile_rule IN ACCESS EXCLUSIVE MODE", Ct);
        Task<CommandReply> deactivating = AccountCommandAsync(debit, "deactivate");
        await _host.WaitForLockWaiterAsync(Ct);
        Task<CommandReply> posting = _data.PostAsync(id, "deactivate");
        await WaitForLockWaitersAsync(2);
        Assert.False(posting.IsCompleted);
        await held.CommitAsync(Ct);

        CommandReply refused = await deactivating.WaitAsync(Wait, Ct);
        Assert.Equal((422, "R-DOC-01", "open_documents"), (refused.Status, refused.RuleId, refused.Code));
        CommandReply posted = await posting.WaitAsync(Wait, Ct);
        Assert.True(posted.Status == 200, posted.Body);
        await AssertCleanAsync();
    }

    /// <summary>A deactivation the draft did not hold off, as after the crossing P11-12 leaves open, set through the account status seam: POST waits and is refused.</summary>
    [Fact]
    public async Task R_LED_08_D_69_P11_5_POST_waits_for_a_deactivation_that_holds_its_account_and_is_then_refused_with_account_not_active()
    {
        (Guid debit, Guid credit) = await _data.AccountsAsync();
        Guid id = await _data.DraftAsync("inactive", Pair(debit, credit));
        await using HeldStatus held = await AccountTestData.HoldStatusAsync(_db, credit, MasterDataStatus.Inactive, Ct);
        Task<CommandReply> posting = _data.PostAsync(id, "inactive");
        await _host.WaitForLockWaiterAsync(Ct);
        Assert.False(posting.IsCompleted);
        await held.CommitAsync(Ct);

        await _data.AssertRefusedAsync(await posting.WaitAsync(Wait, Ct), id, "R-DOC-01", "account_not_active", line: 2);
        await AssertCleanAsync();
    }

    // ---- the company row -------------------------------------------------------------------------------------------

    /// <summary>
    /// The period command takes the company row FOR UPDATE and POST FOR SHARE (P6-1). SOFT_CLOSE races the clerk; CLOSE races a poster
    /// with FISCAL_PERIOD.POST_SOFT_CLOSED, since a period is SoftClosed before it is Closed.
    /// </summary>
    [Theory]
    [InlineData("soft-close", true, null)]
    [InlineData("soft-close", false, "fiscal_period_soft_closed")]
    [InlineData("close", true, null)]
    [InlineData("close", false, "fiscal_period_not_open")]
    public async Task R_LED_04_P6_1_R_LED_08_POST_against_FISCAL_PERIOD_SOFT_CLOSE_and_CLOSE_posts_before_the_period_command_or_is_refused_after_it(string verb, bool postFirst, string? refusal)
    {
        (Guid debit, Guid credit) = await _data.AccountsAsync();
        Guid id = Id(await _data.CreateAsync("period", Pair(debit, credit), "2026-02-20"));
        string poster = TestUsers.ClerkSubject;
        if (verb == "close")
        {
            poster = await _posters.AddPosterAsync(Se01, Ct);
            await _data.GrantPosterAsync(poster);
            Assert.Equal(200, (await _data.Adjustments.PeriodAsync(2, "soft-close", 1)).Status);
        }

        Task<CommandReply> Post() => _data.PostAsync(id, "period", subject: poster);
        Task<CommandReply> Period() => _data.Adjustments.PeriodAsync(2, verb, verb == "close" ? 2 : 1);
        (CommandReply first, CommandReply second) = await RaceAsync(postFirst ? HoldAfterCompanyLock : HoldPeriod, postFirst ? Post : Period, postFirst ? Period : Post);

        Assert.True(first.Status == 200, first.Body);
        if (refusal is null)
        {
            Assert.True(second.Status == 200, second.Body);
            Assert.Single(await _data.EntriesAsync(id));
        }
        else
        {
            await _data.AssertRefusedAsync(second, id, "R-LED-04", refusal);
        }

        await AssertCleanAsync();
    }

    /// <summary>
    /// COMPANY.DEACTIVATE is refused with a Draft in the company, so when it comes first the draft is created while it is held, after
    /// its guards ran, as in the other documents' race tests.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task P7_7_P11_5_R_DOC_01_POST_against_COMPANY_DEACTIVATE_posts_before_it_or_is_refused_with_company_not_active(bool postFirst)
    {
        (Guid debit, Guid credit) = await _data.AccountsAsync();
        Guid id = postFirst ? await _data.DraftAsync("company", Pair(debit, credit)) : Guid.Empty;
        Task<CommandReply> Deactivate() => _data.MasterData.CompanyCommandAsync(Se01, "deactivate", 1, "mj-race-company");
        async Task<CommandReply> DraftAndPostAsync()
        {
            id = await _data.DraftAsync("company", Pair(debit, credit));
            return await _data.PostAsync(id, "company");
        }

        (CommandReply first, CommandReply second) = postFirst
            ? await RaceAsync(HoldAfterCompanyLock, () => _data.PostAsync(id, "company"), Deactivate)
            : await RaceAsync(HoldCompany, Deactivate, DraftAndPostAsync);

        Assert.True(first.Status == 200, first.Body);
        if (postFirst)
        {
            // The deactivation decides after the posting: the document is no longer a Draft and holds nothing off.
            Assert.True(second.Status == 200, second.Body);
            Assert.Single(await _data.EntriesAsync(id));
        }
        else
        {
            await _data.AssertRefusedAsync(second, id, "R-DOC-01", "company_not_active");
        }

        await AssertCleanAsync();
    }

    /// <summary>
    /// The first manual journal of a company without rules fixes its chart (R-MD-06), and the chart POST decides on comes from the
    /// company row it locks (P11-7): the change that comes second is refused, and so is the POST that comes second.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R_MD_06_D_65_P11_7_R_LED_08_the_first_POST_of_a_company_against_COMPANY_UPDATE_of_its_chart_of_accounts(bool postFirst)
    {
        Guid company = await _data.CompanyWithoutRulesAsync();
        Guid chart = await _data.OtherChartAsync();
        (Guid debit, Guid credit) = await _data.AccountsAsync();
        Guid id = Id(await _data.CreateAsync("chart", Pair(debit, credit), company: company));
        Task<CommandReply> Post() => _data.PostAsync(id, "chart");
        Task<CommandReply> Change() => _data.SetChartAsync(company, chart, "race");

        (CommandReply first, CommandReply second) = await RaceAsync(postFirst ? HoldAfterCompanyLock : HoldCompanyUpdate, postFirst ? Post : Change, postFirst ? Change : Post, "POST and COMPANY.UPDATE do not meet on the company row (R-LED-08, P11-7)");

        Assert.True(first.Status == 200, first.Body);
        if (postFirst)
        {
            Assert.Equal((422, "R-MD-06", "company_chart_of_accounts_fixed"), (second.Status, second.RuleId, second.Code));
            Assert.Single(await _data.EntriesAsync(id));
        }
        else
        {
            await _data.AssertRefusedAsync(second, id, "R-DOC-01", "account_other_chart", line: 1);
        }

        await AssertCleanAsync();
    }

    // ---- the number series -----------------------------------------------------------------------------------------

    [Fact]
    public async Task R_DOC_07_R_LED_08_I_09_two_POSTs_of_one_fiscal_year_take_their_gapless_numbers_one_after_the_other()
    {
        (Guid debit, Guid credit) = await _data.AccountsAsync();
        Guid one = await _data.DraftAsync("one", Pair(debit, credit));
        Guid two = await _data.DraftAsync("two", Pair(credit, debit));

        (CommandReply first, CommandReply second) = await RaceAsync(HoldAfterWrites, () => _data.PostAsync(one, "one"), () => _data.PostAsync(two, "two"));

        Assert.True(first.Status == 200 && second.Status == 200, first.Body + second.Body);
        Assert.Equal(("MJ2026-000001", "MJ2026-000002"), (Field(first.Json!, "documentNumber"), Field(second.Json!, "documentNumber")));
        Assert.Equal((3L, 3L), await _data.NextNumbersAsync());
        await AssertCleanAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R_LED_08_P11_7_a_POST_and_an_inventory_adjustment_on_the_same_account_run_one_after_the_other_without_a_deadlock(bool journalFirst)
    {
        Guid shared = Themis.Kernel.Posting.Milestone1GeneralLedgerFixture.AdjustmentAccountId;
        Guid credit = await _data.AccountAsync("2990", "Liability");
        Guid journal = await _data.DraftAsync("mixed", Pair(shared, credit));
        Guid item = await _data.Adjustments.ItemAsync("MJ-RACE");
        Guid adjustment = await _data.Adjustments.DraftAsync("mj-race", [ReversalTestData.Line(1, item, "10", "2.00")]);
        Task<CommandReply> Journal() => _data.PostAsync(journal, "mixed");
        Task<CommandReply> Adjust() => _data.MasterData.PostAsync(adjustment, "mj-race-adjust");

        (CommandReply first, CommandReply second) = await RaceAsync(HoldAfterWrites, journalFirst ? Journal : Adjust, journalFirst ? Adjust : Journal);

        Assert.True(first.Status == 200 && second.Status == 200, first.Body + second.Body);
        Assert.Equal((2L, 3L), await _data.NextNumbersAsync());
        await AssertCleanAsync();
    }

    // ---- the document row ------------------------------------------------------------------------------------------

    /// <summary>
    /// The state machine reads the committed status before lock class 1, as for the other documents, so neither side can wait for the
    /// other: while POST is held the document is a Draft to REVERSE, and while REVERSE is held it is Posted to a second POST.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R_DOC_01_R_LED_08_POST_and_REVERSE_of_the_same_journal_while_the_other_is_held_the_second_is_refused_at_once(bool postFirst)
    {
        (Guid debit, Guid credit) = await _data.AccountsAsync();
        Guid id = postFirst ? await _data.DraftAsync("doc", Pair(debit, credit)) : await _data.PostedAsync("doc", Pair(debit, credit));
        Gate gate = HoldAfterWrites();

        Task<CommandReply> held = postFirst ? _data.PostAsync(id, "doc-held") : _data.ReverseAsync(id, "doc-held");
        await gate.Paused.WaitAsync(Wait, Ct);
        CommandReply refused = await (postFirst ? _data.ReverseAsync(id, "doc-second", version: 1) : _data.PostAsync(id, "doc-second", version: 2)).WaitAsync(Wait, Ct);
        Assert.False(held.IsCompleted);
        gate.Release();
        CommandReply won = await held.WaitAsync(Wait, Ct);

        Assert.True(won.Status == 200, won.Body);
        Assert.Equal((422, "R-DOC-01", "transition_not_allowed"), (refused.Status, refused.RuleId, refused.Code));
        Assert.Equal(postFirst ? 1 : 2, (await _data.EntriesAsync(id)).Count);
        await AssertCleanAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R_LED_08_R_API_02_a_second_POST_or_REVERSE_of_the_same_journal_waits_on_its_row_and_is_then_412(bool post)
    {
        (Guid debit, Guid credit) = await _data.AccountsAsync();
        Guid id = post ? await _data.DraftAsync("twice", Pair(debit, credit)) : await _data.PostedAsync("twice", Pair(debit, credit));
        Task<CommandReply> Run(string key) => post ? _data.PostAsync(id, key) : _data.ReverseAsync(id, key);

        (CommandReply won, CommandReply lost) = await RaceAsync(HoldAfterWrites, () => Run("twice-1"), () => Run("twice-2"));

        Assert.True(won.Status == 200, won.Body);
        Assert.Equal((412, "version_stale"), (lost.Status, lost.Code));
        Assert.Equal(post ? 1 : 2, (await _data.EntriesAsync(id)).Count);
        await AssertCleanAsync();
    }

    // ---- helpers ---------------------------------------------------------------------------------------------------

    private Task<CommandReply> AccountCommandAsync(Guid account, string command) =>
        command == "control" ? _data.MakeControlAsync(account) : _data.AccountCommandAsync(account, command);

    /// <summary>Runs the first command into the seam <paramref name="hold"/> sets, starts the second, proves that it waits on a lock, and lets both finish.</summary>
    private async Task<(CommandReply First, CommandReply Second)> RaceAsync(Func<Gate> hold, Func<Task<CommandReply>> first, Func<Task<CommandReply>> second, string missingLock = "A lock of R-LED-08 is missing")
    {
        Gate gate = hold();
        Task<CommandReply> held = first();
        await gate.Paused.WaitAsync(Wait, Ct);
        Task<CommandReply> waiting = second();
        await _host.WaitForLockWaiterAsync(waiting, missingLock, Ct);
        Assert.False(held.IsCompleted);
        Assert.False(waiting.IsCompleted);

        gate.Release();
        return (await held.WaitAsync(Wait, Ct), await waiting.WaitAsync(Wait, Ct));
    }

    private async Task WaitForLockWaitersAsync(long count)
    {
        for (int attempt = 0; attempt < 600; attempt++)
        {
            if ((long)(await _host.ScalarAsync("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'", Ct))! >= count)
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(25), Ct);
        }

        Assert.Fail($"Fewer than {count} backends waited on a lock within 15 seconds.");
    }

    private Gate HoldAfterWrites()
    {
        Gate gate = new();
        _host.PostingFailures.AfterLedgerWrites = (_, _, ct) => gate.HoldAsync(ct);
        return gate;
    }

    private Gate HoldAfterCompanyLock()
    {
        Gate gate = new();
        _host.PostingLockSeam.AfterCompanyLock = (_, _, ct) => gate.HoldAsync(ct);
        return gate;
    }

    private Gate HoldCompany()
    {
        Gate gate = new();
        _host.OrganisationLifecycleSeam.AfterLocks = (_, _, _, ct) => gate.HoldAsync(ct);
        return gate;
    }

    private Gate HoldCompanyUpdate()
    {
        Gate gate = new();
        _host.CompanyUpdateSeam.AfterVersionedUpdate = (_, ct) => gate.HoldAsync(ct);
        return gate;
    }

    private Gate HoldPeriod()
    {
        Gate gate = new();
        _host.FiscalPeriodSeam.AfterLocks = (_, _, ct) => gate.HoldAsync(ct);
        return gate;
    }

    private async Task AssertCleanAsync()
    {
        await _data.AssertInvariantsAsync();
        Assert.Equal(0L, _host.Retries);
    }
}
