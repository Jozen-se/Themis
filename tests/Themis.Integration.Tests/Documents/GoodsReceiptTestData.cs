using System.Globalization;
using System.Text.Json.Nodes;
using Themis.FixtureModule.Contracts;
using Themis.Integration.Tests.Invariants;
using Themis.Integration.Tests.MasterData;
using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Contracts.Settings;
using Themis.Kernel.Identity;

namespace Themis.Integration.Tests.Documents;

/// <summary>A line of a purchase as a test gives it: the quantity in the unit, and its price.</summary>
internal sealed record PurchaseLineBody(Guid ItemId, string Quantity, string UnitPrice, string? UnitCode = null, string? PriceUnitQty = null, string? DiscountPct = null);

/// <summary>What a receipt takes of a purchase line, in that line's unit.</summary>
internal sealed record ReceiptLineBody(Guid PurchaseLineId, string Quantity, string StockStatus = "Available", Guid? LotId = null);

/// <summary>
/// The fixture module's purchases and goods receipts through its commands (milestone 3 step 6, release 6-1; D-91), on a <see cref="ModuleDocumentsDatabase"/>:
/// their number series, the accrual and the difference account with their rules, and three users who may prepare, post and reverse.
/// </summary>
internal sealed class GoodsReceiptTestData
{
    public const string Purchases = "/v1/fixture/purchases";
    public const string Receipts = "/v1/fixture/goods-receipts";
    public const string AccrualAccount = "2499";
    public const string DifferenceAccount = "4995";

    /// <summary>After <see cref="LifecycleTestData.June"/>, the date of the posts, and in the same Open period.</summary>
    public const string ReversalDate = "2026-06-20";

    private readonly PipelineTestHost _host;
    private readonly CancellationToken _ct;

    public GoodsReceiptTestData(PipelineTestHost host, CancellationToken cancellationToken)
    {
        _host = host;
        _ct = cancellationToken;
    }

    /// <summary>The series are new for every test; the account, the rule and the roles stay in the class's database.</summary>
    public async Task SetupAsync()
    {
        foreach ((string type, string prefix) in new[] { (FixtureDocumentTypes.Purchase, "FP-"), (FixtureDocumentTypes.GoodsReceipt, "FGR-") })
        {
            CommandReply series = await _host.PostAsync("/v1/kernel/number-series", new { companyId = LifecycleTestData.Se01, documentType = type, prefix, padding = 4, seriesScope = "Continuous", startNumber = 1 }, Key(), cancellationToken: _ct);
            Assert.True(series.Status == 200, series.Body);
        }

        if (await _host.ScalarAsync("SELECT id FROM kernel.account WHERE account_number = @number", _ct, ("number", AccrualAccount)) is not Guid)
        {
            CommandReply account = await _host.PostAsync(AccountTestData.Accounts, AccountTestData.Create(AccrualAccount, "Liability", isControl: true, name: "Goods received not invoiced"), Key(), cancellationToken: _ct);
            Assert.True(account.Status == 200, account.Body);
            await RuleAsync(AccountRoles.GoodsReceivedNotInvoiced, account.Json!["id"]!.GetValue<Guid>(), "TRADE_GOODS");
            await RuleAsync(AccountRoles.ReceiptReversalDifference, await AccountAsync(DifferenceAccount), "TRADE_GOODS");

            // The clerk holds the fixture's role; the two others get it as rows, since no command of the fixture gives it.
            foreach (Guid user in new[] { Milestone1IdentityFixture.PreparerId, Milestone1IdentityFixture.OrganisationAdministratorId })
            {
                await _host.ScalarAsync(
                    "INSERT INTO kernel.role_assignment SELECT (jsonb_populate_record(NULL::kernel.role_assignment, to_jsonb(a) || jsonb_build_object('id', gen_random_uuid(), 'user_id', @user::uuid))).* FROM kernel.role_assignment a WHERE id = @id",
                    _ct, ("user", user), ("id", FixtureSchema.ClerkTouchAssignmentId));
            }
        }

        await FourEyesAsync(false);
    }

    public Task<Guid> RuleAsync(string role, Guid account, string group) => new LifecycleTestData(_host, _ct).RuleAsync(LifecycleTestData.Se01, role, account, group, Key());

    public async Task<Guid> AccountAsync(string number, string type = "Expense", bool isControl = false)
    {
        CommandReply account = await _host.PostAsync(AccountTestData.Accounts, AccountTestData.Create(number, type, isControl, name: "Receipt test " + number), Key(), cancellationToken: _ct);
        Assert.True(account.Status == 200, account.Body);
        return account.Json!["id"]!.GetValue<Guid>();
    }

    public async Task FourEyesAsync(bool on)
    {
        string value = on ? "true" : "false";
        JsonNode current = (await _host.GetAsync($"/v1/kernel/settings/{SettingKeys.FourEyesGoodsReceipt}?companyId={LifecycleTestData.Se01}", cancellationToken: _ct)).Json!;
        if (current["value"]!.GetValue<string>() != value)
        {
            long version = Convert.ToInt64(await _host.ScalarAsync("SELECT coalesce(max(version), 0) FROM kernel.setting_value WHERE definition_key = @key", _ct, ("key", SettingKeys.FourEyesGoodsReceipt)), CultureInfo.InvariantCulture);
            CommandReply reply = await _host.PostAsync("/v1/kernel/settings/set", new { key = SettingKeys.FourEyesGoodsReceipt, level = "Company", companyId = LifecycleTestData.Se01, value }, Key(), $"\"{version}\"", cancellationToken: _ct);
            Assert.True(reply.Status == 200, reply.Body);
        }
    }

