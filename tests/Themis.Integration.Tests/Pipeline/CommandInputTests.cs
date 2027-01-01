using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Identity;
using Themis.Kernel.Pipeline.Dispatch;
using Themis.Kernel.Primitives;

namespace Themis.Integration.Tests.Pipeline;

/// <summary>
/// The shape of every command's input, walked over the mapped command routes (retest fix release R1; D-77, R-API-05): a
/// required member that is absent or null is a 400 naming it and never a default (RT-01, RT-06), an enum member takes a
/// defined name only (RT-02), and a date lies from 1900-01-01 to 2999-12-31 (RT-01). <see cref="Samples"/> lists the
/// required and the optional members of every command one by one, and the first test holds that list to the command types, so
/// a new command or member fails until someone decides which it is.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class CommandInputTests : IAsyncLifetime
{
    private const string Id = "00000000-0000-7000-8000-0000000fffff";
    private const string Lines = "lines";

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;
    private int _sequence;

    public CommandInputTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>One command: a body with every member in a valid shape, its required members with the code an absent one answers, and its optional members.</summary>
    private sealed record Sample(string Body, IReadOnlyDictionary<string, string> Required, string[] Optional, Sample? Line = null);

    private static readonly string AdjustmentLines = $$"""[{"lineNumber": 1, "itemId": "{{Id}}", "quantity": "10", "warehouseId": "{{Id}}", "stockStatus": "Available", "enteredUnitCost": "2.50", "lotId": "{{Id}}"}]""";
    private static readonly string ChangeLines = $$"""[{"lineNumber": 1, "itemId": "{{Id}}", "quantity": "10", "warehouseId": "{{Id}}", "stockStatus": "Available", "toStockStatus": "Blocked", "lotId": "{{Id}}"}]""";
    private static readonly string JournalLines = $$"""[{"lineNumber": 1, "accountId": "{{Id}}", "amount": "10", "description": "Line"}]""";

    private static readonly Sample AdjustmentLine = Of(string.Empty, "lineNumber:line_number_required itemId:line_item_required quantity:line_quantity_required stockStatus:stock_status_required", "warehouseId enteredUnitCost lotId");
    private static readonly Sample ChangeLine = Of(string.Empty, "lineNumber:line_number_required itemId:line_item_required quantity:line_quantity_required stockStatus:stock_status_required toStockStatus:to_stock_status_required", "warehouseId lotId");
    private static readonly Sample JournalLine = Of(string.Empty, "lineNumber:line_number_required accountId:account_required amount:line_amount_required", "description");

    private static readonly Sample Nothing = Of("{}", string.Empty, string.Empty);
    private static readonly Sample Reason = Of("""{"reason": "Test"}""", "reason:reason_required", string.Empty);

    /// <summary>REVERSE: the state machine row names R-LED-04 posting_date_required for an absent date, a 422 of the handler, so the shape check leaves it out (the reversal tests prove it).</summary>
    private static readonly Sample Reversal = Of("""{"postingDate": "2026-06-15", "reason": "Test"}""", "reason:reason_required", "postingDate");

    private static readonly Dictionary<string, Sample> Samples = new(StringComparer.Ordinal)
    {
        ["CHART_OF_ACCOUNTS.CREATE"] = Of("""{"code": "X", "name": "X", "template": "BAS"}""", "code:code_required name:name_required", "template"),
        ["CHART_OF_ACCOUNTS.UPDATE"] = Of("""{"name": "X", "template": "BAS", "code": "X"}""", "name:name_required", "template code"),
        // The rounding mode of a new company has a documented default, a setting; the update restates it.
        ["COMPANY.CREATE"] = Of($$"""{"code": "X", "legalName": "{{TestPersonalData.Name("Input")}}", "organisationNumber": "{{TestPersonalData.OrganisationNumber("556000-0009")}}", "countryCode": "SE", "baseCurrency": "SEK", "timeZone": "Europe/Stockholm", "fiscalYearStartMonth": 1, "chartOfAccountsId": "{{Id}}", "taxRoundingLevel": "Line", "vatNumber": null, "roundingMode": "HalfAwayFromZero", "partyId": null, "partyVersion": null, "overrideDuplicate": false, "overrideReason": null}""",
            "code:code_required legalName:legal_name_required organisationNumber:organisation_number_required countryCode:country_code_required baseCurrency:base_currency_required timeZone:time_zone_required fiscalYearStartMonth:fiscal_year_start_month_required chartOfAccountsId:chart_of_accounts_required taxRoundingLevel:tax_rounding_level_required",
            "vatNumber roundingMode partyId partyVersion overrideDuplicate overrideReason"),
        ["COMPANY.UPDATE"] = Of($$"""{"legalName": "{{TestPersonalData.Name("Input")}}", "organisationNumber": "{{TestPersonalData.OrganisationNumber("556000-0009")}}", "countryCode": "SE", "baseCurrency": "SEK", "timeZone": "Europe/Stockholm", "fiscalYearStartMonth": 1, "chartOfAccountsId": "{{Id}}", "roundingMode": "HalfAwayFromZero", "taxRoundingLevel": "Line", "vatNumber": null, "code": null, "overrideDuplicate": false, "overrideReason": null}""",
            "legalName:legal_name_required organisationNumber:organisation_number_required countryCode:country_code_required baseCurrency:base_currency_required timeZone:time_zone_required fiscalYearStartMonth:fiscal_year_start_month_required chartOfAccountsId:chart_of_accounts_required roundingMode:rounding_mode_required taxRoundingLevel:tax_rounding_level_required",
            "vatNumber code overrideDuplicate overrideReason"),
        ["COMPANY.DEACTIVATE"] = Nothing,
        ["COMPANY.REACTIVATE"] = Nothing,
        ["SITE.CREATE"] = Of($$"""{"companyId": "{{Id}}", "code": "X", "name": "X", "timeZone": "Europe/Stockholm", "addressId": null}""", "companyId:company_required code:code_required name:name_required", "timeZone addressId"),
        ["SITE.UPDATE"] = Of("""{"name": "X", "timeZone": "Europe/Stockholm", "code": "X", "addressId": null}""", "name:name_required", "timeZone code addressId"),
        ["WAREHOUSE.CREATE"] = Of($$"""{"companyId": "{{Id}}", "siteId": "{{Id}}", "code": "X", "name": "X", "isDefault": false}""", "companyId:company_required siteId:site_required code:code_required name:name_required isDefault:is_default_required", string.Empty),
        ["WAREHOUSE.UPDATE"] = Of("""{"name": "X", "isDefault": false, "code": "X"}""", "name:name_required isDefault:is_default_required", "code"),
        ["WAREHOUSE.BLOCK"] = Reason,
        ["WAREHOUSE.UNBLOCK"] = Nothing,
        ["WAREHOUSE.DEACTIVATE"] = Nothing,
        ["WAREHOUSE.REACTIVATE"] = Nothing,
        ["ACCOUNT.CREATE"] = Of($$"""{"chartId": "{{Id}}", "accountNumber": "7999", "name": "X", "accountType": "Expense", "isControl": false}""", "chartId:chart_required accountNumber:account_number_required name:name_required accountType:account_type_required isControl:is_control_required", string.Empty),
        ["ACCOUNT.UPDATE"] = Of($$"""{"name": "X", "accountType": "Expense", "isControl": false, "accountNumber": "7999", "chartId": "{{Id}}"}""", "name:name_required accountType:account_type_required isControl:is_control_required", "accountNumber chartId"),
        ["ACCOUNT.BLOCK"] = Reason,
        ["ACCOUNT.UNBLOCK"] = Nothing,
        ["ACCOUNT.DEACTIVATE"] = Nothing,
        ["ACCOUNT.REACTIVATE"] = Nothing,
        ["PARTY.CREATE"] = Of($$"""{"partyType": "Organisation", "name": "{{TestPersonalData.Name("Input")}}", "countryCode": "SE", "organisationNumber": null, "vatNumber": null, "language": "sv", "isSoleTrader": false, "overrideDuplicate": false, "overrideReason": null}""",
            "partyType:party_type_required name:name_required countryCode:country_code_required isSoleTrader:is_sole_trader_required", "organisationNumber vatNumber language overrideDuplicate overrideReason"),
        ["PARTY.UPDATE"] = Of($$"""{"name": "{{TestPersonalData.Name("Input")}}", "countryCode": "SE", "isSoleTrader": false, "organisationNumber": null, "vatNumber": null, "language": "sv", "overrideDuplicate": false, "overrideReason": null}""",
            "name:name_required countryCode:country_code_required isSoleTrader:is_sole_trader_required", "organisationNumber vatNumber language overrideDuplicate overrideReason"),
        ["PARTY.BLOCK"] = Reason,
        ["PARTY.UNBLOCK"] = Nothing,
        ["PARTY.DEACTIVATE"] = Nothing,
        ["PARTY.REACTIVATE"] = Nothing,
        ["PARTY.ANONYMISE"] = Nothing,
        ["ADDRESS.CREATE"] = Of($$"""{"partyId": "{{Id}}", "purposes": ["Legal"], "line1": "{{TestPersonalData.Name("Input")}}", "postalCode": "11122", "city": "X", "countryCode": "SE", "validFrom": "2026-01-01", "validTo": "2027-01-01", "attention": null, "line2": null, "region": null, "overrideDuplicate": false, "overrideReason": null}""",
            "partyId:party_required purposes:purposes_required line1:line1_required postalCode:postal_code_required city:city_required countryCode:country_code_required validFrom:valid_from_required", "validTo attention line2 region overrideDuplicate overrideReason"),
        ["ADDRESS.UPDATE"] = Of($$"""{"purposes": ["Legal"], "line1": "{{TestPersonalData.Name("Input")}}", "postalCode": "11122", "city": "X", "countryCode": "SE", "validFrom": "2026-01-01", "validTo": "2027-01-01", "attention": null, "line2": null, "region": null, "overrideDuplicate": false, "overrideReason": null, "partyId": null}""",
            "purposes:purposes_required line1:line1_required postalCode:postal_code_required city:city_required countryCode:country_code_required validFrom:valid_from_required", "validTo attention line2 region overrideDuplicate overrideReason partyId"),
        ["ADDRESS.ANONYMISE"] = Nothing,
        ["CONTACT.CREATE"] = Of($$"""{"partyId": "{{Id}}", "name": "{{TestPersonalData.Name("Input")}}", "email": null, "phone": null, "jobTitle": null, "purposes": []}""", "partyId:party_required name:name_required", "email phone jobTitle purposes"),
        ["CONTACT.UPDATE"] = Of($$"""{"name": "{{TestPersonalData.Name("Input")}}", "email": null, "phone": null, "jobTitle": null, "purposes": [], "partyId": null}""", "name:name_required", "email phone jobTitle purposes partyId"),
        ["CONTACT.DEACTIVATE"] = Nothing,
        ["CONTACT.REACTIVATE"] = Nothing,
        ["CONTACT.ANONYMISE"] = Nothing,
        ["PARTY_ROLE.CREATE"] = Of($$"""{"companyId": "{{Id}}", "partyId": "{{Id}}", "roleType": "Supplier", "currency": "EUR", "paymentTermsId": "{{Id}}", "partyPostingGroup": "EU", "vatStatus": "Registered", "validFrom": "2026-01-01", "validTo": "2027-01-01", "incoterm": "DAP", "incotermPlace": "X", "defaultBillToAddressId": "{{Id}}", "defaultShipToAddressId": "{{Id}}", "completeDeliveryOnly": false, "overDeliveryTolerancePct": "5"}""",
            "companyId:company_required partyId:party_required roleType:role_type_required currency:currency_required paymentTermsId:payment_terms_required partyPostingGroup:party_posting_group_required vatStatus:vat_status_required validFrom:valid_from_required", "validTo incoterm incotermPlace defaultBillToAddressId defaultShipToAddressId completeDeliveryOnly overDeliveryTolerancePct"),
        ["PARTY_ROLE.UPDATE"] = Of($$"""{"currency": "EUR", "paymentTermsId": "{{Id}}", "partyPostingGroup": "EU", "vatStatus": "Registered", "validFrom": "2026-01-01", "validTo": "2027-01-01", "incoterm": "DAP", "incotermPlace": "X", "defaultBillToAddressId": "{{Id}}", "defaultShipToAddressId": "{{Id}}", "completeDeliveryOnly": false, "overDeliveryTolerancePct": "5", "partyId": null, "companyId": null, "roleType": null}""",
            "currency:currency_required paymentTermsId:payment_terms_required partyPostingGroup:party_posting_group_required vatStatus:vat_status_required validFrom:valid_from_required", "validTo incoterm incotermPlace defaultBillToAddressId defaultShipToAddressId completeDeliveryOnly overDeliveryTolerancePct partyId companyId roleType"),
        ["PARTY_ROLE.BLOCK"] = Reason,
        ["PARTY_ROLE.UNBLOCK"] = Nothing,
        ["PARTY_ROLE.DEACTIVATE"] = Nothing,
        ["PARTY_ROLE.REACTIVATE"] = Nothing,
        ["ITEM.CREATE"] = Of($$"""{"companyId": "{{Id}}", "itemNumber": "X", "description": "X", "itemType": "Stocked", "baseUnit": "H87", "lotTracking": "None", "itemPostingGroup": "G", "taxClass": "Standard", "costingMethod": "MovingAverage", "salesAllowed": true, "purchaseAllowed": true, "defaultWarehouseId": "{{Id}}", "netWeightKg": "1", "salesMultiple": "1", "minOrderQty": "1", "defaultPurchaseUnit": "BOX", "reorderPoint": "1", "reorderQuantity": "1", "safetyStock": "1", "leadTimeDays": 1, "preferredSupplierRoleId": "{{Id}}"}""",
            "companyId:company_required itemNumber:item_number_required description:description_required itemType:item_type_required baseUnit:base_unit_required lotTracking:lot_tracking_required itemPostingGroup:item_posting_group_required taxClass:tax_class_required costingMethod:costing_method_required salesAllowed:sales_allowed_required purchaseAllowed:purchase_allowed_required",
            "defaultWarehouseId netWeightKg salesMultiple minOrderQty defaultPurchaseUnit reorderPoint reorderQuantity safetyStock leadTimeDays preferredSupplierRoleId"),
        ["ITEM.UPDATE"] = Of("""{"description": "X", "itemType": "Stocked", "baseUnit": "H87", "lotTracking": "None", "netWeightKg": "1", "salesMultiple": "1", "minOrderQty": "1", "itemNumber": "X"}""",
            "description:description_required itemType:item_type_required baseUnit:base_unit_required lotTracking:lot_tracking_required", "netWeightKg salesMultiple minOrderQty itemNumber"),
        ["ITEM_COMPANY.CREATE"] = Of($$"""{"companyId": "{{Id}}", "itemId": "{{Id}}", "itemPostingGroup": "G", "taxClass": "Standard", "costingMethod": "MovingAverage", "salesAllowed": true, "purchaseAllowed": true, "defaultWarehouseId": "{{Id}}", "defaultSalesUnit": "H87", "defaultPurchaseUnit": "H87", "reorderPoint": "1", "reorderQuantity": "1", "safetyStock": "1", "leadTimeDays": 1, "preferredSupplierRoleId": "{{Id}}"}""",
            "companyId:company_required itemId:item_required itemPostingGroup:item_posting_group_required taxClass:tax_class_required costingMethod:costing_method_required salesAllowed:sales_allowed_required purchaseAllowed:purchase_allowed_required",
            "defaultWarehouseId defaultSalesUnit defaultPurchaseUnit reorderPoint reorderQuantity safetyStock leadTimeDays preferredSupplierRoleId"),
        ["ITEM_COMPANY.UPDATE"] = Of($$"""{"itemPostingGroup": "G", "taxClass": "Standard", "salesAllowed": true, "purchaseAllowed": true, "defaultWarehouseId": "{{Id}}", "defaultSalesUnit": "H87", "defaultPurchaseUnit": "H87", "reorderPoint": "1", "reorderQuantity": "1", "safetyStock": "1", "leadTimeDays": 1, "preferredSupplierRoleId": "{{Id}}"}""",
            "itemPostingGroup:item_posting_group_required taxClass:tax_class_required salesAllowed:sales_allowed_required purchaseAllowed:purchase_allowed_required", "defaultWarehouseId defaultSalesUnit defaultPurchaseUnit reorderPoint reorderQuantity safetyStock leadTimeDays preferredSupplierRoleId"),
        ["ITEM_COMPANY.BLOCK"] = Reason,
        ["ITEM_COMPANY.UNBLOCK"] = Nothing,
        ["ITEM_COMPANY.DEACTIVATE"] = Nothing,
        ["ITEM_COMPANY.REACTIVATE"] = Nothing,
        ["ITEM_POSTING_GROUP.CREATE"] = Of("""{"code": "X", "name": "X"}""", "code:code_required name:name_required", string.Empty),
        ["ITEM_POSTING_GROUP.UPDATE"] = Of("""{"name": "X", "code": null}""", "name:name_required", "code"),
        ["POSTING_PROFILE_RULE.CREATE"] = Of($$"""{"companyId": "{{Id}}", "accountRole": "INVENTORY_ADJUSTMENT", "accountId": "{{Id}}", "validFrom": "2027-01-01", "validTo": "2027-12-31", "itemPostingGroup": null, "partyPostingGroup": null, "shipToScope": null, "taxCodeId": null, "reasonCode": "Scrap"}""",
            "companyId:company_required accountRole:account_role_required accountId:account_required validFrom:valid_from_required", "validTo itemPostingGroup partyPostingGroup shipToScope taxCodeId reasonCode"),
        ["POSTING_PROFILE_RULE.UPDATE"] = Of($$"""{"accountId": "{{Id}}", "effectiveFrom": "2027-01-01", "accountRole": null, "itemPostingGroup": null, "partyPostingGroup": null, "shipToScope": null, "taxCodeId": null, "reasonCode": null, "validFrom": null, "validTo": null}""",
            "accountId:account_required effectiveFrom:effective_from_required", "accountRole itemPostingGroup partyPostingGroup shipToScope taxCodeId reasonCode validFrom validTo"),
        ["POSTING_PROFILE_RULE.END"] = Of("""{"validTo": "2027-01-01", "accountRole": null, "itemPostingGroup": null, "partyPostingGroup": null, "shipToScope": null, "taxCodeId": null, "reasonCode": null, "validFrom": null}""",
            "validTo:valid_to_required", "accountRole itemPostingGroup partyPostingGroup shipToScope taxCodeId reasonCode validFrom"),
        // A series without a prefix is allowed (P6-15), so the prefix is optional (RR-146).
        ["NUMBER_SERIES.CREATE"] = Of($$"""{"companyId": "{{Id}}", "documentType": "INVENTORY_ADJUSTMENT", "prefix": "X-", "padding": 6, "startNumber": 1, "seriesScope": "Continuous", "fiscalYearId": null, "prefixTemplate": null}""",
            "companyId:company_required documentType:document_type_required padding:padding_required startNumber:start_number_required seriesScope:series_scope_required", "prefix fiscalYearId prefixTemplate"),
        ["NUMBER_SERIES.UPDATE"] = Of("""{"prefix": "X-", "padding": 6, "prefixTemplate": null, "documentType": null, "seriesScope": null, "gapless": null, "nextNumber": null}""", "padding:padding_required", "prefix prefixTemplate documentType seriesScope gapless nextNumber"),
        ["INSTALLATION_NUMBER_SERIES.UPDATE"] = Of("""{"prefix": "X-", "padding": 6, "prefixTemplate": null, "documentType": null, "seriesScope": null, "gapless": null, "nextNumber": null}""", "padding:padding_required", "prefix prefixTemplate documentType seriesScope gapless nextNumber"),
        // The start and the length belong to a company's first year only, the series format to one that has none yet: the handler decides (P6-1).
        ["FISCAL_YEAR.CREATE"] = Of($$"""{"companyId": "{{Id}}", "code": "2027", "startDate": "2027-01-01", "months": 12, "journalEntryPrefixTemplate": "JE{fiscal_year}-", "journalEntryPadding": 6}""", "companyId:company_required code:code_required", "startDate months journalEntryPrefixTemplate journalEntryPadding"),
        ["FISCAL_PERIOD.SOFT_CLOSE"] = Nothing,
        ["FISCAL_PERIOD.REOPEN"] = Reason,
        ["FISCAL_PERIOD.CLOSE"] = Nothing,
        ["INVENTORY_ADJUSTMENT.CREATE"] = Of($$"""{"companyId": "{{Id}}", "documentDate": "2026-06-15", "reasonCode": "CountDifference", "warehouseId": "{{Id}}", "externalReference": "X", "postingDate": "2026-06-15", "lines": {{AdjustmentLines}}}""", "companyId:company_required documentDate:document_date_required", "reasonCode warehouseId externalReference postingDate lines", AdjustmentLine),
        ["INVENTORY_ADJUSTMENT.UPDATE"] = Of($$"""{"documentDate": "2026-06-15", "reasonCode": "CountDifference", "warehouseId": "{{Id}}", "externalReference": "X", "postingDate": "2026-06-15", "lines": {{AdjustmentLines}}}""", "documentDate:document_date_required", "reasonCode warehouseId externalReference postingDate lines", AdjustmentLine),
        ["INVENTORY_ADJUSTMENT.DISCARD"] = Nothing,
        ["INVENTORY_ADJUSTMENT.POST"] = Nothing,
        ["INVENTORY_ADJUSTMENT.REVERSE"] = Reversal,
        ["STOCK_STATUS_CHANGE.CREATE"] = Of($$"""{"companyId": "{{Id}}", "documentDate": "2026-06-15", "reasonCode": "QualityHold", "warehouseId": "{{Id}}", "externalReference": "X", "postingDate": "2026-06-15", "lines": {{ChangeLines}}}""", "companyId:company_required documentDate:document_date_required", "reasonCode warehouseId externalReference postingDate lines", ChangeLine),
        ["STOCK_STATUS_CHANGE.UPDATE"] = Of($$"""{"documentDate": "2026-06-15", "reasonCode": "QualityHold", "warehouseId": "{{Id}}", "externalReference": "X", "postingDate": "2026-06-15", "lines": {{ChangeLines}}}""", "documentDate:document_date_required", "reasonCode warehouseId externalReference postingDate lines", ChangeLine),
        ["STOCK_STATUS_CHANGE.DISCARD"] = Nothing,
        ["STOCK_STATUS_CHANGE.POST"] = Nothing,
        ["STOCK_STATUS_CHANGE.REVERSE"] = Reversal,
        ["MANUAL_JOURNAL.CREATE"] = Of($$"""{"companyId": "{{Id}}", "documentDate": "2026-06-15", "description": "X", "externalReference": "X", "postingDate": "2026-06-15", "lines": {{JournalLines}}}""", "companyId:company_required documentDate:document_date_required description:description_required", "externalReference postingDate lines", JournalLine),
        ["MANUAL_JOURNAL.UPDATE"] = Of($$"""{"documentDate": "2026-06-15", "description": "X", "externalReference": "X", "postingDate": "2026-06-15", "lines": {{JournalLines}}}""", "documentDate:document_date_required description:description_required", "externalReference postingDate lines", JournalLine),
        ["MANUAL_JOURNAL.DISCARD"] = Nothing,
        ["MANUAL_JOURNAL.POST"] = Nothing,
        ["MANUAL_JOURNAL.REVERSE"] = Reversal,
        ["PAYMENT_TERMS.CREATE"] = Of("""{"code": "X", "name": "X", "netDays": 30, "basis": "DocumentDate"}""", "code:code_required name:name_required netDays:net_days_required basis:basis_required", string.Empty),
        ["PAYMENT_TERMS.UPDATE"] = Of("""{"name": "X", "netDays": 30, "basis": "DocumentDate", "code": null}""", "name:name_required netDays:net_days_required basis:basis_required", "code"),
        ["EXCHANGE_RATE.CREATE"] = Of("""{"fromCurrency": "EUR", "toCurrency": "SEK", "rateDate": "2026-06-15", "rate": "11.25", "rateType": "Daily", "source": "X"}""",
            "fromCurrency:from_currency_required toCurrency:to_currency_required rateDate:rate_date_required rate:rate_required rateType:rate_type_required", "source"),
        ["EXCHANGE_RATE.UPDATE"] = Of("""{"rate": "11.25", "source": "X", "fromCurrency": null, "toCurrency": null, "rateDate": null, "rateType": null}""", "rate:rate_required", "source fromCurrency toCurrency rateDate rateType"),
        ["ITEM_UNIT.CREATE"] = Of($$"""{"itemId": "{{Id}}", "unitCode": "BOX", "factorToBase": "100", "purposes": ["Sales", "Purchase"]}""", "itemId:item_required unitCode:unit_code_required factorToBase:factor_to_base_required purposes:purposes_required", string.Empty),
        ["ITEM_UNIT.UPDATE"] = Of("""{"factorToBase": "100", "purposes": ["Purchase"], "itemId": null, "unitCode": null}""", "factorToBase:factor_to_base_required purposes:purposes_required", "itemId unitCode"),
        ["ATTACHMENT.CREATE"] = Of($$"""{"ownerType": "Lot", "fileName": "{{TestPersonalData.Name("Input")}}.pdf", "mediaType": "application/pdf", "classification": "Internal", "content": "JVBERi0xLjcK", "sha256": null}""",
            "ownerType:owner_type_required fileName:file_name_required mediaType:media_type_required classification:classification_required content:content_required", "sha256"),
        ["LOT.CREATE"] = Of($$"""{"itemId": "{{Id}}", "lotNumber": "L1", "heatNumber": "H1", "supplierLotNumber": "S1", "manufacturedOn": "2026-01-01", "expiresOn": "2027-01-01", "certificateAttachmentId": null}""", "itemId:item_required lotNumber:lot_number_required", "heatNumber supplierLotNumber manufacturedOn expiresOn certificateAttachmentId"),
        ["LOT.UPDATE"] = Of("""{"heatNumber": "H1", "supplierLotNumber": "S1", "manufacturedOn": "2026-01-01", "expiresOn": "2027-01-01", "certificateAttachmentId": null}""", string.Empty, "heatNumber supplierLotNumber manufacturedOn expiresOn certificateAttachmentId"),
        ["LOT.BLOCK_LOT"] = Reason,
        ["LOT.RELEASE_LOT"] = Reason,
        // Milestone 2 step 13 (P13-5 to P13-7, D-78): the operator commands have no route and are proved with the operator tool.
        ["USER.CREATE"] = Of($$"""{"externalSubject": "input", "displayName": "{{TestPersonalData.Name("Input")}}", "isServiceAccount": false, "email": "input-{{TestPersonalData.Sentinel}}@example.test"}""",
            "externalSubject:external_subject_required displayName:display_name_required isServiceAccount:is_service_account_required", "email"),
        ["USER.UPDATE"] = Of($$"""{"displayName": "{{TestPersonalData.Name("Input")}}", "email": "input-{{TestPersonalData.Sentinel}}@example.test"}""", "displayName:display_name_required", "email"),
        ["USER.DISABLE"] = Reason,
        ["USER.ENABLE"] = Reason,
        ["USER.ANONYMISE"] = Reason,
        ["ROLE.CREATE"] = Of("""{"code": "X", "name": "X"}""", "code:code_required name:name_required", string.Empty),
        ["ROLE.UPDATE"] = Of("""{"name": "X"}""", "name:name_required", string.Empty),
        ["ROLE.SET_PERMISSIONS"] = Of("""{"permissions": ["ITEM.READ"]}""", "permissions:permissions_required", string.Empty),
        ["ROLE_ASSIGNMENT.ASSIGN"] = Of($$"""{"userId": "{{Id}}", "roleId": "{{Id}}", "companyId": "{{Id}}", "validFrom": "2027-01-01", "validTo": "2028-01-01", "siteId": "{{Id}}"}""",
            "userId:user_required roleId:role_required companyId:company_required validFrom:valid_from_required", "validTo siteId"),
        ["ROLE_ASSIGNMENT.END"] = Of("""{"validTo": "2027-01-01"}""", "validTo:valid_to_required", string.Empty),
        // Release 13-2 (P13-9, P13-11): an absent code of a conflict pair is no permission of the catalogue, so it has the code of an unknown one.
        ["SOD_CONFLICT.CREATE"] = Of("""{"permissionA": "AUDIT.READ_PERSONAL_DATA", "permissionB": "ITEM.READ"}""", "permissionA:permission_unknown permissionB:permission_unknown", string.Empty),
        ["MASTER_DATA_DOMAIN.SET_OWNER"] = Of($$"""{"roleId": "{{Id}}"}""", "roleId:role_required", string.Empty),
        // The target ids follow the level: RT_06_..._setting_target below.
        ["SETTING.SET"] = Of($$"""{"key": "document.max_lines", "level": "Company", "value": "50", "companyId": "{{Id}}", "siteId": null, "warehouseId": null, "validFrom": null}""", "key:key_required level:level_required value:setting_value_required companyId:company_required", "siteId warehouseId validFrom"),
        ["SETTING.CLEAR"] = Of($$"""{"key": "document.max_lines", "level": "Company", "companyId": "{{Id}}", "siteId": null, "warehouseId": null, "validFrom": null}""", "key:key_required level:level_required companyId:company_required", "siteId warehouseId validFrom"),
    };

    public async ValueTask InitializeAsync()
    {
        await _db.TruncateAsync(Ct);
        _host = await PipelineTestHost.StartAsync(_db);
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public void R_API_05_D_77_every_member_of_every_mapped_command_is_listed_as_required_or_optional()
    {
        List<string> problems = [];
        foreach (Command command in Commands())
        {
            Sample sample = command.Sample;
            Compare(command.Name, Members(command.Type), sample);
            if (sample.Line is { } line)
            {
                Compare(command.Name + " line", Members(LineType(command.Type)), line);
            }

            void Compare(string name, IEnumerable<PropertyInfo> members, Sample listed)
            {
                string[] actual = [.. members.Select(Json).Order(StringComparer.Ordinal)];
                string[] expected = [.. listed.Required.Keys.Concat(listed.Optional).Order(StringComparer.Ordinal)];
                if (!actual.SequenceEqual(expected))
                {
                    problems.Add($"{name}: the command has [{string.Join(", ", actual)}], the list [{string.Join(", ", expected)}].");
                }
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
        Assert.Equal(Samples.Keys.Order(StringComparer.Ordinal), Commands().Select(command => command.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task RT_01_RT_06_R_API_05_D_77_an_absent_or_null_required_member_of_any_command_is_400_with_its_required_code_and_field_and_never_a_default()
    {
        List<string> problems = [];
        foreach (Command command in Commands())
        {
            foreach ((string member, string code) in command.Sample.Required)
            {
                await CheckAsync(command, member, code, body => body);
            }

            foreach ((string member, string code) in command.Sample.Line?.Required ?? new Dictionary<string, string>())
            {
                await CheckAsync(command, member, code, FirstLine);
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
        // Invalid input is refused before the transaction and never stored under the key (RR-51).
        Assert.Equal(0L, await _host.CountAsync("kernel.idempotency_record", Ct));

        async Task CheckAsync(Command command, string member, string code, Func<JsonObject, JsonObject> holder)
        {
            CommandReply absent = await SendAsync(command, body => holder(body).Remove(member));
            string? field = absent.Json?["errors"]?[0]?["details"]?["field"]?.GetValue<string>();
            if ((absent.Status, absent.Code, absent.RuleId, field) != (400, code, null, member))
            {
                problems.Add($"{command.Name} without {member}: {absent.Status} {absent.Code} {absent.RuleId} field {field}, expected 400 {code}.");
            }

            // A member of a type that has no null of its own is refused at binding, any other as if it were absent.
            CommandReply empty = await SendAsync(command, body => holder(body)[member] = null);
            if (empty.Status != 400 || (empty.Code != code && empty.Code != "request_body_invalid"))
            {
                problems.Add($"{command.Name} with {member} null: {empty.Status} {empty.Code}, expected 400.");
            }
        }
    }

    [Fact]
    public async Task R_API_05_D_77_a_command_with_its_required_members_only_is_never_refused_for_an_absent_member()
    {
        List<string> problems = [];
        foreach (Command command in Commands())
        {
            CommandReply reply = await SendAsync(command, body =>
            {
                foreach (string member in command.Sample.Optional.Where(member => member != Lines))
                {
                    body.Remove(member);
                }

                if (command.Sample.Line is { } line)
                {
                    foreach (string member in line.Optional)
                    {
                        FirstLine(body).Remove(member);
                    }
                }
            });
            // The answers past the shape check differ, since the sample ids name no record; none of them is for an absent member.
            if (reply.Status >= 500 || reply.Code?.EndsWith("_required", StringComparison.Ordinal) == true)
            {
                problems.Add($"{command.Name}: {reply.Status} {reply.Code}.");
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Theory]
    [InlineData("Site", "site_required", "siteId")]
    [InlineData("Warehouse", "warehouse_required", "warehouseId")]
    public async Task RT_06_R_API_05_D_77_a_setting_target_without_the_id_its_level_needs_is_400_and_names_it(string level, string code, string field)
    {
        CommandReply set = await _host.PostAsync("/v1/kernel/settings/set", new { key = "document.max_lines", level, companyId = Id, value = "50" }, Key(), ifMatch: "\"0\"", cancellationToken: Ct);
        CommandReply clear = await _host.PostAsync("/v1/kernel/settings/clear", new { key = "document.max_lines", level, companyId = Id }, Key(), ifMatch: "\"1\"", cancellationToken: Ct);

        Assert.All([set, clear], reply => Assert.Equal((400, code, field), (reply.Status, reply.Code, reply.Json!["errors"]![0]!["details"]!["field"]!.GetValue<string>())));
    }

    /// <summary>
    /// Texts that are not exactly one defined name of the enum: numbers, no name, and what a string converter may still read, which
    /// is every pair of names joined by a comma (the sum of their values: another value or none), spaces, a trailing comma and
    /// another letter case.
    /// </summary>
    internal static IEnumerable<string> TextsThatAreNoName(Type enumType)
    {
        string[] names = Enum.GetNames(enumType);
        string first = names[0];
        return names.SelectMany(name => names.Select(other => $"{name},{other}"))
            .Concat(["0", "9", "NoSuchValue", string.Empty, $"{first}, {names[^1]}", $"{first},", $",{first}", $" {first}", $"{first} ", first.ToLowerInvariant(), first.ToUpperInvariant()]);
    }

    /// <summary>H1-3 (R-API-03, D-80): the refusal names the field, in the text and in details.field, and the allowed values, and is the same text whatever the type is called. Null when it does.</summary>
    internal static string? NamesFieldAndValues(CommandReply reply, string field, Type memberType)
    {
        string expected = $"'{field}' is one of {string.Join(", ", Enum.GetNames(Nullable.GetUnderlyingType(memberType) ?? memberType))}, sent as that name (D-77).";
        JsonNode? error = reply.Json?["errors"]?.AsArray().Single();
        (string? Detail, string? Message, string? Field) actual = (reply.Json?["detail"]?.GetValue<string>(), error?["message"]?.GetValue<string>(), error?["details"]?["field"]?.GetValue<string>());
        return actual == (expected, expected, field) ? null : $"{actual}, expected {expected}";
    }

    [Fact]
    public async Task RT_02_R_API_03_D_77_every_enum_member_of_every_command_takes_a_defined_name_only_and_a_number_or_another_text_is_400()
    {
        List<string> problems = [];
        int members = 0;
        foreach (Command command in Commands())
        {
            IEnumerable<(PropertyInfo Member, bool InLine)> all = Members(command.Type).Select(member => (member, false));
            if (command.Sample.Line is not null)
            {
                all = all.Concat(Members(LineType(command.Type)).Select(member => (member, true)));
            }

            foreach ((PropertyInfo member, bool inLine) in all.Where(entry => (Nullable.GetUnderlyingType(entry.Member.PropertyType) ?? entry.Member.PropertyType).IsEnum))
            {
                members++;
                // 0 is a defined value and still refused: a name says what is meant, a number does not.
                IEnumerable<JsonNode> texts = TextsThatAreNoName(Nullable.GetUnderlyingType(member.PropertyType) ?? member.PropertyType).Select(text => (JsonNode)text);
                foreach (JsonNode value in new JsonNode[] { 0, 9 }.Concat(texts))
                {
                    CommandReply reply = await SendAsync(command, body => (inLine ? FirstLine(body) : body)[Json(member)] = value.DeepClone());
                    if ((reply.Status, reply.Code) != (400, "request_body_invalid"))
                    {
                        problems.Add($"{command.Name} {Json(member)} = {value.ToJsonString()}: {reply.Status} {reply.Code}.");
                    }
                    else if (NamesFieldAndValues(reply, inLine ? $"{Lines}[0].{Json(member)}" : Json(member), member.PropertyType) is { } problem)
                    {
                        problems.Add($"{command.Name} {Json(member)} = {value.ToJsonString()}: {problem}");
                    }
                }
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
        Assert.True(members >= 30, $"Only {members} enum members found.");
    }

    [Fact]
    public async Task RT_01_D_77_every_date_of_every_command_lies_from_1900_01_01_to_2999_12_31_else_400_date_out_of_range()
    {
        List<string> problems = [];
        int members = 0;
        foreach (Command command in Commands())
        {
            foreach (PropertyInfo member in Members(command.Type).Where(member => (Nullable.GetUnderlyingType(member.PropertyType) ?? member.PropertyType) == typeof(BusinessDate)))
            {
                members++;
                foreach (string date in new[] { "0001-01-01", "1899-12-31", "3000-01-01", "9999-12-31" })
                {
                    CommandReply reply = await SendAsync(command, body => body[Json(member)] = date);
                    bool named = reply.Json?["errors"]?.AsArray().Any(error => error!["code"]!.GetValue<string>() == BusinessDateRange.OutOfRangeCode && error["details"]?["field"]?.GetValue<string>() == Json(member)) == true;
                    // POSTING_PROFILE_RULE.UPDATE and END, and EXCHANGE_RATE.UPDATE, refuse a date they never change, whatever its value.
                    if (reply.Status != 400 || (!named && reply.Code is not ("posting_rule_field_fixed" or "exchange_rate_key_fixed")))
                    {
                        problems.Add($"{command.Name} {Json(member)} = {date}: {reply.Status} {reply.Code}.");
                    }
                }

                foreach (string date in new[] { "1900-01-01", "2999-12-31" })
                {
                    CommandReply reply = await SendAsync(command, body => body[Json(member)] = date);
                    if (reply.Status >= 500 || reply.Body.Contains(BusinessDateRange.OutOfRangeCode, StringComparison.Ordinal))
                    {
                        problems.Add($"{command.Name} {Json(member)} = {date}: {reply.Status} {reply.Code}.");
                    }
                }
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
        Assert.True(members >= 20, $"Only {members} date members found.");
    }

    private sealed record Command(string Name, Type Type, string Route, Sample Sample);

    /// <summary>The production commands the host maps, each with its type and its entry in the list; the fixture module's commands stand outside the API.</summary>
    private List<Command> Commands() =>
        [.. _host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.Metadata.GetMetadata<CommandMetadata>() is not null && endpoint.RoutePattern.RawText!.StartsWith("/v1/kernel/", StringComparison.Ordinal))
            .Select(endpoint => (Metadata: endpoint.Metadata.GetMetadata<CommandMetadata>()!, Name: endpoint.Metadata.GetMetadata<IEndpointNameMetadata>()!.EndpointName, Route: endpoint.RoutePattern.RawText!))
            .Select(entry => (entry.Metadata.Name, Type: typeof(CommandAttribute).Assembly.GetTypes().Single(type => type.Name == entry.Name), entry.Route))
            .Select(entry => new Command(entry.Name, entry.Type, entry.Route.Replace("{id}", Id, StringComparison.Ordinal).Replace("{code}", "ITEM", StringComparison.Ordinal), Samples.TryGetValue(entry.Name, out Sample? sample) ? sample : throw new InvalidOperationException($"{entry.Name} is not in the list of commands (D-77).")))];

    /// <summary>The members a client sends: the route's id, or the code a master data domain is addressed by, the header's version and the computed scope are not among them.</summary>
    private static IEnumerable<PropertyInfo> Members(Type type) =>
        type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(member => member.SetMethod is not null && member.Name is not ("Id" or "ExpectedVersion")
                && !(type == typeof(SetMasterDataDomainOwner) && member.Name == nameof(SetMasterDataDomainOwner.Code)));

    private static Type LineType(Type command) => command.GetProperty("Lines")!.PropertyType.GetGenericArguments()[0];

    private static string Json(PropertyInfo member) => JsonNamingPolicy.CamelCase.ConvertName(member.Name);

    private static JsonObject FirstLine(JsonObject body) => body[Lines]![0]!.AsObject();

    private Task<CommandReply> SendAsync(Command command, Action<JsonObject> change)
    {
        JsonObject body = JsonNode.Parse(command.Sample.Body)!.AsObject();
        change(body);
        return _host.PostAsync(command.Route, body.ToJsonString(), Key(), ifMatch: "\"1\"", cancellationToken: Ct);
    }

    private string Key() => $"input-{++_sequence}";

    private static Sample Of(string body, string required, string optional, Sample? line = null) =>
        new(body, required.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(entry => entry.Split(':')).ToDictionary(entry => entry[0], entry => entry[1], StringComparer.Ordinal), optional.Split(' ', StringSplitOptions.RemoveEmptyEntries), line);
}
