using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Organisation;
using Themis.Kernel.Posting;
using Themis.Kernel.Primitives;
using static Themis.Integration.Tests.Organisation.AccountTestData;

namespace Themis.Integration.Tests.Posting;

/// <summary>
/// The posting profile rule commands end to end (milestone 2 step 5 brief, Tests; D-71): the CREATE rule checks R-PP-07,
/// R-PP-04 and R-PP-06 each alone and all together, the same account checks on UPDATE, the 400s that carry no rule, the
/// P5-8 split of UPDATE with its resolution, journal line and payload effects and its in-place exception, END with and
/// without the R-PP-05 check, and the POSTING_PROFILE_RULE.READ queries.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class PostingProfileRuleCommandTests : IAsyncLifetime
{
    private const string Rules = "/v1/kernel/posting-profile-rules";
    private const string Groups = "/v1/kernel/item-posting-groups";
    private const string Adjustments = "/v1/kernel/inventory-adjustments";
    private const string June = "2026-06-15";
    private const string RuleEvents = "FROM kernel.outbox_event WHERE aggregate_type = 'POSTING_PROFILE_RULE'";

    private static readonly Guid Inventory1460 = Milestone1GeneralLedgerFixture.InventoryAccountId;
    private static readonly Guid TestAdj = Milestone1GeneralLedgerFixture.AdjustmentAccountId;
    private static readonly Guid InventoryRule = Milestone1GeneralLedgerFixture.InventoryRuleId;
    private static readonly Guid Warehouse = Milestone1OrganisationFixture.WarehouseId;

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;
    private int _sequence;

    public PostingProfileRuleCommandTests(PostgresFixture db)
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
        await _db.TruncateAsync(CancellationToken.None);
        await _host.DisposeAsync();
    }

    // ---- CREATE and UPDATE rule checks (R-PP-07, R-PP-04, R-PP-06) ---------------------------------------------------

    [Fact]
    public async Task R_PP_07_R_PP_04_R_PP_06_D_55_CREATE_rejects_a_ship_to_scope_a_tax_code_another_chart_a_non_Active_account_a_wrong_control_flag_and_a_key_outside_the_role_each_with_422_and_all_together()
    {
        string group = await CreateGroupAsync();
        Guid k3 = await CreateChartAsync("K3");
        (Guid otherChart, _) = await CreateAccountAsync(_host, "6971", chart: k3, cancellationToken: Ct);
        (Guid blocked, _) = await CreateAccountAsync(_host, "6972", cancellationToken: Ct);
        await SetStatusAsync(_db, blocked, MasterDataStatus.Blocked, Ct);
        (Guid blockedControlOtherChart, _) = await CreateAccountAsync(_host, "1469", "Asset", isControl: true, chart: k3, cancellationToken: Ct);
        await SetStatusAsync(_db, blockedControlOtherChart, MasterDataStatus.Blocked, Ct);
        long rulesBefore = await _host.CountAsync("kernel.posting_profile_rule", Ct);

        CommandReply shipTo = await CreateRuleAsync("c-ship", AccountRoles.CostOfGoodsSold, TestAdj, itemPostingGroup: group, shipToScope: "Domestic");
        CommandReply tax = await CreateRuleAsync("c-tax", AccountRoles.Revenue, TestAdj, itemPostingGroup: group, taxCodeId: Guid.NewGuid());
        CommandReply chart = await CreateRuleAsync("c-chart", AccountRoles.InventoryAdjustment, otherChart, itemPostingGroup: group, reasonCode: "Scrap");
        CommandReply status = await CreateRuleAsync("c-status", AccountRoles.InventoryAdjustment, blocked, itemPostingGroup: group, reasonCode: "Other");
        CommandReply control = await CreateRuleAsync("c-control", AccountRoles.Inventory, TestAdj, itemPostingGroup: group);
        CommandReply key = await CreateRuleAsync("c-key", AccountRoles.InventoryAdjustment, TestAdj, itemPostingGroup: group, reasonCode: "CountDifference", partyPostingGroup: "Domestic");
        // All six at once: REVENUE with a ship-to scope, a tax code and a party group, on a Blocked control account of another chart.
        CommandReply all = await CreateRuleAsync("c-all", AccountRoles.Revenue, blockedControlOtherChart, itemPostingGroup: group, shipToScope: "EU", taxCodeId: Guid.NewGuid(), partyPostingGroup: "EU");

        AssertSingle(shipTo, "R-PP-07", "ship_to_scope_not_available");
        AssertSingle(tax, "R-PP-07", "tax_code_not_available");
        AssertSingle(chart, "R-PP-07", "account_other_chart");
        AssertSingle(status, "R-PP-07", "account_not_active");
        AssertSingle(control, "R-PP-04", "account_control_mismatch");
        AssertSingle(key, "R-PP-06", "key_not_in_role");

        Assert.Equal(422, all.Status);
        Assert.Equal(
            new (string?, string)[] { ("R-PP-04", "account_control_mismatch"), ("R-PP-06", "key_not_in_role"), ("R-PP-07", "account_not_active"), ("R-PP-07", "account_other_chart"), ("R-PP-07", "ship_to_scope_not_available"), ("R-PP-07", "tax_code_not_available") },
            Errors(all).OrderBy(error => error.RuleId, StringComparer.Ordinal).ThenBy(error => error.Code, StringComparer.Ordinal).ToArray());

        Assert.Equal(rulesBefore, await _host.CountAsync("kernel.posting_profile_rule", Ct));
        Assert.Equal(0L, await _host.ScalarAsync($"SELECT count(*) {RuleEvents}", Ct));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.audit_event WHERE entity_type = 'PostingProfileRule' AND command_name NOT LIKE 'SYSTEM.%'", Ct));
    }

    [Fact]
    public async Task R_PP_07_R_PP_04_UPDATE_checks_the_new_accounts_chart_status_and_control_flag_each_with_422_and_all_together_and_changes_nothing()
    {
        Guid k3 = await CreateChartAsync("K3");
        (Guid otherChart, _) = await CreateAccountAsync(_host, "1468", "Asset", isControl: true, chart: k3, cancellationToken: Ct);
        (Guid blocked, _) = await CreateAccountAsync(_host, "1467", "Asset", isControl: true, cancellationToken: Ct);
        await SetStatusAsync(_db, blocked, MasterDataStatus.Blocked, Ct);
        (Guid blockedNonControlOtherChart, _) = await CreateAccountAsync(_host, "6973", chart: k3, cancellationToken: Ct);
        await SetStatusAsync(_db, blockedNonControlOtherChart, MasterDataStatus.Blocked, Ct);

        CommandReply chart = await UpdateRuleAsync(InventoryRule, "u-chart", otherChart, "2026-07-01", "\"1\"");
        CommandReply status = await UpdateRuleAsync(InventoryRule, "u-status", blocked, "2026-07-01", "\"1\"");
        CommandReply control = await UpdateRuleAsync(InventoryRule, "u-control", TestAdj, "2026-07-01", "\"1\"");
        CommandReply all = await UpdateRuleAsync(InventoryRule, "u-all", blockedNonControlOtherChart, "2026-07-01", "\"1\"");

        AssertSingle(chart, "R-PP-07", "account_other_chart");
        AssertSingle(status, "R-PP-07", "account_not_active");
        AssertSingle(control, "R-PP-04", "account_control_mismatch");
        Assert.Equal(422, all.Status);
        Assert.Equal(
            new (string?, string)[] { ("R-PP-04", "account_control_mismatch"), ("R-PP-07", "account_not_active"), ("R-PP-07", "account_other_chart") },
            Errors(all).OrderBy(error => error.RuleId, StringComparer.Ordinal).ThenBy(error => error.Code, StringComparer.Ordinal).ToArray());

        // The versioned update and everything after it rolled back with the rejection.
        Assert.Equal(1L, await _host.ScalarAsync("SELECT version FROM kernel.posting_profile_rule WHERE id = @id", Ct, ("id", InventoryRule)));
        Assert.Null(await _host.ScalarAsync("SELECT valid_to FROM kernel.posting_profile_rule WHERE id = @id", Ct, ("id", InventoryRule)));
        Assert.Equal(Inventory1460, await _host.ScalarAsync("SELECT account_id FROM kernel.posting_profile_rule WHERE id = @id", Ct, ("id", InventoryRule)));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.posting_profile_rule WHERE account_role = 'INVENTORY'", Ct));
        Assert.Equal(0L, await _host.ScalarAsync($"SELECT count(*) {RuleEvents}", Ct));
    }

    // ---- 400s ----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task R_API_03_D_71_P5_8_a_BANK_rule_an_unknown_item_posting_group_and_a_fixed_field_in_UPDATE_or_END_are_400_without_a_ruleId_and_nothing_is_stored()
    {
        long rulesBefore = await _host.CountAsync("kernel.posting_profile_rule", Ct);

        CommandReply bank = await CreateRuleAsync("bad-bank", AccountRoles.Bank, TestAdj);
        CommandReply unknownGroup = await CreateRuleAsync("bad-group", AccountRoles.Inventory, Inventory1460, itemPostingGroup: "NO_SUCH_GROUP");
        CommandReply updateRole = await _host.PostAsync(UpdateRoute(InventoryRule), new { accountId = Inventory1460, effectiveFrom = "2026-07-01", accountRole = "INVENTORY" }, "bad-upd-role", ifMatch: "\"1\"", cancellationToken: Ct);
        CommandReply updateGroup = await _host.PostAsync(UpdateRoute(InventoryRule), new { accountId = Inventory1460, effectiveFrom = "2026-07-01", itemPostingGroup = "TRADE_GOODS" }, "bad-upd-group", ifMatch: "\"1\"", cancellationToken: Ct);
        CommandReply updateValidTo = await _host.PostAsync(UpdateRoute(InventoryRule), new { accountId = Inventory1460, effectiveFrom = "2026-07-01", validTo = "2026-12-01" }, "bad-upd-to", ifMatch: "\"1\"", cancellationToken: Ct);
        CommandReply endReason = await _host.PostAsync(EndRoute(Milestone1GeneralLedgerFixture.ScrapRuleId), new { validTo = "2026-09-01", reasonCode = "Scrap" }, "bad-end-reason", ifMatch: "\"1\"", cancellationToken: Ct);
        CommandReply endFrom = await _host.PostAsync(EndRoute(InventoryRule), new { validTo = "2026-09-01", validFrom = "2026-01-01" }, "bad-end-from", ifMatch: "\"1\"", cancellationToken: Ct);

        AssertInvalid(bank, "account_role_not_rule_mapped", "accountRole");
        AssertInvalid(unknownGroup, "item_posting_group_unknown", "itemPostingGroup");
        AssertInvalid(updateRole, "posting_rule_field_fixed", "accountRole");
        AssertInvalid(updateGroup, "posting_rule_field_fixed", "itemPostingGroup");
        AssertInvalid(updateValidTo, "posting_rule_field_fixed", "validTo");
        AssertInvalid(endReason, "posting_rule_field_fixed", "reasonCode");
        AssertInvalid(endFrom, "posting_rule_field_fixed", "validFrom");

        Assert.Equal(rulesBefore, await _host.CountAsync("kernel.posting_profile_rule", Ct));
        Assert.Equal(0L, await _host.ScalarAsync($"SELECT count(*) {RuleEvents}", Ct));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.audit_event WHERE entity_type = 'PostingProfileRule' AND command_name NOT LIKE 'SYSTEM.%'", Ct));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT max(version) FROM kernel.posting_profile_rule", Ct));
        // RR-51: the shape checks run before the transaction and are never stored as a key's result.
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.idempotency_record WHERE key IN ('bad-bank', 'bad-upd-role', 'bad-upd-group', 'bad-upd-to', 'bad-end-reason', 'bad-end-from')", Ct));
    }

    // ---- UPDATE (P5-8) -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task P5_8_D_71_R_MD_02_UPDATE_splits_the_rule_at_D_resolution_gives_the_old_account_before_D_and_the_new_from_D_posted_lines_keep_their_rule_and_the_payloads_link_predecessor_and_successor()
    {
        (Guid inventory1461, _) = await CreateAccountAsync(_host, "1461", "Asset", isControl: true, cancellationToken: Ct);
        Guid item = await CreateStockedItemAsync("TRADE_GOODS");
        CommandReply posted = await PostAdjustmentAsync("upd-post", item);
        Assert.True(posted.Status == 200, posted.Body);
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.journal_line WHERE posting_rule_id = @id", Ct, ("id", InventoryRule)));

        // P5-8: the in-place exception is only for an unreferenced rule; D at valid_from of a referenced rule is out of range.
        CommandReply atValidFrom = await UpdateRuleAsync(InventoryRule, "upd-at-from", inventory1461, "2026-01-01", "\"1\"");
        Assert.Equal(422, atValidFrom.Status);
        Assert.Equal(("R-MD-02", "posting_rule_date_out_of_range"), (atValidFrom.RuleId, atValidFrom.Code));

        CommandReply reply = await UpdateRuleAsync(InventoryRule, "upd-split", inventory1461, "2026-07-01", "\"1\"");

        Assert.True(reply.Status == 200, reply.Body);
        JsonNode successor = reply.Json!["rule"]!;
        JsonNode predecessor = reply.Json["predecessor"]!;
        Guid successorId = successor["id"]!.GetValue<Guid>();
        Assert.NotEqual(InventoryRule, successorId);
        Assert.Equal("\"1\"", reply.ETag);
        Assert.Equal((InventoryRule, Inventory1460, "2026-01-01", "2026-07-01", 2L), (predecessor["id"]!.GetValue<Guid>(), predecessor["accountId"]!.GetValue<Guid>(), predecessor["validFrom"]!.GetValue<string>(), predecessor["validTo"]!.GetValue<string>(), predecessor["version"]!.GetValue<long>()));
        Assert.Equal((inventory1461, "2026-07-01", (string?)null, 1L), (successor["accountId"]!.GetValue<Guid>(), successor["validFrom"]!.GetValue<string>(), successor["validTo"]?.GetValue<string>(), successor["version"]!.GetValue<long>()));
        // Same role, keys and end.
        Assert.Equal(("INVENTORY", "TRADE_GOODS", Se01), (successor["accountRole"]!.GetValue<string>(), successor["itemPostingGroup"]!.GetValue<string>(), successor["companyId"]!.GetValue<Guid>()));
        Assert.Null(successor["reasonCode"]?.GetValue<string>());
        Assert.Equal(2L, await _host.ScalarAsync("SELECT count(*) FROM kernel.posting_profile_rule WHERE account_role = 'INVENTORY' AND item_posting_group = 'TRADE_GOODS'", Ct));

        // Resolution: the old account before D, the new one from D.
        IAccountResolver resolver = _host.Services.GetRequiredService<IAccountResolver>();
        await using (IKernelUnitOfWork unitOfWork = await _host.Services.GetRequiredService<IUnitOfWorkFactory>().BeginAsync(UnitOfWorkContext.Installation, Ct))
        {
            PostingKeys keys = new(Code.From("TRADE_GOODS"));
            Result<AccountResolution> before = await resolver.ResolveAsync(unitOfWork, Se01, AccountRoles.Inventory, BusinessDate.Parse("2026-06-30"), keys, Ct);
            Result<AccountResolution> from = await resolver.ResolveAsync(unitOfWork, Se01, AccountRoles.Inventory, BusinessDate.Parse("2026-07-01"), keys, Ct);
            Assert.True(before.IsSuccess);
            Assert.Equal((Inventory1460, InventoryRule), (before.Value.AccountId, before.Value.PostingRuleId));
            Assert.True(from.IsSuccess);
            Assert.Equal((inventory1461, successorId), (from.Value.AccountId, from.Value.PostingRuleId));
        }

        // Posted lines keep their rule and account.
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.journal_line WHERE posting_rule_id = @id AND account_id = @account", Ct, ("id", InventoryRule), ("account", Inventory1460)));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.journal_line WHERE posting_rule_id = @id", Ct, ("id", successorId)));

        // Two POSTING_PROFILE_RULE_UPDATED events linking the two rows, and one audit event per row.
        const string updated = "FROM kernel.outbox_event WHERE event_type = 'POSTING_PROFILE_RULE_UPDATED'";
        Assert.Equal(2L, await _host.ScalarAsync($"SELECT count(*) {updated}", Ct));
        Assert.Equal(successorId.ToString(), await _host.ScalarAsync($"SELECT payload->>'successorId' {updated} AND aggregate_id = @id", Ct, ("id", InventoryRule)));
        Assert.Null(await _host.ScalarAsync($"SELECT payload->>'predecessorId' {updated} AND aggregate_id = @id", Ct, ("id", InventoryRule)));
        Assert.Equal("2026-07-01", await _host.ScalarAsync($"SELECT payload->'rule'->>'validTo' {updated} AND aggregate_id = @id", Ct, ("id", InventoryRule)));
        Assert.Equal(InventoryRule.ToString(), await _host.ScalarAsync($"SELECT payload->>'predecessorId' {updated} AND aggregate_id = @id", Ct, ("id", successorId)));
        Assert.Null(await _host.ScalarAsync($"SELECT payload->>'successorId' {updated} AND aggregate_id = @id", Ct, ("id", successorId)));
        Assert.Equal(2L, await _host.ScalarAsync("SELECT count(*) FROM kernel.audit_event WHERE command_name = 'POSTING_PROFILE_RULE.UPDATE' AND entity_type = 'PostingProfileRule'", Ct));
    }

    [Fact]
    public async Task P5_8_D_71_an_in_place_UPDATE_of_an_unreferenced_rule_at_its_valid_from_changes_the_account_in_place_with_one_row_change_and_one_event()
    {
        (Guid inventory1462, _) = await CreateAccountAsync(_host, "1462", "Asset", isControl: true, cancellationToken: Ct);
        string group = await CreateGroupAsync();
        CommandReply created = await CreateRuleAsync("inplace-create", AccountRoles.Inventory, Inventory1460, itemPostingGroup: group);
        Assert.True(created.Status == 200, created.Body);
        Guid rule = created.Json!["id"]!.GetValue<Guid>();

        CommandReply reply = await UpdateRuleAsync(rule, "inplace-update", inventory1462, "2026-01-01", "\"1\"");

        Assert.True(reply.Status == 200, reply.Body);
        Assert.Equal("\"2\"", reply.ETag);
        Assert.Null(reply.Json!["predecessor"]);
        JsonNode changed = reply.Json["rule"]!;
        Assert.Equal((rule, inventory1462, "2026-01-01", (string?)null, 2L), (changed["id"]!.GetValue<Guid>(), changed["accountId"]!.GetValue<Guid>(), changed["validFrom"]!.GetValue<string>(), changed["validTo"]?.GetValue<string>(), changed["version"]!.GetValue<long>()));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.posting_profile_rule WHERE item_posting_group = @group", Ct, ("group", group)));
        Assert.Equal(inventory1462, await _host.ScalarAsync("SELECT account_id FROM kernel.posting_profile_rule WHERE id = @id", Ct, ("id", rule)));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE event_type = 'POSTING_PROFILE_RULE_UPDATED'", Ct));
        Assert.Equal(rule, await _host.ScalarAsync("SELECT aggregate_id FROM kernel.outbox_event WHERE event_type = 'POSTING_PROFILE_RULE_UPDATED'", Ct));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.audit_event WHERE command_name = 'POSTING_PROFILE_RULE.UPDATE'", Ct));
        Assert.Equal(inventory1462.ToString(), await _host.ScalarAsync("SELECT changes->'accountId'->>'after' FROM kernel.audit_event WHERE command_name = 'POSTING_PROFILE_RULE.UPDATE'", Ct));
    }

    // ---- END (D-71) --------------------------------------------------------------------------------------------------

    [Fact]
    public async Task D_71_R_PP_05_END_sets_valid_to_and_writes_POSTING_PROFILE_RULE_ENDED_and_END_of_a_rule_whose_role_is_not_counted_runs_no_completeness_check()
    {
        // TRADE_GOODS is active for a Stocked item, so the counted roles INVENTORY and INVENTORY_ADJUSTMENT must stay covered.
        await CreateStockedItemAsync("TRADE_GOODS");
        CommandReply cogs = await CreateRuleAsync("end-cogs", AccountRoles.CostOfGoodsSold, TestAdj, itemPostingGroup: "TRADE_GOODS");
        Assert.True(cogs.Status == 200, cogs.Body);
        Guid cogsRule = cogs.Json!["id"]!.GetValue<Guid>();

        // COGS is not counted in Phase 0 (P5-3): ending the group's only COGS rule leaves no gap the check would report.
        CommandReply ended = await _host.PostAsync(EndRoute(cogsRule), new { validTo = "2026-03-01" }, "end-cogs-end", ifMatch: "\"1\"", cancellationToken: Ct);
        // A counted role: ending the INVENTORY rule at the same date opens a gap and is rejected under R-PP-05.
        CommandReply counted = await _host.PostAsync(EndRoute(InventoryRule), new { validTo = "2026-03-01" }, "end-inventory", ifMatch: "\"1\"", cancellationToken: Ct);

        Assert.True(ended.Status == 200, ended.Body);
        Assert.Equal("\"2\"", ended.ETag);
        Assert.Equal(("2026-01-01", "2026-03-01", 2L), (ended.Json!["validFrom"]!.GetValue<string>(), ended.Json["validTo"]!.GetValue<string>(), ended.Json["version"]!.GetValue<long>()));
        Assert.Equal(new DateOnly(2026, 3, 1), await _host.ScalarAsync("SELECT valid_to FROM kernel.posting_profile_rule WHERE id = @id", Ct, ("id", cogsRule)));
        const string endedEvents = "FROM kernel.outbox_event WHERE event_type = 'POSTING_PROFILE_RULE_ENDED'";
        Assert.Equal(1L, await _host.ScalarAsync($"SELECT count(*) {endedEvents}", Ct));
        Assert.Equal(cogsRule, await _host.ScalarAsync($"SELECT aggregate_id {endedEvents}", Ct));
        Assert.Equal("2026-03-01", await _host.ScalarAsync($"SELECT payload->>'validTo' {endedEvents}", Ct));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.audit_event WHERE command_name = 'POSTING_PROFILE_RULE.END'", Ct));
        Assert.Equal("2026-03-01", await _host.ScalarAsync("SELECT changes->'validTo'->>'after' FROM kernel.audit_event WHERE command_name = 'POSTING_PROFILE_RULE.END'", Ct));

        Assert.Equal(422, counted.Status);
        Assert.Equal(("R-PP-05", "posting_profile_incomplete"), (counted.RuleId, counted.Code));
        Assert.Null(await _host.ScalarAsync("SELECT valid_to FROM kernel.posting_profile_rule WHERE id = @id", Ct, ("id", InventoryRule)));
    }

    // ---- READ --------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task D_71_POSTING_PROFILE_RULE_READ_GET_by_id_and_the_company_list_filtered_by_role_and_date()
    {
        CommandReply ended = await CreateRuleAsync("read-cogs", AccountRoles.CostOfGoodsSold, TestAdj, itemPostingGroup: "TRADE_GOODS", validTo: "2026-07-01");
        Assert.True(ended.Status == 200, ended.Body);
        Guid cogsRule = ended.Json!["id"]!.GetValue<Guid>();

        CommandReply one = await _host.GetAsync($"{Rules}/{InventoryRule}", cancellationToken: Ct);
        CommandReply missing = await _host.GetAsync($"{Rules}/{Guid.NewGuid()}", cancellationToken: Ct);
        CommandReply clerk = await _host.GetAsync($"{Rules}/{InventoryRule}", subject: TestUsers.ClerkSubject, cancellationToken: Ct);
        JsonArray all = await ListAsync(null, null);
        JsonArray adjustments = await ListAsync("INVENTORY_ADJUSTMENT", "2026-06-15");
        JsonArray cogsInJune = await ListAsync("COGS", "2026-06-15");
        JsonArray cogsInJuly = await ListAsync("COGS", "2026-07-01");
        JsonArray beforeValidity = await ListAsync(null, "2025-12-31");

        Assert.True(one.Status == 200, one.Body);
        Assert.Equal("\"1\"", one.ETag);
        Assert.Equal((InventoryRule, Se01, "INVENTORY", "TRADE_GOODS", Inventory1460, Bas, "2026-01-01"),
            (one.Json!["id"]!.GetValue<Guid>(), one.Json["companyId"]!.GetValue<Guid>(), one.Json["accountRole"]!.GetValue<string>(), one.Json["itemPostingGroup"]!.GetValue<string>(), one.Json["accountId"]!.GetValue<Guid>(), one.Json["chartId"]!.GetValue<Guid>(), one.Json["validFrom"]!.GetValue<string>()));
        Assert.Null(one.Json["validTo"]?.GetValue<string>());
        Assert.Equal(404, missing.Status);
        Assert.Equal("posting_rule_not_found", missing.Code);
        Assert.Equal(403, clerk.Status);

        Assert.Equal(6, all.Count);
        Assert.Equal(
            new[] { Milestone1GeneralLedgerFixture.InventoryAdjustmentRuleId, Milestone1GeneralLedgerFixture.ScrapRuleId, Milestone1GeneralLedgerFixture.OtherRuleId, Milestone1GeneralLedgerFixture.OpeningBalanceRuleId }.Order().ToArray(),
            adjustments.Select(rule => rule!["id"]!.GetValue<Guid>()).Order().ToArray());
        Assert.All(adjustments, rule => Assert.Equal("INVENTORY_ADJUSTMENT", rule!["accountRole"]!.GetValue<string>()));
        Assert.Equal(cogsRule, Assert.Single(cogsInJune)!["id"]!.GetValue<Guid>());
        Assert.Empty(cogsInJuly);
        Assert.Empty(beforeValidity);
    }

    // ---- helpers -----------------------------------------------------------------------------------------------------

    private static string UpdateRoute(Guid id) => $"{Rules}/{id}/update";

    private static string EndRoute(Guid id) => $"{Rules}/{id}/end";

    private Task<CommandReply> CreateRuleAsync(string key, string role, Guid account, string? itemPostingGroup = null, string? shipToScope = null, Guid? taxCodeId = null, string? reasonCode = null, string? partyPostingGroup = null, string validFrom = "2026-01-01", string? validTo = null) =>
        _host.PostAsync(Rules, new { companyId = Se01, accountRole = role, accountId = account, validFrom, validTo, itemPostingGroup, partyPostingGroup, shipToScope, taxCodeId, reasonCode }, key, cancellationToken: Ct);

    private Task<CommandReply> UpdateRuleAsync(Guid id, string key, Guid account, string effectiveFrom, string ifMatch) =>
        _host.PostAsync(UpdateRoute(id), new { accountId = account, effectiveFrom }, key, ifMatch: ifMatch, cancellationToken: Ct);

    private async Task<string> CreateGroupAsync()
    {
        string code = "PPR-" + Guid.NewGuid().ToString("N")[..12].ToUpperInvariant();
        CommandReply reply = await _host.PostAsync(Groups, new { code, name = "Group " + code }, "group-" + code, cancellationToken: Ct);
        Assert.True(reply.Status == 200, reply.Body);
        return code;
    }

    private async Task<Guid> CreateChartAsync(string code)
    {
        CommandReply reply = await _host.PostAsync(OrganisationBodies.Charts, new { code, name = code + "-kontoplan" }, "chart-" + code, cancellationToken: Ct);
        Assert.True(reply.Status == 200, reply.Body);
        return reply.Json!["id"]!.GetValue<Guid>();
    }

    private async Task<Guid> CreateStockedItemAsync(string group)
    {
        string number = $"PPR-ITEM-{++_sequence}";
        CommandReply reply = await _host.PostAsync("/v1/kernel/items", new { companyId = Se01, itemNumber = number, description = $"Item {number}", itemType = "Stocked", baseUnit = "H87", lotTracking = "None", itemPostingGroup = group, taxClass = "Standard", costingMethod = "MovingAverage", salesAllowed = true, purchaseAllowed = true }, "item-" + number, subject: TestUsers.ClerkSubject, cancellationToken: Ct);
        Assert.True(reply.Status == 200, reply.Body);
        return reply.Json!["id"]!.GetValue<Guid>();
    }

    private async Task<CommandReply> PostAdjustmentAsync(string key, Guid item)
    {
        object[] lines = [new { lineNumber = 1, itemId = item, quantity = "10", warehouseId = (Guid?)null, stockStatus = "Available", enteredUnitCost = "2.00" }];
        CommandReply draft = await _host.PostAsync(Adjustments, new { companyId = Se01, documentDate = June, reasonCode = "CountDifference", warehouseId = Warehouse, postingDate = June, lines }, key + "-create", cancellationToken: Ct);
        Assert.True(draft.Status == 200, draft.Body);
        Guid id = draft.Json!["id"]!.GetValue<Guid>();
        return await _host.PostAsync($"{Adjustments}/{id}/post", null, key, ifMatch: "\"1\"", cancellationToken: Ct);
    }

    private async Task<JsonArray> ListAsync(string? role, string? date)
    {
        List<string> query = [];
        if (role is not null)
        {
            query.Add("accountRole=" + role);
        }

        if (date is not null)
        {
            query.Add("date=" + date);
        }

        string path = $"/v1/kernel/companies/{Se01}/posting-profile-rules" + (query.Count == 0 ? string.Empty : "?" + string.Join("&", query));
        CommandReply reply = await _host.GetAsync(path, cancellationToken: Ct);
        Assert.True(reply.Status == 200, reply.Body);
        return reply.Json!.AsArray();
    }

    private static IEnumerable<(string? RuleId, string Code)> Errors(CommandReply reply) =>
        reply.Json!["errors"]!.AsArray().Select(error => (error!["ruleId"]?.GetValue<string>(), error["code"]!.GetValue<string>()));

    private static void AssertSingle(CommandReply reply, string ruleId, string code)
    {
        Assert.True(reply.Status == 422, reply.Body);
        Assert.Equal((ruleId, code), (reply.RuleId, reply.Code));
        Assert.Equal((ruleId, code), Assert.Single(Errors(reply)));
    }

    private static void AssertInvalid(CommandReply reply, string code, string field)
    {
        Assert.True(reply.Status == 400, reply.Body);
        Assert.Equal(code, reply.Code);
        Assert.Null(reply.RuleId);
        Assert.All(Errors(reply), error => Assert.Null(error.RuleId));
        Assert.Contains(field, reply.Json!["errors"]![0]!["details"]!["field"]!.GetValue<string>(), StringComparison.Ordinal);
    }
}
