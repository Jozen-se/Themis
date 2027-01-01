using System.Globalization;
using System.Text.Json.Nodes;
using Themis.Integration.Tests.MasterData;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Primitives;

namespace Themis.Integration.Tests.Documents;

/// <summary>
/// The draft of a module's document with a party role (milestone 3 step 5, release 5-1; P35-2, S5-3, S5-4, D-90): its supplier, currency, pack units and
/// prices, and what the contract refuses, on the type PROBE_PURCHASE.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class PurchaseDraftContractTests : PurchaseDocumentTestBase, IClassFixture<ModuleDocumentsDatabase>
{
    public PurchaseDraftContractTests(ModuleDocumentsDatabase db)
        : base(db)
    {
    }

    [Fact]
    public async Task S5_3_S5_4_a_draft_keeps_its_supplier_currency_pack_unit_and_price_and_its_audit_and_event_say_so()
    {
        await Data.UnitAsync("BX", "100");

        ModuleDocument created = await Data.SucceedAsync((documents, context) => documents.CreateAsync(context, Type, "CREATE", Data.OfSupplier with { Currency = CurrencyCode.From("EUR") },
            [Data.Line(1, 3m, "BX", "12.345678") with { PriceUnitQty = 100m, DiscountPct = Percent.Parse("2.5") }, new(2, Data.Item, 7m, StockStatus.Available)], null, Ct));

        ModuleDocument stored = await Data.FindAsync(created.Id);
        Assert.Equal((Data.Role, "EUR", "PP-0001", 1L), (stored.PartyRoleId, stored.Currency.Value, stored.DocumentNumber, stored.Version));
        Assert.Equal(
            [
                (1, 3m, "BX", 300m, UnitPrice.Parse("12.345678"), 100m, Percent.Parse("2.5")),
                // Left out: the base unit, no price, for one unit, without a discount.
                (2, 7m, "H87", 7m, (UnitPrice?)null, 1m, Percent.Parse("0")),
            ],
            stored.Lines.Select(line => (line.LineNumber, line.Quantity, line.UnitCode.Value, line.QuantityBase, line.UnitPrice, line.PriceUnitQty ?? -1m, line.DiscountPct ?? Percent.Parse("-1"))));
        Assert.All(stored.Lines, line => Assert.Equal((null, null), (line.LineNetAmount, line.OpenQuantityBase)));
        // What CREATE answered is what is stored.
        Assert.Equal(created with { Lines = stored.Lines }, stored);
        Assert.Equal(created.Lines, stored.Lines);

        JsonObject audit = await Data.AuditAsync(stored.Id);
        Assert.Equal((Data.Role.ToString(), "EUR"), (After(audit, "partyRoleId"), After(audit, "currency")));
        JsonObject line = await Data.AuditAsync(stored.Lines[0].Id, "DocumentLine");
        Assert.Equal(("3", "BX", "300", "12.345678", "100", "2.5"), (After(line, "quantity"), After(line, "unitCode"), After(line, "quantityBase"), After(line, "unitPrice"), After(line, "priceUnitQty"), After(line, "discountPct")));
        JsonObject payload = await Data.EventAsync(stored.Id);
        Assert.Equal(Data.Role.ToString(), After(payload["changes"]!.AsObject(), "partyRoleId"));
        Assert.Equal("12.345678", After(payload["lines"]![0]!["changes"]!.AsObject(), "unitPrice"));
    }

    [Fact]
    public async Task S5_4_a_draft_without_a_currency_takes_the_company_s_and_an_unknown_one_is_a_400()
    {
        Assert.Equal("SEK", (await Data.DraftAsync(Data.Line())).Currency.Value);
        Assert.Equal("400 currency_unknown", await CreateRefusalAsync(Data.OfSupplier with { Currency = CurrencyCode.From("QQQ") }, Data.Line()));
    }

    [Fact]
    public async Task S5_4_a_document_of_a_type_with_a_supplier_names_a_supplier_role_of_its_company()
    {
        Guid second = await Data.SecondCompanyAsync();
        (_, Guid elsewhere) = await Data.SupplierAsync(second);

        Assert.Equal("400 party_role_required", await CreateRefusalAsync(PurchaseProbeData.Header, Data.Line()));
        Assert.Equal("400 party_role_unknown", await CreateRefusalAsync(PurchaseProbeData.Header with { PartyRoleId = Guid.NewGuid() }, Data.Line()));
        Assert.Equal("400 party_role_unknown", await CreateRefusalAsync(PurchaseProbeData.Header with { PartyRoleId = elsewhere }, Data.Line()));
        // A role of another type: no command makes a Customer role yet, so the row is changed under the command.
        await Host.ScalarAsync("UPDATE kernel.party_role SET role_type = 'Customer' WHERE id = @id", Ct, ("id", Data.Role));
        Assert.Equal("400 party_role_unknown", await CreateRefusalAsync(Data.OfSupplier, Data.Line()));
    }

    [Fact]
    public async Task S5_4_a_role_on_a_type_that_declares_none_and_another_currency_or_role_on_a_draft_are_defects_that_throw()
    {
        ModuleDocument draft = await Data.DraftAsync(Data.Line());
        (_, Guid other) = await Data.SupplierAsync();

        await Data.AssertDefectAsync("declares no party role", (documents, context) => documents.CreateAsync(context, "PROBE_POSTING", "CREATE", Data.OfSupplier, [Data.Line()], null, Ct));
        await Data.AssertDefectAsync("a draft keeps both", (documents, context) => documents.ReplaceDraftAsync(context, Type, draft.Id, 1, Data.OfSupplier with { Currency = CurrencyCode.From("EUR") }, [Data.Line()], null, Ct));
        await Data.AssertDefectAsync("a draft keeps both", (documents, context) => documents.ReplaceDraftAsync(context, Type, draft.Id, 1, PurchaseProbeData.Header with { PartyRoleId = other }, [Data.Line()], null, Ct));

        // Left out, both stay.
        ModuleDocument replaced = await Data.SucceedAsync((documents, context) => documents.ReplaceDraftAsync(context, Type, draft.Id, 1, PurchaseProbeData.Header, [Data.Line(quantity: 4m)], null, Ct));
        Assert.Equal((Data.Role, "SEK", 2L), (replaced.PartyRoleId, replaced.Currency.Value, replaced.Version));
    }

    [Theory]
    [InlineData("-0.01", "1", "0", "400 unit_price_negative")]
    [InlineData("1", "0", "0", "400 price_unit_qty_invalid")]
    [InlineData("1", "-1", "0", "400 price_unit_qty_invalid")]
    [InlineData("1", "0.0000001", "0", "400 value_out_of_range")]
    [InlineData("1", "100000000000000", "0", "400 value_out_of_range")]
    [InlineData("1", "1", "-0.1", "400 discount_out_of_range")]
    [InlineData("1", "1", "100.0001", "400 discount_out_of_range")]
    public async Task S5_3_R_MON_02_a_price_field_outside_its_bounds_is_a_400_on_create_and_on_replace(string price, string priceUnitQty, string discount, string refusal)
    {
        ModuleDocument draft = await Data.DraftAsync(Data.Line());
        ModuleDocumentLineInput line = Data.Line(price: price) with { PriceUnitQty = decimal.Parse(priceUnitQty, CultureInfo.InvariantCulture), DiscountPct = Percent.Parse(discount) };

        Assert.Equal(refusal, await CreateRefusalAsync(Data.OfSupplier, line));
        Assert.Equal(refusal, await Data.RefusalAsync((documents, context) => documents.ReplaceDraftAsync(context, Type, draft.Id, 1, Data.OfSupplier, [line], null, Ct)));
    }

    [Fact]
    public async Task S5_3_a_price_of_zero_and_a_discount_of_100_are_accepted()
    {
        ModuleDocument draft = await Data.DraftAsync(Data.Line(price: "0") with { DiscountPct = Percent.Parse("100") });

        Assert.Equal((UnitPrice.Parse("0"), Percent.Parse("100")), (draft.Lines[0].UnitPrice, draft.Lines[0].DiscountPct));
    }

    [Fact]
    public async Task R_DOC_01_S5_3_a_line_takes_the_item_s_base_unit_or_one_of_its_units_for_purchase_and_no_other()
    {
        await Data.UnitAsync("BX", "100", "Sales");
        await Data.UnitAsync("PK", "10", "Sales", "Purchase");

        Assert.Equal("422 R-DOC-01 line_unit_not_allowed", await CreateRefusalAsync(Data.OfSupplier, Data.Line(unit: "BX")));
        Assert.Equal("422 R-DOC-01 line_unit_not_allowed", await CreateRefusalAsync(Data.OfSupplier, Data.Line(unit: "CT")));
        // A type without a party role is in base units only, whatever units the item has.
        Assert.Equal("422 R-DOC-01 line_unit_not_allowed", await Data.RefusalAsync((documents, context) => documents.CreateAsync(context, "PROBE_POSTING", "CREATE", PurchaseProbeData.Header, [Data.Line(unit: "PK")], null, Ct)));
        ModuleDocument draft = await Data.DraftAsync(Data.Line(1, 2m, "PK"), Data.Line(2, 2m, "H87"));
        Assert.Equal([("PK", 20m), ("H87", 2m)], draft.Lines.Select(line => (line.UnitCode.Value, line.QuantityBase)));
    }

    /// <summary>The base unit H87 (piece) has no decimals, so a base quantity must come out whole; PCK is no unit of measure, so the entered quantity may have six.</summary>
    [Theory]
    [InlineData("0.5", "3", "422 R-INV-02 quantity_precision")]
    [InlineData("2.5", "1", "422 R-INV-02 quantity_precision")]
    [InlineData("1000000000", "100000", "400 value_out_of_range")]
    [InlineData("100", "1000000000000", "400 value_out_of_range")]
    public async Task R_INV_02_S5_3_a_pack_quantity_that_the_base_unit_cannot_hold_is_refused_and_never_rounded(string factor, string quantity, string refusal)
    {
        await Data.UnitAsync("PCK", factor);

        Assert.Equal(refusal, await CreateRefusalAsync(Data.OfSupplier, Data.Line(quantity: decimal.Parse(quantity, CultureInfo.InvariantCulture), unit: "PCK")));
    }

    /// <summary>KGM is a unit of measure with three decimals, which count for the entered quantity; the factor makes each base quantity whole, so only they refuse.</summary>
    [Fact]
    public async Task R_INV_02_S5_3_a_pack_code_that_is_a_unit_of_measure_takes_the_decimals_of_that_unit()
    {
        await Data.UnitAsync("KGM", "10000");

        Assert.Equal((1.234m, 12340m), (await Data.DraftAsync(Data.Line(quantity: 1.234m, unit: "KGM"))).Lines.Select(line => (line.Quantity, line.QuantityBase)).Single());
        Assert.Equal("422 R-INV-02 quantity_precision", await CreateRefusalAsync(Data.OfSupplier, Data.Line(quantity: 1.2345m, unit: "KGM")));
    }

    [Fact]
    public async Task R_INV_02_S5_3_a_fraction_of_a_factor_is_exact_in_the_base_unit()
    {
        await Data.UnitAsync("PCK", "2.5");

        Assert.Equal((4m, 10m), (await Data.DraftAsync(Data.Line(quantity: 4m, unit: "PCK"))).Lines.Select(line => (line.Quantity, line.QuantityBase)).Single());
    }

    /// <summary>Design note 5-1: the same entered quantity means another base quantity after ITEM_UNIT.UPDATE, and the draft's next UPDATE writes it.</summary>
    [Fact]
    public async Task R_UOM_01_S5_3_replacing_a_draft_after_the_factor_changed_writes_the_new_base_quantity()
    {
        Guid unit = await Data.UnitAsync("BX", "100");
        ModuleDocument draft = await Data.DraftAsync(Data.Line(unit: "BX"));
        CommandReply changed = await new LifecycleTestData(Host, Ct).UpdateItemUnitAsync(unit, 1, ModuleDocumentTestData.NewKey(), "200");
        Assert.True(changed.Status == 200, changed.Body);

        ModuleDocument replaced = await Data.SucceedAsync((documents, context) => documents.ReplaceDraftAsync(context, Type, draft.Id, 1, Data.OfSupplier, [Data.Line(unit: "BX")], null, Ct));

        Assert.Equal((3m, 600m, 2L), replaced.Lines.Select(line => (line.Quantity, line.QuantityBase, line.Version)).Single());
        Assert.Equal(("300", "600"), (Before(await Data.AuditAsync(draft.Lines[0].Id, "DocumentLine"), "quantityBase"), After(await Data.AuditAsync(draft.Lines[0].Id, "DocumentLine"), "quantityBase")));
    }

    private static string? After(JsonObject changes, string field) => changes[field]?["after"]?.GetValue<string>();

    private static string? Before(JsonObject changes, string field) => changes[field]?["before"]?.GetValue<string>();

    private Task<string> CreateRefusalAsync(ModuleDocumentHeader header, params ModuleDocumentLineInput[] lines) =>
        Data.RefusalAsync((documents, context) => documents.CreateAsync(context, Type, "CREATE", header, lines, null, Ct));
}
