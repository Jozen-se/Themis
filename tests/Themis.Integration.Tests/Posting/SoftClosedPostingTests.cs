using Npgsql;
using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Documents;
using Themis.Kernel.Identity;
using Themis.Kernel.Organisation;

namespace Themis.Integration.Tests.Posting;

/// <summary>
/// The posting side of the period lock (milestone 2 step 6 brief, Build item 7 and Tests; P6-1, P6-8; R-LED-04): an Open period
/// posts; a SoftClosed one posts only for a user who holds FISCAL_PERIOD.POST_SOFT_CLOSED in the document's company and otherwise
/// answers 422 fiscal_period_soft_closed; a Closed one answers fiscal_period_not_open with or without the permission; a date in no
/// period stays fiscal_period_not_found. The handler evaluates the permission and the posting service reads the period after its
/// company row lock (class 1b), so the period is checked after the item guards and after the document row lock (class 1). The
/// permission is granted through a test-only role (<see cref="SoftClosedPosters"/>), never through the production fixture.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class SoftClosedPostingTests : IAsyncLifetime
{
    private const string Adjustments = "/v1/kernel/inventory-adjustments";
    private const string Periods = "/v1/kernel/fiscal-periods";
    private const string June = "2026-06-15";
    private const string January = "2026-01-15";

    private static readonly Guid Se01 = Milestone1OrganisationFixture.CompanyId;
    private static readonly Guid Warehouse = Milestone1OrganisationFixture.WarehouseId;

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;
    private SoftClosedPosters _posters = null!;
    private int _sequence;

    public SoftClosedPostingTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Guid Period(int number) => Milestone1OrganisationFixture.PeriodId(number);

    public async ValueTask InitializeAsync()
    {
        await _db.TruncateAsync(Ct);
        _host = await PipelineTestHost.StartAsync(_db);
        _posters = await SoftClosedPosters.CreateAsync(_db, Ct);
    }

    public async ValueTask DisposeAsync()
    {
        _host.PostingLockSeam.BeforeCompanyLock = null;
        await _host.DisposeAsync();
        await _db.TruncateAsync(CancellationToken.None);
        await _posters.DisposeAsync();
    }

    [Fact]
    public async Task R_LED_04_P6_8_a_SoftClosed_period_accepts_a_posting_from_a_user_holding_FISCAL_PERIOD_POST_SOFT_CLOSED_in_the_document_company()
    {
        string permitted = await _posters.AddPosterAsync(Se01, Ct);
        Guid item = await CreateItemAsync();
        Assert.Equal(200, (await SoftCloseAsync(Period(6), "sc-permitted")).Status);
        Guid draft = await DraftAsync("permitted", item, June);

        CommandReply posted = await PostAsync(draft, "permitted-post", permitted);

        Assert.True(posted.Status == 200, posted.Body);
        Assert.Equal("Posted", posted.Json!["status"]!.GetValue<string>());
        // The journal entry takes its period and its fiscal year's series from the posting service's period read (P6-1).
        Assert.Equal(Period(6), await _host.ScalarAsync("SELECT fiscal_period_id FROM kernel.journal_entry WHERE source_document_id = @id", Ct, ("id", draft)));
        Assert.StartsWith("JE2026-", (string)(await _host.ScalarAsync("SELECT entry_number FROM kernel.journal_entry WHERE source_document_id = @id", Ct, ("id", draft)))!, StringComparison.Ordinal);
        Assert.Equal(("SoftClosed", 2L), await StatusAsync(Period(6)));
    }

    [Fact]
    public async Task R_LED_04_P6_8_a_SoftClosed_period_refuses_a_posting_from_a_user_without_POST_SOFT_CLOSED_with_422_fiscal_period_soft_closed_and_nothing_is_posted()
    {
        // The fixture clerk holds INVENTORY_ADJUSTMENT.POST but not FISCAL_PERIOD.POST_SOFT_CLOSED.
        Guid item = await CreateItemAsync();
        Assert.Equal(200, (await SoftCloseAsync(Period(6), "sc-refused")).Status);
        Guid draft = await DraftAsync("refused", item, June);

        CommandReply refused = await PostAsync(draft, "refused-post", TestUsers.ClerkSubject);

        Assert.True(refused.Status == 422, refused.Body);
        Assert.Equal(("R-LED-04", FiscalPeriodCodes.SoftClosed), (refused.RuleId, refused.Code));
        Assert.Contains(FiscalPeriodPermissions.PostSoftClosed, refused.Body, StringComparison.Ordinal);
        await AssertNothingPostedAsync(draft);
    }

    [Fact]
    public async Task R_LED_04_P6_8_a_user_holding_POST_SOFT_CLOSED_only_in_another_company_is_refused_fiscal_period_soft_closed_in_the_document_company()
    {
        CommandReply company = await _host.PostAsync(OrganisationBodies.Companies, OrganisationBodies.Company("SCPOST", organisationNumber: TestPersonalData.OrganisationNumber("559912-0012"), vatNumber: TestPersonalData.VatNumber("SE559912001201")), "scp-company", cancellationToken: Ct);
        Assert.True(company.Status == 200, company.Body);
        // INVENTORY_ADJUSTMENT.POST in SE01, FISCAL_PERIOD.POST_SOFT_CLOSED only in the other company.
        string elsewhere = await _posters.AddPosterAsync(company.Json!["id"]!.GetValue<Guid>(), Ct);
        string permitted = await _posters.AddPosterAsync(Se01, Ct);
        Guid item = await CreateItemAsync();
        Assert.Equal(200, (await SoftCloseAsync(Period(7), "sc-elsewhere")).Status);
        Guid first = await DraftAsync("elsewhere", item, "2026-07-10");

        CommandReply refused = await PostAsync(first, "elsewhere-post", elsewhere);

        Assert.True(refused.Status == 422, refused.Body);
        Assert.Equal(("R-LED-04", FiscalPeriodCodes.SoftClosed), (refused.RuleId, refused.Code));
        await AssertNothingPostedAsync(first);

        // The same draft posts for a user who holds the permission in SE01.
        CommandReply posted = await PostAsync(first, "elsewhere-permitted", permitted);
        Assert.True(posted.Status == 200, posted.Body);
    }

    [Fact]
    public async Task R_LED_04_P6_8_a_Closed_period_refuses_a_posting_with_and_without_POST_SOFT_CLOSED_with_fiscal_period_not_open()
    {
        string permitted = await _posters.AddPosterAsync(Se01, Ct);
        Guid item = await CreateItemAsync();
        Guid withPermission = await DraftAsync("closed-permitted", item, January);
        Guid without = await DraftAsync("closed-clerk", item, January);

        // The fixture's period 1 is Closed (R-PER-01: final).
        CommandReply permittedReply = await PostAsync(withPermission, "closed-permitted-post", permitted);
        CommandReply clerkReply = await PostAsync(without, "closed-clerk-post", TestUsers.ClerkSubject);

        foreach (CommandReply reply in new[] { permittedReply, clerkReply })
        {
            Assert.True(reply.Status == 422, reply.Body);
            Assert.Equal(("R-LED-04", FiscalPeriodCodes.NotOpen), (reply.RuleId, reply.Code));
        }

        await AssertNothingPostedAsync(withPermission);
        await AssertNothingPostedAsync(without);
    }

    [Fact]
    public async Task R_LED_04_P6_8_a_posting_date_in_no_fiscal_period_stays_fiscal_period_not_found_with_or_without_POST_SOFT_CLOSED()
    {
        string permitted = await _posters.AddPosterAsync(Se01, Ct);
        Guid item = await CreateItemAsync();
        Guid withPermission = await DraftAsync("nowhere-permitted", item, "2027-03-15");
        Guid without = await DraftAsync("nowhere-clerk", item, "2027-03-15");

        CommandReply permittedReply = await PostAsync(withPermission, "nowhere-permitted-post", permitted);
        CommandReply clerkReply = await PostAsync(without, "nowhere-clerk-post", TestUsers.ClerkSubject);

        foreach (CommandReply reply in new[] { permittedReply, clerkReply })
        {
            Assert.True(reply.Status == 422, reply.Body);
            Assert.Equal(("R-LED-04", FiscalPeriodCodes.NotFound), (reply.RuleId, reply.Code));
        }

        await AssertNothingPostedAsync(withPermission);
        await AssertNothingPostedAsync(without);
    }

    [Fact]
    public async Task R_LED_04_R_DOC_01_R_INV_05_P6_1_a_draft_with_a_Closed_period_posting_date_and_an_item_guard_fault_answers_the_item_guard_first_and_the_period_is_checked_after_the_document_row_lock()
    {
        Guid item = await CreateItemAsync();
        Guid service = await CreateItemAsync(itemType: "Service");
        Guid blocked = await CreateItemAsync();
        // Each draft has two faults: a posting date in the Closed period 1 and a fault the handler's guards find before any lock.
        // Before milestone 2 step 6 the handler read the period first and answered fiscal_period_not_open to all three.
        Guid serviceInClosed = await DraftAsync("order-service", service, January);
        Guid blockedInClosed = await DraftAsync("order-blocked", blocked, January);
        // Since milestone 2 step 7a a draft refuses a Blocked item as a plain check (P7-6), so the item is blocked after its draft.
        await _host.ScalarAsync("UPDATE kernel.item_company SET status = 'Blocked' WHERE item_id = @item", Ct, ("item", blocked));
        Guid outboundCostInClosed = await DraftAsync("order-outbound", item, January, quantity: "-1");
        List<Guid> reachedPostingService = [];
        _host.PostingLockSeam.BeforeCompanyLock = (document, _, _) =>
        {
            lock (reachedPostingService)
            {
                reachedPostingService.Add(document);
            }

            return Task.CompletedTask;
        };

        CommandReply serviceReply = await PostAsync(serviceInClosed, "order-service-post", TestUsers.ClerkSubject);
        CommandReply blockedReply = await PostAsync(blockedInClosed, "order-blocked-post", TestUsers.ClerkSubject);
        CommandReply outboundReply = await PostAsync(outboundCostInClosed, "order-outbound-post", TestUsers.ClerkSubject);
        Assert.Empty(reachedPostingService);

        // A draft whose only fault is the Closed period passes the guards and the document lock (class 1) and is refused by the
        // posting service after its company row lock (class 1b, P6-1); the rollback leaves the document as it was.
        Guid onlyClosed = await DraftAsync("order-closed", item, January);
        CommandReply closedReply = await PostAsync(onlyClosed, "order-closed-post", TestUsers.ClerkSubject);

        Assert.True(serviceReply.Status == 422, serviceReply.Body);
        Assert.Equal(("R-DOC-01", PostInventoryAdjustmentHandler.ItemNotStocked), (serviceReply.RuleId, serviceReply.Code));
        Assert.Equal(("R-DOC-01", PostInventoryAdjustmentHandler.ItemNotActive), (blockedReply.RuleId, blockedReply.Code));
        Assert.Equal(("R-INV-05", PostInventoryAdjustmentHandler.EnteredCostOnOutbound), (outboundReply.RuleId, outboundReply.Code));
        Assert.Equal(("R-LED-04", FiscalPeriodCodes.NotOpen), (closedReply.RuleId, closedReply.Code));
        Assert.Equal([onlyClosed], reachedPostingService);
        foreach (Guid document in new[] { serviceInClosed, blockedInClosed, outboundCostInClosed, onlyClosed })
        {
            await AssertNothingPostedAsync(document);
        }
    }

    // ---- helpers ----------------------------------------------------------------------------------------------------------

    private Task<CommandReply> SoftCloseAsync(Guid period, string key) =>
        _host.PostAsync($"{Periods}/{period}/soft-close", null, key, ifMatch: "\"1\"", cancellationToken: Ct);

    private async Task<(string Status, long Version)> StatusAsync(Guid id) =>
        ((string)(await _host.ScalarAsync("SELECT status FROM kernel.fiscal_period WHERE id = @id", Ct, ("id", id)))!,
            (long)(await _host.ScalarAsync("SELECT version FROM kernel.fiscal_period WHERE id = @id", Ct, ("id", id)))!);

    private async Task<Guid> CreateItemAsync(string itemType = "Stocked")
    {
        string number = $"SCP-ITEM-{++_sequence}";
        CommandReply reply = await _host.PostAsync("/v1/kernel/items", new { companyId = Se01, itemNumber = number, description = $"Item {number}", itemType, baseUnit = "H87", lotTracking = "None", itemPostingGroup = "TRADE_GOODS", taxClass = "Standard", costingMethod = "MovingAverage", salesAllowed = true, purchaseAllowed = true }, "item-" + number, subject: TestUsers.ClerkSubject, cancellationToken: Ct);
        Assert.True(reply.Status == 200, reply.Body);
        return reply.Json!["id"]!.GetValue<Guid>();
    }

    private async Task<Guid> DraftAsync(string key, Guid item, string date, string quantity = "10")
    {
        object[] lines = [new { lineNumber = 1, itemId = item, quantity, warehouseId = Warehouse, stockStatus = "Available", enteredUnitCost = "2.00" }];
        CommandReply draft = await _host.PostAsync(Adjustments, new { companyId = Se01, documentDate = date, reasonCode = "CountDifference", warehouseId = Warehouse, postingDate = date, lines }, key + "-draft", subject: TestUsers.ClerkSubject, cancellationToken: Ct);
        Assert.True(draft.Status == 200, draft.Body);
        return draft.Json!["id"]!.GetValue<Guid>();
    }

    private Task<CommandReply> PostAsync(Guid id, string key, string subject) =>
        _host.PostAsync($"{Adjustments}/{id}/post", null, key, ifMatch: "\"1\"", subject: subject, cancellationToken: Ct);

    private async Task AssertNothingPostedAsync(Guid id)
    {
        Assert.Equal("Draft", await _host.ScalarAsync("SELECT status FROM kernel.document WHERE id = @id", Ct, ("id", id)));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT version FROM kernel.document WHERE id = @id", Ct, ("id", id)));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.journal_entry WHERE source_document_id = @id", Ct, ("id", id)));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.inventory_entry e JOIN kernel.document_line l ON l.id = e.source_line_id WHERE l.document_id = @id", Ct, ("id", id)));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE aggregate_id = @id AND event_type = 'INVENTORY_ADJUSTED'", Ct, ("id", id)));
    }
}

