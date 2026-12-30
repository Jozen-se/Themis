using System.Text.Json.Nodes;
using Themis.Integration.Tests.Pipeline;
using static Themis.Integration.Tests.MasterData.LifecycleTestData;

namespace Themis.Integration.Tests.MasterData;

/// <summary>
/// The default purchase unit and the replenishment parameters of an ItemCompany row (milestone 3 step 2, P32-12 to P32-14, D-86): what
/// ITEM.CREATE, ITEM_COMPANY.CREATE and ITEM_COMPANY.UPDATE accept, store and answer, and that a stored quantity fixes the item's base
/// unit (R-MD-06). Nothing reads the values yet.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class ItemReplenishmentTests : IAsyncLifetime
{
    private static readonly string[] MemberNames = ["defaultPurchaseUnit", "reorderPoint", "reorderQuantity", "safetyStock", "leadTimeDays"];

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;
    private LifecycleTestData _data = null!;

    public ItemReplenishmentTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _db.TruncateAsync(Ct);
        _host = await PipelineTestHost.StartAsync(_db);
        _data = new LifecycleTestData(_host, Ct);
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    private static string[] Codes(CommandReply reply) => [.. reply.Json!["errors"]!.AsArray().Select(error => error!["code"]!.GetValue<string>())];

    /// <summary>The five members of a row as an answer or an event has them.</summary>
    private static string Members(JsonNode row) => string.Join('|', MemberNames.Select(member => row[member]?.ToString() ?? "-"));

    private Task<CommandReply> CreateItemAsync(string number, string baseUnit, string key, string? defaultPurchaseUnit = null, string? reorderPoint = null, string? reorderQuantity = null, string? safetyStock = null, int? leadTimeDays = null) =>
        _host.PostAsync("/v1/kernel/items", new { companyId = Se01, itemNumber = number, description = "Replenishment test item", itemType = "Stocked", baseUnit, lotTracking = "None", itemPostingGroup = "TRADE_GOODS", taxClass = "Standard", costingMethod = "MovingAverage", salesAllowed = true, purchaseAllowed = true, defaultPurchaseUnit, reorderPoint, reorderQuantity, safetyStock, leadTimeDays },
            key, subject: TestUsers.ClerkSubject, cancellationToken: Ct);

    [Fact]
    public async Task P32_12_D_37_R_AUD_01_ITEM_CREATE_stores_the_parameters_at_the_base_units_decimals_and_every_answer_event_and_audit_record_has_them()
    {
        CommandReply created = await CreateItemAsync("REPL-KGM", "KGM", "repl-create", reorderPoint: "12.5", reorderQuantity: "100", safetyStock: "0", leadTimeDays: 3650);
        Assert.True(created.Status == 200, created.Body);
        Guid item = created.Json!["id"]!.GetValue<Guid>();
        Guid row = created.Json["company"]!["id"]!.GetValue<Guid>();
        const string expected = "-|12.500|100.000|0.000|3650";

        CommandReply itemRead = await _host.GetAsync($"/v1/kernel/companies/{Se01}/items/{item}", cancellationToken: Ct);
        CommandReply rowRead = await _host.GetAsync(ItemCompanyRead(Se01, row), cancellationToken: Ct);

        Assert.Equal(expected, Members(created.Json["company"]!));
        Assert.Equal(expected, Members(itemRead.Json!["company"]!));
        Assert.Equal(expected, Members(rowRead.Json!));
        Assert.Equal(expected, Members(JsonNode.Parse((string)(await _host.ScalarAsync("SELECT payload::text FROM kernel.outbox_event WHERE event_type = 'ITEM_CREATED'", Ct))!)!["company"]!));
        Assert.Equal("12.500|100.000|0.000|3650", await _host.ScalarAsync(
            "SELECT concat_ws('|', changes->'defaultPurchaseUnit'->>'after', changes->'reorderPoint'->>'after', changes->'reorderQuantity'->>'after', changes->'safetyStock'->>'after', changes->'leadTimeDays'->>'after') FROM kernel.audit_event WHERE command_name = 'ITEM.CREATE' AND entity_type = 'ItemCompany' AND entity_id = @id", Ct, ("id", row)));
    }

    [Fact]
    public async Task P32_12_P32_13_R_AUD_01_ITEM_COMPANY_CREATE_and_UPDATE_store_the_five_members_the_BLOCKED_event_has_them_and_an_update_without_them_clears_them()
    {
        Guid se02 = await _data.SecondCompanyAsync();
        (Guid item, _) = await _data.ItemAsync("REPL-ROW");
        await _data.ItemUnitAsync(item, "BOX", "repl-box");

        CommandReply created = await _data.CreateItemCompanyAsync(item, se02, "repl-row-create", defaultPurchaseUnit: "BOX", reorderPoint: "10", reorderQuantity: "200", safetyStock: "0", leadTimeDays: 0);
        Assert.True(created.Status == 200, created.Body);
        Guid row = created.Json!["id"]!.GetValue<Guid>();
        Assert.Equal("BOX|10|200|0|0", Members(created.Json));

        CommandReply changed = await _data.UpdateItemCompanyAsync(row, 1, "repl-row-update", defaultPurchaseUnit: "BOX", reorderPoint: "20", safetyStock: "5", leadTimeDays: 14);
        CommandReply blocked = await _data.ItemCompanyAsync(row, "block", 2, "repl-row-block", "Quality hold");
        CommandReply cleared = await _data.UpdateItemCompanyAsync(row, 3, "repl-row-clear");

        Assert.True(changed.Status == 200, changed.Body);
        Assert.Equal("BOX|20|-|5|14", Members(changed.Json!));
        Assert.True(blocked.Status == 200, blocked.Body);
        Assert.Equal("BOX|20|-|5|14", Members(JsonNode.Parse((string)(await _host.ScalarAsync("SELECT payload::text FROM kernel.outbox_event WHERE event_type = 'ITEM_COMPANY_BLOCKED'", Ct))!)!));
        // The UPDATE restates every column (P7-4): a member left out is cleared.
        Assert.True(cleared.Status == 200, cleared.Body);
        Assert.Equal("-|-|-|-|-", Members(cleared.Json!));
        Assert.Equal("""{"version": {"after": "4", "before": "3"}, "safetyStock": {"after": null, "before": "5"}, "leadTimeDays": {"after": null, "before": "14"}, "reorderPoint": {"after": null, "before": "20"}, "defaultPurchaseUnit": {"after": null, "before": "BOX"}}""",
            await _host.ScalarAsync("SELECT changes::text FROM kernel.audit_event WHERE command_name = 'ITEM_COMPANY.UPDATE' AND changes->'version'->>'after' = '4'", Ct));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.item_company WHERE id = @id AND num_nonnulls(default_purchase_unit, reorder_point, reorder_quantity, safety_stock, lead_time_days) = 0", Ct, ("id", row)));
    }

    [Fact]
    public async Task P32_12_a_negative_quantity_one_that_does_not_fit_and_a_lead_time_outside_0_to_3650_are_400_on_all_three_commands()
    {
        Guid se02 = await _data.SecondCompanyAsync();
        (Guid item, Guid row) = await _data.ItemAsync("REPL-SHAPE");
        int attempt = 0;
        foreach ((string? point, string? quantity, string? safety, int? days, string code) in new (string?, string?, string?, int?, string)[]
        {
            ("-1", null, null, null, "reorder_point_negative"),
            (null, "-1", null, null, "reorder_quantity_negative"),
            (null, null, "-1", null, "safety_stock_negative"),
            ("100000000000000", null, null, null, "value_out_of_range"),
            (null, null, null, -1, "lead_time_days_out_of_range"),
            (null, null, null, 3651, "lead_time_days_out_of_range"),
        })
        {
            attempt++;
            CommandReply[] replies =
            [
                await CreateItemAsync("REPL-SHAPE-2", "H87", $"shape-item-{attempt}", null, point, quantity, safety, days),
                await _data.CreateItemCompanyAsync(item, se02, $"shape-create-{attempt}", reorderPoint: point, reorderQuantity: quantity, safetyStock: safety, leadTimeDays: days),
                await _data.UpdateItemCompanyAsync(row, 1, $"shape-update-{attempt}", reorderPoint: point, reorderQuantity: quantity, safetyStock: safety, leadTimeDays: days),
            ];
            Assert.All(replies, reply => Assert.Equal((400, code), (reply.Status, reply.Code)));
        }

        CommandReply all = await _data.UpdateItemCompanyAsync(row, 1, "shape-all", reorderPoint: "-1", reorderQuantity: "-1", safetyStock: "-1", leadTimeDays: -1);
        Assert.Equal(["reorder_point_negative", "reorder_quantity_negative", "safety_stock_negative", "lead_time_days_out_of_range"], Codes(all));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.item_company WHERE version = 1", Ct));
    }

    [Theory]
    [InlineData("reorderPoint")]
    [InlineData("reorderQuantity")]
    [InlineData("safetyStock")]
    public async Task R_INV_02_P32_12_a_quantity_with_more_decimals_than_the_base_unit_is_422_on_all_three_commands(string field)
    {
        Guid se02 = await _data.SecondCompanyAsync();
        (Guid item, Guid row) = await _data.ItemAsync("REPL-DEC");
        string? point = field == "reorderPoint" ? "1.5" : null;
        string? quantity = field == "reorderQuantity" ? "1.5" : null;
        string? safety = field == "safetyStock" ? "1.5" : null;

        CommandReply[] replies =
        [
            await CreateItemAsync("REPL-DEC-2", "H87", "dec-item", null, point, quantity, safety),
            await _data.CreateItemCompanyAsync(item, se02, "dec-create", reorderPoint: point, reorderQuantity: quantity, safetyStock: safety),
            await _data.UpdateItemCompanyAsync(row, 1, "dec-update", reorderPoint: point, reorderQuantity: quantity, safetyStock: safety),
        ];

        Assert.All(replies, reply => Assert.Equal((422, "R-INV-02", "quantity_precision"), (reply.Status, reply.RuleId, reply.Code)));
        Assert.All(replies, reply => Assert.Equal(field, reply.Json!["errors"]![0]!["details"]!["field"]!.GetValue<string>()));
        // Trailing zeros are no decimals.
        CommandReply zeros = await _data.UpdateItemCompanyAsync(row, 1, "dec-zeros", reorderPoint: "1.000");
        Assert.True(zeros.Status == 200, zeros.Body);
        Assert.Equal("1", zeros.Json!["reorderPoint"]!.GetValue<string>());
    }

    [Fact]
    public async Task P32_13_D_86_a_default_purchase_unit_is_an_item_unit_of_the_item_for_Purchase_and_every_other_value_is_400()
    {
        Guid se02 = await _data.SecondCompanyAsync();
        (Guid item, Guid row) = await _data.ItemAsync("DEF-UNIT");
        (Guid other, _) = await _data.ItemAsync("DEF-UNIT-OTHER");
        await _data.ItemUnitAsync(item, "BOX", "def-box");
        await _data.ItemUnitAsync(item, "RETAIL", "def-retail", "10", "Sales");
        await _data.ItemUnitAsync(other, "CRATE", "def-crate");

        foreach ((string unit, string message) in new[] { ("H87", "is not an item unit"), ("CRATE", "is not an item unit"), ("RETAIL", "purpose Purchase") })
        {
            CommandReply create = await _data.CreateItemCompanyAsync(item, se02, $"def-create-{unit}", defaultPurchaseUnit: unit);
            CommandReply update = await _data.UpdateItemCompanyAsync(row, 1, $"def-update-{unit}", defaultPurchaseUnit: unit);
            Assert.All([create, update], reply =>
            {
                Assert.Equal((400, "default_purchase_unit_invalid"), (reply.Status, reply.Code));
                Assert.Equal("defaultPurchaseUnit", reply.Json!["errors"]![0]!["details"]!["field"]!.GetValue<string>());
                Assert.Contains(message, reply.Body, StringComparison.Ordinal);
            });
        }

        // A new item has no item unit, so ITEM.CREATE takes no default at all, the base unit's own code included.
        CommandReply newBase = await CreateItemAsync("DEF-UNIT-NEW", "H87", "def-new-base", defaultPurchaseUnit: "H87");
        CommandReply newBox = await CreateItemAsync("DEF-UNIT-NEW", "H87", "def-new-box", defaultPurchaseUnit: "BOX");
        Assert.All([newBase, newBox], reply => Assert.Equal((400, "default_purchase_unit_invalid"), (reply.Status, reply.Code)));

        // The default sales unit stays refused on both commands until sales is built.
        CommandReply salesCreate = await _data.CreateItemCompanyAsync(item, se02, "def-sales-create", defaultSalesUnit: "RETAIL");
        CommandReply salesUpdate = await _data.UpdateItemCompanyAsync(row, 1, "def-sales-update", defaultSalesUnit: "RETAIL");
        Assert.All([salesCreate, salesUpdate], reply => Assert.Equal((400, "default_unit_not_supported"), (reply.Status, reply.Code)));

        CommandReply accepted = await _data.UpdateItemCompanyAsync(row, 1, "def-accepted", defaultPurchaseUnit: "BOX");
        Assert.True(accepted.Status == 200, accepted.Body);
        Assert.Equal("BOX", await _host.ScalarAsync("SELECT string_agg(default_purchase_unit, ',') FROM kernel.item_company WHERE item_id = @id", Ct, ("id", item)));
    }

    [Theory]
    [InlineData("reorderPoint", "10")]
    [InlineData("reorderQuantity", "10")]
    [InlineData("safetyStock", "0")]
    public async Task R_MD_06_D_86_the_base_unit_is_fixed_while_a_row_in_any_company_and_status_holds_a_quantity_and_free_again_once_it_is_cleared(string field, string value)
    {
        Guid se02 = await _data.SecondCompanyAsync();
        (Guid item, _) = await _data.ItemAsync("REPL-FIX");
        CommandReply created = await _data.CreateItemCompanyAsync(item, se02, "fix-row", reorderPoint: field == "reorderPoint" ? value : null, reorderQuantity: field == "reorderQuantity" ? value : null, safetyStock: field == "safetyStock" ? value : null, leadTimeDays: 14);
        Assert.True(created.Status == 200, created.Body);
        Guid row = created.Json!["id"]!.GetValue<Guid>();
        Assert.Equal(200, (await _data.ItemCompanyAsync(row, "deactivate", 1, "fix-deactivate")).Status);

        CommandReply unit = await _data.UpdateItemAsync(item, 1, "fix-unit", baseUnit: "KGM");
        CommandReply description = await _data.UpdateItemAsync(item, 1, "fix-description", description: "Changed");

        // An Inactive row counts, and the message names its company, because the row has to be activated before the value can be cleared.
        Assert.Equal((422, "R-MD-06", "base_unit_fixed"), (unit.Status, unit.RuleId, unit.Code));
        Assert.Contains("SE02", unit.Body, StringComparison.Ordinal);
        Assert.True(description.Status == 200, description.Body);

        Assert.Equal(200, (await _data.ItemCompanyAsync(row, "reactivate", 2, "fix-reactivate")).Status);
        // A lead time is in days, so it holds nothing.
        CommandReply cleared = await _data.UpdateItemCompanyAsync(row, 3, "fix-clear", leadTimeDays: 14);
        Assert.True(cleared.Status == 200, cleared.Body);
        CommandReply after = await _data.UpdateItemAsync(item, 2, "fix-after", baseUnit: "KGM");
        Assert.True(after.Status == 200, after.Body);
    }

    [Fact]
    public async Task R_MD_06_D_76_D_86_a_change_that_a_lot_an_item_unit_and_a_quantity_refuse_names_every_reason()
    {
        CommandReply created = await _host.PostAsync("/v1/kernel/items", new { companyId = Se01, itemNumber = "REPL-ALL", description = "All reasons", itemType = "Stocked", baseUnit = "H87", lotTracking = "Required", itemPostingGroup = "TRADE_GOODS", taxClass = "Standard", costingMethod = "MovingAverage", salesAllowed = true, purchaseAllowed = true, safetyStock = "5" },
            "all-item", subject: TestUsers.ClerkSubject, cancellationToken: Ct);
        Assert.True(created.Status == 200, created.Body);
        Guid item = created.Json!["id"]!.GetValue<Guid>();
        await _data.ItemUnitAsync(item, "BOX", "all-box");
        CommandReply lot = await _host.PostAsync("/v1/kernel/lots", new { itemId = item, lotNumber = "L1" }, "all-lot", cancellationToken: Ct);
        Assert.True(lot.Status == 200, lot.Body);

        CommandReply refused = await _data.UpdateItemAsync(item, 1, "all-update", baseUnit: "KGM");
        CommandReply both = await _data.UpdateItemAsync(item, 1, "all-both", baseUnit: "KGM", lotTracking: "None");

        Assert.Equal(["base_unit_fixed", "base_unit_fixed"], Codes(refused).Where(code => code == "base_unit_fixed"));
        Assert.Equal(["lot_tracking_fixed", "base_unit_fixed", "base_unit_fixed"], Codes(both));
        Assert.Contains("SE01", both.Body, StringComparison.Ordinal);
    }
}
