using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Primitives;

namespace Themis.Modules.Purchasing.Contracts;

/// <summary>
/// One line of a purchase order draft as the client sends it (S5-6, D-90): the item, a quantity above zero in its base unit or in one of its
/// units for Purchase, and the price for priceUnitQty of that unit, which may be empty in a draft. Left out, the unit is the base unit, the price
/// unit quantity 1, the discount 0 and the warehouse the header's. Lines are matched by line number, positive and unique in the request.
/// </summary>
public sealed record PurchaseOrderLineInput(
    [property: RequiredMember] int? LineNumber,
    Guid ItemId,
    [property: RequiredMember] decimal? Quantity,
    UnitCode? UnitCode = null,
    UnitPrice? UnitPrice = null,
    decimal? PriceUnitQty = null,
    Percent? DiscountPct = null,
    Guid? WarehouseId = null,
    BusinessDate? ExpectedDate = null,
    string? SupplierItemNumber = null);

/// <summary>
/// PURCHASE_ORDER.CREATE (S5-6, D-90): a Draft with its number, for an Active Supplier role of the Active company in the body, which is the
/// command's scope (R-SEC-01). Left out, the currency and the payment terms are the role's, and so are the incoterm and its place when neither of
/// the two is given. What is copied does not follow the role afterwards.
/// </summary>
[CommandRules("D-90", "D-73", "R-DOC-01", "R-INV-02", "R-LED-08")]
[CommandAudits("Document", "DocumentLine", "PurchaseOrder", "PurchaseOrderLine")]
[CommandEvents("PURCHASE_ORDER_CREATED")]
[CommandErrors("company_required", "party_role_required", "document_date_required", "date_out_of_range", "external_reference_too_long", "incoterm_unknown", "incoterm_place_too_long", "line_number_required", "line_quantity_required", "line_quantity_not_positive", "line_number_not_positive", "line_number_duplicate", "line_item_required", "supplier_item_number_invalid", "value_out_of_range", "unit_price_negative", "price_unit_qty_invalid", "discount_out_of_range", "line_limit_exceeded", "company_unknown", "company_not_active", "party_role_unknown", "party_role_not_active", "currency_unknown", "payment_terms_unknown", "supplier_address_unknown", "warehouse_unknown", "warehouse_other_company", "warehouse_not_active", "line_item_unknown", "item_not_active", "line_warehouse_required", "line_warehouse_unknown", "line_warehouse_other_company", "line_unit_not_allowed", "quantity_precision", "number_series_missing", "number_already_issued")]
[CommandTransition("PURCHASE_ORDER", "", "Draft")]
[Command(PurchasingPermissions.PurchaseOrderCreate)]
[ScopeKinds(ScopeKind.Company)]
public sealed record CreatePurchaseOrder(
    Guid CompanyId,
    Guid SupplierRoleId,
    [property: RequiredMember] BusinessDate? DocumentDate,
    CurrencyCode? Currency = null,
    Guid? WarehouseId = null,
    string? ExternalReference = null,
    BusinessDate? RequestedReceiptDate = null,
    Guid? SupplierAddressId = null,
    Guid? PaymentTermsId = null,
    string? Incoterm = null,
    string? IncotermPlace = null,
    IReadOnlyList<PurchaseOrderLineInput>? Lines = null) : ICommand<PurchaseOrderView>, IScopedRequest, IPurchaseOrderFields
{
    public RequestScope Scope => RequestScope.ForCompany(CompanyId);
}

