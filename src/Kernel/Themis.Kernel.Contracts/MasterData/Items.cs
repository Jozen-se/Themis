using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Contracts.MasterData;

/// <summary>
/// ITEM.CREATE (step 5 brief): creates the installation-wide Item and its ItemCompany row for the company in the
/// body, in one command (D-43). The company in the body is the command's scope (R-SEC-01). The item number is
/// stored uppercase; a duplicate is rejected with R-MD-05. Default sales and purchase units are not part of any
/// command in milestone 1. Since milestone 2 step 5 the new Active ItemCompany row activates its item posting group in the
/// company, so the command is rejected under R-PP-05 when the posting profile would become incomplete (D-71, P5-6). Since
/// milestone 2 step 7b (owner approval 2026-12-19) an omitted item type or tax class, or an undefined value of any enum member,
/// is 400 (item_type_required, tax_class_required, lot_tracking_required, costing_method_required), never a default or a 500. Since
/// milestone 3 step 2 (D-86, P32-12, P32-13) it also takes the replenishment parameters of the company row; a new item has no ItemUnit,
/// so any default purchase unit is 400 (default_purchase_unit_invalid) and an empty one means the base unit. Since step 3 (D-88, P33-9)
/// it takes the preferred supplier of the company row, checked as in ITEM_COMPANY.CREATE.
/// </summary>
[CommandRules("R-MD-05", "R-INV-02", "RR-45", "R-PP-05", "D-71", "D-86", "D-88", "R-LED-08", "R-DOC-01")]
[CommandAudits("Item", "ItemCompany")]
[CommandEvents("ITEM_CREATED", "ITEM_COMPANY_CREATED")]
[CommandErrors("item_number_required", "base_unit_required", "item_posting_group_required", "sales_allowed_required", "purchase_allowed_required", "company_required", "item_type_required", "lot_tracking_required", "tax_class_required", "costing_method_required", "description_required", "description_too_long", "net_weight_kg_negative", "net_weight_kg_precision", "sales_multiple_not_positive", "min_order_qty_not_positive", "value_out_of_range", "default_purchase_unit_invalid", "reorder_point_negative", "reorder_quantity_negative", "safety_stock_negative", "lead_time_days_out_of_range", "base_unit_unknown", "item_posting_group_unknown", "default_warehouse_unknown", "default_warehouse_other_company", "item_number_duplicate", "quantity_precision", "company_unknown", "posting_profile_incomplete", "warehouse_not_active", "preferred_supplier_unknown", "preferred_supplier_not_supplier", "preferred_supplier_inactive")]
[Command("ITEM.CREATE")]
[ScopeKinds(ScopeKind.Company)]
public sealed record CreateItem(
    Guid CompanyId,
    Code ItemNumber,
    string Description,
    ItemType? ItemType,
    UnitCode BaseUnit,
    [property: RequiredMember] LotTracking? LotTracking,
    Code ItemPostingGroup,
    TaxClass? TaxClass,
    [property: RequiredMember] CostingMethod? CostingMethod,
    [property: RequiredMember] bool? SalesAllowed = null,
    [property: RequiredMember] bool? PurchaseAllowed = null,
    Guid? DefaultWarehouseId = null,
    decimal? NetWeightKg = null,
    decimal? SalesMultiple = null,
    decimal? MinOrderQty = null,
    UnitCode? DefaultPurchaseUnit = null,
    decimal? ReorderPoint = null,
    decimal? ReorderQuantity = null,
    decimal? SafetyStock = null,
    int? LeadTimeDays = null,
    Guid? PreferredSupplierRoleId = null) : ICommand<ItemView>, IScopedRequest
{
    public RequestScope Scope => RequestScope.ForCompany(CompanyId);
}