/// <summary>
/// The users who may post into a SoftClosed period (milestone 2 step 6, P6-8), written as test data like
/// <see cref="Identity.IdentityTestData"/> and removed on dispose: a test-only role holding FISCAL_PERIOD.POST_SOFT_CLOSED, and
/// users who hold the fixture's poster role in SE01 and that role in a company the test names. The production fixture never
/// grants the permission. Dispose after <see cref="PostgresFixture.TruncateAsync"/>, which removes what the users posted.
/// </summary>
internal sealed class SoftClosedPosters : IAsyncDisposable
{
    private readonly PostgresFixture _db;
    private readonly List<Guid> _users = [];
    private readonly Guid _role = Guid.NewGuid();

    private SoftClosedPosters(PostgresFixture db)
    {
        _db = db;
    }

    public static async Task<SoftClosedPosters> CreateAsync(PostgresFixture db, CancellationToken cancellationToken)
    {
        SoftClosedPosters posters = new(db);
        string system = WellKnownUsers.System.Value.ToString();
        string audit = $"now(), '{system}', now(), '{system}'";
        string code = "SOFT_CLOSED_POSTER_" + posters._role.ToString("N")[..8].ToUpperInvariant();
        await posters.RunAsync(
            $"INSERT INTO kernel.role (id, code, name, created_at, created_by, updated_at, updated_by) VALUES ('{posters._role}', '{code}', 'Soft-closed poster (test only)', {audit}); " +
            $"INSERT INTO kernel.role_permission (id, role_id, permission_code, created_at, created_by, updated_at, updated_by) VALUES (gen_random_uuid(), '{posters._role}', '{FiscalPeriodPermissions.PostSoftClosed}', {audit})",
            cancellationToken);
        return posters;
    }

