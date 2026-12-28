using System.Text.Json.Nodes;
using Themis.Integration.Tests.Identity;
using Themis.Integration.Tests.Invariants;
using Themis.Integration.Tests.MasterData;
using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;
using Themis.Integration.Tests.Posting;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Identity;
using Themis.Kernel.Organisation;

namespace Themis.Integration.Tests.Scenarios;

/// <summary>
/// The built scenarios of the Specification's catalogue that no single test walked before (milestone 2 step 14, release 14-2; D-80,
/// RR-127): each test chains commands over HTTP from start to end, on a seeded database of the class with the product's defaults, so
/// one user prepares and another posts (R-SEC-03). One exception: SC-05 posts in a second company, where the shared test data has switched
/// four-eyes posting off; one user prepares and another posts there too, but nothing in that test requires it. The rules on the way have
/// tests of their own; these show that the steps fit together.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class ScenarioTests : IClassFixture<SeededDatabase>, IAsyncLifetime
{
    private const string June = LifecycleTestData.June;
    private const string July = ReversalTestData.July;
    private const string Adjustments = LifecycleTestData.Adjustments;
    private const string Journals = ManualJournalTestData.Journals;

    private static readonly Guid Se01 = LifecycleTestData.Se01;

    private readonly PostgresFixture _server;
    private readonly SeededDatabase _db;
    private AccessControlHarness _access = null!;
    private LifecycleTestData _masterData = null!;
    private string _preparer = null!;
    private string _poster = null!;

    public ScenarioTests(PostgresFixture server, SeededDatabase db)
    {
        _server = server;
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _access = await AccessControlHarness.StartAsync(_server, _db);
        _masterData = new LifecycleTestData(_access.Host, Ct);
        // Both may prepare and post, so only the four-eyes rule tells them apart.
        (_preparer, _poster) = (await ClerkAsync(), await ClerkAsync());
    }

    public async ValueTask DisposeAsync() => await _access.DisposeAsync();

    [Fact]
    public async Task SC_03_R_DOC_01_R_PP_05_an_item_a_warehouse_and_an_account_are_blocked_deactivated_and_reactivated_while_documents_are_open()
    {
        (Guid item, Guid row) = await _masterData.ItemAsync("SC03");
        Guid warehouse = await _masterData.WarehouseAsync("SC03");
        Guid account = await AccountAsync("SC03A", "Expense");
        Guid counter = await AccountAsync("SC03B", "Liability");

        // The item, then the warehouse: a block stops the open draft's posting, the draft stops the deactivation.
        foreach ((string path, string code) in new[] { (LifecycleTestData.ItemCompanyCommand(row, string.Empty), "item_not_active"), (LifecycleTestData.WarehouseCommand(warehouse, string.Empty), "warehouse_not_active") })
        {
            Guid open = await AdjustmentAsync(Se01, June, ReversalTestData.Line(1, item, "10", "2.00", warehouse));
            long version = 1;
            await AcceptedAsync(path + "block", new { reason = "Under review" }, version++);
            AssertRefused(await PostAsync(Adjustments, open), "R-DOC-01", code);
            AssertRefused(await SendAsync(path + "deactivate", null, version), "R-DOC-01", "open_documents");
            await AcceptedAsync(path + "unblock", null, version++);
            AssertPosted(await PostAsync(Adjustments, open));

            // Once the draft is posted its stock stops the deactivation, until it is reversed.
            AssertRefused(await SendAsync(path + "deactivate", null, version), "R-DOC-01", "stock_on_hand");
            AssertStatus(await ReverseAsync(Adjustments, open), "Reversed");
            await AcceptedAsync(path + "deactivate", null, version++);
            AssertRefused(await _access.PostAsync(Adjustments, AdjustmentBody(Se01, June, ReversalTestData.Line(1, item, "10", "2.00", warehouse)), subject: _preparer), "R-DOC-01", code);
            await AcceptedAsync(path + "reactivate", null, version);
        }

        // The account, with an open manual journal on it.
        string lifecycle = AccountTestData.Lifecycle(account, string.Empty);
        Guid journal = await JournalAsync(account, counter);
        await AcceptedAsync(lifecycle + "block", new { reason = "Under review" }, 1);
        AssertRefused(await PostAsync(Journals, journal), "R-DOC-01", "account_not_active");
        AssertRefused(await SendAsync(lifecycle + "deactivate", null, 2), "R-DOC-01", "open_documents");
        await AcceptedAsync(lifecycle + "unblock", null, 2);
        AssertPosted(await PostAsync(Journals, journal));
        AssertRefused(await SendAsync(lifecycle + "deactivate", null, 3), "R-DOC-01", "account_balance_not_zero");
        AssertStatus(await ReverseAsync(Journals, journal), "Reversed");
        await AcceptedAsync(lifecycle + "deactivate", null, 3);
        await AcceptedAsync(lifecycle + "reactivate", null, 4);

        // Everything is Active again: one more document of each kind posts.
        AssertPosted(await PostAsync(Adjustments, await AdjustmentAsync(Se01, June, ReversalTestData.Line(1, item, "10", "2.00", warehouse))));
        AssertPosted(await PostAsync(Journals, await JournalAsync(account, counter)));
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task SC_04_R_PP_01_R_PP_02_R_MD_02_D_71_the_account_of_a_posting_profile_rule_changes_and_each_posting_uses_the_account_of_its_posting_date()
    {
        string group = await _masterData.GroupAsync("SC04");
        (_, Guid rule) = await _masterData.StockedRulesAsync(Se01, group, "sc04");
        Guid before = (Guid)(await _access.ScalarAsync("SELECT account_id FROM kernel.posting_profile_rule WHERE id = @id", ("id", rule)))!;
        Guid after = await AccountAsync("SC04", "Expense");
        Guid item = (await _masterData.ItemAsync("SC04", group)).Item;
        Guid first = await AdjustmentAsync(Se01, June, ReversalTestData.Line(1, item, "10", "2.00"));
        AssertPosted(await PostAsync(Adjustments, first));

        await AcceptedAsync($"/v1/kernel/posting-profile-rules/{rule}/update", new { accountId = after, effectiveFrom = "2026-07-01" }, 1);
        Guid datedBefore = await AdjustmentAsync(Se01, "2026-06-30", ReversalTestData.Line(1, item, "10", "2.00"));
        Guid datedFrom = await AdjustmentAsync(Se01, "2026-07-01", ReversalTestData.Line(1, item, "10", "2.00"));
        AssertPosted(await PostAsync(Adjustments, datedBefore));
        AssertPosted(await PostAsync(Adjustments, datedFrom));

        Assert.NotEqual(before, after);
        Assert.Equal([before, before, after], [await AdjustmentAccountAsync(first), await AdjustmentAccountAsync(datedBefore), await AdjustmentAccountAsync(datedFrom)]);
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task SC_05_R_LED_04_R_PER_01_I_06_a_fiscal_year_is_created_a_period_soft_closed_posted_in_with_and_without_the_permission_and_closed()
    {
        // A second company, so that the year's first period has no earlier one that must be closed first.
        Guid company = await _masterData.SecondCompanyAsync();
        Guid warehouse = await _masterData.PostingSetupAsync(company);
        Guid item = (await _masterData.ItemAsync("SC05")).Item;
        Assert.Equal(200, (await _masterData.CreateItemCompanyAsync(item, company, "sc05-item")).Status);
        string preparer = await UserAsync(company, Milestone1IdentityFixture.PreparerRoleId);
        string poster = await UserAsync(company, Milestone1IdentityFixture.PosterRoleId);
        string permitted = await UserAsync(company, (await _access.CreateRoleAsync("INVENTORY_ADJUSTMENT.POST", "FISCAL_PERIOD.POST_SOFT_CLOSED")).Id);
        Guid period = (Guid)(await _access.ScalarAsync("SELECT id FROM kernel.fiscal_period WHERE company_id = @company AND period_number = 1", ("company", company)))!;
        string path = $"/v1/kernel/fiscal-periods/{period}/";
        async Task<Guid> DraftAsync() => AccessControlHarness.Id(await _access.PostAsync(Adjustments, AdjustmentBody(company, "2026-01-15", warehouse, ReversalTestData.Line(1, item, "10", "2.00", warehouse)), subject: preparer));
        (Guid open, Guid softClosed, Guid closed) = (await DraftAsync(), await DraftAsync(), await DraftAsync());

        AssertPosted(await PostAsync(Adjustments, open, poster));
        await AcceptedAsync(path + "soft-close", null, 1);
        AssertRefused(await PostAsync(Adjustments, softClosed, poster), "R-LED-04", "fiscal_period_soft_closed");
        AssertPosted(await PostAsync(Adjustments, softClosed, permitted));
        await AcceptedAsync(path + "close", null, 2);
        AssertRefused(await PostAsync(Adjustments, closed, permitted), "R-LED-04", "fiscal_period_not_open");

        Assert.Equal("Closed", await _access.ScalarAsync("SELECT status FROM kernel.fiscal_period WHERE id = @id", ("id", period)));
        Assert.Equal(2L, await _access.ScalarAsync("SELECT count(*) FROM kernel.journal_entry WHERE company_id = @company AND fiscal_period_id = @period", ("company", company), ("period", period)));
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task SC_07_D_66_R_MD_03_R_AUD_01_the_audit_trail_of_a_sole_trader_shows_its_values_before_ANONYMISE_and_the_same_events_without_them_after()
    {
        string auditor = await UserAsync(Se01, (await _access.CreateRoleAsync("AUDIT.READ", "AUDIT.READ_PERSONAL_DATA")).Id);
        string name = TestPersonalData.Name("Sole Trader SC07");
        CommandReply created = await _access.PostAsync(PartyBodies.Parties, PartyBodies.Create(name, TestPersonalData.OrganisationNumber("SC07"), isSoleTrader: true), subject: TestUsers.OrganisationAdministratorSubject);
        Guid party = AccessControlHarness.Id(created);
        async Task<JsonArray> TrailAsync()
        {
            CommandReply reply = await _access.GetAsync($"/v1/kernel/audit-events?entityType=Party&entityId={party}", auditor);
            Assert.True(reply.Status == 200, reply.Body);
            return reply.Json!["items"]!.AsArray();
        }

        await AcceptedAsync(PartyBodies.Path(party, "deactivate"), null, 1);
        JsonArray before = await TrailAsync();
        await AcceptedAsync(PartyBodies.Path(party, "anonymise"), null, 2);
        JsonArray after = await TrailAsync();

        static string[] Commands(JsonArray trail) => [.. trail.Select(item => item!["commandName"]!.GetValue<string>())];
        static JsonNode Name(JsonArray trail) => trail[0]!["changes"]!["name"]!["after"]!;
        Assert.Equal(["PARTY.CREATE", "PARTY.DEACTIVATE"], Commands(before));
        Assert.Equal(("resolved", name), (Name(before)["state"]!.GetValue<string>(), Name(before)["value"]!.GetValue<string>()));
        Assert.Equal(["PARTY.CREATE", "PARTY.DEACTIVATE", "PARTY.ANONYMISE"], Commands(after));
        Assert.Equal("erased", Name(after)["state"]!.GetValue<string>());
        Assert.DoesNotContain(TestPersonalData.Sentinel, after.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SC_09_R_SEC_03_R_ACC_01_I_09_a_manual_journal_is_refused_to_its_creator_posted_by_a_second_person_and_reversed()
    {
        Guid debit = await AccountAsync("SC09A", "Expense");
        Guid credit = await AccountAsync("SC09B", "Liability");
        Guid journal = await JournalAsync(debit, credit);

        AssertRefused(await PostAsync(Journals, journal, _preparer), "R-SEC-03", "four_eyes_required");
        AssertPosted(await PostAsync(Journals, journal));
        const string balance = "SELECT sum(amount) FROM kernel.journal_line WHERE account_id = @account";
        Assert.Equal((100m, -100m), ((decimal)(await _access.ScalarAsync(balance, ("account", debit)))!, (decimal)(await _access.ScalarAsync(balance, ("account", credit)))!));
        AssertStatus(await ReverseAsync(Journals, journal), "Reversed");

        Assert.Equal((0m, 0m), ((decimal)(await _access.ScalarAsync(balance, ("account", debit)))!, (decimal)(await _access.ScalarAsync(balance, ("account", credit)))!));
        Assert.Equal(2L, await _access.ScalarAsync("SELECT count(*) FROM kernel.journal_entry WHERE source_document_id = @id", ("id", journal)));
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task SC_10_R_SEC_02_D_70_a_second_role_that_breaks_segregation_of_duties_is_refused_until_the_first_has_ended()
    {
        (Guid user, string subject) = await _access.CreateUserAsync();
        Guid poster = (await _access.CreateRoleAsync("MANUAL_JOURNAL.POST")).Id;
        Guid reopener = (await _access.CreateRoleAsync("FISCAL_PERIOD.REOPEN")).Id;
        Guid first = await _access.AssignAsync(user, poster);
        Task<CommandReply> ReopenAsync() => _access.PostAsync($"/v1/kernel/fiscal-periods/{Milestone1OrganisationFixture.PeriodId(12)}/reopen", new { reason = "Late invoice" }, 1, subject);

        AssertRefused(await _access.TryAssignAsync(user, reopener), "R-SEC-02", "segregation_of_duties_conflict");
        // The first role stands, and the second gives nothing.
        AssertPosted(await PostAsync(Journals, await JournalAsync(await AccountAsync("SC10A", "Expense"), await AccountAsync("SC10B", "Liability")), subject));
        Assert.Equal(403, (await ReopenAsync()).Status);

        await AcceptedAsync($"{AccessControlHarness.Assignments}/{first}/end", new { validTo = AccessControlHarness.Today.ToString() }, 1, AccessControlHarness.Administrator);
        await _access.AssignAsync(user, reopener);
        // Permitted now: the refusal is the period's own, which is Open.
        AssertRefused(await ReopenAsync(), "R-DOC-01", "transition_not_allowed");
    }

    // ---- steps --------------------------------------------------------------------------------------------------------

    private Task<string> ClerkAsync() => UserAsync(Se01, Milestone1IdentityFixture.PreparerRoleId, Milestone1IdentityFixture.PosterRoleId, Milestone1IdentityFixture.JournalPreparerRoleId, Milestone1IdentityFixture.JournalPosterRoleId);

    private async Task<string> UserAsync(Guid company, params Guid[] roles)
    {
        (Guid user, string subject) = await _access.CreateUserAsync();
        foreach (Guid role in roles)
        {
            await _access.AssignAsync(user, role, company: company);
        }

        return subject;
    }

    private async Task<Guid> AccountAsync(string number, string type) => (await AccountTestData.CreateAccountAsync(_access.Host, number, type, cancellationToken: Ct)).Id;

    private static object AdjustmentBody(Guid company, string postingDate, object line) => AdjustmentBody(company, postingDate, LifecycleTestData.DefaultWarehouse, line);

    private static object AdjustmentBody(Guid company, string postingDate, Guid warehouse, object line) =>
        new { companyId = company, documentDate = postingDate, reasonCode = "CountDifference", warehouseId = warehouse, postingDate, lines = new[] { line } };

    private async Task<Guid> AdjustmentAsync(Guid company, string postingDate, object line) => await DraftedAsync(Adjustments, AdjustmentBody(company, postingDate, line));

    /// <summary>A draft journal of 100 from the second account to the first.</summary>
    private Task<Guid> JournalAsync(Guid debit, Guid credit) =>
        DraftedAsync(Journals, new { companyId = Se01, documentDate = June, description = ManualJournalTestData.Text, postingDate = June, lines = ManualJournalTestData.Pair(debit, credit) });

    private async Task<Guid> DraftedAsync(string route, object body)
    {
        CommandReply reply = await _access.PostAsync(route, body, subject: _preparer);
        Assert.True(reply.Status == 200, reply.Body);
        return AccessControlHarness.Id(reply);
    }

    /// <summary>POST of a version 1 draft, by the second person unless another is named.</summary>
    private Task<CommandReply> PostAsync(string route, Guid id, string? subject = null) => _access.PostAsync($"{route}/{id}/post", null, 1, subject ?? _poster);

    private Task<CommandReply> ReverseAsync(string route, Guid id) => _access.PostAsync($"{route}/{id}/reverse", new { postingDate = July, reason = ReversalTestData.Reason }, 2, _poster);

    /// <summary>A command of the organisation administrator, unless another user is named.</summary>
    private Task<CommandReply> SendAsync(string path, object? body, long version, string? subject = null) => _access.PostAsync(path, body, version, subject ?? TestUsers.OrganisationAdministratorSubject);

    private async Task AcceptedAsync(string path, object? body, long version, string? subject = null)
    {
        CommandReply reply = await SendAsync(path, body, version, subject);
        Assert.True(reply.Status == 200, $"{path}: {reply.Body}");
    }

    private static void AssertPosted(CommandReply reply) => AssertStatus(reply, "Posted");

    private static void AssertStatus(CommandReply reply, string status)
    {
        Assert.True(reply.Status == 200, reply.Body);
        Assert.Equal(status, reply.Json!["status"]!.GetValue<string>());
    }

    private static void AssertRefused(CommandReply reply, string ruleId, string code)
    {
        Assert.True(reply.Status == 422, reply.Body);
        Assert.Equal((ruleId, code), (reply.RuleId, reply.Code));
    }

    /// <summary>The account of the adjustment's line on the INVENTORY_ADJUSTMENT role.</summary>
    private async Task<Guid> AdjustmentAccountAsync(Guid document) => (Guid)(await _access.ScalarAsync(
        $"SELECT l.account_id FROM kernel.journal_line l JOIN kernel.journal_entry e ON e.id = l.journal_entry_id WHERE e.source_document_id = @id AND l.account_role = '{AccountRoles.InventoryAdjustment}'", ("id", document)))!;

    private async Task AssertInvariantsAsync()
    {
        IReadOnlyList<InvariantViolation> violations = await InvariantQueries.ViolationsAsync(_db.SuperuserConnectionString, Ct);
        Assert.True(violations.Count == 0, InvariantQueries.Describe(violations));
    }
}
