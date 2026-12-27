using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Organisation;
using static Themis.Integration.Tests.MasterData.LifecycleTestData;
using static Themis.Integration.Tests.Posting.ReversalTestData;

namespace Themis.Integration.Tests.Posting;

/// <summary>
/// The races of INVENTORY_ADJUSTMENT.REVERSE (milestone 2 step 9; R-LED-08, D-74, RR-138): it takes the same lock classes as POST,
/// so a second REVERSE waits on the document row, a period or item lifecycle command on the company row, a POST of the same
/// item on the cost state, and an account command on the account row the reversal copied. Each test holds one side at a seam
/// (docs/development/test-seams.md), proves that the other waits on a lock, releases it and checks both outcomes, every
/// invariant and that no command was retried (D-41).
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class ReversalRaceTests : IAsyncLifetime
{
    private const string February = "2026-02-10";
    private const string March = "2026-03-10";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;
    private ReversalTestData _data = null!;
    private SoftClosedPosters _posters = null!;

    public ReversalRaceTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _db.TruncateAsync(Ct);
        _host = await PipelineTestHost.StartAsync(_db);
        _data = new ReversalTestData(_db, _host, Ct);
        _posters = await SoftClosedPosters.CreateAsync(_db, Ct);
    }

    public async ValueTask DisposeAsync()
    {
        _host.PostingLockSeam.BeforeCompanyLock = null;
        _host.PostingLockSeam.AfterCompanyLock = null;
        _host.FiscalPeriodSeam.AfterLocks = null;
        _host.ItemCompanyLifecycleSeam.AfterLocks = null;
        _host.OrganisationLifecycleSeam.AfterLocks = null;
        _host.PostingFailures.AfterLedgerWrites = null;
        await _host.DisposeAsync();
        await _db.TruncateAsync(CancellationToken.None);
        await _posters.DisposeAsync();
    }

    // ---- RR-138: the accounts --------------------------------------------------------------------------------------

    [Theory]
    [InlineData("block")]
    [InlineData("deactivate")]
    public async Task RR_138_R_PP_03_a_reversal_holds_the_original_account_ACCOUNT_BLOCK_or_DEACTIVATE_waits_and_then_sees_the_reversals_lines(string verb)
    {
        (Guid account, Guid id) = await EndedAccountAsync(verb);
        Gate gate = new();
        _host.PostingFailures.AfterLedgerWrites = (_, _, ct) => gate.HoldAsync(ct);

        Task<CommandReply> reversal = _data.ReverseAsync(id, verb, March);
        await gate.Paused.WaitAsync(Wait, Ct);
        Task<CommandReply> command = AccountCommandAsync(account, verb);
        await _host.WaitForLockWaiterAsync(Ct);
        Assert.False(command.IsCompleted);

        gate.Release();
        CommandReply reversed = await reversal.WaitAsync(Wait, Ct);
        CommandReply changed = await command.WaitAsync(Wait, Ct);

        Assert.True(reversed.Status == 200, reversed.Body);
        if (verb == "block")
        {
            Assert.True(changed.Status == 200, changed.Body);
        }
        else
        {
            // The balance was 0 before the reversal and is not after it (D-69).
            Assert.Equal((422, "R-DOC-01", "account_balance_not_zero"), (changed.Status, changed.RuleId, changed.Code));
        }

        await AssertCleanAsync();
    }

    [Theory]
    [InlineData(MasterDataStatus.Blocked)]
    [InlineData(MasterDataStatus.Inactive)]
    public async Task RR_138_D_56_the_account_change_comes_first_the_reversal_waits_on_the_account_row_and_passes_a_Blocked_one_and_refuses_an_Inactive_one(MasterDataStatus status)
    {
        (Guid account, Guid id) = await EndedAccountAsync("first");
        await using HeldStatus held = await AccountTestData.HoldStatusAsync(_db, account, status, Ct);

        // The reversal has no earlier read of the status: the one under its FOR SHARE decides.
        Task<CommandReply> reversal = _data.ReverseAsync(id, "first", March);
        await _host.WaitForLockWaiterAsync(Ct);
        Assert.False(reversal.IsCompleted);
        await held.CommitAsync(Ct);
        CommandReply reversed = await reversal.WaitAsync(Wait, Ct);

        if (status == MasterDataStatus.Blocked)
        {
            Assert.True(reversed.Status == 200, reversed.Body);
        }
        else
        {
            await _data.AssertRefusedAsync(reversed, id, "R-PP-03", "account_inactive", line: 1);
        }

        await AssertCleanAsync();
    }

    [Theory]
    [InlineData("block")]
    [InlineData("deactivate")]
    public async Task RR_138_after_ACCOUNT_BLOCK_or_DEACTIVATE_by_command_the_reversal_passes_or_is_refused(string verb)
    {
        (Guid account, Guid id) = await EndedAccountAsync("done-" + verb);
        CommandReply changed = await AccountCommandAsync(account, verb);
        Assert.True(changed.Status == 200, changed.Body);

        CommandReply reversed = await _data.ReverseAsync(id, "done", March);

        if (verb == "block")
        {
            Assert.True(reversed.Status == 200, reversed.Body);
        }
        else
        {
            await _data.AssertRefusedAsync(reversed, id, "R-PP-03", "account_inactive", line: 1);
        }

        await AssertCleanAsync();
    }

    // ---- the document row ------------------------------------------------------------------------------------------

    [Fact]
    public async Task R_LED_08_R_API_02_a_second_REVERSE_of_the_same_document_waits_on_its_row_and_is_then_412_and_one_reversal_exists()
    {
        Guid item = await _data.ItemAsync("RACE-TWICE");
        Guid id = await _data.PostedAsync("twice", Line(1, item, "10", "1.00"));
        Gate gate = new();
        _host.PostingLockSeam.BeforeCompanyLock = (_, _, ct) => gate.HoldAsync(ct);

        Task<CommandReply> first = _data.ReverseAsync(id, "twice-a");
        await gate.Paused.WaitAsync(Wait, Ct);
        _host.PostingLockSeam.BeforeCompanyLock = null;
        Task<CommandReply> second = _data.ReverseAsync(id, "twice-b");
        await _host.WaitForLockWaiterAsync(Ct);
        Assert.False(second.IsCompleted);

        gate.Release();
        CommandReply won = await first.WaitAsync(Wait, Ct);
        CommandReply lost = await second.WaitAsync(Wait, Ct);

        Assert.True(won.Status == 200, won.Body);
        Assert.Equal((412, "version_stale"), (lost.Status, lost.Code));
        Assert.Equal(2, (await _data.EntriesAsync(id)).Count);
        await AssertCleanAsync();
    }

    // ---- the cost state --------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R_LED_08_R_INV_03_a_REVERSE_and_a_POST_that_want_the_same_stock_run_one_after_the_other_and_the_second_is_refused(bool reversalFirst)
    {
        Guid item = await _data.ItemAsync("RACE-STOCK");
        Guid id = await _data.PostedAsync("stock", Line(1, item, "10", "1.00"));
        Guid draft = await _data.DraftAsync("stock-use", [Line(1, item, "-10")]);
        Gate gate = new();
        _host.PostingFailures.AfterLedgerWrites = (_, _, ct) => gate.HoldAsync(ct);
        Task<CommandReply> Reverse() => _data.ReverseAsync(id, "stock");
        Task<CommandReply> Post() => _data.MasterData.PostAsync(draft, "stock-use-post");

        Task<CommandReply> first = reversalFirst ? Reverse() : Post();
        await gate.Paused.WaitAsync(Wait, Ct);
        Task<CommandReply> second = reversalFirst ? Post() : Reverse();
        await _host.WaitForLockWaiterAsync(Ct);
        Assert.False(second.IsCompleted);

        gate.Release();
        CommandReply won = await first.WaitAsync(Wait, Ct);
        CommandReply lost = await second.WaitAsync(Wait, Ct);

        Assert.True(won.Status == 200, won.Body);
        Assert.Equal((422, "R-INV-03", "stock_insufficient"), (lost.Status, lost.RuleId, lost.Code));
        Assert.Equal((0m, 0m), ((await _data.CostStateAsync(item)).Quantity, (await _data.CostStateAsync(item)).Value));
        await AssertCleanAsync();
    }

    // ---- the company row -------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R_LED_04_I_06_P6_1_a_REVERSE_into_a_SoftClosed_period_against_its_CLOSE_is_in_the_closed_period_or_refused(bool reversalFirst)
    {
        string poster = await _posters.AddPosterAsync(Milestone1OrganisationFixture.CompanyId, Ct);
        Guid item = await _data.ItemAsync("RACE-CLOSE");
        await _data.PostedOnAsync("close-stock", February, Line(1, item, "10", "4.00"));
        Guid id = await _data.PostedOnAsync("close", February, Line(1, item, "10", "2.00"));
        Assert.Equal(200, (await _data.PeriodAsync(2, "soft-close", 1)).Status);
        Gate gate = new();
        Task<CommandReply> Reverse() => _data.ReverseAsync(id, "close", "2026-02-20", subject: poster);
        Task<CommandReply> Close() => _data.PeriodAsync(2, "close", 2);
        if (reversalFirst)
        {
            _host.PostingLockSeam.AfterCompanyLock = (_, _, ct) => gate.HoldAsync(ct);
        }
        else
        {
            _host.FiscalPeriodSeam.AfterLocks = (_, _, ct) => gate.HoldAsync(ct);
        }

        Task<CommandReply> first = reversalFirst ? Reverse() : Close();
        await gate.Paused.WaitAsync(Wait, Ct);
        Task<CommandReply> second = reversalFirst ? Close() : Reverse();
        await _host.WaitForLockWaiterAsync(Ct);
        Assert.False(second.IsCompleted);

        gate.Release();
        CommandReply reversed = await (reversalFirst ? first : second).WaitAsync(Wait, Ct);
        CommandReply closed = await (reversalFirst ? second : first).WaitAsync(Wait, Ct);

        // CLOSE compares the ledgers with the reversal in them (I-06), or the reversal finds the period Closed.
        Assert.True(closed.Status == 200, closed.Body);
        if (reversalFirst)
        {
            Assert.True(reversed.Status == 200, reversed.Body);
        }
        else
        {
            await _data.AssertRefusedAsync(reversed, id, "R-LED-04", "fiscal_period_not_open");
        }

        await AssertCleanAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R_LED_08_P7_1_a_REVERSE_that_brings_stock_back_against_ITEM_COMPANY_DEACTIVATE_leaves_no_stock_on_an_Inactive_item(bool reversalFirst)
    {
        (Guid item, Guid row) = await _data.MasterData.ItemAsync("RACE-ITEM");
        await _data.PostedAsync("item-in", Line(1, item, "10", "1.00"));
        Guid id = await _data.PostedAsync("item-out", Line(1, item, "-10"));
        Gate gate = new();
        Task<CommandReply> Reverse() => _data.ReverseAsync(id, "item");
        Task<CommandReply> Deactivate() => _data.MasterData.ItemCompanyAsync(row, "deactivate", 1, "item-deactivate");
        if (reversalFirst)
        {
            _host.PostingLockSeam.AfterCompanyLock = (_, _, ct) => gate.HoldAsync(ct);
        }
        else
        {
            _host.ItemCompanyLifecycleSeam.AfterLocks = (_, _, ct) => gate.HoldAsync(ct);
        }

        Task<CommandReply> first = reversalFirst ? Reverse() : Deactivate();
        await gate.Paused.WaitAsync(Wait, Ct);
        Task<CommandReply> second = reversalFirst ? Deactivate() : Reverse();
        await _host.WaitForLockWaiterAsync(Ct);
        Assert.False(second.IsCompleted);

        gate.Release();
        CommandReply won = await first.WaitAsync(Wait, Ct);
        CommandReply lost = await second.WaitAsync(Wait, Ct);

        Assert.True(won.Status == 200, won.Body);
        if (reversalFirst)
        {
            Assert.Equal((422, "stock_on_hand"), (lost.Status, lost.Code));
        }
        else
        {
            await _data.AssertRefusedAsync(lost, id, "R-DOC-01", "item_not_active", line: 1);
        }

        await AssertCleanAsync();
    }

    [Theory]
    [InlineData("warehouse", true)]
    [InlineData("warehouse", false)]
    [InlineData("company", true)]
    [InlineData("company", false)]
    public async Task RR_149_R_LED_08_P7_2_P7_7_a_REVERSE_that_brings_stock_back_against_WAREHOUSE_or_COMPANY_DEACTIVATE_leaves_no_stock_behind_an_Inactive_one(string what, bool reversalFirst)
    {
        (Guid item, _) = await _data.MasterData.ItemAsync("RACE-ORG");
        Guid warehouse = await _data.MasterData.WarehouseAsync("W2");
        await _data.PostedAsync("org-in", Line(1, item, "10", "1.00", warehouse));
        Guid id = await _data.PostedAsync("org-out", Line(1, item, "-10", warehouse: warehouse));
        Gate gate = new();
        Task<CommandReply> Reverse() => _data.ReverseAsync(id, "org");
        Task<CommandReply> Deactivate() => what == "company" ? _data.MasterData.CompanyCommandAsync(Se01, "deactivate", 1, "org-deactivate") : _data.MasterData.WarehouseCommandAsync(warehouse, "deactivate", 1, "org-deactivate");
        if (reversalFirst)
        {
            _host.PostingLockSeam.AfterCompanyLock = (_, _, ct) => gate.HoldAsync(ct);
        }
        else
        {
            _host.OrganisationLifecycleSeam.AfterLocks = (_, _, _, ct) => gate.HoldAsync(ct);
        }

        Task<CommandReply> first = reversalFirst ? Reverse() : Deactivate();
        await gate.Paused.WaitAsync(Wait, Ct);
        Task<CommandReply> second = reversalFirst ? Deactivate() : Reverse();
        await _host.WaitForLockWaiterAsync(second, "REVERSE and DEACTIVATE do not meet on the company row (R-LED-08)", Ct);
        Assert.False(second.IsCompleted);

        gate.Release();
        CommandReply won = await first.WaitAsync(Wait, Ct);
        CommandReply lost = await second.WaitAsync(Wait, Ct);

        Assert.True(won.Status == 200, won.Body);
        if (reversalFirst)
        {
            Assert.Equal((422, "R-DOC-01", "stock_on_hand"), (lost.Status, lost.RuleId, lost.Code));
        }
        else if (what == "company")
        {
            await _data.AssertRefusedAsync(lost, id, "R-DOC-01", "company_not_active");
        }
        else
        {
            await _data.AssertRefusedAsync(lost, id, "R-DOC-01", "warehouse_not_active", line: 1);
        }

        await AssertCleanAsync();
    }

    // ---- helpers ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// A posted adjustment whose account no active posting profile rule names any more, so ACCOUNT.BLOCK and DEACTIVATE can reach
    /// their locks (R-PP-05): its rule ended with February, January and February are Closed, and a second adjustment brought the
    /// account's balance back to 0. Returns the account and that second, outbound adjustment.
    /// </summary>
    private async Task<(Guid Account, Guid Adjustment)> EndedAccountAsync(string key)
    {
        (Guid account, _) = await AccountTestData.CreateAccountAsync(_host, "4995", cancellationToken: Ct);
        (Guid item, Guid rule, _) = await _data.ItemWithOwnAccountAsync(key, account);
        await _data.PostedOnAsync(key + "-in", February, Line(1, item, "10", "1.00"));
        Guid id = await _data.PostedOnAsync(key + "-out", February, Line(1, item, "-10"));
        CommandReply ended = await _data.EndRuleAsync(rule, "2026-03-01", key);
        Assert.True(ended.Status == 200, ended.Body);
        await _data.ClosePeriodAsync(2);
        return (account, id);
    }

    private Task<CommandReply> AccountCommandAsync(Guid account, string verb) =>
        _host.PostAsync(AccountTestData.Lifecycle(account, verb), verb == "block" ? new { reason = "Replaced" } : null, $"account-{verb}", ifMatch: "\"1\"", cancellationToken: Ct);

    private async Task AssertCleanAsync()
    {
        await _data.AssertInvariantsAsync();
        Assert.Equal(0L, _host.Retries);
    }
}
