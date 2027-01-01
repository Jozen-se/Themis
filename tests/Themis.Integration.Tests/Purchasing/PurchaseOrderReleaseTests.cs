using System.Text.Json.Nodes;
using Themis.Integration.Tests.MasterData;
using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;

namespace Themis.Integration.Tests.Purchasing;

/// <summary>PURCHASE_ORDER.RELEASE: its effects, its guards in the order a caller meets them, and the three addresses (milestone 3 step 5, release 5-3; S5-7, S5-8, S5-10, S5-13, D-90).</summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class PurchaseOrderReleaseTests : PurchaseOrderTestBase, IClassFixture<SeededDatabase>
{
    private static readonly string[] Texts = ["partyName", "attention", "line1", "line2", "postalCode", "city", "region"];

    public PurchaseOrderReleaseTests(PostgresFixture server, SeededDatabase database)
        : base(server, database)
    {
    }

    [Fact]
    public async Task D_90_S5_10_R_DOC_05_RELEASE_stores_amounts_open_quantities_tolerance_time_and_the_supplier_s_address_in_one_change()
    {
        await Data.Lifecycle.ItemUnitAsync(Data.Item, "BX", PurchaseOrderTestData.NewKey(), "100");
        (Guid party, Guid role) = await Data.SupplierAsync(change: body => body.With("overDeliveryTolerancePct", "5"));
        Guid address = await Data.FullAddressAsync(party, "Supplier street 9", "Legal");
        Guid id = PurchaseOrderTestData.Id(await Data.CreateAsync(Data.Body(
            Data.Line(1, "3").With("unitCode", "BX").With("unitPrice", "19.99").With("priceUnitQty", "10").With("discountPct", "7.5"), Data.Line(2, "7").With("unitPrice", "0")).With("supplierRoleId", role)));

        CommandReply reply = await Data.ReleaseAsync(id, 1);
        JsonNode order = PurchaseOrderTestData.Ok(reply);

        Assert.Equal(("\"2\"", "Released", 2), (reply.ETag, Text(order, "status"), order["version"]!.GetValue<int>()));
        Assert.Equal([("5.55", "300", "5"), ("0", "7", "5")], order["lines"]!.AsArray().Select(line => (Text(line!, "lineNetAmount"), Text(line!, "openQuantityBase"), Text(line!, "overReceiptTolerancePct"))));
        JsonNode supplier = order["supplierAddress"]!;
        Assert.Equal((address.ToString(), "SE", false), (Text(supplier, "addressId"), Text(supplier, "countryCode"), supplier["erased"]!.GetValue<bool>()));
        Assert.Equal(TestPersonalData.Name("Supplier street 9"), Text(supplier, "line1"));
        Assert.All(Texts, text => Assert.Contains(TestPersonalData.Sentinel, Text(supplier, text), StringComparison.Ordinal));
        // The order names no address of its own; the one the release took is beside it.
        Assert.Null(order["supplierAddressId"]);
        // What the command answered is what a read finds, its time included.
        Assert.Equal(order.ToJsonString(), PurchaseOrderTestData.Ok(await Data.ReadAsync(id)).ToJsonString());

        // S5-2, C-19: an order stores no exchange rate.
        Assert.Equal(1L, await Data.CountAsync("SELECT count(*) FROM kernel.document WHERE id = @id AND exchange_rate IS NULL AND party_address_snapshot IS NOT NULL", ("id", id)));
        Assert.Equal("Document 1, DocumentLine 2, PurchaseOrder 1, PurchaseOrderLine 2", await Data.ScalarAsync(
            "SELECT string_agg(entity_type || ' ' || n, ', ' ORDER BY entity_type) FROM (SELECT entity_type, count(*) AS n FROM kernel.audit_event WHERE command_id = (SELECT command_id FROM kernel.audit_event WHERE command_name = 'PURCHASE_ORDER.RELEASE' AND entity_type = 'Document' AND entity_id = @id) GROUP BY entity_type) t", ("id", id)));
        JsonNode payload = JsonNode.Parse((string)(await Data.ScalarAsync("SELECT string_agg(payload::text, '|') FROM kernel.outbox_event WHERE aggregate_id = @id AND event_type = 'PURCHASE_ORDER_RELEASED'", ("id", id)))!)!;
        Assert.NotNull(payload["changes"]!["releasedAt"]!["after"]);
        Assert.Equal(address.ToString(), payload["changes"]!["partyAddress.addressId"]!["after"]!.GetValue<string>());
        Assert.DoesNotContain("line1", payload.ToJsonString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0L, await Data.LeaksAsync());
    }

    /// <summary>
    /// Everything that can be wrong is wrong at once, and is put right in the order of the checks, so each answer is the first failure. The states are set past the
    /// commands, since several of them would be refused beside one another. A refused release keeps nothing.
    /// </summary>
    [Fact]
    public async Task D_90_S5_13_R_DOC_01_RELEASE_answers_the_first_guard_that_fails_in_the_order_of_its_locks()
    {
        Guid unit = await Data.Lifecycle.ItemUnitAsync(Data.Item, "BX", PurchaseOrderTestData.NewKey(), "100");
        Guid header = await Data.Lifecycle.WarehouseAsync("RELH");
        Guid other = await Data.Lifecycle.WarehouseAsync("RELL");
        Guid id = PurchaseOrderTestData.Id(await Data.CreateAsync(Data.Body(Data.Line().With("unitCode", "BX").With("warehouseId", other)).With("warehouseId", header)));
        string company = LifecycleTestData.Se01.ToString();
        (string Break, string Code, string Repair)[] guards =
        [
            ($"UPDATE kernel.company SET status = 'Inactive' WHERE id = '{company}'", "company_not_active", $"UPDATE kernel.company SET status = 'Active' WHERE id = '{company}'"),
            ($"UPDATE kernel.party_role SET status = 'Blocked' WHERE id = '{Data.Role}'", "party_role_not_active", $"UPDATE kernel.party_role SET status = 'Active' WHERE id = '{Data.Role}'"),
            ($"UPDATE kernel.document SET warehouse_id = NULL WHERE id = '{id}'", "header_warehouse_required", $"UPDATE kernel.document SET warehouse_id = '{header}' WHERE id = '{id}'"),
            ($"UPDATE kernel.warehouse SET status = 'Blocked' WHERE id = '{header}'", "warehouse_not_active", $"UPDATE kernel.warehouse SET status = 'Active' WHERE id = '{header}'"),
            ($"UPDATE kernel.document_line SET line_status = 'Cancelled' WHERE document_id = '{id}'", "no_open_lines", $"UPDATE kernel.document_line SET line_status = 'Open' WHERE document_id = '{id}'"),
            ($"UPDATE kernel.item SET item_type = 'Service' WHERE id = '{Data.Item}'", "item_not_stocked", $"UPDATE kernel.item SET item_type = 'Stocked' WHERE id = '{Data.Item}'"),
            ($"UPDATE kernel.item_company SET status = 'Blocked' WHERE item_id = '{Data.Item}'", "item_not_active", $"UPDATE kernel.item_company SET status = 'Active' WHERE item_id = '{Data.Item}'"),
            ($"UPDATE kernel.item_company SET purchase_allowed = false WHERE item_id = '{Data.Item}'", "item_purchase_not_allowed", $"UPDATE kernel.item_company SET purchase_allowed = true WHERE item_id = '{Data.Item}'"),
            ($"UPDATE kernel.item_unit SET for_purchase = false, for_sales = true WHERE id = '{unit}'", "line_unit_not_allowed", $"UPDATE kernel.item_unit SET for_purchase = true WHERE id = '{unit}'"),
            ("SELECT 1", "unit_price_required", $"UPDATE kernel.document_line SET unit_price = 0 WHERE document_id = '{id}'"),
            ($"UPDATE kernel.warehouse SET status = 'Inactive' WHERE id = '{other}'", "warehouse_not_active", $"UPDATE kernel.warehouse SET status = 'Active' WHERE id = '{other}'"),
            ($"UPDATE kernel.item_unit SET factor_to_base = 50 WHERE id = '{unit}'", "line_base_quantity_stale", $"UPDATE kernel.item_unit SET factor_to_base = 100 WHERE id = '{unit}'"),
        ];
        foreach ((string broken, _, _) in guards)
        {
            await Data.ScalarAsync(broken);
        }

        foreach ((_, string code, string repair) in guards)
        {
            await RefusedAsync(id, 1, 422, "R-DOC-01", code);
            await Data.ScalarAsync(repair);
        }

        await RefusedAsync(id, 1, 422, "R-DOC-01", "supplier_address_missing");
        await Data.FullAddressAsync(Data.Party, "Supplier street 2", "Legal");
        PurchaseOrderTestData.Ok(await Data.ReleaseAsync(id, 1));
    }

    [Fact]
    public async Task D_90_S5_13_R_DOC_01_the_first_line_that_fails_is_named_in_line_order()
    {
        Guid id = await Data.ReleasableAsync(Data.Line(3), Data.Line(1).With("unitPrice", "1"), Data.Line(2));
        CommandReply refused = await Data.ReleaseAsync(id, 1);
        Assert.Equal((422, "unit_price_required"), (refused.Status, refused.Code));
        Assert.Equal(("unitPrice", "2"), (Text(refused.Json!["errors"]![0]!["details"]!, "field"), Text(refused.Json!["errors"]![0]!["details"]!, "lineNumber")));
    }

    [Fact]
    public async Task R_API_02_R_DOC_01_D_90_a_wrong_status_is_answered_before_any_guard_and_a_stale_version_and_an_unknown_order_as_for_every_command()
    {
        Guid id = await Data.ReleasableAsync();
        await RefusedAsync(id, 7, 412, "R-API-02", "version_stale");
        CommandReply early = await Data.ReopenAsync(id, 1);
        Assert.Equal((422, "R-DOC-01", "transition_not_allowed"), (early.Status, early.RuleId, early.Code));

        PurchaseOrderTestData.Ok(await Data.ReleaseAsync(id, 1));
        // The supplier is Blocked now, and the answer is still about the order's status.
        PurchaseOrderTestData.Ok(await PartyRoleBodies.CommandAsync(Data.Host, Data.Role, "block", 1, PurchaseOrderTestData.NewKey(), Ct));
        await RefusedAsync(id, 2, 422, "R-DOC-01", "transition_not_allowed");
        CommandReply update = await Data.UpdateAsync(id, 2, Data.Change());
        Assert.Equal((422, "R-DOC-02", "document_not_draft"), (update.Status, update.RuleId, update.Code));

        foreach (CommandReply missing in new[] { await Data.ReleaseAsync(Guid.NewGuid(), 1), await Data.ReopenAsync(Guid.NewGuid(), 1) })
        {
            Assert.Equal((404, "document_not_found"), (missing.Status, missing.Code));
        }
    }

    [Fact]
    public async Task R_MON_02_S5_10_a_net_amount_beyond_its_column_is_refused_and_names_the_line()
    {
        Guid id = await Data.ReleasableAsync(Data.Line(1).With("unitPrice", "1"), Data.Line(2, "99999999999999").With("unitPrice", "99999999999999"));
        await RefusedAsync(id, 1, 400, null, "value_out_of_range");
        Assert.Equal("2", Text((await Data.ReleaseAsync(id, 1)).Json!["errors"]![0]!["details"]!, "lineNumber"));
    }

    [Theory]
    [InlineData("JPY", 0, "3", "0.5", "2")]
    [InlineData("KWD", 3, "1", "1.0005", "1.001")]
    public async Task R_MON_02_S5_10_the_net_amount_is_rounded_to_the_minor_units_of_the_order_s_currency(string currency, int minorUnits, string quantity, string price, string expected)
    {
        // No command makes a currency, and the fixture has only ones with two decimals.
        await Data.ScalarAsync("INSERT INTO kernel.currency (id, code, name, minor_units, created_at, created_by, updated_at, updated_by) SELECT gen_random_uuid(), @code, 'Test currency', @units, created_at, created_by, updated_at, updated_by FROM kernel.currency WHERE code = 'SEK'", ("code", currency), ("units", minorUnits));
        await Data.ReleasableAsync();
        Guid id = PurchaseOrderTestData.Id(await Data.CreateAsync(Data.Body(Data.Line(quantity: quantity).With("unitPrice", price)).With("currency", currency)));
        Assert.Equal(expected, Text(PurchaseOrderTestData.Ok(await Data.ReleaseAsync(id, 1))["lines"]![0]!, "lineNetAmount"));
    }

    /// <summary>The line was written in kilograms, the item is counted in pieces since, and a unit KGM of one piece makes 1.5 look right again.</summary>
    [Fact]
    public async Task R_INV_02_S5_10_a_base_quantity_finer_than_the_item_s_new_base_unit_is_refused()
    {
        PurchaseOrderTestData.Ok(await Data.Lifecycle.UpdateItemAsync(Data.Item, 1, PurchaseOrderTestData.NewKey(), baseUnit: "KGM"));
        Guid id = await Data.ReleasableAsync(Data.Line(quantity: "1.5").With("unitPrice", "1"));
        PurchaseOrderTestData.Ok(await Data.Lifecycle.UpdateItemAsync(Data.Item, 2, PurchaseOrderTestData.NewKey(), baseUnit: "H87"));
        await RefusedAsync(id, 1, 422, "R-DOC-01", "line_unit_not_allowed");
        await Data.Lifecycle.ItemUnitAsync(Data.Item, "KGM", PurchaseOrderTestData.NewKey(), "1");
        await RefusedAsync(id, 1, 422, "R-INV-02", "quantity_precision");
    }

    /// <summary>The order is of 2026-06-15: the first day of an address counts, its last one does not (D-88).</summary>
    [Fact]
    public async Task S5_8_D_88_a_named_address_must_be_valid_on_the_document_date_and_without_one_the_Legal_address_of_that_date_is_taken()
    {
        Guid first = await Data.FullAddressAsync(Data.Party, "Before", "Legal", "2026-01-01", "2026-06-15");
        Guid ended = await Data.FullAddressAsync(Data.Party, "Ended", "ShipTo", "2026-01-01", "2026-06-15");
        Guid later = await Data.FullAddressAsync(Data.Party, "Later", "ShipTo", "2026-06-16");
        Guid usable = await Data.FullAddressAsync(Data.Party, "Usable", "ShipTo", "2026-06-15", "2026-06-16");
        Guid unnamed = PurchaseOrderTestData.Id(await Data.CreateAsync(Data.Body(Priced())));
        await RefusedAsync(unnamed, 1, 422, "R-DOC-01", "supplier_address_missing");
        foreach (Guid address in new[] { first, ended, later })
        {
            await RefusedAsync(PurchaseOrderTestData.Id(await Data.CreateAsync(Data.Body(Priced()).With("supplierAddressId", address))), 1, 422, "R-DOC-01", "supplier_address_not_valid");
        }

        Guid named = PurchaseOrderTestData.Id(await Data.CreateAsync(Data.Body(Priced()).With("supplierAddressId", usable)));
        Assert.Equal(usable.ToString(), Text(PurchaseOrderTestData.Ok(await Data.ReleaseAsync(named, 1))["supplierAddress"]!, "addressId"));
        Guid second = await Data.FullAddressAsync(Data.Party, "After", "Legal", "2026-06-15");
        Assert.Equal(second.ToString(), Text(PurchaseOrderTestData.Ok(await Data.ReleaseAsync(unnamed, 1))["supplierAddress"]!, "addressId"));
    }

    [Fact]
    public async Task R_MD_03_S5_8_an_address_anonymised_since_the_draft_named_it_refuses_the_release_and_an_anonymised_Legal_one_counts_as_none()
    {
        Guid named = await Data.FullAddressAsync(Data.Party, "Named", "ShipTo", validTo: "2027-06-01");
        Guid legal = await Data.FullAddressAsync(Data.Party, "Legal", "Legal", validTo: "2027-06-01");
        Guid first = PurchaseOrderTestData.Id(await Data.CreateAsync(Data.Body(Priced()).With("supplierAddressId", named)));
        Guid second = PurchaseOrderTestData.Id(await Data.CreateAsync(Data.Body(Priced())));
        foreach (Guid address in new[] { named, legal })
        {
            PurchaseOrderTestData.Ok(await PartyDetailBodies.ChangeAsync(Data.Host, PartyDetailBodies.AddressesRoute, address, "anonymise", 1, null, PurchaseOrderTestData.NewKey(), Ct));
        }

        await RefusedAsync(first, 1, 422, "R-DOC-01", "supplier_address_not_valid");
        await RefusedAsync(second, 1, 422, "R-DOC-01", "supplier_address_missing");
    }

    /// <summary>The only test of this class that gives the company or its site an address.</summary>
    [Fact]
    public async Task S5_8_bill_to_and_ship_to_are_the_company_s_own_and_a_second_release_writes_all_three_anew_an_absent_one_as_empty()
    {
        Guid own = (Guid)(await Data.ScalarAsync("SELECT party_id FROM kernel.company WHERE id = @id", ("id", LifecycleTestData.Se01)))!;
        Guid id = await Data.ReleasableAsync();
        JsonNode none = PurchaseOrderTestData.Ok(await Data.ReleaseAsync(id, 1));
        Assert.Equal((true, true), (none["billTo"] is null, none["shipTo"] is null));

        Guid legal = await Data.FullAddressAsync(own, "Company street 1", "Legal");
        JsonNode byLegal = await AgainAsync(id, 2);
        Assert.Equal((legal.ToString(), true), (Text(byLegal["billTo"]!, "addressId"), byLegal["shipTo"] is null));

        await Data.FullAddressAsync(own, "Invoices early", "BillTo", "2026-01-01");
        Guid[] latest = [await Data.FullAddressAsync(own, "Invoices late", "BillTo", "2026-03-01"), await Data.FullAddressAsync(own, "Invoices late too", "BillTo", "2026-03-01")];
        await Data.FullAddressAsync(own, "Invoices next year", "BillTo", "2027-01-01");
        // The address of a site is taken as the site names it, here one that has ended.
        Guid dock = await Data.FullAddressAsync(own, "Dock 4", "ShipTo", "2026-01-01", "2026-02-01");
        await SiteAddressAsync(dock);
        JsonNode all = await AgainAsync(id, 4);
        Assert.Equal((latest.Min().ToString(), dock.ToString()), (Text(all["billTo"]!, "addressId"), Text(all["shipTo"]!, "addressId")));
        Assert.Equal((Milestone1LegalName(), TestPersonalData.Name("Dock 4")), (Text(all["shipTo"]!, "partyName"), Text(all["shipTo"]!, "line1")));

        await SiteAddressAsync(null);
        JsonNode without = await AgainAsync(id, 6);
        Assert.Equal((true, latest.Min().ToString()), (without["shipTo"] is null, Text(without["billTo"]!, "addressId")));
        Assert.Equal(without.ToJsonString(), PurchaseOrderTestData.Ok(await Data.ReadAsync(id)).ToJsonString());
        Assert.Equal(0L, await Data.LeaksAsync());
    }

    /// <summary>The design note's Q9, as the development notes state it: the stored answer of a command holds the texts until it expires, and the caller needs no READ.</summary>
    [Fact]
    public async Task R_API_01_D_73_a_caller_with_RELEASE_alone_gets_the_addresses_and_the_stored_answer_holds_them()
    {
        (Guid user, string subject) = await Data.Access.CreateUserAsync();
        await Data.Access.AssignAsync(user, (await Data.Access.CreateRoleAsync("PURCHASE_ORDER.RELEASE")).Id);
        Guid id = await Data.ReleasableAsync();
        string key = PurchaseOrderTestData.NewKey();

        CommandReply reply = await Data.ReleaseAsync(id, 1, subject, key);
        Assert.Equal(TestPersonalData.Name("Supplier street 1"), Text(PurchaseOrderTestData.Ok(reply)["supplierAddress"]!, "line1"));
        Assert.Equal(403, (await Data.ReadAsync(id, subject: subject)).Status);
        Assert.Equal(reply.Body, (await Data.ReleaseAsync(id, 1, subject, key)).Body);
        Assert.Equal(1L, await Data.CountAsync("SELECT count(*) FROM kernel.idempotency_record r WHERE r.key = @key AND strpos(r::text, 'Supplier street 1') > 0", ("key", key)));
    }

    private Dictionary<string, object?> Priced() => Data.Line().With("unitPrice", "2.5");

    private static string Milestone1LegalName() => Themis.Kernel.Organisation.Milestone1OrganisationFixture.LegalName;

    /// <summary>REOPEN and RELEASE again; the version is that of the Released order.</summary>
    private async Task<JsonNode> AgainAsync(Guid id, long version)
    {
        PurchaseOrderTestData.Ok(await Data.ReopenAsync(id, version));
        return PurchaseOrderTestData.Ok(await Data.ReleaseAsync(id, version + 1));
    }

    private async Task SiteAddressAsync(Guid? address) =>
        PurchaseOrderTestData.Ok(await Data.Host.PostAsync(OrganisationBodies.SiteUpdate(LifecycleTestData.Site), new { name = "Site", addressId = address }, PurchaseOrderTestData.NewKey(), $"\"{await Data.Lifecycle.VersionAsync("site", LifecycleTestData.Site)}\"", cancellationToken: Ct));

    private async Task RefusedAsync(Guid id, long version, int status, string? rule, string code)
    {
        const string Kept = "SELECT (SELECT d::text FROM kernel.document d WHERE d.id = @id) || (SELECT o::text FROM purchasing.purchase_order o WHERE o.id = @id) || (SELECT count(*) FROM kernel.personal_data_value) || ' ' || (SELECT count(*) FROM kernel.audit_event) || ' ' || (SELECT count(*) FROM kernel.outbox_event)";
        object? before = await Data.ScalarAsync(Kept, ("id", id));
        CommandReply refused = await Data.ReleaseAsync(id, version);
        Assert.True((refused.Status, refused.RuleId, refused.Code) == (status, rule, code), $"Expected {status} {rule} {code}: {refused.Status} {refused.Body}");
        Assert.Equal(before, await Data.ScalarAsync(Kept, ("id", id)));
    }

    private static string Text(JsonNode node, string member) => node[member]!.GetValue<string>();
}
