using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Organisation;
using Themis.Kernel.Posting;

namespace Themis.Integration.Tests.Posting;

/// <summary>
/// VALIDATE_POSTING_PROFILE end to end (milestone 2 step 6 brief, Build item 6 and Tests; P6-3, P6-4; D-67, D-71): it reports
/// the same gaps as the step 5 completeness check, the roles of unbuilt events as information, and a partly hidden rule pair
/// as a warning naming the winner; it writes no audit or outbox row and takes no row lock, so it completes while another
/// connection holds the company row FOR UPDATE; a rule END committed between two of its statements does not change its result
/// (one REPEATABLE READ snapshot); and it is company-scope under POSTING_PROFILE_RULE.READ (R-SEC-01).
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class ValidatePostingProfileTests : IAsyncLifetime
{
    private const string Rules = "/v1/kernel/posting-profile-rules";
    private const string TradeGoods = Milestone1GeneralLedgerFixture.TradeGoods;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
    private static readonly Guid Company = Milestone1OrganisationFixture.CompanyId;
    private static readonly Guid Adjustment = Milestone1GeneralLedgerFixture.AdjustmentAccountId;

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;
    private OrganisationTestUsers _users = null!;

    public ValidatePostingProfileTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Validation(Guid company) => PostingProfileValidationRoutes.Validation.Replace("{companyId}", company.ToString(), StringComparison.Ordinal);

    public async ValueTask InitializeAsync()
    {
        await _db.TruncateAsync(Ct);
        _host = await PipelineTestHost.StartAsync(_db);
        _users = new OrganisationTestUsers(_db);
    }

    public async ValueTask DisposeAsync()
    {
        _host.PostingProfileValidationSeam.AfterGaps = null;
        await _users.DisposeAsync();
        await _host.DisposeAsync();
        await _db.TruncateAsync(CancellationToken.None);
    }

    // ---- D-71: the gaps of the step 5 check ---------------------------------------------------------------------------

    [Fact]
    public async Task P6_3_D_71_R_PP_05_it_reports_the_same_gaps_as_the_step_5_check_with_no_pending_change()
    {
        await CreateItemAsync("VPP-GAPS");
        await using IncompleteProfileSeam seam = await IncompleteProfileSeam.WithoutRulesAsync(_db, Ct, Milestone1GeneralLedgerFixture.ScrapRuleId, Milestone1GeneralLedgerFixture.OtherRuleId);

        JsonNode validation = await ValidateAsync();
        IReadOnlyList<PostingProfileGap> expected = await StepFiveGapsAsync();

        Assert.False(validation["complete"]!.GetValue<bool>());
        Assert.Equal(Company, validation["companyId"]!.GetValue<Guid>());
        JsonArray gaps = validation["gaps"]!.AsArray();
        Assert.Equal(2, expected.Count);
        Assert.Equal(
            expected.Select(gap => (gap.AccountRole, gap.Keys.ItemPostingGroup!.Value.Value, gap.Keys.ReasonCode!.Value.ToString(), gap.From.ToString(), gap.To?.ToString())).ToArray(),
            gaps.Select(gap => (gap!["accountRole"]!.GetValue<string>(), gap["keys"]!["itemPostingGroup"]!.GetValue<string>(), gap["keys"]!["reasonCode"]!.GetValue<string>(), gap["from"]!.GetValue<string>(), gap["to"]?.GetValue<string>())).ToArray());
        // SE01's January is Closed, so the horizon starts in February and the gaps are open-ended (P5-5, RR-144).
        Assert.All(gaps, gap => Assert.Equal(("INVENTORY_ADJUSTMENT", TradeGoods, "2026-02-01", Milestone1OrganisationFixture.CompanyCode),
            (gap!["accountRole"]!.GetValue<string>(), gap["keys"]!["itemPostingGroup"]!.GetValue<string>(), gap["from"]!.GetValue<string>(), gap["companyCode"]!.GetValue<string>())));
        Assert.Equal(["Other", "Scrap"], gaps.Select(gap => gap!["keys"]!["reasonCode"]!.GetValue<string>()).Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task P6_3_D_71_a_complete_profile_is_complete_with_no_gap()
    {
        await CreateItemAsync("VPP-COMPLETE");

        JsonNode validation = await ValidateAsync();

        Assert.True(validation["complete"]!.GetValue<bool>());
        Assert.Empty(validation["gaps"]!.AsArray());
        Assert.Empty(await StepFiveGapsAsync());
    }

    // ---- D-67: unbuilt events are information -------------------------------------------------------------------------

    [Fact]
    public async Task P6_3_D_67_the_roles_of_unbuilt_events_are_listed_as_information_never_as_gaps()
    {
        // A Stocked TRADE_GOODS item makes the group active; COGS, REVENUE and the other roles of unbuilt events have no rule.
        await CreateItemAsync("VPP-INFO");

        JsonNode validation = await ValidateAsync();

        Assert.True(validation["complete"]!.GetValue<bool>());
        JsonArray information = validation["information"]!.AsArray();
        string[] expected = [.. PostingEvents.All.Where(posting => !PostingEvents.Built.Contains(posting)).Select(posting => posting.Id)];
        Assert.Equal(expected, information.Select(item => item!["eventId"]!.GetValue<string>()).ToArray());
        Assert.DoesNotContain(information, item => item!["eventId"]!.GetValue<string>() is "E-01" or "E-02");
        JsonNode goodsIssue = information.Single(item => item!["eventId"]!.GetValue<string>() == "E-03")!;
        Assert.Equal("DELIVERY", goodsIssue["documentType"]!.GetValue<string>());
        Assert.Equal([AccountRoles.CostOfGoodsSold, AccountRoles.Inventory], goodsIssue["roles"]!.AsArray().Select(role => role!.GetValue<string>()).ToArray());
        JsonNode invoice = information.Single(item => item!["eventId"]!.GetValue<string>() == "E-04")!;
        Assert.Equal([AccountRoles.Receivables, AccountRoles.Revenue, AccountRoles.OutputVat], invoice["roles"]!.AsArray().Select(role => role!.GetValue<string>()).ToArray());
        // D-91 (S6-14): the goods receipt, until a product type posts it.
        JsonNode goodsReceipt = information.Single(item => item!["eventId"]!.GetValue<string>() == "E-14")!;
        Assert.Equal("GOODS_RECEIPT", goodsReceipt["documentType"]!.GetValue<string>());
        Assert.Equal([AccountRoles.Inventory, AccountRoles.GoodsReceivedNotInvoiced], goodsReceipt["roles"]!.AsArray().Select(role => role!.GetValue<string>()).ToArray());
    }

    // ---- P6-4: the hidden-rule warning --------------------------------------------------------------------------------

    [Fact]
    public async Task P6_4_R_PP_01_a_partly_hidden_rule_pair_is_a_warning_naming_both_rules_the_shared_keys_the_dates_and_P6_20_the_winner_resolution_picks()
    {
        await CreateItemAsync("VPP-WARN");
        // (TRADE_GOODS, any reason) and (any group, Scrap): neither specialises the other and both match (TRADE_GOODS, Scrap),
        // where the item posting group ranks first (R-PP-01, D-19); (any group, Scrap) still wins for every other group.
        Guid groupRule = await CreateRuleAsync("vpp-warn-group", TradeGoods, reason: null, "2026-03-01");
        Guid scrapRule = await CreateRuleAsync("vpp-warn-scrap", group: null, "Scrap", "2026-01-01", "2026-10-01");

        JsonNode validation = await ValidateAsync();

        Assert.True(validation["complete"]!.GetValue<bool>());
        JsonNode warning = Assert.Single(validation["warnings"]!.AsArray())!;
        // P6-20: the winner is the rule resolution picks for (TRADE_GOODS, Scrap). The fixture's own (TRADE_GOODS, Scrap)
        // rule matches it more specifically than either rule of the pair, so it is named; the pair's lower-ranking rule is the hidden one.
        Assert.Equal(("INVENTORY_ADJUSTMENT", Milestone1GeneralLedgerFixture.ScrapRuleId, scrapRule), (warning["accountRole"]!.GetValue<string>(), warning["winnerRuleId"]!.GetValue<Guid>(), warning["hiddenRuleId"]!.GetValue<Guid>()));
        Assert.NotEqual(groupRule, warning["winnerRuleId"]!.GetValue<Guid>());
        Assert.Equal((TradeGoods, "Scrap"), (warning["sharedKeys"]!["itemPostingGroup"]!.GetValue<string>(), warning["sharedKeys"]!["reasonCode"]!.GetValue<string>()));
        Assert.Equal(("2026-03-01", "2026-10-01"), (warning["from"]!.GetValue<string>(), warning["to"]!.GetValue<string>()));
    }

    // ---- P6-3: no audit, no outbox, no row lock -----------------------------------------------------------------------

    [Fact]
    public async Task R_LED_08_P6_3_it_writes_no_audit_or_outbox_row_and_completes_while_another_connection_holds_the_company_row_FOR_UPDATE()
    {
        await CreateItemAsync("VPP-NOLOCK");
        long audits = await _host.CountAsync("kernel.audit_event", Ct);
        long events = await _host.CountAsync("kernel.outbox_event", Ct);
        long idempotency = await _host.CountAsync("kernel.idempotency_record", Ct);

        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.ConnectionStringFor("themis_migrator"), Ct);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(Ct);
        await using (NpgsqlCommand hold = new($"SELECT id FROM kernel.company WHERE id = '{Company}' FOR UPDATE", connection, transaction))
        {
            Assert.Equal(Company, await hold.ExecuteScalarAsync(Ct));
        }

        // A query that took any row lock on the company would wait here; it completes with the row still held.
        CommandReply reply = await _host.GetAsync(Validation(Company), cancellationToken: Ct).WaitAsync(Patience, Ct);
        await transaction.RollbackAsync(Ct);

        Assert.True(reply.Status == 200, reply.Body);
        Assert.True(reply.Json!["complete"]!.GetValue<bool>());
        Assert.Equal(audits, await _host.CountAsync("kernel.audit_event", Ct));
        Assert.Equal(events, await _host.CountAsync("kernel.outbox_event", Ct));
        Assert.Equal(idempotency, await _host.CountAsync("kernel.idempotency_record", Ct));
    }

    [Fact]
    public async Task D_71_P6_3_P6_4_a_rule_END_committed_between_two_of_its_statements_does_not_change_its_result_one_snapshot()
    {
        await CreateItemAsync("VPP-SNAPSHOT");
        Guid groupRule = await CreateRuleAsync("vpp-snap-group", TradeGoods, reason: null, "2026-01-01");
        Guid scrapRule = await CreateRuleAsync("vpp-snap-scrap", group: null, "Scrap", "2026-01-01");
        JsonNode before = await ValidateAsync();
        Assert.Null(Assert.Single(before["warnings"]!.AsArray())!["to"]?.GetValue<string>());

        CommandReply? ended = null;
        int calls = 0;
        _host.PostingProfileValidationSeam.AfterGaps = async (_, ct) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                // Commits on its own connection while the query's transaction is open: END takes the company row FOR UPDATE,
                // which the query does not hold, so it does not wait (P6-3).
                ended = await _host.PostAsync($"{Rules}/{scrapRule}/end", new { validTo = "2026-09-01" }, "vpp-snap-end", ifMatch: "\"1\"", cancellationToken: ct);
            }
        };

        JsonNode during = await ValidateAsync();

        Assert.NotNull(ended);
        Assert.True(ended.Status == 200, ended.Body);
        Assert.Equal("2026-09-01", await _host.ScalarAsync("SELECT valid_to::text FROM kernel.posting_profile_rule WHERE id = @id", Ct, ("id", scrapRule)));
        // The rule read after the END still sees the snapshot of the query's first statement: the same result as before.
        Assert.Equal(before.ToJsonString(), during.ToJsonString());

        JsonNode after = await ValidateAsync();
        JsonNode warning = Assert.Single(after["warnings"]!.AsArray())!;
        // P6-20: the fixture's (TRADE_GOODS, Scrap) rule is what resolution picks for the shared pattern, so it is the named winner.
        Assert.Equal((Milestone1GeneralLedgerFixture.ScrapRuleId, scrapRule, "2026-09-01"), (warning["winnerRuleId"]!.GetValue<Guid>(), warning["hiddenRuleId"]!.GetValue<Guid>(), warning["to"]!.GetValue<string>()));
        Assert.NotEqual(groupRule, warning["winnerRuleId"]!.GetValue<Guid>());
    }

    // ---- R-SEC-01 -----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task R_SEC_01_P6_3_it_needs_POSTING_PROFILE_RULE_READ_and_a_company_wide_assignment_in_the_company()
    {
        string siteLimited = await _users.AddAdministratorAsync(Company, Milestone1OrganisationFixture.SiteId, Ct);

        CommandReply administrator = await _host.GetAsync(Validation(Company), cancellationToken: Ct);
        CommandReply clerk = await _host.GetAsync(Validation(Company), subject: TestUsers.ClerkSubject, cancellationToken: Ct);
        CommandReply limited = await _host.GetAsync(Validation(Company), subject: siteLimited, cancellationToken: Ct);
        // A company the administrator holds no assignment in, one that does not exist among them: out of scope before any read,
        // as for the company's rule list.
        CommandReply unknown = await _host.GetAsync(Validation(Guid.NewGuid()), cancellationToken: Ct);

        Assert.True(administrator.Status == 200, administrator.Body);
        Assert.True(clerk.Status == 403 && clerk.Code == "permission_missing", clerk.Body);
        Assert.True(limited.Status == 403 && limited.Code == "out_of_scope", limited.Body);
        Assert.True(unknown.Status == 403 && unknown.Code == "out_of_scope", unknown.Body);
        Assert.Equal(0L, await _host.CountAsync("kernel.idempotency_record", Ct));
    }

    // ---- helpers -----------------------------------------------------------------------------------------------------

    private async Task<JsonNode> ValidateAsync()
    {
        CommandReply reply = await _host.GetAsync(Validation(Company), cancellationToken: Ct);
        Assert.True(reply.Status == 200, reply.Body);
        return reply.Json!;
    }

    /// <summary>The step 5 check itself, with no pending change, on a unit of work of its own.</summary>
    private async Task<IReadOnlyList<PostingProfileGap>> StepFiveGapsAsync()
    {
        await using IKernelUnitOfWork unitOfWork = await _host.Services.GetRequiredService<IUnitOfWorkFactory>().BeginAsync(UnitOfWorkContext.Installation, Ct);
        return await _host.Services.GetRequiredService<IPostingProfileCompleteness>().FindGapsAsync(unitOfWork, Company, null, Ct);
    }

    private async Task CreateItemAsync(string number)
    {
        CommandReply reply = await _host.PostAsync("/v1/kernel/items", new { companyId = Company, itemNumber = number, description = $"Item {number}", itemType = "Stocked", baseUnit = "H87", lotTracking = "None", itemPostingGroup = TradeGoods, taxClass = "Standard", costingMethod = "MovingAverage", salesAllowed = true, purchaseAllowed = true }, "item-" + number, subject: TestUsers.ClerkSubject, cancellationToken: Ct);
        Assert.True(reply.Status == 200, reply.Body);
    }

    private async Task<Guid> CreateRuleAsync(string key, string? group, string? reason, string validFrom, string? validTo = null)
    {
        CommandReply reply = await _host.PostAsync(Rules, new { companyId = Company, accountRole = AccountRoles.InventoryAdjustment, accountId = Adjustment, itemPostingGroup = group, reasonCode = reason, validFrom, validTo }, key, cancellationToken: Ct);
        Assert.True(reply.Status == 200, reply.Body);
        return reply.Json!["id"]!.GetValue<Guid>();
    }
}
