using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Organisation;

namespace Themis.Integration.Tests.Organisation;

/// <summary>
/// RR-45 for the organisation commands (milestone 2 step 3 brief, Tests): two creates racing past the handler's
/// duplicate check end with one row and the mapped R-MD-05 rejection stored for the loser, for each unique index
/// behind the rule: the chart code, the company code, the organisation number per country, the site code per company,
/// the warehouse code per company and, since step 4, the account number per chart. The organisation create seam holds the first create after its checks while the
/// second commits (docs/development/test-seams.md).
/// Since milestone 2 step 8c (P8-8) two COMPANY.CREATE can no longer pass the pre-checks together: the seam is after the class 0
/// lock of the party duplicate check, so the second waits for the lock and is then refused by the R-MD-05 pre-check. The RR-45
/// mapping of the two company unique indexes stays proven with the conflicting row inserted by test data while the create is held.
/// The index that keeps a party to one company cannot be reached through the API once the lock exists; it stays a backstop
/// without a mapped error.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class OrganisationRaceTests : IAsyncLifetime
{
    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;

    public OrganisationRaceTests(PostgresFixture db)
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
        _host.OrganisationCreateSeam.AfterDuplicateChecks = null;
        await _host.DisposeAsync();
    }

    [Theory]
    [InlineData("chart", "ux_chart_of_accounts_code", "chart_of_accounts_code_duplicate", "SELECT count(*) FROM kernel.chart_of_accounts WHERE code = 'RACE'")]
    [InlineData("site", "ux_site_company_code", "site_code_duplicate", "SELECT count(*) FROM kernel.site WHERE code = 'RACE'")]
    [InlineData("warehouse", "ux_warehouse_company_code", "warehouse_code_duplicate", "SELECT count(*) FROM kernel.warehouse WHERE code = 'RACE'")]
    [InlineData("account", "ux_account_chart_number", "account_number_duplicate", "SELECT count(*) FROM kernel.account WHERE account_number = 'RACE'")]
    public async Task RR_45_two_creates_racing_past_the_duplicate_check_end_with_one_row_and_the_mapped_R_MD_05_rejection_stored_for_the_loser(string which, string index, string code, string countSql)
    {
        (string route, object loserBody, object winnerBody, string heldEntity, string heldCode) = which switch
        {
            "chart" => (OrganisationBodies.Charts, new { code = "RACE", name = "Race chart" }, new { code = "race", name = "Race chart" }, "ChartOfAccounts", "RACE"),
            "account" => (AccountTestData.Accounts, AccountTestData.Create("RACE"), AccountTestData.Create("race"), "Account", "RACE"),
            "site" => (OrganisationBodies.Sites, new { companyId = Milestone1OrganisationFixture.CompanyId, code = "RACE", name = "Race site" }, new { companyId = Milestone1OrganisationFixture.CompanyId, code = "race", name = "Race site" }, "Site", "RACE"),
            _ => (OrganisationBodies.Warehouses, new { companyId = Milestone1OrganisationFixture.CompanyId, siteId = Milestone1OrganisationFixture.SiteId, code = "RACE", name = "Race warehouse", isDefault = false }, new { companyId = Milestone1OrganisationFixture.CompanyId, siteId = Milestone1OrganisationFixture.SiteId, code = "race", name = "Race warehouse", isDefault = false }, "Warehouse", "RACE"),
        };

        TaskCompletionSource paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int holds = 0;
        _host.OrganisationCreateSeam.AfterDuplicateChecks = async (entityType, entityCode, cancellationToken) =>
        {
            if (entityType == heldEntity && entityCode.Value == heldCode && Interlocked.Exchange(ref holds, 1) == 0)
            {
                paused.TrySetResult();
                await release.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            }
        };

        Task<CommandReply> loser = _host.PostAsync(route, loserBody, $"rr45-{which}-loser", cancellationToken: Ct);
        await paused.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        CommandReply winner = await _host.PostAsync(route, winnerBody, $"rr45-{which}-winner", cancellationToken: Ct);
        Assert.True(winner.Status == 200, winner.Body);
        release.SetResult();
        CommandReply lost = await loser;

        Assert.Equal(422, lost.Status);
        Assert.Equal(("R-MD-05", code), (lost.RuleId, lost.Code));
        Assert.Contains(_host.Logs.Lines, line => line.Message.Contains(index, StringComparison.Ordinal) && line.Message.Contains("23505", StringComparison.Ordinal) && line.Message.Contains("RR-45", StringComparison.Ordinal));
        Assert.Equal(1L, await _host.ScalarAsync(countSql, Ct));
        // Stored like any other rejection (R-API-03, R-API-01): the replay returns the same rejection.
        CommandReply replay = await _host.PostAsync(route, loserBody, $"rr45-{which}-loser", cancellationToken: Ct);
        Assert.Equal(422, replay.Status);
        Assert.True(replay.Replayed);
        Assert.Equal(code, replay.Code);
    }

    /// <summary>
    /// Milestone 2 step 8c (P8-8; the merged company rows of the RR-45 theory above, before step 8c): the first COMPANY.CREATE is
    /// held at the seam, which is after the class 0 lock; the second waits for the lock (an ungranted lock in pg_locks), and once
    /// the first commits it is refused by the R-MD-05 pre-check, with no unique violation and zero retries.
    /// </summary>
    [Theory]
    [InlineData("company-code", "company_code_duplicate", "SELECT count(*) FROM kernel.company WHERE code = 'RACE'")]
    [InlineData("organisation-number", "organisation_number_duplicate", "SELECT count(*) FROM kernel.company WHERE organisation_number_normalised = '7777777777ZPD8'")]
    public async Task R_MD_05_R_LED_08_P8_8_two_COMPANY_CREATE_the_second_waits_for_the_duplicate_check_lock_and_is_then_refused_by_the_pre_check(string which, string code, string countSql)
    {
        (object heldBody, object waitingBody, string heldCode) = which switch
        {
            "company-code" => (
                OrganisationBodies.Company("RACE", legalName: TestPersonalData.Name("Race Code One"), organisationNumber: TestPersonalData.OrganisationNumber("111111-1111"), vatNumber: null),
                OrganisationBodies.Company("race", legalName: TestPersonalData.Name("Race Code Two"), organisationNumber: TestPersonalData.OrganisationNumber("222222-2222"), vatNumber: null),
                "RACE"),
            _ => (
                OrganisationBodies.Company("RACE-A", legalName: TestPersonalData.Name("Race Number One"), organisationNumber: TestPersonalData.OrganisationNumber("777777-7777"), vatNumber: null),
                OrganisationBodies.Company("RACE-B", legalName: TestPersonalData.Name("Race Number Two"), organisationNumber: TestPersonalData.OrganisationNumber("7777 777 777"), vatNumber: null),
                "RACE-A"),
        };

        (TaskCompletionSource paused, TaskCompletionSource release) = HoldCompanyCreate(heldCode);
        Task<CommandReply> held = _host.PostAsync(OrganisationBodies.Companies, heldBody, $"lock-{which}-held", cancellationToken: Ct);
        await paused.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        Task<CommandReply> waiting = _host.PostAsync(OrganisationBodies.Companies, waitingBody, $"lock-{which}-waiting", cancellationToken: Ct);
        await _host.WaitForLockWaiterAsync(Ct);
        Assert.False(waiting.IsCompleted);
        release.SetResult();

        CommandReply won = await held;
        CommandReply lost = await waiting;
        Assert.True(won.Status == 200, won.Body);
        Assert.Equal((422, "R-MD-05", code), (lost.Status, lost.RuleId, lost.Code));
        // The pre-check refused it: no unique violation reached the database.
        Assert.DoesNotContain(_host.Logs.Lines, line => line.Message.Contains("23505", StringComparison.Ordinal));
        Assert.Equal(1L, await _host.ScalarAsync(countSql, Ct));
        // The loser's party and PARTY number were never written (D-64): one party beside the fixture's, the series after it.
        Assert.Equal(2L, await _host.CountAsync("kernel.party", Ct));
        Assert.Equal(3L, await _host.ScalarAsync("SELECT next_number FROM kernel.number_series WHERE company_id IS NULL AND document_type = 'PARTY'", Ct));
        Assert.Equal(0L, _host.Retries);
    }

    /// <summary>
    /// RR-45 for the two company unique indexes, kept since milestone 2 step 8c: the create is held at the seam after its checks,
    /// the conflicting company (and its party) is inserted by test data, and the unique violation on release is mapped to the
    /// R-MD-05 rejection and stored for the key.
    /// </summary>
    [Theory]
    [InlineData("company-code", "ux_company_code", "company_code_duplicate", "SELECT count(*) FROM kernel.company WHERE code = 'RACE'")]
    [InlineData("organisation-number", "ux_company_country_organisation_number", "organisation_number_duplicate", "SELECT count(*) FROM kernel.company WHERE organisation_number_normalised = '7777777777ZPD8'")]
    public async Task RR_45_a_COMPANY_CREATE_whose_conflicting_row_test_data_inserts_after_its_checks_gets_the_mapped_R_MD_05_rejection_stored(string which, string index, string code, string countSql)
    {
        object body = OrganisationBodies.Company("RACE", legalName: TestPersonalData.Name("Race Held"), organisationNumber: TestPersonalData.OrganisationNumber("777777-7777"), vatNumber: null);
        (string conflictCode, string conflictNumber) = which == "company-code" ? ("RACE", TestPersonalData.OrganisationNumber("333333-3333")) : ("RACE-X", TestPersonalData.OrganisationNumber("7777 777 777"));

        (TaskCompletionSource paused, TaskCompletionSource release) = HoldCompanyCreate("RACE");
        Task<CommandReply> held = _host.PostAsync(OrganisationBodies.Companies, body, $"rr45-{which}-held", cancellationToken: Ct);
        await paused.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        await InsertConflictingCompanyAsync(conflictCode, conflictNumber);
        release.SetResult();
        CommandReply lost = await held;

        Assert.Equal(422, lost.Status);
        Assert.Equal(("R-MD-05", code), (lost.RuleId, lost.Code));
        Assert.Contains(_host.Logs.Lines, line => line.Message.Contains(index, StringComparison.Ordinal) && line.Message.Contains("23505", StringComparison.Ordinal) && line.Message.Contains("RR-45", StringComparison.Ordinal));
        Assert.Equal(1L, await _host.ScalarAsync(countSql, Ct));
        // Stored like any other rejection (R-API-03, R-API-01): the replay returns the same rejection.
        CommandReply replay = await _host.PostAsync(OrganisationBodies.Companies, body, $"rr45-{which}-held", cancellationToken: Ct);
        Assert.Equal((422, true, code), (replay.Status, replay.Replayed, replay.Code));
        // The held create's party and PARTY number rolled back with its transaction (D-64): the fixture's party and the test data's.
        Assert.Equal(2L, await _host.CountAsync("kernel.party", Ct));
        Assert.Equal(2L, await _host.ScalarAsync("SELECT next_number FROM kernel.number_series WHERE company_id IS NULL AND document_type = 'PARTY'", Ct));
        Assert.Equal(0L, _host.Retries);
    }

    private (TaskCompletionSource Paused, TaskCompletionSource Release) HoldCompanyCreate(string heldCode)
    {
        TaskCompletionSource paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int holds = 0;
        _host.OrganisationCreateSeam.AfterDuplicateChecks = async (entityType, entityCode, cancellationToken) =>
        {
            if (entityType == "Company" && entityCode.Value == heldCode && Interlocked.Exchange(ref holds, 1) == 0)
            {
                paused.TrySetResult();
                await release.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            }
        };
        return (paused, release);
    }

    /// <summary>The conflicting company and its own party, written as test data past the commands (and so past the lock).</summary>
    private async Task InsertConflictingCompanyAsync(string companyCode, string organisationNumber)
    {
        Guid party = Guid.NewGuid();
        Guid company = Guid.NewGuid();
        string name = TestPersonalData.Name("Race Conflict");
        string system = Themis.Kernel.Contracts.Security.WellKnownUsers.System.Value.ToString();
        await _host.ScalarAsync(
            "INSERT INTO kernel.party (id, party_number, party_type, name, organisation_number, country_code, status, is_sole_trader, created_at, created_by, updated_at, updated_by, version) " +
            "VALUES (@party, 'P-RACE01', 'Organisation', @name, @number, 'SE', 'Active', false, now(), @system::uuid, now(), @system::uuid, 1); " +
            "INSERT INTO kernel.company (id, code, party_id, legal_name, organisation_number, organisation_number_normalised, country_code, base_currency, time_zone, fiscal_year_start_month, chart_of_accounts_id, rounding_mode, tax_rounding_level, status, created_at, created_by, updated_at, updated_by, version) " +
            "VALUES (@company, @code, @party, @name, @number, @normalised, 'SE', 'EUR', 'Europe/Stockholm', 1, @chart, 'HalfAwayFromZero', 'Line', 'Active', now(), @system::uuid, now(), @system::uuid, 1)",
            Ct,
            ("party", party),
            ("company", company),
            ("code", companyCode),
            ("name", name),
            ("number", organisationNumber),
            ("normalised", DuplicateKeys.Normalise(organisationNumber)),
            ("chart", Milestone1OrganisationFixture.ChartOfAccountsId),
            ("system", system));
    }
}