    /// <summary>A Released purchase from the supplier with the lines in their order.</summary>
    public async Task<Doc> PurchaseAsync(Guid partyRole, IReadOnlyList<PurchaseLineBody> lines, string? currency = null, Guid? warehouse = null)
    {
        Doc draft = Doc.Of(await _host.PostAsync(Purchases, new
        {
            companyId = LifecycleTestData.Se01,
            documentDate = "2026-06-01",
            warehouseId = warehouse ?? LifecycleTestData.DefaultWarehouse,
            partyRoleId = partyRole,
            currency,
            lines = lines.Select((line, index) => new { lineNumber = index + 1, line.ItemId, line.Quantity, line.UnitPrice, line.UnitCode, line.PriceUnitQty, line.DiscountPct }).ToArray(),
        }, Key(), cancellationToken: _ct));
        return Doc.Of(await _host.PostAsync($"{Purchases}/{draft.Id}/release", new { }, Key(), draft.IfMatch, cancellationToken: _ct));
    }

    public async Task<Doc> ReceiptAsync(Guid purchase, params ReceiptLineBody[] lines) => await ReceiptAsync(purchase, null, lines);

    public async Task<Doc> ReceiptAsync(Guid purchase, string? subject, params ReceiptLineBody[] lines) =>
        Doc.Of(await _host.PostAsync(Receipts, new { purchaseId = purchase, documentDate = "2026-06-10", lines }, Key(), subject: subject, cancellationToken: _ct));

    public async Task<Doc> UpdateAsync(Doc receipt, string reference, string? subject = null) =>
        Doc.Of(await _host.PostAsync($"{Receipts}/{receipt.Id}/update", new { externalReference = reference }, Key(), receipt.IfMatch, subject, cancellationToken: _ct));

    public Task<CommandReply> PostAsync(Doc receipt, string postingDate = LifecycleTestData.June, string? subject = null) =>
        _host.PostAsync($"{Receipts}/{receipt.Id}/post", new { postingDate }, Key(), receipt.IfMatch, subject, cancellationToken: _ct);

    public Task<CommandReply> ReverseAsync(Doc receipt, string postingDate = ReversalDate, string? subject = null) =>
        _host.PostAsync($"{Receipts}/{receipt.Id}/reverse", new { postingDate, reason = "Wrong delivery" }, Key(), receipt.IfMatch, subject, cancellationToken: _ct);

    /// <summary>The journal lines of the document's posting, or of its reversal, in their order: role, amount in company and transaction currency, and the number of the source line.</summary>
    public async Task<string> LedgerAsync(Guid document, bool reversing = false) => (string?)await _host.ScalarAsync(
        """
        SELECT string_agg(concat_ws(' ', j.account_role, trim_scale(j.amount), j.txn_currency, trim_scale(j.txn_amount), 'line', l.line_number), ', ' ORDER BY j.line_number)
        FROM kernel.journal_line j JOIN kernel.journal_entry e ON e.id = j.journal_entry_id LEFT JOIN kernel.document_line l ON l.id = j.source_line_id
        WHERE e.source_document_id = @id AND (e.reversal_of_entry_id IS NOT NULL) = @reversing
        """, _ct, ("id", document), ("reversing", reversing)) ?? string.Empty;

    /// <summary>The inventory entries of the document's posting, or of its reversal, by line: movement type, status, quantity, cost, unit cost.</summary>
    public async Task<string> EntriesAsync(Guid document, bool reversing = false) => (string?)await _host.ScalarAsync(
        """
        SELECT string_agg(concat_ws(' ', l.line_number, i.movement_type, i.stock_status, trim_scale(i.quantity_base), trim_scale(i.cost_amount), trim_scale(i.unit_cost)), ', ' ORDER BY l.line_number)
        FROM kernel.inventory_entry i JOIN kernel.document_line l ON l.id = i.source_line_id WHERE l.document_id = @id AND (i.reversal_of_entry_id IS NOT NULL) = @reversing
        """, _ct, ("id", document), ("reversing", reversing)) ?? string.Empty;

    /// <summary>The document's status and version, and per line its status, open quantity and version.</summary>
    public async Task<string> StateAsync(Guid document) => (string)(await _host.ScalarAsync(
        """
        SELECT d.status || ' ' || d.version || ': ' || (SELECT string_agg(concat_ws(' ', l.line_status, trim_scale(l.open_quantity_base), l.version), ', ' ORDER BY l.line_number) FROM kernel.document_line l WHERE l.document_id = d.id)
        FROM kernel.document d WHERE d.id = @id
        """, _ct, ("id", document)))!;

    /// <summary>Quantity, value and average cost of the item in the company.</summary>
    public async Task<string> CostStateAsync(Guid item) => (string)(await _host.ScalarAsync(
        "SELECT concat_ws(' ', trim_scale(quantity_base), trim_scale(inventory_value), trim_scale(average_cost)) FROM kernel.item_cost_state WHERE item_id = @id AND company_id = @company", _ct, ("id", item), ("company", LifecycleTestData.Se01)))!;

    /// <summary>Every invariant with a query holds, I-20 among them.</summary>
    public async Task AssertInvariantsAsync() => Assert.Empty(await InvariantQueries.ViolationsAsync(_host.SuperuserConnectionString, _ct));

    /// <summary>A raw change of stored rows, past the commands: what no command can bring about while the document is there.</summary>
    public Task<object?> RawAsync(string sql, params (string Name, object? Value)[] parameters) => _host.ScalarAsync(sql, _ct, parameters);

    private static string Key() => ModuleDocumentTestData.NewKey();
}
