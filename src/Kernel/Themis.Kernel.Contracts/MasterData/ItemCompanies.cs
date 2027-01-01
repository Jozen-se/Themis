using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Contracts.MasterData;

/// <summary>
/// One ItemCompany row as the ITEM_COMPANY commands and ITEM_COMPANY.READ return it (milestone 2 step 7a, P7-4): the
/// item it belongs to, its company and its own version, which its ETag carries (R-API-02); the item's version never
/// stands for it. Since milestone 3 step 2 (D-86, P32-12 to P32-14) also the default purchase unit, empty when it is the item's base
/// unit, and the replenishment parameters, whose quantities are in the base unit at its decimals (D-37); since step 3 (D-88) the preferred
/// supplier, a PartyRole of the company. Nothing reads them yet.
/// </summary>
public sealed record ItemCompanyRow(
    Guid Id,
    Guid ItemId,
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
    long Version) : IVersionedResult;

/// <summary>
/// ITEM_COMPANY.BLOCK (milestone 2 step 7a; P7-1, P7-8, RR-67): Active to Blocked on the current version of the row, with a
/// reason of at most 500 characters kept in the audit event's changes and the ITEM_COMPANY_BLOCKED payload (D-69). The
/// plain versioned update of the row comes first, then the company row FOR UPDATE, so a posting in flight finishes first
/// and a later one sees the block. Company scope.
/// </summary>
[CommandRules("R-API-02", "R-DOC-01", "D-43", "D-69", "RR-67", "R-SEC-01")]
[CommandAudits("ItemCompany")]
[CommandEvents("ITEM_COMPANY_BLOCKED")]
[CommandErrors("reason_required", "reason_too_long", "item_company_not_found", "version_stale", "transition_not_allowed")]
[Command("ITEM_COMPANY.BLOCK")]
[ScopeKinds(ScopeKind.Company)]
public sealed record BlockItemCompany(Guid Id, string? Reason, long ExpectedVersion) : ICommand<ItemCompanyRow>, IVersionedCommand;

/// <summary>
/// ITEM_COMPANY.UNBLOCK (milestone 2 step 7a; P7-2, RR-145): Blocked to Active on the current version. The row's group
/// becomes active again, so after the versioned update the command takes the company row FOR SHARE and runs the posting
/// profile completeness check (D-71) on the item type and group read after that lock; a gap is 422 under R-PP-05.
/// </summary>
[CommandRules("R-API-02", "R-DOC-01", "R-PP-05", "D-71", "RR-145", "R-SEC-01")]
[CommandAudits("ItemCompany")]
[CommandEvents("ITEM_COMPANY_UNBLOCKED")]
[CommandErrors("item_company_not_found", "version_stale", "transition_not_allowed", "posting_profile_incomplete")]
[Command("ITEM_COMPANY.UNBLOCK")]
[ScopeKinds(ScopeKind.Company)]
public sealed record UnblockItemCompany(Guid Id, long ExpectedVersion) : ICommand<ItemCompanyRow>, IVersionedCommand;

/// <summary>
/// ITEM_COMPANY.DEACTIVATE (milestone 2 step 7a; P7-1, P7-5): Active or Blocked to Inactive on the current version. The
/// versioned update first, then the company row FOR UPDATE, then the guards, each under R-DOC-01 and read after the lock:
/// no stock on hand or reserved of the item in the company in any warehouse, status and lot (stock_on_hand), and no document
/// of the company in an open status with a line on the item (open_documents; S5-9, D-90); each names at most 10 rows.
/// </summary>
[CommandRules("R-API-02", "R-DOC-01", "D-43", "RR-67", "R-SEC-01")]
[CommandAudits("ItemCompany")]
[CommandEvents("ITEM_COMPANY_DEACTIVATED")]
[CommandErrors("item_company_not_found", "version_stale", "transition_not_allowed", "stock_on_hand", "open_documents")]
[Command("ITEM_COMPANY.DEACTIVATE")]
[ScopeKinds(ScopeKind.Company)]
public sealed record DeactivateItemCompany(Guid Id, long ExpectedVersion) : ICommand<ItemCompanyRow>, IVersionedCommand;