/// <summary>
/// PURCHASE_ORDER.UPDATE (S5-6, D-90): the whole draft on its current version (R-DOC-02, R-API-02). A member left out becomes empty, the payment
/// terms, the incoterm and its place included: nothing is copied from the supplier role again, so a caller sends back what shall stay. Company,
/// supplier role and currency are fixed from CREATE; another value is refused. Lines are matched by line number: a new number inserts, an existing
/// one updates, a line left out becomes Cancelled, a cancelled number given again reopens the line. A new Incoterm
/// place is refused once the supplier is anonymised (party_anonymised, R-DOC-01). Id from the route; the scope from the record.
/// </summary>
[CommandRules("D-90", "D-73", "R-DOC-01", "R-DOC-02", "R-API-02", "R-INV-02")]
[CommandAudits("Document", "DocumentLine", "PurchaseOrder", "PurchaseOrderLine")]
[CommandEvents("PURCHASE_ORDER_UPDATED")]
[CommandErrors("document_date_required", "date_out_of_range", "external_reference_too_long", "incoterm_unknown", "incoterm_place_too_long", "line_number_required", "line_quantity_required", "line_quantity_not_positive", "line_number_not_positive", "line_number_duplicate", "line_item_required", "supplier_item_number_invalid", "value_out_of_range", "unit_price_negative", "price_unit_qty_invalid", "discount_out_of_range", "line_limit_exceeded", "document_not_found", "version_stale", "document_not_draft", "company_fixed", "party_role_fixed", "currency_fixed", "payment_terms_unknown", "supplier_address_unknown", "party_anonymised", "warehouse_unknown", "warehouse_other_company", "warehouse_not_active", "line_item_unknown", "item_not_active", "line_warehouse_required", "line_warehouse_unknown", "line_warehouse_other_company", "line_unit_not_allowed", "quantity_precision")]
[CommandTransition("PURCHASE_ORDER", "Draft", "Draft")]
[Command(PurchasingPermissions.PurchaseOrderUpdate)]
[ScopeKinds(ScopeKind.Company)]
public sealed record UpdatePurchaseOrder(
    Guid Id,
    long ExpectedVersion,
    [property: RequiredMember] BusinessDate? DocumentDate,
    Guid? CompanyId = null,
    Guid? SupplierRoleId = null,
    CurrencyCode? Currency = null,
    Guid? WarehouseId = null,
    string? ExternalReference = null,
    BusinessDate? RequestedReceiptDate = null,
    Guid? SupplierAddressId = null,
    Guid? PaymentTermsId = null,
    string? Incoterm = null,
    string? IncotermPlace = null,
    IReadOnlyList<PurchaseOrderLineInput>? Lines = null) : ICommand<PurchaseOrderView>, IVersionedCommand, IPurchaseOrderFields;

/// <summary>
/// PURCHASE_ORDER.RELEASE (S5-8, S5-10, S5-13, D-90): Draft to Released on the current version. The company and the supplier role are Active, the order has
/// a header warehouse and at least one open line, and every line can be bought as it stands. It stores the net amount and the open quantity of each line,
/// the supplier's over-receipt tolerance, and the supplier's, the bill-to and the ship-to name and address as they are now. No exchange rate is stored.
/// </summary>
[CommandRules("D-90", "D-73", "R-DOC-01", "R-DOC-05", "R-API-02", "R-INV-02", "R-LED-08", "R-MON-02", "R-UOM-01")]
[CommandAudits("Document", "DocumentLine", "PurchaseOrder", "PurchaseOrderLine")]
[CommandEvents("PURCHASE_ORDER_RELEASED")]
[CommandErrors("document_not_found", "version_stale", "transition_not_allowed", "company_not_active", "party_role_not_active", "header_warehouse_required", "warehouse_not_active", "no_open_lines", "item_not_stocked", "item_not_active", "item_purchase_not_allowed", "line_unit_not_allowed", "unit_price_required", "line_base_quantity_stale", "supplier_address_not_valid", "supplier_address_missing", "value_out_of_range", "quantity_precision")]
[CommandTransition("PURCHASE_ORDER", "Draft", "Released")]
[Command(PurchasingPermissions.PurchaseOrderRelease)]
[ScopeKinds(ScopeKind.Company)]
public sealed record ReleasePurchaseOrder(Guid Id, long ExpectedVersion) : ICommand<PurchaseOrderView>, IVersionedCommand;

