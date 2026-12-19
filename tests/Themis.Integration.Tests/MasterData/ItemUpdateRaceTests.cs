using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Posting;
using static Themis.Integration.Tests.MasterData.LifecycleTestData;

namespace Themis.Integration.Tests.MasterData;

/// <summary>
/// The races of milestone 2 step 7b (P7-1 to P7-3, D-72, RR-67, RR-145): ITEM.UPDATE takes its item by a plain versioned update
/// and, when item_type, base_unit or lot_tracking changes, the companies of its ItemCompany rows FOR UPDATE in id order before it
/// looks for inventory entries; ITEM_COMPANY.CREATE reads the item FOR SHARE before its insert and its company row FOR SHARE; a
/// group change on an Active row takes the company row FOR SHARE before the D-71 check. Each test holds one transaction open at
/// the lock under test through a seam (docs/development/test-seams.md) and checks that the other waits, not only the outcome.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class ItemUpdateRaceTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;
    private LifecycleTestData _data = null!;

    public ItemUpdateRaceTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _db.TruncateAsync(Ct);
        _host = await PipelineTestHost.StartAsync(_db);
        _data = new LifecycleTestData(_host, Ct);
    }

    public async ValueTask DisposeAsync()
    {
        _host.PostingLockSeam.AfterCompanyLock = null;
        _host.ItemCompanyLifecycleSeam.AfterLocks = null;
        _host.ItemUpdateSeam.AfterLocks = null;
        _host.PostingProfileRuleSeam.AfterLocks = null;
        await _host.DisposeAsync();
    }

    [Fact]
    public async Task D_72_R_PP_05_ITEM_COMPANY_CREATE_in_a_new_company_holds_the_item_and_ITEM_UPDATE_to_Stocked_waits_and_is_refused_there()
    {
        (Guid se02, string group, Guid item) = await NonStockedItemWithRulesInSe01OnlyAsync("ca");
        Gate gate = new();
        _host.ItemCompanyLifecycleSeam.AfterLocks = (verb, _, ct) => verb == "CREATE" ? gate.HoldAsync(ct) : Task.CompletedTask;

        // The create passes its D-71 check with the NonStocked type it read after its company lock, and holds the item FOR SHARE.
        Task<CommandReply> create = _data.CreateItemCompanyAsync(item, se02, "race-ca-create", group);
        await gate.Paused.WaitAsync(Wait, Ct);
        // ITEM.UPDATE's versioned update of the item waits for the create's FOR SHARE.
        Task<CommandReply> update = _data.UpdateItemAsync(item, 1, "race-ca-update");
        await _host.WaitForLockWaiterAsync(Ct);
        Assert.False(update.IsCompleted);

        gate.Release();
        CommandReply created = await create.WaitAsync(Wait, Ct);
        CommandReply updated = await update.WaitAsync(Wait, Ct);

        Assert.True(created.Status == 200, created.Body);
        // The update then reads the new SE02 row in its ItemCompany set, locks SE02 and finds no INVENTORY rule for the group there.
        Assert.Equal((422, PostingProfileIncomplete.RuleId, PostingProfileIncomplete.Code), (updated.Status, updated.RuleId, updated.Code));
        Assert.Contains("SE02", updated.Body, StringComparison.Ordinal);
        await AssertNeverActiveAndStockedWithoutRuleAsync(item, se02);
        Assert.Equal(0L, _host.Retries);
    }

    [Fact]
    public async Task D_72_R_PP_05_ITEM_UPDATE_to_Stocked_holds_the_item_and_ITEM_COMPANY_CREATE_in_a_new_company_waits_and_is_refused_on_the_new_type()
    {
        (Guid se02, string group, Guid item) = await NonStockedItemWithRulesInSe01OnlyAsync("cb");
        Gate gate = new();
        _host.ItemUpdateSeam.AfterLocks = (_, ct) => gate.HoldAsync(ct);

        Task<CommandReply> update = _data.UpdateItemAsync(item, 1, "race-cb-update");
        await gate.Paused.WaitAsync(Wait, Ct);
        // The create's FOR SHARE of the item waits for the update's versioned update (D-72); without it, it would read NonStocked.
        Task<CommandReply> create = _data.CreateItemCompanyAsync(item, se02, "race-cb-create", group);
        await _host.WaitForLockWaiterAsync(Ct);
        Assert.False(create.IsCompleted);

        gate.Release();
        CommandReply updated = await update.WaitAsync(Wait, Ct);
        CommandReply created = await create.WaitAsync(Wait, Ct);

        Assert.True(updated.Status == 200, updated.Body);
        Assert.Equal((422, PostingProfileIncomplete.RuleId, PostingProfileIncomplete.Code), (created.Status, created.RuleId, created.Code));
        Assert.Equal("Stocked", await _host.ScalarAsync("SELECT item_type FROM kernel.item WHERE id = @id", Ct, ("id", item)));
        await AssertNeverActiveAndStockedWithoutRuleAsync(item, se02);
        Assert.Equal(0L, _host.Retries);
    }

    [Fact]
    public async Task D_72_P7_1_ITEM_UPDATE_of_the_base_unit_holds_its_companies_and_a_posting_of_an_older_draft_waits_and_is_refused_with_line_unit_not_base_unit()
    {
        (Guid item, _) = await _data.ItemAsync("RACE-UA");
        Guid draft = await _data.DraftAsync(item, DefaultWarehouse, "race-ua");
        Gate gate = new();
        _host.ItemUpdateSeam.AfterLocks = (_, ct) => gate.HoldAsync(ct);

        Task<CommandReply> update = _data.UpdateItemAsync(item, 1, "race-ua-update", baseUnit: "KGM");
        await gate.Paused.WaitAsync(Wait, Ct);
        // The posting's company row FOR SHARE waits for the update's FOR UPDATE of SE01.
        Task<CommandReply> posting = _data.PostAsync(draft, "race-ua-post");
        await _host.WaitForLockWaiterAsync(Ct);
        Assert.False(posting.IsCompleted);

        gate.Release();
        CommandReply updated = await update.WaitAsync(Wait, Ct);
        CommandReply posted = await posting.WaitAsync(Wait, Ct);

        Assert.True(updated.Status == 200, updated.Body);
        Assert.Equal((422, PostingGuardCodes.RuleId, PostingGuardCodes.LineUnitNotBaseUnit), (posted.Status, posted.RuleId, posted.Code));
        await _data.AssertNothingPostedAsync(draft);
        Assert.Equal(0L, _host.Retries);
    }

    [Fact]
    public async Task D_72_R_MD_06_a_posting_holds_the_company_row_and_ITEM_UPDATE_of_the_base_unit_waits_and_fails_with_base_unit_fixed()
    {
        (Guid item, _) = await _data.ItemAsync("RACE-UB");
        Guid draft = await _data.DraftAsync(item, DefaultWarehouse, "race-ub");
        Gate gate = new();
        _host.PostingLockSeam.AfterCompanyLock = (_, _, ct) => gate.HoldAsync(ct);

        Task<CommandReply> posting = _data.PostAsync(draft, "race-ub-post");
        await gate.Paused.WaitAsync(Wait, Ct);
        _host.PostingLockSeam.AfterCompanyLock = null;
        // The update's versioned update of the item passes the posting's foreign-key KEY SHARE; its FOR UPDATE of SE01 then waits.
        Task<CommandReply> update = _data.UpdateItemAsync(item, 1, "race-ub-update", baseUnit: "KGM");
        await _host.WaitForLockWaiterAsync(Ct);
        Assert.False(update.IsCompleted);

        gate.Release();
        CommandReply posted = await posting.WaitAsync(Wait, Ct);
        CommandReply updated = await update.WaitAsync(Wait, Ct);

        Assert.True(posted.Status == 200, posted.Body);
        Assert.Equal((422, "R-MD-06", "base_unit_fixed"), (updated.Status, updated.RuleId, updated.Code));
        Assert.Equal("H87", await _host.ScalarAsync("SELECT base_unit FROM kernel.item WHERE id = @id", Ct, ("id", item)));
        Assert.Equal(0L, _host.Retries);
    }

    [Fact]
    public async Task RR_67_P7_1_P7_2_a_group_change_that_commits_before_a_postings_locked_read_makes_the_posting_resolve_with_the_new_group()
    {
        (string group, IReadOnlyList<Guid> rules) = await GroupWithRulesAsync("gn");
        (Guid item, Guid row) = await _data.ItemAsync("RACE-GN");
        Guid draft = await _data.DraftAsync(item, DefaultWarehouse, "race-gn");
        Gate gate = new();
        _host.PostingLockSeam.AfterCompanyLock = (_, _, ct) => gate.HoldAsync(ct);

        // The posting holds the company row FOR SHARE before its locked read; the group change's FOR SHARE is granted beside it.
        Task<CommandReply> posting = _data.PostAsync(draft, "race-gn-post");
        await gate.Paused.WaitAsync(Wait, Ct);
        _host.PostingLockSeam.AfterCompanyLock = null;
        CommandReply changed = await _data.UpdateItemCompanyAsync(row, 1, "race-gn-update", group).WaitAsync(Wait, Ct);
        Assert.True(changed.Status == 200, changed.Body);
        Assert.False(posting.IsCompleted);

        gate.Release();
        CommandReply posted = await posting.WaitAsync(Wait, Ct);

        Assert.True(posted.Status == 200, posted.Body);
        Assert.All(await PostingRulesAsync(draft), rule => Assert.Contains(rule, rules));
        Assert.Equal(0L, _host.Retries);
    }

    [Fact]
    public async Task RR_67_P7_1_P7_2_a_group_change_held_after_a_postings_locked_read_lets_the_posting_resolve_with_the_old_group_and_commits_after_it()
    {
        (string group, IReadOnlyList<Guid> rules) = await GroupWithRulesAsync("go");
        (Guid item, Guid row) = await _data.ItemAsync("RACE-GO");
        Guid draft = await _data.DraftAsync(item, DefaultWarehouse, "race-go");
        Gate gate = new();
        _host.ItemCompanyLifecycleSeam.AfterLocks = (verb, _, ct) => verb == "UPDATE" ? gate.HoldAsync(ct) : Task.CompletedTask;

        // The new seam: the group change holds its versioned update and the company row FOR SHARE, uncommitted.
        Task<CommandReply> update = _data.UpdateItemCompanyAsync(row, 1, "race-go-update", group);
        await gate.Paused.WaitAsync(Wait, Ct);
        // The posting's FOR SHARE is granted beside it; its locked read sees the committed old group, whose rules stay in force.
        CommandReply posted = await _data.PostAsync(draft, "race-go-post").WaitAsync(Wait, Ct);
        Assert.True(posted.Status == 200, posted.Body);
        Assert.False(update.IsCompleted);

        gate.Release();
        CommandReply changed = await update.WaitAsync(Wait, Ct);

        Assert.True(changed.Status == 200, changed.Body);
        Assert.All(await PostingRulesAsync(draft), rule => Assert.DoesNotContain(rule, rules));
        Assert.Equal(group, await _host.ScalarAsync("SELECT item_posting_group FROM kernel.item_company WHERE id = @id", Ct, ("id", row)));
        Assert.Equal(0L, _host.Retries);
    }

    [Fact]
    public async Task RR_145_P7_2_a_group_change_holds_its_check_and_POSTING_PROFILE_RULE_END_of_the_new_groups_only_rule_waits_and_is_refused()
    {
        (string group, IReadOnlyList<Guid> rules) = await GroupWithRulesAsync("ea");
        (_, Guid row) = await _data.ItemAsync("RACE-EA");
        Gate gate = new();
        _host.ItemCompanyLifecycleSeam.AfterLocks = (verb, _, ct) => verb == "UPDATE" ? gate.HoldAsync(ct) : Task.CompletedTask;

        Task<CommandReply> update = _data.UpdateItemCompanyAsync(row, 1, "race-ea-update", group);
        await gate.Paused.WaitAsync(Wait, Ct);
        Task<CommandReply> end = EndAsync(rules[0], "race-ea-end");
        await _host.WaitForLockWaiterAsync(Ct);
        Assert.False(end.IsCompleted);

        gate.Release();
        CommandReply changed = await update.WaitAsync(Wait, Ct);
        CommandReply ended = await end.WaitAsync(Wait, Ct);

        Assert.True(changed.Status == 200, changed.Body);
        Assert.Equal((422, PostingProfileIncomplete.RuleId, PostingProfileIncomplete.Code), (ended.Status, ended.RuleId, ended.Code));
    }

    [Fact]
    public async Task RR_145_P7_2_POSTING_PROFILE_RULE_END_of_the_new_groups_only_rule_holds_the_company_row_and_a_group_change_waits_and_is_refused()
    {
        (string group, IReadOnlyList<Guid> rules) = await GroupWithRulesAsync("eb");
        (_, Guid row) = await _data.ItemAsync("RACE-EB");
        Gate gate = new();
        _host.PostingProfileRuleSeam.AfterLocks = (_, _, ct) => gate.HoldAsync(ct);

        Task<CommandReply> end = EndAsync(rules[0], "race-eb-end");
        await gate.Paused.WaitAsync(Wait, Ct);
        _host.PostingProfileRuleSeam.AfterLocks = null;
        // The group change's versioned update passes; its company row FOR SHARE waits for END's FOR UPDATE.
        Task<CommandReply> update = _data.UpdateItemCompanyAsync(row, 1, "race-eb-update", group);
        await _host.WaitForLockWaiterAsync(Ct);
        Assert.False(update.IsCompleted);

        gate.Release();
        CommandReply ended = await end.WaitAsync(Wait, Ct);
        CommandReply changed = await update.WaitAsync(Wait, Ct);

        Assert.True(ended.Status == 200, ended.Body);
        Assert.Equal((422, PostingProfileIncomplete.RuleId, PostingProfileIncomplete.Code), (changed.Status, changed.RuleId, changed.Code));
        Assert.Equal("TRADE_GOODS", await _host.ScalarAsync("SELECT item_posting_group FROM kernel.item_company WHERE id = @id", Ct, ("id", row)));
    }

    [Fact]
    public async Task RR_145_D_72_UNBLOCK_waits_while_ITEM_UPDATE_changes_the_type_and_its_D_71_check_uses_the_type_read_after_the_lock()
    {
        string group = await _data.GroupAsync("ub");
        (Guid item, Guid row) = await _data.ItemOfTypeAsync("RACE-UBT", "NonStocked", group);
        Assert.True((await _data.ItemCompanyAsync(row, "block", 1, "race-ubt-block", "Quality hold")).Status == 200);
        Gate gate = new();
        _host.ItemUpdateSeam.AfterLocks = (_, ct) => gate.HoldAsync(ct);

        // The row is Blocked, so the type change runs no check in SE01 (P7-2); it holds SE01 FOR UPDATE.
        Task<CommandReply> update = _data.UpdateItemAsync(item, 1, "race-ubt-update");
        await gate.Paused.WaitAsync(Wait, Ct);
        Task<CommandReply> unblock = _data.ItemCompanyAsync(row, "unblock", 2, "race-ubt-unblock");
        await _host.WaitForLockWaiterAsync(Ct);
        Assert.False(unblock.IsCompleted);

        gate.Release();
        CommandReply updated = await update.WaitAsync(Wait, Ct);
        CommandReply unblocked = await unblock.WaitAsync(Wait, Ct);

        Assert.True(updated.Status == 200, updated.Body);
        // A check on the NonStocked type read before the lock would pass; the Stocked type read after it needs an INVENTORY rule.
        Assert.Equal((422, PostingProfileIncomplete.RuleId, PostingProfileIncomplete.Code), (unblocked.Status, unblocked.RuleId, unblocked.Code));
        Assert.Equal("Blocked", await _data.StatusAsync("item_company", row));
    }

    [Fact]
    public async Task D_72_R_LED_08_no_deadlock_when_ITEM_UPDATE_spans_two_companies_against_postings_COMPANY_DEACTIVATE_and_a_rule_END_in_them()
    {
        Guid se02 = await _data.SecondCompanyAsync();
        // A Scrap adjustment rule in SE02 that can end without leaving the profile incomplete: the any-reason rule still covers the role.
        CommandReply scrap = await _host.PostAsync("/v1/kernel/posting-profile-rules", new { companyId = se02, accountRole = AccountRoles.InventoryAdjustment, accountId = Milestone1GeneralLedgerFixture.AdjustmentAccountId, validFrom = "2026-01-01", itemPostingGroup = "TRADE_GOODS", reasonCode = "Scrap" }, "rule-se02-scrap", cancellationToken: Ct);
        Assert.True(scrap.Status == 200, scrap.Body);
        Guid extraRule = scrap.Json!["id"]!.GetValue<Guid>();
        (Guid spanning, _) = await _data.ItemAsync("RACE-SPAN-A");
        (Guid second, _) = await _data.ItemAsync("RACE-SPAN-B");
        Assert.True((await _data.CreateItemCompanyAsync(spanning, se02, "span-a-se02")).Status == 200);
        Assert.True((await _data.CreateItemCompanyAsync(second, se02, "span-b-se02")).Status == 200);
        (Guid postedSe01, _) = await _data.ItemAsync("RACE-SPAN-P");
        (Guid postedSe02, _) = await _data.ItemAsync("RACE-SPAN-Q");
        Assert.True((await _data.CreateItemCompanyAsync(postedSe02, se02, "span-q-se02")).Status == 200);
        Guid se02Warehouse = await _data.PostingSetupAsync(se02);
        Guid draftSe01 = await _data.DraftAsync(postedSe01, DefaultWarehouse, "race-span-se01");
        Guid draftSe02 = await _data.DraftInAsync(se02, postedSe02, se02Warehouse, "race-span-se02");
        Gate se01Gate = new();
        Gate se02Gate = new();
        _host.PostingLockSeam.AfterCompanyLock = (_, company, ct) => company == se02 ? se02Gate.HoldAsync(ct) : se01Gate.HoldAsync(ct);

        // A posting holds SE01 FOR SHARE and another holds SE02 FOR SHARE.
        Task<CommandReply> postingSe01 = _data.PostAsync(draftSe01, "race-span-post-se01");
        await se01Gate.Paused.WaitAsync(Wait, Ct);
        Task<CommandReply> postingSe02 = _data.PostAsync(draftSe02, "race-span-post-se02");
        await se02Gate.Paused.WaitAsync(Wait, Ct);
        _host.PostingLockSeam.AfterCompanyLock = null;
        // A rule END in SE02 waits for SE02 FOR UPDATE; two ITEM.UPDATEs lock SE01 and SE02 FOR UPDATE in id order; COMPANY.DEACTIVATE
        // of SE02 waits for its company row.
        Task<CommandReply> end = EndAsync(extraRule, "race-span-end");
        await WaitForLockWaitersAsync(1);
        Task<CommandReply> updateA = _data.UpdateItemAsync(spanning, 1, "race-span-update-a", baseUnit: "KGM");
        await WaitForLockWaitersAsync(2);
        Task<CommandReply> updateB = _data.UpdateItemAsync(second, 1, "race-span-update-b", lotTracking: "Required");
        await WaitForLockWaitersAsync(3);
        Task<CommandReply> deactivate = _data.CompanyCommandAsync(se02, "deactivate", 1, "race-span-deactivate");
        await WaitForLockWaitersAsync(4);

        se01Gate.Release();
        se02Gate.Release();
        CommandReply[] replies = await Task.WhenAll(postingSe01, postingSe02, end, updateA, updateB).WaitAsync(Wait, Ct);
        CommandReply deactivated = await deactivate.WaitAsync(Wait, Ct);

        Assert.All(replies, reply => Assert.True(reply.Status == 200, reply.Body));
        // COMPANY.DEACTIVATE got the SE02 row only after the SE02 posting committed, so it sees its stock.
        Assert.Equal((422, "R-DOC-01", "stock_on_hand"), (deactivated.Status, deactivated.RuleId, deactivated.Code));
        Assert.Equal("KGM", await _host.ScalarAsync("SELECT base_unit FROM kernel.item WHERE id = @id", Ct, ("id", spanning)));
        Assert.Equal("Required", await _host.ScalarAsync("SELECT lot_tracking FROM kernel.item WHERE id = @id", Ct, ("id", second)));
        Assert.Equal(0L, _host.Retries);
    }

    /// <summary>SE02 with its fiscal year and TRADE_GOODS rules; a new group with INVENTORY and INVENTORY_ADJUSTMENT rules in SE01 only; a NonStocked item of that group in SE01.</summary>
    private async Task<(Guid Se02, string Group, Guid Item)> NonStockedItemWithRulesInSe01OnlyAsync(string key)
    {
        Guid se02 = await _data.SecondCompanyAsync();
        string group = await _data.GroupAsync(key);
        await _data.StockedRulesAsync(Se01, group, key);
        (Guid item, _) = await _data.ItemOfTypeAsync("RACE-C" + key.ToUpperInvariant(), "NonStocked", group);
        return (se02, group, item);
    }

    /// <summary>The item is never Active and Stocked in SE02, where its group has no INVENTORY rule (D-71).</summary>
    private async Task AssertNeverActiveAndStockedWithoutRuleAsync(Guid item, Guid company) =>
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.item_company c JOIN kernel.item i ON i.id = c.item_id WHERE c.item_id = @item AND c.company_id = @company AND c.status = 'Active' AND i.item_type = 'Stocked'", Ct, ("item", item), ("company", company)));

    /// <summary>A new group with its own INVENTORY and any-reason INVENTORY_ADJUSTMENT rules in SE01; the INVENTORY rule first.</summary>
    private async Task<(string Group, IReadOnlyList<Guid> Rules)> GroupWithRulesAsync(string key)
    {
        string group = await _data.GroupAsync(key);
        (Guid inventory, Guid adjustment) = await _data.StockedRulesAsync(Se01, group, key);
        return (group, [inventory, adjustment]);
    }

    private async Task<IReadOnlyList<Guid>> PostingRulesAsync(Guid draft)
    {
        string ids = (string)(await _host.ScalarAsync("SELECT string_agg(DISTINCT l.posting_rule_id::text, ',') FROM kernel.journal_line l JOIN kernel.journal_entry e ON e.id = l.journal_entry_id WHERE e.source_document_id = @id", Ct, ("id", draft)))!;
        return [.. ids.Split(',').Select(Guid.Parse)];
    }

    private Task<CommandReply> EndAsync(Guid rule, string key) =>
        _host.PostAsync($"/v1/kernel/posting-profile-rules/{rule}/end", new { validTo = "2026-07-01" }, key, ifMatch: "\"1\"", cancellationToken: Ct);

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
}
