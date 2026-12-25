using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Identity;
using Themis.Kernel.Organisation;
using Themis.Kernel.Posting;

namespace Themis.Integration.Tests.Posting;

/// <summary>
/// The completeness check of D-71 as the R-PP-05 guard of ITEM.CREATE and POSTING_PROFILE_RULE.END, end to end through the
/// pipeline (milestone 2 step 5 brief, item 3; P5-2, P5-5, P5-6, P5-17; RR-144): an activation or an end that would leave a
/// gap in a counted role is 422 posting_profile_incomplete naming every gap with company, role, keys and dates; gaps in
/// time count; dates inside Closed periods need no rule, SoftClosed dates and dates between fiscal years do; a company
/// with no period that is not Closed has an empty horizon; and only Stocked items make INVENTORY and INVENTORY_ADJUSTMENT count.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class PostingProfileCompletenessTests : IAsyncLifetime
{
    private const string Items = "/v1/kernel/items";
    private const string Groups = "/v1/kernel/item-posting-groups";
    private const string Rules = "/v1/kernel/posting-profile-rules";

    /// <summary>Every group these tests create starts with this prefix, so the cleanup removes exactly them.</summary>
    private const string Prefix = "PPCT-";

    private static readonly Guid Company = Milestone1OrganisationFixture.CompanyId;
    private static readonly Guid Inventory = Milestone1GeneralLedgerFixture.InventoryAccountId;
    private static readonly Guid Adjustment = Milestone1GeneralLedgerFixture.AdjustmentAccountId;
    private static readonly string[] Reasons = ["OpeningBalance", "CountDifference", "Scrap", "Other"];

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;
    private int _sequence;

    public PostingProfileCompletenessTests(PostgresFixture db)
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
        // Not part of the shared truncate: the groups these tests created, SE01's fiscal years after 2026, and SE01's 2026 period
        // statuses as the fixture seeds them (January Closed, the rest Open); through the cleanup seam (D-60).
        await _db.CleanupAsync(
            $"DELETE FROM kernel.item_posting_group WHERE code LIKE '{Prefix}%'; " +
            $"DELETE FROM kernel.fiscal_period WHERE company_id = '{Company}' AND start_date >= '2027-01-01'; " +
            $"DELETE FROM kernel.fiscal_year WHERE company_id = '{Company}' AND start_date >= '2027-01-01'; " +
            $"UPDATE kernel.fiscal_period SET status = CASE WHEN period_number = 1 THEN 'Closed' ELSE 'Open' END WHERE company_id = '{Company}' AND start_date < '2027-01-01'",
            CancellationToken.None);
        await _host.DisposeAsync();
    }

    // ---- helpers -----------------------------------------------------------------------------------------------------

    private string Key(string what) => $"ppc-{what}-{++_sequence}";

    private async Task<string> CreateGroupAsync(string suffix)
    {
        string code = Prefix + suffix;
        CommandReply reply = await _host.PostAsync(Groups, new { code, name = $"Group {suffix}" }, Key("group"), cancellationToken: Ct);
        Assert.True(reply.Status == 200, reply.Body);
        return code;
    }

    private async Task<(Guid Id, CommandReply Reply)> CreateRuleAsync(string role, Guid account, string validFrom, string? validTo = null, string? group = null, string? reason = null, Guid? company = null)
    {
        CommandReply reply = await _host.PostAsync(Rules, new { companyId = company ?? Company, accountRole = role, accountId = account, validFrom, validTo, itemPostingGroup = group, reasonCode = reason }, Key("rule"), cancellationToken: Ct);
        Assert.True(reply.Status == 200, reply.Body);
        return (reply.Json!["id"]!.GetValue<Guid>(), reply);
    }

    /// <summary>One INVENTORY_ADJUSTMENT rule with no reason key, which covers every reason code of the group.</summary>
    private Task<(Guid Id, CommandReply Reply)> AnyReasonAdjustmentRuleAsync(string group, string validFrom = "2026-01-01", string? validTo = null) =>
        CreateRuleAsync("INVENTORY_ADJUSTMENT", Adjustment, validFrom, validTo, group);

    private static object Item(string number, string group, string itemType = "Stocked", Guid? company = null) => new
    {
        companyId = company ?? Company,
        itemNumber = number,
        description = $"Test item {number}",
        itemType,
        baseUnit = "H87",
        lotTracking = "None",
        itemPostingGroup = group,
        taxClass = "Standard",
        costingMethod = "MovingAverage",
        salesAllowed = true,
        purchaseAllowed = true,
    };

    private Task<CommandReply> CreateItemAsync(string number, string group, string itemType = "Stocked", Guid? company = null, string? key = null) =>
        _host.PostAsync(Items, Item(number, group, itemType, company), key ?? Key("item"), cancellationToken: Ct);

    private async Task<long> ItemRowsAsync(string number) =>
        (long)(await _host.ScalarAsync("SELECT count(*) FROM kernel.item WHERE item_number = @number", Ct, ("number", number)))!;

    private static string Message(CommandReply reply) => reply.Json!["errors"]![0]!["message"]!.GetValue<string>();

    private static string Gaps(CommandReply reply) => reply.Json!["errors"]![0]!["details"]!["gaps"]!.GetValue<string>();

    private static void AssertIncomplete(CommandReply reply)
    {
        Assert.Equal(422, reply.Status);
        Assert.Equal("application/problem+json", reply.MediaType);
        Assert.Equal(("R-PP-05", "posting_profile_incomplete"), (reply.RuleId, reply.Code));
    }

    private static string Gap(string role, string group, string dates, string? reason = null, string company = Milestone1OrganisationFixture.CompanyCode) =>
        $"company {company}, role {role}, item group {group}" + (reason is null ? string.Empty : $", reason code {reason}") + $", from {dates}";

    // ---- R-PP-05 on ITEM.CREATE (D-71) ------------------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R_PP_05_D_71_ITEM_CREATE_of_a_Stocked_item_in_a_group_with_gaps_is_422_naming_every_gap_and_accepted_once_the_rules_exist(bool perReason)
    {
        string group = await CreateGroupAsync(perReason ? "PERREASON" : "ANYREASON");
        string number = perReason ? "PPC-PERREASON" : "PPC-ANYREASON";

        CommandReply rejected = await CreateItemAsync(number, group, key: "ppc-gapped-" + number);

        AssertIncomplete(rejected);
        string message = Message(rejected);
        // INVENTORY and each of the four reason codes of INVENTORY_ADJUSTMENT, from the horizon start (SE01's February) with no end.
        Assert.Equal("5", Gaps(rejected));
        Assert.Contains(Gap("INVENTORY", group, "2026-02-01 (open-ended)"), message, StringComparison.Ordinal);
        foreach (string reason in Reasons)
        {
            Assert.Contains(Gap("INVENTORY_ADJUSTMENT", group, "2026-02-01 (open-ended)", reason), message, StringComparison.Ordinal);
        }

        // Nothing is stored on the rejection: no item, no company row, no event; the rejection is the key's result (R-API-03).
        Assert.Equal(0L, await ItemRowsAsync(number));
        Assert.Equal(0L, await _host.CountAsync("kernel.item_company", Ct));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE command_name = 'ITEM.CREATE'", Ct));
        CommandReply replay = await CreateItemAsync(number, group, key: "ppc-gapped-" + number);
        Assert.Equal(422, replay.Status);
        Assert.True(replay.Replayed);

        await CreateRuleAsync("INVENTORY", Inventory, "2026-01-01", group: group);
        if (perReason)
        {
            foreach (string reason in Reasons)
            {
                await CreateRuleAsync("INVENTORY_ADJUSTMENT", Adjustment, "2026-01-01", group: group, reason: reason);
            }
        }
        else
        {
            await AnyReasonAdjustmentRuleAsync(group);
        }

        CommandReply accepted = await CreateItemAsync(number, group);

        Assert.True(accepted.Status == 200, accepted.Body);
        Assert.Equal(group, accepted.Json!["company"]!["itemPostingGroup"]!.GetValue<string>());
        Assert.Equal(1L, await ItemRowsAsync(number));
    }

    [Fact]
    public async Task R_PP_05_D_71_a_partial_profile_names_only_the_missing_combinations()
    {
        string group = await CreateGroupAsync("PARTIAL");
        await CreateRuleAsync("INVENTORY", Inventory, "2026-01-01", group: group);
        await CreateRuleAsync("INVENTORY_ADJUSTMENT", Adjustment, "2026-01-01", group: group, reason: "Scrap");

        CommandReply rejected = await CreateItemAsync("PPC-PARTIAL", group);

        AssertIncomplete(rejected);
        string message = Message(rejected);
        Assert.Equal("3", Gaps(rejected));
        Assert.DoesNotContain("role INVENTORY, ", message, StringComparison.Ordinal);
        Assert.DoesNotContain("reason code Scrap", message, StringComparison.Ordinal);
        foreach (string reason in new[] { "OpeningBalance", "CountDifference", "Other" })
        {
            Assert.Contains(Gap("INVENTORY_ADJUSTMENT", group, "2026-02-01 (open-ended)", reason), message, StringComparison.Ordinal);
        }

        Assert.Equal(0L, await ItemRowsAsync("PPC-PARTIAL"));
    }

    // ---- RR-144: gaps in time ----------------------------------------------------------------------------------------

    [Fact]
    public async Task R_PP_05_RR_144_a_rule_that_starts_after_the_horizon_begins_leaves_a_gap_reported_with_its_dates()
    {
        string group = await CreateGroupAsync("LATESTART");
        await AnyReasonAdjustmentRuleAsync(group);
        await CreateRuleAsync("INVENTORY", Inventory, "2026-05-01", group: group);

        CommandReply rejected = await CreateItemAsync("PPC-LATESTART", group);

        AssertIncomplete(rejected);
        Assert.Equal("1", Gaps(rejected));
        Assert.Contains(Gap("INVENTORY", group, "2026-02-01 to 2026-05-01 (exclusive)"), Message(rejected), StringComparison.Ordinal);
        Assert.Equal(0L, await ItemRowsAsync("PPC-LATESTART"));
    }

    [Fact]
    public async Task R_PP_05_RR_144_a_rule_that_ends_leaves_a_gap_from_its_valid_to_and_a_hole_between_two_rules_is_a_gap_with_both_dates()
    {
        string ending = await CreateGroupAsync("ENDING");
        await AnyReasonAdjustmentRuleAsync(ending);
        await CreateRuleAsync("INVENTORY", Inventory, "2026-01-01", "2026-08-01", group: ending);
        string holed = await CreateGroupAsync("HOLE");
        await AnyReasonAdjustmentRuleAsync(holed);
        await CreateRuleAsync("INVENTORY", Inventory, "2026-01-01", "2026-03-01", group: holed);
        await CreateRuleAsync("INVENTORY", Inventory, "2026-05-01", group: holed);

        CommandReply endingRejected = await CreateItemAsync("PPC-ENDING", ending);
        CommandReply holeRejected = await CreateItemAsync("PPC-HOLE", holed);

        AssertIncomplete(endingRejected);
        Assert.Equal("1", Gaps(endingRejected));
        Assert.Contains(Gap("INVENTORY", ending, "2026-08-01 (open-ended)"), Message(endingRejected), StringComparison.Ordinal);
        AssertIncomplete(holeRejected);
        Assert.Equal("1", Gaps(holeRejected));
        Assert.Contains(Gap("INVENTORY", holed, "2026-03-01 to 2026-05-01 (exclusive)"), Message(holeRejected), StringComparison.Ordinal);
        Assert.Equal(0L, await ItemRowsAsync("PPC-ENDING"));
        Assert.Equal(0L, await ItemRowsAsync("PPC-HOLE"));
    }

    // ---- P5-5: the horizon -------------------------------------------------------------------------------------------

    [Fact]
    public async Task P5_5_R_PP_05_dates_inside_Closed_periods_need_no_rule_so_a_profile_from_the_first_open_period_is_complete()
    {
        // SE01's January 2026 is Closed: the horizon starts 2026-02-01.
        string group = await CreateGroupAsync("FROMFEB");
        await AnyReasonAdjustmentRuleAsync(group, validFrom: "2026-02-01");
        await CreateRuleAsync("INVENTORY", Inventory, "2026-02-01", group: group);

        CommandReply accepted = await CreateItemAsync("PPC-FROMFEB", group);

        Assert.True(accepted.Status == 200, accepted.Body);
        Assert.Equal(1L, await ItemRowsAsync("PPC-FROMFEB"));
    }

    [Fact]
    public async Task P5_5_R_PP_05_SoftClosed_dates_need_a_rule()
    {
        // No period command exists yet: January goes from Closed to SoftClosed through the cleanup seam; the dispose restores it.
        await _db.CleanupAsync($"UPDATE kernel.fiscal_period SET status = 'SoftClosed' WHERE id = '{Milestone1OrganisationFixture.PeriodId(1)}'", Ct);
        string group = await CreateGroupAsync("SOFT");
        await AnyReasonAdjustmentRuleAsync(group, validFrom: "2026-02-01");
        await CreateRuleAsync("INVENTORY", Inventory, "2026-02-01", group: group);

        CommandReply rejected = await CreateItemAsync("PPC-SOFT", group);

        AssertIncomplete(rejected);
        string message = Message(rejected);
        Assert.Equal("5", Gaps(rejected));
        Assert.Contains(Gap("INVENTORY", group, "2026-01-01 to 2026-02-01 (exclusive)"), message, StringComparison.Ordinal);
        foreach (string reason in Reasons)
        {
            Assert.Contains(Gap("INVENTORY_ADJUSTMENT", group, "2026-01-01 to 2026-02-01 (exclusive)", reason), message, StringComparison.Ordinal);
        }

        Assert.Equal(0L, await ItemRowsAsync("PPC-SOFT"));
    }

    [Fact]
    public async Task P5_5_R_PP_05_dates_between_fiscal_years_need_a_rule_while_a_Closed_later_year_does_not()
    {
        // SE01 gets fiscal year 2028 with every period Closed and no 2027: 2027 lies between two fiscal years, inside the horizon.
        await AccountTestData.InsertFiscalYearAsync(_db, Company, 2028, closedPeriods: 12, Ct);
        string gapped = await CreateGroupAsync("BETWEEN");
        await AnyReasonAdjustmentRuleAsync(gapped);
        await CreateRuleAsync("INVENTORY", Inventory, "2026-01-01", "2027-06-01", group: gapped);
        string covered = await CreateGroupAsync("SKIPCLOSED");
        await AnyReasonAdjustmentRuleAsync(covered);
        await CreateRuleAsync("INVENTORY", Inventory, "2026-01-01", "2028-01-01", group: covered);
        await CreateRuleAsync("INVENTORY", Inventory, "2029-01-01", group: covered);

        CommandReply rejected = await CreateItemAsync("PPC-BETWEEN", gapped);
        CommandReply accepted = await CreateItemAsync("PPC-SKIPCLOSED", covered);

        AssertIncomplete(rejected);
        string message = Message(rejected);
        Assert.Equal("2", Gaps(rejected));
        Assert.Contains(Gap("INVENTORY", gapped, "2027-06-01 to 2028-01-01 (exclusive)"), message, StringComparison.Ordinal);
        Assert.Contains(Gap("INVENTORY", gapped, "2029-01-01 (open-ended)"), message, StringComparison.Ordinal);
        Assert.Equal(0L, await ItemRowsAsync("PPC-BETWEEN"));
        // The Closed 2028 periods need no rule: a profile that skips them and resumes in 2029 is complete.
        Assert.True(accepted.Status == 200, accepted.Body);
    }

    [Fact]
    public async Task P5_5_R_PP_05_a_company_with_no_period_that_is_not_Closed_has_an_empty_horizon_so_any_Stocked_item_is_accepted()
    {
        Guid company = await AccountTestData.CreateCompanyAsync(_host, "SE09", "556000-0009", Milestone1OrganisationFixture.ChartOfAccountsId, Ct);
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.fiscal_period WHERE company_id = @company", Ct, ("company", company)));
        await GrantClerkItemMaintainerAsync(company);
        string group = await CreateGroupAsync("EMPTYHORIZON");

        CommandReply accepted = await CreateItemAsync("PPC-EMPTYHORIZON", group, company: company);

        Assert.True(accepted.Status == 200, accepted.Body);
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.posting_profile_rule WHERE company_id = @company", Ct, ("company", company)));
        Assert.Equal(company, accepted.Json!["company"]!["companyId"]!.GetValue<Guid>());
    }

    // ---- R-PP-05 on POSTING_PROFILE_RULE.END (D-71) -----------------------------------------------------------------

    [Fact]
    public async Task R_PP_05_D_71_END_that_opens_a_gap_for_an_active_group_is_422_and_accepted_once_another_rule_covers_the_dates()
    {
        string end = $"{Rules}/{Milestone1GeneralLedgerFixture.InventoryRuleId}/end";
        CommandReply item = await CreateItemAsync("PPC-ACTIVE", Milestone1GeneralLedgerFixture.TradeGoods);
        Assert.True(item.Status == 200, item.Body);

        CommandReply rejected = await _host.PostAsync(end, new { validTo = "2026-09-01" }, "ppc-end-rejected", ifMatch: "\"1\"", cancellationToken: Ct);

        AssertIncomplete(rejected);
        Assert.Equal("1", Gaps(rejected));
        Assert.Contains(Gap("INVENTORY", Milestone1GeneralLedgerFixture.TradeGoods, "2026-09-01 (open-ended)"), Message(rejected), StringComparison.Ordinal);
        Assert.Null(await _host.ScalarAsync("SELECT valid_to FROM kernel.posting_profile_rule WHERE id = @id", Ct, ("id", Milestone1GeneralLedgerFixture.InventoryRuleId)));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT version FROM kernel.posting_profile_rule WHERE id = @id", Ct, ("id", Milestone1GeneralLedgerFixture.InventoryRuleId)));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE event_type = 'POSTING_PROFILE_RULE_ENDED'", Ct));

        // A rule with no item posting group key covers TRADE_GOODS once the keyed rule ends (resolution falls back to it).
        await CreateRuleAsync("INVENTORY", Inventory, "2026-01-01");

        CommandReply accepted = await _host.PostAsync(end, new { validTo = "2026-09-01" }, "ppc-end-accepted", ifMatch: "\"1\"", cancellationToken: Ct);

        Assert.True(accepted.Status == 200, accepted.Body);
        Assert.Equal("2026-09-01", accepted.Json!["validTo"]!.GetValue<string>());
        Assert.Equal(new DateOnly(2026, 9, 1), await _host.ScalarAsync("SELECT valid_to FROM kernel.posting_profile_rule WHERE id = @id", Ct, ("id", Milestone1GeneralLedgerFixture.InventoryRuleId)));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE event_type = 'POSTING_PROFILE_RULE_ENDED'", Ct));
    }

    [Fact]
    public async Task R_PP_05_D_71_END_with_no_active_item_in_the_group_opens_no_gap_and_is_accepted()
    {
        string group = await CreateGroupAsync("INACTIVE");
        (Guid rule, _) = await CreateRuleAsync("INVENTORY", Inventory, "2026-01-01", group: group);

        CommandReply accepted = await _host.PostAsync($"{Rules}/{rule}/end", new { validTo = "2026-09-01" }, "ppc-end-inactive", ifMatch: "\"1\"", cancellationToken: Ct);

        Assert.True(accepted.Status == 200, accepted.Body);
    }

    // ---- P5-17: item types -------------------------------------------------------------------------------------------

    [Fact]
    public async Task P5_17_R_PP_05_Service_and_NonStocked_items_make_no_inventory_role_count_but_a_Stocked_item_in_the_same_group_is_rejected()
    {
        string group = await CreateGroupAsync("NOSTOCK");

        CommandReply service = await CreateItemAsync("PPC-SERVICE", group, itemType: "Service");
        CommandReply nonStocked = await CreateItemAsync("PPC-NONSTOCKED", group, itemType: "NonStocked");
        CommandReply stocked = await CreateItemAsync("PPC-STOCKED", group, itemType: "Stocked");

        Assert.True(service.Status == 200, service.Body);
        Assert.True(nonStocked.Status == 200, nonStocked.Body);
        AssertIncomplete(stocked);
        Assert.Equal("5", Gaps(stocked));
        Assert.Contains(Gap("INVENTORY", group, "2026-02-01 (open-ended)"), Message(stocked), StringComparison.Ordinal);
        Assert.Equal(0L, await ItemRowsAsync("PPC-STOCKED"));
        Assert.Equal(2L, await _host.ScalarAsync("SELECT count(*) FROM kernel.item_company WHERE item_posting_group = @group", Ct, ("group", group)));
    }

    /// <summary>The clerk's ITEM_MAINTAINER role in a company the test created, so ITEM.CREATE is in scope there (R-SEC-01); the truncate removes it.</summary>
    private Task GrantClerkItemMaintainerAsync(Guid company)
    {
        string system = Kernel.Contracts.Security.WellKnownUsers.System.Value.ToString();
        return _db.ExecuteAsMigratorAsync(
            "INSERT INTO kernel.role_assignment (id, user_id, role_id, company_id, site_id, valid_from, valid_to, assigned_by, created_at, created_by, updated_at, updated_by) " +
            $"VALUES ('{Guid.NewGuid()}', '{Milestone1IdentityFixture.ClerkId}', '{Milestone1IdentityFixture.ItemMaintainerRoleId}', '{company}', NULL, '2026-01-01', NULL, '{system}', now(), '{system}', now(), '{system}')",
            Ct);
    }
}
