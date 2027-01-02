using System.Text.Json.Nodes;
using Themis.Integration.Tests.MasterData;
using Themis.Integration.Tests.Pipeline;

namespace Themis.Integration.Tests.Documents;

/// <summary>
/// The posting of a module's document (milestone 3 step 6, release 6-1; D-91, S6-3, S6-5, E-14), through the fixture module's purchase and goods receipt: what is
/// written to the ledgers, to the receipt and to its purchase, and what refuses. After every posting all invariants hold, I-20 among them.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class ModuleDocumentPostingTests : PurchaseDocumentTestBase, IClassFixture<ModuleDocumentsDatabase>
{
    private GoodsReceiptTestData _goods = null!;

    public ModuleDocumentPostingTests(ModuleDocumentsDatabase db)
        : base(db)
    {
    }

    private protected override async Task SetupAsync()
    {
        _goods = new GoodsReceiptTestData(Host, Ct);
        await _goods.SetupAsync();
    }

    [Fact]
    public async Task S6_3_D_91_E_14_a_receipt_posts_stock_and_accrual_at_its_net_amount_with_its_number_its_party_role_and_its_costs()
    {
        await Data.UnitAsync("BX", "100", "Purchase");
        Doc purchase = await _goods.PurchaseAsync(Data.Role, [new(Data.Item, "150", "10"), new(Data.Item, "2", "500", "BX", DiscountPct: "10")]);
        Doc receipt = await _goods.ReceiptAsync(purchase.Id, new ReceiptLineBody(purchase.Lines[0], "100", "Blocked"), new ReceiptLineBody(purchase.Lines[1], "2"));

        Doc posted = Doc.Of(await _goods.PostAsync(receipt));

        Assert.Equal(("FGR-0001", "Posted", 2L), (posted.Number, posted.Status, posted.Version));
        Assert.Equal("INVENTORY 1000 SEK 1000 line 1, GOODS_RECEIVED_NOT_INVOICED -1000 SEK -1000 line 1, INVENTORY 900 SEK 900 line 2, GOODS_RECEIVED_NOT_INVOICED -900 SEK -900 line 2", await _goods.LedgerAsync(receipt.Id));
        Assert.Equal("1 Receipt Blocked 100 1000 10, 2 Receipt Available 200 900 4.5", await _goods.EntriesAsync(receipt.Id));
        Assert.StartsWith("300 1900 6.33", await _goods.CostStateAsync(Data.Item), StringComparison.Ordinal);

        // D-91 (S6-3): the supplier's role on every ledger row, beside the command, the user and the source.
        Assert.Equal("4 2", await _goods.RawAsync(
            "SELECT (SELECT count(*) FROM kernel.journal_line WHERE party_role_id = @role) || ' ' || (SELECT count(*) FROM kernel.inventory_entry WHERE party_role_id = @role)", ("role", Data.Role)));

        // The document as stored: dates, rate 1, and on its lines the price of the order and the costs of the entries (R-DOC-05).
        Assert.Equal("2026-06-10 2026-06-15 1 t", await _goods.RawAsync("SELECT concat_ws(' ', document_date, posting_date, trim_scale(exchange_rate), posted_at IS NOT NULL AND posted_by = updated_by) FROM kernel.document WHERE id = @id", ("id", receipt.Id)));
        Assert.Equal("10 1 0 1000 10 1000, 500 1 10 900 4.5 900", await _goods.RawAsync(
            "SELECT string_agg(concat_ws(' ', trim_scale(unit_price), trim_scale(price_unit_qty), trim_scale(discount_pct), trim_scale(line_net_amount), trim_scale(unit_cost), trim_scale(cost_amount)), ', ' ORDER BY line_number) FROM kernel.document_line WHERE document_id = @id", ("id", receipt.Id)));
        await _goods.AssertInvariantsAsync();
    }

    [Fact]
    public async Task S6_3_R_AUD_01_R_API_04_a_post_writes_one_header_audit_event_one_per_line_and_one_outbox_event_with_its_lines()
    {
        Doc purchase = await _goods.PurchaseAsync(Data.Role, [new(Data.Item, "100", "1000", PriceUnitQty: "100", DiscountPct: "10")]);
        Doc receipt = await _goods.ReceiptAsync(purchase.Id, new ReceiptLineBody(purchase.Lines[0], "100"));
        long before = await Host.CountAsync("kernel.audit_event", Ct);

        Doc.Of(await _goods.PostAsync(receipt));

        // The receipt and its line, the purchase and its line.
        Assert.Equal(before + 4, await Host.CountAsync("kernel.audit_event", Ct));
        Assert.Equal(["documentNumber", "exchangeRate", "postedAt", "postedBy", "postingDate", "status", "version"], Names(await Data.AuditAsync(receipt.Id)));
        Assert.Equal(["costAmount", "discountPct", "lineNetAmount", "priceUnitQty", "unitCost", "unitPrice", "version"], Names(await Data.AuditAsync(receipt.Lines[0], "DocumentLine")));
        Assert.Equal(["status", "version"], Names(await Data.AuditAsync(purchase.Id)));
        Assert.Equal(["lineStatus", "openQuantityBase", "version"], Names(await Data.AuditAsync(purchase.Lines[0], "DocumentLine")));

        Assert.Equal("FIXTURE_GOODS_RECEIPT_CREATED FIXTURE_GOODS_RECEIVED", await Data.Orders.EventsAsync(receipt.Id));
        string payload = (await Data.EventAsync(receipt.Id)).ToJsonString();
        Assert.Contains(receipt.Lines[0].ToString(), payload, StringComparison.Ordinal);
        Assert.Contains("FGR-0001", payload, StringComparison.Ordinal);
        Assert.DoesNotContain(TestPersonalData.Sentinel, payload, StringComparison.Ordinal);

        static string[] Names(JsonObject changes) => [.. changes.Select(change => change.Key).Order(StringComparer.Ordinal)];
    }

    [Fact]
    public async Task S6_3_S6_5_the_source_gets_one_version_per_receipt_and_an_outbox_event_only_when_its_status_changes()
    {
        Doc purchase = await _goods.PurchaseAsync(Data.Role, [new(Data.Item, "100", "10"), new(Data.Item, "50", "10")]);
        Assert.Equal("Released 2: Open 100 2, Open 50 2", await _goods.StateAsync(purchase.Id));

        // Two lines in one receipt: one version of the purchase, not one per line.
        await ReceiveAsync(purchase, (0, "40"), (1, "20"));
        Assert.Equal("PartlyReceived 3: Open 60 3, Open 30 3", await _goods.StateAsync(purchase.Id));
        Assert.Equal("FIXTURE_PURCHASE_CREATED FIXTURE_PURCHASE_RELEASED FIXTURE_PURCHASE_PARTLY_RECEIVED", await Data.Orders.EventsAsync(purchase.Id));

        // The status stays: a version and a header audit event, and no event.
        await ReceiveAsync(purchase, (0, "60"));
        Assert.Equal("PartlyReceived 4: Closed 0 4, Open 30 3", await _goods.StateAsync(purchase.Id));
        Assert.Equal(["version"], (await Data.AuditAsync(purchase.Id)).Select(change => change.Key));
        Assert.Equal("FIXTURE_PURCHASE_CREATED FIXTURE_PURCHASE_RELEASED FIXTURE_PURCHASE_PARTLY_RECEIVED", await Data.Orders.EventsAsync(purchase.Id));

        await ReceiveAsync(purchase, (1, "30"));
        Assert.Equal("Received 5: Closed 0 4, Closed 0 4", await _goods.StateAsync(purchase.Id));
        Assert.EndsWith("FIXTURE_PURCHASE_PARTLY_RECEIVED FIXTURE_PURCHASE_RECEIVED", await Data.Orders.EventsAsync(purchase.Id), StringComparison.Ordinal);
        Assert.Equal("150 1500 10", await _goods.CostStateAsync(Data.Item));
        await _goods.AssertInvariantsAsync();
    }

    [Fact]
    public async Task SC_19_step_9_up_to_the_receipt_100_on_hand_worth_800_and_100_received_at_10_make_200_worth_1800_at_9_and_an_accrual_of_1000()
    {
        LifecycleTestData lifecycle = new(Host, Ct);
        Guid draft = await AdjustmentAsync(Data.Item, "100", "8.00");
        Assert.True((await lifecycle.PostAsync(draft, ModuleDocumentTestData.NewKey())).Status == 200);
        Assert.Equal("100 800 8", await _goods.CostStateAsync(Data.Item));
        Doc purchase = await _goods.PurchaseAsync(Data.Role, [new(Data.Item, "100", "10")]);

        // In company currency; the other currency and the invoice of SC-19 come with later releases.
        Doc receipt = await ReceiveAsync(purchase, (0, "100"));

        Assert.Equal("200 1800 9", await _goods.CostStateAsync(Data.Item));
        Assert.Equal("INVENTORY 1000 SEK 1000 line 1, GOODS_RECEIVED_NOT_INVOICED -1000 SEK -1000 line 1", await _goods.LedgerAsync(receipt.Id));
        Assert.Equal("-1000", await _goods.RawAsync("SELECT trim_scale(sum(amount))::text FROM kernel.journal_line WHERE account_role = 'GOODS_RECEIVED_NOT_INVOICED'"));
        await _goods.AssertInvariantsAsync();
    }

    [Fact]
    public async Task R_INV_06_D_81_a_line_at_price_0_brings_stock_without_journal_lines_and_a_receipt_of_only_such_lines_has_no_journal_entry()
    {
        Doc purchase = await _goods.PurchaseAsync(Data.Role, [new(Data.Item, "20", "10"), new(Data.Item, "20", "0")]);

        Doc mixed = await ReceiveAsync(purchase, (0, "10"), (1, "10"));
        Assert.Equal("INVENTORY 100 SEK 100 line 1, GOODS_RECEIVED_NOT_INVOICED -100 SEK -100 line 1", await _goods.LedgerAsync(mixed.Id));
        Assert.Equal("1 Receipt Available 10 100 10, 2 Receipt Available 10 0 0", await _goods.EntriesAsync(mixed.Id));
        Assert.Equal("20 100 5", await _goods.CostStateAsync(Data.Item));

        Doc free = await ReceiveAsync(purchase, (1, "10"));
        Assert.Equal(string.Empty, await _goods.LedgerAsync(free.Id));
        Assert.Equal(1L, await Host.CountAsync("kernel.journal_entry", Ct));
        Assert.Equal("1 Receipt Available 10 0 0", await _goods.EntriesAsync(free.Id));
        Assert.StartsWith("30 100 3.33", await _goods.CostStateAsync(Data.Item), StringComparison.Ordinal);
        await _goods.AssertInvariantsAsync();
    }

    [Theory]
    [InlineData("kernel.item_company", "item_id", "item_not_active")]
    [InlineData("kernel.warehouse", "id", "warehouse_not_active")]
    [InlineData("kernel.party_role", "id", "party_role_not_active")]
    public async Task S6_6_R_DOC_01_a_receipt_posts_to_what_is_Blocked_and_not_to_what_is_Inactive(string table, string key, string refusal)
    {
        LifecycleTestData lifecycle = new(Host, Ct);
        Guid warehouse = await lifecycle.WarehouseAsync("W" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant());
        Guid adjustment = await AdjustmentAsync(Data.Item, "1", "1", warehouse);
        Doc purchase = await _goods.PurchaseAsync(Data.Role, [new(Data.Item, "20", "10")], warehouse: warehouse);
        Doc first = await _goods.ReceiptAsync(purchase.Id, new ReceiptLineBody(purchase.Lines[0], "10"));
        Doc second = await _goods.ReceiptAsync(purchase.Id, new ReceiptLineBody(purchase.Lines[0], "10"));
        Guid row = table switch { "kernel.warehouse" => warehouse, "kernel.party_role" => Data.Role, _ => Data.Item };

        // Raw: the DEACTIVATE commands refuse while the documents are open, and here only the status the post reads matters.
        await _goods.RawAsync($"UPDATE {table} SET status = 'Blocked' WHERE {key} = @id", ("id", row));
        Doc.Of(await _goods.PostAsync(first));
        if (refusal is "item_not_active" or "warehouse_not_active")
        {
            // A kernel document still refuses Blocked, as before.
            CommandReply refused = await lifecycle.PostAsync(adjustment, ModuleDocumentTestData.NewKey());
            Assert.Equal((422, "R-DOC-01", refusal), (refused.Status, refused.RuleId, refused.Code));
        }

        await _goods.RawAsync($"UPDATE {table} SET status = 'Inactive' WHERE {key} = @id", ("id", row));
        string before = await Data.RowsAsync();
        CommandReply inactive = await _goods.PostAsync(second);

        Assert.Equal((422, "R-DOC-01", refusal), (inactive.Status, inactive.RuleId, inactive.Code));
        Assert.Equal(before, await Data.RowsAsync());
        Assert.Equal("10 100 10", await _goods.CostStateAsync(Data.Item));
    }

    [Fact]
    public async Task S6_15_R_UOM_01_a_receipt_in_a_pack_unit_is_refused_while_its_base_quantity_is_not_the_units_factor()
    {
        Guid unit = await Data.UnitAsync("BX", "100", "Purchase");
        Doc purchase = await _goods.PurchaseAsync(Data.Role, [new(Data.Item, "5", "500", "BX")]);
        Doc receipt = await _goods.ReceiptAsync(purchase.Id, new ReceiptLineBody(purchase.Lines[0], "2"));

        // Raw: R-UOM-01 keeps the factor and the unit of a line in use, so no command leads here.
        await _goods.RawAsync("UPDATE kernel.item_unit SET factor_to_base = 90 WHERE id = @id", ("id", unit));
        await AssertRefusedAsync(receipt, 422, "R-DOC-01", "line_base_quantity_stale");
        await _goods.RawAsync("UPDATE kernel.item_unit SET factor_to_base = 100 WHERE id = @id", ("id", unit));
        Doc.Of(await _goods.PostAsync(receipt));
    }

    [Fact]
    public async Task S6_15_a_line_in_a_unit_the_item_does_not_have_and_a_base_unit_line_with_another_base_quantity_are_refused()
    {
        Doc purchase = await _goods.PurchaseAsync(Data.Role, [new(Data.Item, "5", "10"), new(Data.Item, "5", "10")]);
        Doc noUnit = await _goods.ReceiptAsync(purchase.Id, new ReceiptLineBody(purchase.Lines[0], "2"));
        Doc otherQuantity = await _goods.ReceiptAsync(purchase.Id, new ReceiptLineBody(purchase.Lines[1], "2"));

        // Raw: a draft's line is resolved by the command that writes it, so only a change of the row leads here.
        await _goods.RawAsync("UPDATE kernel.document_line SET unit_code = 'PK' WHERE document_id = @id", ("id", noUnit.Id));
        await _goods.RawAsync("UPDATE kernel.document_line SET quantity_base = 3 WHERE document_id = @id", ("id", otherQuantity.Id));

        await AssertRefusedAsync(noUnit, 422, "R-DOC-01", "line_unit_not_allowed");
        await AssertRefusedAsync(otherQuantity, 422, "R-DOC-01", "line_base_quantity_stale");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R_SEC_03_D_62_with_four_eyes_on_neither_the_creator_nor_the_last_changer_posts_a_receipt_and_a_third_user_does(bool creator)
    {
        await _goods.FourEyesAsync(true);
        Doc purchase = await _goods.PurchaseAsync(Data.Role, [new(Data.Item, "20", "10")]);
        Doc receipt = await _goods.UpdateAsync(await _goods.ReceiptAsync(purchase.Id, TestUsers.ClerkSubject, new ReceiptLineBody(purchase.Lines[0], "10")), "DN 1", TestUsers.PreparerSubject);

        await AssertRefusedAsync(receipt, 422, "R-SEC-03", "four_eyes_required", creator ? TestUsers.ClerkSubject : TestUsers.PreparerSubject);

        Doc.Of(await _goods.PostAsync(receipt, subject: TestUsers.OrganisationAdministratorSubject));
        await _goods.FourEyesAsync(false);
        Doc alone = await _goods.ReceiptAsync(purchase.Id, new ReceiptLineBody(purchase.Lines[0], "10"));
        Doc.Of(await _goods.PostAsync(alone));
    }

    [Fact]
    public async Task S6_3_a_receipt_in_another_currency_than_the_companys_cannot_be_posted()
    {
        Doc purchase = await _goods.PurchaseAsync(Data.Role, [new(Data.Item, "20", "10")], currency: "EUR");
        Doc receipt = await _goods.ReceiptAsync(purchase.Id, new ReceiptLineBody(purchase.Lines[0], "10"));

        CommandReply reply = await AssertRefusedAsync(receipt, 422, "R-DOC-01", "document_currency_not_base_currency");

        Assert.Contains("The document's currency EUR is not the company's base currency SEK; a receipt in another currency cannot be posted.", reply.Body.Replace("\\u0027", "'", StringComparison.Ordinal), StringComparison.Ordinal);
    }

    [Fact]
    public async Task R_PP_02_D_71_a_receipt_without_a_rule_for_the_accrual_is_refused_though_the_group_is_complete_for_every_counted_role()
    {
        string group = await new LifecycleTestData(Host, Ct).GroupAsync(ModuleDocumentTestData.NewKey());
        await new LifecycleTestData(Host, Ct).StockedRulesAsync(LifecycleTestData.Se01, group, ModuleDocumentTestData.NewKey());

        // ITEM.CREATE accepts the group, since the accrual role is not counted before a product type posts E-14 (D-71).
        Guid item = (await new LifecycleTestData(Host, Ct).ItemAsync($"GR-{Guid.NewGuid():N}"[..20].ToUpperInvariant(), group)).Item;
        Doc purchase = await _goods.PurchaseAsync(Data.Role, [new(item, "20", "10"), new(item, "20", "0")]);
        Doc receipt = await _goods.ReceiptAsync(purchase.Id, new ReceiptLineBody(purchase.Lines[0], "10"));
        CommandReply reply = await AssertRefusedAsync(receipt, 422, "R-PP-02", "posting_rule_missing");
        Assert.Contains("GOODS_RECEIVED_NOT_INVOICED", reply.Body, StringComparison.Ordinal);

        // A line that costs 0 resolves no account.
        await ReceiveAsync(purchase, (1, "10"));
    }

    [Fact]
    public async Task R_LED_04_R_API_02_R_DOC_01_a_date_without_a_period_a_stale_version_and_a_second_post_are_refused()
    {
        Doc purchase = await _goods.PurchaseAsync(Data.Role, [new(Data.Item, "20", "10")]);
        Doc receipt = await _goods.ReceiptAsync(purchase.Id, new ReceiptLineBody(purchase.Lines[0], "10"));

        string before = await Data.RowsAsync();
        CommandReply noPeriod = await _goods.PostAsync(receipt, "2031-01-15");
        Assert.Equal((422, "R-LED-04"), (noPeriod.Status, noPeriod.RuleId));
        Assert.Equal(before, await Data.RowsAsync());
        await AssertRefusedAsync(receipt with { Version = 2 }, 412, "R-API-02", "version_stale");

        Doc posted = Doc.Of(await _goods.PostAsync(receipt));
        await AssertRefusedAsync(posted, 422, "R-DOC-01", "transition_not_allowed");
        Assert.Equal("10 100 10", await _goods.CostStateAsync(Data.Item));
    }

    [Fact]
    public async Task D_76_a_receipt_of_a_lot_tracked_item_needs_its_lot_and_posts_to_it()
    {
        Guid item = Data.Item;
        Doc purchase = await _goods.PurchaseAsync(Data.Role, [new(item, "20", "10")]);
        Doc receipt = await _goods.ReceiptAsync(purchase.Id, new ReceiptLineBody(purchase.Lines[0], "10"));

        // Raw: ITEM.UPDATE does not change the lot tracking of an item on an open document, and a draft without the lot is what the post must refuse.
        await _goods.RawAsync("UPDATE kernel.item SET lot_tracking = 'Required' WHERE id = @id", ("id", item));
        await AssertRefusedAsync(receipt, 422, "R-DOC-01", "lot_required");

        Guid lot = (await Host.PostAsync(LotTestData.Lots, new { itemId = item, lotNumber = "GR-1" }, ModuleDocumentTestData.NewKey(), cancellationToken: Ct)).Json!["id"]!.GetValue<Guid>();
        Doc withLot = await _goods.ReceiptAsync(purchase.Id, new ReceiptLineBody(purchase.Lines[0], "10", LotId: lot));
        Doc.Of(await _goods.PostAsync(withLot));
        Assert.Equal("10", await _goods.RawAsync("SELECT trim_scale(on_hand_base)::text FROM kernel.stock_balance WHERE lot_id = @lot", ("lot", lot)));
        await _goods.AssertInvariantsAsync();
    }

    /// <summary>A receipt of the purchase's lines by their place, posted.</summary>
    private async Task<Doc> ReceiveAsync(Doc purchase, params (int Line, string Quantity)[] lines)
    {
        Doc receipt = await _goods.ReceiptAsync(purchase.Id, [.. lines.Select(line => new ReceiptLineBody(purchase.Lines[line.Line], line.Quantity))]);
        return Doc.Of(await _goods.PostAsync(receipt));
    }

    private async Task<Guid> AdjustmentAsync(Guid item, string quantity, string cost, Guid? warehouse = null)
    {
        CommandReply reply = await new LifecycleTestData(Host, Ct).CreateDraftAsync(item, warehouse ?? LifecycleTestData.DefaultWarehouse, ModuleDocumentTestData.NewKey(), quantity, cost);
        Assert.True(reply.Status == 200, reply.Body);
        await _goods.RawAsync(FourEyesTestSettings.OffSql(LifecycleTestData.Se01));
        return reply.Json!["id"]!.GetValue<Guid>();
    }

    private async Task<CommandReply> AssertRefusedAsync(Doc receipt, int status, string rule, string code, string? subject = null)
    {
        string before = await Data.RowsAsync();
        CommandReply reply = await _goods.PostAsync(receipt, subject: subject);
        Assert.True((status, rule, code) == (reply.Status, reply.RuleId, reply.Code), reply.Body);
        Assert.Equal(before, await Data.RowsAsync());
        return reply;
    }
}
