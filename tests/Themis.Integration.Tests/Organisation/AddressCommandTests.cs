using Npgsql;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Organisation;
using static Themis.Integration.Tests.Organisation.PartyDetailBodies;

namespace Themis.Integration.Tests.Organisation;

/// <summary>
/// ADDRESS.CREATE, UPDATE and ANONYMISE and the reads end to end (milestone 3 step 3, D-88): one Legal address of a party at a time
/// (R-MD-02), the postal key of the duplicate check (R-MD-01), the refusals by the party's status (R-DOC-01), the erasure of one address
/// (D-66) and the address of a site.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class AddressCommandTests : IAsyncLifetime
{
    private static readonly string[] ShipAndBill = ["ShipTo", "BillTo", "ShipTo"];

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;

    public AddressCommandTests(PostgresFixture db)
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

    private async Task<Guid> PartyAsync(string name, string partyType = "Organisation") =>
        (await PartyBodies.CreateAsync(_host, $"party-{name.Replace(" ", "-", StringComparison.Ordinal)}", PartyBodies.Create(TestPersonalData.Name(name), partyType: partyType), Ct)).Id;

    private Task<CommandReply> CreateAsync(object body, string key) => CreateAddressAsync(_host, body, key, Ct);

    private Task<CommandReply> UpdateAsync(Guid id, long version, object body, string key) => ChangeAsync(_host, AddressesRoute, id, "update", version, body, key, Ct);

    private Task<CommandReply> AnonymiseAsync(Guid id, long version, string key) => ChangeAsync(_host, AddressesRoute, id, "anonymise", version, null, key, Ct);

    private async Task PartyCommandAsync(Guid party, string verb, long version)
    {
        CommandReply reply = await PartyBodies.CommandAsync(_host, party, verb, version, $"{verb}-{party}-{version}", Ct);
        Assert.True(reply.Status == 200, reply.Body);
    }

    // ---- create, update, read ----------------------------------------------------------------------------------------

    [Fact]
    public async Task D_88_D_66_R_AUD_01_CREATE_stores_the_address_with_one_audit_event_of_references_and_one_event_without_a_classified_field_and_the_reads_return_it()
    {
        Guid party = await PartyAsync("Reads");
        string attention = TestPersonalData.Name("Goods in");

        CommandReply created = await CreateAsync(Address(party, ShipAndBill, " 111 22 ", validFrom: "2026-02-01").With("attention", attention).With("region", "  "), "create");
        Guid earlier = await IdAsync(CreateAsync(Address(party), "create-earlier"));

        Assert.True(created.Status == 200, created.Body);
        Assert.Equal("\"1\"", created.ETag);
        Guid id = created.Json!["id"]!.GetValue<Guid>();
        // Each purpose once, in one order; the texts are trimmed and an empty optional one is null.
        Assert.Equal(["BillTo", "ShipTo"], created.Json["purposes"]!.AsArray().Select(purpose => purpose!.GetValue<string>()));
        Assert.Equal((party, attention, "111 22", "2026-02-01", false), (created.Json["partyId"]!.GetValue<Guid>(), created.Json["attention"]!.GetValue<string>(), created.Json["postalCode"]!.GetValue<string>(), created.Json["validFrom"]!.GetValue<string>(), created.Json["isAnonymised"]!.GetValue<bool>()));
        Assert.Null(created.Json["region"]);

        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.audit_event WHERE entity_type = 'Address' AND entity_id = @id", Ct, ("id", id)));
        Assert.Equal(attention, await PartyBodies.ReferencedAsync(_host, "ADDRESS.CREATE", id, "attention", "after", Ct));
        Assert.Equal(Line1, await PartyBodies.ReferencedAsync(_host, "ADDRESS.CREATE", id, "line1", "after", Ct));
        Assert.Equal("111 22", await PartyBodies.ReferencedAsync(_host, "ADDRESS.CREATE", id, "postalCode", "after", Ct));
        Assert.Equal(TestPersonalData.Name("Stockholm"), await PartyBodies.ReferencedAsync(_host, "ADDRESS.CREATE", id, "city", "after", Ct));
        Assert.Equal("BillTo, ShipTo|SE|2026-02-01", await _host.ScalarAsync("SELECT concat_ws('|', changes->'purposes'->>'after', changes->'countryCode'->>'after', changes->'validFrom'->>'after') FROM kernel.audit_event WHERE entity_id = @id", Ct, ("id", id)));
        Assert.Equal("ADDRESS|true", await _host.ScalarAsync("SELECT concat_ws('|', aggregate_type, (company_id IS NULL)::text) FROM kernel.outbox_event WHERE event_type = 'ADDRESS_CREATED' AND aggregate_id = @id", Ct, ("id", id)));
        Assert.Equal(
            ["countryCode", "id", "isAnonymised", "partyId", "purposes", "validFrom", "validTo", "version"],
            (await PartyBodies.PayloadAsync(_host, "ADDRESS_CREATED", id, Ct)).AsObject().Select(member => member.Key).Order(StringComparer.Ordinal));

        CommandReply read = await _host.GetAsync($"{AddressesRoute}/{id}", cancellationToken: Ct);
        CommandReply list = await _host.GetAsync($"{AddressesRoute}?partyId={party}", cancellationToken: Ct);
        CommandReply noParty = await _host.GetAsync($"{AddressesRoute}?partyId={Guid.Empty}", cancellationToken: Ct);
        CommandReply missing = await _host.GetAsync($"{AddressesRoute}/{Guid.NewGuid()}", cancellationToken: Ct);
        Assert.Equal((200, created.Body, "\"1\""), (read.Status, read.Body, read.ETag));
        // Ordered by the first day of validity.
        Assert.Equal([earlier, id], list.Json!.AsArray().Select(row => row!["id"]!.GetValue<Guid>()));
        Assert.Equal((400, "party_required"), (noParty.Status, noParty.Code));
        Assert.Equal((404, "address_not_found"), (missing.Status, missing.Code));
    }

    [Fact]
    public async Task D_88_R_API_02_R_AUD_01_UPDATE_changes_the_address_in_place_on_the_current_version_and_audits_the_changed_fields_only()
    {
        Guid party = await PartyAsync("Updates");
        Guid id = await IdAsync(CreateAsync(Address(party, ShipTo), "create"));
        string moved = TestPersonalData.Name("Lillgatan 2");
        Dictionary<string, object?> body = Address(null, ShipTo, validTo: "2027-01-01").With("line1", moved);

        CommandReply updated = await UpdateAsync(id, 1, body, "update");
        CommandReply stale = await UpdateAsync(id, 1, body, "update-stale");
        CommandReply unversioned = await _host.PostAsync($"{AddressesRoute}/{id}/update", body, "update-428", cancellationToken: Ct);
        CommandReply otherParty = await UpdateAsync(id, 2, body.With("partyId", party), "update-party");
        CommandReply missing = await UpdateAsync(Guid.NewGuid(), 1, body, "update-missing");

        Assert.True(updated.Status == 200, updated.Body);
        Assert.Equal((id, 2L, moved, "2027-01-01"), (updated.Json!["id"]!.GetValue<Guid>(), updated.Json["version"]!.GetValue<long>(), updated.Json["line1"]!.GetValue<string>(), updated.Json["validTo"]!.GetValue<string>()));
        Assert.Equal((412, "version_stale"), (stale.Status, stale.Code));
        Assert.Equal(428, unversioned.Status);
        Assert.Equal((400, "address_party_fixed"), (otherParty.Status, otherParty.Code));
        Assert.Equal((404, "address_not_found"), (missing.Status, missing.Code));
        Assert.Equal("line1,validTo,version", await _host.ScalarAsync("SELECT string_agg(k, ',' ORDER BY k COLLATE \"C\") FROM kernel.audit_event a, jsonb_object_keys(a.changes) k WHERE a.command_name = 'ADDRESS.UPDATE' AND a.entity_id = @id", Ct, ("id", id)));
        Assert.Equal(Line1, await PartyBodies.ReferencedAsync(_host, "ADDRESS.UPDATE", id, "line1", "before", Ct));
        Assert.Equal(moved, await PartyBodies.ReferencedAsync(_host, "ADDRESS.UPDATE", id, "line1", "after", Ct));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE event_type = 'ADDRESS_UPDATED' AND aggregate_id = @id", Ct, ("id", id)));
        // The party record itself does not change with its address.
        Assert.Equal(1L, await _host.ScalarAsync("SELECT version FROM kernel.party WHERE id = @id", Ct, ("id", party)));
    }

    [Theory]
    [InlineData("line1", 201, "line1_too_long")]
    [InlineData("line2", 201, "line2_too_long")]
    [InlineData("attention", 201, "attention_too_long")]
    [InlineData("postalCode", 21, "postal_code_too_long")]
    [InlineData("city", 101, "city_too_long")]
    [InlineData("region", 101, "region_too_long")]
    public async Task D_88_a_text_longer_than_its_column_is_400_on_CREATE_and_UPDATE(string member, int length, string code)
    {
        Dictionary<string, object?> body = Address(null).With(member, new string('x', length));

        CommandReply create = await CreateAsync(body.With("partyId", Milestone1OrganisationFixture.CompanyPartyId), "create");
        CommandReply update = await UpdateAsync(Guid.NewGuid(), 1, body, "update");

        Assert.All([create, update], reply => Assert.Equal((400, code), (reply.Status, reply.Code)));
    }

    [Theory]
    [InlineData("purposes", null, "purposes_required")]
    [InlineData("line1", " ", "line1_required")]
    [InlineData("postalCode", " ", "postal_code_required")]
    [InlineData("city", " ", "city_required")]
    [InlineData("validFrom", null, "valid_from_required")]
    [InlineData("validFrom", "0001-01-01", "date_out_of_range")]
    [InlineData("validTo", "2026-01-01", "valid_to_not_after_valid_from")]
    [InlineData("overrideDuplicate", true, "reason_required")]
    [InlineData("overrideReason", "Because ZPD8", "override_reason_without_override")]
    public async Task D_88_R_TIME_01_a_missing_or_wrong_member_is_400_on_CREATE_and_UPDATE_before_anything_is_read(string member, object? value, string code)
    {
        Dictionary<string, object?> body = Address(null).With(member, value);

        CommandReply create = await CreateAsync(body.With("partyId", Guid.NewGuid()), "create");
        CommandReply update = await UpdateAsync(Guid.NewGuid(), 1, body, "update");

        Assert.All([create, update], reply => Assert.Equal((400, code), (reply.Status, reply.Code)));
        Assert.Equal(0L, await _host.CountAsync("kernel.address", Ct));
    }

    [Fact]
    public async Task R_DOC_01_D_88_an_Inactive_and_an_anonymised_party_take_no_CREATE_or_UPDATE_and_a_Blocked_one_takes_both()
    {
        Guid person = await PartyAsync("Status", "Person");
        Guid id = await IdAsync(CreateAsync(Address(person, ShipTo), "create"));

        await PartyCommandAsync(person, "block", 1);
        CommandReply blockedCreate = await CreateAsync(Address(person, ShipTo), "blocked-create");
        CommandReply blockedUpdate = await UpdateAsync(id, 1, Address(null, ShipTo, "222 33"), "blocked-update");
        await PartyCommandAsync(person, "deactivate", 2);
        CommandReply inactiveCreate = await CreateAsync(Address(person, ShipTo), "inactive-create");
        CommandReply inactiveUpdate = await UpdateAsync(id, 2, Address(null, ShipTo), "inactive-update");
        await PartyCommandAsync(person, "anonymise", 3);
        CommandReply anonymisedCreate = await CreateAsync(Address(person, ShipTo), "anonymised-create");
        CommandReply unknown = await CreateAsync(Address(Guid.NewGuid(), ShipTo), "unknown-create");

        Assert.All([blockedCreate, blockedUpdate], reply => Assert.True(reply.Status == 200, reply.Body));
        Assert.All([inactiveCreate, inactiveUpdate], reply => Assert.Equal((422, "R-DOC-01", "party_inactive"), (reply.Status, reply.RuleId, reply.Code)));
        Assert.Equal((422, "R-DOC-01", "party_anonymised"), (anonymisedCreate.Status, anonymisedCreate.RuleId, anonymisedCreate.Code));
        Assert.Equal((400, "party_unknown"), (unknown.Status, unknown.Code));
    }

    [Fact]
    public async Task R_SEC_01_D_88_a_user_without_the_permissions_is_refused_every_address_command_and_read()
    {
        Guid party = await PartyAsync("Permissions");
        Guid id = await IdAsync(CreateAsync(Address(party, ShipTo, validTo: "2027-01-01"), "create"));
        string clerk = TestUsers.ClerkSubject;

        CommandReply[] refused =
        [
            await _host.PostAsync(AddressesRoute, Address(party, ShipTo), "clerk-create", subject: clerk, cancellationToken: Ct),
            await _host.PostAsync($"{AddressesRoute}/{id}/update", Address(null, ShipTo), "clerk-update", ifMatch: "\"1\"", subject: clerk, cancellationToken: Ct),
            await _host.PostAsync($"{AddressesRoute}/{id}/anonymise", null, "clerk-anonymise", ifMatch: "\"1\"", subject: clerk, cancellationToken: Ct),
            await _host.GetAsync($"{AddressesRoute}/{id}", subject: clerk, cancellationToken: Ct),
            await _host.GetAsync($"{AddressesRoute}?partyId={party}", subject: clerk, cancellationToken: Ct),
        ];

        Assert.All(refused, reply => Assert.Equal(403, reply.Status));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.address WHERE version = 1 AND NOT is_anonymised", Ct));
    }

    // ---- R-MD-02: one Legal address at a time --------------------------------------------------------------------------

    [Fact]
    public async Task R_MD_02_D_88_a_party_has_one_Legal_address_at_a_time_with_the_end_day_free_and_any_number_of_others()
    {
        Guid party = await PartyAsync("Overlap");
        Guid other = await PartyAsync("Overlap Other");
        Guid first = await IdAsync(CreateAsync(Address(party, validTo: "2027-01-01"), "first"));

        CommandReply lastDay = await CreateAsync(Address(party, validFrom: "2026-12-31"), "last-day");
        Guid second = await IdAsync(CreateAsync(Address(party, validFrom: "2027-01-01"), "second"));
        CommandReply extended = await UpdateAsync(first, 1, Address(null, validTo: "2027-01-02"), "extended");
        CommandReply itself = await UpdateAsync(first, 1, Address(null, validTo: "2026-06-01"), "itself");
        Guid shipping = await IdAsync(CreateAsync(Address(party, ShipTo), "shipping"));
        CommandReply becomesLegal = await UpdateAsync(shipping, 1, Address(null, Legal), "becomes-legal");
        CommandReply otherParty = await CreateAsync(Address(other), "other-party");

        Assert.All([lastDay, extended, becomesLegal], reply => Assert.Equal((422, "R-MD-02", "legal_address_overlap"), (reply.Status, reply.RuleId, reply.Code)));
        Assert.Contains(first.ToString(), lastDay.Body, StringComparison.Ordinal);
        Assert.Contains(second.ToString(), extended.Body, StringComparison.Ordinal);
        Assert.All([itself, otherParty], reply => Assert.True(reply.Status == 200, reply.Body));
    }

    [Theory]
    [InlineData("2026-12-31", null, "23P01", "ex_address_legal_no_overlap")]
    [InlineData("2027-01-01", "2027-01-01", "23514", "ck_address_validity")]
    [InlineData("-infinity", "2026-01-01", "23514", "ck_address_validity")]
    public async Task R_MD_02_D_88_the_database_itself_refuses_an_overlapping_Legal_address_and_an_empty_or_infinite_validity(string from, string? to, string state, string constraint)
    {
        Guid party = await PartyAsync("Constraint");
        await IdAsync(CreateAsync(Address(party, validTo: "2027-01-01"), "first"));

        PostgresException refused = await Assert.ThrowsAsync<PostgresException>(() => _db.ExecuteAsMigratorAsync(
            "INSERT INTO kernel.address (id, party_id, is_legal, is_bill_to, is_ship_to, line1, postal_code, city, country_code, valid_from, valid_to, created_at, created_by, updated_at, updated_by) " +
            $"VALUES (gen_random_uuid(), '{party}', true, false, false, '{Line1}', '1', 'X', 'SE', '{from}', {(to is null ? "NULL" : $"'{to}'")}, now(), gen_random_uuid(), now(), gen_random_uuid())", Ct));

        Assert.Equal((state, constraint), (refused.SqlState, refused.ConstraintName));
    }

    // ---- R-MD-01: the postal key ---------------------------------------------------------------------------------------

    [Fact]
    public async Task R_MD_01_D_88_the_postal_key_is_that_of_the_Legal_address_with_the_latest_start_and_goes_with_it()
    {
        Guid party = await PartyAsync("Postal Key");
        Guid shipping = await IdAsync(CreateAsync(Address(party, ShipTo, "999 99"), "shipping"));
        Assert.Null(await PostalKeyAsync(_host, party, Ct));

        Guid current = await IdAsync(CreateAsync(Address(party, postalCode: "se-111 22", validTo: "2027-01-01"), "current"));
        Assert.Equal("SE11122", await PostalKeyAsync(_host, party, Ct));
        Guid next = await IdAsync(CreateAsync(Address(party, postalCode: "333 44", validFrom: "2027-01-01"), "next"));
        Assert.Equal("33344", await PostalKeyAsync(_host, party, Ct));
        // A change of the earlier one leaves the key.
        Assert.Equal(200, (await UpdateAsync(current, 1, Address(null, postalCode: "555 66", validTo: "2027-01-01"), "current-moved")).Status);
        Assert.Equal("33344", await PostalKeyAsync(_host, party, Ct));
        // The latest one stops being Legal: the one before it counts again.
        Assert.Equal(200, (await UpdateAsync(next, 1, Address(null, ShipTo, "333 44", "2027-01-01"), "next-not-legal")).Status);
        Assert.Equal("55566", await PostalKeyAsync(_host, party, Ct));
        Assert.Equal(200, (await UpdateAsync(current, 2, Address(null, ShipTo, "555 66"), "current-not-legal")).Status);
        Assert.Null(await PostalKeyAsync(_host, party, Ct));
        // No letter and no digit: no key.
        Assert.Equal(200, (await UpdateAsync(shipping, 1, Address(null, Legal, "- -"), "no-key")).Status);
        Assert.Null(await PostalKeyAsync(_host, party, Ct));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT version FROM kernel.party WHERE id = @id", Ct, ("id", party)));
    }

    [Fact]
    public async Task R_MD_01_D_88_a_name_matches_only_with_an_equal_postal_key_or_none_on_either_side_and_an_address_that_makes_the_match_is_refused()
    {
        string shared = TestPersonalData.Name("Twin Trading");
        Guid first = await PartyAsync("Twin Trading");
        Guid second = await PartyAsync("Other Twin");
        await IdAsync(CreateAsync(Address(first, postalCode: "111 22"), "first"));

        // The second party has no postal key yet, so the name alone matches.
        CommandReply noKey = await _host.PostAsync(PartyBodies.Path(second, "update"), PartyBodies.Update(shared), "rename-no-key", ifMatch: "\"1\"", cancellationToken: Ct);
        Guid address = await IdAsync(CreateAsync(Address(second, postalCode: "333 44"), "second"));
        CommandReply otherKey = await _host.PostAsync(PartyBodies.Path(second, "update"), PartyBodies.Update(shared), "rename-other-key", ifMatch: "\"1\"", cancellationToken: Ct);
        // A new party has no address, so it matches both.
        CommandReply create = await _host.PostAsync(PartyBodies.Parties, PartyBodies.Create(shared), "create-third", cancellationToken: Ct);
        CommandReply sameKey = await UpdateAsync(address, 1, Address(null, postalCode: "11122"), "same-key");
        CommandReply noKeyLeft = await UpdateAsync(address, 1, Address(null, ShipTo, "333 44"), "no-key-left");
        // The postal key stays: no check, although the first party still has the same name.
        CommandReply unchanged = await UpdateAsync(address, 1, Address(null, postalCode: "333-44"), "unchanged");

        Assert.Equal((422, "R-MD-01", "duplicate_party"), (noKey.Status, noKey.RuleId, noKey.Code));
        Assert.True(otherKey.Status == 200, otherKey.Body);
        Assert.Equal((422, "duplicate_party"), (create.Status, create.Code));
        Assert.Equal(2, PartyBodies.Matches(create)!.Split(',').Length);
        Assert.All([sameKey, noKeyLeft], reply => Assert.Equal((422, "R-MD-01", "duplicate_party"), (reply.Status, reply.RuleId, reply.Code)));
        Assert.EndsWith($":{first}", PartyBodies.Matches(sameKey), StringComparison.Ordinal);
        Assert.True(unchanged.Status == 200, unchanged.Body);
        Assert.Equal("33344", await PostalKeyAsync(_host, second, Ct));
    }

    [Fact]
    public async Task R_MD_01_R_SEC_01_D_88_an_address_command_passes_the_match_with_PARTY_OVERRIDE_DUPLICATE_and_a_reason_kept_as_a_reference()
    {
        string reason = TestPersonalData.Name("Two firms in one house");
        Guid first = await PartyAsync("House");
        Guid second = await PartyAsync("House Two");
        await IdAsync(CreateAsync(Address(first), "first"));
        await IdAsync(CreateAsync(Address(second, postalCode: "333 44", validTo: "2026-06-01"), "second"));
        CommandReply renamed = await _host.PostAsync(PartyBodies.Path(second, "update"), PartyBodies.Update(TestPersonalData.Name("House")), "rename", ifMatch: "\"1\"", cancellationToken: Ct);
        Assert.True(renamed.Status == 200, renamed.Body);
        Dictionary<string, object?> body = Address(second, validFrom: "2026-06-01", overrideDuplicate: true, overrideReason: reason);

        CommandReply forbidden = await CreateAsync(body, "forbidden");
        await using PartyOverriders overriders = await PartyOverriders.GrantAsync(_db, Ct);
        CommandReply tooLong = await CreateAsync(body.With("overrideReason", new string('x', 501) + TestPersonalData.Sentinel), "too-long");
        CommandReply passed = await CreateAsync(body, "passed");

        Assert.Equal((403, "override_not_permitted"), (forbidden.Status, forbidden.Code));
        Assert.Equal((400, "reason_too_long"), (tooLong.Status, tooLong.Code));
        Assert.True(passed.Status == 200, passed.Body);
        Guid id = passed.Json!["id"]!.GetValue<Guid>();
        Assert.Equal(reason, await PartyBodies.ReferencedAsync(_host, "ADDRESS.CREATE", id, "duplicateOverrideReason", "after", Ct));
        Assert.Equal(await _host.ScalarAsync("SELECT party_number FROM kernel.party WHERE id = @id", Ct, ("id", first)), await _host.ScalarAsync("SELECT changes->'duplicateOverride'->>'after' FROM kernel.audit_event WHERE entity_id = @id", Ct, ("id", id)));
    }

    // ---- ANONYMISE -----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task R_MD_03_D_66_D_88_ANONYMISE_erases_one_ended_address_with_every_kept_value_and_leaves_the_audit_event_and_its_period()
    {
        Guid party = await PartyAsync("Erased Address");
        Guid id = await IdAsync(CreateAsync(Address(party, validTo: "2026-06-01").With("attention", TestPersonalData.Name("Kim Berg")), "create"));
        Guid current = await IdAsync(CreateAsync(Address(party, postalCode: "333 44", validFrom: "2026-06-01"), "current"));

        CommandReply open = await AnonymiseAsync(current, 1, "open");
        // An end in the future is an end: no rule depends on today (R-TIME-01).
        Assert.Equal(200, (await UpdateAsync(current, 1, Address(null, postalCode: "333 44", validFrom: "2026-06-01", validTo: "2099-01-01"), "end-current")).Status);
        await PartyCommandAsync(party, "deactivate", 1);
        CommandReply future = await AnonymiseAsync(current, 2, "future");
        Assert.True(future.Status == 200, future.Body);
        // The one Legal address left gives the key again, without a check.
        Assert.Equal("11122", await PostalKeyAsync(_host, party, Ct));
        CommandReply stale = await AnonymiseAsync(id, 7, "stale");
        CommandReply erased = await AnonymiseAsync(id, 1, "erase");

        Assert.Equal((422, "R-DOC-01", "address_not_ended"), (open.Status, open.RuleId, open.Code));
        Assert.Equal((412, "version_stale"), (stale.Status, stale.Code));
        Assert.True(erased.Status == 200, erased.Body);
        Assert.Equal((Addresses.AnonymisedText, true, 2L, "2026-01-01", "2026-06-01"), (erased.Json!["line1"]!.GetValue<string>(), erased.Json["isAnonymised"]!.GetValue<bool>(), erased.Json["version"]!.GetValue<long>(), erased.Json["validFrom"]!.GetValue<string>(), erased.Json["validTo"]!.GetValue<string>()));
        Assert.Null(erased.Json["attention"]);
        Assert.Null(await PostalKeyAsync(_host, party, Ct));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.personal_data_value WHERE entity_type = 'Address' AND (value IS NOT NULL OR erased_at IS NULL)", Ct));
        Assert.Equal(4L, await _host.ScalarAsync("SELECT count(*) FROM kernel.personal_data_value WHERE entity_type = 'Address' AND entity_id = @id", Ct, ("id", id)));
        Assert.Equal("True|attention,line1,postalCode,city", await _host.ScalarAsync("SELECT concat_ws('|', changes->'isAnonymised'->>'after', changes->'erasedFields'->>'after') FROM kernel.audit_event WHERE command_name = 'ADDRESS.ANONYMISE' AND entity_id = @id", Ct, ("id", id)));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE event_type = 'ADDRESS_ANONYMISED' AND aggregate_id = @id", Ct, ("id", id)));

        // R-DOC-01: afterwards the address can only be read, and its period stays taken (R-MD-02).
        await PartyCommandAsync(party, "reactivate", 2);
        CommandReply again = await AnonymiseAsync(id, 2, "again");
        CommandReply update = await UpdateAsync(id, 2, Address(null), "update-erased");
        CommandReply overlapping = await CreateAsync(Address(party, validTo: "2026-06-01"), "overlapping");
        Assert.All([again, update], reply => Assert.Equal((422, "R-DOC-01", "address_anonymised"), (reply.Status, reply.RuleId, reply.Code)));
        Assert.Equal((422, "legal_address_overlap"), (overlapping.Status, overlapping.Code));
        Assert.Equal(200, (await _host.GetAsync($"{AddressesRoute}/{id}", cancellationToken: Ct)).Status);
        Assert.Equal((404, "address_not_found"), await StatusCodeAsync(AnonymiseAsync(Guid.NewGuid(), 1, "missing")));
    }

    [Fact]
    public async Task R_MD_03_D_66_D_88_PARTY_ANONYMISE_erases_every_address_and_contact_of_the_party_each_with_its_own_audit_event_and_event()
    {
        Guid person = await PartyAsync("Erased Person", "Person");
        Guid other = await PartyAsync("Untouched", "Person");
        Guid legal = await IdAsync(CreateAsync(Address(person), "legal"));
        Guid shipping = await IdAsync(CreateAsync(Address(person, ShipTo, validTo: "2026-06-01"), "shipping"));
        Guid contact = await IdAsync(CreateContactAsync(_host, Contact(person, jobTitle: TestPersonalData.Name("Buyer")), "contact", Ct));
        Guid otherAddress = await IdAsync(CreateAsync(Address(other, postalCode: "333 44"), "other"));
        Guid otherContact = await IdAsync(CreateContactAsync(_host, Contact(other), "other-contact", Ct));
        Assert.Equal(200, (await AnonymiseAsync(shipping, 1, "shipping-erased")).Status);
        await PartyCommandAsync(person, "deactivate", 1);

        CommandReply anonymised = await PartyBodies.CommandAsync(_host, person, "anonymise", 2, "anonymise", Ct);

        Assert.True(anonymised.Status == 200, anonymised.Body);
        Assert.Null(await PostalKeyAsync(_host, person, Ct));
        Assert.Equal(2L, await _host.ScalarAsync("SELECT count(*) FROM kernel.address WHERE party_id = @id AND is_anonymised AND version = 2", Ct, ("id", person)));
        Assert.Equal("Anonymised contact|Inactive|2", await _host.ScalarAsync("SELECT concat_ws('|', name, status, version) FROM kernel.contact WHERE id = @id AND is_anonymised", Ct, ("id", contact)));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.personal_data_value WHERE entity_id = ANY(@ids) AND (value IS NOT NULL OR erased_at IS NULL)", Ct, ("ids", new[] { person, legal, shipping, contact })));
        // One event for each record the command erased, and the party's own; the address that was already erased has none.
        Assert.Equal("Address,Contact,Party", await _host.ScalarAsync("SELECT string_agg(entity_type, ',' ORDER BY entity_type) FROM kernel.audit_event WHERE command_name = 'PARTY.ANONYMISE'", Ct));
        Assert.Equal("name,jobTitle|Active|Inactive", await _host.ScalarAsync("SELECT concat_ws('|', changes->'erasedFields'->>'after', changes->'status'->>'before', changes->'status'->>'after') FROM kernel.audit_event WHERE command_name = 'PARTY.ANONYMISE' AND entity_id = @id", Ct, ("id", contact)));
        Assert.Equal("ADDRESS_ANONYMISED,CONTACT_ANONYMISED,PARTY_ANONYMISED", await _host.ScalarAsync("SELECT string_agg(event_type, ',' ORDER BY event_type) FROM kernel.outbox_event WHERE command_name = 'PARTY.ANONYMISE'", Ct));
        // Another party keeps its own.
        Assert.Equal(Line1, await PartyBodies.ReferencedAsync(_host, "ADDRESS.CREATE", otherAddress, "line1", "after", Ct));
        Assert.Equal(ContactName, await PartyBodies.ReferencedAsync(_host, "CONTACT.CREATE", otherContact, "name", "after", Ct));
        Assert.Equal("33344", await PostalKeyAsync(_host, other, Ct));
    }

    [Fact]
    public async Task R_MD_03_D_66_D_88_the_database_itself_refuses_an_anonymised_address_or_contact_that_still_holds_a_value()
    {
        Guid party = await PartyAsync("Checks");
        Guid address = await IdAsync(CreateAsync(Address(party), "address"));
        Guid contact = await IdAsync(CreateContactAsync(_host, Contact(party), "contact", Ct));

        PostgresException onAddress = await Assert.ThrowsAsync<PostgresException>(() => _db.ExecuteAsMigratorAsync($"UPDATE kernel.address SET is_anonymised = true WHERE id = '{address}'", Ct));
        PostgresException onContact = await Assert.ThrowsAsync<PostgresException>(() => _db.ExecuteAsMigratorAsync($"UPDATE kernel.contact SET is_anonymised = true, status = 'Inactive' WHERE id = '{contact}'", Ct));

        Assert.Equal(("ck_address_anonymised", "ck_contact_anonymised"), (onAddress.ConstraintName, onContact.ConstraintName));
    }

    // ---- the address of a site -----------------------------------------------------------------------------------------

    [Fact]
    public async Task D_88_a_site_takes_an_address_of_its_companys_own_party_only_and_SITE_UPDATE_without_one_clears_it()
    {
        Guid company = Milestone1OrganisationFixture.CompanyId;
        Guid own = await IdAsync(CreateAsync(Address(Milestone1OrganisationFixture.CompanyPartyId, ShipTo), "own"));
        Guid foreign = await IdAsync(CreateAsync(Address(await PartyAsync("Foreign"), ShipTo), "foreign"));
        Task<CommandReply> Create(string code, Guid address) => _host.PostAsync(OrganisationBodies.Sites, new { companyId = company, code, name = code, addressId = address }, $"site-{code}", cancellationToken: Ct);
        Task<CommandReply> Update(Guid site, long version, Guid? address, string key) => _host.PostAsync(OrganisationBodies.SiteUpdate(site), new { name = "Renamed", addressId = address }, key, ifMatch: $"\"{version}\"", cancellationToken: Ct);

        CommandReply created = await Create("NORTH", own);
        Assert.True(created.Status == 200, created.Body);
        Guid site = created.Json!["id"]!.GetValue<Guid>();
        CommandReply unknownCreate = await Create("EAST", Guid.NewGuid());
        CommandReply foreignCreate = await Create("WEST", foreign);
        CommandReply unknownUpdate = await Update(site, 1, Guid.NewGuid(), "unknown");
        CommandReply foreignUpdate = await Update(site, 1, foreign, "foreign-update");
        CommandReply cleared = await Update(site, 1, null, "cleared");
        CommandReply set = await Update(site, 2, own, "set");

        Assert.Equal(own, created.Json["addressId"]!.GetValue<Guid>());
        Assert.All([unknownCreate, unknownUpdate], reply => Assert.Equal((400, "address_unknown"), (reply.Status, reply.Code)));
        Assert.All([foreignCreate, foreignUpdate], reply => Assert.Equal((400, "address_other_party"), (reply.Status, reply.Code)));
        Assert.True(cleared.Status == 200, cleared.Body);
        Assert.Null(cleared.Json!["addressId"]);
        Assert.Equal((200, own), (set.Status, set.Json!["addressId"]!.GetValue<Guid>()));
        Assert.Equal(own.ToString(), await _host.ScalarAsync("SELECT changes->'addressId'->>'after' FROM kernel.audit_event WHERE command_name = 'SITE.CREATE'", Ct));
        CommandReply read = await _host.GetAsync($"{OrganisationBodies.Companies}/{company}/sites/{site}", cancellationToken: Ct);
        Assert.Equal(set.Body, read.Body);
    }

    [Fact]
    public async Task R_DOC_01_D_88_an_address_a_site_names_is_not_anonymised_and_an_anonymised_one_is_not_named()
    {
        Guid address = await IdAsync(CreateAsync(Address(Milestone1OrganisationFixture.CompanyPartyId, ShipTo, validTo: "2027-01-01"), "own"));
        Guid site = Milestone1OrganisationFixture.SiteId;
        Task<CommandReply> Update(long version, Guid? named, string key) => _host.PostAsync(OrganisationBodies.SiteUpdate(site), new { name = "Main site", addressId = named }, key, ifMatch: $"\"{version}\"", cancellationToken: Ct);
        Assert.Equal(200, (await Update(1, address, "named")).Status);

        CommandReply inUse = await AnonymiseAsync(address, 1, "in-use");
        Assert.Equal(200, (await Update(2, null, "released")).Status);
        CommandReply erased = await AnonymiseAsync(address, 1, "erased");
        CommandReply update = await Update(3, address, "again");
        CommandReply create = await _host.PostAsync(OrganisationBodies.Sites, new { companyId = Milestone1OrganisationFixture.CompanyId, code = "NORTH", name = "North", addressId = address }, "create", cancellationToken: Ct);

        Assert.Equal((422, "R-DOC-01", "address_in_use"), (inUse.Status, inUse.RuleId, inUse.Code));
        Assert.Contains("SE01/MAIN", inUse.Body, StringComparison.Ordinal);
        Assert.True(erased.Status == 200, erased.Body);
        Assert.All([update, create], reply => Assert.Equal((422, "R-DOC-01", "address_anonymised"), (reply.Status, reply.RuleId, reply.Code)));
    }

    private static async Task<(int Status, string? Code)> StatusCodeAsync(Task<CommandReply> reply)
    {
        CommandReply answer = await reply;
        return (answer.Status, answer.Code);
    }
}