/// <summary>
/// PURCHASE_ORDER.REOPEN (S5-6, D-90): Released to Draft on the current version, so that the order can be changed. What the release stored stays until the
/// next one writes it again; a line that an UPDATE changes loses its net amount and its open quantity.
/// </summary>
[CommandRules("D-90", "R-DOC-01", "R-API-02")]
[CommandAudits("Document")]
[CommandEvents("PURCHASE_ORDER_REOPENED")]
[CommandErrors("document_not_found", "version_stale", "transition_not_allowed")]
[CommandTransition("PURCHASE_ORDER", "Released", "Draft")]
[Command(PurchasingPermissions.PurchaseOrderReopen)]
[ScopeKinds(ScopeKind.Company)]
public sealed record ReopenPurchaseOrder(Guid Id, long ExpectedVersion) : ICommand<PurchaseOrderView>, IVersionedCommand;

/// <summary>PURCHASE_ORDER.CANCEL (S5-6, D-90): Draft or Released to Cancelled on the current version, with a reason of 1 to 500 characters after trimming, kept in plain text; the order stays and is never changed again.</summary>
[CommandRules("D-90", "R-DOC-01", "R-API-02")]
[CommandAudits("Document")]
[CommandEvents("PURCHASE_ORDER_CANCELLED")]
[CommandErrors("reason_required", "reason_too_long", "document_not_found", "version_stale", "transition_not_allowed")]
[CommandTransition("PURCHASE_ORDER", "Draft", "Cancelled")]
[CommandTransition("PURCHASE_ORDER", "Released", "Cancelled")]
[Command(PurchasingPermissions.PurchaseOrderCancel)]
[ScopeKinds(ScopeKind.Company)]
public sealed record CancelPurchaseOrder(Guid Id, string? Reason, long ExpectedVersion) : ICommand<PurchaseOrderView>, IVersionedCommand;

/// <summary>The fields PURCHASE_ORDER.CREATE and UPDATE share.</summary>
public interface IPurchaseOrderFields
{
    BusinessDate? DocumentDate { get; }

    Guid? WarehouseId { get; }

    string? ExternalReference { get; }

    BusinessDate? RequestedReceiptDate { get; }

    Guid? SupplierAddressId { get; }

    Guid? PaymentTermsId { get; }

    string? Incoterm { get; }

    string? IncotermPlace { get; }

    IReadOnlyList<PurchaseOrderLineInput>? Lines { get; }
}

/// <summary>A line of a purchase order as the API returns it; quantities and prices travel as strings (D-37). The base quantity is the quantity times the unit's factor. The net amount, the open quantity in the base unit and the over-receipt tolerance are empty until a RELEASE; in a Draft that was reopened they are those of the last one.</summary>
public sealed record PurchaseOrderLineView(
    Guid Id,
    int LineNumber,
    LineStatus LineStatus,
    Guid ItemId,
    string Description,
    decimal Quantity,
    UnitCode UnitCode,
    decimal QuantityBase,
    UnitPrice? UnitPrice,
    decimal PriceUnitQty,
    Percent DiscountPct,
    Guid WarehouseId,
    BusinessDate? ExpectedDate,
    string? SupplierItemNumber,
    decimal? LineNetAmount,
    decimal? OpenQuantityBase,
    Percent? OverReceiptTolerancePct);

/// <summary>A name and an address as the order's last RELEASE stored them (S5-7). All but the address id and the country are personal data (D-73): once erased they are empty and erased is true.</summary>
public sealed record PurchaseOrderAddressView(
    Guid AddressId,
    CountryCode CountryCode,
    string? PartyName,
    string? Attention,
    string? Line1,
    string? Line2,
    string? PostalCode,
    string? City,
    string? Region,
    bool Erased);

