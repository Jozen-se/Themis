using System.Globalization;
using Npgsql;
using Themis.Integration.Tests.Pipeline;
using static Themis.Integration.Tests.MasterData.LifecycleTestData;

namespace Themis.Integration.Tests.MasterData;

/// <summary>
/// ITEM_UNIT.CREATE, UPDATE and the reads end to end (milestone 3 step 2, P32-9 to P32-11, D-86): the unit code is unique for the item
/// (R-MD-05) and never its base unit, the factor is above zero and fixed from the first use (R-UOM-01), a default purchase unit keeps its
/// purpose (R-DOC-01), and an item with a unit keeps its base unit (R-MD-06). No command can store a line in an item unit before milestone 3
/// step 5, so the R-UOM-01 tests turn the unit of a stored line by hand, as the migrator; it is KGM there, because a line's unit still references
/// kernel.unit_of_measure, which has no pack codes.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class ItemUnitCommandTests : IAsyncLifetime
{
    private const string Units = "/v1/kernel/item-units";
    private static readonly string[] ForSales = ["Sales"];
    private static readonly string[] UnknownPurpose = ["Storage"];

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;
    private LifecycleTestData _data = null!;

    public ItemUnitCommandTests(PostgresFixture db)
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

    public async ValueTask DisposeAsync()
    {
        // The rows these tests turned by hand must not meet a later test's invariant check.
        await _db.TruncateAsync(CancellationToken.None);
        await _host.DisposeAsync();
    }

    private static string[] Codes(CommandReply reply) => [.. reply.Json!["errors"]!.AsArray().Select(error => error!["code"]!.GetValue<string>())];

    private Task<CommandReply> CreateAsync(object body, string key) => _host.PostAsync(Units, body, key, cancellationToken: Ct);

    [Fact]
    public async Task P32_9_D_86_R_AUD_01_CREATE_stores_the_unit_with_one_audit_event_and_one_outbox_event_without_a_company_and_the_reads_return_it()
    {
        (Guid item, _) = await _data.ItemAsync("UNIT-1");
        (Guid other, _) = await _data.ItemAsync("UNIT-2");

        // A purpose named twice counts once, and the answer has them in one order.
        CommandReply created = await _data.CreateItemUnitAsync(item, "box100", "iu-create", "100", "Purchase", "Sales", "Purchase");
        CommandReply pallet = await _data.CreateItemUnitAsync(item, "PALLET", "iu-pallet", "9999999999.9999999999", "Sales");
        CommandReply sameCode = await _data.CreateItemUnitAsync(other, "BOX100", "iu-other", "0.0000000001");

        Assert.All([created, pallet, sameCode], reply => Assert.True(reply.Status == 200, reply.Body));
        Guid id = created.Json!["id"]!.GetValue<Guid>();
        Assert.Equal("\"1\"", created.ETag);
        Assert.Equal((item, "BOX100", "100"), (created.Json["itemId"]!.GetValue<Guid>(), created.Json["unitCode"]!.GetValue<string>(), created.Json["factorToBase"]!.GetValue<string>()));
        Assert.Equal(["Sales", "Purchase"], created.Json["purposes"]!.AsArray().Select(purpose => purpose!.GetValue<string>()));
        Assert.Equal("9999999999.9999999999", pallet.Json!["factorToBase"]!.GetValue<string>());
        Assert.Equal("0.0000000001", sameCode.Json!["factorToBase"]!.GetValue<string>());

        CommandReply byId = await _host.GetAsync($"{Units}/{id}", cancellationToken: Ct);
        CommandReply list = await _host.GetAsync($"{Units}?itemId={item}", cancellationToken: Ct);
        CommandReply none = await _host.GetAsync($"{Units}?itemId={Guid.NewGuid()}", cancellationToken: Ct);
        CommandReply noItem = await _host.GetAsync(Units, cancellationToken: Ct);
        CommandReply missing = await _host.GetAsync($"{Units}/{Guid.NewGuid()}", cancellationToken: Ct);

        Assert.Equal((200, created.Body), (byId.Status, byId.Body));
        Assert.Equal(["BOX100", "PALLET"], list.Json!.AsArray().Select(row => row!["unitCode"]!.GetValue<string>()));
        Assert.Empty(none.Json!.AsArray());
        Assert.Equal(400, noItem.Status);
        Assert.Equal((404, "item_unit_not_found"), (missing.Status, missing.Code));
        Assert.Equal($"{item}|BOX100|100|Sales, Purchase|1", await _host.ScalarAsync(
            "SELECT concat_ws('|', changes->'itemId'->>'after', changes->'unitCode'->>'after', changes->'factorToBase'->>'after', changes->'purposes'->>'after', changes->'version'->>'after') FROM kernel.audit_event WHERE command_name = 'ITEM_UNIT.CREATE' AND entity_type = 'ItemUnit' AND entity_id = @id", Ct, ("id", id)));
        Assert.Equal("ITEM_UNIT|BOX100|100|true", await _host.ScalarAsync(
            "SELECT concat_ws('|', aggregate_type, payload->>'unitCode', payload->>'factorToBase', (company_id IS NULL)::text) FROM kernel.outbox_event WHERE event_type = 'ITEM_UNIT_CREATED' AND aggregate_id = @id", Ct, ("id", id)));
        Assert.Equal(3L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE event_type = 'ITEM_UNIT_CREATED'", Ct));
    }

    [Theory]
    [InlineData("0", "factor_to_base_not_positive")]
    [InlineData("-1", "factor_to_base_not_positive")]
    [InlineData("10000000000", "value_out_of_range")]
    [InlineData("0.00000000001", "value_out_of_range")]
    public async Task P32_9_R_MON_01_a_factor_that_is_not_above_zero_or_does_not_fit_is_400_on_CREATE_and_UPDATE_and_never_rounded(string factor, string code)
    {
        (Guid item, _) = await _data.ItemAsync("UNIT-FACTOR");
        Guid unit = await _data.ItemUnitAsync(item, "BOX", "iu-factor-box");

        CommandReply create = await _data.CreateItemUnitAsync(item, "CASE", "iu-factor", factor);
        CommandReply update = await _data.UpdateItemUnitAsync(unit, 1, "iu-factor-update", factor);

        Assert.All([create, update], reply => Assert.Equal((400, code), (reply.Status, reply.Code)));
        Assert.Equal("BOX|100.0000000000|1", await _host.ScalarAsync("SELECT string_agg(concat_ws('|', unit_code, factor_to_base, version), ',') FROM kernel.item_unit", Ct));
    }

    [Fact]
    public async Task P32_9_R_MD_05_no_purpose_an_unknown_item_the_base_unit_and_a_duplicate_code_are_refused()
    {
        (Guid item, _) = await _data.ItemAsync("UNIT-REFUSED");
        await _data.ItemUnitAsync(item, "BOX", "iu-refused-box");

        CommandReply noPurpose = await CreateAsync(new { itemId = item, unitCode = "CASE", factorToBase = "10", purposes = Array.Empty<string>() }, "iu-no-purpose");
        CommandReply unknownPurpose = await CreateAsync(new { itemId = item, unitCode = "CASE", factorToBase = "10", purposes = UnknownPurpose }, "iu-unknown-purpose");
        CommandReply unknownItem = await _data.CreateItemUnitAsync(Guid.NewGuid(), "CASE", "iu-unknown-item");
        CommandReply baseUnit = await _data.CreateItemUnitAsync(item, "h87", "iu-base");
        CommandReply duplicate = await _data.CreateItemUnitAsync(item, "box", "iu-duplicate", "50");

        Assert.Equal((400, "purposes_required"), (noPurpose.Status, noPurpose.Code));
        Assert.Equal((400, "request_body_invalid"), (unknownPurpose.Status, unknownPurpose.Code));
        Assert.Equal((400, "item_unknown"), (unknownItem.Status, unknownItem.Code));
        Assert.Equal((400, "unit_code_is_base_unit"), (baseUnit.Status, baseUnit.Code));
        Assert.Equal((422, "R-MD-05", "item_unit_duplicate"), (duplicate.Status, duplicate.RuleId, duplicate.Code));
        Assert.Equal(1L, await _host.CountAsync("kernel.item_unit", Ct));
    }

    [Fact]
    public async Task P32_9_R_API_02_R_AUD_01_UPDATE_changes_factor_and_purposes_on_the_current_version_and_refuses_the_item_and_the_code()
    {
        (Guid item, _) = await _data.ItemAsync("UNIT-UPDATE");
        Guid unit = await _data.ItemUnitAsync(item, "BOX", "iu-update-box");
        string path = $"{Units}/{unit}/update";

        CommandReply withItem = await _host.PostAsync(path, new { factorToBase = "50", purposes = ForSales, itemId = item }, "iu-update-item", ifMatch: "\"1\"", cancellationToken: Ct);
        CommandReply withBoth = await _host.PostAsync(path, new { factorToBase = "50", purposes = ForSales, itemId = item, unitCode = "BOX" }, "iu-update-both", ifMatch: "\"1\"", cancellationToken: Ct);
        CommandReply noVersion = await _host.PostAsync(path, new { factorToBase = "50", purposes = ForSales }, "iu-update-none", cancellationToken: Ct);
        CommandReply changed = await _data.UpdateItemUnitAsync(unit, 1, "iu-update", "50.5", "Sales");
        CommandReply stale = await _data.UpdateItemUnitAsync(unit, 1, "iu-update-stale", "60");
        CommandReply unknown = await _data.UpdateItemUnitAsync(Guid.NewGuid(), 1, "iu-update-unknown");

        Assert.Equal((400, "item_unit_key_fixed"), (withItem.Status, withItem.Code));
        Assert.Equal(400, withBoth.Status);
        Assert.Equal(["item_unit_key_fixed", "item_unit_key_fixed"], Codes(withBoth));
        Assert.Equal(428, noVersion.Status);
        Assert.True(changed.Status == 200, changed.Body);
        Assert.Equal("\"2\"", changed.ETag);
        Assert.Equal((412, "version_stale"), (stale.Status, stale.Code));
        Assert.Equal((404, "item_unit_not_found"), (unknown.Status, unknown.Code));
        Assert.Equal("""{"version": {"after": "2", "before": "1"}, "purposes": {"after": "Sales", "before": "Purchase"}, "factorToBase": {"after": "50.5", "before": "100"}}""",
            await _host.ScalarAsync("SELECT changes::text FROM kernel.audit_event WHERE command_name = 'ITEM_UNIT.UPDATE'", Ct));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE event_type = 'ITEM_UNIT_UPDATED' AND company_id IS NULL AND payload->>'factorToBase' = '50.5'", Ct));
    }

    [Theory]
    [InlineData("Posted", "Open", true)]
    [InlineData("Posted", "Cancelled", true)]
    [InlineData("Reversed", "Closed", true)]
    [InlineData("Draft", "Open", false)]
    [InlineData("Discarded", "Open", false)]
    public async Task R_UOM_01_D_86_the_factor_is_fixed_once_a_line_with_the_unit_stands_on_a_document_that_is_neither_Draft_nor_Discarded(string documentStatus, string lineStatus, bool isFixed)
    {
        (Guid item, _) = await _data.ItemAsync("UOM-USED");
        Guid kilo = await _data.ItemUnitAsync(item, "KGM", "uom-kilo");
        Guid unusedUnit = await _data.ItemUnitAsync(item, "CASE", "uom-case");
        (Guid otherItem, _) = await _data.ItemAsync("UOM-OTHER");
        Guid otherKilo = await _data.ItemUnitAsync(otherItem, "KGM", "uom-other-kilo");
        await StoredLineInAsync(item, "KGM", documentStatus, lineStatus, "uom");

        CommandReply factor = await _data.UpdateItemUnitAsync(kilo, 1, "uom-factor", "50");
        CommandReply unused = await _data.UpdateItemUnitAsync(unusedUnit, 1, "uom-unused", "50");
        CommandReply other = await _data.UpdateItemUnitAsync(otherKilo, 1, "uom-other", "50");

        Assert.Equal(isFixed ? (422, "R-UOM-01", "item_unit_factor_fixed") : (200, null, null), (factor.Status, factor.RuleId, factor.Code));
        // Another unit of the item, and the same code on another item, are not used by the line.
        Assert.All([unused, other], reply => Assert.True(reply.Status == 200, reply.Body));
        Assert.Equal(isFixed ? 100m : 50m, await _host.ScalarAsync("SELECT factor_to_base FROM kernel.item_unit WHERE id = @id", Ct, ("id", kilo)));
    }

    [Fact]
    public async Task R_UOM_01_D_79_a_used_unit_keeps_its_factor_when_only_another_company_uses_it_and_its_purposes_still_change()
    {
        Guid se02 = await _data.SecondCompanyAsync();
        (Guid item, _) = await _data.ItemAsync("UOM-SE02");
        Assert.True((await _data.CreateItemCompanyAsync(item, se02, "uom-se02-row")).Status == 200);
        Guid kilo = await _data.ItemUnitAsync(item, "KGM", "uom-se02-kilo");
        Guid draft = await _data.DraftInAsync(se02, item, await _data.PostingSetupAsync(se02), "uom-se02");
        Assert.Equal(200, (await _data.PostAsync(draft, "uom-se02-post")).Status);
        await TurnLineAsync(draft, "KGM", "Open");

        CommandReply factor = await _data.UpdateItemUnitAsync(kilo, 1, "uom-se02-factor", "50");
        // The same factor, also written with other decimals, is no change.
        CommandReply purposes = await _data.UpdateItemUnitAsync(kilo, 1, "uom-se02-purposes", "100.00", "Sales", "Purchase");

        Assert.Equal((422, "R-UOM-01", "item_unit_factor_fixed"), (factor.Status, factor.RuleId, factor.Code));
        Assert.True(purposes.Status == 200, purposes.Body);
        Assert.Equal("100|2", $"{purposes.Json!["factorToBase"]!.GetValue<string>()}|{purposes.Json["version"]!.GetValue<long>()}");
    }

    [Fact]
    public async Task R_DOC_01_P32_13_D_86_the_purpose_Purchase_stays_while_a_company_names_the_unit_as_its_default_purchase_unit()
    {
        (Guid item, Guid row) = await _data.ItemAsync("PURPOSE");
        Guid box = await _data.ItemUnitAsync(item, "BOX", "purpose-box", "100", "Sales", "Purchase");
        Assert.Equal(200, (await _data.UpdateItemCompanyAsync(row, 1, "purpose-default", defaultPurchaseUnit: "BOX")).Status);

        CommandReply removed = await _data.UpdateItemUnitAsync(box, 1, "purpose-removed", "100", "Sales");
        CommandReply kept = await _data.UpdateItemUnitAsync(box, 1, "purpose-kept", "50", "Purchase");
        // Another status of the row changes nothing: the row still names the unit.
        Assert.Equal(200, (await _data.ItemCompanyAsync(row, "deactivate", 2, "purpose-deactivate")).Status);
        CommandReply inactive = await _data.UpdateItemUnitAsync(box, 2, "purpose-inactive", "50", "Sales");

        Assert.Equal((422, "R-DOC-01", "item_unit_purpose_in_use"), (removed.Status, removed.RuleId, removed.Code));
        Assert.Contains("SE01", removed.Body, StringComparison.Ordinal);
        Assert.True(kept.Status == 200, kept.Body);
        Assert.Equal((422, "R-DOC-01", "item_unit_purpose_in_use"), (inactive.Status, inactive.RuleId, inactive.Code));
    }

    [Fact]
    public async Task R_UOM_01_R_DOC_01_an_UPDATE_that_breaks_both_rules_names_both()
    {
        (Guid item, Guid row) = await _data.ItemAsync("BOTH");
        Guid kilo = await _data.ItemUnitAsync(item, "KGM", "both-kilo");
        Assert.Equal(200, (await _data.UpdateItemCompanyAsync(row, 1, "both-default", defaultPurchaseUnit: "KGM")).Status);
        await StoredLineInAsync(item, "KGM", "Posted", "Open", "both");

        CommandReply both = await _data.UpdateItemUnitAsync(kilo, 1, "both-update", "50", "Sales");

        Assert.Equal(422, both.Status);
        Assert.Equal(["item_unit_factor_fixed", "item_unit_purpose_in_use"], Codes(both));
    }

    [Fact]
    public async Task R_MD_06_D_86_the_base_unit_is_fixed_while_the_item_has_an_item_unit_and_the_other_attributes_are_not()
    {
        (Guid item, _) = await _data.ItemAsync("BASE-UNIT");
        await _data.ItemUnitAsync(item, "BOX", "base-box");

        CommandReply unit = await _data.UpdateItemAsync(item, 1, "base-unit", baseUnit: "KGM");
        CommandReply others = await _data.UpdateItemAsync(item, 1, "base-others", itemType: "NonStocked", lotTracking: "Required");

        Assert.Equal((422, "R-MD-06", "base_unit_fixed"), (unit.Status, unit.RuleId, unit.Code));
        Assert.Contains("item units", unit.Body, StringComparison.Ordinal);
        Assert.True(others.Status == 200, others.Body);
        Assert.Equal("H87", await _host.ScalarAsync("SELECT base_unit FROM kernel.item WHERE id = @id", Ct, ("id", item)));
    }

    [Fact]
    public async Task R_SEC_01_P32_16_a_user_without_the_permissions_is_refused_and_nothing_is_stored()
    {
        (Guid item, _) = await _data.ItemAsync("UNIT-DENIED");

        CommandReply create = await _host.PostAsync(Units, new { itemId = item, unitCode = "BOX", factorToBase = "1", purposes = ForSales }, "iu-denied", subject: TestUsers.ClerkSubject, cancellationToken: Ct);
        CommandReply read = await _host.GetAsync($"{Units}?itemId={item}", subject: TestUsers.ClerkSubject, cancellationToken: Ct);

        Assert.All([create, read], reply => Assert.Equal((403, "R-SEC-01"), (reply.Status, reply.RuleId)));
        Assert.Equal(0L, await _host.CountAsync("kernel.item_unit", Ct));
    }

    [Theory]
    [InlineData("UPDATE kernel.item_unit SET factor_to_base = 0", "23514", "ck_item_unit_factor_to_base_positive")]
    [InlineData("UPDATE kernel.item_unit SET factor_to_base = -1", "23514", "ck_item_unit_factor_to_base_positive")]
    [InlineData("UPDATE kernel.item_unit SET factor_to_base = 'NaN'", "23514", "ck_item_unit_factor_to_base_positive")]
    [InlineData("UPDATE kernel.item_unit SET for_purchase = false", "23514", "ck_item_unit_purposes")]
    [InlineData("UPDATE kernel.item_unit SET unit_code = 'BOX'", "23505", "ak_item_unit_item_unit_code")]
    [InlineData("UPDATE kernel.item_unit SET item_id = '00000000-0000-0000-0000-0000000000aa' WHERE unit_code = 'BOX'", "23503", "fk_item_unit_item")]
    [InlineData("UPDATE kernel.item_company SET default_purchase_unit = 'CRATE'", "23503", "fk_item_company_default_purchase_unit")]
    [InlineData("UPDATE kernel.item_company SET reorder_point = -1", "23514", "ck_item_company_reorder_point")]
    [InlineData("UPDATE kernel.item_company SET reorder_point = 'NaN'", "23514", "ck_item_company_reorder_point")]
    [InlineData("UPDATE kernel.item_company SET reorder_quantity = -1", "23514", "ck_item_company_reorder_quantity")]
    [InlineData("UPDATE kernel.item_company SET reorder_quantity = 'NaN'", "23514", "ck_item_company_reorder_quantity")]
    [InlineData("UPDATE kernel.item_company SET safety_stock = -1", "23514", "ck_item_company_safety_stock")]
    [InlineData("UPDATE kernel.item_company SET safety_stock = 'NaN'", "23514", "ck_item_company_safety_stock")]
    [InlineData("UPDATE kernel.item_company SET lead_time_days = -1", "23514", "ck_item_company_lead_time_days")]
    [InlineData("UPDATE kernel.item_company SET lead_time_days = 3651", "23514", "ck_item_company_lead_time_days")]
    public async Task P32_9_P32_12_P32_13_the_tables_refuse_what_the_commands_refuse(string sql, string state, string constraint)
    {
        (Guid item, _) = await _data.ItemAsync("TABLE");
        await _data.ItemUnitAsync(item, "BOX", "table-box");
        await _data.ItemUnitAsync(item, "CASE", "table-case");

        PostgresException error = await Assert.ThrowsAsync<PostgresException>(() => _db.ExecuteAsMigratorAsync(sql, Ct));

        Assert.Equal((state, constraint), (error.SqlState, error.ConstraintName));
    }

    /// <summary>A line of the item turned to the unit by hand on an inventory adjustment in the status, which the document gets by its own commands.</summary>
    private async Task StoredLineInAsync(Guid item, string unit, string documentStatus, string lineStatus, string key)
    {
        Guid draft = await _data.DraftAsync(item, DefaultWarehouse, key);
        if (documentStatus is "Posted" or "Reversed")
        {
            Assert.Equal(200, (await _data.PostAsync(draft, key + "-post")).Status);
        }

        if (documentStatus is "Reversed")
        {
            CommandReply reversed = await _host.PostAsync($"{Adjustments}/{draft}/reverse", new { postingDate = June, reason = "Wrong count" }, key + "-reverse", ifMatch: "\"2\"", subject: TestUsers.ClerkSubject, cancellationToken: Ct);
            Assert.True(reversed.Status == 200, reversed.Body);
        }

        if (documentStatus is "Discarded")
        {
            CommandReply discarded = await _host.PostAsync($"{Adjustments}/{draft}/discard", null, key + "-discard", ifMatch: "\"1\"", subject: TestUsers.ClerkSubject, cancellationToken: Ct);
            Assert.True(discarded.Status == 200, discarded.Body);
        }

        Assert.Equal(documentStatus, await _data.StatusAsync("document", draft));
        await TurnLineAsync(draft, unit, lineStatus);
    }

    /// <summary>The unit and the line status of the document's stored lines, by hand: no command writes either before milestone 3 step 5.</summary>
    private async Task TurnLineAsync(Guid document, string unit, string lineStatus) =>
        await _db.ExecuteAsMigratorAsync(string.Create(CultureInfo.InvariantCulture, $"UPDATE kernel.document_line SET unit_code = '{unit}', line_status = '{lineStatus}' WHERE document_id = '{document}'"), Ct);
}
