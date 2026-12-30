using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Posting;
using static Themis.Integration.Tests.MasterData.LifecycleTestData;

namespace Themis.Integration.Tests.MasterData;

/// <summary>
/// The guards and effects of milestone 2 step 7b (P7-2 to P7-4, D-72): ITEM.UPDATE with the item attributes R-MD-06 fixes,
/// ITEM_COMPANY.CREATE and ITEM_COMPANY.UPDATE with the D-71 check of an activation, the advisory default warehouse and the
/// refused default units (since milestone 3 step 2 the default purchase unit is accepted as an item unit, P32-13). Every helper goes through the commands, as a client does.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class ItemUpdateCommandTests : IAsyncLifetime
{
    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;
    private LifecycleTestData _data = null!;

    public ItemUpdateCommandTests(PostgresFixture db)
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

    [Fact]
    public async Task R_MD_06_D_72_each_fixed_item_attribute_is_accepted_before_the_first_inventory_entry_and_refused_after_it()
    {
        (Guid item, _) = await _data.ItemAsync("FIX-1");

        // Before the first entry: type, base unit and lot tracking all change, and change back.
        CommandReply changed = await _data.UpdateItemAsync(item, 1, "fix-1-a", itemType: "NonStocked", baseUnit: "KGM", lotTracking: "Required", description: "Changed");
        Assert.True(changed.Status == 200, changed.Body);
        Assert.Equal(("NonStocked", "KGM", "Required", 2L), (changed.Json!["itemType"]!.GetValue<string>(), changed.Json["baseUnit"]!.GetValue<string>(), changed.Json["lotTracking"]!.GetValue<string>(), changed.Json["version"]!.GetValue<long>()));
        Assert.Equal("\"2\"", changed.ETag);
        CommandReply back = await _data.UpdateItemAsync(item, 2, "fix-1-b");
        Assert.True(back.Status == 200, back.Body);

        await _data.StockAsync(item, DefaultWarehouse, "fix-1-stock");

        // After it: each attribute is refused with its own code, and every changed one is named.
        CommandReply type = await _data.UpdateItemAsync(item, 3, "fix-1-type", itemType: "NonStocked");
        CommandReply unit = await _data.UpdateItemAsync(item, 3, "fix-1-unit", baseUnit: "KGM");
        CommandReply lot = await _data.UpdateItemAsync(item, 3, "fix-1-lot", lotTracking: "Required");
        CommandReply all = await _data.UpdateItemAsync(item, 3, "fix-1-all", itemType: "Service", baseUnit: "KGM", lotTracking: "Required");
        Assert.Equal((422, "R-MD-06", "item_type_fixed"), (type.Status, type.RuleId, type.Code));
        Assert.Equal((422, "R-MD-06", "base_unit_fixed"), (unit.Status, unit.RuleId, unit.Code));
        Assert.Equal((422, "R-MD-06", "lot_tracking_fixed"), (lot.Status, lot.RuleId, lot.Code));
        Assert.Equal(["item_type_fixed", "base_unit_fixed", "lot_tracking_fixed"], all.Json!["errors"]!.AsArray().Select(error => error!["code"]!.GetValue<string>()));
        Assert.Equal(("Stocked", "H87", "None", 3L), await ItemAsync(item));

        // The other attributes stay changeable after the first entry.
        CommandReply renamed = await _data.UpdateItemAsync(item, 3, "fix-1-rename", description: "Renamed after posting", salesMultiple: "5");
        Assert.True(renamed.Status == 200, renamed.Body);
        Assert.Equal(("Renamed after posting", "5"), (renamed.Json!["description"]!.GetValue<string>(), renamed.Json["salesMultiple"]!.GetValue<string>()));
    }

    [Fact]
    public async Task R_INV_02_D_72_an_ITEM_UPDATE_with_more_decimals_than_the_unit_has_or_an_unknown_unit_is_refused_and_changes_nothing()
    {
        (Guid item, _) = await _data.ItemAsync("FIX-UNIT");

        // H87 has no decimals; with KGM, which has three, in the same command the value is accepted.
        CommandReply half = await _data.UpdateItemAsync(item, 1, "fix-unit-half", salesMultiple: "0.5");
        CommandReply unknown = await _data.UpdateItemAsync(item, 1, "fix-unit-unknown", baseUnit: "XXX");
        Assert.Equal((422, "R-INV-02", "quantity_precision", "salesMultiple"), (half.Status, half.RuleId, half.Code, Field(half)));
        Assert.Equal((400, "base_unit_unknown"), (unknown.Status, unknown.Code));
        Assert.Equal(("Stocked", "H87", "None", 1L), await ItemAsync(item));

        CommandReply kilograms = await _data.UpdateItemAsync(item, 1, "fix-unit-kg", baseUnit: "KGM", salesMultiple: "0.5");
        Assert.True(kilograms.Status == 200, kilograms.Body);
    }

    [Fact]
    public async Task R_MD_06_D_72_a_different_item_number_is_always_refused_and_an_equal_one_is_ignored()
    {
        (Guid item, _) = await _data.ItemAsync("FIX-NUM");

        CommandReply other = await _data.UpdateItemAsync(item, 1, "fix-num-other", itemNumber: "FIX-OTHER");
        CommandReply equal = await _data.UpdateItemAsync(item, 1, "fix-num-equal", itemNumber: "fix-num", description: "Same number");

        Assert.Equal((422, "R-MD-06", "item_number_fixed"), (other.Status, other.RuleId, other.Code));
        Assert.True(equal.Status == 200, equal.Body);
        Assert.Equal("FIX-NUM", await _host.ScalarAsync("SELECT item_number FROM kernel.item WHERE id = @id", Ct, ("id", item)));
    }

    [Fact]
    public async Task R_API_02_D_72_ITEM_UPDATE_checks_the_items_version_and_writes_one_audit_event_and_ITEM_UPDATED_only_with_no_company()
    {
        (Guid item, Guid row) = await _data.ItemAsync("FIX-EVT");

        CommandReply stale = await _data.UpdateItemAsync(item, 2, "fix-evt-stale");
        CommandReply updated = await _data.UpdateItemAsync(item, 1, "fix-evt", baseUnit: "KGM", description: "Weighed");

        Assert.Equal((412, "version_stale"), (stale.Status, stale.Code));
        Assert.True(updated.Status == 200, updated.Body);
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE aggregate_id = @id AND event_type = 'ITEM_UPDATED' AND company_id IS NULL", Ct, ("id", item)));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE aggregate_id = @id AND event_type LIKE 'ITEM_COMPANY%' AND event_type <> 'ITEM_COMPANY_CREATED'", Ct, ("id", row)));
        Assert.Equal(("H87", "KGM"), ((string)(await _host.ScalarAsync("SELECT changes->'baseUnit'->>'before' FROM kernel.audit_event WHERE entity_type = 'Item' AND entity_id = @id AND changes ? 'baseUnit' AND changes ? 'version'", Ct, ("id", item)))!,
            (string)(await _host.ScalarAsync("SELECT changes->'baseUnit'->>'after' FROM kernel.audit_event WHERE entity_type = 'Item' AND entity_id = @id AND changes ? 'baseUnit' AND changes ? 'version'", Ct, ("id", item)))!));
        Assert.Equal("KGM", await _host.ScalarAsync("SELECT payload->>'baseUnit' FROM kernel.outbox_event WHERE aggregate_id = @id AND event_type = 'ITEM_UPDATED'", Ct, ("id", item)));
    }

    [Fact]
    public async Task R_PP_05_D_71_D_72_an_ITEM_UPDATE_to_Stocked_is_refused_when_INVENTORY_has_no_rule_for_the_group_in_one_of_the_items_companies()
    {
        string group = await _data.GroupAsync("tostk");
        (Guid item, _) = await _data.ItemOfTypeAsync("TO-STOCKED", "NonStocked", group);

        CommandReply refused = await _data.UpdateItemAsync(item, 1, "to-stocked");
        Assert.Equal((422, PostingProfileIncomplete.RuleId, PostingProfileIncomplete.Code), (refused.Status, refused.RuleId, refused.Code));
        Assert.Contains(group, refused.Body, StringComparison.Ordinal);
        Assert.Equal("NonStocked", await _host.ScalarAsync("SELECT item_type FROM kernel.item WHERE id = @id", Ct, ("id", item)));

        // With the group's rules in place the same change passes.
        await _data.StockedRulesAsync(Se01, group, "tostk");
        CommandReply accepted = await _data.UpdateItemAsync(item, 1, "to-stocked-2");
        Assert.True(accepted.Status == 200, accepted.Body);
    }

    [Fact]
    public async Task R_PP_05_D_72_RR_145_an_ITEM_UPDATE_of_the_type_checks_only_Active_rows_and_UNBLOCK_then_checks_the_new_type()
    {
        string group = await _data.GroupAsync("blkd");
        (Guid item, Guid row) = await _data.ItemOfTypeAsync("TO-STOCKED-B", "NonStocked", group);
        Assert.True((await _data.ItemCompanyAsync(row, "block", 1, "blkd-block", "Quality hold")).Status == 200);

        CommandReply typed = await _data.UpdateItemAsync(item, 1, "blkd-type");
        CommandReply unblock = await _data.ItemCompanyAsync(row, "unblock", 2, "blkd-unblock");

        Assert.True(typed.Status == 200, typed.Body);
        Assert.Equal((422, PostingProfileIncomplete.Code), (unblock.Status, unblock.Code));
        Assert.Equal("Blocked", await _data.StatusAsync("item_company", row));
    }

    [Fact]
    public async Task D_72_R_MD_05_ITEM_COMPANY_CREATE_adds_an_existing_item_to_a_second_company_once_with_one_audit_event_and_ITEM_COMPANY_CREATED()
    {
        Guid se02 = await _data.SecondCompanyAsync();
        (Guid item, _) = await _data.ItemAsync("ADD-SE02");

        CommandReply created = await _data.CreateItemCompanyAsync(item, se02, "add-se02");
        CommandReply duplicate = await _data.CreateItemCompanyAsync(item, se02, "add-se02-again");
        CommandReply inSe01 = await _data.CreateItemCompanyAsync(item, Se01, "add-se01");
        CommandReply unknownItem = await _data.CreateItemCompanyAsync(Guid.NewGuid(), se02, "add-unknown");

        Assert.True(created.Status == 200, created.Body);
        Guid row = created.Json!["id"]!.GetValue<Guid>();
        Assert.Equal((item, se02, "Active", 1L), (created.Json["itemId"]!.GetValue<Guid>(), created.Json["companyId"]!.GetValue<Guid>(), created.Json["status"]!.GetValue<string>(), created.Json["version"]!.GetValue<long>()));
        Assert.Equal("\"1\"", created.ETag);
        Assert.Equal((422, "R-MD-05", "item_company_duplicate"), (duplicate.Status, duplicate.RuleId, duplicate.Code));
        Assert.Equal((422, "R-MD-05", "item_company_duplicate"), (inSe01.Status, inSe01.RuleId, inSe01.Code));
        Assert.Equal((400, "item_unknown"), (unknownItem.Status, unknownItem.Code));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.audit_event WHERE entity_type = 'ItemCompany' AND entity_id = @id", Ct, ("id", row)));
        Assert.Equal(se02, await _host.ScalarAsync("SELECT company_id FROM kernel.outbox_event WHERE aggregate_id = @id AND event_type = 'ITEM_COMPANY_CREATED'", Ct, ("id", row)));
        Assert.Equal(2L, await _host.ScalarAsync("SELECT count(*) FROM kernel.item_company WHERE item_id = @id", Ct, ("id", item)));
    }

    [Fact]
    public async Task R_PP_05_RR_145_ITEM_COMPANY_CREATE_is_refused_when_its_group_has_no_rule_in_the_company()
    {
        Guid se02 = await _data.SecondCompanyAsync();
        string group = await _data.GroupAsync("crt");
        await _data.StockedRulesAsync(Se01, group, "crt");
        (Guid item, _) = await _data.ItemAsync("ADD-NORULE", group);

        CommandReply refused = await _data.CreateItemCompanyAsync(item, se02, "add-norule", group);

        Assert.Equal((422, PostingProfileIncomplete.RuleId, PostingProfileIncomplete.Code), (refused.Status, refused.RuleId, refused.Code));
        Assert.Contains("SE02", refused.Body, StringComparison.Ordinal);
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.item_company WHERE item_id = @id", Ct, ("id", item)));
    }

    [Fact]
    public async Task R_PP_05_RR_145_a_group_change_on_an_Active_row_is_refused_without_a_rule_and_on_a_Blocked_row_it_passes_and_UNBLOCK_is_refused()
    {
        string group = await _data.GroupAsync("chg");
        (_, Guid active) = await _data.ItemAsync("CHG-ACTIVE");
        (_, Guid blocked) = await _data.ItemAsync("CHG-BLOCKED");
        Assert.True((await _data.ItemCompanyAsync(blocked, "block", 1, "chg-block", "Quality hold")).Status == 200);

        CommandReply onActive = await _data.UpdateItemCompanyAsync(active, 1, "chg-active", group);
        CommandReply onBlocked = await _data.UpdateItemCompanyAsync(blocked, 2, "chg-blocked", group);
        CommandReply unblock = await _data.ItemCompanyAsync(blocked, "unblock", 3, "chg-unblock");

        Assert.Equal((422, PostingProfileIncomplete.RuleId, PostingProfileIncomplete.Code), (onActive.Status, onActive.RuleId, onActive.Code));
        Assert.Equal("TRADE_GOODS", await _host.ScalarAsync("SELECT item_posting_group FROM kernel.item_company WHERE id = @id", Ct, ("id", active)));
        Assert.True(onBlocked.Status == 200, onBlocked.Body);
        Assert.Equal((group, "Blocked", 3L), (onBlocked.Json!["itemPostingGroup"]!.GetValue<string>(), onBlocked.Json["status"]!.GetValue<string>(), onBlocked.Json["version"]!.GetValue<long>()));
        Assert.Equal((422, PostingProfileIncomplete.Code), (unblock.Status, unblock.Code));

        // A change of the other columns on an Active row runs no check, writes one audit event and ITEM_COMPANY_UPDATED.
        CommandReply tax = await _data.UpdateItemCompanyAsync(active, 1, "chg-tax", taxClass: "Reduced");
        Assert.True(tax.Status == 200, tax.Body);
        Assert.Equal("Reduced", await _host.ScalarAsync("SELECT changes->'taxClass'->>'after' FROM kernel.audit_event WHERE entity_type = 'ItemCompany' AND entity_id = @id AND changes ? 'taxClass' AND changes ? 'version'", Ct, ("id", active)));
        Assert.Equal(Se01, await _host.ScalarAsync("SELECT company_id FROM kernel.outbox_event WHERE aggregate_id = @id AND event_type = 'ITEM_COMPANY_UPDATED'", Ct, ("id", active)));
    }

    [Fact]
    public async Task R_DOC_01_ITEM_COMPANY_UPDATE_of_an_Inactive_row_is_transition_not_allowed_and_a_stale_version_is_412()
    {
        (_, Guid row) = await _data.ItemAsync("UPD-INACTIVE");
        CommandReply stale = await _data.UpdateItemCompanyAsync(row, 2, "upd-inactive-stale", taxClass: "Zero");
        Assert.True((await _data.ItemCompanyAsync(row, "deactivate", 1, "upd-inactive-deactivate")).Status == 200);

        CommandReply refused = await _data.UpdateItemCompanyAsync(row, 2, "upd-inactive", taxClass: "Zero");

        Assert.Equal((412, "version_stale"), (stale.Status, stale.Code));
        Assert.Equal((422, "R-DOC-01", "transition_not_allowed"), (refused.Status, refused.RuleId, refused.Code));
        Assert.Equal("Standard", await _host.ScalarAsync("SELECT tax_class FROM kernel.item_company WHERE id = @id", Ct, ("id", row)));
    }

    [Fact]
    public async Task R_DOC_01_D_43_default_units_are_refused_and_a_default_warehouse_that_is_not_Active_is_refused_when_written()
    {
        Guid se02 = await _data.SecondCompanyAsync();
        (Guid item, Guid row) = await _data.ItemAsync("DEF-UNITS");
        Guid blockedWarehouse = await _data.WarehouseAsync("W2");
        Assert.True((await _data.WarehouseCommandAsync(blockedWarehouse, "block", 1, "def-w2-block", "Stocktake")).Status == 200);

        CommandReply createUnit = await _data.CreateItemCompanyAsync(item, se02, "def-create-unit", defaultSalesUnit: "H87");
        CommandReply updateUnit = await _data.UpdateItemCompanyAsync(row, 1, "def-update-unit", defaultPurchaseUnit: "H87");
        CommandReply createWarehouse = await _data.CreateItemCompanyAsync(item, se02, "def-create-wh", defaultWarehouse: DefaultWarehouse);
        CommandReply updateWarehouse = await _data.UpdateItemCompanyAsync(row, 1, "def-update-wh", defaultWarehouse: blockedWarehouse);

        Assert.Equal((400, "default_unit_not_supported"), (createUnit.Status, createUnit.Code));
        Assert.Equal("defaultSalesUnit", createUnit.Json!["errors"]![0]!["details"]!["field"]!.GetValue<string>());
        // Milestone 3 step 2 (P32-13, D-86): the base unit's own code is no default purchase unit; an empty one means the base unit.
        Assert.Equal((400, "default_purchase_unit_invalid"), (updateUnit.Status, updateUnit.Code));
        Assert.Equal((400, "default_warehouse_other_company"), (createWarehouse.Status, createWarehouse.Code));
        Assert.Equal((422, "R-DOC-01", "warehouse_not_active"), (updateWarehouse.Status, updateWarehouse.RuleId, updateWarehouse.Code));

        // An Active warehouse of the company is accepted; once it is blocked later, it stays the default (advisory, P7-4).
        Guid active = await _data.WarehouseAsync("W3");
        CommandReply accepted = await _data.UpdateItemCompanyAsync(row, 1, "def-update-ok", defaultWarehouse: active);
        Assert.True(accepted.Status == 200, accepted.Body);
        Assert.True((await _data.WarehouseCommandAsync(active, "block", 1, "def-w3-block", "Stocktake")).Status == 200);
        Assert.Equal(active, await _host.ScalarAsync("SELECT default_warehouse_id FROM kernel.item_company WHERE id = @id", Ct, ("id", row)));
    }

    [Fact]
    public async Task R_API_03_D_72_an_omitted_required_member_of_ITEM_UPDATE_or_ITEM_COMPANY_CREATE_or_UPDATE_is_400_and_never_a_default()
    {
        Guid se02 = await _data.SecondCompanyAsync();
        (Guid item, Guid row) = await _data.ItemOfTypeAsync("REQ-OMIT", "NonStocked");

        CommandReply noType = await _host.PostAsync(ItemUpdate(item), new { description = "No type", baseUnit = "H87", lotTracking = "None" }, "req-no-type", ifMatch: "\"1\"", cancellationToken: Ct);
        CommandReply noLot = await _host.PostAsync(ItemUpdate(item), new { description = "No lot", itemType = "NonStocked", baseUnit = "H87" }, "req-no-lot", ifMatch: "\"1\"", cancellationToken: Ct);
        CommandReply noFlags = await _host.PostAsync(ItemCompanyCommand(row, "update"), new { itemPostingGroup = "TRADE_GOODS", taxClass = "Reduced" }, "req-no-flags", ifMatch: "\"1\"", cancellationToken: Ct);
        CommandReply noTax = await _host.PostAsync(ItemCompanyCommand(row, "update"), new { itemPostingGroup = "TRADE_GOODS", salesAllowed = true, purchaseAllowed = true }, "req-no-tax", ifMatch: "\"1\"", cancellationToken: Ct);
        CommandReply createNoTax = await _host.PostAsync("/v1/kernel/item-companies", new { companyId = se02, itemId = item, itemPostingGroup = "TRADE_GOODS", costingMethod = "MovingAverage", salesAllowed = true, purchaseAllowed = true }, "req-create-no-tax", cancellationToken: Ct);
        CommandReply createNoCosting = await _host.PostAsync("/v1/kernel/item-companies", new { companyId = se02, itemId = item, itemPostingGroup = "TRADE_GOODS", taxClass = "Standard", salesAllowed = true, purchaseAllowed = true }, "req-create-no-costing", cancellationToken: Ct);

        Assert.Equal((400, "item_type_required", "itemType"), (noType.Status, noType.Code, Field(noType)));
        Assert.Equal((400, "lot_tracking_required", "lotTracking"), (noLot.Status, noLot.Code, Field(noLot)));
        Assert.Equal(400, noFlags.Status);
        Assert.Equal(["sales_allowed_required", "purchase_allowed_required"], noFlags.Json!["errors"]!.AsArray().Select(error => error!["code"]!.GetValue<string>()));
        Assert.Equal((400, "tax_class_required", "taxClass"), (noTax.Status, noTax.Code, Field(noTax)));
        Assert.Equal((400, "tax_class_required", "taxClass"), (createNoTax.Status, createNoTax.Code, Field(createNoTax)));
        Assert.Equal((400, "costing_method_required", "costingMethod"), (createNoCosting.Status, createNoCosting.Code, Field(createNoCosting)));
        // Nothing was stored with a default: the item stays NonStocked and the row keeps its flags and tax class at version 1.
        Assert.Equal(("NonStocked", "H87", "None", 1L), await ItemAsync(item));
        Assert.Equal((true, true, "Standard", 1L), ((bool)(await _host.ScalarAsync("SELECT sales_allowed FROM kernel.item_company WHERE id = @id", Ct, ("id", row)))!, (bool)(await _host.ScalarAsync("SELECT purchase_allowed FROM kernel.item_company WHERE id = @id", Ct, ("id", row)))!,
            (string)(await _host.ScalarAsync("SELECT tax_class FROM kernel.item_company WHERE id = @id", Ct, ("id", row)))!, (long)(await _host.ScalarAsync("SELECT version FROM kernel.item_company WHERE id = @id", Ct, ("id", row)))!));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.item_company WHERE item_id = @id", Ct, ("id", item)));
    }

    [Fact]
    public async Task R_API_03_an_undefined_enum_value_sent_as_an_integer_is_400_not_500()
    {
        Guid se02 = await _data.SecondCompanyAsync();
        (Guid item, Guid row) = await _data.ItemAsync("REQ-ENUM");

        CommandReply type = await _host.PostAsync(ItemUpdate(item), new { description = "Bad type", itemType = 9, baseUnit = "H87", lotTracking = "None" }, "enum-type", ifMatch: "\"1\"", cancellationToken: Ct);
        CommandReply lot = await _host.PostAsync(ItemUpdate(item), new { description = "Bad lot", itemType = "Stocked", baseUnit = "H87", lotTracking = 9 }, "enum-lot", ifMatch: "\"1\"", cancellationToken: Ct);
        CommandReply tax = await _host.PostAsync(ItemCompanyCommand(row, "update"), new { itemPostingGroup = "TRADE_GOODS", taxClass = 9, salesAllowed = true, purchaseAllowed = true }, "enum-tax", ifMatch: "\"1\"", cancellationToken: Ct);
        CommandReply costing = await _host.PostAsync("/v1/kernel/item-companies", new { companyId = se02, itemId = item, itemPostingGroup = "TRADE_GOODS", taxClass = "Standard", costingMethod = 9, salesAllowed = true, purchaseAllowed = true }, "enum-costing", cancellationToken: Ct);
        CommandReply createTax = await _host.PostAsync("/v1/kernel/item-companies", new { companyId = se02, itemId = item, itemPostingGroup = "TRADE_GOODS", taxClass = 9, costingMethod = "MovingAverage", salesAllowed = true, purchaseAllowed = true }, "enum-create-tax", cancellationToken: Ct);

        Assert.Equal((400, "request_body_invalid"), (type.Status, type.Code));
        Assert.Equal((400, "request_body_invalid"), (lot.Status, lot.Code));
        Assert.Equal((400, "request_body_invalid"), (tax.Status, tax.Code));
        Assert.Equal((400, "request_body_invalid"), (costing.Status, costing.Code));
        Assert.Equal((400, "request_body_invalid"), (createTax.Status, createTax.Code));
        Assert.Equal(("Stocked", "H87", "None", 1L), await ItemAsync(item));
    }

    private static string Field(CommandReply reply) => reply.Json!["errors"]![0]!["details"]!["field"]!.GetValue<string>();

    private async Task<(string Type, string Unit, string Lot, long Version)> ItemAsync(Guid item)
    {
        string type = (string)(await _host.ScalarAsync("SELECT item_type FROM kernel.item WHERE id = @id", Ct, ("id", item)))!;
        string unit = (string)(await _host.ScalarAsync("SELECT base_unit FROM kernel.item WHERE id = @id", Ct, ("id", item)))!;
        string lot = (string)(await _host.ScalarAsync("SELECT lot_tracking FROM kernel.item WHERE id = @id", Ct, ("id", item)))!;
        long version = (long)(await _host.ScalarAsync("SELECT version FROM kernel.item WHERE id = @id", Ct, ("id", item)))!;
        return (type, unit, lot, version);
    }
}
