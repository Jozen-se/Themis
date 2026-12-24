using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Npgsql;
using Themis.Integration.Tests.Invariants;
using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Organisation;
using Themis.Kernel.Persistence;
using Themis.Kernel.Posting;

namespace Themis.Integration.Tests.Posting;

/// <summary>
/// The integrity of the posting profile rule commands (milestone 2 step 5 brief, Tests; D-71): the R-MD-02 date and overlap
/// guards with the 23P01 mapping, P5-18's back-dating guard, R-MD-06 after the first rule, the D-69 composite keys with the
/// command check bypassed, idempotency, If-Match and the audit and outbox convention (R-API-01, R-API-02, R-AUD-01, P5-15),
/// the invariants I-06 and I-15 after an UPDATE of the INVENTORY rule's account, and P5-11's migration assertion.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class PostingProfileRuleIntegrityTests : IAsyncLifetime
{
    private const string Rules = "/v1/kernel/posting-profile-rules";
    private const string Groups = "/v1/kernel/item-posting-groups";
    private const string Adjustments = "/v1/kernel/inventory-adjustments";
    private const string June = "2026-06-15";
    private const string GroupPrefix = "PPRI-";
    private const string MigrationBeforeChart = "20261105194615_RetireAccountMaintainPair";
    private const string ChartMigration = "20261217172316_PostingProfileRuleChart";
    private const string ForeignKeyViolation = "23503";

    private static readonly Guid Se01 = Milestone1OrganisationFixture.CompanyId;
    private static readonly Guid Bas = Milestone1OrganisationFixture.ChartOfAccountsId;
    private static readonly Guid Warehouse = Milestone1OrganisationFixture.WarehouseId;
    private static readonly Guid Inventory1460 = Milestone1GeneralLedgerFixture.InventoryAccountId;
    private static readonly Guid TestAdj = Milestone1GeneralLedgerFixture.AdjustmentAccountId;
    private static readonly Guid CountDifferenceRule = Milestone1GeneralLedgerFixture.InventoryAdjustmentRuleId;
    private static readonly Guid InventoryRule = Milestone1GeneralLedgerFixture.InventoryRuleId;

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;
    private int _sequence;

    public PostingProfileRuleIntegrityTests(PostgresFixture db)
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
        await _host.DisposeAsync();
        // The truncate removes every rule and item these tests wrote; then the installation-wide groups they created can go.
        await _db.TruncateAsync(CancellationToken.None);
        await _db.CleanupAsync($"DELETE FROM kernel.item_posting_group WHERE code LIKE '{GroupPrefix}%'", CancellationToken.None);
    }

    // ---- R-MD-02: the dates of UPDATE and END ---------------------------------------------------------------------

    [Fact]
    public async Task R_MD_02_a_change_date_or_end_not_after_the_latest_referencing_posting_is_posting_rule_used_after_date_a_date_outside_the_rule_is_out_of_range_and_END_never_extends_or_clears_valid_to()
    {
        Guid item = await CreateItemAsync("TRADE_GOODS");
        await PostAdjustmentAsync(item, "10", "1.00", "CountDifference", June);
        (Guid other, _) = await AccountTestData.CreateAccountAsync(_host, "6971", cancellationToken: Ct);

        // The fixture's CountDifference rule is recorded on a line posted on 2026-06-15.
        CommandReply updateOnPosting = await UpdateAsync(CountDifferenceRule, other, June, "upd-on-posting", 1);
        CommandReply updateBefore = await UpdateAsync(CountDifferenceRule, other, "2026-03-01", "upd-before-posting", 1);
        CommandReply updateAtValidFrom = await UpdateAsync(CountDifferenceRule, other, "2026-01-01", "upd-at-valid-from", 1);
        CommandReply updateBeforeValidFrom = await UpdateAsync(CountDifferenceRule, other, "2025-12-31", "upd-before-valid-from", 1);
        CommandReply endOnPosting = await EndAsync(CountDifferenceRule, June, "end-on-posting", 1);
        CommandReply endAtValidFrom = await EndAsync(CountDifferenceRule, "2026-01-01", "end-at-valid-from", 1);

        AssertRejected(updateOnPosting, "R-MD-02", "posting_rule_used_after_date");
        AssertRejected(updateBefore, "R-MD-02", "posting_rule_used_after_date");
        // A referenced rule never changes in place, even at its valid_from (P5-8).
        AssertRejected(updateAtValidFrom, "R-MD-02", "posting_rule_date_out_of_range");
        AssertRejected(updateBeforeValidFrom, "R-MD-02", "posting_rule_date_out_of_range");
        AssertRejected(endOnPosting, "R-MD-02", "posting_rule_used_after_date");
        AssertRejected(endAtValidFrom, "R-MD-02", "posting_rule_date_out_of_range");
        Assert.Equal((1L, (string?)null), await RuleStateAsync(CountDifferenceRule));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE aggregate_type = 'POSTING_PROFILE_RULE'", Ct));

        // The day after the latest posting is the first date allowed.
        CommandReply updateAfter = await UpdateAsync(CountDifferenceRule, other, "2026-06-16", "upd-after-posting", 1);
        Assert.True(updateAfter.Status == 200, updateAfter.Body);
        Assert.Equal((2L, (string?)"2026-06-16"), await RuleStateAsync(CountDifferenceRule));

        // A rule of a group no item uses, so END runs no completeness check: END to 2026-09-01, then neither extend nor clear.
        string group = await CreateGroupAsync("END");
        Guid rule = await CreateRuleAsync("INVENTORY_ADJUSTMENT", TestAdj, "2026-01-01", group, "Scrap");
        CommandReply ended = await EndAsync(rule, "2026-09-01", "end-h-1", 1);
        Assert.True(ended.Status == 200, ended.Body);

        CommandReply extend = await EndAsync(rule, "2026-10-01", "end-h-extend", 2);
        CommandReply same = await EndAsync(rule, "2026-09-01", "end-h-same", 2);
        CommandReply clear = await _host.PostAsync($"{Rules}/{rule}/end", new { validTo = (string?)null }, "end-h-clear", ifMatch: "\"2\"", cancellationToken: Ct);
        CommandReply updateAtEnd = await UpdateAsync(rule, other, "2026-09-01", "upd-h-at-end", 2);
        CommandReply updateAfterEnd = await UpdateAsync(rule, other, "2026-10-01", "upd-h-after-end", 2);

        AssertRejected(extend, "R-MD-02", "posting_rule_date_out_of_range");
        AssertRejected(same, "R-MD-02", "posting_rule_date_out_of_range");
        Assert.Equal((400, "valid_to_required"), (clear.Status, clear.Code));
        AssertRejected(updateAtEnd, "R-MD-02", "posting_rule_date_out_of_range");
        AssertRejected(updateAfterEnd, "R-MD-02", "posting_rule_date_out_of_range");
        Assert.Equal((2L, (string?)"2026-09-01"), await RuleStateAsync(rule));
    }

    // ---- R-MD-02: overlaps --------------------------------------------------------------------------------------

    [Fact]
    public async Task R_MD_02_an_overlapping_CREATE_is_422_posting_rule_overlap_and_two_concurrent_CREATEs_of_one_rule_give_one_200_and_one_422_never_a_500()
    {
        string group = await CreateGroupAsync("OVL");
        await CreateRuleAsync("INVENTORY_ADJUSTMENT", TestAdj, "2026-01-01", group, "Scrap", validTo: "2026-07-01");

        CommandReply overlap = await _host.PostAsync(Rules, RuleBody("INVENTORY_ADJUSTMENT", TestAdj, "2026-06-01", group, "Scrap"), "ovl-seq", cancellationToken: Ct);
        CommandReply adjacent = await _host.PostAsync(Rules, RuleBody("INVENTORY_ADJUSTMENT", TestAdj, "2026-07-01", group, "Scrap"), "ovl-adjacent", cancellationToken: Ct);
        AssertRejected(overlap, "R-MD-02", "posting_rule_overlap");
        Assert.True(adjacent.Status == 200, adjacent.Body);

        // The race: the first CREATE holds the company row FOR UPDATE after its locks, the second queues behind it.
        string raced = await CreateGroupAsync("RACE");
        TaskCompletionSource paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        _host.PostingProfileRuleSeam.AfterLocks = async (_, _, cancellationToken) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                paused.TrySetResult();
                await release.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            }
        };

        Task<CommandReply> first = _host.PostAsync(Rules, RuleBody("INVENTORY_ADJUSTMENT", TestAdj, "2026-02-01", raced, "Scrap"), "race-1", cancellationToken: Ct);
        await paused.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        Task<CommandReply> second = _host.PostAsync(Rules, RuleBody("INVENTORY_ADJUSTMENT", TestAdj, "2026-02-01", raced, "Scrap"), "race-2", cancellationToken: Ct);
        await _host.WaitForLockWaiterAsync(Ct);
        Assert.False(second.IsCompleted);
        release.SetResult();
        CommandReply[] replies = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(30), Ct);

        Assert.True(replies[0].Status == 200, replies[0].Body);
        AssertRejected(replies[1], "R-MD-02", "posting_rule_overlap");
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.posting_profile_rule WHERE item_posting_group = @group", Ct, ("group", raced)));
        AssertNoErrorLogged();
    }

    [Fact]
    public async Task R_MD_02_an_overlap_only_the_exclusion_constraint_finds_SQLSTATE_23P01_is_mapped_to_422_posting_rule_overlap_not_a_500()
    {
        string group = await CreateGroupAsync("EXCL");
        Guid held = Guid.NewGuid();
        string system = WellKnownUsers.System.Value.ToString();

        // A superuser transaction in replica mode inserts the overlapping rule and stays open: its foreign key triggers do not
        // fire, so it takes no lock on the company row and the CREATE's FOR UPDATE does not wait for it.
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.SuperuserConnectionString, Ct);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(Ct);
        await using (NpgsqlCommand replica = new("SET LOCAL session_replication_role = replica", connection, transaction))
        {
            await replica.ExecuteNonQueryAsync(Ct);
        }

        await using (NpgsqlCommand insert = new(
            "INSERT INTO kernel.posting_profile_rule (id, company_id, account_role, item_posting_group, reason_code, account_id, chart_id, valid_from, created_at, created_by, updated_at, updated_by, version) " +
            $"VALUES ('{held}', '{Se01}', 'INVENTORY_ADJUSTMENT', '{group}', 'Scrap', '{TestAdj}', '{Bas}', '2026-03-01', now(), '{system}', now(), '{system}', 1)", connection, transaction))
        {
            await insert.ExecuteNonQueryAsync(Ct);
        }

        // The CREATE's own overlap check cannot see the uncommitted row; its insert then waits on the exclusion constraint.
        Task<CommandReply> create = _host.PostAsync(Rules, RuleBody("INVENTORY_ADJUSTMENT", TestAdj, "2026-02-01", group, "Scrap"), "excl-create", cancellationToken: Ct);
        await _host.WaitForLockWaiterAsync(Ct);
        Assert.False(create.IsCompleted);
        await transaction.CommitAsync(Ct);
        CommandReply reply = await create.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        AssertRejected(reply, "R-MD-02", "posting_rule_overlap");
        Assert.DoesNotContain("ex_posting_profile_rule_no_overlap", reply.Body, StringComparison.Ordinal);
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.posting_profile_rule WHERE item_posting_group = @group", Ct, ("group", group)));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE aggregate_type = 'POSTING_PROFILE_RULE'", Ct));
        Assert.Equal(0L, _host.Retries);
        AssertNoErrorLogged();
    }

    // ---- P5-18: the back-dating guard of CREATE -------------------------------------------------------------------

    [Fact]
    public async Task P5_18_R_MD_02_a_CREATE_whose_valid_from_is_on_or_before_the_latest_posting_of_a_rule_it_would_beat_is_posting_rule_used_after_date_and_a_CREATE_that_wins_no_posted_line_is_accepted()
    {
        // Group G maps INVENTORY_ADJUSTMENT with no reason key, so a (G, Scrap) rule would beat it.
        string group = await CreateGroupAsync("BACK");
        await CreateRuleAsync("INVENTORY", Inventory1460, "2026-01-01", group, reason: null);
        Guid general = await CreateRuleAsync("INVENTORY_ADJUSTMENT", TestAdj, "2026-01-01", group, reason: null);
        Guid item = await CreateItemAsync(group);
        await PostAdjustmentAsync(item, "10", "1.00", "Scrap", June);
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.journal_line WHERE posting_rule_id = @rule", Ct, ("rule", general)));

        CommandReply onPosting = await _host.PostAsync(Rules, RuleBody("INVENTORY_ADJUSTMENT", TestAdj, June, group, "Scrap"), "back-on", cancellationToken: Ct);
        CommandReply beforePosting = await _host.PostAsync(Rules, RuleBody("INVENTORY_ADJUSTMENT", TestAdj, "2026-03-01", group, "Scrap"), "back-before", cancellationToken: Ct);
        // The guard reads journal_line.posting_rule_id, which errs on the safe side (Specification): a back-dated (G, Other)
        // rule beats the general rule too, although the posted line carried reason Scrap.
        CommandReply safeSide = await _host.PostAsync(Rules, RuleBody("INVENTORY_ADJUSTMENT", TestAdj, "2026-03-01", group, "Other"), "back-safe", cancellationToken: Ct);

        AssertRejected(onPosting, "R-MD-02", "posting_rule_used_after_date");
        AssertRejected(beforePosting, "R-MD-02", "posting_rule_used_after_date");
        AssertRejected(safeSide, "R-MD-02", "posting_rule_used_after_date");
        Assert.Equal(2L, await _host.ScalarAsync("SELECT count(*) FROM kernel.posting_profile_rule WHERE item_posting_group = @group", Ct, ("group", group)));

        CommandReply after = await _host.PostAsync(Rules, RuleBody("INVENTORY_ADJUSTMENT", TestAdj, "2026-06-16", group, "Scrap"), "back-after", cancellationToken: Ct);
        Assert.True(after.Status == 200, after.Body);

        // A back-dated rule that beats only a rule no line records is accepted.
        string unused = await CreateGroupAsync("FRESH");
        await CreateRuleAsync("INVENTORY_ADJUSTMENT", TestAdj, "2026-01-01", unused, reason: null);
        CommandReply winsNothing = await _host.PostAsync(Rules, RuleBody("INVENTORY_ADJUSTMENT", TestAdj, "2026-02-01", unused, "Scrap"), "back-fresh", cancellationToken: Ct);
        Assert.True(winsNothing.Status == 200, winsNothing.Body);
    }

    // ---- R-MD-06 --------------------------------------------------------------------------------------------------

    [Fact]
    public async Task R_MD_06_the_company_chart_and_the_account_type_and_control_flag_change_until_the_first_rule_a_command_creates_and_are_then_422_never_a_500()
    {
        CommandReply k3Reply = await _host.PostAsync(OrganisationBodies.Charts, new { code = "K3", name = "K3-kontoplan" }, "md06-k3", cancellationToken: Ct);
        CommandReply k4Reply = await _host.PostAsync(OrganisationBodies.Charts, new { code = "K4", name = "K4-kontoplan" }, "md06-k4", cancellationToken: Ct);
        Assert.True(k3Reply.Status == 200 && k4Reply.Status == 200, k3Reply.Body + k4Reply.Body);
        Guid k3 = k3Reply.Json!["id"]!.GetValue<Guid>();
        Guid k4 = k4Reply.Json!["id"]!.GetValue<Guid>();
        Guid company = await AccountTestData.CreateCompanyAsync(_host, "SE02", "556000-0002", k3, Ct);
        (Guid account, _) = await AccountTestData.CreateAccountAsync(_host, "6961", chart: k4, cancellationToken: Ct);

        // Before the first rule: the company's chart and the account's type both change.
        CommandReply chartBefore = await _host.PostAsync(OrganisationBodies.CompanyUpdate(company), CompanyUpdate(k4), "md06-chart-before", ifMatch: "\"1\"", cancellationToken: Ct);
        CommandReply typeBefore = await _host.PostAsync(AccountTestData.Update(account), new { name = "Test account", accountType = "Asset", isControl = false }, "md06-type-before", ifMatch: "\"1\"", cancellationToken: Ct);
        Assert.True(chartBefore.Status == 200, chartBefore.Body);
        Assert.True(typeBefore.Status == 200, typeBefore.Body);

        CommandReply rule = await _host.PostAsync(Rules, RuleBody("INVENTORY_ADJUSTMENT", account, "2026-01-01", Milestone1GeneralLedgerFixture.TradeGoods, "Scrap", company), "md06-rule", cancellationToken: Ct);
        Assert.True(rule.Status == 200, rule.Body);

        CommandReply chartAfter = await _host.PostAsync(OrganisationBodies.CompanyUpdate(company), CompanyUpdate(k3), "md06-chart-after", ifMatch: "\"2\"", cancellationToken: Ct);
        CommandReply typeAfter = await _host.PostAsync(AccountTestData.Update(account), new { name = "Test account", accountType = "Expense", isControl = false }, "md06-type-after", ifMatch: "\"2\"", cancellationToken: Ct);
        CommandReply controlAfter = await _host.PostAsync(AccountTestData.Update(account), new { name = "Test account", accountType = "Asset", isControl = true }, "md06-control-after", ifMatch: "\"2\"", cancellationToken: Ct);

        AssertRejected(chartAfter, "R-MD-06", "company_chart_of_accounts_fixed");
        AssertRejected(typeAfter, "R-MD-06", "account_type_fixed");
        AssertRejected(controlAfter, "R-MD-06", "account_control_fixed");
        Assert.Equal(k4, await _host.ScalarAsync("SELECT chart_of_accounts_id FROM kernel.company WHERE id = @id", Ct, ("id", company)));
        Assert.Equal(("Asset", false), ((string)(await _host.ScalarAsync("SELECT account_type FROM kernel.account WHERE id = @id", Ct, ("id", account)))!, (bool)(await _host.ScalarAsync("SELECT is_control FROM kernel.account WHERE id = @id", Ct, ("id", account)))!));
        AssertNoErrorLogged();
    }

    // ---- D-69: the composite keys ---------------------------------------------------------------------------------

    [Fact]
    public async Task D_69_P5_11_the_database_refuses_a_cross_chart_rule_written_past_the_command_check_with_23503_on_either_composite_foreign_key()
    {
        CommandReply chart = await _host.PostAsync(OrganisationBodies.Charts, new { code = "K3", name = "K3-kontoplan" }, "d69-k3", cancellationToken: Ct);
        Guid k3 = chart.Json!["id"]!.GetValue<Guid>();
        (Guid foreign, _) = await AccountTestData.CreateAccountAsync(_host, "6951", chart: k3, cancellationToken: Ct);
        string system = WellKnownUsers.System.Value.ToString();
        string Insert(Guid chartId) =>
            "INSERT INTO kernel.posting_profile_rule (id, company_id, account_role, account_id, chart_id, valid_from, created_at, created_by, updated_at, updated_by, version) " +
            $"VALUES ('{Guid.NewGuid()}', '{Se01}', 'INVENTORY_ADJUSTMENT', '{foreign}', '{chartId}', '2026-01-01', now(), '{system}', now(), '{system}', 1)";

        // The company's chart with the other chart's account, then the account's chart with SE01.
        PostgresException accountChart = await Assert.ThrowsAsync<PostgresException>(() => _db.ExecuteAsMigratorAsync(Insert(Bas), Ct));
        PostgresException companyChart = await Assert.ThrowsAsync<PostgresException>(() => _db.ExecuteAsMigratorAsync(Insert(k3), Ct));

        Assert.Equal((ForeignKeyViolation, "fk_posting_profile_rule_account_chart"), (accountChart.SqlState, accountChart.ConstraintName));
        Assert.Equal((ForeignKeyViolation, "fk_posting_profile_rule_company_chart"), (companyChart.SqlState, companyChart.ConstraintName));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.posting_profile_rule WHERE account_id = @id", Ct, ("id", foreign)));
    }

    // ---- R-API-01, R-API-02, R-AUD-01 -----------------------------------------------------------------------------

    [Fact]
    public async Task R_API_01_R_API_02_R_AUD_01_P5_15_a_replay_writes_nothing_a_stale_If_Match_is_412_and_stores_nothing_and_each_changed_row_has_one_audit_event_and_one_outbox_row_with_the_generated_name()
    {
        // ITEM_POSTING_GROUP.CREATE and UPDATE.
        string code = GroupPrefix + "AUD";
        CommandReply group = await _host.PostAsync(Groups, new { code, name = "Audited group" }, "aud-group", cancellationToken: Ct);
        Assert.True(group.Status == 200, group.Body);
        Guid groupId = group.Json!["id"]!.GetValue<Guid>();
        CommandReply groupStale = await _host.PostAsync($"{Groups}/{groupId}/update", new { name = "Stale" }, "aud-group-stale", ifMatch: "\"9\"", cancellationToken: Ct);
        CommandReply renamed = await _host.PostAsync($"{Groups}/{groupId}/update", new { name = "Renamed group" }, "aud-group-upd", ifMatch: "\"1\"", cancellationToken: Ct);
        Assert.Equal((412, "R-API-02", "version_stale"), (groupStale.Status, groupStale.RuleId, groupStale.Code));
        Assert.True(renamed.Status == 200, renamed.Body);
        Assert.Equal(1L, await OutboxCountAsync("ITEM_POSTING_GROUP_CREATED", groupId));
        Assert.Equal(1L, await OutboxCountAsync("ITEM_POSTING_GROUP_UPDATED", groupId));
        Assert.Equal(1L, await AuditCountAsync("ITEM_POSTING_GROUP.CREATE", groupId));
        Assert.Equal(1L, await AuditCountAsync("ITEM_POSTING_GROUP.UPDATE", groupId));

        // CREATE and its replay.
        (Guid other, _) = await AccountTestData.CreateAccountAsync(_host, "6941", cancellationToken: Ct);
        object body = RuleBody("INVENTORY_ADJUSTMENT", TestAdj, "2026-01-01", code, "Scrap");
        CommandReply created = await _host.PostAsync(Rules, body, "aud-create", cancellationToken: Ct);
        CommandReply replay = await _host.PostAsync(Rules, body, "aud-create", cancellationToken: Ct);
        Assert.True(created.Status == 200, created.Body);
        Guid rule = created.Json!["id"]!.GetValue<Guid>();
        Assert.True(replay.Replayed);
        Assert.Equal(created.Body, replay.Body);
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.posting_profile_rule WHERE item_posting_group = @group", Ct, ("group", code)));
        Assert.Equal(1L, await OutboxCountAsync("POSTING_PROFILE_RULE_CREATED", rule));
        Assert.Equal(1L, await AuditCountAsync("POSTING_PROFILE_RULE.CREATE", rule));

        // A stale If-Match on UPDATE and END: 412, nothing stored.
        long outboxBefore = await _host.CountAsync("kernel.outbox_event", Ct);
        long auditBefore = await _host.CountAsync("kernel.audit_event", Ct);
        CommandReply staleUpdate = await UpdateAsync(rule, other, "2026-05-01", "aud-upd-stale", 4);
        CommandReply staleEnd = await EndAsync(rule, "2026-08-01", "aud-end-stale", 4);
        Assert.Equal((412, "R-API-02", "version_stale"), (staleUpdate.Status, staleUpdate.RuleId, staleUpdate.Code));
        Assert.Equal((412, "R-API-02", "version_stale"), (staleEnd.Status, staleEnd.RuleId, staleEnd.Code));
        Assert.Equal((1L, (string?)null), await RuleStateAsync(rule));
        Assert.Equal(outboxBefore, await _host.CountAsync("kernel.outbox_event", Ct));
        Assert.Equal(auditBefore, await _host.CountAsync("kernel.audit_event", Ct));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.posting_profile_rule WHERE item_posting_group = @group", Ct, ("group", code)));

        // UPDATE with a successor: two rows, two audit events, two POSTING_PROFILE_RULE_UPDATED rows whose payloads link them.
        CommandReply updated = await UpdateAsync(rule, other, "2026-05-01", "aud-upd", 1);
        CommandReply updateReplay = await UpdateAsync(rule, other, "2026-05-01", "aud-upd", 1);
        Assert.True(updated.Status == 200, updated.Body);
        Assert.True(updateReplay.Replayed);
        Guid successor = updated.Json!["rule"]!["id"]!.GetValue<Guid>();
        Assert.Equal(rule, updated.Json["predecessor"]!["id"]!.GetValue<Guid>());
        Assert.Equal("2026-05-01", updated.Json["predecessor"]!["validTo"]!.GetValue<string>());
        Assert.Equal("\"1\"", updated.ETag);
        Assert.Equal(1L, await OutboxCountAsync("POSTING_PROFILE_RULE_UPDATED", rule));
        Assert.Equal(1L, await OutboxCountAsync("POSTING_PROFILE_RULE_UPDATED", successor));
        Assert.Equal(2L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE event_type = 'POSTING_PROFILE_RULE_UPDATED'", Ct));
        Assert.Equal(1L, await AuditCountAsync("POSTING_PROFILE_RULE.UPDATE", rule));
        Assert.Equal(1L, await AuditCountAsync("POSTING_PROFILE_RULE.UPDATE", successor));
        Assert.Equal(2L, await _host.ScalarAsync("SELECT count(*) FROM kernel.audit_event WHERE command_name = 'POSTING_PROFILE_RULE.UPDATE'", Ct));
        JsonNode predecessorPayload = await PayloadAsync("POSTING_PROFILE_RULE_UPDATED", rule);
        JsonNode successorPayload = await PayloadAsync("POSTING_PROFILE_RULE_UPDATED", successor);
        Assert.Equal(successor, predecessorPayload["successorId"]!.GetValue<Guid>());
        Assert.Equal(rule, successorPayload["predecessorId"]!.GetValue<Guid>());

        // END of the successor.
        CommandReply ended = await EndAsync(successor, "2026-08-01", "aud-end", 1);
        Assert.True(ended.Status == 200, ended.Body);
        Assert.Equal(1L, await OutboxCountAsync("POSTING_PROFILE_RULE_ENDED", successor));
        Assert.Equal(1L, await AuditCountAsync("POSTING_PROFILE_RULE.END", successor));
        Assert.Equal(4L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE aggregate_type = 'POSTING_PROFILE_RULE'", Ct));
        Assert.Equal(4L, await _host.ScalarAsync("SELECT count(*) FROM kernel.audit_event WHERE entity_type = 'PostingProfileRule' AND command_name LIKE 'POSTING_PROFILE_RULE.%'", Ct));
    }

    // ---- I-06 and I-15 --------------------------------------------------------------------------------------------

    [Fact]
    public async Task I_06_I_15_RR_151_after_an_UPDATE_of_the_INVENTORY_rules_account_the_invariant_queries_still_hold_since_they_read_the_recorded_role()
    {
        Guid item = await CreateItemAsync("TRADE_GOODS");
        await PostAdjustmentAsync(item, "10", "1.00", "CountDifference", June);
        (Guid newInventory, _) = await AccountTestData.CreateAccountAsync(_host, "1461", "Asset", isControl: true, cancellationToken: Ct);

        CommandReply updated = await UpdateAsync(InventoryRule, newInventory, "2026-07-01", "i06-upd", 1);
        Assert.True(updated.Status == 200, updated.Body);
        Guid successor = updated.Json!["rule"]!["id"]!.GetValue<Guid>();

        await PostAdjustmentAsync(item, "5", "2.00", "CountDifference", "2026-07-15");
        await PostAdjustmentAsync(item, "-3", null, "CountDifference", "2026-08-03");

        // Lines before D keep the old rule and account; lines from D carry the successor and the new account.
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.journal_line WHERE account_role = 'INVENTORY' AND posting_rule_id = @rule AND account_id = @account", Ct, ("rule", InventoryRule), ("account", Inventory1460)));
        Assert.Equal(2L, await _host.ScalarAsync("SELECT count(*) FROM kernel.journal_line WHERE account_role = 'INVENTORY' AND posting_rule_id = @rule AND account_id = @account", Ct, ("rule", successor), ("account", newInventory)));

        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.ConnectionStringFor("themis_migrator"), Ct);
        IReadOnlyList<string> i06 = await InvariantQueries.RowsAsync(connection, "I-06", Ct);
        IReadOnlyList<string> i15 = await InvariantQueries.RowsAsync(connection, "I-15", Ct);
        Assert.True(i06.Count == 0, "I-06: " + string.Join(Environment.NewLine, i06));
        Assert.True(i15.Count == 0, "I-15: " + string.Join(Environment.NewLine, i15));
        IReadOnlyList<InvariantViolation> all = await InvariantQueries.ViolationsAsync(connection, Ct);
        Assert.True(all.Count == 0, InvariantQueries.Describe(all));
    }

    // ---- P5-11: the migration's assertion -------------------------------------------------------------------------

    [Fact]
    public async Task P5_11_D_69_the_chart_migration_stops_before_any_change_when_a_rules_account_lies_outside_its_companys_chart_and_applies_once_resolved()
    {
        // A bootstrapped database migrated by the kernel's own migrator API up to the migration before the chart migration,
        // since Themis.Migrator has no option to stop at a migration (as the RR-44 test does).
        string database = await _db.CreateEmptyDatabaseAsync(Ct);
        try
        {
            string migrator = Migrator(database);
            await KernelMigrations.ApplyUpToAsync(migrator, MigrationBeforeChart, Ct);
            Guid party = Guid.NewGuid();
            Guid bas = Guid.NewGuid();
            Guid k3 = Guid.NewGuid();
            Guid company = Guid.NewGuid();
            Guid account = Guid.NewGuid();
            Guid rule = Guid.NewGuid();
            string system = WellKnownUsers.System.Value.ToString();
            string audit = $"now(), '{system}', now(), '{system}'";
            await ExecuteAsync(migrator, $"INSERT INTO kernel.party (id, party_number, party_type, name, organisation_number, country_code, status, duplicate_key, created_at, created_by, updated_at, updated_by) VALUES ('{party}', 'P-000001', 'Organisation', 'Chart test AB', '5560000009', 'SE', 'Active', 'CHARTTEST', {audit})");
            await ExecuteAsync(migrator, $"INSERT INTO kernel.chart_of_accounts (id, code, name, created_at, created_by, updated_at, updated_by) VALUES ('{bas}', 'BAS', 'BAS-kontoplan', {audit}), ('{k3}', 'K3', 'K3-kontoplan', {audit})");
            await ExecuteAsync(migrator, $"INSERT INTO kernel.company (id, code, party_id, legal_name, organisation_number, organisation_number_normalised, country_code, base_currency, time_zone, fiscal_year_start_month, chart_of_accounts_id, rounding_mode, tax_rounding_level, status, created_at, created_by, updated_at, updated_by) VALUES ('{company}', 'SE09', '{party}', 'Chart test AB', '5560000009', '5560000009', 'SE', 'SEK', 'Europe/Stockholm', 1, '{bas}', 'HalfAwayFromZero', 'Line', 'Active', {audit})");
            await ExecuteAsync(migrator, $"INSERT INTO kernel.account (id, chart_id, account_number, name, account_type, is_control, status, created_at, created_by, updated_at, updated_by) VALUES ('{account}', '{k3}', '6931', 'Other chart', 'Expense', false, 'Active', {audit})");
            // The rule names an account of K3 for a company on BAS, which nothing before the chart migration refuses.
            await ExecuteAsync(migrator, $"INSERT INTO kernel.posting_profile_rule (id, company_id, account_role, account_id, valid_from, created_at, created_by, updated_at, updated_by) VALUES ('{rule}', '{company}', 'INVENTORY_ADJUSTMENT', '{account}', '2026-01-01', {audit})");

            (int exitCode, string error) = await RunMigratorAsync(migrator);

            Assert.NotEqual(0, exitCode);
            Assert.Equal(8, exitCode);
            Assert.Contains("P0001", error, StringComparison.Ordinal);
            Assert.Contains("P5-11", error, StringComparison.Ordinal);
            Assert.Equal(0L, await ScalarAsync(database, $"SELECT count(*) FROM kernel.__ef_migrations_history WHERE \"MigrationId\" = '{ChartMigration}'"));
            Assert.Equal(0L, await ScalarAsync(database, "SELECT count(*) FROM information_schema.columns WHERE table_schema = 'kernel' AND table_name = 'posting_profile_rule' AND column_name = 'chart_id'"));
            Assert.Equal(0L, await ScalarAsync(database, "SELECT count(*) FROM pg_constraint WHERE conname IN ('fk_posting_profile_rule_account_chart', 'fk_posting_profile_rule_company_chart', 'ak_account_id_chart', 'ak_company_id_chart_of_accounts')"));

            // Resolved by the operator, the next run applies the migration and fills chart_id from the company.
            await ExecuteAsync(migrator, $"UPDATE kernel.account SET chart_id = '{bas}' WHERE id = '{account}'");
            (int resolved, string resolvedError) = await RunMigratorAsync(migrator);
            Assert.True(resolved == 0, resolvedError);
            Assert.Equal(bas, await ScalarAsync(database, $"SELECT chart_id FROM kernel.posting_profile_rule WHERE id = '{rule}'"));
        }
        finally
        {
            await _db.DropDatabaseAsync(database, CancellationToken.None);
        }
    }

    // ---- helpers --------------------------------------------------------------------------------------------------

    private static object RuleBody(string role, Guid account, string validFrom, string? group, string? reason, Guid? company = null, string? validTo = null) =>
        new { companyId = company ?? Se01, accountRole = role, accountId = account, validFrom, validTo, itemPostingGroup = group, reasonCode = reason };

    private static object CompanyUpdate(Guid chart) =>
        OrganisationBodies.Se01Update(legalName: TestPersonalData.Name("Company SE02"), organisationNumber: TestPersonalData.OrganisationNumber("556000-0002"), vatNumber: null, baseCurrency: "EUR", chartOfAccountsId: chart);

    private async Task<string> CreateGroupAsync(string suffix)
    {
        string code = GroupPrefix + suffix;
        CommandReply reply = await _host.PostAsync(Groups, new { code, name = $"Group {suffix}" }, "group-" + code, cancellationToken: Ct);
        Assert.True(reply.Status == 200, reply.Body);
        return code;
    }

    private async Task<Guid> CreateRuleAsync(string role, Guid account, string validFrom, string? group, string? reason, string? validTo = null)
    {
        CommandReply reply = await _host.PostAsync(Rules, RuleBody(role, account, validFrom, group, reason, validTo: validTo), $"rule-{++_sequence}", cancellationToken: Ct);
        Assert.True(reply.Status == 200, reply.Body);
        return reply.Json!["id"]!.GetValue<Guid>();
    }

    private Task<CommandReply> UpdateAsync(Guid rule, Guid account, string effectiveFrom, string key, long version) =>
        _host.PostAsync($"{Rules}/{rule}/update", new { accountId = account, effectiveFrom }, key, ifMatch: $"\"{version}\"", cancellationToken: Ct);

    private Task<CommandReply> EndAsync(Guid rule, string validTo, string key, long version) =>
        _host.PostAsync($"{Rules}/{rule}/end", new { validTo }, key, ifMatch: $"\"{version}\"", cancellationToken: Ct);

    private async Task<Guid> CreateItemAsync(string group)
    {
        string number = $"PPRI-ITEM-{++_sequence}";
        CommandReply reply = await _host.PostAsync("/v1/kernel/items", new { companyId = Se01, itemNumber = number, description = $"Item {number}", itemType = "Stocked", baseUnit = "H87", lotTracking = "None", itemPostingGroup = group, taxClass = "Standard", costingMethod = "MovingAverage", salesAllowed = true, purchaseAllowed = true }, "item-" + number, subject: TestUsers.ClerkSubject, cancellationToken: Ct);
        Assert.True(reply.Status == 200, reply.Body);
        return reply.Json!["id"]!.GetValue<Guid>();
    }

    private async Task PostAdjustmentAsync(Guid item, string quantity, string? unitCost, string reason, string postingDate)
    {
        string key = $"adj-{++_sequence}";
        CommandReply draft = await _host.PostAsync(Adjustments, new { companyId = Se01, documentDate = postingDate, reasonCode = reason, warehouseId = Warehouse, postingDate, lines = new[] { new { lineNumber = 1, itemId = item, quantity, warehouseId = Warehouse, stockStatus = "Available", enteredUnitCost = unitCost } } }, key + "-draft", subject: TestUsers.ClerkSubject, cancellationToken: Ct);
        Assert.True(draft.Status == 200, draft.Body);
        CommandReply posted = await _host.PostAsync($"{Adjustments}/{draft.Json!["id"]!.GetValue<Guid>()}/post", null, key + "-post", ifMatch: "\"1\"", subject: TestUsers.ClerkSubject, cancellationToken: Ct);
        Assert.True(posted.Status == 200, posted.Body);
    }

    private async Task<(long Version, string? ValidTo)> RuleStateAsync(Guid rule)
    {
        long version = (long)(await _host.ScalarAsync("SELECT version FROM kernel.posting_profile_rule WHERE id = @id", Ct, ("id", rule)))!;
        return (version, (string?)await _host.ScalarAsync("SELECT valid_to::text FROM kernel.posting_profile_rule WHERE id = @id", Ct, ("id", rule)));
    }

    private async Task<long> OutboxCountAsync(string eventType, Guid aggregate) =>
        (long)(await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE event_type = @type AND aggregate_id = @id", Ct, ("type", eventType), ("id", aggregate)))!;

    private async Task<long> AuditCountAsync(string command, Guid entity) =>
        (long)(await _host.ScalarAsync("SELECT count(*) FROM kernel.audit_event WHERE command_name = @command AND entity_id = @id", Ct, ("command", command), ("id", entity)))!;

    private async Task<JsonNode> PayloadAsync(string eventType, Guid aggregate) =>
        JsonNode.Parse((string)(await _host.ScalarAsync("SELECT payload::text FROM kernel.outbox_event WHERE event_type = @type AND aggregate_id = @id", Ct, ("type", eventType), ("id", aggregate)))!)!;

    private static void AssertRejected(CommandReply reply, string ruleId, string code)
    {
        Assert.True(reply.Status == 422, $"Expected 422 {ruleId} {code}, got {reply.Status}: {reply.Body}");
        Assert.Equal(ruleId, reply.RuleId);
        Assert.Contains(reply.Json!["errors"]!.AsArray(), error => error!["code"]!.GetValue<string>() == code);
    }

    private void AssertNoErrorLogged() =>
        Assert.DoesNotContain(_host.Logs.Lines, line => line.Level >= LogLevel.Error);

    private static string Migrator(string connectionString) => new NpgsqlConnectionStringBuilder(connectionString) { Username = "themis_migrator", Password = PostgresFixture.TestRolePassword }.ConnectionString;

    private static readonly SemaphoreSlim ConsoleLock = new(1, 1);

    /// <summary>Runs Themis.Migrator in process with its error output captured.</summary>
    private static async Task<(int ExitCode, string Error)> RunMigratorAsync(string migratorConnectionString)
    {
        await ConsoleLock.WaitAsync(Ct);
        TextWriter original = Console.Error;
        try
        {
            await using StringWriter captured = new();
            Console.SetError(captured);
            int exitCode = await Themis.Migrator.Program.RunAsync(["--connection", migratorConnectionString], PostgresFixture.MigratorEnvironment);
            Console.SetError(original);
            return (exitCode, captured.ToString());
        }
        finally
        {
            Console.SetError(original);
            ConsoleLock.Release();
        }
    }

    private static async Task<object?> ScalarAsync(string connectionString, string sql)
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(connectionString, Ct);
        await using NpgsqlCommand command = new(sql, connection);
        return await command.ExecuteScalarAsync(Ct);
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(connectionString, Ct);
        await using NpgsqlCommand command = new(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }
}
