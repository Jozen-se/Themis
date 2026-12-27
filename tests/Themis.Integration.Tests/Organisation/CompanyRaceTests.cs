using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Organisation;

namespace Themis.Integration.Tests.Organisation;

/// <summary>
/// The company races of the duplicate check (milestone 2 step 8c, "Tests, Step 8c", and the items carried from the 8b review;
/// R-MD-01, R-MD-05, R-LED-08, D-64, P8-8, P8-10). A command is held at a seam (the organisation create seam after COMPANY.CREATE's
/// checks, the company update seam after COMPANY.UPDATE's company row, or a party seam) while the other runs, the test asserts
/// that the other waits (an ungranted lock), then checks the outcome. Every race asserts zero retries, so a deadlock the
/// dispatcher retried cannot pass as a slow success.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class CompanyRaceTests : IAsyncLifetime
{
    /// <summary>The class 0 key pair as pg_locks shows it: classid, objid, and objsubid 2 for a two-int key (as PartyRaceTests).</summary>
    private const string AdvisoryLockHeld =
        "SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND classid = 1414024531 AND objid = 1 AND objsubid = 2 AND granted";

    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;

    public CompanyRaceTests(PostgresFixture db)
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
        _host.CompanyUpdateSeam.AfterVersionedUpdate = null;
        _host.PartySeam.AfterAdvisoryLock = null;
        _host.PartySeam.AfterVersionedUpdate = null;
        await _host.DisposeAsync();
        await _db.TruncateAsync(CancellationToken.None);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R_MD_05_R_LED_08_P8_8_COMPANY_UPDATE_changing_its_organisation_number_to_N_against_COMPANY_CREATE_with_N_one_is_refused_under_R_MD_05_with_zero_retries(bool updateFirst)
    {
        string code = updateFirst ? "RUN1" : "RUN2";
        string target = TestPersonalData.OrganisationNumber(updateFirst ? "551000-0001" : "551000-0002");
        (Guid company, _) = await PartyBodies.CreateCompanyAsync(_host, code, updateFirst ? "551000-0011" : "551000-0012", Ct);
        string companyName = TestPersonalData.Name($"Company {code}");
        Hold hold = new();
        if (updateFirst)
        {
            // COMPANY.UPDATE holds class 0 and its company row.
            _host.CompanyUpdateSeam.AfterVersionedUpdate = (_, cancellationToken) => hold.EnterAsync(cancellationToken);
        }
        else
        {
            // COMPANY.CREATE holds class 0 after its checks.
            _host.OrganisationCreateSeam.AfterDuplicateChecks = (_, _, cancellationToken) => hold.EnterAsync(cancellationToken);
        }

        Task<CommandReply> Update() => _host.PostAsync(OrganisationBodies.CompanyUpdate(company), CompanyBodies.Update(companyName, target), $"run-{code}-update", ifMatch: "\"1\"", cancellationToken: Ct);
        Task<CommandReply> Create() => _host.PostAsync(OrganisationBodies.Companies, CompanyBodies.Create($"{code}N", TestPersonalData.Name($"New Company {code}"), target), $"run-{code}-create", cancellationToken: Ct);

        Task<CommandReply> held = updateFirst ? Update() : Create();
        await hold.Paused.WaitAsync(Wait, Ct);
        Task<CommandReply> waiting = updateFirst ? Create() : Update();
        await _host.WaitForLockWaiterAsync(Ct);
        Assert.False(waiting.IsCompleted);
        hold.Release();

        CommandReply won = await held;
        CommandReply lost = await waiting;
        Assert.True(won.Status == 200, won.Body);
        Assert.Equal((422, "R-MD-05", "organisation_number_duplicate"), (lost.Status, lost.RuleId, lost.Code));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.company WHERE organisation_number_normalised = @n", Ct, ("n", DuplicateKeys.Normalise(target))));
        Assert.Equal(0L, _host.Retries);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R_MD_01_R_LED_08_P8_8_PARTY_CREATE_against_COMPANY_CREATE_with_the_same_VAT_number_is_never_both_accepted(bool partyFirst)
    {
        string vat = TestPersonalData.VatNumber(partyFirst ? "SE551100000101" : "SE551100000201");
        Hold hold = new();
        if (partyFirst)
        {
            _host.PartySeam.AfterAdvisoryLock = (verb, _, cancellationToken) => verb == "CREATE" ? hold.EnterAsync(cancellationToken) : Task.CompletedTask;
        }
        else
        {
            _host.OrganisationCreateSeam.AfterDuplicateChecks = (_, _, cancellationToken) => hold.EnterAsync(cancellationToken);
        }

        Task<CommandReply> Party() => _host.PostAsync(PartyBodies.Parties, PartyBodies.Create(TestPersonalData.Name($"Vat Party {partyFirst}"), vatNumber: vat), $"vat-{partyFirst}-party", cancellationToken: Ct);
        Task<CommandReply> Company() => _host.PostAsync(OrganisationBodies.Companies, CompanyBodies.Create(partyFirst ? "VAT1" : "VAT2", TestPersonalData.Name($"Vat Company {partyFirst}"), TestPersonalData.OrganisationNumber(partyFirst ? "551100-0001" : "551100-0002"), vat), $"vat-{partyFirst}-company", cancellationToken: Ct);

        Task<CommandReply> held = partyFirst ? Party() : Company();
        await hold.Paused.WaitAsync(Wait, Ct);
        Task<CommandReply> waiting = partyFirst ? Company() : Party();
        await _host.WaitForLockWaiterAsync(Ct);
        Assert.False(waiting.IsCompleted);
        hold.Release();

        CommandReply won = await held;
        CommandReply lost = await waiting;
        Assert.True(won.Status == 200, won.Body);
        Assert.Equal((422, "R-MD-01", "duplicate_party"), (lost.Status, lost.RuleId, lost.Code));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.party WHERE vat_number = @vat", Ct, ("vat", vat)));
        Assert.Equal(0L, _host.Retries);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task D_64_P8_10_COMPANY_CREATE_with_partyId_against_PARTY_DEACTIVATE_either_the_link_answers_412_or_DEACTIVATE_answers_412_and_then_party_is_company_party(bool linkFirst)
    {
        (Guid party, string number, string code) = await LinkablePartyAsync(linkFirst ? "LDE1" : "LDE2", linkFirst ? "552000-0001" : "552000-0002");
        Hold hold = linkFirst ? HoldLink() : HoldPartyUpdate("DEACTIVATE");

        Task<CommandReply> Link() => _host.PostAsync(OrganisationBodies.Companies, CompanyBodies.Create(code, TestPersonalData.Name($"Linked {code}"), number, partyId: party, partyVersion: 1), $"lde-{code}-link", cancellationToken: Ct);
        Task<CommandReply> Deactivate() => PartyBodies.CommandAsync(_host, party, "deactivate", 1, $"lde-{code}-deactivate", Ct);

        CommandReply won;
        CommandReply lost;
        (won, lost) = await RaceAsync(hold, linkFirst ? Link : Deactivate, linkFirst ? Deactivate : Link);
        Assert.True(won.Status == 200, won.Body);
        Assert.Equal((412, "version_stale"), (lost.Status, lost.Code));

        if (linkFirst)
        {
            // DEACTIVATE on the version the link wrote is refused: the party is now a company's own party.
            CommandReply again = await PartyBodies.CommandAsync(_host, party, "deactivate", 2, $"lde-{code}-deactivate-again", Ct);
            Assert.Equal((422, "party_is_company_party"), (again.Status, again.Code));
            Assert.Equal("Active", await _host.ScalarAsync("SELECT status FROM kernel.party WHERE id = @id", Ct, ("id", party)));
        }
        else
        {
            // The link on the version DEACTIVATE wrote is refused: the party is not Active.
            CommandReply again = await _host.PostAsync(OrganisationBodies.Companies, CompanyBodies.Create(code, TestPersonalData.Name($"Linked {code}"), number, partyId: party, partyVersion: 2), $"lde-{code}-link-again", cancellationToken: Ct);
            Assert.Equal((422, "party_not_linkable"), (again.Status, again.Code));
            Assert.Equal(0L, await CompaniesOfAsync(party));
        }

        Assert.Equal(0L, _host.Retries);
    }

    [Fact]
    public async Task D_64_P8_10_two_COMPANY_CREATE_linking_the_same_party_one_answers_412()
    {
        (Guid party, string number, _) = await LinkablePartyAsync("LTW1", "552100-0001");
        Hold hold = HoldLink();

        Task<CommandReply> Link(string code) => _host.PostAsync(OrganisationBodies.Companies, CompanyBodies.Create(code, TestPersonalData.Name($"Linked {code}"), number, partyId: party, partyVersion: 1), $"ltw-{code}", cancellationToken: Ct);
        (CommandReply won, CommandReply lost) = await RaceAsync(hold, () => Link("LTW1"), () => Link("LTW2"));

        Assert.True(won.Status == 200, won.Body);
        Assert.Equal((412, "version_stale"), (lost.Status, lost.Code));
        Assert.Equal(1L, await CompaniesOfAsync(party));
        Assert.Equal(0L, _host.Retries);
    }

    /// <summary>Carried from the 8b review, item (a): the own-party guard of PARTY.BLOCK reads the company link without a lock and is safe only through the link's versioned party update.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task D_64_P8_10_P8_11_COMPANY_CREATE_with_partyId_against_PARTY_BLOCK_the_party_is_never_both_a_companys_party_and_Blocked(bool linkFirst)
    {
        (Guid party, string number, string code) = await LinkablePartyAsync(linkFirst ? "LBL1" : "LBL2", linkFirst ? "552200-0001" : "552200-0002");
        Hold hold = linkFirst ? HoldLink() : HoldPartyUpdate("BLOCK");

        Task<CommandReply> Link() => _host.PostAsync(OrganisationBodies.Companies, CompanyBodies.Create(code, TestPersonalData.Name($"Linked {code}"), number, partyId: party, partyVersion: 1), $"lbl-{code}-link", cancellationToken: Ct);
        Task<CommandReply> Block() => PartyBodies.CommandAsync(_host, party, "block", 1, $"lbl-{code}-block", Ct);

        (CommandReply won, CommandReply lost) = await RaceAsync(hold, linkFirst ? Link : Block, linkFirst ? Block : Link);
        Assert.True(won.Status == 200, won.Body);
        Assert.Equal((412, "version_stale"), (lost.Status, lost.Code));

        string status = (string)(await _host.ScalarAsync("SELECT status FROM kernel.party WHERE id = @id", Ct, ("id", party)))!;
        long companies = await CompaniesOfAsync(party);
        Assert.Equal(linkFirst ? ("Active", 1L) : ("Blocked", 0L), (status, companies));
        Assert.False(status == "Blocked" && companies > 0, "The party is both a company's own party and Blocked.");
        Assert.Equal(0L, _host.Retries);
    }

    /// <summary>Carried from the 8b review, item (a): a key-changing PARTY.UPDATE crossing the link never leaves the company's party with a name the company command did not write.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task D_64_P8_10_P8_11_COMPANY_CREATE_with_partyId_against_a_PARTY_UPDATE_of_its_name_the_party_never_carries_a_name_the_company_command_did_not_write(bool linkFirst)
    {
        (Guid party, string number, string code) = await LinkablePartyAsync(linkFirst ? "LUP1" : "LUP2", linkFirst ? "552300-0001" : "552300-0002");
        string companyName = TestPersonalData.Name($"Linked {code}");
        string partyName = TestPersonalData.Name($"Renamed Party {code}");
        Hold hold = linkFirst ? HoldLink() : HoldPartyUpdate("UPDATE");

        Task<CommandReply> Link() => _host.PostAsync(OrganisationBodies.Companies, CompanyBodies.Create(code, companyName, number, partyId: party, partyVersion: 1), $"lup-{code}-link", cancellationToken: Ct);
        Task<CommandReply> Rename() => _host.PostAsync(PartyBodies.Path(party, "update"), PartyBodies.Update(partyName, number), $"lup-{code}-rename", ifMatch: "\"1\"", cancellationToken: Ct);

        (CommandReply won, CommandReply lost) = await RaceAsync(hold, linkFirst ? Link : Rename, linkFirst ? Rename : Link);
        Assert.True(won.Status == 200, won.Body);
        Assert.Equal((412, "version_stale"), (lost.Status, lost.Code));

        string name = (string)(await _host.ScalarAsync("SELECT name FROM kernel.party WHERE id = @id", Ct, ("id", party)))!;
        long companies = await CompaniesOfAsync(party);
        Assert.Equal(linkFirst ? (companyName, 1L) : (partyName, 0L), (name, companies));
        if (companies > 0)
        {
            Assert.Equal(companyName, await _host.ScalarAsync("SELECT legal_name FROM kernel.company WHERE party_id = @id", Ct, ("id", party)));
        }

        Assert.Equal(0L, _host.Retries);
    }

    [Fact]
    public async Task R_LED_08_P8_8_at_the_seam_both_COMPANY_CREATE_forms_and_a_key_changing_COMPANY_UPDATE_hold_the_advisory_lock_and_a_COMPANY_UPDATE_of_the_time_zone_does_not()
    {
        (Guid linkable, string linkNumber, _) = await LinkablePartyAsync("LCK2", "552400-0002");
        List<(string Point, string Code, long Held)> seen = [];
        _host.OrganisationCreateSeam.AfterDuplicateChecks = async (_, code, cancellationToken) => seen.Add(("create", code.Value!, (long)(await _host.ScalarAsync(AdvisoryLockHeld, cancellationToken))!));
        _host.CompanyUpdateSeam.AfterVersionedUpdate = async (_, cancellationToken) => seen.Add(("update", string.Empty, (long)(await _host.ScalarAsync(AdvisoryLockHeld, cancellationToken))!));

        string name = TestPersonalData.Name("Lock Company One");
        string number = TestPersonalData.OrganisationNumber("552400-0001");
        CommandReply created = await _host.PostAsync(OrganisationBodies.Companies, CompanyBodies.Create("LCK1", name, number), "lck-create", cancellationToken: Ct);
        Assert.True(created.Status == 200, created.Body);
        Guid company = created.Json!["id"]!.GetValue<Guid>();
        await OrganisationTestUsers.GrantFixtureAdministratorAsync(_host, company, Ct);
        CommandReply linked = await _host.PostAsync(OrganisationBodies.Companies, CompanyBodies.Create("LCK2", TestPersonalData.Name("Lock Company Two"), linkNumber, partyId: linkable, partyVersion: 1), "lck-link", cancellationToken: Ct);
        Assert.True(linked.Status == 200, linked.Body);
        CommandReply renamed = await _host.PostAsync(OrganisationBodies.CompanyUpdate(company), CompanyBodies.Update(TestPersonalData.Name("Lock Company One Renamed"), number), "lck-rename", ifMatch: "\"1\"", cancellationToken: Ct);
        Assert.True(renamed.Status == 200, renamed.Body);
        CommandReply timeZone = await _host.PostAsync(OrganisationBodies.CompanyUpdate(company), CompanyBodies.Update(TestPersonalData.Name("Lock Company One Renamed"), number, timeZone: "Europe/Helsinki"), "lck-tz", ifMatch: "\"2\"", cancellationToken: Ct);
        Assert.True(timeZone.Status == 200, timeZone.Body);

        Assert.Equal([("create", "LCK1", 1L), ("create", "LCK2", 1L), ("update", string.Empty, 1L), ("update", string.Empty, 0L)], seen);
        // Released with the transaction.
        Assert.Equal(0L, await _host.ScalarAsync(AdvisoryLockHeld, Ct));
    }

    [Fact]
    public async Task H1_4_R_MD_05_D_64_D_80_a_link_to_a_party_that_became_another_companys_own_after_the_checks_is_refused_by_the_index_with_party_already_company_party()
    {
        (Guid party, string number, string code) = await LinkablePartyAsync("UXP1", "552500-0001");
        string other = TestPersonalData.OrganisationNumber("552500-0002");
        // No two commands get here, since the link holds its party's version; the other company is test data, with a code and a number of its own.
        _host.OrganisationCreateSeam.AfterDuplicateChecks = async (_, _, cancellationToken) => await _host.ScalarAsync(
            "INSERT INTO kernel.company (id, code, party_id, legal_name, organisation_number, organisation_number_normalised, country_code, base_currency, time_zone, fiscal_year_start_month, chart_of_accounts_id, rounding_mode, tax_rounding_level, status, created_at, created_by, updated_at, updated_by) " +
            $"SELECT gen_random_uuid(), 'UXP2', @party, @name, @number, '{DuplicateKeys.Normalise(other)}', country_code, base_currency, time_zone, fiscal_year_start_month, chart_of_accounts_id, rounding_mode, tax_rounding_level, status, created_at, created_by, updated_at, updated_by FROM kernel.company WHERE id = '{Milestone1OrganisationFixture.CompanyId}'",
            cancellationToken, ("party", party), ("name", TestPersonalData.Name("Company of the party")), ("number", other));

        CommandReply reply = await _host.PostAsync(OrganisationBodies.Companies, CompanyBodies.Create(code, TestPersonalData.Name("Linked too late"), number, partyId: party, partyVersion: 1), "uxp-link", cancellationToken: Ct);

        Assert.Equal((422, "R-MD-05", "party_already_company_party"), (reply.Status, reply.RuleId, reply.Code));
        Assert.Equal((1L, 0L), (await CompaniesOfAsync(party), await _host.ScalarAsync("SELECT count(*) FROM kernel.company WHERE code = @code", Ct, ("code", code))));
    }

    // ---- helpers ----------------------------------------------------------------------------------------------------

    /// <summary>An Organisation party that a COMPANY.CREATE with the returned code and organisation number may link.</summary>
    private async Task<(Guid Party, string Number, string Code)> LinkablePartyAsync(string code, string organisationNumber)
    {
        string number = TestPersonalData.OrganisationNumber(organisationNumber);
        (Guid party, _) = await PartyBodies.CreateAsync(_host, $"linkable-{code}", PartyBodies.Create(TestPersonalData.Name($"Linkable {code}"), number), Ct);
        return (party, number, code);
    }

    private async Task<long> CompaniesOfAsync(Guid party) => (long)(await _host.ScalarAsync("SELECT count(*) FROM kernel.company WHERE party_id = @id", Ct, ("id", party)))!;

    /// <summary>Holds the first COMPANY.CREATE at the organisation create seam: after its class 0 lock and, for a link, its party's versioned update.</summary>
    private Hold HoldLink()
    {
        Hold hold = new();
        _host.OrganisationCreateSeam.AfterDuplicateChecks = (_, _, cancellationToken) => hold.EnterAsync(cancellationToken);
        return hold;
    }

    /// <summary>Holds the first party command of the verb after its party's versioned update (class 1).</summary>
    private Hold HoldPartyUpdate(string verb)
    {
        Hold hold = new();
        _host.PartySeam.AfterVersionedUpdate = (seen, _, cancellationToken) => seen == verb ? hold.EnterAsync(cancellationToken) : Task.CompletedTask;
        return hold;
    }

    /// <summary>Starts the held command, waits until it is held, starts the other, asserts it waits for a lock, releases, and returns both replies.</summary>
    private async Task<(CommandReply Held, CommandReply Waiting)> RaceAsync(Hold hold, Func<Task<CommandReply>> first, Func<Task<CommandReply>> second)
    {
        Task<CommandReply> held = first();
        await hold.Paused.WaitAsync(Wait, Ct);
        Task<CommandReply> waiting = second();
        await _host.WaitForLockWaiterAsync(Ct);
        Assert.False(waiting.IsCompleted);
        hold.Release();
        return (await held, await waiting);
    }

    /// <summary>Holds the first command that reaches the seam until released; later ones pass (as PartyRaceTests).</summary>
    private sealed class Hold
    {
        private readonly TaskCompletionSource _paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _holds;

        public Task Paused => _paused.Task;

        public void Release() => _release.TrySetResult();

        public async Task EnterAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.Exchange(ref _holds, 1) == 0)
            {
                _paused.TrySetResult();
                await _release.Task.WaitAsync(Wait, cancellationToken);
            }
        }
    }
}