    /// <summary>
    /// A user holding the fixture's poster role (INVENTORY_ADJUSTMENT.POST) company-wide in SE01 and, when a company is given,
    /// the test role with FISCAL_PERIOD.POST_SOFT_CLOSED company-wide there; returns the token subject.
    /// </summary>
    public async Task<string> AddPosterAsync(Guid? softClosedCompany, CancellationToken cancellationToken)
    {
        Guid user = Guid.NewGuid();
        string subject = "scposter-" + Guid.NewGuid().ToString("N");
        string system = WellKnownUsers.System.Value.ToString();
        await RunAsync($"INSERT INTO kernel.user_account (id, external_subject, display_name, is_service_account, status, created_at, created_by, updated_at, updated_by) VALUES ('{user}', '{subject}', 'Soft-closed poster', false, 'Active', now(), '{system}', now(), '{system}')", cancellationToken);
        _users.Add(user);
        await RunAsync(Assignment(user, Milestone1IdentityFixture.PosterRoleId, Milestone1OrganisationFixture.CompanyId, system), cancellationToken);
        if (softClosedCompany is { } company)
        {
            await RunAsync(Assignment(user, _role, company, system), cancellationToken);
        }

        return subject;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (Guid user in _users)
        {
            // D-60: audit events are insert-only even for the table owner, so their cleanup goes through the fixture's cleanup seam.
            await _db.CleanupAsync($"DELETE FROM kernel.audit_event WHERE user_id = '{user}'", CancellationToken.None);
            await RunAsync($"DELETE FROM kernel.idempotency_record WHERE user_id = '{user}'; DELETE FROM kernel.role_assignment WHERE user_id = '{user}'; DELETE FROM kernel.user_account WHERE id = '{user}'", CancellationToken.None);
        }

        await RunAsync($"DELETE FROM kernel.role_assignment WHERE role_id = '{_role}'; DELETE FROM kernel.role_permission WHERE role_id = '{_role}'; DELETE FROM kernel.role WHERE id = '{_role}'", CancellationToken.None);
    }

    private static string Assignment(Guid user, Guid role, Guid company, string system) =>
        "INSERT INTO kernel.role_assignment (id, user_id, role_id, company_id, site_id, valid_from, valid_to, assigned_by, created_at, created_by, updated_at, updated_by) " +
        $"VALUES ('{Guid.NewGuid()}', '{user}', '{role}', '{company}', NULL, '2026-01-01', NULL, '{system}', now(), '{system}', now(), '{system}')";

    private async Task RunAsync(string sql, CancellationToken cancellationToken)
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.ConnectionStringFor("themis_migrator"), cancellationToken);
        await using NpgsqlCommand command = new(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
