using System.Text.Json.Nodes;
using Themis.Integration.Tests.MasterData;
using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;

namespace Themis.Integration.Tests.Purchasing;

/// <summary>PURCHASE_ORDER.UPDATE and CANCEL (milestone 3 step 5, release 5-2; S5-6, D-90): the whole draft replaced on its version, the lines by number, the fixed members, the Incoterm place, and the end of a draft.</summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class PurchaseOrderChangeTests : PurchaseOrderTestBase, IClassFixture<SeededDatabase>
{
    private static readonly string[] Emptied = ["paymentTermsId", "incoterm", "incotermPlace", "supplierAddressId", "requestedReceiptDate", "externalReference"];

    public PurchaseOrderChangeTests(PostgresFixture server, SeededDatabase database)
        : base(server, database)
    {
    }

    /// <summary>The planner's ruling on the design note: nothing is copied from the role again, so a caller sends back what shall stay.</summary>
    [Fact]
    public async Task D_90_S5_6_R_DOC_02_an_UPDATE_empties_every_optional_member_it_leaves_out_the_terms_of_the_role_included()
    {
        Guid address = await Data.AddressAsync(Data.Party);
        CommandReply created = await Data.CreateAsync(Data.Body().With("supplierAddressId", address).With("requestedReceiptDate", "2026-07-02").With("externalReference", "Quote 1"));
        Guid id = PurchaseOrderTestData.Id(created);
        foreach (string member in Emptied)
        {
            Assert.NotNull(created.Json![member]);
        }

        CommandReply reply = await Data.UpdateAsync(id, 1, Data.Change());
        JsonNode updated = PurchaseOrderTestData.Ok(reply);

        Assert.Equal(("\"2\"", 2, "SEK", "Draft"), (reply.ETag, updated["version"]!.GetValue<int>(), updated["currency"]!.GetValue<string>(), updated["status"]!.GetValue<string>()));
        foreach (string member in Emptied)
        {
            Assert.Null(updated[member]);
        }

        Assert.Equal(created.Json!["documentNumber"]!.GetValue<string>(), updated["documentNumber"]!.GetValue<string>());
        Assert.Equal(updated.ToJsonString(), PurchaseOrderTestData.Ok(await Data.ReadAsync(id)).ToJsonString());
    }

    [Fact]
    public async Task D_90_S5_6_an_UPDATE_sets_every_member_and_writes_one_audit_entry_for_each_row_that_changed()
    {
        Guid terms = await Data.TermsAsync("PO60");
        Guid address = await Data.AddressAsync(Data.Party);
        Guid id = PurchaseOrderTestData.Id(await Data.CreateAsync(Data.Body(Data.Line(1), Data.Line(2))));

        JsonNode updated = PurchaseOrderTestData.Ok(await Data.UpdateAsync(id, 1, Data.Change(Data.Line(1).With("expectedDate", "2026-07-01").With("supplierItemNumber", "S-1").With("unitPrice", "2.5"), Data.Line(2))
            .With("companyId", LifecycleTestData.Se01).With("supplierRoleId", Data.Role).With("currency", "SEK").With("documentDate", "2026-06-16").With("paymentTermsId", terms).With("supplierAddressId", address)
            .With("requestedReceiptDate", "2026-07-05").With("externalReference", "Quote 2").With("incoterm", "CIP").With("incotermPlace", PurchaseOrderTestData.Place)));

        Assert.Equal(("2026-06-16", terms.ToString(), address.ToString(), "2026-07-05", "Quote 2", "CIP", PurchaseOrderTestData.Place),
            (Text(updated, "documentDate"), Text(updated, "paymentTermsId"), Text(updated, "supplierAddressId"), Text(updated, "requestedReceiptDate"), Text(updated, "externalReference"), Text(updated, "incoterm"), Text(updated, "incotermPlace")));
        Assert.Equal(("2026-07-01", "S-1", "2.5"), (Text(updated["lines"]![0]!, "expectedDate"), Text(updated["lines"]![0]!, "supplierItemNumber"), Text(updated["lines"]![0]!, "unitPrice")));
        // The second line was sent as it was, so neither its kernel row nor the module's row has an entry (R-AUD-01).
        Assert.Equal("Document 1, DocumentLine 1, PurchaseOrder 1, PurchaseOrderLine 1", await Data.ScalarAsync(
            "SELECT string_agg(entity_type || ' ' || n, ', ' ORDER BY entity_type) FROM (SELECT entity_type, count(*) AS n FROM kernel.audit_event WHERE command_id = (SELECT command_id FROM kernel.audit_event WHERE command_name = 'PURCHASE_ORDER.UPDATE' AND entity_type = 'PurchaseOrder' AND entity_id = @id) GROUP BY entity_type) t", ("id", id)));
        Assert.Equal(0L, await Data.LeaksAsync());
    }

    [Fact]
    public async Task D_90_S5_6_a_line_left_out_is_Cancelled_and_reopened_by_its_number_goes_on_with_the_row_it_had()
    {
        CommandReply created = await Data.CreateAsync(Data.Body(Data.Line(1), Data.Line(2).With("supplierItemNumber", "S-2")));
        Guid id = PurchaseOrderTestData.Id(created);
        string second = Text(created.Json!["lines"]![1]!, "id");

        JsonNode without = PurchaseOrderTestData.Ok(await Data.UpdateAsync(id, 1, Data.Change(Data.Line(1))));
        Assert.Equal("Cancelled", await Data.ScalarAsync("SELECT line_status FROM kernel.document_line WHERE id = @id", ("id", Guid.Parse(second))));
        Assert.Equal(without.ToJsonString(), PurchaseOrderTestData.Ok(await Data.ReadAsync(id)).ToJsonString());

        JsonNode again = PurchaseOrderTestData.Ok(await Data.UpdateAsync(id, 2, Data.Change(Data.Line(1), Data.Line(2, "20").With("supplierItemNumber", "S-3"), Data.Line(3))));
        JsonNode reopened = again["lines"]!.AsArray().Single(line => line!["lineNumber"]!.GetValue<int>() == 2)!;
        Assert.Equal((second, "Open", "20", "S-3"), (Text(reopened, "id"), Text(reopened, "lineStatus"), Text(reopened, "quantity"), Text(reopened, "supplierItemNumber")));
        Assert.Equal(3L, await Data.CountAsync("SELECT count(*) FROM purchasing.purchase_order_line WHERE purchase_order_id = @id", ("id", id)));
    }

    [Fact]
    public async Task D_73_S5_7_the_same_place_sent_again_keeps_its_value_row_and_another_one_gets_a_row_of_its_own()
    {
        Guid id = PurchaseOrderTestData.Id(await Data.CreateAsync(Data.Body().With("incotermPlace", PurchaseOrderTestData.Place)));
        const string Reference = "SELECT incoterm_place FROM purchasing.purchase_order WHERE id = @id";
        object? first = await Data.ScalarAsync(Reference, ("id", id));

        PurchaseOrderTestData.Ok(await Data.UpdateAsync(id, 1, Data.Change(Data.Line(quantity: "11")).With("paymentTermsId", Data.Terms).With("incotermPlace", PurchaseOrderTestData.Place + "  ")));
        Assert.Equal(first, await Data.ScalarAsync(Reference, ("id", id)));
        // Nothing of the module's row changed, so it keeps its version and has no further audit entry.
        Assert.Equal(1L, await Data.CountAsync("SELECT count(*) FROM kernel.audit_event WHERE entity_type = 'PurchaseOrder' AND entity_id = @id", ("id", id)));

        JsonNode changed = PurchaseOrderTestData.Ok(await Data.UpdateAsync(id, 2, Data.Change(Data.Line(quantity: "11")).With("paymentTermsId", Data.Terms).With("incotermPlace", "Malmo " + TestPersonalData.Sentinel)));
        Assert.Equal("Malmo " + TestPersonalData.Sentinel, Text(changed, "incotermPlace"));
        Assert.NotEqual(first, await Data.ScalarAsync(Reference, ("id", id)));
        Assert.Equal(0L, await Data.LeaksAsync());
        Assert.Equal(0L, await Data.CountAsync("SELECT count(*) FROM kernel.outbox_event WHERE aggregate_id = @id AND strpos(payload::text, 'incotermPlace') > 0", ("id", id)));

        PurchaseOrderTestData.Ok(await Data.UpdateAsync(id, 3, Data.Change(Data.Line(quantity: "11"))));
        Assert.IsType<DBNull>(await Data.ScalarAsync(Reference, ("id", id)) ?? DBNull.Value);
    }

    [Fact]
    public async Task D_90_S5_6_company_supplier_role_and_currency_are_fixed_from_CREATE()
    {
        Guid id = PurchaseOrderTestData.Id(await Data.CreateAsync(Data.Body()));
        foreach ((string member, object value, string code) in new (string, object, string)[] { ("companyId", Guid.NewGuid(), "company_fixed"), ("supplierRoleId", (await Data.SupplierAsync()).Role, "party_role_fixed"), ("currency", "EUR", "currency_fixed") })
        {
            await RefusedAsync(id, Data.Change().With(member, value), 400, null, code);
        }
    }

    [Fact]
    public async Task D_90_R_DOC_01_an_UPDATE_checks_its_references_and_its_lines_as_a_CREATE_does()
    {
        Guid id = PurchaseOrderTestData.Id(await Data.CreateAsync(Data.Body()));
        Guid unknown = Guid.NewGuid();
        await RefusedAsync(id, Data.Change().With("documentDate", null), 400, null, "document_date_required");
        await RefusedAsync(id, Data.Change().With("incoterm", "fca"), 400, null, "incoterm_unknown");
        await RefusedAsync(id, Data.Change().With("paymentTermsId", unknown), 400, null, "payment_terms_unknown");
        await RefusedAsync(id, Data.Change().With("supplierAddressId", unknown), 400, null, "supplier_address_unknown");
        await RefusedAsync(id, Data.Change().With("warehouseId", unknown), 400, null, "warehouse_unknown");
        await RefusedAsync(id, Data.Change(Data.Line(quantity: "0")), 400, null, "line_quantity_not_positive");
        await RefusedAsync(id, Data.Change(Data.Line(item: unknown)), 400, null, "line_item_unknown");
        await RefusedAsync(id, Data.Change(Data.Line(quantity: "0.5")), 422, "R-INV-02", "quantity_precision");
        await RefusedAsync(id, Data.Change(Data.Line().With("unitCode", "BX")), 422, "R-DOC-01", "line_unit_not_allowed");
    }

    /// <summary>S5-6: only CREATE asks whether the supplier role is Active; a draft of a Blocked supplier can still be changed and cancelled.</summary>
    [Fact]
    public async Task D_90_S5_6_a_draft_of_a_supplier_that_was_Blocked_since_can_still_be_changed_and_cancelled()
    {
        (_, Guid role) = await Data.SupplierAsync();
        Guid id = PurchaseOrderTestData.Id(await Data.CreateAsync(Data.Body().With("supplierRoleId", role)));
        PurchaseOrderTestData.Ok(await PartyRoleBodies.CommandAsync(Data.Host, role, "block", 1, PurchaseOrderTestData.NewKey(), Ct));

        PurchaseOrderTestData.Ok(await Data.UpdateAsync(id, 1, Data.Change(Data.Line(quantity: "12"))));
        PurchaseOrderTestData.Ok(await Data.CancelAsync(id, 2));
    }

    [Fact]
    public async Task R_API_02_R_DOC_02_D_90_a_stale_version_an_unknown_order_and_one_that_is_no_Draft_are_refused()
    {
        Guid id = PurchaseOrderTestData.Id(await Data.CreateAsync(Data.Body()));
        PurchaseOrderTestData.Ok(await Data.UpdateAsync(id, 1, Data.Change()));
        await RefusedAsync(id, Data.Change(), 412, "R-API-02", "version_stale", version: 1);
        CommandReply stale = await Data.CancelAsync(id, 1);
        Assert.Equal((412, "R-API-02", "version_stale"), (stale.Status, stale.RuleId, stale.Code));

        PurchaseOrderTestData.Ok(await Data.CancelAsync(id, 2));
        await RefusedAsync(id, Data.Change(), 422, "R-DOC-02", "document_not_draft", version: 3);
        CommandReply again = await Data.CancelAsync(id, 3);
        Assert.Equal((422, "R-DOC-01"), (again.Status, again.RuleId));

        foreach (CommandReply missing in new[] { await Data.UpdateAsync(Guid.NewGuid(), 1, Data.Change()), await Data.CancelAsync(Guid.NewGuid(), 1) })
        {
            Assert.Equal((404, "document_not_found"), (missing.Status, missing.Code));
        }

        // Another document's id is no purchase order either.
        Guid adjustment = await Data.Lifecycle.DraftAsync(Data.Item, LifecycleTestData.DefaultWarehouse, PurchaseOrderTestData.NewKey());
        Assert.Equal(404, (await Data.CancelAsync(adjustment, 1)).Status);
    }

    [Fact]
    public async Task D_90_S5_6_CANCEL_ends_a_draft_with_its_reason_and_leaves_the_rows_of_the_module_as_they_were()
    {
        Guid id = PurchaseOrderTestData.Id(await Data.CreateAsync(Data.Body()));
        const string Rows = "SELECT (SELECT o::text FROM purchasing.purchase_order o WHERE o.id = @id) || (SELECT string_agg(l::text, ' ') FROM purchasing.purchase_order_line l WHERE l.purchase_order_id = @id)";
        object? before = await Data.ScalarAsync(Rows, ("id", id));

        foreach ((string? reason, string code) in new (string?, string)[] { (null, "reason_required"), ("  ", "reason_required"), (new string('x', 501), "reason_too_long") })
        {
            CommandReply refused = await Data.CancelAsync(id, 1, reason);
            Assert.Equal((400, code), (refused.Status, refused.Code));
        }

        JsonNode cancelled = PurchaseOrderTestData.Ok(await Data.CancelAsync(id, 1, "  " + new string('x', 500) + " "));
        Assert.Equal(("Cancelled", 2, new string('x', 500)), (Text(cancelled, "status"), cancelled["version"]!.GetValue<int>(), Text(cancelled, "reason")));
        Assert.Equal(PurchaseOrderTestData.RolePlace, Text(cancelled, "incotermPlace"));
        Assert.Equal(before, await Data.ScalarAsync(Rows, ("id", id)));
        Assert.Equal(1L, await Data.CountAsync("SELECT count(*) FROM kernel.outbox_event WHERE aggregate_id = @id AND event_type = 'PURCHASE_ORDER_CANCELLED'", ("id", id)));
        Assert.Equal(cancelled.ToJsonString(), PurchaseOrderTestData.Ok(await Data.ReadAsync(id)).ToJsonString());
    }

    private async Task RefusedAsync(Guid id, Dictionary<string, object?> body, int status, string? rule, string code, long version = 1)
    {
        string before = PurchaseOrderTestData.Ok(await Data.ReadAsync(id)).ToJsonString();
        CommandReply refused = await Data.UpdateAsync(id, version, body);
        Assert.True((refused.Status, refused.RuleId, refused.Code) == (status, rule, code), $"Expected {status} {rule} {code}: {refused.Status} {refused.Body}");
        Assert.Equal(before, PurchaseOrderTestData.Ok(await Data.ReadAsync(id)).ToJsonString());
    }

    private static string Text(JsonNode node, string member) => node[member]!.GetValue<string>();
}
