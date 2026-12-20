using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Organisation;

namespace Themis.Integration.Tests.Organisation;

/// <summary>
/// The company side of the duplicate check (milestone 2 step 8c, "Tests, Step 8c"; D-64, D-73, P8-9, P8-10, P8-14, P8-15):
/// COMPANY.CREATE runs the R-MD-05 checks before the R-MD-01 check, COMPANY.UPDATE checks the party keys it changes, and
/// COMPANY.CREATE with partyId and partyVersion links an existing party. Every name, number and reason carries the D-66
/// sentinel, so the leak guard of <see cref="PostgresFixture.TruncateAsync"/> covers the new paths; the class wipes after itself.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class CompanyDuplicateCheckTests : IAsyncLifetime
{
    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;

    public CompanyDuplicateCheckTests(PostgresFixture db)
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
        await _host.DisposeAsync();
        await _db.TruncateAsync(CancellationToken.None);
    }

    [Fact]
    public async Task R_MD_05_before_R_MD_01_a_second_company_with_the_same_organisation_number_answers_organisation_number_duplicate_and_one_with_another_number_and_the_same_name_answers_duplicate_party()
    {
        string name = TestPersonalData.Name("Order Bolts AB");
        CommandReply first = await _host.PostAsync(OrganisationBodies.Companies, CompanyBodies.Create("ORD1", name, TestPersonalData.OrganisationNumber("556200-0001")), "order-1", cancellationToken: Ct);
        Assert.True(first.Status == 200, first.Body);
        Guid firstParty = first.Json!["partyId"]!.GetValue<Guid>();

        // Same organisation number and the same name: R-MD-05 answers first, and it has no override.
        CommandReply sameNumber = await _host.PostAsync(OrganisationBodies.Companies, CompanyBodies.Create("ORD2", name, TestPersonalData.OrganisationNumber("5562000001")), "order-2", cancellationToken: Ct);
        Assert.Equal((422, "R-MD-05", "organisation_number_duplicate"), (sameNumber.Status, sameNumber.RuleId, sameNumber.Code));

        // Another number, the same name: R-MD-01 names the matching party by number and id.
        CommandReply sameName = await _host.PostAsync(OrganisationBodies.Companies, CompanyBodies.Create("ORD3", name, TestPersonalData.OrganisationNumber("556200-0003")), "order-3", cancellationToken: Ct);
        Assert.Equal((422, "R-MD-01", "duplicate_party"), (sameName.Status, sameName.RuleId, sameName.Code));
        Assert.Equal($"{await PartyNumberAsync(firstParty)}:{firstParty}", PartyBodies.Matches(sameName));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.company WHERE code LIKE 'ORD%'", Ct));
    }

    [Fact]
    public async Task R_MD_01_R_SEC_01_P8_15_COMPANY_CREATE_into_a_duplicate_needs_the_override_permission_and_records_the_override_on_the_Party_entry()
    {
        string name = TestPersonalData.Name("Override Bolts AB");
        string reason = TestPersonalData.Name("Same name, other firm");
        (Guid existing, string existingNumber) = await PartyBodies.CreateAsync(_host, "ovr-existing", PartyBodies.Create(name), Ct);

        CommandReply withoutPermission = await _host.PostAsync(OrganisationBodies.Companies, CompanyBodies.Create("OVR1", name, TestPersonalData.OrganisationNumber("556300-0001"), overrideDuplicate: true, overrideReason: reason), "ovr-forbidden", cancellationToken: Ct);
        Assert.Equal((403, "override_not_permitted"), (withoutPermission.Status, withoutPermission.Code));

        CommandReply reasonOnly = await _host.PostAsync(OrganisationBodies.Companies, CompanyBodies.Create("OVR1", name, TestPersonalData.OrganisationNumber("556300-0001"), overrideReason: reason), "ovr-reason-only", cancellationToken: Ct);
        Assert.Equal((400, "override_reason_without_override"), (reasonOnly.Status, reasonOnly.Code));

        await using PartyOverriders overriders = await PartyOverriders.GrantAsync(_db, Ct);
        CommandReply overridden = await _host.PostAsync(OrganisationBodies.Companies, CompanyBodies.Create("OVR1", name, TestPersonalData.OrganisationNumber("556300-0001"), overrideDuplicate: true, overrideReason: reason), "ovr-ok", cancellationToken: Ct);
        Assert.True(overridden.Status == 200, overridden.Body);
        Guid party = overridden.Json!["partyId"]!.GetValue<Guid>();
        Assert.NotEqual(existing, party);
        Assert.Equal(existingNumber, await _host.ScalarAsync("SELECT changes->'duplicateOverride'->>'after' FROM kernel.audit_event WHERE entity_id = @id AND command_name = 'COMPANY.CREATE'", Ct, ("id", party)));
        // D-66, P8-15: the reason is classified on company commands too, so the entry holds a reference.
        Assert.Equal(reason, await PartyBodies.ReferencedAsync(_host, "COMPANY.CREATE", party, "duplicateOverrideReason", "after", Ct));
    }

    [Fact]
    public async Task R_MD_01_P8_9_P8_14_COMPANY_UPDATE_renaming_into_a_duplicate_is_refused_and_passes_with_an_override_checked_at_installation_scope()
    {
        string taken = TestPersonalData.Name("Taken Name AB");
        string reason = TestPersonalData.Name("Renamed after merger");
        (_, string takenNumber) = await PartyBodies.CreateAsync(_host, "upd-taken", PartyBodies.Create(taken), Ct);
        string number = TestPersonalData.OrganisationNumber("556400-0001");
        (Guid company, Guid party) = await PartyBodies.CreateCompanyAsync(_host, "UPD1", "556400-0001", Ct);

        CommandReply refused = await _host.PostAsync(OrganisationBodies.CompanyUpdate(company), CompanyBodies.Update(taken, number), "upd-refused", ifMatch: "\"1\"", cancellationToken: Ct);
        Assert.Equal((422, "R-MD-01", "duplicate_party"), (refused.Status, refused.RuleId, refused.Code));
        Assert.StartsWith($"{takenNumber}:", PartyBodies.Matches(refused), StringComparison.Ordinal);

        CommandReply forbidden = await _host.PostAsync(OrganisationBodies.CompanyUpdate(company), CompanyBodies.Update(taken, number, overrideDuplicate: true, overrideReason: reason), "upd-forbidden", ifMatch: "\"1\"", cancellationToken: Ct);
        Assert.Equal((403, "override_not_permitted"), (forbidden.Status, forbidden.Code));

        // The override holder's assignment is in SE01 only, and COMPANY.UPDATE is scoped to UPD1: the permission is checked at
        // installation scope (D-70, P8-14).
        await using PartyOverriders overriders = await PartyOverriders.GrantAsync(_db, Ct);
        CommandReply overridden = await _host.PostAsync(OrganisationBodies.CompanyUpdate(company), CompanyBodies.Update(taken, number, overrideDuplicate: true, overrideReason: reason), "upd-ok", ifMatch: "\"1\"", cancellationToken: Ct);
        Assert.True(overridden.Status == 200, overridden.Body);
        Assert.Equal(taken, await _host.ScalarAsync("SELECT name FROM kernel.party WHERE id = @id", Ct, ("id", party)));
        Assert.Equal(takenNumber, await _host.ScalarAsync("SELECT changes->'duplicateOverride'->>'after' FROM kernel.audit_event WHERE entity_id = @id AND command_name = 'COMPANY.UPDATE'", Ct, ("id", party)));
        Assert.Equal(reason, await PartyBodies.ReferencedAsync(_host, "COMPANY.UPDATE", party, "duplicateOverrideReason", "after", Ct));

        // Only changed keys are checked (P8-9): a later change of the VAT number alone needs no override, though the name still matches.
        CommandReply vat = await _host.PostAsync(OrganisationBodies.CompanyUpdate(company), CompanyBodies.Update(taken, number, vatNumber: TestPersonalData.VatNumber("SE556400000101")), "upd-vat", ifMatch: "\"2\"", cancellationToken: Ct);
        Assert.True(vat.Status == 200, vat.Body);
        // And an update without a key change runs no check at all.
        CommandReply timeZone = await _host.PostAsync(OrganisationBodies.CompanyUpdate(company), CompanyBodies.Update(taken, number, vatNumber: TestPersonalData.VatNumber("SE556400000101"), timeZone: "Europe/Helsinki"), "upd-tz", ifMatch: "\"3\"", cancellationToken: Ct);
        Assert.True(timeZone.Status == 200, timeZone.Body);
    }

    [Fact]
    public async Task D_64_P8_10_a_link_takes_no_party_number_sets_the_partys_name_and_VAT_number_raises_its_version_and_writes_PARTY_UPDATED_with_before_references()
    {
        string oldName = TestPersonalData.Name("Linked Old Name AB");
        string oldVat = TestPersonalData.VatNumber("SE556500000101");
        (Guid party, string partyNumber) = await PartyBodies.CreateAsync(_host, "link-party", PartyBodies.Create(oldName, TestPersonalData.OrganisationNumber("556500-0001"), oldVat), Ct);
        long seriesBefore = (long)(await _host.ScalarAsync(PartySeries, Ct))!;

        string newName = TestPersonalData.Name("Linked New Name AB");
        string newVat = TestPersonalData.VatNumber("SE556500000199");
        // The organisation number is written as the command writes it; it normalises like the party's.
        string written = TestPersonalData.OrganisationNumber("5565000001");
        CommandReply linked = await _host.PostAsync(OrganisationBodies.Companies, CompanyBodies.Create("LNK1", newName, written, newVat, partyId: party, partyVersion: 1), "link-ok", cancellationToken: Ct);

        Assert.True(linked.Status == 200, linked.Body);
        Assert.Equal(party, linked.Json!["partyId"]!.GetValue<Guid>());
        Assert.Equal(seriesBefore, await _host.ScalarAsync(PartySeries, Ct));
        Assert.Equal((partyNumber, newName, written, newVat, 2L), (
            (string)(await _host.ScalarAsync("SELECT party_number FROM kernel.party WHERE id = @id", Ct, ("id", party)))!,
            (string)(await _host.ScalarAsync("SELECT name FROM kernel.party WHERE id = @id", Ct, ("id", party)))!,
            (string)(await _host.ScalarAsync("SELECT organisation_number FROM kernel.party WHERE id = @id", Ct, ("id", party)))!,
            (string)(await _host.ScalarAsync("SELECT vat_number FROM kernel.party WHERE id = @id", Ct, ("id", party)))!,
            (long)(await _host.ScalarAsync("SELECT version FROM kernel.party WHERE id = @id", Ct, ("id", party)))!));
        Assert.Equal(DuplicateKeys.ForParty(Themis.Kernel.Primitives.CountryCode.From("SE"), written, newVat, newName).Name, await _host.ScalarAsync("SELECT duplicate_key_name FROM kernel.party WHERE id = @id", Ct, ("id", party)));

        // One PARTY_UPDATED by COMPANY.CREATE with the new version, no PARTY_CREATED, and COMPANY_CREATED.
        Assert.Equal("2", await _host.ScalarAsync("SELECT string_agg(payload->>'version', ',') FROM kernel.outbox_event WHERE event_type = 'PARTY_UPDATED' AND aggregate_id = @id AND command_name = 'COMPANY.CREATE'", Ct, ("id", party)));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE event_type = 'PARTY_CREATED' AND command_name = 'COMPANY.CREATE'", Ct));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE event_type = 'COMPANY_CREATED'", Ct));

        // D-66: the Party entry holds before and after references for the changed fields.
        Assert.Equal((oldName, newName), (await PartyBodies.ReferencedAsync(_host, "COMPANY.CREATE", party, "name", "before", Ct), await PartyBodies.ReferencedAsync(_host, "COMPANY.CREATE", party, "name", "after", Ct)));
        Assert.Equal((oldVat, newVat), (await PartyBodies.ReferencedAsync(_host, "COMPANY.CREATE", party, "vatNumber", "before", Ct), await PartyBodies.ReferencedAsync(_host, "COMPANY.CREATE", party, "vatNumber", "after", Ct)));

        // Now the company's own party (D-64, P8-11): PARTY.BLOCK is refused.
        CommandReply block = await PartyBodies.CommandAsync(_host, party, "block", 2, "link-block", Ct);
        Assert.Equal((422, "party_is_company_party"), (block.Status, block.Code));
    }

    [Fact]
    public async Task D_64_P8_10_each_party_not_linkable_reason_is_refused_in_order_a_stale_partyVersion_is_412_a_missing_party_is_party_not_found_and_the_link_fields_are_shape_checked()
    {
        string number = TestPersonalData.OrganisationNumber("556600-0001");
        // Each party fails one condition; the earlier conditions are checked first, so only the last party needs a differing number.
        (Guid person, _) = await PartyBodies.CreateAsync(_host, "nl-person", PartyBodies.Create(TestPersonalData.Name("Link Person"), TestPersonalData.OrganisationNumber("556600-0011"), partyType: "Person"), Ct);
        (Guid soleTrader, _) = await PartyBodies.CreateAsync(_host, "nl-sole", PartyBodies.Create(TestPersonalData.Name("Link Sole Trader"), TestPersonalData.OrganisationNumber("556600-0012"), isSoleTrader: true), Ct);
        Assert.Equal(200, (await PartyBodies.CommandAsync(_host, soleTrader, "deactivate", 1, "nl-sole-deactivate", Ct)).Status);
        Assert.Equal(200, (await PartyBodies.CommandAsync(_host, soleTrader, "anonymise", 2, "nl-sole-anonymise", Ct)).Status);
        (Guid blocked, _) = await PartyBodies.CreateAsync(_host, "nl-blocked", PartyBodies.Create(TestPersonalData.Name("Link Blocked"), number), Ct);
        Assert.Equal(200, (await PartyBodies.CommandAsync(_host, blocked, "block", 1, "nl-blocked-block", Ct)).Status);
        (Guid other, _) = await PartyBodies.CreateAsync(_host, "nl-other", PartyBodies.Create(TestPersonalData.Name("Link Other"), TestPersonalData.OrganisationNumber("556600-0099")), Ct);

        async Task<CommandReply> LinkAsync(Guid party, long version, string key, string countryCode = "SE") =>
            await _host.PostAsync(OrganisationBodies.Companies, CompanyBodies.Create("NL01", TestPersonalData.Name("Link Company"), number, partyId: party, partyVersion: version, countryCode: countryCode), key, cancellationToken: Ct);

        foreach ((Guid party, long version, string reason) in new[] { (person, 1L, "not_organisation"), (soleTrader, 3L, "anonymised"), (blocked, 2L, "not_active"), (other, 1L, "identity_mismatch") })
        {
            CommandReply refused = await LinkAsync(party, version, $"nl-{reason}");
            Assert.Equal((422, "R-DOC-01", "party_not_linkable"), (refused.Status, refused.RuleId, refused.Code));
            Assert.Equal(reason, refused.Json!["errors"]![0]!["details"]!["reason"]!.GetValue<string>());
        }

        // The country is part of the identity: the same number in another country does not link.
        (Guid plain, _) = await PartyBodies.CreateAsync(_host, "nl-plain", PartyBodies.Create(TestPersonalData.Name("Link Plain"), TestPersonalData.OrganisationNumber("556600-0002")), Ct);
        CommandReply country = await _host.PostAsync(OrganisationBodies.Companies, CompanyBodies.Create("NL02", TestPersonalData.Name("Link Company Two"), TestPersonalData.OrganisationNumber("556600-0002"), partyId: plain, partyVersion: 1, countryCode: "FI"), "nl-country", cancellationToken: Ct);
        Assert.Equal(("party_not_linkable", "identity_mismatch"), (country.Code, country.Json!["errors"]![0]!["details"]!["reason"]!.GetValue<string>()));

        CommandReply stale = await _host.PostAsync(OrganisationBodies.Companies, CompanyBodies.Create("NL02", TestPersonalData.Name("Link Company Two"), TestPersonalData.OrganisationNumber("556600-0002"), partyId: plain, partyVersion: 7), "nl-stale", cancellationToken: Ct);
        Assert.Equal((412, "version_stale"), (stale.Status, stale.Code));

        CommandReply missing = await _host.PostAsync(OrganisationBodies.Companies, CompanyBodies.Create("NL02", TestPersonalData.Name("Link Company Two"), TestPersonalData.OrganisationNumber("556600-0002"), partyId: Guid.NewGuid(), partyVersion: 1), "nl-missing", cancellationToken: Ct);
        Assert.Equal((404, "party_not_found"), (missing.Status, missing.Code));

        CommandReply noVersion = await _host.PostAsync(OrganisationBodies.Companies, CompanyBodies.Create("NL02", TestPersonalData.Name("Link Company Two"), TestPersonalData.OrganisationNumber("556600-0002"), partyId: plain), "nl-no-version", cancellationToken: Ct);
        Assert.Equal((400, "party_version_required"), (noVersion.Status, noVersion.Code));

        CommandReply noParty = await _host.PostAsync(OrganisationBodies.Companies, CompanyBodies.Create("NL02", TestPersonalData.Name("Link Company Two"), TestPersonalData.OrganisationNumber("556600-0002"), partyVersion: 1), "nl-no-party", cancellationToken: Ct);
        Assert.Equal((400, "party_version_without_party"), (noParty.Status, noParty.Code));

        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.company WHERE code LIKE 'NL%'", Ct));
    }

    [Fact]
    public async Task P8_18_COMPANY_CREATE_and_COMPANY_UPDATE_refuse_an_organisation_number_without_a_letter_or_digit_and_a_party_without_an_organisation_number_cannot_be_linked()
    {
        // (a) The shape check, before the transaction: 400 organisation_number_invalid naming the field.
        CommandReply create = await _host.PostAsync(OrganisationBodies.Companies, CompanyBodies.Create("EMP1", TestPersonalData.Name("Empty Number AB"), "--"), "p818-create", cancellationToken: Ct);
        Assert.Equal((400, "organisation_number_invalid", "organisation_number"), (create.Status, create.Code, create.Json!["errors"]![0]!["details"]!["field"]!.GetValue<string>()));

        (Guid company, _) = await PartyBodies.CreateCompanyAsync(_host, "EMP2", "556900-0002", Ct);
        CommandReply update = await _host.PostAsync(OrganisationBodies.CompanyUpdate(company), CompanyBodies.Update(TestPersonalData.Name("Company EMP2"), " - / "), "p818-update", ifMatch: "\"1\"", cancellationToken: Ct);
        Assert.Equal((400, "organisation_number_invalid", "organisation_number"), (update.Status, update.Code, update.Json!["errors"]![0]!["details"]!["field"]!.GetValue<string>()));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT version FROM kernel.company WHERE id = @id", Ct, ("id", company)));

        // (b) A party without an organisation number is identity_mismatch, whatever number the command carries.
        string name = TestPersonalData.Name("Numberless Party AB");
        (Guid numberless, _) = await PartyBodies.CreateAsync(_host, "p818-party", PartyBodies.Create(name), Ct);
        CommandReply link = await _host.PostAsync(OrganisationBodies.Companies, CompanyBodies.Create("EMP3", TestPersonalData.Name("Numberless Company AB"), TestPersonalData.OrganisationNumber("556900-0003"), partyId: numberless, partyVersion: 1), "p818-link", cancellationToken: Ct);
        Assert.Equal((422, "party_not_linkable", "identity_mismatch"), (link.Status, link.Code, link.Json!["errors"]![0]!["details"]!["reason"]!.GetValue<string>()));
        Assert.Equal((name, 1L), (
            (string)(await _host.ScalarAsync("SELECT name FROM kernel.party WHERE id = @id", Ct, ("id", numberless)))!,
            (long)(await _host.ScalarAsync("SELECT version FROM kernel.party WHERE id = @id", Ct, ("id", numberless)))!));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.company WHERE code LIKE 'EMP%' AND code <> 'EMP2'", Ct));
    }

    [Fact]
    public async Task R_MD_01_P8_10_a_party_created_with_an_override_needs_the_override_again_when_it_is_linked()
    {
        string name = TestPersonalData.Name("Twin Name AB");
        string number = TestPersonalData.OrganisationNumber("556700-0001");
        (Guid first, string firstNumber) = await PartyBodies.CreateAsync(_host, "twin-first", PartyBodies.Create(name), Ct);
        await using PartyOverriders overriders = await PartyOverriders.GrantAsync(_db, Ct);
        (Guid twin, _) = await PartyBodies.CreateAsync(_host, "twin-second", PartyBodies.Create(name, number, overrideDuplicate: true, overrideReason: TestPersonalData.Name("Twin reason")), Ct);

        // The link checks every active key of the result, leaving out the linked party only.
        CommandReply refused = await _host.PostAsync(OrganisationBodies.Companies, CompanyBodies.Create("TWN1", name, number, partyId: twin, partyVersion: 1), "twin-link", cancellationToken: Ct);
        Assert.Equal((422, "duplicate_party"), (refused.Status, refused.Code));
        Assert.Equal($"{firstNumber}:{first}", PartyBodies.Matches(refused));
        // The refused link rolled back its versioned update.
        Assert.Equal(1L, await _host.ScalarAsync("SELECT version FROM kernel.party WHERE id = @id", Ct, ("id", twin)));

        CommandReply overridden = await _host.PostAsync(OrganisationBodies.Companies, CompanyBodies.Create("TWN1", name, number, partyId: twin, partyVersion: 1, overrideDuplicate: true, overrideReason: TestPersonalData.Name("Twin link reason")), "twin-link-ok", cancellationToken: Ct);
        Assert.True(overridden.Status == 200, overridden.Body);
        Assert.Equal(firstNumber, await _host.ScalarAsync("SELECT changes->'duplicateOverride'->>'after' FROM kernel.audit_event WHERE entity_id = @id AND command_name = 'COMPANY.CREATE'", Ct, ("id", twin)));
    }

    [Fact]
    public async Task SC_06_create_a_party_hit_the_check_read_the_matchs_id_from_the_details_override_then_create_a_company_linked_to_an_existing_party()
    {
        string name = TestPersonalData.Name("Scenario Fasteners AB");
        string number = TestPersonalData.OrganisationNumber("556800-0001");
        (Guid existing, _) = await PartyBodies.CreateAsync(_host, "sc06-existing", PartyBodies.Create(name, number), Ct);

        // The check: a second party with the same name.
        CommandReply hit = await _host.PostAsync(PartyBodies.Parties, PartyBodies.Create(name), "sc06-hit", cancellationToken: Ct);
        Assert.Equal((422, "duplicate_party"), (hit.Status, hit.Code));
        Guid match = Guid.Parse(PartyBodies.Matches(hit)!.Split(':')[1]);
        Assert.Equal(existing, match);
        CommandReply read = await _host.GetAsync(PartyBodies.Read(match), cancellationToken: Ct);
        Assert.Equal(200, read.Status);

        // The override.
        await using (PartyOverriders overriders = await PartyOverriders.GrantAsync(_db, Ct))
        {
            CommandReply overridden = await _host.PostAsync(PartyBodies.Parties, PartyBodies.Create(name, overrideDuplicate: true, overrideReason: TestPersonalData.Name("Branch office")), "sc06-override", cancellationToken: Ct);
            Assert.True(overridden.Status == 200, overridden.Body);
        }

        // A company linked to the existing party, on its current version as the read returned it.
        long version = read.Json!["version"]!.GetValue<long>();
        CommandReply company = await _host.PostAsync(OrganisationBodies.Companies, CompanyBodies.Create("SC06", TestPersonalData.Name("Scenario Fasteners Holding AB"), number, partyId: existing, partyVersion: version), "sc06-company", cancellationToken: Ct);
        Assert.True(company.Status == 200, company.Body);
        Assert.Equal(existing, company.Json!["partyId"]!.GetValue<Guid>());
    }

    private const string PartySeries = "SELECT next_number FROM kernel.number_series WHERE company_id IS NULL AND document_type = 'PARTY'";

    private async Task<string> PartyNumberAsync(Guid party) => (string)(await _host.ScalarAsync("SELECT party_number FROM kernel.party WHERE id = @id", Ct, ("id", party)))!;
}

