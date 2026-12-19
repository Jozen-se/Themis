using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Posting;
using static Themis.Integration.Tests.MasterData.LifecycleTestData;

namespace Themis.Integration.Tests.MasterData;

/// <summary>
/// The races of milestone 2 step 7a (P7-1, P7-2, P7-13; RR-67 item part, RR-145): a posting reads every status after its
/// company row lock, every BLOCK and DEACTIVATE takes that row FOR UPDATE after its own plain versioned update, and the
/// activations take it FOR SHARE before the D-71 check. Each test holds one transaction open at the lock under test through
/// a seam (docs/development/test-seams.md) and checks that the other waits, not only the outcome.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class LifecycleRaceTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;
    private LifecycleTestData _data = null!;

    public LifecycleRaceTests(PostgresFixture db)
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
        _host.OrganisationLifecycleSeam.AfterLocks = null;
        _host.ItemCompanyLifecycleSeam.AfterLocks = null;
        _host.PostingProfileRuleSeam.AfterLocks = null;
        await _host.DisposeAsync();
    }

    [Fact]
    public async Task RR_67_D_43_P7_1_a_posting_holds_the_company_row_ITEM_COMPANY_BLOCK_waits_and_the_posting_commits_with_the_item_Active_its_new_balance_and_cost_rows_pass_the_blocks_update()
    {
        (Guid item, Guid row) = await _data.ItemAsync("RACE-A");
        Guid draft = await _data.DraftAsync(item, DefaultWarehouse, "race-a");
        Gate gate = new();
        _host.PostingLockSeam.AfterCompanyLock = (_, _, ct) => gate.HoldAsync(ct);

        Task<CommandReply> posting = _data.PostAsync(draft, "race-a-post");
        await gate.Paused.WaitAsync(Wait, Ct);
        _host.PostingLockSeam.AfterCompanyLock = null;
        // BLOCK's plain versioned update of the row passes; it then waits for the company row FOR UPDATE behind the posting's FOR SHARE.
        Task<CommandReply> block = _data.ItemCompanyAsync(row, "block", 1, "race-a-block", "Quality hold");
        await _host.WaitForLockWaiterAsync(Ct);
        Assert.False(block.IsCompleted);

        gate.Release();
        CommandReply posted = await posting.WaitAsync(Wait, Ct);
        CommandReply blocked = await block.WaitAsync(Wait, Ct);

        Assert.True(posted.Status == 200, posted.Body);
        Assert.True(blocked.Status == 200, blocked.Body);
        // The posting inserted the item's first balance and cost rows, whose foreign-key KEY SHARE on the ItemCompany row passed BLOCK's update.
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.stock_balance WHERE item_id = @id", Ct, ("id", item)));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.item_cost_state WHERE item_id = @id", Ct, ("id", item)));
        Assert.Equal("Blocked", await _data.StatusAsync("item_company", row));
        Assert.Equal(0L, _host.Retries);
    }

    [Fact]
    public async Task RR_67_D_43_P7_1_ITEM_COMPANY_BLOCK_holds_the_company_row_a_posting_waits_and_is_then_refused_with_item_not_active()
    {
        (Guid item, Guid row) = await _data.ItemAsync("RACE-B");
        Guid draft = await _data.DraftAsync(item, DefaultWarehouse, "race-b");
        Gate gate = new();
        _host.ItemCompanyLifecycleSeam.AfterLocks = (_, _, ct) => gate.HoldAsync(ct);

        Task<CommandReply> block = _data.ItemCompanyAsync(row, "block", 1, "race-b-block", "Quality hold");
        await gate.Paused.WaitAsync(Wait, Ct);
        // The posting's early read sees the committed Active row; its locked read after the company row decides.
        Task<CommandReply> posting = _data.PostAsync(draft, "race-b-post");
        await _host.WaitForLockWaiterAsync(Ct);
        Assert.False(posting.IsCompleted);

        gate.Release();
        Assert.True((await block.WaitAsync(Wait, Ct)).Status == 200);
        CommandReply posted = await posting.WaitAsync(Wait, Ct);

        Assert.Equal(422, posted.Status);
        Assert.Equal((PostingGuardCodes.RuleId, PostingGuardCodes.ItemNotActive), (posted.RuleId, posted.Code));
        await _data.AssertNothingPostedAsync(draft);
        Assert.Equal(0L, _host.Retries);
    }

    [Fact]
    public async Task RR_67_P7_6_a_posting_holds_the_company_row_WAREHOUSE_BLOCK_waits_and_the_posting_commits_with_the_warehouse_Active()
    {
        Guid warehouse = await _data.WarehouseAsync("W2");
        (Guid item, _) = await _data.ItemAsync("RACE-WA");
        Guid draft = await _data.DraftAsync(item, warehouse, "race-wa");
        Gate gate = new();
        _host.PostingLockSeam.AfterCompanyLock = (_, _, ct) => gate.HoldAsync(ct);

        Task<CommandReply> posting = _data.PostAsync(draft, "race-wa-post");
        await gate.Paused.WaitAsync(Wait, Ct);
        _host.PostingLockSeam.AfterCompanyLock = null;
        Task<CommandReply> block = _data.WarehouseCommandAsync(warehouse, "block", 1, "race-wa-block", "Stocktake");
        await _host.WaitForLockWaiterAsync(Ct);
        Assert.False(block.IsCompleted);

        gate.Release();
        CommandReply posted = await posting.WaitAsync(Wait, Ct);
        CommandReply blocked = await block.WaitAsync(Wait, Ct);

        Assert.True(posted.Status == 200, posted.Body);
        Assert.True(blocked.Status == 200, blocked.Body);
        Assert.Equal("Blocked", await _data.StatusAsync("warehouse", warehouse));
        Assert.Equal(0L, _host.Retries);
    }

    [Fact]
    public async Task RR_67_P7_6_WAREHOUSE_BLOCK_holds_the_company_row_a_posting_waits_and_is_then_refused_with_warehouse_not_active()
    {
        Guid warehouse = await _data.WarehouseAsync("W2");
        (Guid item, _) = await _data.ItemAsync("RACE-WB");
        Guid draft = await _data.DraftAsync(item, warehouse, "race-wb");
        Gate gate = new();
        _host.OrganisationLifecycleSeam.AfterLocks = (_, _, _, ct) => gate.HoldAsync(ct);

        Task<CommandReply> block = _data.WarehouseCommandAsync(warehouse, "block", 1, "race-wb-block", "Stocktake");
        await gate.Paused.WaitAsync(Wait, Ct);
        Task<CommandReply> posting = _data.PostAsync(draft, "race-wb-post");
        await _host.WaitForLockWaiterAsync(Ct);
        Assert.False(posting.IsCompleted);

        gate.Release();
        Assert.True((await block.WaitAsync(Wait, Ct)).Status == 200);
        CommandReply posted = await posting.WaitAsync(Wait, Ct);

        Assert.Equal(422, posted.Status);
        Assert.Equal((PostingGuardCodes.RuleId, PostingGuardCodes.WarehouseNotActive), (posted.RuleId, posted.Code));
        await _data.AssertNothingPostedAsync(draft);
        Assert.Equal(0L, _host.Retries);
    }

    [Fact]
    public async Task P7_7_R_DOC_01_a_posting_holds_the_company_row_COMPANY_DEACTIVATE_waits_and_then_sees_the_posted_stock()
    {
        (Guid item, _) = await _data.ItemAsync("RACE-CA");
        Guid draft = await _data.DraftAsync(item, DefaultWarehouse, "race-ca");
        Gate gate = new();
        _host.PostingLockSeam.AfterCompanyLock = (_, _, ct) => gate.HoldAsync(ct);

        Task<CommandReply> posting = _data.PostAsync(draft, "race-ca-post");
        await gate.Paused.WaitAsync(Wait, Ct);
        _host.PostingLockSeam.AfterCompanyLock = null;
        // The versioned update of the company row waits behind the posting's FOR SHARE.
        Task<CommandReply> deactivate = _data.CompanyCommandAsync(Se01, "deactivate", 1, "race-ca-deactivate");
        await _host.WaitForLockWaiterAsync(Ct);
        Assert.False(deactivate.IsCompleted);

        gate.Release();
        CommandReply posted = await posting.WaitAsync(Wait, Ct);
        CommandReply deactivated = await deactivate.WaitAsync(Wait, Ct);

        Assert.True(posted.Status == 200, posted.Body);
        Assert.Equal(422, deactivated.Status);
        Assert.Equal(("R-DOC-01", "stock_on_hand"), (deactivated.RuleId, deactivated.Code));
        Assert.Equal("Active", await _data.StatusAsync("company", Se01));
        Assert.Equal(0L, _host.Retries);
    }

    [Fact]
    public async Task P7_7_R_DOC_01_COMPANY_DEACTIVATE_holds_the_company_row_a_posting_waits_and_is_then_refused_with_company_not_active()
    {
        (Guid item, _) = await _data.ItemAsync("RACE-CB");
        Gate gate = new();
        _host.OrganisationLifecycleSeam.AfterLocks = (_, _, _, ct) => gate.HoldAsync(ct);

        Task<CommandReply> deactivate = _data.CompanyCommandAsync(Se01, "deactivate", 1, "race-cb-deactivate");
        await gate.Paused.WaitAsync(Wait, Ct);
        // The guards ran before this draft existed; the draft's own check reads the committed Active company (P7-5: harmless, POST refuses it).
        Guid draft = await _data.DraftAsync(item, DefaultWarehouse, "race-cb");
        Task<CommandReply> posting = _data.PostAsync(draft, "race-cb-post");
        await _host.WaitForLockWaiterAsync(Ct);
        Assert.False(posting.IsCompleted);

        gate.Release();
        Assert.True((await deactivate.WaitAsync(Wait, Ct)).Status == 200);
        CommandReply posted = await posting.WaitAsync(Wait, Ct);

        Assert.Equal(422, posted.Status);
        Assert.Equal((PostingGuardCodes.RuleId, PostingGuardCodes.CompanyNotActive), (posted.RuleId, posted.Code));
        await _data.AssertNothingPostedAsync(draft);
        Assert.Equal(0L, _host.Retries);
    }

    [Fact]
    public async Task RR_145_P7_2_ITEM_COMPANY_UNBLOCK_holds_its_check_and_POSTING_PROFILE_RULE_END_of_the_groups_only_rule_waits_and_is_refused()
    {
        (string group, Guid row, Guid inventoryRule) = await BlockedItemInOwnGroupAsync("ua");
        Gate gate = new();
        _host.ItemCompanyLifecycleSeam.AfterLocks = (_, _, ct) => gate.HoldAsync(ct);

        Task<CommandReply> unblock = _data.ItemCompanyAsync(row, "unblock", 2, "rr145-ua-unblock");
        await gate.Paused.WaitAsync(Wait, Ct);
        Task<CommandReply> end = EndAsync(inventoryRule, "rr145-ua-end");
        await _host.WaitForLockWaiterAsync(Ct);
        Assert.False(end.IsCompleted);

        gate.Release();
        CommandReply unblocked = await unblock.WaitAsync(Wait, Ct);
        CommandReply ended = await end.WaitAsync(Wait, Ct);

        Assert.True(unblocked.Status == 200, unblocked.Body);
        Assert.Equal(422, ended.Status);
        Assert.Equal((PostingProfileIncomplete.RuleId, PostingProfileIncomplete.Code), (ended.RuleId, ended.Code));
        Assert.Contains(group, ended.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RR_145_P7_2_POSTING_PROFILE_RULE_END_of_the_groups_only_rule_holds_the_company_row_and_ITEM_COMPANY_UNBLOCK_waits_and_is_refused()
    {
        (_, Guid row, Guid inventoryRule) = await BlockedItemInOwnGroupAsync("ub");
        Gate gate = new();
        _host.PostingProfileRuleSeam.AfterLocks = (_, _, ct) => gate.HoldAsync(ct);

        Task<CommandReply> end = EndAsync(inventoryRule, "rr145-ub-end");
        await gate.Paused.WaitAsync(Wait, Ct);
        _host.PostingProfileRuleSeam.AfterLocks = null;
        Task<CommandReply> unblock = _data.ItemCompanyAsync(row, "unblock", 2, "rr145-ub-unblock");
        await _host.WaitForLockWaiterAsync(Ct);
        Assert.False(unblock.IsCompleted);

        gate.Release();
        CommandReply ended = await end.WaitAsync(Wait, Ct);
        CommandReply unblocked = await unblock.WaitAsync(Wait, Ct);

        Assert.True(ended.Status == 200, ended.Body);
        Assert.Equal(422, unblocked.Status);
        Assert.Equal((PostingProfileIncomplete.RuleId, PostingProfileIncomplete.Code), (unblocked.RuleId, unblocked.Code));
        Assert.Equal("Blocked", await _data.StatusAsync("item_company", row));
    }

    [Fact]
    public async Task R_DOC_01_P7_6_WAREHOUSE_BLOCK_holds_the_warehouse_and_a_WAREHOUSE_UPDATE_making_it_the_default_waits_and_gets_412_and_the_other_order_gets_412_on_BLOCK()
    {
        Guid first = await _data.WarehouseAsync("W2");
        Gate gate = new();
        _host.OrganisationLifecycleSeam.AfterLocks = (_, _, _, ct) => gate.HoldAsync(ct);

        Task<CommandReply> block = _data.WarehouseCommandAsync(first, "block", 1, "default-a-block", "Stocktake");
        await gate.Paused.WaitAsync(Wait, Ct);
        _host.OrganisationLifecycleSeam.AfterLocks = null;
        Task<CommandReply> makeDefault = _host.PostAsync(OrganisationBodies.WarehouseUpdate(first), new { name = "Warehouse W2", isDefault = true }, "default-a-update", ifMatch: "\"1\"", cancellationToken: Ct);
        await _host.WaitForLockWaiterAsync(Ct);
        Assert.False(makeDefault.IsCompleted);

        gate.Release();
        Assert.True((await block.WaitAsync(Wait, Ct)).Status == 200);
        CommandReply updated = await makeDefault.WaitAsync(Wait, Ct);
        Assert.Equal(412, updated.Status);
        Assert.True((bool)(await _host.ScalarAsync("SELECT is_default FROM kernel.warehouse WHERE id = @id", Ct, ("id", DefaultWarehouse)))!);

        // The other order: the default change commits first, so BLOCK's If-Match is stale, and with the new version it is warehouse_is_default.
        Guid second = await _data.WarehouseAsync("W3");
        CommandReply moved = await _host.PostAsync(OrganisationBodies.WarehouseUpdate(second), new { name = "Warehouse W3", isDefault = true }, "default-b-update", ifMatch: "\"1\"", cancellationToken: Ct);
        Assert.True(moved.Status == 200, moved.Body);
        CommandReply stale = await _data.WarehouseCommandAsync(second, "block", 1, "default-b-block", "Stocktake");
        CommandReply isDefault = await _data.WarehouseCommandAsync(second, "block", 2, "default-b-block-2", "Stocktake");
        Assert.Equal(412, stale.Status);
        Assert.Equal((422, "R-DOC-01", "warehouse_is_default"), (isDefault.Status, isDefault.RuleId, isDefault.Code));
    }

    [Fact]
    public async Task RR_67_P7_1_no_deadlock_between_ITEM_COMPANY_BLOCK_a_posting_and_COMPANY_UPDATE()
    {
        (Guid item, Guid row) = await _data.ItemAsync("RACE-DL");
        Guid draft = await _data.DraftAsync(item, DefaultWarehouse, "race-dl");
        Gate gate = new();
        _host.PostingLockSeam.AfterCompanyLock = (_, _, ct) => gate.HoldAsync(ct);

        Task<CommandReply> posting = _data.PostAsync(draft, "race-dl-post");
        await gate.Paused.WaitAsync(Wait, Ct);
        _host.PostingLockSeam.AfterCompanyLock = null;
        Task<CommandReply> block = _data.ItemCompanyAsync(row, "block", 1, "race-dl-block", "Quality hold");
        Task<CommandReply> update = _host.PostAsync(OrganisationBodies.CompanyUpdate(Se01), OrganisationBodies.Se01Update(legalName: TestPersonalData.Name("Renamed during a race AB")), "race-dl-company", ifMatch: "\"1\"", cancellationToken: Ct);
        await WaitForLockWaitersAsync(2);

        gate.Release();
        CommandReply[] replies = await Task.WhenAll(posting, block, update).WaitAsync(Wait, Ct);

        Assert.All(replies, reply => Assert.True(reply.Status == 200, reply.Body));
        Assert.Equal(0L, _host.Retries);
    }

    [Fact]
    public async Task RR_67_P7_13_no_deadlock_between_WAREHOUSE_BLOCK_a_default_change_on_its_site_and_a_posting_and_an_ITEM_CREATE_on_a_lower_id_warehouse()
    {
        Guid a = await _data.WarehouseAsync("W2");
        Guid b = await _data.WarehouseAsync("W3");
        Guid low = await LowerAsync(a, b);
        Guid high = low == a ? b : a;
        (Guid item, _) = await _data.ItemAsync("RACE-P713");
        Guid draft = await _data.DraftAsync(item, low, "race-p713");
        Gate gate = new();
        _host.PostingLockSeam.AfterCompanyLock = (_, _, ct) => gate.HoldAsync(ct);

        // The posting holds the company row FOR SHARE; BLOCK holds the higher-id warehouse and waits for the company row FOR UPDATE;
        // the default change holds the site and the warehouses below it and waits for the higher-id one.
        Task<CommandReply> posting = _data.PostAsync(draft, "race-p713-post");
        await gate.Paused.WaitAsync(Wait, Ct);
        _host.PostingLockSeam.AfterCompanyLock = null;
        Task<CommandReply> block = _data.WarehouseCommandAsync(high, "block", 1, "race-p713-block", "Stocktake");
        await WaitForLockWaitersAsync(1);
        Task<CommandReply> makeDefault = _host.PostAsync(OrganisationBodies.WarehouseUpdate(low), new { name = "Warehouse low", isDefault = true }, "race-p713-default", ifMatch: "\"1\"", cancellationToken: Ct);
        await WaitForLockWaitersAsync(2);
        // An item insert whose default warehouse is the lower-id one: its foreign-key KEY SHARE passes the default change's FOR NO KEY UPDATE.
        // It finishes while the other three are still held: its company row FOR SHARE is granted beside the posting's, and its
        // KEY SHARE on the lower-id warehouse passes the default change's FOR NO KEY UPDATE (with FOR UPDATE it would close a cycle).
        CommandReply created = await _data.CreateItemAsync("RACE-P713-ITEM", defaultWarehouse: low).WaitAsync(Wait, Ct);
        Assert.True(created.Status == 200, created.Body);
        Assert.False(posting.IsCompleted);
        Assert.False(block.IsCompleted);
        Assert.False(makeDefault.IsCompleted);

        gate.Release();
        CommandReply[] replies = await Task.WhenAll(posting, block, makeDefault).WaitAsync(Wait, Ct);

        Assert.All(replies, reply => Assert.True(reply.Status == 200, reply.Body));
        Assert.Equal("Blocked", await _data.StatusAsync("warehouse", high));
        Assert.True((bool)(await _host.ScalarAsync("SELECT is_default FROM kernel.warehouse WHERE id = @id", Ct, ("id", low)))!);
        Assert.Equal(0L, _host.Retries);
    }

    /// <summary>An item in a new group whose INVENTORY and INVENTORY_ADJUSTMENT rules are the group's only ones, with its row Blocked (version 2).</summary>
    private async Task<(string Group, Guid Row, Guid InventoryRule)> BlockedItemInOwnGroupAsync(string key)
    {
        string group = $"G{key}_{Guid.NewGuid():N}"[..12].ToUpperInvariant();
        CommandReply created = await _host.PostAsync("/v1/kernel/item-posting-groups", new { code = group, name = "Group " + group }, "group-" + key, cancellationToken: Ct);
        Assert.True(created.Status == 200, created.Body);
        Guid inventoryRule = await RuleAsync(AccountRoles.Inventory, Milestone1GeneralLedgerFixture.InventoryAccountId, group, key + "-inv");
        await RuleAsync(AccountRoles.InventoryAdjustment, Milestone1GeneralLedgerFixture.AdjustmentAccountId, group, key + "-adj");
        (_, Guid row) = await _data.ItemAsync("RR145-" + key.ToUpperInvariant(), group);
        CommandReply blocked = await _data.ItemCompanyAsync(row, "block", 1, "rr145-" + key + "-block", "Quality hold");
        Assert.True(blocked.Status == 200, blocked.Body);
        return (group, row, inventoryRule);
    }

    private async Task<Guid> RuleAsync(string role, Guid account, string group, string key)
    {
        CommandReply reply = await _host.PostAsync("/v1/kernel/posting-profile-rules", new { companyId = Se01, accountRole = role, accountId = account, validFrom = "2026-01-01", itemPostingGroup = group }, "rule-" + key, cancellationToken: Ct);
        Assert.True(reply.Status == 200, reply.Body);
        return reply.Json!["id"]!.GetValue<Guid>();
    }

    private Task<CommandReply> EndAsync(Guid rule, string key) =>
        _host.PostAsync($"/v1/kernel/posting-profile-rules/{rule}/end", new { validTo = "2026-07-01" }, key, ifMatch: "\"1\"", cancellationToken: Ct);

    private async Task<Guid> LowerAsync(Guid a, Guid b) =>
        (Guid)(await _host.ScalarAsync("SELECT least(@a::uuid, @b::uuid)", Ct, ("a", a), ("b", b)))!;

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