/// <summary>
/// A purchase order with its non-Cancelled lines, as every command and the read return it. incotermPlace is personal data (D-73): once erased it
/// is empty and incotermPlaceErased is true. releasedAt and the three addresses are those of the last RELEASE, a reopened Draft's included; supplierAddressId
/// is the address the order names, supplierAddress the one the release took. The reason is the one of CANCEL; the version is the ETag (R-API-02).
/// </summary>
public sealed record PurchaseOrderView(
    Guid Id,
    Guid CompanyId,
    string DocumentType,
    DocumentStatusCode Status,
    string? DocumentNumber,
    BusinessDate DocumentDate,
    Guid SupplierRoleId,
    CurrencyCode Currency,
    Guid? WarehouseId,
    string? ExternalReference,
    BusinessDate? RequestedReceiptDate,
    Guid? SupplierAddressId,
    Guid? PaymentTermsId,
    string? Incoterm,
    string? IncotermPlace,
    bool IncotermPlaceErased,
    string? Reason,
    DateTimeOffset? ReleasedAt,
    PurchaseOrderAddressView? SupplierAddress,
    PurchaseOrderAddressView? BillTo,
    PurchaseOrderAddressView? ShipTo,
    long Version,
    IReadOnlyList<PurchaseOrderLineView> Lines) : IVersionedResult;

/// <summary>A purchase order in a list: the header fields of the document, without lines, terms or personal data.</summary>
public sealed record PurchaseOrderSummary(
    Guid Id,
    Guid CompanyId,
    DocumentStatusCode Status,
    string? DocumentNumber,
    BusinessDate DocumentDate,
    Guid SupplierRoleId,
    CurrencyCode Currency,
    Guid? WarehouseId,
    string? ExternalReference,
    long Version);

/// <summary>A page of purchase orders in id order; next is the after of the next call, and empty on the last page.</summary>
public sealed record PurchaseOrderPage(IReadOnlyList<PurchaseOrderSummary> Items, Guid? Next);

/// <summary>GET /v1/purchasing/companies/{companyId}/purchase-orders/{id} (PURCHASE_ORDER.READ, D-47): the scope is the company in the route, checked before anything is loaded.</summary>
[Query(PurchasingPermissions.PurchaseOrderRead)]
[ScopeKinds(ScopeKind.Company)]
public sealed record GetPurchaseOrder(Guid CompanyId, Guid Id) : IQuery<PurchaseOrderView>, IScopedRequest
{
    public RequestScope Scope => RequestScope.ForCompany(CompanyId);
}

/// <summary>
/// GET /v1/purchasing/companies/{companyId}/purchase-orders?status=&amp;supplierRoleId=&amp;after=&amp;limit= (PURCHASE_ORDER.READ): the company's orders in id
/// order, those after the given id, in one status and of one supplier role when given; limit 1 to 200, 100 when left out.
/// </summary>
[Query(PurchasingPermissions.PurchaseOrderRead)]
[ScopeKinds(ScopeKind.Company)]
public sealed record ListPurchaseOrders(Guid CompanyId, DocumentStatusCode? Status = null, Guid? SupplierRoleId = null, Guid? After = null, int? Limit = null) : IQuery<PurchaseOrderPage>, IScopedRequest
{
    public RequestScope Scope => RequestScope.ForCompany(CompanyId);
}

/// <summary>The purchase order routes (S5-6; Build Brief, API conventions).</summary>
public static class PurchaseOrderRoutes
{
    public const string PurchaseOrders = "/v1/purchasing/purchase-orders";
    public const string Update = "/v1/purchasing/purchase-orders/{id}/update";
    public const string Release = "/v1/purchasing/purchase-orders/{id}/release";
    public const string Reopen = "/v1/purchasing/purchase-orders/{id}/reopen";
    public const string Cancel = "/v1/purchasing/purchase-orders/{id}/cancel";
    public const string PurchaseOrder = "/v1/purchasing/companies/{companyId}/purchase-orders/{id}";
    public const string CompanyPurchaseOrders = "/v1/purchasing/companies/{companyId}/purchase-orders";

    /// <summary>The command routes the composition root maps through the kernel pipeline.</summary>
    public static IReadOnlyList<ICommandRoute> Commands { get; } =
    [
        new CommandRoute<CreatePurchaseOrder, PurchaseOrderView>(PurchaseOrders),
        new CommandRoute<UpdatePurchaseOrder, PurchaseOrderView>(Update),
        new CommandRoute<ReleasePurchaseOrder, PurchaseOrderView>(Release),
        new CommandRoute<ReopenPurchaseOrder, PurchaseOrderView>(Reopen),
        new CommandRoute<CancelPurchaseOrder, PurchaseOrderView>(Cancel),
    ];
}
