using Themis.Integration.Tests.MasterData;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Posting;

namespace Themis.Integration.Tests.Documents;

/// <summary>
/// The reversal of a module's document by the mirror rule (milestone 3 step 6, release 6-2; D-74 as amended by D-91, purchasing specification section 7), through the
/// fixture module's goods receipt: every case of the section with its numbers, what is written to the receipt and its purchase, and what refuses. After every
/// reversal all invariants hold, I-08 and I-20 among them.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class ModuleDocumentReversalTests : PurchaseDocumentTestBase, IClassFixture<ModuleDocumentsDatabase>
{
    private GoodsReceiptTestData _goods = null!;
    private LifecycleTestData _lifecycle = null!;

    public ModuleDocumentReversalTests(ModuleDocumentsDatabase db)
        : base(db)
    {
    }

    private protected override async Task SetupAsync()
    {
        _goods = new GoodsReceiptTestData(Host, Ct);
        await _goods.SetupAsync();
        await _goods.RawAsync(FourEyesTestSettings.OffSql(LifecycleTestData.Se01));
        _lifecycle = new LifecycleTestData(Host, Ct);
    }

    /// <summary>100 pieces on hand at <paramref name="stockCost"/>, 100 received at <paramref name="price"/>, <paramref name="issued"/> taken out at the average, and the receipt reversed.</summary>
    [Theory]
    [InlineData("8", "10", "0", "GOODS_RECEIVED_NOT_INVOICED 1000, INVENTORY -1000", "-100 -1000 10", "100 800 8")]
    [InlineData("8", "10", "50", "GOODS_RECEIVED_NOT_INVOICED 1000, INVENTORY -1000", "-100 -1000 10", "50 350 7")]
    [InlineData("8", "10", "100", "GOODS_RECEIVED_NOT_INVOICED 1000, INVENTORY -900, RECEIPT_REVERSAL_DIFFERENCE -100", "-100 -900 9", "0 0 9")]
    [InlineData("0", "10", "50", "GOODS_RECEIVED_NOT_INVOICED 1000, INVENTORY -750, RECEIPT_REVERSAL_DIFFERENCE -250", "-100 -750 7.5", "50 0 0")]
    [InlineData("10", "6", "100", "GOODS_RECEIVED_NOT_INVOICED 600, INVENTORY -800, RECEIPT_REVERSAL_DIFFERENCE 200", "-100 -800 8", "0 0 8")]
    public async Task D_74_D_91_I_08_I_20_a_receipt_is_reversed_by_the_mirror_rule_with_the_accrual_exact(string stockCost, string price, string issued, string journal, string entry, string state)
    {
        await AdjustAsync(Data.Item, "100", stockCost);
        Doc purchase = await _goods.PurchaseAsync(Data.Role, [new(Data.Item, "100", price)]);
        Doc receipt = await ReceiveAsync(purchase, (0, "100"));
        if (issued != "0")
        {
            await AdjustAsync(Data.Item, "-" + issued);
        }

        Doc reversed = Doc.Of(await _goods.ReverseAsync(receipt));

        Assert.Equal(("FGR-0001", "Reversed", 3L), (reversed.Number, reversed.Status, reversed.Version));
        Assert.Equal(journal, Amounts(await _goods.LedgerAsync(receipt.Id, reversing: true)));
        Assert.Equal("1 Receipt Available " + entry, await _goods.EntriesAsync(receipt.Id, reversing: true));
        Assert.Equal(state, await _goods.CostStateAsync(Data.Item));
        Assert.Equal("0", await AccrualAsync());
        await _goods.AssertInvariantsAsync();
    }

    [Fact]
    public async Task SC_19_step_9_in_full_100_worth_800_and_100_at_10_reversed_give_800_back_refuse_after_150_sold_and_leave_a_difference_of_100_after_100_sold()
    {
        await AdjustAsync(Data.Item, "100", "8.00");
        Doc purchase = await _goods.PurchaseAsync(Data.Role, [new(Data.Item, "300", "10")]);
        Doc first = await ReceiveAsync(purchase, (0, "100"));
        Assert.Equal("200 1800 9", await _goods.CostStateAsync(Data.Item));

        // Reversed at once: 100 pieces worth 800 again, the accrual 0.
        Doc.Of(await _goods.ReverseAsync(first));
        Assert.Equal("100 800 8", await _goods.CostStateAsync(Data.Item));
        Assert.Equal("0", await AccrualAsync());

        // 150 sold first: 50 are left and 100 would go out.
        Doc second = await ReceiveAsync(purchase, (0, "100"));
        await AdjustAsync(Data.Item, "-150");
        await AssertRefusedAsync(second, 422, "R-INV-03", "stock_insufficient");
        await AdjustAsync(Data.Item, "150", "9");

        // 100 sold first: 100 pieces worth 900 are left. The accrual takes 1,000, the stock gives 900, and the difference is 100.
        await AdjustAsync(Data.Item, "-100");
        Assert.Equal("100 900 9", await _goods.CostStateAsync(Data.Item));
        Doc.Of(await _goods.ReverseAsync(second));
        Assert.Equal("GOODS_RECEIVED_NOT_INVOICED 1000, INVENTORY -900, RECEIPT_REVERSAL_DIFFERENCE -100", Amounts(await _goods.LedgerAsync(second.Id, reversing: true)));
        Assert.Equal("0 0 9", await _goods.CostStateAsync(Data.Item));
        Assert.Equal("0", await AccrualAsync());
        await _goods.AssertInvariantsAsync();
    }

    [Fact]
    public async Task SC_19_step_8_in_company_currency_the_second_receipt_reversed_leaves_6000_worth_4140_and_the_purchase_partly_received()
    {
        Doc purchase = await _goods.PurchaseAsync(Data.Role, [new(Data.Item, "6000", "0.69"), new(Data.Item, "4000", "0.696")]);
        await ReceiveAsync(purchase, (0, "6000"));
        Doc second = await ReceiveAsync(purchase, (1, "4000"));
        Assert.Equal("10000 6924 0.6924", await _goods.CostStateAsync(Data.Item));

        Doc.Of(await _goods.ReverseAsync(second));

        Assert.Equal("6000 4140 0.69", await _goods.CostStateAsync(Data.Item));
        Assert.Equal("GOODS_RECEIVED_NOT_INVOICED 2784, INVENTORY -2784", Amounts(await _goods.LedgerAsync(second.Id, reversing: true)));
        Assert.Equal("-4140", await AccrualAsync());
        Assert.Equal("PartlyReceived 5: Open 0 3, Open 4000 4", await _goods.StateAsync(purchase.Id));
        await _goods.AssertInvariantsAsync();
    }

    /// <summary>The case the extended I-08 is for: no stock value moves, and the reversing journal entry is there for the accrual.</summary>
    [Fact]
    public async Task I_08_I_02_D_91_a_reversal_that_takes_no_value_writes_its_journal_entry_without_an_INVENTORY_line()
    {
        await AdjustAsync(Data.Item, "100", "0");
        Doc purchase = await _goods.PurchaseAsync(Data.Role, [new(Data.Item, "100", "1"), new(Data.Item, "100", "10")]);
        Doc cheap = await ReceiveAsync(purchase, (0, "100"));
        Doc dear = await ReceiveAsync(purchase, (1, "100"));
        await AdjustAsync(Data.Item, "-100");

        // 200 worth 733.33: the dear receipt takes it all and leaves 100 worth nothing.
        Doc.Of(await _goods.ReverseAsync(dear));
        Assert.Equal("GOODS_RECEIVED_NOT_INVOICED 1000, INVENTORY -733.33, RECEIPT_REVERSAL_DIFFERENCE -266.67", Amounts(await _goods.LedgerAsync(dear.Id, reversing: true)));
        Assert.Equal("100 0 0", await _goods.CostStateAsync(Data.Item));
        Doc.Of(await _goods.ReverseAsync(cheap));

        Assert.Equal("GOODS_RECEIVED_NOT_INVOICED 100, RECEIPT_REVERSAL_DIFFERENCE -100", Amounts(await _goods.LedgerAsync(cheap.Id, reversing: true)));
        Assert.Equal("1 Receipt Available -100 0 0", await _goods.EntriesAsync(cheap.Id, reversing: true));
        Assert.Equal("0 0 0", await _goods.CostStateAsync(Data.Item));
        Assert.Equal("0", await AccrualAsync());
        await _goods.AssertInvariantsAsync();
    }

    [Fact]
    public async Task R_INV_09_D_91_two_lines_of_one_item_are_reversed_in_line_order_each_on_what_the_one_before_left()
    {
        await AdjustAsync(Data.Item, "100", "6.5");
        Doc purchase = await _goods.PurchaseAsync(Data.Role, [new(Data.Item, "100", "10"), new(Data.Item, "100", "6")]);
        Doc receipt = await ReceiveAsync(purchase, (0, "100"), (1, "100"));
        await AdjustAsync(Data.Item, "-100");
        Assert.Equal("200 1500 7.5", await _goods.CostStateAsync(Data.Item));

        Doc.Of(await _goods.ReverseAsync(receipt));

        Assert.Equal("GOODS_RECEIVED_NOT_INVOICED 1000 SEK 1000 line 1, INVENTORY -1000 SEK -1000 line 1, GOODS_RECEIVED_NOT_INVOICED 600 SEK 600 line 2, INVENTORY -500 SEK -500 line 2, RECEIPT_REVERSAL_DIFFERENCE -100 SEK -100 line 2",
            await _goods.LedgerAsync(receipt.Id, reversing: true));
        Assert.Equal("1 Receipt Available -100 -1000 10, 2 Receipt Available -100 -500 5", await _goods.EntriesAsync(receipt.Id, reversing: true));
        Assert.Equal("0 0 5", await _goods.CostStateAsync(Data.Item));
        await _goods.AssertInvariantsAsync();
    }

    /// <summary>A line that cost 0 has no accrual to clear. With stock left it takes nothing; with the last stock it would take a value that has no account, and the whole reversal is refused. Which of two
    /// lines takes the last stock follows from their numbers: a known limit of the rule's line order.</summary>
    [Theory]
    [InlineData("10", "0", false)]
    [InlineData("0", "10", true)]
    public async Task R_PP_03_I_02_a_line_that_cost_0_is_reversed_without_journal_lines_unless_it_takes_the_last_stock_with_a_value(string firstPrice, string secondPrice, bool accepted)
    {
        await AdjustAsync(Data.Item, "20", "15");
        Doc purchase = await _goods.PurchaseAsync(Data.Role, [new(Data.Item, "10", firstPrice), new(Data.Item, "10", secondPrice)]);
        Doc receipt = await ReceiveAsync(purchase, (0, "10"), (1, "10"));
        await AdjustAsync(Data.Item, "-20");
        Assert.Equal("20 200 10", await _goods.CostStateAsync(Data.Item));

        if (!accepted)
        {
            CommandReply refused = await AssertRefusedAsync(receipt, 422, "R-PP-03", "reversal_without_original_accounts");
            Assert.Contains("Line 2", refused.Body, StringComparison.Ordinal);
            Assert.Contains("correct the stock by an inventory adjustment", refused.Body, StringComparison.Ordinal);

            // With stock left the line takes nothing.
            await AdjustAsync(Data.Item, "1", "10");
        }

        Doc.Of(await _goods.ReverseAsync(receipt));
        Assert.Equal(accepted ? "1 Receipt Available -10 0 0, 2 Receipt Available -10 -200 20" : "1 Receipt Available -10 -100 10, 2 Receipt Available -10 0 0", await _goods.EntriesAsync(receipt.Id, reversing: true));
        Assert.Equal(accepted ? "GOODS_RECEIVED_NOT_INVOICED 100, INVENTORY -200, RECEIPT_REVERSAL_DIFFERENCE 100" : "GOODS_RECEIVED_NOT_INVOICED 100, INVENTORY -100", Amounts(await _goods.LedgerAsync(receipt.Id, reversing: true)));
        await _goods.AssertInvariantsAsync();
    }

    [Fact]
    public async Task R_PP_02_C_21_the_difference_goes_to_the_rule_of_the_reversals_date_and_the_rest_to_the_accounts_of_the_receipt()
    {
        (Guid item, string group, Guid inventory, Guid accrual) = await GroupAsync();
        Guid before = await _goods.AccountAsync(Number());
        Guid after = await _goods.AccountAsync(Number());
        Guid rule = await _goods.RuleAsync(AccountRoles.ReceiptReversalDifference, before, group);
        Doc receipt = await ReceivedWithDifferenceAsync(item);
        CommandReply changed = await Host.PostAsync($"/v1/kernel/posting-profile-rules/{rule}/update", new { accountId = after, effectiveFrom = GoodsReceiptTestData.ReversalDate }, ModuleDocumentTestData.NewKey(), "\"1\"", cancellationToken: Ct);
        Assert.True(changed.Status == 200, changed.Body);

        Doc.Of(await _goods.ReverseAsync(receipt));

        Assert.Equal($"{accrual}, {inventory}, {after}", await _goods.RawAsync(
            "SELECT string_agg(l.account_id::text, ', ' ORDER BY l.line_number) FROM kernel.journal_line l JOIN kernel.journal_entry e ON e.id = l.journal_entry_id WHERE e.source_document_id = @id AND e.reversal_of_entry_id IS NOT NULL", ("id", receipt.Id)));
        // R-MD-02: the line names the rule it was resolved with, and the two others those of the receipt.
        Assert.Equal(true, await _goods.RawAsync(
            """
            SELECT bool_and(CASE WHEN l.account_role = 'RECEIPT_REVERSAL_DIFFERENCE' THEN l.posting_rule_id <> @rule ELSE EXISTS (SELECT 1 FROM kernel.journal_line o JOIN kernel.journal_entry p ON p.id = o.journal_entry_id
                            WHERE p.source_document_id = @id AND p.reversal_of_entry_id IS NULL AND (o.account_role, o.posting_rule_id, o.account_id) = (l.account_role, l.posting_rule_id, l.account_id)) END)
            FROM kernel.journal_line l JOIN kernel.journal_entry e ON e.id = l.journal_entry_id WHERE e.source_document_id = @id AND e.reversal_of_entry_id IS NOT NULL
            """, ("id", receipt.Id), ("rule", rule)));
        await _goods.AssertInvariantsAsync();
    }

    [Fact]
    public async Task R_PP_02_D_91_a_missing_rule_for_the_difference_refuses_only_a_reversal_that_has_one()
    {
        (Guid item, _, _, _) = await GroupAsync();
        Doc exact = await ReceiveAsync(await _goods.PurchaseAsync(Data.Role, [new(item, "10", "10")]), (0, "10"));
        Doc.Of(await _goods.ReverseAsync(exact));

        Doc receipt = await ReceivedWithDifferenceAsync(item);
        CommandReply refused = await AssertRefusedAsync(receipt, 422, "R-PP-02", "posting_rule_missing");
        Assert.Contains("RECEIPT_REVERSAL_DIFFERENCE", refused.Body, StringComparison.Ordinal);
    }

    /// <summary>A copied line posts to a Blocked account and not to an Inactive one (R-PP-03); the difference line is resolved and needs an Active one (R-PP-02, C-21).</summary>
    [Theory]
    [InlineData("accrual", "Blocked", null, null)]
    [InlineData("inventory", "Blocked", null, null)]
    [InlineData("accrual", "Inactive", "R-PP-03", "account_inactive")]
    [InlineData("inventory", "Inactive", "R-PP-03", "account_inactive")]
    [InlineData("difference", "Blocked", "R-PP-02", "posting_rule_account_not_active")]
    [InlineData("difference", "Inactive", "R-PP-02", "posting_rule_account_not_active")]
    public async Task R_PP_02_R_PP_03_D_69_C_21_the_accounts_of_the_receipt_may_be_Blocked_and_the_account_of_the_difference_must_be_Active(string which, string status, string? rule, string? code)
    {
        (Guid item, string group, Guid inventory, Guid accrual) = await GroupAsync();
        Guid difference = await _goods.AccountAsync(Number());
        await _goods.RuleAsync(AccountRoles.ReceiptReversalDifference, difference, group);
        Doc receipt = await ReceivedWithDifferenceAsync(item);

        // Raw: ACCOUNT.DEACTIVATE refuses an account a rule maps to, and here only the status the reversal reads matters.
        await _goods.RawAsync("UPDATE kernel.account SET status = @status WHERE id = @id", ("status", status), ("id", which switch { "accrual" => accrual, "difference" => difference, _ => inventory }));

        if (code is null)
        {
            Doc.Of(await _goods.ReverseAsync(receipt));
            await _goods.AssertInvariantsAsync();
        }
        else
        {
            await AssertRefusedAsync(receipt, 422, rule!, code);
        }
    }

    [Theory]
    [InlineData("kernel.item_company", "item_id", "item_not_active")]
    [InlineData("kernel.warehouse", "id", "warehouse_not_active")]
    [InlineData("kernel.party_role", "id", null)]
    public async Task R_DOC_01_P9_4_a_reversal_passes_what_is_Blocked_and_refuses_an_Inactive_item_or_warehouse_and_does_not_ask_for_the_supplier(string table, string key, string? refusal)
    {
        Guid warehouse = await _lifecycle.WarehouseAsync("W" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant());
        Doc purchase = await _goods.PurchaseAsync(Data.Role, [new(Data.Item, "20", "10")], warehouse: warehouse);
        Doc first = await ReceiveAsync(purchase, (0, "10"));
        Doc second = await ReceiveAsync(purchase, (0, "10"));
        Guid row = table switch { "kernel.warehouse" => warehouse, "kernel.party_role" => Data.Role, _ => Data.Item };

        // Raw: the DEACTIVATE commands refuse while there is stock or an open document.
        await _goods.RawAsync($"UPDATE {table} SET status = 'Blocked' WHERE {key} = @id", ("id", row));
        Doc.Of(await _goods.ReverseAsync(first));
        await _goods.RawAsync($"UPDATE {table} SET status = 'Inactive' WHERE {key} = @id", ("id", row));
        if (refusal is null)
        {
            Doc.Of(await _goods.ReverseAsync(second));
        }
        else
        {
            await AssertRefusedAsync(second, 422, "R-DOC-01", refusal);
        }
    }

    [Fact]
    public async Task R_INV_03_a_reversal_takes_the_stock_of_its_own_warehouse_and_status_only()
    {
        Guid elsewhere = await _lifecycle.WarehouseAsync("W" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant());
        await AdjustAsync(Data.Item, "100", "10", elsewhere);
        Doc purchase = await _goods.PurchaseAsync(Data.Role, [new(Data.Item, "20", "10")]);
        Doc blocked = await _goods.ReceiptAsync(purchase.Id, new ReceiptLineBody(purchase.Lines[0], "10", "Blocked"));
        blocked = Doc.Of(await _goods.PostAsync(blocked));
        Doc available = await ReceiveAsync(purchase, (0, "10"));
        await AdjustAsync(Data.Item, "-5");

        // 115 in the company, 15 in the warehouse, 5 of them Available.
        await AssertRefusedAsync(available, 422, "R-INV-03", "stock_insufficient");
        Doc.Of(await _goods.ReverseAsync(blocked));
        Assert.Equal("1 Receipt Blocked -10 -100 10", await _goods.EntriesAsync(blocked.Id, reversing: true));
        await _goods.AssertInvariantsAsync();
    }

    [Fact]
    public async Task D_76_P12_10_a_receipt_of_a_lot_is_reversed_out_of_that_lot()
    {
        Doc purchase = await _goods.PurchaseAsync(Data.Role, [new(Data.Item, "20", "10")]);
        // Raw: ITEM.UPDATE does not change the lot tracking of an item on an open document.
        await _goods.RawAsync("UPDATE kernel.item SET lot_tracking = 'Required' WHERE id = @id", ("id", Data.Item));
        Guid[] lots = [await LotAsync("RV-1"), await LotAsync("RV-2")];
        List<Doc> receipts = [];
        foreach (Guid lot in lots)
        {
            receipts.Add(Doc.Of(await _goods.PostAsync(await _goods.ReceiptAsync(purchase.Id, new ReceiptLineBody(purchase.Lines[0], "10", LotId: lot)))));
        }

        Doc.Of(await _goods.ReverseAsync(receipts[1]));

        Assert.Equal("10, 0", await _goods.RawAsync("SELECT string_agg(trim_scale(b.on_hand_base)::text, ', ' ORDER BY l.lot_number) FROM kernel.stock_balance b JOIN kernel.lot l ON l.id = b.lot_id WHERE b.item_id = @item", ("item", Data.Item)));
        await _goods.AssertInvariantsAsync();

        async Task<Guid> LotAsync(string number) => (await Host.PostAsync(LotTestData.Lots, new { itemId = Data.Item, lotNumber = number }, ModuleDocumentTestData.NewKey(), cancellationToken: Ct)).Json!["id"]!.GetValue<Guid>();
    }

    [Fact]
    public async Task R_LED_01_R_DOC_01_R_API_02_only_a_Posted_receipt_is_reversed_once_and_at_its_version()
    {
        Doc purchase = await _goods.PurchaseAsync(Data.Role, [new(Data.Item, "10", "10")]);
        Doc draft = await _goods.ReceiptAsync(purchase.Id, new ReceiptLineBody(purchase.Lines[0], "10"));
        await AssertRefusedAsync(draft, 422, "R-DOC-01", "transition_not_allowed");

        Doc posted = Doc.Of(await _goods.PostAsync(draft));
        await AssertRefusedAsync(draft, 412, "R-API-02", "version_stale");
        Doc reversed = Doc.Of(await _goods.ReverseAsync(posted));
        await AssertRefusedAsync(reversed, 422, "R-DOC-01", "transition_not_allowed");
        Assert.Equal("0 0 10", await _goods.CostStateAsync(Data.Item));
    }

    [Fact]
    public async Task R_LED_04_a_reversal_is_dated_on_or_after_its_receipt_in_a_period_that_takes_it()
    {
        Doc purchase = await _goods.PurchaseAsync(Data.Role, [new(Data.Item, "20", "10")]);
        Doc first = await ReceiveAsync(purchase, (0, "10"));
        Doc second = await ReceiveAsync(purchase, (0, "10"));

        await AssertRefusedAsync(first, 422, "R-LED-04", "reversal_date_before_original", "2026-06-14");
        await AssertRefusedAsync(first, 422, "R-LED-04", "fiscal_period_not_found", "2031-01-15");
        Doc.Of(await _goods.ReverseAsync(first, LifecycleTestData.June));

        // Raw, and put back: the periods are the class's.
        object? period = await _goods.RawAsync("SELECT id FROM kernel.fiscal_period WHERE company_id = @company AND '2026-07-10' BETWEEN start_date AND end_date", ("company", LifecycleTestData.Se01));
        Guid permission = Guid.NewGuid();
        try
        {
            await _goods.RawAsync("UPDATE kernel.fiscal_period SET status = 'Closed' WHERE id = @id", ("id", period));
            await AssertRefusedAsync(second, 422, "R-LED-04", "fiscal_period_not_open", "2026-07-10");
            await _goods.RawAsync("UPDATE kernel.fiscal_period SET status = 'SoftClosed' WHERE id = @id", ("id", period));
            await AssertRefusedAsync(second, 422, "R-LED-04", "fiscal_period_soft_closed", "2026-07-10");

            await _goods.RawAsync(
                "INSERT INTO kernel.role_permission (id, role_id, permission_code, created_at, created_by, updated_at, updated_by) SELECT @id, a.role_id, 'FISCAL_PERIOD.POST_SOFT_CLOSED', now(), a.created_by, now(), a.created_by FROM kernel.role_assignment a WHERE a.id = @assignment",
                ("id", permission), ("assignment", FixtureSchema.ClerkTouchAssignmentId));
            Doc.Of(await _goods.ReverseAsync(second, "2026-07-10"));
        }
        finally
        {
            await _goods.RawAsync("UPDATE kernel.fiscal_period SET status = 'Open' WHERE id = @id", ("id", period));
            await _goods.RawAsync("DELETE FROM kernel.role_permission WHERE id = @id", ("id", permission));
        }
    }

    [Fact]
    public async Task S6_5_R_SEC_03_four_eyes_is_a_rule_of_the_post_so_the_user_who_created_and_changed_a_receipt_may_reverse_it()
    {
        await _goods.FourEyesAsync(true);
        try
        {
            Doc purchase = await _goods.PurchaseAsync(Data.Role, [new(Data.Item, "10", "10")]);
            Doc receipt = await _goods.ReceiptAsync(purchase.Id, TestUsers.ClerkSubject, new ReceiptLineBody(purchase.Lines[0], "10"));
            Doc posted = Doc.Of(await _goods.PostAsync(receipt, subject: TestUsers.OrganisationAdministratorSubject));

            // The clerk created it, and the administrator was the last to change it.
            Doc.Of(await _goods.ReverseAsync(posted, subject: TestUsers.OrganisationAdministratorSubject));
            Doc again = Doc.Of(await _goods.PostAsync(await _goods.ReceiptAsync(purchase.Id, TestUsers.ClerkSubject, new ReceiptLineBody(purchase.Lines[0], "10")), subject: TestUsers.OrganisationAdministratorSubject));
            Doc.Of(await _goods.ReverseAsync(again, subject: TestUsers.ClerkSubject));
        }
        finally
        {
            await _goods.FourEyesAsync(false);
        }
    }

    [Fact]
    public async Task R_AUD_01_R_API_04_C_20_a_reversal_writes_one_header_audit_event_one_outbox_event_without_lines_and_the_party_role_on_every_ledger_row()
    {
        await AdjustAsync(Data.Item, "100", "8");
        Doc purchase = await _goods.PurchaseAsync(Data.Role, [new(Data.Item, "100", "10")]);
        Doc receipt = await ReceiveAsync(purchase, (0, "100"));
        await AdjustAsync(Data.Item, "-100");
        string posted = await LinesAsync();
        long before = await Host.CountAsync("kernel.audit_event", Ct);

        Doc.Of(await _goods.ReverseAsync(receipt));

        // The receipt, the purchase and its line; the lines of the receipt stay as they were posted (R-DOC-02).
        Assert.Equal(before + 3, await Host.CountAsync("kernel.audit_event", Ct));
        Assert.Equal(["reason", "reversalPostingDate", "reversedAt", "reversedBy", "status", "version"], Names(await Data.AuditAsync(receipt.Id)));
        Assert.Equal(["status", "version"], Names(await Data.AuditAsync(purchase.Id)));
        Assert.Equal(["openQuantityBase", "version"], Names(await Data.AuditAsync(purchase.Lines[0], "DocumentLine")));
        Assert.Equal(posted, await LinesAsync());

        Assert.Equal("FIXTURE_GOODS_RECEIPT_CREATED FIXTURE_GOODS_RECEIVED FIXTURE_GOODS_RECEIPT_REVERSED", await Data.Orders.EventsAsync(receipt.Id));
        string payload = (await Data.EventAsync(receipt.Id)).ToJsonString();
        Assert.DoesNotContain(receipt.Lines[0].ToString(), payload, StringComparison.Ordinal);
        Assert.Contains("Wrong delivery", payload, StringComparison.Ordinal);

        Assert.Equal("Reversed FGR-0001 2026-06-15 2026-06-20 Wrong delivery t", await _goods.RawAsync(
            "SELECT concat_ws(' ', status, document_number, posting_date, reversal_posting_date, reason, reversed_at IS NOT NULL AND reversed_by = updated_by) FROM kernel.document WHERE id = @id", ("id", receipt.Id)));
        // Three journal lines and one entry, dated and described as the reversal's own, with the supplier's role, the difference line too.
        Assert.Equal("3 1 2026-06-20 2026-06-10 Reversal of fixture goods receipt FGR-0001", await _goods.RawAsync(
            """
            SELECT concat_ws(' ', (SELECT count(*) FROM kernel.journal_line l WHERE l.journal_entry_id = e.id AND l.party_role_id = @role AND l.item_id = @item AND l.warehouse_id IS NOT NULL),
                             (SELECT count(*) FROM kernel.inventory_entry i WHERE i.journal_entry_id = e.id AND i.party_role_id = @role), e.posting_date, e.document_date, e.description)
            FROM kernel.journal_entry e WHERE e.source_document_id = @id AND e.reversal_of_entry_id IS NOT NULL
            """, ("id", receipt.Id), ("role", Data.Role), ("item", Data.Item)));

        static string[] Names(System.Text.Json.Nodes.JsonObject changes) => [.. changes.Select(change => change.Key).Order(StringComparer.Ordinal)];
        async Task<string> LinesAsync() => (string)(await _goods.RawAsync("SELECT string_agg(l::text, ' ') FROM kernel.document_line l WHERE document_id = @id", ("id", receipt.Id)))!;
    }

    [Fact]
    public async Task S6_7_S6_3_a_reversal_opens_the_purchase_again_under_one_version_and_with_an_event_only_when_its_status_changes()
    {
        Doc purchase = await _goods.PurchaseAsync(Data.Role, [new(Data.Item, "100", "10"), new(Data.Item, "50", "10")]);
        Doc first = await ReceiveAsync(purchase, (0, "40"), (1, "50"));
        Doc second = await ReceiveAsync(purchase, (0, "60"));
        Doc third = await ReceiveAsync(await _goods.PurchaseAsync(Data.Role, [new(Data.Item, "10", "10")]), (0, "10"));
        Assert.Equal("Received 4: Open 0 4, Open 0 3", await _goods.StateAsync(purchase.Id));

        // Received to PartlyReceived: the open quantity is what the receipts that are still Posted leave, not one added back.
        Doc.Of(await _goods.ReverseAsync(first));
        Assert.Equal("PartlyReceived 5: Open 40 5, Open 50 4", await _goods.StateAsync(purchase.Id));
        string events = await Data.Orders.EventsAsync(purchase.Id);
        Assert.EndsWith("FIXTURE_PURCHASE_RECEIVED FIXTURE_PURCHASE_PARTLY_RECEIVED", events, StringComparison.Ordinal);

        // The status stays: a version and a header audit event, and no event.
        Doc more = await ReceiveAsync(purchase, (0, "10"));
        Doc.Of(await _goods.ReverseAsync(more));
        Assert.Equal("PartlyReceived 7: Open 40 7, Open 50 4", await _goods.StateAsync(purchase.Id));
        Assert.Equal(["version"], (await Data.AuditAsync(purchase.Id)).Select(change => change.Key));
        Assert.Equal(events, await Data.Orders.EventsAsync(purchase.Id));

        // Nothing received any more: Released, and received again afterwards.
        Doc.Of(await _goods.ReverseAsync(second));
        Assert.Equal("Released 8: Open 100 8, Open 50 4", await _goods.StateAsync(purchase.Id));
        Assert.EndsWith("FIXTURE_PURCHASE_PARTLY_RECEIVED FIXTURE_PURCHASE_RELEASED", await Data.Orders.EventsAsync(purchase.Id), StringComparison.Ordinal);
        await ReceiveAsync(purchase, (0, "100"), (1, "50"));
        Assert.Equal("Received 9: Open 0 9, Open 0 5", await _goods.StateAsync(purchase.Id));

        // Received to Released in one step, for a purchase with one receipt.
        Doc.Of(await _goods.ReverseAsync(third));
        Assert.Equal("Released", await _goods.RawAsync("SELECT d.status FROM kernel.document d JOIN kernel.document_line l ON l.document_id = d.id JOIN kernel.document_link k ON k.from_line_id = l.id WHERE k.to_line_id = @id", ("id", third.Lines[0])));
        await _goods.AssertInvariantsAsync();
    }

    [Theory]
    [InlineData(false, "PartlyReceived 4: Closed 0 3, Open 50 4")]
    [InlineData(true, "Received 4: Closed 0 3, Closed 0 3")]
    public async Task S6_7_a_reversal_opens_no_Closed_line_and_a_purchase_of_only_Closed_lines_stays_Received(bool all, string state)
    {
        Doc purchase = await _goods.PurchaseAsync(Data.Role, [new(Data.Item, "100", "10"), new(Data.Item, "50", "10")]);
        Doc receipt = await ReceiveAsync(purchase, (0, "40"), (1, "50"));
        Doc kept = await ReceiveAsync(await _goods.PurchaseAsync(Data.Role, [new(Data.Item, "1", "10")]), (0, "1"));

        // Raw: closing short is a command of the real purchase order (release 6-4). Another receipt of line 1 stays Posted unless every line is Closed.
        await _goods.RawAsync("UPDATE kernel.document_line SET line_status = 'Closed', open_quantity_base = 0 WHERE document_id = @id AND (@all OR line_number = 1)", ("id", purchase.Id), ("all", all));
        if (!all)
        {
            await _goods.RawAsync("UPDATE kernel.document_link SET from_line_id = @line WHERE to_line_id = @kept", ("line", purchase.Lines[0]), ("kept", kept.Lines[0]));
        }

        await _goods.RawAsync("UPDATE kernel.document SET status = 'Received' WHERE id = @id", ("id", purchase.Id));
        Doc.Of(await _goods.ReverseAsync(receipt));

        Assert.Equal(state, await _goods.StateAsync(purchase.Id));
    }

    private static string Number() => System.Security.Cryptography.RandomNumberGenerator.GetInt32(100_000, 999_999).ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>"ROLE amount", without the currency and the line, for a document with one line.</summary>
    private static string Amounts(string ledger) => string.Join(", ", ledger.Split(", ").Select(line => string.Join(' ', line.Split(' ')[..2])));

    private async Task<string> AccrualAsync() => (string)(await _goods.RawAsync("SELECT trim_scale(coalesce(sum(amount), 0))::text FROM kernel.journal_line WHERE account_role = 'GOODS_RECEIVED_NOT_INVOICED'"))!;

    /// <summary>An item of a group of its own, whose stock and accrual accounts no other test uses, and without a rule for the difference.</summary>
    private async Task<(Guid Item, string Group, Guid Inventory, Guid Accrual)> GroupAsync()
    {
        string group = await _lifecycle.GroupAsync(ModuleDocumentTestData.NewKey());
        Guid inventory = await _goods.AccountAsync(Number(), "Asset", isControl: true);
        Guid accrual = await _goods.AccountAsync(Number(), "Liability", isControl: true);
        await _goods.RuleAsync(AccountRoles.Inventory, inventory, group);
        await _goods.RuleAsync(AccountRoles.InventoryAdjustment, Milestone1GeneralLedgerFixture.AdjustmentAccountId, group);
        await _goods.RuleAsync(AccountRoles.GoodsReceivedNotInvoiced, accrual, group);
        return ((await _lifecycle.ItemAsync($"RV-{Guid.NewGuid():N}"[..20].ToUpperInvariant(), group)).Item, group, inventory, accrual);
    }

    /// <summary>10 pieces worth 80, 10 received for 100 and 10 taken out: the reversal empties the stock of 90 and leaves a difference of 10.</summary>
    private async Task<Doc> ReceivedWithDifferenceAsync(Guid item)
    {
        await AdjustAsync(item, "10", "8");
        Doc receipt = await ReceiveAsync(await _goods.PurchaseAsync(Data.Role, [new(item, "10", "10")]), (0, "10"));
        await AdjustAsync(item, "-10");
        return receipt;
    }

    private async Task<Doc> ReceiveAsync(Doc purchase, params (int Line, string Quantity)[] lines) =>
        Doc.Of(await _goods.PostAsync(await _goods.ReceiptAsync(purchase.Id, [.. lines.Select(line => new ReceiptLineBody(purchase.Lines[line.Line], line.Quantity))])));

    private async Task AdjustAsync(Guid item, string quantity, string? cost = null, Guid? warehouse = null)
    {
        Guid draft = await _lifecycle.DraftAsync(item, warehouse ?? LifecycleTestData.DefaultWarehouse, ModuleDocumentTestData.NewKey(), quantity, cost);
        CommandReply reply = await _lifecycle.PostAsync(draft, ModuleDocumentTestData.NewKey());
        Assert.True(reply.Status == 200, reply.Body);
    }

    private async Task<CommandReply> AssertRefusedAsync(Doc receipt, int status, string rule, string code, string postingDate = GoodsReceiptTestData.ReversalDate)
    {
        string before = await Data.RowsAsync();
        CommandReply reply = await _goods.ReverseAsync(receipt, postingDate);
        Assert.True((status, rule, code) == (reply.Status, reply.RuleId, reply.Code), reply.Body);
        Assert.Equal(before, await Data.RowsAsync());
        return reply;
    }
}
