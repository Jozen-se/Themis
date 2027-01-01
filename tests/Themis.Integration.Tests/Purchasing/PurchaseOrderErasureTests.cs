using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Themis.Integration.Tests.MasterData;
using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Persistence;

namespace Themis.Integration.Tests.Purchasing;

/// <summary>
/// PARTY.ANONYMISE and the orders of a supplier (milestone 3 step 5, release 5-4; S5-11, S5-12, D-90, D-73): the retention guard, what the erasure
/// reaches and what it leaves, and an order afterwards. A document's dates are set by raw statements where a test needs one of another year, since the
/// guard reads the current date.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class PurchaseOrderErasureTests : PurchaseOrderTestBase, IClassFixture<SeededDatabase>
{
    /// <summary>A document date whose retention of 7 years ended long ago.</summary>
    private const string LongAgo = "2010-06-15";

    private readonly SeededDatabase _database;

    public PurchaseOrderErasureTests(PostgresFixture server, SeededDatabase database)
        : base(server, database)
    {
        _database = database;
    }

    // ---- retention ------------------------------------------------------------------------------------------------------

    /// <summary>SE01 is in Europe/Stockholm, an hour ahead of UTC at the turn of a year, and has the fiscal year 2026 and, here, one from May 2018 to April 2019.</summary>
    [Theory]
    [InlineData("2026-06-15", null, "2033-12-31T22:59:59Z", "2033-12-31")]
    [InlineData("2026-06-15", null, "2033-12-31T23:00:00Z", null)]
    [InlineData("2018-04-30", null, "2025-12-31T22:59:59Z", "2025-12-31")]
    [InlineData("2018-04-30", null, "2025-12-31T23:00:00Z", null)]
    [InlineData("2018-05-01", null, "2026-12-31T22:59:59Z", "2026-12-31")]
    [InlineData("2018-05-01", null, "2026-12-31T23:00:00Z", null)]
    [InlineData("2018-12-31", null, "2026-06-01T00:00:00Z", "2026-12-31")]
    [InlineData("2019-04-30", null, "2026-06-01T00:00:00Z", "2026-12-31")]
    [InlineData("2019-05-01", null, "2026-06-01T00:00:00Z", "2026-12-31")]
    [InlineData("2018-04-30", "2018-05-01", "2026-06-01T00:00:00Z", "2026-12-31")]
    [InlineData("2018-05-01", "2018-04-30", "2026-06-01T00:00:00Z", null)]
    public async Task R_DOC_01_S5_11_retention_ends_with_the_seventh_calendar_year_after_the_one_in_which_the_fiscal_year_ended(string documentDate, string? postingDate, string now, string? keptTo)
    {
        Guid id = await ReleasedAsync();
        await RawAsync("INSERT INTO kernel.fiscal_year SELECT (jsonb_populate_record(f, jsonb_build_object('id', gen_random_uuid(), 'code', '18/19', 'start_date', '2018-05-01', 'end_date', '2019-04-30'))).* FROM kernel.fiscal_year f " +
            $"WHERE f.company_id = '{LifecycleTestData.Se01}' AND f.start_date = '2026-01-01' AND NOT EXISTS (SELECT 1 FROM kernel.fiscal_year o WHERE o.company_id = f.company_id AND o.code = '18/19')");
        await RawAsync($"UPDATE kernel.document SET document_date = '{documentDate}', posting_date = {(postingDate is null ? "NULL" : $"'{postingDate}'")} WHERE id = '{id}'");

        NamedDocuments? retained = await RetainedAsync(Data.Party, now);

        string number = (string)(await Data.ScalarAsync("SELECT document_number FROM kernel.document WHERE id = @id", ("id", id)))!;
        Assert.Equal(keptTo is null ? null : $"SE01 PURCHASE_ORDER {number} (kept to {keptTo})", retained?.Names.Single());
    }

    /// <summary>Any one of the three snapshots, or a posting, in any status; a draft that was never released is not kept.</summary>
    [Theory]
    [InlineData("party_address_snapshot IS NOT NULL", "bill_to_snapshot = NULL, ship_to_snapshot = NULL", true)]
    [InlineData("bill_to_snapshot IS NOT NULL", "bill_to_snapshot = party_address_snapshot, party_address_snapshot = NULL, ship_to_snapshot = NULL", true)]
    [InlineData("ship_to_snapshot IS NOT NULL", "ship_to_snapshot = party_address_snapshot, party_address_snapshot = NULL, bill_to_snapshot = NULL", true)]
    [InlineData("posted_at IS NOT NULL", "party_address_snapshot = NULL, bill_to_snapshot = NULL, ship_to_snapshot = NULL, posted_at = now()", true)]
    [InlineData("posted_at IS NULL", "party_address_snapshot = NULL, bill_to_snapshot = NULL, ship_to_snapshot = NULL", false)]
    public async Task R_DOC_01_S5_11_each_snapshot_or_a_posting_keeps_a_document_and_neither_does_not(string only, string set, bool kept)
    {
        Guid id = await ReleasedAsync();
        await RawAsync($"UPDATE kernel.document SET {set} WHERE id = '{id}'");
        Assert.Equal(1L, await Data.CountAsync($"SELECT count(*) FROM kernel.document WHERE id = @id AND {only} AND num_nonnulls(party_address_snapshot, bill_to_snapshot, ship_to_snapshot, posted_at) = {(kept ? 1 : 0)}", ("id", id)));
        Assert.Equal(kept, await RetainedAsync(Data.Party, "2027-01-01T12:00:00Z") is not null);
    }

    [Fact]
    public async Task R_DOC_01_S5_11_a_cancelled_and_a_reopened_order_are_kept_and_a_draft_is_not()
    {
        Guid draft = await Data.ReleasableAsync();
        Assert.Null(await RetainedAsync(Data.Party, "2027-01-01T12:00:00Z"));
        Guid cancelled = await ReleasedAsync();
        PurchaseOrderTestData.Ok(await Data.CancelAsync(cancelled, 2));
        Guid reopened = await ReleasedAsync();
        PurchaseOrderTestData.Ok(await Data.ReopenAsync(reopened, 2));
        Assert.Equal(2L, (await RetainedAsync(Data.Party, "2027-01-01T12:00:00Z"))?.Total);
        PurchaseOrderTestData.Ok(await Data.CancelAsync(draft, 1));
        Assert.Equal(2L, (await RetainedAsync(Data.Party, "2027-01-01T12:00:00Z"))?.Total);
    }

    /// <summary>At one instant it is still 2033 in Stockholm and already 2034 in Auckland; then the company in Auckland keeps its documents for ten years.</summary>
    [Fact]
    public async Task R_DOC_01_R_TIME_01_S5_11_each_document_is_judged_with_the_time_zone_and_the_setting_of_its_own_company()
    {
        const string Turn = "2033-12-31T12:00:00Z";
        Guid auckland = await Data.Access.CreateUpdatableCompanyAsync("Pacific/Auckland");
        Guid role = await RoleAsync(Data.Party, auckland);
        Guid here = await ReleasedAsync();
        Guid there = await ReleasedAsync();
        // The same order as one of the other company: only its company, its role and its lines' company differ for the guard.
        await RawAsync($"UPDATE kernel.document SET company_id = '{auckland}', party_role_id = '{role}' WHERE id = '{there}'");

        Assert.Equal(["SE01"], Companies(await RetainedAsync(Data.Party, Turn)));
        // The test user may not set a setting of the new company, so the row that SETTING.SET writes is inserted.
        await RawAsync("INSERT INTO kernel.setting_value (id, definition_key, level, company_id, kind, value, version, recorded_at, recorded_by, command_id) " +
            $"SELECT gen_random_uuid(), 'document.retention_years', 'Company', '{auckland}', 'Set', '10', 1, now(), created_by, gen_random_uuid() FROM kernel.document WHERE id = '{there}'");

        string code = (string)(await Data.ScalarAsync("SELECT code FROM kernel.company WHERE id = @id", ("id", auckland)))!;
        NamedDocuments both = (await RetainedAsync(Data.Party, Turn))!;
        Assert.Equal([code, "SE01"], Companies(both));
        Assert.EndsWith("(kept to 2036-12-31)", both.Names[0], StringComparison.Ordinal);
        Assert.Equal([code], Companies(await RetainedAsync(Data.Party, "2034-06-01T00:00:00Z")));
        Assert.Null(await RetainedAsync(Data.Party, "2036-12-31T12:00:00Z"));
        Assert.Equal(1L, await Data.CountAsync("SELECT count(*) FROM kernel.document WHERE id = @id AND company_id = @company", ("id", here), ("company", LifecycleTestData.Se01)));
    }

    [Fact]
    public async Task R_DOC_01_S5_11_S5_13_ANONYMISE_is_refused_while_an_order_is_kept_names_ten_and_changes_nothing()
    {
        (Guid party, Guid role) = await PersonAsync();
        List<Guid> orders = [];
        foreach (int _ in Enumerable.Range(0, 11))
        {
            orders.Add(await CancelledAsync(role));
        }

        int year = TimeProvider.System.GetUtcNow().Year;
        await RawAsync($"UPDATE kernel.document SET document_date = '{year}-06-15' WHERE party_role_id = '{role}'");
        await RawAsync($"UPDATE kernel.document SET document_date = '{year + 1}-06-15' WHERE id = '{orders[10]}'");
        await EndAsync(party, role);
        object? before = await Data.ScalarAsync(Kept, ("party", party), ("role", role));

        CommandReply refused = await AnonymiseAsync(party);

        Assert.Equal((422, "R-DOC-01", "retention_period_open"), (refused.Status, refused.RuleId, refused.Code));
        string message = refused.Json!["errors"]![0]!["message"]!.GetValue<string>();
        string latest = (string)(await Data.ScalarAsync("SELECT document_number FROM kernel.document WHERE id = @id", ("id", orders[10])))!;
        Assert.Contains($": SE01 PURCHASE_ORDER {latest} (kept to {year + 8}-12-31); ", message, StringComparison.Ordinal);
        Assert.Contains("and 1 more", message, StringComparison.Ordinal);
        Assert.Equal(("11", 10), (refused.Json["errors"]![0]!["details"]!["count"]!.GetValue<string>(), message.Split("PURCHASE_ORDER ").Length - 1));
        Assert.Equal(before, await Data.ScalarAsync(Kept, ("party", party), ("role", role)));
    }

    // ---- the erasure ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task D_73_S5_11_S5_12_ANONYMISE_erases_the_party_s_address_and_the_place_on_every_order_of_every_company_and_nothing_else_of_them()
    {
        Guid own = (Guid)(await Data.ScalarAsync("SELECT party_id FROM kernel.company WHERE id = @id", ("id", LifecycleTestData.Se01)))!;
        await Data.FullAddressAsync(own, "Our office", "Legal");
        Guid dock = await Data.FullAddressAsync(own, "Our dock", "ShipTo");
        PurchaseOrderTestData.Ok(await Data.Host.PostAsync(OrganisationBodies.SiteUpdate(LifecycleTestData.Site), new { name = "Site", addressId = dock }, PurchaseOrderTestData.NewKey(), $"\"{await Data.Lifecycle.VersionAsync("site", LifecycleTestData.Site)}\"", cancellationToken: Ct));
        (Guid party, Guid role) = await PersonAsync();

        // Released twice with two addresses and two places, so that older rows of both are left behind.
        Guid twice = await CreateAsync(role);
        PurchaseOrderTestData.Ok(await Data.ReleaseAsync(twice, 1));
        PurchaseOrderTestData.Ok(await Data.ReopenAsync(twice, 2));
        Guid other = await Data.FullAddressAsync(party, "Second street", "ShipTo");
        PurchaseOrderTestData.Ok(await Data.UpdateAsync(twice, 3, Data.Change(Priced()).With("supplierAddressId", other).With("incoterm", "FCA").With("incotermPlace", PurchaseOrderTestData.Place)));
        PurchaseOrderTestData.Ok(await Data.ReleaseAsync(twice, 4));
        PurchaseOrderTestData.Ok(await Data.CancelAsync(twice, 5));
        // Never released: it has a place and no address, and is not kept.
        Guid draft = await CreateAsync(role);
        PurchaseOrderTestData.Ok(await Data.CancelAsync(draft, 1));
        // An order of another company, and one of another supplier.
        (Guid second, Guid secondRole, Guid abroad) = await OrderOfSecondCompanyAsync(party);
        Guid stranger = await ReleasedAsync();
        await RawAsync($"UPDATE kernel.document SET document_date = '{LongAgo}' WHERE party_role_id IN ('{role}', '{secondRole}')");
        await EndAsync(party, role, secondRole);
        Guid[] orders = [twice, draft, abroad];
        Assert.Equal((2L, 2L), (await Data.CountAsync(Distinct, ("id", twice), ("field", "partyAddress.line1")), await Data.CountAsync(Distinct, ("id", twice), ("field", "incotermPlace"))));
        object? rows = await Data.ScalarAsync(Documents, ("ids", orders));
        object? values = await Data.ScalarAsync(OtherValues, ("ids", orders));
        JsonNode read = PurchaseOrderTestData.Ok(await Data.ReadAsync(twice));

        PurchaseOrderTestData.Ok(await AnonymiseAsync(party));

        Assert.Equal(0L, await Data.CountAsync("SELECT count(*) FROM kernel.personal_data_value WHERE entity_id = ANY(@ids) AND (field LIKE 'partyAddress.%' OR field = 'incotermPlace') AND (value IS NOT NULL OR erased_at IS NULL)", ("ids", orders)));
        Assert.Equal(rows, await Data.ScalarAsync(Documents, ("ids", orders)));
        Assert.Equal(values, await Data.ScalarAsync(OtherValues, ("ids", orders)));
        Assert.Equal(0L, await Data.CountAsync("SELECT count(*) FROM kernel.personal_data_value WHERE entity_id = @id AND erased_at IS NOT NULL", ("id", stranger)));
        JsonNode audit = JsonNode.Parse((string)(await Data.ScalarAsync("SELECT changes::text FROM kernel.audit_event WHERE entity_type = 'Party' AND entity_id = @id AND command_name = 'PARTY.ANONYMISE'", ("id", party)))!)!;
        Assert.Equal("3", audit["documentsErased"]!["after"]!.GetValue<string>());

        // What the READ shows: the supplier's texts and the place as erased, its id and country, and the company's own two addresses as before.
        JsonNode after = PurchaseOrderTestData.Ok(await Data.ReadAsync(twice));
        JsonNode address = after["supplierAddress"]!;
        Assert.Equal((other.ToString(), "SE", true), (Text(address, "addressId"), Text(address, "countryCode"), address["erased"]!.GetValue<bool>()));
        Assert.All(["partyName", "attention", "line1", "line2", "postalCode", "city", "region"], text => Assert.Null(address[text]));
        Assert.Equal((true, true), (after["incotermPlace"] is null, after["incotermPlaceErased"]!.GetValue<bool>()));
        Assert.Equal((TestPersonalData.Name("Our office"), TestPersonalData.Name("Our dock")), (Text(after["billTo"]!, "line1"), Text(after["shipTo"]!, "line1")));
        foreach (string changed in new[] { "supplierAddress", "incotermPlace", "incotermPlaceErased" })
        {
            after[changed] = null;
            read[changed] = null;
        }

        Assert.Equal(read.ToJsonString(), after.ToJsonString());
        Assert.True(PurchaseOrderTestData.Ok(await Data.ReadAsync(abroad, second))["supplierAddress"]!["erased"]!.GetValue<bool>());
        PurchaseOrderTestData.Ok(await Data.Host.PostAsync(OrganisationBodies.SiteUpdate(LifecycleTestData.Site), new { name = "Site" }, PurchaseOrderTestData.NewKey(), $"\"{await Data.Lifecycle.VersionAsync("site", LifecycleTestData.Site)}\"", cancellationToken: Ct));
    }

    /// <summary>S5-15: the erasure of one address reaches no copy of it on a document.</summary>
    [Fact]
    public async Task S5_15_D_90_ADDRESS_ANONYMISE_leaves_the_copy_on_an_order_as_it_is()
    {
        Guid address = await Data.FullAddressAsync(Data.Party, "Copied street", "Legal", validTo: "2027-06-01");
        Guid id = await ReleasedAsync();
        PurchaseOrderTestData.Ok(await PartyDetailBodies.ChangeAsync(Data.Host, PartyDetailBodies.AddressesRoute, address, "anonymise", 1, null, PurchaseOrderTestData.NewKey(), Ct));
        JsonNode read = PurchaseOrderTestData.Ok(await Data.ReadAsync(id));
        Assert.Equal((TestPersonalData.Name("Copied street"), false), (Text(read["supplierAddress"]!, "line1"), read["supplierAddress"]!["erased"]!.GetValue<bool>()));
    }

    /// <summary>
    /// PARTY_ROLE.DEACTIVATE is refused while an order is open (open_documents), so no command leads to an open order of an anonymised supplier. Data
    /// from before release 5-4 can hold one: the role and the party are made Inactive here by raw statements that change what those commands change, the
    /// status and the version. The erasure itself is the command.
    /// </summary>
    [Fact]
    public async Task D_73_S5_7_D_90_an_UPDATE_with_the_READ_answer_keeps_an_erased_place_a_new_place_replaces_it_and_RELEASE_is_refused()
    {
        (Guid party, Guid role) = await PersonAsync();
        Guid id = await CreateAsync(role);
        PurchaseOrderTestData.Ok(await Data.ReleaseAsync(id, 1));
        PurchaseOrderTestData.Ok(await Data.ReopenAsync(id, 2));
        await RawAsync($"UPDATE kernel.document SET document_date = '{LongAgo}' WHERE id = '{id}'; UPDATE kernel.party_role SET status = 'Inactive', version = version + 1 WHERE id = '{role}'; UPDATE kernel.party SET status = 'Inactive', version = version + 1 WHERE id = '{party}'");
        PurchaseOrderTestData.Ok(await AnonymiseAsync(party));
        const string Reference = "SELECT incoterm_place FROM purchasing.purchase_order WHERE id = @id";
        object? reference = await Data.ScalarAsync(Reference, ("id", id));
        JsonNode read = PurchaseOrderTestData.Ok(await Data.ReadAsync(id));
        Assert.Equal((true, true), (read["incotermPlace"] is null, read["incotermPlaceErased"]!.GetValue<bool>()));

        JsonNode updated = PurchaseOrderTestData.Ok(await Data.UpdateAsync(id, 3, SentBack(read)));
        Assert.Equal((true, true), (updated["incotermPlace"] is null, updated["incotermPlaceErased"]!.GetValue<bool>()));
        Assert.Equal(reference, await Data.ScalarAsync(Reference, ("id", id)));
        Assert.True(updated["supplierAddress"]!["erased"]!.GetValue<bool>());

        CommandReply refused = await Data.ReleaseAsync(id, 4);
        Assert.Equal((422, "R-DOC-01", "party_role_not_active"), (refused.Status, refused.RuleId, refused.Code));

        JsonNode replaced = PurchaseOrderTestData.Ok(await Data.UpdateAsync(id, 4, SentBack(updated).With("incotermPlace", PurchaseOrderTestData.Place)));
        Assert.Equal((PurchaseOrderTestData.Place, false), (Text(replaced, "incotermPlace"), replaced["incotermPlaceErased"]!.GetValue<bool>()));
        Assert.NotEqual(reference, await Data.ScalarAsync(Reference, ("id", id)));
        // A place that is not erased is still removed by leaving it out.
        JsonNode removed = PurchaseOrderTestData.Ok(await Data.UpdateAsync(id, 5, SentBack(replaced).With("incotermPlace", null)));
        Assert.Equal((true, false), (removed["incotermPlace"] is null, removed["incotermPlaceErased"]!.GetValue<bool>()));
        Assert.Equal(0L, await Data.LeaksAsync());
    }

    // ---- shared steps ---------------------------------------------------------------------------------------------------

    private const string Distinct = "SELECT count(DISTINCT value) FROM kernel.personal_data_value WHERE entity_id = @id AND field = @field";

    private const string Kept = "SELECT (SELECT p::text FROM kernel.party p WHERE p.id = @party) || (SELECT count(*) FROM kernel.personal_data_value v WHERE v.erased_at IS NOT NULL) || ' ' || (SELECT string_agg(d::text, '' ORDER BY d.id) FROM kernel.document d WHERE d.party_role_id = @role) " +
        "|| (SELECT count(*) FROM kernel.audit_event) || ' ' || (SELECT count(*) FROM kernel.outbox_event)";

    /// <summary>Every row of the orders, kernel's and module's, with their versions, and how many audit events and outbox events they have.</summary>
    private const string Documents = "SELECT concat_ws('|', (SELECT string_agg(d::text, '' ORDER BY d.id) FROM kernel.document d WHERE d.id = ANY(@ids)), (SELECT string_agg(l::text, '' ORDER BY l.id) FROM kernel.document_line l WHERE l.document_id = ANY(@ids)), " +
        "(SELECT string_agg(o::text, '' ORDER BY o.id) FROM purchasing.purchase_order o WHERE o.id = ANY(@ids)), (SELECT string_agg(e.id::text || e.changes::text, '' ORDER BY e.id) FROM kernel.audit_event e WHERE e.entity_id = ANY(@ids)), " +
        "(SELECT count(*) FROM kernel.audit_event e WHERE e.entity_type IN ('Document', 'DocumentLine', 'PurchaseOrder', 'PurchaseOrderLine')), (SELECT count(*) FROM kernel.outbox_event e WHERE e.aggregate_id = ANY(@ids)))";

    /// <summary>The value rows of the orders that are the buying company's own.</summary>
    private const string OtherValues = "SELECT string_agg(v::text, '' ORDER BY v.id) || count(*) FILTER (WHERE v.value IS NOT NULL) FROM kernel.personal_data_value v WHERE v.entity_id = ANY(@ids) AND (v.field LIKE 'billTo.%' OR v.field LIKE 'shipTo.%')";

    private static string Text(JsonNode node, string member) => node[member]!.GetValue<string>();

    private static string[] Companies(NamedDocuments? documents) => [.. documents!.Names.Select(name => name.Split(' ')[0])];

    private Dictionary<string, object?> Priced() => Data.Line().With("unitPrice", "2.5");

    private async Task<Guid> ReleasedAsync()
    {
        Guid id = await Data.ReleasableAsync();
        PurchaseOrderTestData.Ok(await Data.ReleaseAsync(id, 1));
        return id;
    }

    private async Task<Guid> RoleAsync(Guid party, Guid? company) =>
        PurchaseOrderTestData.Id(await PartyRoleBodies.CreateAsync(Data.Host, PartyRoleBodies.Create(party, await Data.TermsAsync("ROLE30"), company).With("incoterm", "FCA").With("incotermPlace", PurchaseOrderTestData.RolePlace), PurchaseOrderTestData.NewKey(), Ct));

    /// <summary>A natural person, whom PARTY.ANONYMISE accepts, with a Legal address and a Supplier role in SE01.</summary>
    private async Task<(Guid Party, Guid Role)> PersonAsync()
    {
        Guid party = PurchaseOrderTestData.Id(await Data.Host.PostAsync("/v1/kernel/parties", PartyBodies.Create(TestPersonalData.Name($"Person {Guid.NewGuid():N}"), partyType: "Person"), PurchaseOrderTestData.NewKey(), cancellationToken: Ct));
        await Data.FullAddressAsync(party, "First street", "Legal");
        return (party, await RoleAsync(party, null));
    }

    private async Task<Guid> CreateAsync(Guid role) => PurchaseOrderTestData.Id(await Data.CreateAsync(Data.Body(Priced()).With("supplierRoleId", role)));

    private async Task<Guid> CancelledAsync(Guid role)
    {
        Guid id = await CreateAsync(role);
        PurchaseOrderTestData.Ok(await Data.ReleaseAsync(id, 1));
        PurchaseOrderTestData.Ok(await Data.CancelAsync(id, 2));
        return id;
    }

    /// <summary>An order of a second company of the installation, released and cancelled there.</summary>
    private async Task<(Guid Company, Guid Role, Guid Order)> OrderOfSecondCompanyAsync(Guid party)
    {
        Guid company = await Data.Lifecycle.SecondCompanyAsync();
        Guid warehouse = await Data.Lifecycle.PostingSetupAsync(company);
        await Data.SeriesAsync(company);
        await Data.Access.AssignAsync(Data.BuyerId, Data.BuyerRole, company: company);
        PurchaseOrderTestData.Ok(await Data.Lifecycle.CreateItemCompanyAsync(Data.Item, company, PurchaseOrderTestData.NewKey()));
        Guid role = await RoleAsync(party, company);
        Guid id = PurchaseOrderTestData.Id(await Data.CreateAsync(Data.Body(Priced()).With("companyId", company).With("supplierRoleId", role).With("warehouseId", warehouse)));
        PurchaseOrderTestData.Ok(await Data.ReleaseAsync(id, 1));
        PurchaseOrderTestData.Ok(await Data.CancelAsync(id, 2));
        return (company, role, id);
    }

    /// <summary>The roles and then the party Inactive, as ANONYMISE asks.</summary>
    private async Task EndAsync(Guid party, params Guid[] roles)
    {
        foreach (Guid role in roles)
        {
            PurchaseOrderTestData.Ok(await PartyRoleBodies.CommandAsync(Data.Host, role, "deactivate", 1, PurchaseOrderTestData.NewKey(), Ct));
        }

        PurchaseOrderTestData.Ok(await PartyBodies.CommandAsync(Data.Host, party, "deactivate", 1, PurchaseOrderTestData.NewKey(), Ct));
    }

    private Task<CommandReply> AnonymiseAsync(Guid party) => PartyBodies.CommandAsync(Data.Host, party, "anonymise", 2, PurchaseOrderTestData.NewKey(), Ct);

    /// <summary>The body of an UPDATE that changes nothing: every member of the READ answer that UPDATE takes, as the answer has it.</summary>
    private static Dictionary<string, object?> SentBack(JsonNode read)
    {
        string[] header = ["documentDate", "companyId", "supplierRoleId", "currency", "warehouseId", "externalReference", "requestedReceiptDate", "supplierAddressId", "paymentTermsId", "incoterm", "incotermPlace"];
        string[] line = ["lineNumber", "itemId", "quantity", "unitCode", "unitPrice", "priceUnitQty", "discountPct", "warehouseId", "expectedDate", "supplierItemNumber"];
        Dictionary<string, object?> body = header.ToDictionary(member => member, member => (object?)read[member], StringComparer.Ordinal);
        body["lines"] = read["lines"]!.AsArray().Select(row => line.ToDictionary(member => member, member => (object?)row![member], StringComparer.Ordinal)).ToArray();
        return body;
    }

    private async Task<NamedDocuments?> RetainedAsync(Guid party, string now)
    {
        await using IKernelUnitOfWork unitOfWork = await Data.Host.Services.GetRequiredService<IUnitOfWorkFactory>().BeginAsync(UnitOfWorkContext.Installation, Ct);
        return await Data.Host.Services.GetRequiredService<IDocumentReferences>().RetainedOfPartyAsync(unitOfWork, party, DateTimeOffset.Parse(now, CultureInfo.InvariantCulture), Ct);
    }

    /// <summary>A statement past the triggers and foreign keys.</summary>
    private async Task RawAsync(string sql)
    {
        await using NpgsqlConnection raw = await PostgresFixture.OpenAsync(_database.SuperuserConnectionString, Ct);
        await using NpgsqlCommand command = new("SET session_replication_role = replica; " + sql, raw);
        await command.ExecuteNonQueryAsync(Ct);
    }
}
