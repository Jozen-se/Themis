using System.Text.Json.Nodes;
using Npgsql;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Organisation;
using Themis.Kernel.Primitives;

namespace Themis.Integration.Tests.Organisation;

/// <summary>
/// The party commands (milestone 2 step 8b, "Tests, Step 8b", guards and effects; D-61, D-64, D-66, D-73, P8-7, P8-11 to
/// P8-16): the R-MD-01 duplicate check on each key with its setting and override, the company's own party (D-64), the
/// lifecycle (R-DOC-01), ANONYMISE (R-MD-03), the references in the audit entries (D-66) and the reads. Every name, number and
/// reason carries the D-66 sentinel, so the leak guard of <see cref="PostgresFixture.TruncateAsync"/> covers every new command.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class PartyCommandTests : IAsyncLifetime
{
    private const string Set = "/v1/kernel/settings/set";
    private const string DuplicateCheckFields = "master_data.duplicate_check_fields";

    private static readonly string Acme = TestPersonalData.Name("Acme Fasteners AB");
    private static readonly string AcmeNumber = TestPersonalData.OrganisationNumber("556100-0001");
    private static readonly string AcmeVat = TestPersonalData.VatNumber("SE556100000101");

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;

    public PartyCommandTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _db.TruncateAsync(Ct);
        _host = await PipelineTestHost.StartAsync(_db);
    }

    /// <summary>
    /// The parties these tests create have no company, and OrganisationFixtureTests reads the fixture without truncating, so the
    /// class wipes after itself as well; the wipe runs the leak guard on what the test wrote.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        await _db.TruncateAsync(CancellationToken.None);
    }

    // ---- create, read, events ---------------------------------------------------------------------------------------

    [Fact]
    public async Task D_61_D_66_P8_12_PARTY_CREATE_numbers_the_party_writes_one_audit_event_with_references_and_PARTY_CREATED_without_classified_fields_and_READ_returns_the_version_as_the_ETag()
    {
        CommandReply created = await _host.PostAsync(PartyBodies.Parties, PartyBodies.Create(Acme, AcmeNumber, AcmeVat, language: "sv-SE"), "party-create", cancellationToken: Ct);

        Assert.True(created.Status == 200, created.Body);
        Guid party = created.Json!["id"]!.GetValue<Guid>();
        // D-61: the installation PARTY series; the fixture's party took the first number.
        Assert.Equal("P-000002", created.Json["partyNumber"]!.GetValue<string>());
        Assert.Equal(("Organisation", "Active", 1L, false), (created.Json["partyType"]!.GetValue<string>(), created.Json["status"]!.GetValue<string>(), created.Json["version"]!.GetValue<long>(), created.Json["isSoleTrader"]!.GetValue<bool>()));
        Assert.Equal("\"1\"", created.ETag);

        // R-AUD-01, D-66: one audit event whose classified fields are references to their value rows.
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.audit_event WHERE entity_id = @id", Ct, ("id", party)));
        Assert.Equal(Acme, await PartyBodies.ReferencedAsync(_host, "PARTY.CREATE", party, "name", "after", Ct));
        Assert.Equal(AcmeNumber, await PartyBodies.ReferencedAsync(_host, "PARTY.CREATE", party, "organisationNumber", "after", Ct));
        Assert.Equal(AcmeVat, await PartyBodies.ReferencedAsync(_host, "PARTY.CREATE", party, "vatNumber", "after", Ct));
        // P8-6: the keys are those DuplicateKeys gives.
        Assert.Equal(DuplicateKeys.ForParty(CountryCode.From("SE"), AcmeNumber, AcmeVat, Acme).Name, await _host.ScalarAsync("SELECT duplicate_key_name FROM kernel.party WHERE id = @id", Ct, ("id", party)));

        // D-44, D-50, P8-5: PARTY_CREATED, installation scope, with id, partyNumber, partyType, countryCode, status and version only.
        Assert.Equal(("PARTY_CREATED", "PARTY", party, (Guid?)null, "PARTY.CREATE"), await OrganisationBodies.EnvelopeAsync(_host, "PARTY_CREATED", Ct));
        JsonNode payload = await PartyBodies.PayloadAsync(_host, "PARTY_CREATED", party, Ct);
        Assert.Equal(["countryCode", "id", "partyNumber", "partyType", "status", "version"], payload.AsObject().Select(property => property.Key).Order(StringComparer.Ordinal));

        CommandReply read = await _host.GetAsync(PartyBodies.Read(party), cancellationToken: Ct);
        Assert.Equal(200, read.Status);
        Assert.Equal("\"1\"", read.ETag);
        Assert.Equal((Acme, AcmeNumber, AcmeVat, "SE", "sv-SE"), (read.Json!["name"]!.GetValue<string>(), read.Json["organisationNumber"]!.GetValue<string>(), read.Json["vatNumber"]!.GetValue<string>(), read.Json["countryCode"]!.GetValue<string>(), read.Json["language"]!.GetValue<string>()));
        Assert.Equal(404, (await _host.GetAsync(PartyBodies.Read(Guid.NewGuid()), cancellationToken: Ct)).Status);
    }

    [Fact]
    public async Task P8_12_R_API_02_R_AUD_01_each_party_command_writes_one_audit_event_and_one_event_and_raises_the_version_that_If_Match_names()
    {
        (Guid party, _) = await PartyBodies.CreateAsync(_host, "life-create", PartyBodies.Create(Acme, AcmeNumber, isSoleTrader: true), Ct);

        CommandReply update = await _host.PostAsync(PartyBodies.Path(party, "update"), PartyBodies.Update(Acme, AcmeNumber, language: "en", isSoleTrader: true), "life-update", ifMatch: "\"1\"", cancellationToken: Ct);
        Assert.True(update.Status == 200, update.Body);
        Assert.Equal("\"2\"", update.ETag);
        // R-API-02: a stale If-Match is 412.
        Assert.Equal(412, (await PartyBodies.CommandAsync(_host, party, "block", 1, "life-block-stale", Ct)).Status);

        string[] verbs = ["block", "unblock", "deactivate", "reactivate", "deactivate", "anonymise"];
        long version = 2;
        foreach (string verb in verbs)
        {
            CommandReply reply = await PartyBodies.CommandAsync(_host, party, verb, version, $"life-{verb}-{version}", Ct);
            Assert.True(reply.Status == 200, $"{verb}: {reply.Body}");
            version++;
            Assert.Equal($"\"{version}\"", reply.ETag);
        }

        Assert.Equal(
            ["PARTY.CREATE", "PARTY.UPDATE", "PARTY.BLOCK", "PARTY.UNBLOCK", "PARTY.DEACTIVATE", "PARTY.REACTIVATE", "PARTY.DEACTIVATE", "PARTY.ANONYMISE"],
            await ListAsync("SELECT command_name FROM kernel.audit_event WHERE entity_id = @id ORDER BY occurred_at, command_name", party));
        Assert.Equal(
            ["PARTY_CREATED", "PARTY_UPDATED", "PARTY_BLOCKED", "PARTY_UNBLOCKED", "PARTY_DEACTIVATED", "PARTY_REACTIVATED", "PARTY_DEACTIVATED", "PARTY_ANONYMISED"],
            await ListAsync("SELECT event_type FROM kernel.outbox_event WHERE aggregate_id = @id ORDER BY occurred_at, id", party));
        Assert.Equal(8L, await _host.ScalarAsync("SELECT max(version) FROM kernel.party WHERE id = @id", Ct, ("id", party)));
    }

    [Fact]
    public async Task P8_12_the_list_is_ordered_by_party_number_and_filters_by_status_type_country_and_number()
    {
        (Guid first, string firstNumber) = await PartyBodies.CreateAsync(_host, "list-1", PartyBodies.Create(TestPersonalData.Name("List One")), Ct);
        (Guid second, string secondNumber) = await PartyBodies.CreateAsync(_host, "list-2", PartyBodies.Create(TestPersonalData.Name("List Two"), countryCode: "NO", partyType: "Person"), Ct);
        (Guid third, _) = await PartyBodies.CreateAsync(_host, "list-3", PartyBodies.Create(TestPersonalData.Name("List Three")), Ct);
        Assert.Equal(200, (await PartyBodies.CommandAsync(_host, third, "block", 1, "list-3-block", Ct)).Status);

        CommandReply all = await _host.GetAsync(PartyBodies.Parties, cancellationToken: Ct);
        Assert.Equal(200, all.Status);
        IReadOnlyList<string> numbers = [.. all.Json!.AsArray().Select(row => row!["partyNumber"]!.GetValue<string>())];
        Assert.Equal(numbers.Order(StringComparer.Ordinal), numbers);
        Assert.Equal(4, numbers.Count);

        Assert.Equal([third], await IdsAsync($"{PartyBodies.Parties}?status=Blocked"));
        Assert.Equal([second], await IdsAsync($"{PartyBodies.Parties}?partyType=Person"));
        Assert.Equal([second], await IdsAsync($"{PartyBodies.Parties}?countryCode=NO"));
        Assert.Equal([first], await IdsAsync($"{PartyBodies.Parties}?partyNumber={firstNumber}"));
        Assert.Equal([second], await IdsAsync($"{PartyBodies.Parties}?partyNumber={secondNumber}&countryCode=NO&partyType=Person&status=Active"));
    }

    // ---- R-MD-01: the duplicate check ------------------------------------------------------------------------------

    [Theory]
    [InlineData("organisation")]
    [InlineData("vat")]
    [InlineData("name")]
    public async Task R_MD_01_D_73_a_match_on_each_key_alone_is_refused_with_duplicate_party_naming_the_number_and_id_of_the_match(string key)
    {
        (Guid existing, string number) = await PartyBodies.CreateAsync(_host, $"key-{key}-1", PartyBodies.Create(Acme, AcmeNumber, AcmeVat), Ct);
        object body = key switch
        {
            // The same key spelled otherwise: the keys normalise (P8-6).
            "organisation" => PartyBodies.Create(TestPersonalData.Name("Other Name"), TestPersonalData.OrganisationNumber("5561000001"), TestPersonalData.VatNumber("SE999")),
            "vat" => PartyBodies.Create(TestPersonalData.Name("Other Name"), TestPersonalData.OrganisationNumber("999999-9999"), TestPersonalData.VatNumber("se 5561 0000 0101")),
            _ => PartyBodies.Create(TestPersonalData.Name("ACME  fasteners-ab"), TestPersonalData.OrganisationNumber("999999-9999"), TestPersonalData.VatNumber("SE999")),
        };

        CommandReply refused = await _host.PostAsync(PartyBodies.Parties, body, $"key-{key}-2", cancellationToken: Ct);

        Assert.Equal(422, refused.Status);
        Assert.Equal(("R-MD-01", "duplicate_party"), (refused.RuleId, refused.Code));
        Assert.Equal($"{number}:{existing}", PartyBodies.Matches(refused));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.party WHERE id <> @fixture", Ct, ("fixture", Milestone1OrganisationFixture.CompanyPartyId)));
        // The refused command took no number: the series is still after the one created party.
        Assert.Equal(3L, await _host.ScalarAsync("SELECT next_number FROM kernel.number_series WHERE company_id IS NULL AND document_type = 'PARTY'", Ct));
    }

    [Fact]
    public async Task R_MD_01_D_73_a_Blocked_an_Inactive_and_a_company_party_count_as_matches_and_an_anonymised_party_does_not()
    {
        (Guid blocked, string blockedNumber) = await PartyBodies.CreateAsync(_host, "cnt-blocked", PartyBodies.Create(TestPersonalData.Name("Blocked Party")), Ct);
        (Guid inactive, string inactiveNumber) = await PartyBodies.CreateAsync(_host, "cnt-inactive", PartyBodies.Create(TestPersonalData.Name("Inactive Party")), Ct);
        (Guid anonymised, _) = await PartyBodies.CreateAsync(_host, "cnt-anon", PartyBodies.Create(TestPersonalData.Name("Gone Party"), TestPersonalData.OrganisationNumber("111111-0001"), partyType: "Person"), Ct);
        (_, Guid companyParty) = await PartyBodies.CreateCompanyAsync(_host, "CNT1", "222222-0001", Ct);
        string companyNumber = (string)(await _host.ScalarAsync("SELECT party_number FROM kernel.party WHERE id = @id", Ct, ("id", companyParty)))!;
        Assert.Equal(200, (await PartyBodies.CommandAsync(_host, blocked, "block", 1, "cnt-blocked-block", Ct)).Status);
        Assert.Equal(200, (await PartyBodies.CommandAsync(_host, inactive, "deactivate", 1, "cnt-inactive-deactivate", Ct)).Status);
        Assert.Equal(200, (await PartyBodies.CommandAsync(_host, anonymised, "deactivate", 1, "cnt-anon-deactivate", Ct)).Status);
        Assert.Equal(200, (await PartyBodies.CommandAsync(_host, anonymised, "anonymise", 2, "cnt-anon-anonymise", Ct)).Status);

        CommandReply blockedMatch = await _host.PostAsync(PartyBodies.Parties, PartyBodies.Create(TestPersonalData.Name("Blocked Party")), "cnt-new-1", cancellationToken: Ct);
        CommandReply inactiveMatch = await _host.PostAsync(PartyBodies.Parties, PartyBodies.Create(TestPersonalData.Name("Inactive Party")), "cnt-new-2", cancellationToken: Ct);
        CommandReply companyMatch = await _host.PostAsync(PartyBodies.Parties, PartyBodies.Create(TestPersonalData.Name("Unrelated"), TestPersonalData.OrganisationNumber("222222-0001")), "cnt-new-3", cancellationToken: Ct);
        CommandReply anonymisedMatch = await _host.PostAsync(PartyBodies.Parties, PartyBodies.Create(TestPersonalData.Name("Gone Party"), TestPersonalData.OrganisationNumber("111111-0001")), "cnt-new-4", cancellationToken: Ct);

        Assert.Equal(("duplicate_party", $"{blockedNumber}:{blocked}"), (blockedMatch.Code, PartyBodies.Matches(blockedMatch)));
        Assert.Equal(("duplicate_party", $"{inactiveNumber}:{inactive}"), (inactiveMatch.Code, PartyBodies.Matches(inactiveMatch)));
        Assert.Equal(("duplicate_party", $"{companyNumber}:{companyParty}"), (companyMatch.Code, PartyBodies.Matches(companyMatch)));
        Assert.True(anonymisedMatch.Status == 200, anonymisedMatch.Body);
    }

    [Fact]
    public async Task R_MD_01_D_73_UPDATE_checks_only_the_keys_whose_value_changes_and_leaves_the_party_itself_out()
    {
        (Guid other, string otherNumber) = await PartyBodies.CreateAsync(_host, "upd-other", PartyBodies.Create(TestPersonalData.Name("Shared Name")), Ct);
        await using (PartyOverriders overriders = await PartyOverriders.GrantAsync(_db, Ct))
        {
            // Created with an override: it shares its name with the other party.
            (Guid overridden, _) = await PartyBodies.CreateAsync(_host, "upd-overridden", PartyBodies.Create(TestPersonalData.Name("Shared Name"), AcmeNumber, overrideDuplicate: true, overrideReason: TestPersonalData.Name("Same name, other firm")), Ct);
            (Guid party, _) = await PartyBodies.CreateAsync(_host, "upd-party", PartyBodies.Create(Acme, TestPersonalData.OrganisationNumber("333333-0001")), Ct);

            // Unchanged keys are not checked: a language change, and a VAT number added, need no override (the name match is left alone).
            CommandReply unrelated = await _host.PostAsync(PartyBodies.Path(overridden, "update"), PartyBodies.Update(TestPersonalData.Name("Shared Name"), AcmeNumber, TestPersonalData.VatNumber("SE777"), language: "de"), "upd-unrelated", ifMatch: "\"1\"", cancellationToken: Ct);
            Assert.True(unrelated.Status == 200, unrelated.Body);

            // The party itself is left out: restating its own keys respelled, with the name changed only in case, passes.
            CommandReply own = await _host.PostAsync(PartyBodies.Path(party, "update"), PartyBodies.Update(TestPersonalData.Name("ACME Fasteners AB"), TestPersonalData.OrganisationNumber("3333330001")), "upd-own", ifMatch: "\"1\"", cancellationToken: Ct);
            Assert.True(own.Status == 200, own.Body);
        }

        // A changed key that matches is refused, naming the match and not the party itself.
        Guid renamed = (Guid)(await _host.ScalarAsync("SELECT id FROM kernel.party WHERE organisation_number = @number", Ct, ("number", TestPersonalData.OrganisationNumber("3333330001"))))!;
        CommandReply refused = await _host.PostAsync(PartyBodies.Path(renamed, "update"), PartyBodies.Update(TestPersonalData.Name("Shared Name"), TestPersonalData.OrganisationNumber("3333330001")), "upd-refused", ifMatch: "\"2\"", cancellationToken: Ct);
        Assert.Equal(422, refused.Status);
        Assert.Equal("duplicate_party", refused.Code);
        Assert.Contains($"{otherNumber}:{other}", PartyBodies.Matches(refused)!, StringComparison.Ordinal);
        Assert.DoesNotContain(renamed.ToString(), PartyBodies.Matches(refused)!, StringComparison.Ordinal);
        Assert.Equal(2L, await _host.ScalarAsync("SELECT version FROM kernel.party WHERE id = @id", Ct, ("id", renamed)));
    }

    [Fact]
    public async Task R_MD_01_P8_7_a_key_removed_from_the_setting_passes_SETTING_SET_refuses_a_value_outside_the_seven_and_the_default_applies_when_not_set()
    {
        // The default (all three keys) applies while no value is set.
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.setting_value WHERE definition_key = @key", Ct, ("key", DuplicateCheckFields)));
        await PartyBodies.CreateAsync(_host, "set-1", PartyBodies.Create(Acme, AcmeNumber, AcmeVat), Ct);
        Assert.Equal("duplicate_party", (await _host.PostAsync(PartyBodies.Parties, PartyBodies.Create(TestPersonalData.Name("Other"), AcmeNumber), "set-2", cancellationToken: Ct)).Code);

        CommandReply wrongOrder = await _host.PostAsync(Set, new { key = DuplicateCheckFields, level = "Installation", value = "name|vat_number" }, "set-wrong", ifMatch: "\"0\"", cancellationToken: Ct);
        CommandReply unknown = await _host.PostAsync(Set, new { key = DuplicateCheckFields, level = "Installation", value = "email" }, "set-unknown", ifMatch: "\"0\"", cancellationToken: Ct);
        CommandReply company = await _host.PostAsync(Set, new { key = DuplicateCheckFields, level = "Company", companyId = Milestone1OrganisationFixture.CompanyId, value = "name" }, "set-company", ifMatch: "\"0\"", cancellationToken: Ct);
        Assert.Equal((400, "setting_value_invalid"), (wrongOrder.Status, wrongOrder.Code));
        Assert.Equal((400, "setting_value_invalid"), (unknown.Status, unknown.Code));
        Assert.NotEqual(200, company.Status);

        CommandReply set = await _host.PostAsync(Set, new { key = DuplicateCheckFields, level = "Installation", value = "vat_number|name" }, "set-ok", ifMatch: "\"0\"", cancellationToken: Ct);
        Assert.True(set.Status == 200, set.Body);

        // The organisation number is no longer compared; the VAT number and the name still are.
        CommandReply passes = await _host.PostAsync(PartyBodies.Parties, PartyBodies.Create(TestPersonalData.Name("Other"), AcmeNumber), "set-3", cancellationToken: Ct);
        Assert.True(passes.Status == 200, passes.Body);
        Assert.Equal("duplicate_party", (await _host.PostAsync(PartyBodies.Parties, PartyBodies.Create(TestPersonalData.Name("Third"), vatNumber: AcmeVat), "set-4", cancellationToken: Ct)).Code);
        Assert.Equal("duplicate_party", (await _host.PostAsync(PartyBodies.Parties, PartyBodies.Create(Acme), "set-5", cancellationToken: Ct)).Code);
    }

    [Fact]
    public async Task R_MD_01_R_SEC_01_P8_15_an_override_needs_PARTY_OVERRIDE_DUPLICATE_and_a_reason_and_is_audited_with_the_reason_as_a_reference()
    {
        (Guid existing, string existingNumber) = await PartyBodies.CreateAsync(_host, "ovr-existing", PartyBodies.Create(Acme, AcmeNumber), Ct);
        string reason = TestPersonalData.Name("Second branch, confirmed by phone");

        // Without the permission: 403 override_not_permitted.
        CommandReply forbidden = await _host.PostAsync(PartyBodies.Parties, PartyBodies.Create(Acme, overrideDuplicate: true, overrideReason: reason), "ovr-forbidden", cancellationToken: Ct);
        Assert.Equal((403, "override_not_permitted"), (forbidden.Status, forbidden.Code));

        // The reason rules, before any lock (400).
        Assert.Equal((400, "reason_required"), await StatusCodeAsync(PartyBodies.Create(Acme, overrideDuplicate: true), "ovr-no-reason"));
        Assert.Equal((400, "reason_too_long"), await StatusCodeAsync(PartyBodies.Create(Acme, overrideDuplicate: true, overrideReason: new string('x', 501) + TestPersonalData.Sentinel), "ovr-long"));
        Assert.Equal((400, "override_reason_without_override"), await StatusCodeAsync(PartyBodies.Create(Acme, overrideReason: reason), "ovr-without"));

        // No permission is needed when nothing matches: the override is not recorded.
        (Guid unmatched, _) = await PartyBodies.CreateAsync(_host, "ovr-unmatched", PartyBodies.Create(TestPersonalData.Name("Nobody Else"), overrideDuplicate: true, overrideReason: reason), Ct);
        Assert.Null(await _host.ScalarAsync("SELECT changes->'duplicateOverride' FROM kernel.audit_event WHERE entity_id = @id", Ct, ("id", unmatched)));

        await using PartyOverriders overriders = await PartyOverriders.GrantAsync(_db, Ct);
        CommandReply overridden = await _host.PostAsync(PartyBodies.Parties, PartyBodies.Create(Acme, overrideDuplicate: true, overrideReason: reason), "ovr-ok", cancellationToken: Ct);
        Assert.True(overridden.Status == 200, overridden.Body);
        Guid party = overridden.Json!["id"]!.GetValue<Guid>();
        // The entry names the overridden matches by party number.
        Assert.Equal(existingNumber, await _host.ScalarAsync("SELECT changes->'duplicateOverride'->>'after' FROM kernel.audit_event WHERE entity_id = @id", Ct, ("id", party)));
        Assert.Equal(reason, await PartyBodies.ReferencedAsync(_host, "PARTY.CREATE", party, "duplicateOverrideReason", "after", Ct));
        Assert.NotEqual(existing, party);

        // A replay returns the first result, without a second party.
        CommandReply replay = await _host.PostAsync(PartyBodies.Parties, PartyBodies.Create(Acme, overrideDuplicate: true, overrideReason: reason), "ovr-ok", cancellationToken: Ct);
        Assert.True(replay.Replayed);
        Assert.Equal((200, party), (replay.Status, replay.Json!["id"]!.GetValue<Guid>()));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.audit_event WHERE entity_id = @id", Ct, ("id", party)));
    }

    // ---- D-64: the company's own party -----------------------------------------------------------------------------

    [Fact]
    public async Task D_64_P8_11_on_a_company_party_UPDATE_of_an_owned_field_is_refused_language_and_isSoleTrader_pass_and_BLOCK_DEACTIVATE_and_ANONYMISE_are_refused()
    {
        (_, Guid party) = await PartyBodies.CreateCompanyAsync(_host, "OWN1", "444444-0001", Ct);
        string name = TestPersonalData.Name("Company OWN1");
        string number = TestPersonalData.OrganisationNumber("444444-0001");

        (string Field, object Body)[] owned =
        [
            ("name", PartyBodies.Update(TestPersonalData.Name("Renamed OWN1"), number)),
            ("organisationNumber", PartyBodies.Update(name, TestPersonalData.OrganisationNumber("444444-0002"))),
            ("vatNumber", PartyBodies.Update(name, number, TestPersonalData.VatNumber("SE444"))),
            ("countryCode", PartyBodies.Update(name, number, countryCode: "NO")),
        ];
        foreach ((string field, object body) in owned)
        {
            CommandReply refused = await _host.PostAsync(PartyBodies.Path(party, "update"), body, $"own-{field}", ifMatch: "\"1\"", cancellationToken: Ct);
            Assert.True(refused.Status == 422, $"{field}: {refused.Body}");
            Assert.Equal(("R-DOC-01", "party_field_owned_by_company"), (refused.RuleId, refused.Code));
        }

        CommandReply language = await _host.PostAsync(PartyBodies.Path(party, "update"), PartyBodies.Update(name, number, language: "fi", isSoleTrader: true), "own-language", ifMatch: "\"1\"", cancellationToken: Ct);
        Assert.True(language.Status == 200, language.Body);
        Assert.Equal(("fi", true), (language.Json!["language"]!.GetValue<string>(), language.Json["isSoleTrader"]!.GetValue<bool>()));

        Assert.Equal("party_is_company_party", (await PartyBodies.CommandAsync(_host, party, "block", 2, "own-block", Ct)).Code);
        Assert.Equal("party_is_company_party", (await PartyBodies.CommandAsync(_host, party, "deactivate", 2, "own-deactivate", Ct)).Code);

        // ANONYMISE on a company's party set Inactive (and a sole trader, above) by test data: refused the same way.
        await _db.ExecuteAsMigratorAsync($"UPDATE kernel.party SET status = 'Inactive' WHERE id = '{party}'", Ct);
        CommandReply anonymise = await PartyBodies.CommandAsync(_host, party, "anonymise", 2, "own-anonymise", Ct);
        Assert.Equal(422, anonymise.Status);
        Assert.Equal(["party_is_company_party"], PartyBodies.Codes(anonymise));
        Assert.Equal((2L, "Inactive", null), ((long)(await _host.ScalarAsync("SELECT version FROM kernel.party WHERE id = @id", Ct, ("id", party)))!, (string)(await _host.ScalarAsync("SELECT status FROM kernel.party WHERE id = @id", Ct, ("id", party)))!, await _host.ScalarAsync("SELECT anonymised_at FROM kernel.party WHERE id = @id", Ct, ("id", party))));
    }

    // ---- R-DOC-01: the lifecycle --------------------------------------------------------------------------------------

    [Theory]
    [InlineData("Blocked", "block")]
    [InlineData("Inactive", "block")]
    [InlineData("Active", "unblock")]
    [InlineData("Inactive", "unblock")]
    [InlineData("Inactive", "deactivate")]
    [InlineData("Active", "reactivate")]
    [InlineData("Blocked", "reactivate")]
    [InlineData("Active", "anonymise")]
    [InlineData("Blocked", "anonymise")]
    [InlineData("Inactive", "update")]
    public async Task R_DOC_01_a_party_command_from_a_state_outside_the_lifecycle_table_is_transition_not_allowed(string state, string verb)
    {
        (Guid party, string number) = await PartyBodies.CreateAsync(_host, $"doc-{state}-{verb}", PartyBodies.Create(TestPersonalData.Name("Lifecycle Person"), partyType: "Person"), Ct);
        long version = 1;
        if (state != "Active")
        {
            Assert.Equal(200, (await PartyBodies.CommandAsync(_host, party, state == "Blocked" ? "block" : "deactivate", version, $"doc-{state}-{verb}-setup", Ct)).Status);
            version++;
        }

        CommandReply refused = verb == "update"
            ? await _host.PostAsync(PartyBodies.Path(party, "update"), PartyBodies.Update(TestPersonalData.Name("Lifecycle Person")), $"doc-{state}-{verb}-run", ifMatch: $"\"{version}\"", cancellationToken: Ct)
            : await PartyBodies.CommandAsync(_host, party, verb, version, $"doc-{state}-{verb}-run", Ct);

        Assert.Equal(422, refused.Status);
        Assert.Equal(("R-DOC-01", "transition_not_allowed"), (refused.RuleId, refused.Code));
        // P8-16: the message names the party by number, never by name.
        Assert.Contains(number, refused.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(TestPersonalData.Sentinel, refused.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task R_DOC_01_R_MD_03_REACTIVATE_of_an_anonymised_party_is_refused_and_each_command_on_an_unknown_party_is_party_not_found()
    {
        (Guid party, _) = await PartyBodies.CreateAsync(_host, "react-create", PartyBodies.Create(TestPersonalData.Name("Reactivated Person"), partyType: "Person"), Ct);
        Assert.Equal(200, (await PartyBodies.CommandAsync(_host, party, "deactivate", 1, "react-deactivate", Ct)).Status);
        Assert.Equal(200, (await PartyBodies.CommandAsync(_host, party, "anonymise", 2, "react-anonymise", Ct)).Status);

        CommandReply reactivate = await PartyBodies.CommandAsync(_host, party, "reactivate", 3, "react-reactivate", Ct);
        Assert.Equal(422, reactivate.Status);
        Assert.Equal(["party_anonymised"], PartyBodies.Codes(reactivate));
        Assert.Equal("Inactive", await _host.ScalarAsync("SELECT status FROM kernel.party WHERE id = @id", Ct, ("id", party)));

        Guid unknown = Guid.NewGuid();
        foreach (string verb in new[] { "block", "unblock", "deactivate", "reactivate", "anonymise" })
        {
            CommandReply missing = await PartyBodies.CommandAsync(_host, unknown, verb, 1, $"react-missing-{verb}", Ct);
            Assert.Equal((404, "party_not_found"), (missing.Status, missing.Code));
        }

        CommandReply missingUpdate = await _host.PostAsync(PartyBodies.Path(unknown, "update"), PartyBodies.Update(TestPersonalData.Name("Nobody")), "react-missing-update", ifMatch: "\"1\"", cancellationToken: Ct);
        Assert.Equal((404, "party_not_found"), (missingUpdate.Status, missingUpdate.Code));
    }

    // ---- R-MD-03: ANONYMISE -----------------------------------------------------------------------------------------

    [Fact]
    public async Task R_MD_03_P8_13_ANONYMISE_of_an_Organisation_without_isSoleTrader_and_a_second_ANONYMISE_are_refused()
    {
        (Guid organisation, _) = await PartyBodies.CreateAsync(_host, "anr-org", PartyBodies.Create(Acme, AcmeNumber), Ct);
        Assert.Equal(200, (await PartyBodies.CommandAsync(_host, organisation, "deactivate", 1, "anr-org-deactivate", Ct)).Status);

        CommandReply notErasable = await PartyBodies.CommandAsync(_host, organisation, "anonymise", 2, "anr-org-anonymise", Ct);
        Assert.Equal(422, notErasable.Status);
        Assert.Equal(("R-MD-03", "party_not_erasable"), (notErasable.RuleId, notErasable.Code));
        Assert.Equal(2L, await _host.ScalarAsync("SELECT version FROM kernel.party WHERE id = @id", Ct, ("id", organisation)));

        (Guid soleTrader, _) = await PartyBodies.CreateAsync(_host, "anr-st", PartyBodies.Create(TestPersonalData.Name("Sole Trader"), isSoleTrader: true), Ct);
        Assert.Equal(200, (await PartyBodies.CommandAsync(_host, soleTrader, "deactivate", 1, "anr-st-deactivate", Ct)).Status);
        Assert.Equal(200, (await PartyBodies.CommandAsync(_host, soleTrader, "anonymise", 2, "anr-st-anonymise", Ct)).Status);

        CommandReply second = await PartyBodies.CommandAsync(_host, soleTrader, "anonymise", 3, "anr-st-anonymise-2", Ct);
        Assert.Equal(422, second.Status);
        Assert.Equal(["party_anonymised"], PartyBodies.Codes(second));
    }

    [Fact]
    public async Task R_MD_03_D_66_P8_13_SC_07_after_ANONYMISE_the_values_are_gone_every_value_row_is_erased_the_old_number_passes_the_check_and_the_trail_stays()
    {
        string name = TestPersonalData.Name("Jan Erik Svensson");
        string number = TestPersonalData.OrganisationNumber("19800101-1234");
        string vat = TestPersonalData.VatNumber("SE198001011234");
        (Guid party, string partyNumber) = await PartyBodies.CreateAsync(_host, "anon-create", PartyBodies.Create(name, number, vat, partyType: "Person"), Ct);
        Assert.Equal(200, (await _host.PostAsync(PartyBodies.Path(party, "update"), PartyBodies.Update(TestPersonalData.Name("Jan-Erik Svensson"), number, vat), "anon-update", ifMatch: "\"1\"", cancellationToken: Ct)).Status);
        Assert.Equal(200, (await PartyBodies.CommandAsync(_host, party, "block", 2, "anon-block", Ct)).Status);
        Assert.Equal(200, (await PartyBodies.CommandAsync(_host, party, "deactivate", 3, "anon-deactivate", Ct)).Status);
        Guid nameReference = (Guid)(await _host.ScalarAsync("SELECT (changes->'name'->'after'->>'ref')::uuid FROM kernel.audit_event WHERE command_name = 'PARTY.CREATE' AND entity_id = @id", Ct, ("id", party)))!;
        Guid reasonReference = (Guid)(await _host.ScalarAsync("SELECT (changes->'reason'->'after'->>'ref')::uuid FROM kernel.audit_event WHERE command_name = 'PARTY.BLOCK' AND entity_id = @id", Ct, ("id", party)))!;
        long idempotencyRecords = await _host.CountAsync("kernel.idempotency_record", Ct);

        CommandReply anonymised = await PartyBodies.CommandAsync(_host, party, "anonymise", 4, "anon-anonymise", Ct);

        Assert.True(anonymised.Status == 200, anonymised.Body);
        // The read shows the fixed name and no numbers; the three keys are null.
        CommandReply read = await _host.GetAsync(PartyBodies.Read(party), cancellationToken: Ct);
        Assert.Equal((PartyStore.AnonymisedName, null, null, partyNumber, "Inactive"), (read.Json!["name"]!.GetValue<string>(), read.Json["organisationNumber"]?.GetValue<string>(), read.Json["vatNumber"]?.GetValue<string>(), read.Json["partyNumber"]!.GetValue<string>(), read.Json["status"]!.GetValue<string>()));
        Assert.NotNull(read.Json["anonymisedAt"]);
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.party WHERE id = @id AND (duplicate_key_organisation IS NOT NULL OR duplicate_key_vat IS NOT NULL OR duplicate_key_name IS NOT NULL)", Ct, ("id", party)));

        // Carried item (a): every value row of the party is erased, value and erased_at together; none has a value or lacks erased_at.
        // Three from CREATE, the before and after name of UPDATE, the BLOCK reason.
        Assert.Equal(6L, await _host.ScalarAsync("SELECT count(*) FROM kernel.personal_data_value WHERE entity_type = 'Party' AND entity_id = @id", Ct, ("id", party)));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.personal_data_value WHERE entity_type = 'Party' AND entity_id = @id AND (value IS NOT NULL OR erased_at IS NULL)", Ct, ("id", party)));

        // The audit trail keeps every event; ANONYMISE adds one whose erasedFields is a plain list, not a registered field.
        Assert.Equal(5L, await _host.ScalarAsync("SELECT count(*) FROM kernel.audit_event WHERE entity_id = @id", Ct, ("id", party)));
        Assert.Equal("name,organisationNumber,vatNumber", await _host.ScalarAsync("SELECT changes->'erasedFields'->>'after' FROM kernel.audit_event WHERE command_name = 'PARTY.ANONYMISE' AND entity_id = @id", Ct, ("id", party)));
        Assert.False(PersonalDataRegistry.IsRegistered(PersonalDataRegistry.PartyEntity, "erasedFields"));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE event_type = 'PARTY_ANONYMISED' AND aggregate_id = @id", Ct, ("id", party)));
        // P8-16: ANONYMISE touches no idempotency record; it adds its own.
        Assert.Equal(idempotencyRecords + 1, await _host.CountAsync("kernel.idempotency_record", Ct));

        // SC-07: the earlier references resolve as erased, with and without AUDIT.READ_PERSONAL_DATA.
        await using (PersonalDataReaders readers = await PersonalDataReaders.CreateAsync(_db, Ct))
        {
            string reader = await readers.AddReaderAsync(Ct);
            foreach (string subject in new[] { reader, TestUsers.ClerkSubject })
            {
                IReadOnlyDictionary<Guid, PersonalDataResolution> answers = await PartyBodies.ResolveAsync(_host, _db, subject, [nameReference, reasonReference], Ct);
                Assert.Equal(new PersonalDataResolution(PersonalDataState.Erased, null), answers[nameReference]);
                Assert.Equal(new PersonalDataResolution(PersonalDataState.Erased, null), answers[reasonReference]);
            }
        }

        // A new party with the old organisation number passes the check.
        CommandReply again = await _host.PostAsync(PartyBodies.Parties, PartyBodies.Create(name, number, vat, partyType: "Person"), "anon-again", cancellationToken: Ct);
        Assert.True(again.Status == 200, again.Body);
    }

    // ---- P8-16, D-66, sole traders -----------------------------------------------------------------------------------

    [Fact]
    public async Task P8_16_the_rejection_messages_of_the_party_commands_name_the_party_by_number_and_never_by_name()
    {
        (Guid party, string number) = await PartyBodies.CreateAsync(_host, "msg-create", PartyBodies.Create(Acme, AcmeNumber, AcmeVat), Ct);
        (_, Guid companyParty) = await PartyBodies.CreateCompanyAsync(_host, "MSG1", "555555-0001", Ct);
        string companyNumber = (string)(await _host.ScalarAsync("SELECT party_number FROM kernel.party WHERE id = @id", Ct, ("id", companyParty)))!;

        (CommandReply Reply, string Number)[] rejections =
        [
            (await _host.PostAsync(PartyBodies.Parties, PartyBodies.Create(Acme), "msg-duplicate", cancellationToken: Ct), number),
            (await _host.PostAsync(PartyBodies.Parties, PartyBodies.Create(Acme, overrideDuplicate: true, overrideReason: TestPersonalData.Name("Because")), "msg-forbidden", cancellationToken: Ct), number),
            (await PartyBodies.CommandAsync(_host, party, "block", 7, "msg-stale", Ct), number),
            (await PartyBodies.CommandAsync(_host, party, "unblock", 1, "msg-transition", Ct), number),
            (await PartyBodies.CommandAsync(_host, companyParty, "block", 1, "msg-company", Ct), companyNumber),
            (await _host.PostAsync(PartyBodies.Path(companyParty, "update"), PartyBodies.Update(TestPersonalData.Name("Renamed MSG1"), TestPersonalData.OrganisationNumber("555555-0001")), "msg-owned", ifMatch: "\"1\"", cancellationToken: Ct), companyNumber),
        ];

        foreach ((CommandReply reply, string expected) in rejections)
        {
            Assert.True(reply.Status >= 400, reply.Body);
            Assert.Contains(expected, reply.Body, StringComparison.Ordinal);
            Assert.DoesNotContain(TestPersonalData.Sentinel, reply.Body, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task D_66_a_party_BLOCK_writes_its_reason_as_a_reference_and_PARTY_BLOCKED_carries_no_reason()
    {
        (Guid party, _) = await PartyBodies.CreateAsync(_host, "blk-create", PartyBodies.Create(Acme), Ct);

        Assert.Equal(200, (await PartyBodies.CommandAsync(_host, party, "block", 1, "blk-block", Ct)).Status);

        Assert.Equal("object", await _host.ScalarAsync("SELECT jsonb_typeof(changes->'reason'->'after') FROM kernel.audit_event WHERE command_name = 'PARTY.BLOCK' AND entity_id = @id", Ct, ("id", party)));
        Assert.Equal(PartyBodies.BlockReason, await PartyBodies.ReferencedAsync(_host, "PARTY.BLOCK", party, "reason", "after", Ct));
        JsonNode payload = await PartyBodies.PayloadAsync(_host, "PARTY_BLOCKED", party, Ct);
        Assert.Null(payload["reason"]);
        Assert.Equal("Blocked", payload["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task R_MD_03_sole_trader_not_applicable_on_a_Person_on_CREATE_and_UPDATE_and_the_database_check_refuses_it_too()
    {
        CommandReply create = await _host.PostAsync(PartyBodies.Parties, PartyBodies.Create(TestPersonalData.Name("A Person"), partyType: "Person", isSoleTrader: true), "st-create", cancellationToken: Ct);
        Assert.Equal((400, "sole_trader_not_applicable"), (create.Status, create.Code));

        (Guid person, _) = await PartyBodies.CreateAsync(_host, "st-person", PartyBodies.Create(TestPersonalData.Name("A Person"), partyType: "Person"), Ct);
        CommandReply update = await _host.PostAsync(PartyBodies.Path(person, "update"), PartyBodies.Update(TestPersonalData.Name("A Person"), isSoleTrader: true), "st-update", ifMatch: "\"1\"", cancellationToken: Ct);
        Assert.Equal((400, "sole_trader_not_applicable"), (update.Status, update.Code));
        CommandReply missing = await _host.PostAsync(PartyBodies.Path(person, "update"), PartyBodies.Update(TestPersonalData.Name("A Person"), isSoleTrader: null), "st-missing", ifMatch: "\"1\"", cancellationToken: Ct);
        Assert.Equal((400, "is_sole_trader_required"), (missing.Status, missing.Code));

        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.ConnectionStringFor("themis_migrator"), Ct);
        await using NpgsqlCommand command = new($"UPDATE kernel.party SET is_sole_trader = true WHERE id = '{person}'", connection);
        PostgresException refused = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync(Ct));
        Assert.Equal(("23514", "ck_party_sole_trader"), (refused.SqlState, refused.ConstraintName));
    }

    // ---- helpers ----------------------------------------------------------------------------------------------------

    private async Task<(int Status, string? Code)> StatusCodeAsync(object body, string key)
    {
        CommandReply reply = await _host.PostAsync(PartyBodies.Parties, body, key, cancellationToken: Ct);
        return (reply.Status, reply.Code);
    }

    private async Task<IReadOnlyList<Guid>> IdsAsync(string path)
    {
        CommandReply reply = await _host.GetAsync(path, cancellationToken: Ct);
        Assert.True(reply.Status == 200, reply.Body);
        return [.. reply.Json!.AsArray().Select(row => row!["id"]!.GetValue<Guid>())];
    }

    private async Task<List<string>> ListAsync(string sql, Guid id)
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.SuperuserConnectionString, Ct);
        await using NpgsqlCommand query = new(sql, connection);
        query.Parameters.AddWithValue("id", id);
        List<string> rows = [];
        await using NpgsqlDataReader reader = await query.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }
}
