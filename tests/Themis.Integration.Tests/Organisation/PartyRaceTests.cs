using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Organisation;

namespace Themis.Integration.Tests.Organisation;

/// <summary>
/// The party races (milestone 2 step 8b, "Tests, Step 8b", races; R-MD-01, R-LED-08, P8-8, P8-11). The party seam holds a
/// command after the duplicate check lock (Lock order class 0) or after the party's versioned update, and the company update
/// seam holds COMPANY.UPDATE after its company row, while the other command runs (docs/development/test-seams.md). Every race
/// asserts zero retries, so a deadlock the dispatcher retried cannot pass as a slow success.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class PartyRaceTests : IAsyncLifetime
{
    /// <summary>The class 0 key pair as pg_locks shows it: classid, objid, and objsubid 2 for a two-int key.</summary>
    private const string AdvisoryLockHeld =
        "SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND classid = 1414024531 AND objid = 1 AND objsubid = 2 AND granted";

    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;

    public PartyRaceTests(PostgresFixture db)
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
        _host.PartySeam.AfterAdvisoryLock = null;
        _host.PartySeam.AfterVersionedUpdate = null;
        _host.CompanyUpdateSeam.AfterVersionedUpdate = null;
        await _host.DisposeAsync();
        // As PartyCommandTests: the class wipes after itself, so OrganisationFixtureTests never meets its parties; the wipe runs the leak guard.
        await _db.TruncateAsync(CancellationToken.None);
    }

    [Fact]
    public async Task R_MD_01_R_LED_08_P8_8_two_PARTY_CREATE_with_the_same_organisation_number_the_second_waits_for_the_lock_and_is_refused()
    {
        Hold hold = HoldAfterLock("CREATE");

        Task<CommandReply> first = _host.PostAsync(PartyBodies.Parties, PartyBodies.Create(TestPersonalData.Name("Race One"), TestPersonalData.OrganisationNumber("660000-0001")), "race-cc-1", cancellationToken: Ct);
        await hold.Paused.WaitAsync(Wait, Ct);
        Task<CommandReply> second = _host.PostAsync(PartyBodies.Parties, PartyBodies.Create(TestPersonalData.Name("Race Two"), TestPersonalData.OrganisationNumber("6600000001")), "race-cc-2", cancellationToken: Ct);
        await _host.WaitForLockWaiterAsync(Ct);
        Assert.False(second.IsCompleted);
        hold.Release();

        CommandReply won = await first;
        CommandReply lost = await second;
        Assert.True(won.Status == 200, won.Body);
        Assert.Equal((422, "R-MD-01", "duplicate_party"), (lost.Status, lost.RuleId, lost.Code));
        Assert.Equal($"{won.Json!["partyNumber"]!.GetValue<string>()}:{won.Json["id"]!.GetValue<Guid>()}", PartyBodies.Matches(lost));
        Assert.Equal(0L, _host.Retries);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R_MD_01_R_LED_08_P8_8_PARTY_CREATE_against_a_PARTY_UPDATE_renaming_another_party_to_the_same_name_is_never_both_accepted(bool createFirst)
    {
        string name = TestPersonalData.Name("Contested Name");
        (Guid other, _) = await PartyBodies.CreateAsync(_host, $"race-cu-{createFirst}-other", PartyBodies.Create(TestPersonalData.Name("Original Name")), Ct);
        Hold hold = HoldAfterLock(createFirst ? "CREATE" : "UPDATE");

        Task<CommandReply> Create() => _host.PostAsync(PartyBodies.Parties, PartyBodies.Create(name), $"race-cu-{createFirst}-create", cancellationToken: Ct);
        Task<CommandReply> Rename() => _host.PostAsync(PartyBodies.Path(other, "update"), PartyBodies.Update(name), $"race-cu-{createFirst}-update", ifMatch: "\"1\"", cancellationToken: Ct);

        Task<CommandReply> held = createFirst ? Create() : Rename();
        await hold.Paused.WaitAsync(Wait, Ct);
        Task<CommandReply> waiting = createFirst ? Rename() : Create();
        await _host.WaitForLockWaiterAsync(Ct);
        Assert.False(waiting.IsCompleted);
        hold.Release();

        CommandReply won = await held;
        CommandReply lost = await waiting;
        Assert.True(won.Status == 200, won.Body);
        Assert.Equal((422, "duplicate_party"), (lost.Status, lost.Code));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.party WHERE name = @name", Ct, ("name", name)));
        Assert.Equal(0L, _host.Retries);
    }

    [Fact]
    public async Task R_LED_08_P8_8_at_the_seam_PARTY_CREATE_and_a_key_changing_PARTY_UPDATE_hold_the_advisory_lock_and_a_PARTY_UPDATE_of_language_does_not()
    {
        List<(string Point, string Verb, long Held)> seen = [];
        _host.PartySeam.AfterAdvisoryLock = async (verb, _, cancellationToken) => seen.Add(("lock", verb, (long)(await _host.ScalarAsync(AdvisoryLockHeld, cancellationToken))!));
        _host.PartySeam.AfterVersionedUpdate = async (verb, _, cancellationToken) => seen.Add(("update", verb, (long)(await _host.ScalarAsync(AdvisoryLockHeld, cancellationToken))!));

        (Guid party, _) = await PartyBodies.CreateAsync(_host, "guard-create", PartyBodies.Create(TestPersonalData.Name("Guarded Party")), Ct);
        Assert.Equal(200, (await _host.PostAsync(PartyBodies.Path(party, "update"), PartyBodies.Update(TestPersonalData.Name("Guarded Party Renamed")), "guard-rename", ifMatch: "\"1\"", cancellationToken: Ct)).Status);
        Assert.Equal(200, (await _host.PostAsync(PartyBodies.Path(party, "update"), PartyBodies.Update(TestPersonalData.Name("Guarded Party Renamed"), language: "nl"), "guard-language", ifMatch: "\"2\"", cancellationToken: Ct)).Status);

        Assert.Equal(
            [("lock", "CREATE", 1L), ("lock", "UPDATE", 1L), ("update", "UPDATE", 1L), ("update", "UPDATE", 0L)],
            seen);
        // Released with the transaction.
        Assert.Equal(0L, await _host.ScalarAsync(AdvisoryLockHeld, Ct));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task D_64_P8_11_COMPANY_UPDATE_of_the_legal_name_against_PARTY_UPDATE_of_language_on_its_party_both_succeed_and_neither_change_is_lost(bool companyFirst)
    {
        (Guid company, Guid party) = await PartyBodies.CreateCompanyAsync(_host, companyFirst ? "RCU1" : "RCU2", companyFirst ? "770000-0001" : "770000-0002", Ct);
        string number = TestPersonalData.OrganisationNumber(companyFirst ? "770000-0001" : "770000-0002");
        string oldName = TestPersonalData.Name($"Company {(companyFirst ? "RCU1" : "RCU2")}");
        string newName = TestPersonalData.Name("Renamed Company");
        TaskCompletionSource paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task HoldAsync(CancellationToken cancellationToken)
        {
            paused.TrySetResult();
            await release.Task.WaitAsync(Wait, cancellationToken);
        }

        if (companyFirst)
        {
            // COMPANY.UPDATE holds its company row; the party row is not yet touched.
            _host.CompanyUpdateSeam.AfterVersionedUpdate = (_, cancellationToken) => HoldAsync(cancellationToken);
        }
        else
        {
            // PARTY.UPDATE holds the party row; COMPANY.UPDATE's party write waits for it.
            _host.PartySeam.AfterVersionedUpdate = (_, _, cancellationToken) => HoldAsync(cancellationToken);
        }

        Task<CommandReply> CompanyUpdate() => _host.PostAsync(
            OrganisationBodies.CompanyUpdate(company),
            new { legalName = newName, organisationNumber = number, vatNumber = (string?)null, countryCode = "SE", baseCurrency = "EUR", timeZone = "Europe/Stockholm", fiscalYearStartMonth = 1, chartOfAccountsId = Milestone1OrganisationFixture.ChartOfAccountsId, roundingMode = "HalfAwayFromZero", taxRoundingLevel = "Line" },
            $"race-co-{companyFirst}-company",
            ifMatch: "\"1\"",
            cancellationToken: Ct);
        Task<CommandReply> PartyUpdate() => _host.PostAsync(PartyBodies.Path(party, "update"), PartyBodies.Update(oldName, number, language: "da"), $"race-co-{companyFirst}-party", ifMatch: "\"1\"", cancellationToken: Ct);

        Task<CommandReply> held = companyFirst ? CompanyUpdate() : PartyUpdate();
        await paused.Task.WaitAsync(Wait, Ct);
        _host.CompanyUpdateSeam.AfterVersionedUpdate = null;
        _host.PartySeam.AfterVersionedUpdate = null;
        Task<CommandReply> other = companyFirst ? PartyUpdate() : CompanyUpdate();
        if (companyFirst)
        {
            // PARTY.UPDATE of the language touches no company row, so it commits while COMPANY.UPDATE holds its company row.
            CommandReply early = await other;
            Assert.True(early.Status == 200, early.Body);
        }
        else
        {
            await _host.WaitForLockWaiterAsync(Ct);
            Assert.False(other.IsCompleted);
        }

        release.SetResult();
        CommandReply first = await held;
        CommandReply second = await other;

        Assert.True(first.Status == 200, first.Body);
        Assert.True(second.Status == 200, second.Body);
        // Neither change is lost: the party has the company's new name and the language; two updates raised its version twice.
        Assert.Equal((newName, "da", 3L), (
            (string)(await _host.ScalarAsync("SELECT name FROM kernel.party WHERE id = @id", Ct, ("id", party)))!,
            (string)(await _host.ScalarAsync("SELECT language FROM kernel.party WHERE id = @id", Ct, ("id", party)))!,
            (long)(await _host.ScalarAsync("SELECT version FROM kernel.party WHERE id = @id", Ct, ("id", party)))!));
        // P8-11: each PARTY_UPDATED carries the version its update wrote.
        Assert.Equal("2,3", await _host.ScalarAsync("SELECT string_agg(payload->>'version', ',' ORDER BY (payload->>'version')::bigint) FROM kernel.outbox_event WHERE event_type = 'PARTY_UPDATED' AND aggregate_id = @id", Ct, ("id", party)));
        Assert.Equal(0L, _host.Retries);
    }

    [Fact]
    public async Task R_MD_03_D_66_ANONYMISE_against_REACTIVATE_on_the_same_version_exactly_one_wins_and_an_anonymised_party_keeps_no_value()
    {
        foreach (bool anonymiseFirst in new[] { true, false })
        {
            (Guid party, _) = await PartyBodies.CreateAsync(_host, $"race-ar-{anonymiseFirst}-create", PartyBodies.Create(TestPersonalData.Name($"Race Person {anonymiseFirst}"), TestPersonalData.OrganisationNumber(anonymiseFirst ? "880000-0001" : "880000-0002"), partyType: "Person"), Ct);
            Assert.Equal(200, (await PartyBodies.CommandAsync(_host, party, "deactivate", 1, $"race-ar-{anonymiseFirst}-deactivate", Ct)).Status);
            Hold hold = HoldAfterUpdate(anonymiseFirst ? "ANONYMISE" : "REACTIVATE");

            Task<CommandReply> held = PartyBodies.CommandAsync(_host, party, anonymiseFirst ? "anonymise" : "reactivate", 2, $"race-ar-{anonymiseFirst}-held", Ct);
            await hold.Paused.WaitAsync(Wait, Ct);
            Task<CommandReply> waiting = PartyBodies.CommandAsync(_host, party, anonymiseFirst ? "reactivate" : "anonymise", 2, $"race-ar-{anonymiseFirst}-waiting", Ct);
            await _host.WaitForLockWaiterAsync(Ct);
            hold.Release();

            CommandReply won = await held;
            CommandReply lost = await waiting;
            Assert.True(won.Status == 200, won.Body);
            Assert.Equal((412, "version_stale"), (lost.Status, lost.Code));
            Assert.Equal(anonymiseFirst ? ("Inactive", true) : ("Active", false), (
                (string)(await _host.ScalarAsync("SELECT status FROM kernel.party WHERE id = @id", Ct, ("id", party)))!,
                await _host.ScalarAsync("SELECT anonymised_at FROM kernel.party WHERE id = @id", Ct, ("id", party)) is not null));
            Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.personal_data_value v JOIN kernel.party p ON p.id = v.entity_id WHERE v.entity_type = 'Party' AND p.anonymised_at IS NOT NULL AND (v.value IS NOT NULL OR v.erased_at IS NULL)", Ct));
            _host.PartySeam.AfterVersionedUpdate = null;
        }

        Assert.Equal(0L, _host.Retries);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task R_LED_08_P8_8_P8_11_no_deadlock_with_zero_retries_for_a_key_changing_PARTY_UPDATE_a_PARTY_CREATE_and_a_COMPANY_UPDATE_together(bool onCompanyParty)
    {
        string code = onCompanyParty ? "DLK2" : "DLK1";
        (Guid company, Guid companyParty) = await PartyBodies.CreateCompanyAsync(_host, code, onCompanyParty ? "990000-0002" : "990000-0001", Ct);
        string companyNumber = TestPersonalData.OrganisationNumber(onCompanyParty ? "990000-0002" : "990000-0001");
        (Guid plain, _) = await PartyBodies.CreateAsync(_host, $"dlk-{code}-plain", PartyBodies.Create(TestPersonalData.Name($"Plain {code}")), Ct);
        Guid updated = onCompanyParty ? companyParty : plain;
        Hold hold = HoldAfterUpdate("UPDATE");

        // PARTY.UPDATE holds class 0 and the party row; on the company's party it is then refused (D-64), on a plain party it succeeds.
        Task<CommandReply> partyUpdate = _host.PostAsync(PartyBodies.Path(updated, "update"), PartyBodies.Update(TestPersonalData.Name($"Key Change {code}"), onCompanyParty ? companyNumber : null), $"dlk-{code}-update", ifMatch: "\"1\"", cancellationToken: Ct);
        await hold.Paused.WaitAsync(Wait, Ct);
        Task<CommandReply> create = _host.PostAsync(PartyBodies.Parties, PartyBodies.Create(TestPersonalData.Name($"New {code}")), $"dlk-{code}-create", cancellationToken: Ct);
        Task<CommandReply> companyUpdate = _host.PostAsync(
            OrganisationBodies.CompanyUpdate(company),
            new { legalName = TestPersonalData.Name($"Company {code} Renamed"), organisationNumber = companyNumber, vatNumber = (string?)null, countryCode = "SE", baseCurrency = "EUR", timeZone = "Europe/Stockholm", fiscalYearStartMonth = 1, chartOfAccountsId = Milestone1OrganisationFixture.ChartOfAccountsId, roundingMode = "HalfAwayFromZero", taxRoundingLevel = "Line" },
            $"dlk-{code}-company",
            ifMatch: "\"1\"",
            cancellationToken: Ct);
        await _host.WaitForLockWaiterAsync(Ct);
        hold.Release();

        CommandReply updateReply = await partyUpdate;
        CommandReply createReply = await create;
        CommandReply companyReply = await companyUpdate;

        if (onCompanyParty)
        {
            Assert.Equal((422, "party_field_owned_by_company"), (updateReply.Status, updateReply.Code));
        }
        else
        {
            Assert.True(updateReply.Status == 200, updateReply.Body);
        }

        Assert.True(createReply.Status == 200, createReply.Body);
        Assert.True(companyReply.Status == 200, companyReply.Body);
        Assert.Equal(0L, _host.Retries);
    }

    // ---- helpers ----------------------------------------------------------------------------------------------------

    private Hold HoldAfterLock(string verb)
    {
        Hold hold = new();
        _host.PartySeam.AfterAdvisoryLock = (seen, _, cancellationToken) => seen == verb ? hold.EnterAsync(cancellationToken) : Task.CompletedTask;
        return hold;
    }

    private Hold HoldAfterUpdate(string verb)
    {
        Hold hold = new();
        _host.PartySeam.AfterVersionedUpdate = (seen, _, cancellationToken) => seen == verb ? hold.EnterAsync(cancellationToken) : Task.CompletedTask;
        return hold;
    }

    /// <summary>Holds the first command that reaches the seam until released; later ones pass.</summary>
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