/// <summary>
/// ITEM.UPDATE (milestone 2 step 7b; P7-3, D-72, R-MD-06): the installation-wide item on its current version (R-API-02). The
/// item number is fixed from creation: a number in the body that differs from the stored one is rejected under R-MD-06
/// (item_number_fixed), an equal one ignored. The type, base unit and lot tracking are fixed from the item's first inventory
/// entry in any company (item_type_fixed, base_unit_fixed, lot_tracking_fixed), and the lot tracking also from its first lot
/// (D-76). Since milestone 3 step 2 the base unit is also fixed while the item has an ItemUnit, or while any of its ItemCompany rows holds
/// a reorder point, a reorder quantity or a safety stock (base_unit_fixed, D-86). Neither the type nor the base unit changes while a document of any
/// company in an open status other than Draft has the item on a line that is not Cancelled (open_documents, which names at most 10; S5-9, D-90). When one of those three changes, the command
/// takes the company rows of the item's ItemCompany rows FOR UPDATE after its own versioned update and only then looks for
/// inventory entries, so no posting can write the first entry while the change is in flight; any type change runs the D-71
/// check with the new type in each company where the item's row is Active (R-PP-05). Installation scope (D-43). The type and
/// lot tracking are required: an omitted or undefined value is 400 (item_type_required, lot_tracking_required), never a default.
/// </summary>
[CommandRules("R-API-02", "R-MD-06", "D-72", "D-76", "D-86", "R-INV-02", "R-PP-05", "D-71", "R-LED-08", "D-43", "R-DOC-01", "D-90")]
[CommandAudits("Item")]
[CommandEvents("ITEM_UPDATED")]
[CommandErrors("base_unit_required", "description_required", "description_too_long", "net_weight_kg_negative", "net_weight_kg_precision", "sales_multiple_not_positive", "min_order_qty_not_positive", "value_out_of_range", "item_type_required", "lot_tracking_required", "item_not_found", "version_stale", "item_number_fixed", "base_unit_unknown", "quantity_precision", "item_type_fixed", "base_unit_fixed", "lot_tracking_fixed", "open_documents", "posting_profile_incomplete")]
[Command("ITEM.UPDATE")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record UpdateItem(
    Guid Id,
    string Description,
    ItemType? ItemType,
    UnitCode BaseUnit,
    LotTracking? LotTracking,
    long ExpectedVersion,
    decimal? NetWeightKg = null,
    decimal? SalesMultiple = null,
    decimal? MinOrderQty = null,
    Code? ItemNumber = null) : ICommand<ItemRecord>, IVersionedCommand, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>
/// The installation-wide item without a company row, as ITEM.UPDATE returns it and its ITEM_UPDATED event carries it
/// (milestone 2 step 7b); decimals travel as strings (D-37). The version is the item's own, which If-Match names.
/// </summary>
public sealed record ItemRecord(
    Guid Id,
    Code ItemNumber,
    string Description,
    ItemType ItemType,
    UnitCode BaseUnit,
    LotTracking LotTracking,
    decimal? NetWeightKg,
    decimal? SalesMultiple,
    decimal? MinOrderQty,
    long Version) : IVersionedResult;

/// <summary>The company's row of an item (D-43), as the API returns it.</summary>
public sealed record ItemCompanyView(
    Guid Id,
    Guid CompanyId,
    MasterDataStatus Status,
    Code ItemPostingGroup,
    TaxClass TaxClass,
    CostingMethod CostingMethod,
    bool SalesAllowed,
    bool PurchaseAllowed,
    Guid? DefaultWarehouseId,
    UnitCode? DefaultPurchaseUnit,
    decimal? ReorderPoint,
    decimal? ReorderQuantity,
    decimal? SafetyStock,
    int? LeadTimeDays,
    Guid? PreferredSupplierRoleId,
    long Version);

/// <summary>An item with the row of the company it was read or created in; decimals travel as strings (D-37).</summary>
public sealed record ItemView(
    Guid Id,
    Code ItemNumber,
    string Description,
    ItemType ItemType,
    UnitCode BaseUnit,
    LotTracking LotTracking,
    decimal? NetWeightKg,
    decimal? SalesMultiple,
    decimal? MinOrderQty,
    long Version,
    ItemCompanyView Company) : IVersionedResult;

/// <summary>GET /v1/kernel/companies/{companyId}/items/{id} (ITEM.READ, D-47): the scope is the company in the route, checked before anything is loaded.</summary>
[Query("ITEM.READ")]
[ScopeKinds(ScopeKind.Company)]
public sealed record GetItem(Guid CompanyId, Guid Id) : IQuery<ItemView>, IScopedRequest
{
    public RequestScope Scope => RequestScope.ForCompany(CompanyId);
}

/// <summary>GET /v1/kernel/companies/{companyId}/items/by-number/{itemNumber} (ITEM.READ, D-47): the same read by item number.</summary>
[Query("ITEM.READ")]
[ScopeKinds(ScopeKind.Company)]
public sealed record GetItemByNumber(Guid CompanyId, Code ItemNumber) : IQuery<ItemView>, IScopedRequest
{
    public RequestScope Scope => RequestScope.ForCompany(CompanyId);
}

public static class MasterDataRoutes
{
    public const string Items = "/v1/kernel/items";
    public const string Item = "/v1/kernel/companies/{companyId}/items/{id}";
    public const string ItemByNumber = "/v1/kernel/companies/{companyId}/items/by-number/{itemNumber}";
    public const string ItemUpdate = "/v1/kernel/items/{id}/update";

    /// <summary>The command routes the composition root maps through the kernel pipeline (brief, API conventions).</summary>
    public static IReadOnlyList<ICommandRoute> Commands { get; } =
    [
        new CommandRoute<CreateItem, ItemView>(Items),
        new CommandRoute<UpdateItem, ItemRecord>(ItemUpdate),
    ];
}