/// <summary>The COMPANY.CREATE and COMPANY.UPDATE bodies of the step 8c tests (milestone 2 step 8c; P8-10, P8-15), with sentinel data.</summary>
internal static class CompanyBodies
{
    public static object Create(
        string code,
        string legalName,
        string organisationNumber,
        string? vatNumber = null,
        Guid? partyId = null,
        long? partyVersion = null,
        bool overrideDuplicate = false,
        string? overrideReason = null,
        string countryCode = "SE",
        string timeZone = "Europe/Stockholm") =>
        new
        {
            code,
            legalName,
            organisationNumber,
            vatNumber,
            countryCode,
            baseCurrency = "EUR",
            timeZone,
            fiscalYearStartMonth = 1,
            chartOfAccountsId = Milestone1OrganisationFixture.ChartOfAccountsId,
            taxRoundingLevel = "Line",
            partyId,
            partyVersion,
            overrideDuplicate,
            overrideReason,
        };

    /// <summary>COMPANY.UPDATE of a company that <see cref="PartyBodies.CreateCompanyAsync"/> created (EUR, Stockholm, the fixture chart).</summary>
    public static object Update(
        string legalName,
        string organisationNumber,
        string? vatNumber = null,
        string timeZone = "Europe/Stockholm",
        bool overrideDuplicate = false,
        string? overrideReason = null) =>
        new
        {
            legalName,
            organisationNumber,
            vatNumber,
            countryCode = "SE",
            baseCurrency = "EUR",
            timeZone,
            fiscalYearStartMonth = 1,
            chartOfAccountsId = Milestone1OrganisationFixture.ChartOfAccountsId,
            roundingMode = "HalfAwayFromZero",
            taxRoundingLevel = "Line",
            overrideDuplicate,
            overrideReason,
        };
}
