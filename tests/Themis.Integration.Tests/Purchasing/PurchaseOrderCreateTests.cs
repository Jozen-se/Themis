using System.Text.Json.Nodes;
using Themis.Integration.Tests.MasterData;
using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;

namespace Themis.Integration.Tests.Purchasing;

/// <summary>PURCHASE_ORDER.CREATE (milestone 3 step 5, release 5-2; P35-6, S5-6, D-90): every member with its default, what the supplier role gives, every refusal, and the rows, audit entries and event of one command.</summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class PurchaseOrderCreateTests : PurchaseOrderTestBase, IClassFixture<SeededDatabase>
{
    public PurchaseOrderCreateTests(PostgresFixture server, SeededDatabase database)
        : base(server, database)
    {
    }

    [Fact]
    public async Task D_90_S5_6_a_purchase_order_with_the_required_members_only_is_a_numbered_Draft_with_the_defaults_and_the_terms_of_its_supplier_role()
    {
        Dictionary<string, object?> body = new(StringComparer.Ordinal) { ["companyId"] = LifecycleTestData.Se01, ["supplierRoleId"] = Data.Role, ["documentDate"] = LifecycleTestData.June };
        JsonNode empty = PurchaseOrderTestData.Ok(await Data.CreateAsync(body));

        Assert.Equal(("Draft", "PURCHASE_ORDER", "2026-06-15", 1), (Text(empty, "status"), Text(empty, "documentType"), Text(empty, "documentDate"), empty["version"]!.GetValue<int>()));
        Assert.StartsWith("PO-", Text(empty, "documentNumber"), StringComparison.Ordinal);
        Assert.Equal(("SEK", Data.Terms.ToString(), "FCA", PurchaseOrderTestData.RolePlace), (Text(empty, "currency"), Text(empty, "paymentTermsId"), Text(empty, "incoterm"), Text(empty, "incotermPlace")));
        foreach (string member in new[] { "warehouseId", "externalReference", "requestedReceiptDate", "supplierAddressId", "reason" })
        {
            Assert.Null(empty[member]);
        }

        Assert.Empty(empty["lines"]!.AsArray());

        // A line: the base unit, a price for 1, no discount, the header's warehouse; the base quantity is the quantity.
        JsonNode line = Assert.Single(PurchaseOrderTestData.Ok(await Data.CreateAsync(Data.Body()))["lines"]!.AsArray())!;
        Assert.Equal(("H87", 10m, 10m, 1m, 0m), (Text(line, "unitCode"), Number(line, "quantity"), Number(line, "quantityBase"), Number(line, "priceUnitQty"), Number(line, "discountPct")));
        Assert.Equal((LifecycleTestData.DefaultWarehouse.ToString(), "Open"), (Text(line, "warehouseId"), Text(line, "lineStatus")));
        foreach (string member in new[] { "unitPrice", "expectedDate", "supplierItemNumber" })
        {
            Assert.Null(line[member]);
        }
    }

    [Fact]
    public async Task D_90_S5_6_every_member_of_a_purchase_order_is_stored_and_read_back_and_D_73_the_place_is_plain_in_no_row_event_or_log()
    {
        Guid terms = await Data.TermsAsync("PO60");
        Guid address = await Data.AddressAsync(Data.Party);
        Guid warehouse = await Data.Lifecycle.WarehouseAsync($"W{Guid.NewGuid():N}"[..8].ToUpperInvariant());
        await Data.Lifecycle.ItemUnitAsync(Data.Item, "BX", PurchaseOrderTestData.NewKey(), "100");
        Dictionary<string, object?> body = Data.Body(
            Data.Line(7, "2.5").With("unitCode", "BX").With("unitPrice", "12.345678").With("priceUnitQty", "100").With("discountPct", "7.5").With("warehouseId", warehouse).With("expectedDate", "2026-07-01").With("supplierItemNumber", "  SUP-77 "))
            .With("currency", "EUR").With("externalReference", "Quote 17").With("requestedReceiptDate", "2026-07-02").With("supplierAddressId", address).With("paymentTermsId", terms).With("incoterm", "DAP").With("incotermPlace", $"  {PurchaseOrderTestData.Place} ");

        CommandReply reply = await Data.CreateAsync(body);
        JsonNode created = PurchaseOrderTestData.Ok(reply);
        Guid id = PurchaseOrderTestData.Id(reply);
        Assert.Equal("\"1\"", reply.ETag);
        Assert.Equal(("EUR", "Quote 17", "2026-07-02", address.ToString(), terms.ToString(), "DAP", PurchaseOrderTestData.Place),
            (Text(created, "currency"), Text(created, "externalReference"), Text(created, "requestedReceiptDate"), Text(created, "supplierAddressId"), Text(created, "paymentTermsId"), Text(created, "incoterm"), Text(created, "incotermPlace")));
        Assert.False(created["incotermPlaceErased"]!.GetValue<bool>());
        JsonNode line = Assert.Single(created["lines"]!.AsArray())!;
        Assert.Equal((7, "BX", 2.5m, 250m, 12.345678m, 100m, 7.5m), (line["lineNumber"]!.GetValue<int>(), Text(line, "unitCode"), Number(line, "quantity"), Number(line, "quantityBase"), Number(line, "unitPrice"), Number(line, "priceUnitQty"), Number(line, "discountPct")));
        Assert.Equal((warehouse.ToString(), "2026-07-01", "SUP-77"), (Text(line, "warehouseId"), Text(line, "expectedDate"), Text(line, "supplierItemNumber")));
        Assert.Equal(created.ToJsonString(), PurchaseOrderTestData.Ok(await Data.ReadAsync(id)).ToJsonString());

        // R-AUD-01: one entry for the document, one for each row of the order and the line; the place is a reference in the audit trail and in the module's row.
        Assert.Equal("Document 1, DocumentLine 1, PurchaseOrder 1, PurchaseOrderLine 1", await Data.ScalarAsync(
            "SELECT string_agg(entity_type || ' ' || n, ', ' ORDER BY entity_type) FROM (SELECT entity_type, count(*) AS n FROM kernel.audit_event WHERE command_name = 'PURCHASE_ORDER.CREATE' AND command_id = (SELECT command_id FROM kernel.audit_event WHERE entity_type = 'PurchaseOrder' AND entity_id = @id) GROUP BY entity_type) t", ("id", id)));
        Assert.Equal(1L, await Data.CountAsync("SELECT count(*) FROM kernel.audit_event WHERE entity_type = 'PurchaseOrder' AND entity_id = @id AND jsonb_typeof(changes->'incotermPlace'->'after') = 'object'", ("id", id)));
        Assert.Equal(PurchaseOrderTestData.Place, await Data.ScalarAsync("SELECT v.value FROM kernel.personal_data_value v JOIN purchasing.purchase_order o ON o.incoterm_place = v.id WHERE o.id = @id", ("id", id)));
        Assert.Equal(0L, await Data.LeaksAsync());
        Assert.DoesNotContain(Data.Host.Logs.Lines, entry => entry.Message.Contains(TestPersonalData.Sentinel, StringComparison.Ordinal));

        // D-44, S5-12: one event with the extension's changed fields and the lines; neither the place nor that it changed.
        JsonNode payload = JsonNode.Parse((string)(await Data.ScalarAsync("SELECT payload::text FROM kernel.outbox_event WHERE aggregate_id = @id AND event_type = 'PURCHASE_ORDER_CREATED' AND (SELECT count(*) FROM kernel.outbox_event WHERE aggregate_id = @id) = 1", ("id", id)))!)!;
        string text = payload.ToJsonString();
        foreach (string field in new[] { "requestedReceiptDate", "incoterm", "paymentTermsId", "supplierAddressId", "unitPrice" })
        {
            Assert.Contains($"\"{field}\"", text, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("incotermPlace", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, null, "FCA", PurchaseOrderTestData.RolePlace)]
    [InlineData("DAP", null, "DAP", null)]
    [InlineData(null, PurchaseOrderTestData.Place, null, PurchaseOrderTestData.Place)]
    [InlineData(null, "   ", "FCA", PurchaseOrderTestData.RolePlace)]
    public async Task D_90_S5_6_incoterm_and_place_are_one_term_so_the_role_gives_both_or_neither(string? incoterm, string? place, string? expectedIncoterm, string? expectedPlace)
    {
        JsonNode created = PurchaseOrderTestData.Ok(await Data.CreateAsync(Data.Body().With("incoterm", incoterm).With("incotermPlace", place)));
        Assert.Equal((expectedIncoterm, expectedPlace), (created["incoterm"]?.GetValue<string>(), created["incotermPlace"]?.GetValue<string>()));
    }

    [Fact]
    public async Task D_90_S5_6_what_was_copied_from_the_role_does_not_follow_the_role_afterwards()
    {
        Guid id = PurchaseOrderTestData.Id(await Data.CreateAsync(Data.Body()));
        Guid terms = await Data.TermsAsync("PO60");
        PurchaseOrderTestData.Ok(await PartyRoleBodies.CommandAsync(Data.Host, Data.Role, "update", 1, PurchaseOrderTestData.NewKey(), Ct, PartyRoleBodies.Fields(terms).With("incoterm", "EXW")));

        JsonNode read = PurchaseOrderTestData.Ok(await Data.ReadAsync(id));
        Assert.Equal((Data.Terms.ToString(), "FCA", PurchaseOrderTestData.RolePlace), (Text(read, "paymentTermsId"), Text(read, "incoterm"), Text(read, "incotermPlace")));
    }

    /// <summary>The refusals a body alone causes; each is a 400 or the named rule, and nothing is kept.</summary>
    public static TheoryData<string, string, object?, int, string?, string> Refusals => new()
    {
        { "", "companyId", Guid.Empty, 400, null, "company_required" },
        { "", "supplierRoleId", Guid.Empty, 400, null, "party_role_required" },
        { "", "documentDate", null, 400, null, "document_date_required" },
        { "", "documentDate", "1899-12-31", 400, null, "date_out_of_range" },
        { "", "requestedReceiptDate", "3000-01-01", 400, null, "date_out_of_range" },
        { "", "externalReference", new string('x', 201), 400, null, "external_reference_too_long" },
        { "", "incoterm", "XXX", 400, null, "incoterm_unknown" },
        { "", "incotermPlace", "ZPD8" + new string('x', 97), 400, null, "incoterm_place_too_long" },
        { "", "supplierRoleId", "01980000-0000-7000-8000-0000000000aa", 400, null, "party_role_unknown" },
        { "", "currency", "XXX", 400, null, "currency_unknown" },
        { "", "paymentTermsId", "01980000-0000-7000-8000-0000000000aa", 400, null, "payment_terms_unknown" },
        { "", "supplierAddressId", "01980000-0000-7000-8000-0000000000aa", 400, null, "supplier_address_unknown" },
        { "", "warehouseId", "01980000-0000-7000-8000-0000000000aa", 400, null, "warehouse_unknown" },
        { "line", "lineNumber", null, 400, null, "line_number_required" },
        { "line", "lineNumber", 0, 400, null, "line_number_not_positive" },
        { "line", "itemId", Guid.Empty, 400, null, "line_item_required" },
        { "line", "itemId", "01980000-0000-7000-8000-0000000000aa", 400, null, "line_item_unknown" },
        { "line", "quantity", null, 400, null, "line_quantity_required" },
        { "line", "quantity", "0", 400, null, "line_quantity_not_positive" },
        { "line", "quantity", "-1", 400, null, "line_quantity_not_positive" },
        { "line", "quantity", "100000000000000", 400, null, "value_out_of_range" },
        { "line", "quantity", "1.5", 422, "R-INV-02", "quantity_precision" },
        { "line", "unitPrice", "-1", 400, null, "unit_price_negative" },
        { "line", "priceUnitQty", "0", 400, null, "price_unit_qty_invalid" },
        { "line", "discountPct", "101", 400, null, "discount_out_of_range" },
        { "line", "unitCode", "BX", 422, "R-DOC-01", "line_unit_not_allowed" },
        { "line", "warehouseId", "01980000-0000-7000-8000-0000000000aa", 400, null, "line_warehouse_unknown" },
        { "line", "expectedDate", "1899-12-31", 400, null, "date_out_of_range" },
        { "line", "supplierItemNumber", "  ", 400, null, "supplier_item_number_invalid" },
        { "line", "supplierItemNumber", "12345678901234567890123456789012345678901", 400, null, "supplier_item_number_invalid" },
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task D_90_R_API_05_a_purchase_order_with_a_member_out_of_its_bounds_is_refused_and_nothing_is_kept(string part, string member, object? value, int status, string? rule, string code)
    {
        Dictionary<string, object?> body = part == "line" ? Data.Body(Data.Line().With(member, value)) : Data.Body().With(member, value);
        await RefusedAsync(body, status, rule, code);
    }

    [Fact]
    public async Task D_90_R_DOC_01_an_order_needs_Active_master_data_of_its_own_company_and_unique_line_numbers()
    {
        await RefusedAsync(Data.Body(Data.Line(), Data.Line()), 400, null, "line_number_duplicate");
        Dictionary<string, object?> withoutWarehouse = Data.Body().With("warehouseId", null);
        await RefusedAsync(withoutWarehouse, 400, null, "line_warehouse_required");

        // An address of another party is not the supplier's, and neither is one whose personal data is erased.
        (Guid otherParty, Guid otherRole) = await Data.SupplierAsync();
        await RefusedAsync(Data.Body().With("supplierAddressId", await Data.AddressAsync(otherParty)), 400, null, "supplier_address_unknown");
        Guid erased = await Data.AddressAsync(Data.Party, validTo: "2026-02-01");
        PurchaseOrderTestData.Ok(await PartyDetailBodies.ChangeAsync(Data.Host, PartyDetailBodies.AddressesRoute, erased, "anonymise", 1, new { }, PurchaseOrderTestData.NewKey(), Ct));
        await RefusedAsync(Data.Body().With("supplierAddressId", erased), 400, null, "supplier_address_unknown");
        // S5-13: whether an address is valid on a date is asked at RELEASE, not of a draft.
        PurchaseOrderTestData.Ok(await Data.CreateAsync(Data.Body().With("supplierAddressId", await Data.AddressAsync(Data.Party, validFrom: "2026-12-01"))));

        PurchaseOrderTestData.Ok(await PartyRoleBodies.CommandAsync(Data.Host, otherRole, "block", 1, PurchaseOrderTestData.NewKey(), Ct));
        await RefusedAsync(Data.Body().With("supplierRoleId", otherRole), 422, "R-DOC-01", "party_role_not_active");

        string code = $"W{Guid.NewGuid():N}"[..8].ToUpperInvariant();
        Guid blocked = await Data.Lifecycle.WarehouseAsync(code);
        PurchaseOrderTestData.Ok(await Data.Lifecycle.WarehouseCommandAsync(blocked, "block", 1, PurchaseOrderTestData.NewKey(), "Full"));
        await RefusedAsync(Data.Body().With("warehouseId", blocked), 422, "R-DOC-01", "warehouse_not_active");

        (Guid item, Guid row) = await Data.Lifecycle.ItemAsync($"POB-{Guid.NewGuid():N}"[..20].ToUpperInvariant());
        PurchaseOrderTestData.Ok(await Data.Lifecycle.ItemCompanyAsync(row, "block", 1, PurchaseOrderTestData.NewKey(), "Recalled"));
        await RefusedAsync(Data.Body(Data.Line(item: item)), 422, "R-DOC-01", "item_not_active");
    }

    [Fact]
    public async Task D_90_S5_3_a_pack_unit_for_Sales_only_is_refused_on_a_purchase_order_line()
    {
        await Data.Lifecycle.ItemUnitAsync(Data.Item, "PK", PurchaseOrderTestData.NewKey(), "10", "Sales");
        await RefusedAsync(Data.Body(Data.Line().With("unitCode", "PK")), 422, "R-DOC-01", "line_unit_not_allowed");
    }

    /// <summary>P35-6: the number comes from a series of the company that NUMBER_SERIES.CREATE made; without one there is no order.</summary>
    [Fact]
    public async Task R_DOC_08_P35_6_a_company_without_a_PURCHASE_ORDER_series_gets_no_order()
    {
        Guid company = await Data.Access.CreateUpdatableCompanyAsync("Europe/Stockholm");
        await Data.Access.AssignAsync(Data.BuyerId, Data.BuyerRole, company: company);
        (_, Guid role) = await Data.SupplierAsync(company);
        Dictionary<string, object?> body = Data.Body().With("companyId", company).With("supplierRoleId", role).With("warehouseId", null);
        body["lines"] = Array.Empty<object>();
        CommandReply refused = await Data.CreateAsync(body);
        Assert.Equal((422, "R-DOC-08", "number_series_missing"), (refused.Status, refused.RuleId, refused.Code));
        await Data.SeriesAsync(company);
        Assert.Equal("PO-00001", Text(PurchaseOrderTestData.Ok(await Data.CreateAsync(body)), "documentNumber"));
    }

    [Fact]
    public async Task R_API_01_the_same_key_gives_the_same_order_once_and_P35_6_numbers_follow_each_other()
    {
        string key = PurchaseOrderTestData.NewKey();
        CommandReply first = await Data.CreateAsync(Data.Body(), key);
        CommandReply again = await Data.CreateAsync(Data.Body(), key);
        Assert.Equal((PurchaseOrderTestData.Id(first), true), (PurchaseOrderTestData.Id(again), again.Replayed));

        int number = int.Parse(Text(first.Json!, "documentNumber")[3..], System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal($"PO-{number + 1:00000}", Text(PurchaseOrderTestData.Ok(await Data.CreateAsync(Data.Body())), "documentNumber"));
    }

    private async Task RefusedAsync(Dictionary<string, object?> body, int status, string? rule, string code)
    {
        const string Rows = "SELECT (SELECT count(*) FROM kernel.document) + (SELECT count(*) FROM purchasing.purchase_order) + (SELECT count(*) FROM kernel.audit_event WHERE command_name = 'PURCHASE_ORDER.CREATE')";
        long before = await Data.CountAsync(Rows);
        CommandReply refused = await Data.CreateAsync(body);
        Assert.True((refused.Status, refused.RuleId, refused.Code) == (status, rule, code), $"Expected {status} {rule} {code}: {refused.Status} {refused.Body}");
        Assert.DoesNotContain(TestPersonalData.Sentinel, refused.Body, StringComparison.Ordinal);
        Assert.Equal(before, await Data.CountAsync(Rows));
    }

    private static string Text(JsonNode node, string member) => node[member]!.GetValue<string>();

    private static decimal Number(JsonNode node, string member) => decimal.Parse(Text(node, member), System.Globalization.CultureInfo.InvariantCulture);
}