/// <summary>
/// ITEM_COMPANY.REACTIVATE (milestone 2 step 7a; P7-2, RR-145): Inactive to Active on the current version, with the same
/// completeness check as UNBLOCK after the company row FOR SHARE (R-PP-05, D-71).
/// </summary>
[CommandRules("R-API-02", "R-DOC-01", "R-PP-05", "D-71", "RR-145", "R-SEC-01")]
[CommandAudits("ItemCompany")]
[CommandEvents("ITEM_COMPANY_REACTIVATED")]
[CommandErrors("item_company_not_found", "version_stale", "transition_not_allowed", "posting_profile_incomplete")]
[Command("ITEM_COMPANY.REACTIVATE")]
[ScopeKinds(ScopeKind.Company)]
public sealed record ReactivateItemCompany(Guid Id, long ExpectedVersion) : ICommand<ItemCompanyRow>, IVersionedCommand;

/// <summary>
/// ITEM_COMPANY.CREATE (milestone 2 step 7b; P7-2, P7-3, P7-4, D-72): adds an existing item to another company as an Active
/// row (D-43). The company in the body is the command's scope (R-SEC-01). The command reads the item row FOR SHARE before it
/// inserts, so a concurrent ITEM.UPDATE of the type cannot cross it, then takes the company row FOR SHARE and runs the D-71
/// check on the type and group read after that lock (R-PP-05). One row per item and company (R-MD-05). The default warehouse
/// is advisory: it must belong to the company and be Active when written, as a plain check. Since milestone 3 step 2 (D-86)
/// the default purchase unit is empty, which means the item's base unit, or an ItemUnit of the item with purpose Purchase; any other
/// value, the base unit's own code included, is 400 (default_purchase_unit_invalid). Reorder point, reorder quantity and safety stock
/// are quantities in the base unit, 0 or more (R-INV-02), and the lead time is 0 to 3,650 days. The default sales unit is not accepted
/// until sales is built (400, default_unit_not_supported). The tax class and costing method are required: an omitted or
/// undefined value is 400 (tax_class_required, costing_method_required), never a default. Since milestone 3 step 3 (D-88, P33-9) the preferred
/// supplier is empty or a PartyRole of the company with role type Supplier that is not Inactive when written; a Blocked one is accepted.
/// </summary>
[CommandRules("R-MD-05", "RR-45", "R-PP-05", "D-71", "D-72", "D-86", "D-88", "R-INV-02", "R-MD-06", "RR-145", "R-LED-08", "R-DOC-01", "D-43", "R-SEC-01")]
[CommandAudits("ItemCompany")]
[CommandEvents("ITEM_COMPANY_CREATED")]
[CommandErrors("item_posting_group_required", "sales_allowed_required", "purchase_allowed_required", "company_required", "item_required", "tax_class_required", "costing_method_required", "default_unit_not_supported", "reorder_point_negative", "reorder_quantity_negative", "safety_stock_negative", "value_out_of_range", "lead_time_days_out_of_range", "default_purchase_unit_invalid", "quantity_precision", "item_unknown", "item_posting_group_unknown", "default_warehouse_unknown", "default_warehouse_other_company", "warehouse_not_active", "company_unknown", "item_company_duplicate", "posting_profile_incomplete", "preferred_supplier_unknown", "preferred_supplier_not_supplier", "preferred_supplier_inactive")]
[Command("ITEM_COMPANY.CREATE")]
[ScopeKinds(ScopeKind.Company)]
public sealed record CreateItemCompany(
    Guid CompanyId,
    Guid ItemId,
    Code ItemPostingGroup,
    TaxClass? TaxClass,
    CostingMethod? CostingMethod,
    [property: RequiredMember] bool? SalesAllowed = null,
    [property: RequiredMember] bool? PurchaseAllowed = null,
    Guid? DefaultWarehouseId = null,
    UnitCode? DefaultSalesUnit = null,
    UnitCode? DefaultPurchaseUnit = null,
    decimal? ReorderPoint = null,
    decimal? ReorderQuantity = null,
    decimal? SafetyStock = null,
    int? LeadTimeDays = null,
    Guid? PreferredSupplierRoleId = null) : ICommand<ItemCompanyRow>, IScopedRequest
{
    public RequestScope Scope => RequestScope.ForCompany(CompanyId);
}

