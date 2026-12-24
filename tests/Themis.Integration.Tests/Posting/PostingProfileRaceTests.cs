using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Organisation;
using Themis.Kernel.Posting;
using static Themis.Integration.Tests.Organisation.AccountTestData;

namespace Themis.Integration.Tests.Posting;

/// <summary>
/// The race tests of milestone 2 step 5 (RR-150, P5-16, P5-19; D-69, D-71; Lock order, class 1b and "Before last"): a rule
/// command against an account command, rule commands and item creations against each other, and postings against rule
/// commands, each in both orders. One side is held at its test seam (the rule seam after all its locks, the item create seam
/// after the profile check, the posting hook after the ledger writes, or a raw transaction left open), the other is started
/// and proven to wait on a lock (pg_locks through pg_stat_activity, never a fixed sleep), then the first is released and
/// both outcomes are asserted, with no whole-command retry (D-41).
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class PostingProfileRaceTests : IAsyncLifetime
{
    private const string Rules = "/v1/kernel/posting-profile-rules";
    private const string Groups = "/v1/kernel/item-posting-groups";
    private const string Items = "/v1/kernel/items";
    private const string Adjustments = "/v1/kernel/inventory-adjustments";
    private const string June = "2026-06-15";
    private const string Inventory = AccountRoles.Inventory;
    private const string Adjustment = AccountRoles.InventoryAdjustment;
    private const string TradeGoods = Milestone1GeneralLedgerFixture.TradeGoods;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private static readonly Guid Inventory1460 = Milestone1GeneralLedgerFixture.InventoryAccountId;
    private static readonly Guid TestAdj = Milestone1GeneralLedgerFixture.AdjustmentAccountId;
    private static readonly Guid Warehouse = Milestone1OrganisationFixture.WarehouseId;

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;

    public PostingProfileRaceTests(PostgresFixture db)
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
        _host.PostingProfileRuleSeam.AfterLocks = null;
        _host.ItemCreateSeam.AfterProfileCheck = null;
        _host.PostingFailures.AfterLedgerWrites = null;
        await _host.DisposeAsync();
        // Review of pull request 85: leave the shared database as the fixture seeded it for the classes that do not truncate first.
        await _db.TruncateAsync(CancellationToken.None);
    }

    // ---- RR-150: a rule CREATE against ACCOUNT.BLOCK (D-69) ----

    [Fact]
    public async Task RR_150_D_69_R_PP_07_order_A_a_held_block_of_the_account_makes_CREATE_wait_on_its_FOR_SHARE_and_CREATE_is_then_422_account_not_active()
    {
        (Guid account, _) = await CreateAccountAsync(_host, "6971", cancellationToken: Ct);
        // The account status seam stands in for ACCOUNT.BLOCK, which has no pause point: the same row update, held open.
        await using HeldStatus held = await HoldStatusAsync(_db, account, MasterDataStatus.Blocked, Ct);

        Task<CommandReply> create = CreateRuleAsync(Adjustment, account, "2026-03-01", TradeGoods, reason: null, "rr150-a-create");
        await _host.WaitForLockWaiterAsync(Ct);
        Assert.False(create.IsCompleted);
        await held.CommitAsync(Ct);
        CommandReply created = await create.WaitAsync(Patience, Ct);

        Assert.Equal(422, created.Status);
        Assert.Equal(("R-PP-07", PostingProfileValidator.AccountNotActive), (created.RuleId, created.Code));
        Assert.Equal(0L, await RuleCountForAccountAsync(account));
        Assert.Equal(0L, _host.Retries);
    }

    [Fact]
    public async Task RR_150_D_69_R_PP_05_order_B_CREATE_holds_the_account_FOR_SHARE_BLOCK_waits_and_once_the_rule_committed_BLOCK_is_422_account_used_by_posting_rule()
    {
        (Guid account, _) = await CreateAccountAsync(_host, "6972", cancellationToken: Ct);
        Gate gate = new();
        _host.PostingProfileRuleSeam.AfterLocks = (verb, _, ct) => verb == "CREATE" ? gate.HoldOnceAsync(ct) : Task.CompletedTask;

        Task<CommandReply> create = CreateRuleAsync(Adjustment, account, "2026-03-01", TradeGoods, reason: null, "rr150-b-create");
        await gate.WaitPausedAsync(Ct);
        // BLOCK's versioned update of the account (lock class 1) waits behind CREATE's FOR SHARE.
        Task<CommandReply> block = _host.PostAsync(Lifecycle(account, "block"), new { reason = "Retired" }, "rr150-b-block", ifMatch: "\"1\"", cancellationToken: Ct);
        await _host.WaitForLockWaiterAsync(Ct);
        Assert.False(block.IsCompleted);
        gate.Release();
        CommandReply created = await create.WaitAsync(Patience, Ct);
        CommandReply blocked = await block.WaitAsync(Patience, Ct);

        Assert.True(created.Status == 200, created.Body);
        Assert.Equal(422, blocked.Status);
        Assert.Equal(("R-PP-05", "account_used_by_posting_rule"), (blocked.RuleId, blocked.Code));
        Assert.Equal("Active", await _host.ScalarAsync("SELECT status FROM kernel.account WHERE id = @id", Ct, ("id", account)));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT version FROM kernel.account WHERE id = @id", Ct, ("id", account)));
        Assert.Equal(1L, await RuleCountForAccountAsync(account));
        Assert.Equal(0L, _host.Retries);
    }

    // ---- RR-150: a rule CREATE against ACCOUNT.UPDATE of is_control (R-PP-04, R-MD-06) ----

    [Fact]
    public async Task RR_150_R_PP_04_order_A_a_held_change_of_is_control_makes_CREATE_wait_and_CREATE_is_then_422_account_control_mismatch()
    {
        (Guid account, _) = await CreateAccountAsync(_host, "6973", cancellationToken: Ct);
        await using HeldStatus held = await HoldControlFlagAsync(account, isControl: true);

        // INVENTORY_ADJUSTMENT expects a non-control account (R-PP-04); the account is non-control until the held change commits.
        Task<CommandReply> create = CreateRuleAsync(Adjustment, account, "2026-03-01", TradeGoods, reason: null, "rr150-c-create");
        await _host.WaitForLockWaiterAsync(Ct);
        Assert.False(create.IsCompleted);
        await held.CommitAsync(Ct);
        CommandReply created = await create.WaitAsync(Patience, Ct);

        Assert.Equal(422, created.Status);
        Assert.Equal(("R-PP-04", PostingProfileValidator.AccountControlMismatch), (created.RuleId, created.Code));
        Assert.Equal(0L, await RuleCountForAccountAsync(account));
        Assert.Equal(0L, _host.Retries);
    }

    [Fact]
    public async Task RR_150_R_MD_06_order_B_CREATE_holds_the_account_FOR_SHARE_ACCOUNT_UPDATE_of_isControl_waits_and_is_then_422_account_control_fixed_never_the_foreign_key_error()
    {
        (Guid account, _) = await CreateAccountAsync(_host, "6974", cancellationToken: Ct);
        Gate gate = new();
        _host.PostingProfileRuleSeam.AfterLocks = (verb, _, ct) => verb == "CREATE" ? gate.HoldOnceAsync(ct) : Task.CompletedTask;

        Task<CommandReply> create = CreateRuleAsync(Adjustment, account, "2026-03-01", TradeGoods, reason: null, "rr150-d-create");
        await gate.WaitPausedAsync(Ct);
        Task<CommandReply> update = _host.PostAsync(Update(account), new { name = "Test account", accountType = "Expense", isControl = true }, "rr150-d-update", ifMatch: "\"1\"", cancellationToken: Ct);
        await _host.WaitForLockWaiterAsync(Ct);
        Assert.False(update.IsCompleted);
        gate.Release();
        CommandReply created = await create.WaitAsync(Patience, Ct);
        CommandReply updated = await update.WaitAsync(Patience, Ct);

        Assert.True(created.Status == 200, created.Body);
        Assert.True(updated.Status == 422, updated.Body);
        Assert.Equal(("R-MD-06", "account_control_fixed"), (updated.RuleId, updated.Code));
        Assert.Equal(false, await _host.ScalarAsync("SELECT is_control FROM kernel.account WHERE id = @id", Ct, ("id", account)));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT version FROM kernel.account WHERE id = @id", Ct, ("id", account)));
        Assert.Equal(1L, await RuleCountForAccountAsync(account));
        Assert.Equal(0L, _host.Retries);
    }

    // ---- P5-19 (D-71): races that must never leave a gap ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task P5_19_D_71_R_PP_05_ITEM_CREATE_against_END_of_the_groups_INVENTORY_rule_exactly_the_later_one_is_rejected_and_no_gap_is_left(bool endFirst)
    {
        string group = await CreateGroupAsync("RACE_A");
        Guid inventoryRule = await RuleAsync(Inventory, Inventory1460, "2026-02-01", group, reason: null, "p519a-inv");
        await RuleAsync(Adjustment, TestAdj, "2026-02-01", group, reason: null, "p519a-adj");
        Gate gate = new();

        CommandReply ended;
        CommandReply item;
        if (endFirst)
        {
            _host.PostingProfileRuleSeam.AfterLocks = (verb, _, ct) => verb == "END" ? gate.HoldOnceAsync(ct) : Task.CompletedTask;
            Task<CommandReply> end = EndAsync(inventoryRule, "2026-09-01", "p519a-end");
            await gate.WaitPausedAsync(Ct);
            // ITEM.CREATE's FOR SHARE of the company row waits behind END's FOR UPDATE (class 1b).
            Task<CommandReply> create = CreateItemAsync("RACE-A1", group, "p519a-item");
            await _host.WaitForLockWaiterAsync(Ct);
            Assert.False(create.IsCompleted);
            gate.Release();
            ended = await end.WaitAsync(Patience, Ct);
            item = await create.WaitAsync(Patience, Ct);

            // With no item in the group, the group is not active, so END has nothing to check; the item then meets the gap.
            Assert.True(ended.Status == 200, ended.Body);
            Assert.Equal(422, item.Status);
            Assert.Equal((PostingProfileIncomplete.RuleId, PostingProfileIncomplete.Code), (item.RuleId, item.Code));
            Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.item WHERE item_number = 'RACE-A1'", Ct));
        }
        else
        {
            _host.ItemCreateSeam.AfterProfileCheck = (_, ct) => gate.HoldOnceAsync(ct);
            Task<CommandReply> create = CreateItemAsync("RACE-A1", group, "p519a-item");
            await gate.WaitPausedAsync(Ct);
            // END's FOR UPDATE of the company row waits behind ITEM.CREATE's FOR SHARE (class 1b).
            Task<CommandReply> end = EndAsync(inventoryRule, "2026-09-01", "p519a-end");
            await _host.WaitForLockWaiterAsync(Ct);
            Assert.False(end.IsCompleted);
            gate.Release();
            item = await create.WaitAsync(Patience, Ct);
            ended = await end.WaitAsync(Patience, Ct);

            Assert.True(item.Status == 200, item.Body);
            Assert.Equal(422, ended.Status);
            Assert.Equal((PostingProfileIncomplete.RuleId, PostingProfileIncomplete.Code), (ended.RuleId, ended.Code));
            Assert.Null(await _host.ScalarAsync("SELECT valid_to FROM kernel.posting_profile_rule WHERE id = @id", Ct, ("id", inventoryRule)));
        }

        Assert.Empty(await GapsAsync());
        Assert.Equal(0L, _host.Retries);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task P5_19_D_71_R_PP_05_END_against_END_of_two_rules_that_each_alone_cover_the_group_exactly_one_succeeds_and_the_other_is_rejected(bool groupRuleFirst)
    {
        string group = await CreateGroupAsync("RACE_B");
        await RuleAsync(Inventory, Inventory1460, "2026-02-01", group, reason: null, "p519b-inv");
        // Two rules with different keys, each of which alone covers INVENTORY_ADJUSTMENT for the group for every reason code.
        Guid groupRule = await RuleAsync(Adjustment, TestAdj, "2026-02-01", group, reason: null, "p519b-adj-group");
        Guid anyGroupRule = await RuleAsync(Adjustment, TestAdj, "2026-02-01", group: null, reason: null, "p519b-adj-any");
        CommandReply item = await CreateItemAsync("RACE-B1", group, "p519b-item");
        Assert.True(item.Status == 200, item.Body);
        (Guid first, Guid second) = groupRuleFirst ? (groupRule, anyGroupRule) : (anyGroupRule, groupRule);
        Gate gate = new();
        _host.PostingProfileRuleSeam.AfterLocks = (verb, _, ct) => verb == "END" ? gate.HoldOnceAsync(ct) : Task.CompletedTask;

        Task<CommandReply> endFirst = EndAsync(first, "2026-07-01", "p519b-end-1");
        await gate.WaitPausedAsync(Ct);
        // The second END's FOR UPDATE of the company row waits behind the first's (class 1b), after its own rule row.
        Task<CommandReply> endSecond = EndAsync(second, "2026-07-01", "p519b-end-2");
        await _host.WaitForLockWaiterAsync(Ct);
        Assert.False(endSecond.IsCompleted);
        gate.Release();
        CommandReply endedFirst = await endFirst.WaitAsync(Patience, Ct);
        CommandReply endedSecond = await endSecond.WaitAsync(Patience, Ct);

        Assert.True(endedFirst.Status == 200, endedFirst.Body);
        Assert.Equal(422, endedSecond.Status);
        Assert.Equal((PostingProfileIncomplete.RuleId, PostingProfileIncomplete.Code), (endedSecond.RuleId, endedSecond.Code));
        Assert.Null(await _host.ScalarAsync("SELECT valid_to FROM kernel.posting_profile_rule WHERE id = @id", Ct, ("id", second)));
        Assert.Empty(await GapsAsync());
        Assert.Equal(0L, _host.Retries);
    }

    [Theory]
    [InlineData("end-first")]
    [InlineData("item-first")]
    [InlineData("unsynchronised")]
    public async Task P5_19_D_71_R_PP_05_a_new_group_and_its_first_item_against_END_of_the_empty_key_INVENTORY_rule_never_leave_an_active_group_without_coverage(string order)
    {
        // The company's profile covers any item posting group with rules that have no item posting group key.
        Guid anyInventory = await RuleAsync(Inventory, Inventory1460, "2026-02-01", group: null, reason: null, "p519c-inv");
        await RuleAsync(Adjustment, TestAdj, "2026-02-01", group: null, reason: null, "p519c-adj");
        string group = await CreateGroupAsync("RACE_C");
        Gate gate = new();

        Task<CommandReply> end;
        Task<CommandReply> create;
        switch (order)
        {
            case "end-first":
                _host.PostingProfileRuleSeam.AfterLocks = (verb, _, ct) => verb == "END" ? gate.HoldOnceAsync(ct) : Task.CompletedTask;
                end = EndAsync(anyInventory, "2026-09-01", "p519c-end");
                await gate.WaitPausedAsync(Ct);
                create = CreateItemAsync("RACE-C1", group, "p519c-item");
                await _host.WaitForLockWaiterAsync(Ct);
                Assert.False(create.IsCompleted);
                gate.Release();
                break;
            case "item-first":
                _host.ItemCreateSeam.AfterProfileCheck = (_, ct) => gate.HoldOnceAsync(ct);
                create = CreateItemAsync("RACE-C1", group, "p519c-item");
                await gate.WaitPausedAsync(Ct);
                end = EndAsync(anyInventory, "2026-09-01", "p519c-end");
                await _host.WaitForLockWaiterAsync(Ct);
                Assert.False(end.IsCompleted);
                gate.Release();
                break;
            default:
                end = EndAsync(anyInventory, "2026-09-01", "p519c-end");
                create = CreateItemAsync("RACE-C1", group, "p519c-item");
                break;
        }

        CommandReply ended = await end.WaitAsync(Patience, Ct);
        CommandReply item = await create.WaitAsync(Patience, Ct);

        // Exactly one wins; the loser is the R-PP-05 rejection, never a 500.
        Assert.True((ended.Status == 200) ^ (item.Status == 200), $"END {ended.Status} {ended.Body}; ITEM.CREATE {item.Status} {item.Body}");
        CommandReply loser = ended.Status == 200 ? item : ended;
        Assert.Equal(422, loser.Status);
        Assert.Equal((PostingProfileIncomplete.RuleId, PostingProfileIncomplete.Code), (loser.RuleId, loser.Code));
        if (order == "end-first")
        {
            Assert.True(ended.Status == 200, ended.Body);
        }
        else if (order == "item-first")
        {
            Assert.True(item.Status == 200, item.Body);
        }

        Assert.Empty(await GapsAsync());
        if (order != "unsynchronised")
        {
            Assert.Equal(0L, _host.Retries);
        }
    }

    // ---- P5-16, P5-19: a posting against END, UPDATE and CREATE of a more specific rule ----

    [Theory]
    [InlineData("END", true)]
    [InlineData("END", false)]
    [InlineData("UPDATE", true)]
    [InlineData("UPDATE", false)]
    [InlineData("CREATE", true)]
    [InlineData("CREATE", false)]
    public async Task P5_16_P5_19_D_71_R_MD_02_a_posting_against_a_rule_change_never_records_a_line_outside_its_rule_or_under_a_beaten_rule(string change, bool postingFirst)
    {
        (Guid other, _) = await CreateAccountAsync(_host, "6975", cancellationToken: Ct);
        string itemGroup = TradeGoods;
        Guid previousRule = Milestone1GeneralLedgerFixture.InventoryAdjustmentRuleId;
        Func<Task<CommandReply>> changeCommand;
        switch (change)
        {
            case "END":
                {
                    // A fallback for TRADE_GOODS and any reason code, so ending the CountDifference rule leaves no gap (R-PP-05).
                    await RuleAsync(Adjustment, other, "2026-02-01", TradeGoods, reason: null, "p516-fallback");
                    long version = await RuleVersionAsync(previousRule);
                    changeCommand = () => EndAsync(previousRule, June, "p516-change", version);
                    break;
                }

            case "UPDATE":
                {
                    long version = await RuleVersionAsync(previousRule);
                    changeCommand = () => _host.PostAsync($"{Rules}/{previousRule}/update", new { accountId = other, effectiveFrom = June }, "p516-change", ifMatch: $"\"{version}\"", cancellationToken: Ct);
                    break;
                }

            default:
                {
                    itemGroup = await CreateGroupAsync("RACE_P");
                    await RuleAsync(Inventory, Inventory1460, "2026-02-01", itemGroup, reason: null, "p516-inv");
                    previousRule = await RuleAsync(Adjustment, TestAdj, "2026-02-01", itemGroup, reason: null, "p516-adj");
                    // The more specific rule: the same group and the posting's reason code, from the posting date.
                    changeCommand = () => CreateRuleAsync(Adjustment, other, June, itemGroup, "CountDifference", "p516-change");
                    break;
                }
        }

        Guid draft = await DraftAsync("P516", itemGroup);
        Gate gate = new();
        Task<CommandReply> posting;
        Task<CommandReply> changing;
        if (postingFirst)
        {
            _host.PostingFailures.AfterLedgerWrites = (_, _, ct) => gate.HoldOnceAsync(ct);
            posting = PostAsync(draft, "p516-post");
            await gate.WaitPausedAsync(Ct);
            // The posting holds the company row FOR SHARE until commit; the rule command's FOR UPDATE (class 1b) waits.
            changing = changeCommand();
            await _host.WaitForLockWaiterAsync(Ct);
            Assert.False(changing.IsCompleted);
        }
        else
        {
            _host.PostingProfileRuleSeam.AfterLocks = (verb, _, ct) => verb == change ? gate.HoldOnceAsync(ct) : Task.CompletedTask;
            changing = changeCommand();
            await gate.WaitPausedAsync(Ct);
            // The rule command holds the company row FOR UPDATE; the posting's FOR SHARE waits and it resolves afterwards (P5-16).
            posting = PostAsync(draft, "p516-post");
            await _host.WaitForLockWaiterAsync(Ct);
            Assert.False(posting.IsCompleted);
        }

        gate.Release();
        CommandReply posted = await posting.WaitAsync(Patience, Ct);
        CommandReply changed = await changing.WaitAsync(Patience, Ct);

        Assert.True(posted.Status == 200, posted.Body);
        (Guid lineRule, Guid lineAccount) = await AdjustmentLineAsync();
        if (postingFirst)
        {
            // R-MD-02 (P5-18): the change would leave the line posted on the date outside its rule, or under a beaten rule.
            Assert.Equal(422, changed.Status);
            Assert.Equal(("R-MD-02", "posting_rule_used_after_date"), (changed.RuleId, changed.Code));
            Assert.Equal(previousRule, lineRule);
        }
        else
        {
            Assert.True(changed.Status == 200, changed.Body);
            Assert.NotEqual(previousRule, lineRule);
            Assert.Equal(other, lineAccount);
            if (change == "CREATE")
            {
                Assert.Equal(changed.Json!["id"]!.GetValue<Guid>(), lineRule);
            }
            else if (change == "UPDATE")
            {
                Assert.Equal(changed.Json!["rule"]!["id"]!.GetValue<Guid>(), lineRule);
            }
        }

        await AssertLinesInsideTheirRulesAsync();
        Assert.Equal(0L, _host.Retries);
    }

    // ---- helpers ----

    /// <summary>
    /// P5-16 (D-71): every journal line lies inside its recorded rule's validity, carries its rule's account, and no other rule
    /// valid on the line's date matches the line's keys with strictly more of them (a rule that beats the recorded one). A
    /// reversing entry's lines are left out of the date checks only: they copy the original's rule and may lie past its end (D-74, P9-10).
    /// </summary>
    private async Task AssertLinesInsideTheirRulesAsync()
    {
        Assert.True(await _host.CountAsync("kernel.journal_line", Ct) > 0);
        Assert.Equal(0L, await _host.ScalarAsync(
            """
            SELECT count(*) FROM kernel.journal_line l
            JOIN kernel.journal_entry e ON e.id = l.journal_entry_id
            JOIN kernel.posting_profile_rule r ON r.id = l.posting_rule_id
            WHERE l.account_id <> r.account_id OR (e.reversal_of_entry_id IS NULL AND (e.posting_date < r.valid_from OR (r.valid_to IS NOT NULL AND e.posting_date >= r.valid_to)))
            """, Ct));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.journal_line WHERE posting_rule_id IS NULL", Ct));
        // Every line reaches its keys (the item's group and the document's reason code), so the next query sees every line.
        Assert.Equal(await _host.CountAsync("kernel.journal_line", Ct), await _host.ScalarAsync(
            """
            SELECT count(*) FROM kernel.journal_line l
            JOIN kernel.journal_entry e ON e.id = l.journal_entry_id
            JOIN kernel.item_company ic ON ic.item_id = l.item_id AND ic.company_id = l.company_id
            JOIN kernel.inventory_adjustment a ON a.id = e.source_document_id
            """, Ct));
        Assert.Equal(0L, await _host.ScalarAsync(
            """
            SELECT count(*) FROM kernel.journal_line l
            JOIN kernel.journal_entry e ON e.id = l.journal_entry_id
            JOIN kernel.posting_profile_rule r ON r.id = l.posting_rule_id
            JOIN kernel.item_company ic ON ic.item_id = l.item_id AND ic.company_id = l.company_id
            JOIN kernel.inventory_adjustment a ON a.id = e.source_document_id
            WHERE e.reversal_of_entry_id IS NULL AND EXISTS (
                SELECT 1 FROM kernel.posting_profile_rule b
                WHERE b.company_id = r.company_id AND b.account_role = r.account_role AND b.id <> r.id
                  AND b.valid_from <= e.posting_date AND (b.valid_to IS NULL OR e.posting_date < b.valid_to)
                  AND (b.item_posting_group IS NULL OR b.item_posting_group = ic.item_posting_group)
                  AND (b.reason_code IS NULL OR b.reason_code = a.reason_code)
                  AND (r.item_posting_group IS NULL OR b.item_posting_group IS NOT NULL)
                  AND (r.reason_code IS NULL OR b.reason_code IS NOT NULL)
                  AND (b.item_posting_group IS NOT NULL)::int + (b.reason_code IS NOT NULL)::int
                    > (r.item_posting_group IS NOT NULL)::int + (r.reason_code IS NOT NULL)::int)
            """, Ct));
    }

    private async Task<(Guid Rule, Guid Account)> AdjustmentLineAsync()
    {
        Guid rule = (Guid)(await _host.ScalarAsync("SELECT posting_rule_id FROM kernel.journal_line WHERE account_role = 'INVENTORY_ADJUSTMENT'", Ct))!;
        Guid account = (Guid)(await _host.ScalarAsync("SELECT account_id FROM kernel.journal_line WHERE account_role = 'INVENTORY_ADJUSTMENT'", Ct))!;
        return (rule, account);
    }

    /// <summary>The completeness check with no pending change, on a fresh unit of work, after both commands finished (D-71).</summary>
    private async Task<IReadOnlyList<PostingProfileGap>> GapsAsync()
    {
        IPostingProfileCompleteness completeness = _host.Services.GetRequiredService<IPostingProfileCompleteness>();
        await using IKernelUnitOfWork unitOfWork = await _host.Services.GetRequiredService<IUnitOfWorkFactory>().BeginAsync(Ct);
        return await completeness.FindGapsAsync(unitOfWork, Se01, change: null, Ct);
    }

    private Task<CommandReply> CreateRuleAsync(string role, Guid account, string validFrom, string? group, string? reason, string key)
    {
        Dictionary<string, object?> body = new(StringComparer.Ordinal) { ["companyId"] = Se01, ["accountRole"] = role, ["accountId"] = account, ["validFrom"] = validFrom };
        if (group is not null)
        {
            body["itemPostingGroup"] = group;
        }

        if (reason is not null)
        {
            body["reasonCode"] = reason;
        }

        return _host.PostAsync(Rules, body, key, cancellationToken: Ct);
    }

    private async Task<Guid> RuleAsync(string role, Guid account, string validFrom, string? group, string? reason, string key)
    {
        CommandReply reply = await CreateRuleAsync(role, account, validFrom, group, reason, key);
        Assert.True(reply.Status == 200, reply.Body);
        return reply.Json!["id"]!.GetValue<Guid>();
    }

    private Task<CommandReply> EndAsync(Guid rule, string validTo, string key, long version = 1) =>
        _host.PostAsync($"{Rules}/{rule}/end", new { validTo }, key, ifMatch: $"\"{version}\"", cancellationToken: Ct);

    private async Task<long> RuleVersionAsync(Guid rule) =>
        (long)(await _host.ScalarAsync("SELECT version FROM kernel.posting_profile_rule WHERE id = @id", Ct, ("id", rule)))!;

    private async Task<long> RuleCountForAccountAsync(Guid account) =>
        (long)(await _host.ScalarAsync("SELECT count(*) FROM kernel.posting_profile_rule WHERE account_id = @id", Ct, ("id", account)))!;

    /// <summary>
    /// A new item posting group with a unique code: the shared cleanup (PostgresFixture.TruncateAsync) does not remove groups a
    /// test creates, so a fixed code would meet R-MD-05 in the next test of the class.
    /// </summary>
    private async Task<string> CreateGroupAsync(string prefix)
    {
        string code = $"{prefix}_{Guid.NewGuid():N}"[..(prefix.Length + 9)].ToUpperInvariant();
        CommandReply reply = await _host.PostAsync(Groups, new { code, name = "Race group " + code }, "group-" + code, cancellationToken: Ct);
        Assert.True(reply.Status == 200, reply.Body);
        return code;
    }

    private Task<CommandReply> CreateItemAsync(string number, string group, string key) =>
        _host.PostAsync(Items, new { companyId = Se01, itemNumber = number, description = "Race test item", itemType = "Stocked", baseUnit = "H87", lotTracking = "None", itemPostingGroup = group, taxClass = "Standard", costingMethod = "MovingAverage", salesAllowed = true, purchaseAllowed = true }, key, subject: TestUsers.ClerkSubject, cancellationToken: Ct);

    private async Task<Guid> DraftAsync(string key, string group)
    {
        CommandReply item = await CreateItemAsync("RACE-" + key, group, "item-" + key);
        Assert.True(item.Status == 200, item.Body);
        Guid itemId = item.Json!["id"]!.GetValue<Guid>();
        CommandReply draft = await _host.PostAsync(Adjustments, new { companyId = Se01, documentDate = June, reasonCode = "CountDifference", warehouseId = Warehouse, postingDate = June, lines = new[] { new { lineNumber = 1, itemId, quantity = "10", warehouseId = Warehouse, stockStatus = "Available", enteredUnitCost = "1.00" } } }, "draft-" + key, subject: TestUsers.ClerkSubject, cancellationToken: Ct);
        Assert.True(draft.Status == 200, draft.Body);
        return draft.Json!["id"]!.GetValue<Guid>();
    }

    private Task<CommandReply> PostAsync(Guid id, string key) =>
        _host.PostAsync($"{Adjustments}/{id}/post", null, key, ifMatch: "\"1\"", subject: TestUsers.ClerkSubject, cancellationToken: Ct);

    /// <summary>The change of is_control held open in its own transaction, as the account status seam holds a status change (RR-150, order A).</summary>
    private async Task<HeldStatus> HoldControlFlagAsync(Guid account, bool isControl)
    {
        NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.ConnectionStringFor("themis_migrator"), Ct);
        NpgsqlTransaction transaction = await connection.BeginTransactionAsync(Ct);
        await using NpgsqlCommand command = new("UPDATE kernel.account SET is_control = @control WHERE id = @id", connection, transaction);
        command.Parameters.AddWithValue("control", isControl);
        command.Parameters.AddWithValue("id", account);
        await command.ExecuteNonQueryAsync(Ct);
        return new HeldStatus(connection, transaction);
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
