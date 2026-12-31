using System.Text.Json.Nodes;
using Npgsql;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Organisation;
using static Themis.Integration.Tests.Organisation.PartyDetailBodies;

namespace Themis.Integration.Tests.Organisation;

/// <summary>
/// The six party role commands and the reads end to end (milestone 3 step 3, release 3-2; P33-7, P33-8, D-88), the refusals by the status of
/// the party and the company, and what a role means for PARTY.DEACTIVATE, PARTY.ANONYMISE and ADDRESS.ANONYMISE.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class PartyRoleCommandTests : IAsyncLifetime
{
    private static readonly Guid Se01 = Milestone1OrganisationFixture.CompanyId;
    private static readonly string[] BillAndShip = ["BillTo", "ShipTo"];
    private static readonly string[] BillTo = ["BillTo"];

    /// <summary>Free text, so classified (D-88): it carries the sentinel.</summary>
    private static readonly string Place = TestPersonalData.Name("Port of Oslo");

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;

    public PartyRoleCommandTests(PostgresFixture db)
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

    private Task<CommandReply> CreateAsync(object body, string key) => PartyRoleBodies.CreateAsync(_host, body, key, Ct);

    private Task<CommandReply> CommandAsync(Guid id, string verb, long version, string key, object? body = null) => PartyRoleBodies.CommandAsync(_host, id, verb, version, key, Ct, body);

    private Task<TestSupplier> SupplierAsync(string name, string partyType = "Organisation") => PartyRoleBodies.SupplierAsync(_host, name, Ct, partyType: partyType);

    private Task<Guid> AddressAsync(Guid party, string[] purposes, string key, string? validTo = null) => IdAsync(CreateAddressAsync(_host, Address(party, purposes, validTo: validTo), key, Ct));

    private static void AssertRule(CommandReply reply, string code, string rule = "R-DOC-01") => Assert.Equal((422, rule, code), (reply.Status, reply.RuleId, reply.Code));

    private static string Text(JsonNode? node) => node?.ToString() ?? "-";

    // ---- the role -------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task P33_7_D_88_R_AUD_01_CREATE_stores_every_attribute_and_the_answer_the_reads_the_event_and_the_audit_record_have_them()
    {
        Guid terms = await PartyRoleBodies.TermsAsync(_host, Ct);
        Guid party = await PartyRoleBodies.PartyAsync(_host, "Full Supplier", Ct);
        Guid address = await AddressAsync(party, BillAndShip, "address");
        Dictionary<string, object?> body = PartyRoleBodies.Create(party, terms).With("currency", "EUR").With("partyPostingGroup", "EU").With("vatStatus", "NotRegistered").With("incoterm", "DAP").With("incotermPlace", $"  {Place} ")
            .With("defaultBillToAddressId", address).With("defaultShipToAddressId", address).With("overDeliveryTolerancePct", "12.5000").With("validTo", "2027-01-01");

        CommandReply created = await CreateAsync(body, "create");

        Assert.True(created.Status == 200, created.Body);
        Guid id = created.Json!["id"]!.GetValue<Guid>();
        Dictionary<string, string> expected = new(StringComparer.Ordinal)
        {
            ["id"] = id.ToString(),
            ["partyId"] = party.ToString(),
            ["companyId"] = Se01.ToString(),
            ["roleType"] = "Supplier",
            ["status"] = "Active",
            ["currency"] = "EUR",
            ["paymentTermsId"] = terms.ToString(),
            ["partyPostingGroup"] = "EU",
            ["vatStatus"] = "NotRegistered",
            ["incoterm"] = "DAP",
            ["incotermPlace"] = Place,
            ["defaultBillToAddressId"] = address.ToString(),
            ["defaultShipToAddressId"] = address.ToString(),
            ["completeDeliveryOnly"] = "false",
            ["overDeliveryTolerancePct"] = "12.5",
            ["validFrom"] = "2026-01-01",
            ["validTo"] = "2027-01-01",
            ["version"] = "1",
        };
        Assert.Equal(expected, created.Json.AsObject().ToDictionary(member => member.Key, member => Text(member.Value), StringComparer.Ordinal));

        CommandReply read = await _host.GetAsync(PartyRoleBodies.Read(Se01, id), cancellationToken: Ct);
        Assert.Equal((200, created.Body, "\"1\""), (read.Status, read.Body, read.ETag));

        // The payload has no classified field; the company is in the envelope (D-44, D-50, D-66).
        Assert.Equal($"PARTY_ROLE|{Se01}|1", await _host.ScalarAsync("SELECT concat_ws('|', aggregate_type, company_id, schema_version) FROM kernel.outbox_event WHERE event_type = 'PARTY_ROLE_CREATED' AND aggregate_id = @id", Ct, ("id", id)));
        JsonObject payload = (await PartyBodies.PayloadAsync(_host, "PARTY_ROLE_CREATED", id, Ct)).AsObject();
        Assert.Equal(expected.Where(member => member.Key != "incotermPlace").OrderBy(member => member.Key, StringComparer.Ordinal), payload.ToDictionary(member => member.Key, member => Text(member.Value), StringComparer.Ordinal).OrderBy(member => member.Key, StringComparer.Ordinal));

        JsonObject changes = JsonNode.Parse((string)(await _host.ScalarAsync("SELECT changes::text FROM kernel.audit_event WHERE command_name = 'PARTY_ROLE.CREATE' AND entity_type = 'PartyRole' AND entity_id = @id", Ct, ("id", id)))!)!.AsObject();
        Assert.Equal(expected.Keys.Where(field => field != "id").Order(StringComparer.Ordinal), changes.Select(change => change.Key).Order(StringComparer.Ordinal));
        Assert.All(changes.Where(change => change.Key is not ("completeDeliveryOnly" or "incotermPlace")), change => Assert.Equal(expected[change.Key], change.Value!["after"]!.ToString()));
        Assert.Equal("False", changes["completeDeliveryOnly"]!["after"]!.ToString());
        // D-66: the place is a reference.
        Assert.Equal(Place, await PartyBodies.ReferencedAsync(_host, "PARTY_ROLE.CREATE", id, "incotermPlace", "after", Ct));
    }

    [Fact]
    public async Task P33_7_D_88_a_role_with_the_required_members_only_has_empty_options_and_a_tolerance_of_0()
    {
        TestSupplier supplier = await SupplierAsync("Bare Supplier");

        CommandReply read = await _host.GetAsync(PartyRoleBodies.Read(Se01, supplier.Role), cancellationToken: Ct);

        Assert.All(["incoterm", "incotermPlace", "defaultBillToAddressId", "defaultShipToAddressId", "validTo"], member => Assert.Null(read.Json![member]));
        Assert.Equal(("false", "0"), (Text(read.Json!["completeDeliveryOnly"]), Text(read.Json["overDeliveryTolerancePct"])));
    }

    [Theory]
    [InlineData("overDeliveryTolerancePct", "-0.0001", "over_delivery_tolerance_out_of_range")]
    [InlineData("overDeliveryTolerancePct", "100.0001", "over_delivery_tolerance_out_of_range")]
    [InlineData("overDeliveryTolerancePct", "1.00001", "value_out_of_range")]
    [InlineData("completeDeliveryOnly", true, "complete_delivery_not_supported")]
    [InlineData("incotermPlace", 101, "incoterm_place_too_long")]
    [InlineData("validTo", "2026-01-01", "valid_to_not_after_valid_from")]
    [InlineData("validFrom", "0001-01-01", "date_out_of_range")]
    [InlineData("incoterm", "DDU", "incoterm_unknown")]
    [InlineData("incoterm", "dap", "incoterm_unknown")]
    [InlineData("partyPostingGroup", "Export", "request_body_invalid")]
    public async Task P33_7_D_88_R_MON_01_a_member_out_of_range_is_400_on_CREATE_and_UPDATE(string member, object value, string code)
    {
        Dictionary<string, object?> body = PartyRoleBodies.Fields(Guid.NewGuid()).With(member, value is int length ? new string('x', length) : value);

        CommandReply create = await CreateAsync(body.With("companyId", Se01).With("partyId", Guid.NewGuid()).With("roleType", "Supplier"), "create");
        CommandReply update = await CommandAsync((await SupplierAsync("Shape")).Role, "update", 1, "update", body);

        Assert.All([create, update], reply => Assert.Equal(400, reply.Status));
        Assert.All([create, update], reply => Assert.Contains(code, reply.Body, StringComparison.Ordinal));
        // The refusal of a value outside a list names the member (D-77).
        Assert.True(code != "request_body_invalid" || create.Body.Contains(member, StringComparison.Ordinal), create.Body);
    }

    [Fact]
    public async Task P33_7_D_88_the_tolerance_takes_0_and_100_and_every_Incoterm_code_is_stored()
    {
        TestSupplier supplier = await SupplierAsync("Bounds");
        Dictionary<string, object?> body = PartyRoleBodies.Fields(supplier.Terms);
        long version = 1;
        foreach (string code in new[] { "EXW", "FCA", "CPT", "CIP", "DAP", "DPU", "DDP", "FAS", "FOB", "CFR", "CIF" })
        {
            CommandReply reply = await CommandAsync(supplier.Role, "update", version++, "incoterm-" + code, body.With("incoterm", code).With("overDeliveryTolerancePct", version % 2 == 0 ? "100" : "0"));
            Assert.True(reply.Status == 200, reply.Body);
            Assert.Equal(code, await _host.ScalarAsync("SELECT incoterm FROM kernel.party_role WHERE id = @id", Ct, ("id", supplier.Role)));
        }
    }

    [Theory]
    [InlineData("Customer")]
    [InlineData("Carrier")]
    public async Task D_88_only_the_role_type_Supplier_is_accepted(string roleType)
    {
        CommandReply reply = await CreateAsync(PartyRoleBodies.Create(Guid.NewGuid(), Guid.NewGuid()).With("roleType", roleType), "create");

        Assert.Equal((400, "role_type_not_supported"), (reply.Status, reply.Code));
    }

    [Fact]
    public async Task P33_7_D_88_a_reference_that_does_not_exist_or_does_not_fit_is_400_and_an_anonymised_address_is_422()
    {
        TestSupplier supplier = await SupplierAsync("References");
        Guid party = await PartyRoleBodies.PartyAsync(_host, "New Reference", Ct);
        Guid other = await AddressAsync(supplier.Party, BillAndShip, "other");
        Guid billOnly = await AddressAsync(party, BillTo, "bill");
        Guid shipOnly = await AddressAsync(party, ShipTo, "ship");
        Guid erased = await AddressAsync(party, BillAndShip, "erased", "2026-06-01");
        Assert.Equal(200, (await ChangeAsync(_host, AddressesRoute, erased, "anonymise", 1, null, "erase", Ct)).Status);
        Dictionary<string, object?> body = PartyRoleBodies.Create(party, supplier.Terms);
        int attempt = 0;
        foreach ((string member, object value, string code) in new (string, object, string)[]
        {
            ("partyId", Guid.NewGuid(), "party_unknown"),
            ("currency", "XXX", "currency_unknown"),
            ("paymentTermsId", Guid.NewGuid(), "payment_terms_unknown"),
            ("defaultBillToAddressId", Guid.NewGuid(), "default_bill_to_address_unknown"),
            ("defaultShipToAddressId", other, "default_ship_to_address_unknown"),
            ("defaultBillToAddressId", shipOnly, "default_bill_to_address_purpose"),
            ("defaultShipToAddressId", billOnly, "default_ship_to_address_purpose"),
        })
        {
            CommandReply reply = await CreateAsync(body.With(member, value), $"reference-{attempt++}");
            Assert.Equal((400, code, member), (reply.Status, reply.Code, reply.Json!["errors"]![0]!["details"]!["field"]!.GetValue<string>()));
        }

        AssertRule(await CreateAsync(body.With("defaultShipToAddressId", erased), "anonymised"), "address_anonymised");
        // UPDATE runs the same checks on what it changes.
        CommandReply update = await CommandAsync(supplier.Role, "update", 1, "update-currency", PartyRoleBodies.Fields(supplier.Terms).With("currency", "XXX"));
        CommandReply updateAddress = await CommandAsync(supplier.Role, "update", 1, "update-address", PartyRoleBodies.Fields(supplier.Terms).With("defaultBillToAddressId", billOnly));
        Assert.Equal((400, "currency_unknown"), (update.Status, update.Code));
        Assert.Equal((400, "default_bill_to_address_unknown"), (updateAddress.Status, updateAddress.Code));
        Assert.Equal(1L, await _host.CountAsync("kernel.party_role", Ct));
    }

    [Fact]
    public async Task R_MD_05_D_88_a_second_role_of_the_same_type_is_refused_whatever_the_status_of_the_first_and_another_company_takes_one()
    {
        TestSupplier supplier = await SupplierAsync("Twice");
        Guid company = (await PartyBodies.CreateCompanyAsync(_host, "ROL1", "770000-0001", Ct)).Company;
        CommandReply active = await CreateAsync(PartyRoleBodies.Create(supplier.Party, supplier.Terms), "second");
        Assert.Equal(200, (await CommandAsync(supplier.Role, "deactivate", 1, "deactivate")).Status);
        CommandReply inactive = await CreateAsync(PartyRoleBodies.Create(supplier.Party, supplier.Terms), "third");
        CommandReply other = await CreateAsync(PartyRoleBodies.Create(supplier.Party, supplier.Terms, company), "other-company");

        AssertRule(active, "party_role_duplicate", "R-MD-05");
        AssertRule(inactive, "party_role_duplicate", "R-MD-05");
        Assert.True(other.Status == 200, other.Body);
    }

    [Fact]
    public async Task R_DOC_01_R_API_02_R_AUD_01_D_88_a_role_goes_through_its_lifecycle_with_one_audit_event_and_one_event_each()
    {
        TestSupplier supplier = await SupplierAsync("Lifecycle");
        Guid id = supplier.Role;

        CommandReply unblockActive = await CommandAsync(id, "unblock", 1, "unblock-active");
        CommandReply reactivateActive = await CommandAsync(id, "reactivate", 1, "reactivate-active");
        CommandReply blocked = await CommandAsync(id, "block", 1, "block");
        CommandReply stale = await CommandAsync(id, "unblock", 1, "stale");
        CommandReply unversioned = await _host.PostAsync($"{PartyRoleBodies.Roles}/{id}/unblock", null, "unversioned", cancellationToken: Ct);
        CommandReply blockBlocked = await CommandAsync(id, "block", 2, "block-blocked");
        CommandReply updated = await CommandAsync(id, "update", 2, "update-blocked", PartyRoleBodies.Fields(supplier.Terms).With("currency", "EUR"));
        CommandReply unblocked = await CommandAsync(id, "unblock", 3, "unblock");
        CommandReply deactivated = await CommandAsync(id, "deactivate", 4, "deactivate");
        CommandReply updateInactive = await CommandAsync(id, "update", 5, "update-inactive", PartyRoleBodies.Fields(supplier.Terms));
        CommandReply blockInactive = await CommandAsync(id, "block", 5, "block-inactive");
        CommandReply deactivateInactive = await CommandAsync(id, "deactivate", 5, "deactivate-inactive");
        CommandReply reactivated = await CommandAsync(id, "reactivate", 5, "reactivate");
        Assert.Equal(200, (await CommandAsync(id, "block", 6, "block-again")).Status);
        CommandReply fromBlocked = await CommandAsync(id, "deactivate", 7, "deactivate-blocked");

        Assert.All([unblockActive, reactivateActive, blockBlocked, updateInactive, blockInactive, deactivateInactive], reply => AssertRule(reply, "transition_not_allowed"));
        Assert.Equal((412, "version_stale"), (stale.Status, stale.Code));
        Assert.Equal(428, unversioned.Status);
        Assert.Equal(["Blocked", "Blocked", "Active", "Inactive", "Active", "Inactive"], new[] { blocked, updated, unblocked, deactivated, reactivated, fromBlocked }.Select(reply => Text(reply.Json!["status"])));
        Assert.Equal("PARTY_ROLE.CREATE,PARTY_ROLE.BLOCK,PARTY_ROLE.UPDATE,PARTY_ROLE.UNBLOCK,PARTY_ROLE.DEACTIVATE,PARTY_ROLE.REACTIVATE,PARTY_ROLE.BLOCK,PARTY_ROLE.DEACTIVATE",
            await _host.ScalarAsync("SELECT string_agg(command_name, ',' ORDER BY occurred_at) FROM kernel.audit_event WHERE entity_id = @id", Ct, ("id", id)));
        Assert.Equal("PARTY_ROLE_CREATED,PARTY_ROLE_BLOCKED,PARTY_ROLE_UPDATED,PARTY_ROLE_UNBLOCKED,PARTY_ROLE_DEACTIVATED,PARTY_ROLE_REACTIVATED,PARTY_ROLE_BLOCKED,PARTY_ROLE_DEACTIVATED",
            await _host.ScalarAsync("SELECT string_agg(event_type, ',' ORDER BY occurred_at) FROM kernel.outbox_event WHERE aggregate_id = @id", Ct, ("id", id)));
        foreach (string verb in new[] { "update", "block", "unblock", "deactivate", "reactivate" })
        {
            CommandReply missing = await CommandAsync(Guid.NewGuid(), verb, 1, $"missing-{verb}", verb == "update" ? PartyRoleBodies.Fields(supplier.Terms) : null);
            Assert.Equal((404, "party_role_not_found"), (missing.Status, missing.Code));
        }
    }

    [Fact]
    public async Task P33_7_D_66_D_88_the_reason_of_a_BLOCK_is_required_and_kept_as_a_reference_and_no_event_carries_it()
    {
        Guid id = (await SupplierAsync("Reason")).Role;

        CommandReply empty = await CommandAsync(id, "block", 1, "empty", new { reason = " " });
        CommandReply tooLong = await CommandAsync(id, "block", 1, "long", new { reason = new string('x', 501) });
        CommandReply blocked = await CommandAsync(id, "block", 1, "block");

        Assert.Equal((400, "reason_required"), (empty.Status, empty.Code));
        Assert.Equal((400, "reason_too_long"), (tooLong.Status, tooLong.Code));
        Assert.True(blocked.Status == 200, blocked.Body);
        Assert.Equal(PartyBodies.BlockReason, await PartyBodies.ReferencedAsync(_host, "PARTY_ROLE.BLOCK", id, "reason", "after", Ct));
        Assert.DoesNotContain("reason", (await PartyBodies.PayloadAsync(_host, "PARTY_ROLE_BLOCKED", id, Ct)).ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task R_API_02_D_88_UPDATE_replaces_the_whole_role_and_refuses_a_party_a_company_and_a_role_type()
    {
        TestSupplier supplier = await SupplierAsync("Replace");
        Guid address = await AddressAsync(supplier.Party, BillAndShip, "address");
        Dictionary<string, object?> body = PartyRoleBodies.Fields(supplier.Terms);

        CommandReply filled = await CommandAsync(supplier.Role, "update", 1, "fill", body.With("incoterm", "FCA").With("incotermPlace", Place).With("defaultBillToAddressId", address).With("defaultShipToAddressId", address).With("overDeliveryTolerancePct", "5").With("validTo", "2028-01-01"));
        CommandReply cleared = await CommandAsync(supplier.Role, "update", 2, "clear", body);
        CommandReply party = await CommandAsync(supplier.Role, "update", 3, "party", body.With("partyId", supplier.Party));
        CommandReply company = await CommandAsync(supplier.Role, "update", 3, "company", body.With("companyId", Se01));
        CommandReply type = await CommandAsync(supplier.Role, "update", 3, "type", body.With("roleType", "Supplier"));

        Assert.True(filled.Status == 200, filled.Body);
        Assert.True(cleared.Status == 200, cleared.Body);
        Assert.All(["incoterm", "incotermPlace", "defaultBillToAddressId", "defaultShipToAddressId", "validTo"], member => Assert.Null(cleared.Json![member]));
        Assert.Equal("0", Text(cleared.Json!["overDeliveryTolerancePct"]));
        Assert.Equal((400, "party_role_party_fixed"), (party.Status, party.Code));
        Assert.Equal((400, "party_role_company_fixed"), (company.Status, company.Code));
        Assert.Equal((400, "party_role_type_fixed"), (type.Status, type.Code));
        // Only what changed, and the version.
        JsonObject changes = JsonNode.Parse((string)(await _host.ScalarAsync("SELECT changes::text FROM kernel.audit_event WHERE command_name = 'PARTY_ROLE.UPDATE' AND changes->'version'->>'after' = '3'", Ct))!)!.AsObject();
        Assert.Equal(["defaultBillToAddressId", "defaultShipToAddressId", "incoterm", "incotermPlace", "overDeliveryTolerancePct", "validTo", "version"], changes.Select(change => change.Key).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task D_88_a_default_address_that_has_ended_or_lost_its_purpose_stays_named_and_does_not_stop_an_UPDATE_that_keeps_it()
    {
        TestSupplier supplier = await SupplierAsync("Keeps");
        Guid address = await AddressAsync(supplier.Party, BillAndShip, "address");
        Dictionary<string, object?> body = PartyRoleBodies.Fields(supplier.Terms).With("defaultBillToAddressId", address);
        Assert.Equal(200, (await CommandAsync(supplier.Role, "update", 1, "name", body)).Status);
        Assert.Equal(200, (await ChangeAsync(_host, AddressesRoute, address, "update", 1, Address(null, ShipTo, validTo: "2026-02-01"), "end", Ct)).Status);

        CommandReply kept = await CommandAsync(supplier.Role, "update", 2, "keep", body.With("currency", "EUR"));
        CommandReply ended = await CommandAsync(supplier.Role, "update", 3, "ship", body.With("defaultShipToAddressId", address));
        CommandReply moved = await CommandAsync(supplier.Role, "update", 4, "move", PartyRoleBodies.Fields(supplier.Terms));
        CommandReply again = await CommandAsync(supplier.Role, "update", 5, "again", body);

        Assert.All([kept, ended, moved], reply => Assert.True(reply.Status == 200, reply.Body));
        Assert.Equal((400, "default_bill_to_address_purpose"), (again.Status, again.Code));
    }

    // ---- the party and the company --------------------------------------------------------------------------------------

    [Fact]
    public async Task P33_8_R_DOC_01_D_88_CREATE_UNBLOCK_and_REACTIVATE_need_the_party_Active_and_the_other_commands_do_not()
    {
        TestSupplier supplier = await SupplierAsync("Party Status");
        TestSupplier second = supplier with { Role = await IdAsync(CreateAsync(PartyRoleBodies.Create(supplier.Party, supplier.Terms, (await PartyBodies.CreateCompanyAsync(_host, "ROL2", "770000-0002", Ct)).Company), "second")) };
        Guid third = (await PartyBodies.CreateCompanyAsync(_host, "ROL3", "770000-0003", Ct)).Company;
        Assert.Equal(200, (await PartyBodies.CommandAsync(_host, supplier.Party, "block", 1, "party-block", Ct)).Status);

        // PARTY.BLOCK leaves the roles as they are.
        Assert.Equal(2L, await _host.ScalarAsync("SELECT count(*) FROM kernel.party_role WHERE status = 'Active' AND version = 1", Ct));
        CommandReply update = await CommandAsync(supplier.Role, "update", 1, "update", PartyRoleBodies.Fields(supplier.Terms));
        CommandReply block = await CommandAsync(supplier.Role, "block", 2, "block");
        CommandReply unblock = await CommandAsync(supplier.Role, "unblock", 3, "unblock");
        CommandReply deactivate = await CommandAsync(second.Role, "deactivate", 1, "deactivate");
        CommandReply reactivate = await CommandAsync(second.Role, "reactivate", 2, "reactivate");
        CommandReply create = await CreateAsync(PartyRoleBodies.Create(supplier.Party, supplier.Terms, third), "create");

        Assert.All([update, block, deactivate], reply => Assert.True(reply.Status == 200, reply.Body));
        Assert.All([unblock, reactivate, create], reply => AssertRule(reply, "party_blocked"));

        Assert.Equal(200, (await CommandAsync(supplier.Role, "deactivate", 3, "deactivate-first")).Status);
        Assert.Equal(200, (await PartyBodies.CommandAsync(_host, supplier.Party, "deactivate", 2, "party-deactivate", Ct)).Status);
        AssertRule(await CommandAsync(second.Role, "reactivate", 2, "reactivate-inactive"), "party_inactive");
        AssertRule(await CreateAsync(PartyRoleBodies.Create(supplier.Party, supplier.Terms, third), "create-inactive"), "party_inactive");
    }

    [Fact]
    public async Task P33_8_D_64_D_88_a_company_is_never_its_own_supplier_and_supplies_another_company()
    {
        Guid terms = await PartyRoleBodies.TermsAsync(_host, Ct);
        Guid company = (await PartyBodies.CreateCompanyAsync(_host, "ROL4", "770000-0004", Ct)).Company;

        CommandReply own = await CreateAsync(PartyRoleBodies.Create(Milestone1OrganisationFixture.CompanyPartyId, terms), "own");
        CommandReply other = await CreateAsync(PartyRoleBodies.Create(Milestone1OrganisationFixture.CompanyPartyId, terms, company), "other");

        AssertRule(own, "party_own_company");
        Assert.True(other.Status == 200, other.Body);
    }

    [Fact]
    public async Task R_DOC_01_D_88_an_Inactive_company_takes_no_new_role_and_its_roles_still_change()
    {
        (Guid company, _) = await PartyBodies.CreateCompanyAsync(_host, "ROL5", "770000-0005", Ct);
        TestSupplier supplier = await PartyRoleBodies.SupplierAsync(_host, "Company Status", Ct, company);
        Guid party = await PartyRoleBodies.PartyAsync(_host, "Late Supplier", Ct);
        CommandReply inactive = await _host.PostAsync($"/v1/kernel/companies/{company}/deactivate", null, "company-deactivate", ifMatch: "\"1\"", cancellationToken: Ct);
        Assert.True(inactive.Status == 200, inactive.Body);

        AssertRule(await CreateAsync(PartyRoleBodies.Create(party, supplier.Terms, company), "create"), "company_not_active");
        Assert.Equal(200, (await CommandAsync(supplier.Role, "deactivate", 1, "deactivate")).Status);
        Assert.Equal(200, (await CommandAsync(supplier.Role, "reactivate", 2, "reactivate")).Status);
    }

    [Fact]
    public async Task P33_8_R_DOC_01_D_88_PARTY_DEACTIVATE_is_refused_while_a_role_is_Active_or_Blocked_in_any_company_and_names_it()
    {
        TestSupplier supplier = await SupplierAsync("Has Roles");
        Guid company = (await PartyBodies.CreateCompanyAsync(_host, "ROL6", "770000-0006", Ct)).Company;
        Guid other = await IdAsync(CreateAsync(PartyRoleBodies.Create(supplier.Party, supplier.Terms, company), "other"));
        Assert.Equal(200, (await CommandAsync(other, "block", 1, "block")).Status);

        CommandReply both = await PartyBodies.CommandAsync(_host, supplier.Party, "deactivate", 1, "both", Ct);
        Assert.Equal(200, (await CommandAsync(supplier.Role, "deactivate", 1, "deactivate")).Status);
        CommandReply blockedOnly = await PartyBodies.CommandAsync(_host, supplier.Party, "deactivate", 1, "blocked", Ct);
        Assert.Equal(200, (await CommandAsync(other, "deactivate", 2, "deactivate-other")).Status);
        CommandReply none = await PartyBodies.CommandAsync(_host, supplier.Party, "deactivate", 1, "none", Ct);

        AssertRule(both, "party_has_active_roles");
        Assert.Equal("ROL6/Supplier,SE01/Supplier", both.Json!["errors"]![0]!["details"]!["roles"]!.GetValue<string>());
        AssertRule(blockedOnly, "party_has_active_roles");
        Assert.Equal("ROL6/Supplier", blockedOnly.Json!["errors"]![0]!["details"]!["roles"]!.GetValue<string>());
        Assert.True(none.Status == 200, none.Body);
    }

    /// <summary>Roles in three companies: two hold an incoterm place, one does not. The command runs in installation context and writes the roles of every company.</summary>
    [Fact]
    public async Task R_MD_03_D_66_D_79_D_88_PARTY_ANONYMISE_erases_the_reasons_and_the_places_of_its_roles_in_every_company()
    {
        TestSupplier supplier = await SupplierAsync("Erased Supplier", "Person");
        Guid address = await AddressAsync(supplier.Party, BillAndShip, "address");
        Guid company = (await PartyBodies.CreateCompanyAsync(_host, "ROL7", "770000-0007", Ct)).Company;
        Guid third = (await PartyBodies.CreateCompanyAsync(_host, "ROL9", "770000-0009", Ct)).Company;
        Assert.Equal(200, (await CommandAsync(supplier.Role, "update", 1, "place", PartyRoleBodies.Fields(supplier.Terms).With("incoterm", "DAP").With("incotermPlace", Place))).Status);
        Guid other = await IdAsync(CreateAsync(PartyRoleBodies.Create(supplier.Party, supplier.Terms, company).With("incotermPlace", Place).With("defaultBillToAddressId", address), "other"));
        Guid without = await IdAsync(CreateAsync(PartyRoleBodies.Create(supplier.Party, supplier.Terms, third), "without"));
        TestSupplier keptSupplier = await SupplierAsync("Kept Supplier", "Person");
        Guid kept = keptSupplier.Role;
        Assert.Equal(200, (await CommandAsync(kept, "update", 1, "kept-place", PartyRoleBodies.Fields(keptSupplier.Terms).With("incotermPlace", Place))).Status);
        foreach ((Guid role, long version) in new[] { (supplier.Role, 2L), (other, 1L), (without, 1L), (kept, 2L) })
        {
            Assert.Equal(200, (await CommandAsync(role, "block", version, $"block-{role}")).Status);
        }

        foreach ((Guid role, long version) in new[] { (supplier.Role, 3L), (other, 2L), (without, 2L) })
        {
            Assert.Equal(200, (await CommandAsync(role, "deactivate", version, $"deactivate-{role}")).Status);
        }

        Assert.Equal(200, (await PartyBodies.CommandAsync(_host, supplier.Party, "deactivate", 1, "party-deactivate", Ct)).Status);
        long untouched = (long)(await _host.ScalarAsync("SELECT count(*) FROM kernel.audit_event WHERE entity_id IN (@without, @kept)", Ct, ("without", without), ("kept", kept)))!;

        CommandReply erased = await PartyBodies.CommandAsync(_host, supplier.Party, "anonymise", 2, "anonymise", Ct);

        Assert.True(erased.Status == 200, erased.Body);
        const string OfTheParty = "entity_type = 'PartyRole' AND entity_id IN (SELECT id FROM kernel.party_role WHERE party_id = @party)";
        Assert.Equal(0L, await _host.ScalarAsync($"SELECT count(*) FROM kernel.personal_data_value WHERE {OfTheParty} AND (value IS NOT NULL OR erased_at IS NULL)", Ct, ("party", supplier.Party)));
        Assert.Equal("incotermPlace:2,reason:3", await _host.ScalarAsync($"SELECT string_agg(field || ':' || n, ',' ORDER BY field) FROM (SELECT field, count(*) n FROM kernel.personal_data_value WHERE {OfTheParty} GROUP BY field) f", Ct, ("party", supplier.Party)));
        foreach ((Guid role, Guid of, long version) in new[] { (supplier.Role, Se01, 5L), (other, company, 4L) })
        {
            CommandReply read = await _host.GetAsync(PartyRoleBodies.Read(of, role), cancellationToken: Ct);
            Assert.Equal(("Inactive", null, version), (Text(read.Json!["status"]), read.Json["incotermPlace"], read.Json["version"]!.GetValue<long>()));
            Assert.Equal($$$"""{"version": {"after": "{{{version}}}", "before": "{{{version - 1}}}"}, "erasedFields": {"after": "incotermPlace", "before": null}}""",
                await _host.ScalarAsync("SELECT changes::text FROM kernel.audit_event WHERE command_name = 'PARTY.ANONYMISE' AND entity_type = 'PartyRole' AND entity_id = @id", Ct, ("id", role)));
            // D-50: the event carries the role's own company, and no place.
            Assert.Equal(of, await _host.ScalarAsync("SELECT company_id FROM kernel.outbox_event WHERE event_type = 'PARTY_ROLE_ANONYMISED' AND aggregate_id = @id", Ct, ("id", role)));
            Assert.DoesNotContain("incotermPlace", (await PartyBodies.PayloadAsync(_host, "PARTY_ROLE_ANONYMISED", role, Ct)).ToJsonString(), StringComparison.Ordinal);
        }

        // The terms and the link to the erased address stay, and so does the role without a place and the role of another party.
        Assert.Equal(address, await _host.ScalarAsync("SELECT default_bill_to_address_id FROM kernel.party_role WHERE id = @id", Ct, ("id", other)));
        Assert.Equal("DAP", await _host.ScalarAsync("SELECT incoterm FROM kernel.party_role WHERE id = @id", Ct, ("id", supplier.Role)));
        Assert.Equal(3L, await _host.ScalarAsync("SELECT version FROM kernel.party_role WHERE id = @id", Ct, ("id", without)));
        Assert.Equal(Place, await _host.ScalarAsync("SELECT incoterm_place FROM kernel.party_role WHERE id = @id", Ct, ("id", kept)));
        Assert.Equal(PartyBodies.BlockReason, await PartyBodies.ReferencedAsync(_host, "PARTY_ROLE.BLOCK", kept, "reason", "after", Ct));
        Assert.Equal(untouched, await _host.ScalarAsync("SELECT count(*) FROM kernel.audit_event WHERE entity_id IN (@without, @kept)", Ct, ("without", without), ("kept", kept)));
        AssertRule(await CommandAsync(supplier.Role, "reactivate", 5, "reactivate"), "party_anonymised");
        AssertRule(await CreateAsync(PartyRoleBodies.Create(supplier.Party, supplier.Terms), "create"), "party_anonymised");
    }

    [Fact]
    public async Task R_DOC_01_D_88_ADDRESS_ANONYMISE_is_refused_while_a_role_of_any_status_names_the_address()
    {
        TestSupplier supplier = await SupplierAsync("Names Address");
        Guid address = await AddressAsync(supplier.Party, BillAndShip, "address", "2026-06-01");
        Dictionary<string, object?> body = PartyRoleBodies.Fields(supplier.Terms);
        Assert.Equal(200, (await CommandAsync(supplier.Role, "update", 1, "ship", body.With("defaultShipToAddressId", address))).Status);
        CommandReply active = await ChangeAsync(_host, AddressesRoute, address, "anonymise", 1, null, "active", Ct);
        Assert.Equal(200, (await CommandAsync(supplier.Role, "update", 2, "bill", body.With("defaultBillToAddressId", address))).Status);
        Assert.Equal(200, (await CommandAsync(supplier.Role, "deactivate", 3, "deactivate")).Status);
        CommandReply inactive = await ChangeAsync(_host, AddressesRoute, address, "anonymise", 1, null, "inactive", Ct);
        Assert.Equal(200, (await CommandAsync(supplier.Role, "reactivate", 4, "reactivate")).Status);
        Assert.Equal(200, (await CommandAsync(supplier.Role, "update", 5, "clear", body)).Status);
        CommandReply free = await ChangeAsync(_host, AddressesRoute, address, "anonymise", 1, null, "free", Ct);

        Assert.All([active, inactive], reply => AssertRule(reply, "address_in_use"));
        Assert.All([active, inactive], reply => Assert.Equal("SE01/Supplier", reply.Json!["errors"]![0]!["details"]!["roles"]!.GetValue<string>()));
        Assert.True(free.Status == 200, free.Body);
    }

    // ---- reads and access ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task D_79_D_88_the_reads_show_the_roles_of_the_company_in_the_route_only_and_the_list_takes_a_party()
    {
        TestSupplier first = await SupplierAsync("First");
        TestSupplier second = await SupplierAsync("Second");
        Guid company = (await PartyBodies.CreateCompanyAsync(_host, "ROL8", "770000-0008", Ct)).Company;
        Guid other = await IdAsync(CreateAsync(PartyRoleBodies.Create(first.Party, first.Terms, company), "other"));

        CommandReply all = await _host.GetAsync(PartyRoleBodies.List(Se01), cancellationToken: Ct);
        CommandReply one = await _host.GetAsync(PartyRoleBodies.List(Se01, second.Party), cancellationToken: Ct);
        CommandReply elsewhere = await _host.GetAsync(PartyRoleBodies.List(company), cancellationToken: Ct);
        CommandReply crossed = await _host.GetAsync(PartyRoleBodies.Read(Se01, other), cancellationToken: Ct);

        // In party number order.
        Assert.Equal([first.Role, second.Role], all.Json!.AsArray().Select(role => role!["id"]!.GetValue<Guid>()));
        Assert.Equal([second.Role], one.Json!.AsArray().Select(role => role!["id"]!.GetValue<Guid>()));
        Assert.Equal([other], elsewhere.Json!.AsArray().Select(role => role!["id"]!.GetValue<Guid>()));
        Assert.Equal((404, "party_role_not_found"), (crossed.Status, crossed.Code));
        Assert.DoesNotContain(TestPersonalData.Sentinel, all.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task R_SEC_01_D_88_a_user_without_the_permissions_is_refused_every_role_command_and_read()
    {
        TestSupplier supplier = await SupplierAsync("Permissions");
        string clerk = TestUsers.ClerkSubject;
        List<CommandReply> refused =
        [
            await _host.PostAsync(PartyRoleBodies.Roles, PartyRoleBodies.Create(supplier.Party, supplier.Terms), "clerk-create", subject: clerk, cancellationToken: Ct),
            await _host.PostAsync($"{PartyRoleBodies.Roles}/{supplier.Role}/update", PartyRoleBodies.Fields(supplier.Terms), "clerk-update", ifMatch: "\"1\"", subject: clerk, cancellationToken: Ct),
            await _host.PostAsync($"{PartyRoleBodies.Roles}/{supplier.Role}/block", new { reason = PartyBodies.BlockReason }, "clerk-block", ifMatch: "\"1\"", subject: clerk, cancellationToken: Ct),
            await _host.GetAsync(PartyRoleBodies.Read(Se01, supplier.Role), subject: clerk, cancellationToken: Ct),
            await _host.GetAsync(PartyRoleBodies.List(Se01), subject: clerk, cancellationToken: Ct),
        ];
        foreach (string verb in new[] { "unblock", "deactivate", "reactivate" })
        {
            refused.Add(await _host.PostAsync($"{PartyRoleBodies.Roles}/{supplier.Role}/{verb}", null, $"clerk-{verb}", ifMatch: "\"1\"", subject: clerk, cancellationToken: Ct));
        }

        Assert.All(refused, reply => Assert.Equal(403, reply.Status));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.party_role WHERE version = 1", Ct));
    }

    /// <summary>What no command can write is refused by the table too (R-DB-01): the last line behind the commands' own checks.</summary>
    [Theory]
    [InlineData("role_type = 'Other'", "ck_party_role_role_type")]
    [InlineData("status = 'Draft'", "ck_party_role_status")]
    [InlineData("party_posting_group = 'Export'", "ck_party_role_party_posting_group")]
    [InlineData("vat_status = 'Unknown'", "ck_party_role_vat_status")]
    [InlineData("incoterm = 'DDU'", "ck_party_role_incoterm")]
    [InlineData("over_delivery_tolerance_pct = 100.0001", "ck_party_role_over_delivery_tolerance_pct")]
    [InlineData("over_delivery_tolerance_pct = 'NaN'", "ck_party_role_over_delivery_tolerance_pct")]
    [InlineData("valid_to = valid_from", "ck_party_role_validity")]
    [InlineData("valid_from = '-infinity'", "ck_party_role_validity")]
    [InlineData("default_bill_to_address_id = (SELECT id FROM kernel.address LIMIT 1)", "fk_party_role_default_bill_to_address")]
    [InlineData("default_ship_to_address_id = (SELECT id FROM kernel.address LIMIT 1)", "fk_party_role_default_ship_to_address")]
    public async Task D_88_the_table_refuses_a_value_outside_its_list_and_the_address_of_another_party(string change, string constraint)
    {
        await SupplierAsync("Constraint");
        await AddressAsync(await PartyRoleBodies.PartyAsync(_host, "Other Party", Ct), BillAndShip, "address");

        PostgresException error = await Assert.ThrowsAsync<PostgresException>(() => _db.ExecuteAsMigratorAsync($"UPDATE kernel.party_role SET {change}", Ct));

        Assert.Equal(constraint, error.ConstraintName);
    }
}