/// <summary>
/// ITEM_COMPANY.UPDATE (milestone 2 step 7b; P7-2, P7-4): item_posting_group, tax_class, sales_allowed, purchase_allowed and
/// default_warehouse_id on the row's current version (R-API-02), in Active or Blocked; an Inactive row is 422 under R-DOC-01
/// (transition_not_allowed). A group change on a row the versioned update found Active takes the company row FOR SHARE and
/// runs the D-71 check on the type and group read after that lock (R-PP-05); on a Blocked row it runs no check, and UNBLOCK
/// runs it later. The default warehouse is advisory, as on CREATE. The default purchase unit and the replenishment
/// parameters are as on CREATE (D-86), and one left out is cleared; an update that sets one of the three quantities reads the item row FOR
/// SHARE before its own row, so no change of the base unit can cross it (R-MD-06). The default sales unit is not accepted until sales
/// is built (400, default_unit_not_supported). Every column is required: an omitted tax class, sales or purchase flag, or an undefined
/// tax class, is 400 (tax_class_required, sales_allowed_required, purchase_allowed_required), never a default. The preferred supplier is as
/// on CREATE (D-88), checked when it changes, and one left out is cleared.
/// </summary>
[CommandRules("R-API-02", "R-DOC-01", "R-PP-05", "D-71", "RR-145", "D-86", "D-88", "R-INV-02", "R-MD-06", "R-LED-08", "D-43", "R-SEC-01")]
[CommandAudits("ItemCompany")]
[CommandEvents("ITEM_COMPANY_UPDATED")]
[CommandErrors("item_posting_group_required", "tax_class_required", "sales_allowed_required", "purchase_allowed_required", "default_unit_not_supported", "reorder_point_negative", "reorder_quantity_negative", "safety_stock_negative", "value_out_of_range", "lead_time_days_out_of_range", "default_purchase_unit_invalid", "quantity_precision", "item_company_not_found", "version_stale", "transition_not_allowed", "item_posting_group_unknown", "default_warehouse_unknown", "default_warehouse_other_company", "warehouse_not_active", "posting_profile_incomplete", "preferred_supplier_unknown", "preferred_supplier_not_supplier", "preferred_supplier_inactive")]
[Command("ITEM_COMPANY.UPDATE")]
[ScopeKinds(ScopeKind.Company)]
public sealed record UpdateItemCompany(
    Guid Id,
    Code ItemPostingGroup,
    TaxClass? TaxClass,
    bool? SalesAllowed,
    bool? PurchaseAllowed,
    long ExpectedVersion,
    Guid? DefaultWarehouseId = null,
    UnitCode? DefaultSalesUnit = null,
    UnitCode? DefaultPurchaseUnit = null,
    decimal? ReorderPoint = null,
    decimal? ReorderQuantity = null,
    decimal? SafetyStock = null,
    int? LeadTimeDays = null,
    Guid? PreferredSupplierRoleId = null) : ICommand<ItemCompanyRow>, IVersionedCommand;

/// <summary>
/// GET /v1/kernel/companies/{companyId}/item-companies/{id} (ITEM_COMPANY.READ, D-47): one ItemCompany row; the scope is
/// the company in the route, checked before anything is loaded, and a row of another company is 404. The ETag carries the
/// row's version (P7-4).
/// </summary>
[Query("ITEM_COMPANY.READ")]
[ScopeKinds(ScopeKind.Company)]
public sealed record GetItemCompany(Guid CompanyId, Guid Id) : IQuery<ItemCompanyRow>, IScopedRequest
{
    public RequestScope Scope => RequestScope.ForCompany(CompanyId);
}

/// <summary>The ITEM_COMPANY routes (milestone 2 step 7a; Build Brief, API conventions).</summary>
public static class ItemCompanyRoutes
{
    public const string ItemCompany = "/v1/kernel/companies/{companyId}/item-companies/{id}";
    public const string ItemCompanies = "/v1/kernel/item-companies";
    public const string Update = "/v1/kernel/item-companies/{id}/update";
    public const string Block = "/v1/kernel/item-companies/{id}/block";
    public const string Unblock = "/v1/kernel/item-companies/{id}/unblock";
    public const string Deactivate = "/v1/kernel/item-companies/{id}/deactivate";
    public const string Reactivate = "/v1/kernel/item-companies/{id}/reactivate";

    /// <summary>The command routes the composition root maps through the kernel pipeline.</summary>
    public static IReadOnlyList<ICommandRoute> Commands { get; } =
    [
        new CommandRoute<CreateItemCompany, ItemCompanyRow>(ItemCompanies),
        new CommandRoute<UpdateItemCompany, ItemCompanyRow>(Update),
        new CommandRoute<BlockItemCompany, ItemCompanyRow>(Block),
        new CommandRoute<UnblockItemCompany, ItemCompanyRow>(Unblock),
        new CommandRoute<DeactivateItemCompany, ItemCompanyRow>(Deactivate),
        new CommandRoute<ReactivateItemCompany, ItemCompanyRow>(Reactivate),
    ];
}
