using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Contracts.Documents;

/// <summary>Phase 0 Specification, DocumentLine.stock_status: the stock a movement line touches.</summary>
public enum StockStatus
{
    Available,
    Blocked,
}

/// <summary>Phase 0 Specification, DocumentLine.line_status. A line left out of an UPDATE becomes Cancelled; nothing is deleted.</summary>
public enum LineStatus
{
    Open,
    Closed,
    Cancelled,
}

/// <summary>Phase 0 Specification, DocumentLine.line_type. The stock documents write Item lines and MANUAL_JOURNAL Account lines (D-75).</summary>
public enum DocumentLineType
{
    Item,
    Charge,
    Account,
    Allocation,
    Text,
}

/// <summary>
/// One line of an inventory adjustment draft as the client sends it (step 7 brief): the item (set up in the
/// document's company, D-43), a signed quantity in the item's base unit (positive adds stock, negative removes it),
/// the warehouse (the header's when left out), the stock status and, for inbound lines, an optional entered unit
/// cost. Lines are matched by line number, positive and unique in the request. Since milestone 2 step 12 a line may name a lot of
/// its item (D-76): a draft checks that the lot is the item's, and POST decides whether the item needs one.
/// </summary>
public sealed record InventoryAdjustmentLineInput(
    [property: RequiredMember] int? LineNumber,
    Guid ItemId,
    [property: RequiredMember] decimal? Quantity,
    Guid? WarehouseId = null,
    [property: RequiredMember] StockStatus? StockStatus = null,
    decimal? EnteredUnitCost = null,
    Guid? LotId = null);

/// <summary>
/// INVENTORY_ADJUSTMENT.CREATE (step 7 brief): a Draft for the company in the body, which is the command's scope
/// (R-SEC-01). The currency is the company's base currency, set by the system; the draft reference is the document
/// id. A draft may be incomplete: the POST guards (reason code, at least one Open line, items Stocked and Active,
/// stock coverage, period open) run at posting in step 8.
/// </summary>
[CommandRules("R-DOC-01", "R-INV-02", "D-40", "D-76")]
[CommandAudits("Document", "DocumentLine", "InventoryAdjustment")]
[CommandEvents("INVENTORY_ADJUSTMENT_CREATED")]
[CommandErrors("document_date_required", "date_out_of_range", "line_number_required", "line_quantity_required", "stock_status_required", "company_required", "external_reference_too_long", "line_number_not_positive", "line_number_duplicate", "line_item_required", "line_quantity_zero", "line_entered_unit_cost_negative", "line_entered_unit_cost_precision", "value_out_of_range", "line_limit_exceeded", "company_unknown", "warehouse_unknown", "warehouse_other_company", "line_item_unknown", "line_warehouse_required", "line_warehouse_unknown", "line_warehouse_other_company", "line_lot_unknown", "line_lot_other_item", "quantity_precision", "company_not_active", "warehouse_not_active", "item_not_active")]
[CommandTransition("INVENTORY_ADJUSTMENT", "Draft", "Draft")]
[Command("INVENTORY_ADJUSTMENT.CREATE")]
[ScopeKinds(ScopeKind.Company)]
public sealed record CreateInventoryAdjustment(
    Guid CompanyId,
    [property: RequiredMember] BusinessDate? DocumentDate,
    ReasonCode? ReasonCode = null,
    Guid? WarehouseId = null,
    string? ExternalReference = null,
    BusinessDate? PostingDate = null,
    IReadOnlyList<InventoryAdjustmentLineInput>? Lines = null) : ICommand<InventoryAdjustmentView>, IScopedRequest
{
    public RequestScope Scope => RequestScope.ForCompany(CompanyId);
}

/// <summary>
/// INVENTORY_ADJUSTMENT.UPDATE (step 7 brief): the whole draft on its current version (R-DOC-02, R-API-02). Lines
/// are matched by line number: a new number inserts, an existing one updates, a line left out becomes Cancelled,
/// a cancelled number given again reopens the line with the new values; nothing is deleted. Id from the route; the
/// scope from the record.
/// </summary>
[CommandRules("R-DOC-02", "R-API-02", "R-INV-02", "R-DOC-01", "D-76")]
[CommandAudits("Document", "DocumentLine", "InventoryAdjustment")]
[CommandEvents("INVENTORY_ADJUSTMENT_UPDATED")]
[CommandErrors("document_date_required", "date_out_of_range", "line_number_required", "line_quantity_required", "stock_status_required", "external_reference_too_long", "line_number_not_positive", "line_number_duplicate", "line_item_required", "line_quantity_zero", "line_entered_unit_cost_negative", "line_entered_unit_cost_precision", "value_out_of_range", "line_limit_exceeded", "inventory_adjustment_not_found", "version_stale", "document_not_draft", "warehouse_unknown", "warehouse_other_company", "line_item_unknown", "line_warehouse_required", "line_warehouse_unknown", "line_warehouse_other_company", "line_lot_unknown", "line_lot_other_item", "quantity_precision", "warehouse_not_active", "item_not_active")]
[CommandTransition("INVENTORY_ADJUSTMENT", "Draft", "Draft")]
[Command("INVENTORY_ADJUSTMENT.UPDATE")]
[ScopeKinds(ScopeKind.Company)]
public sealed record UpdateInventoryAdjustment(
    Guid Id,
    long ExpectedVersion,
    [property: RequiredMember] BusinessDate? DocumentDate,
    ReasonCode? ReasonCode = null,
    Guid? WarehouseId = null,
    string? ExternalReference = null,
    BusinessDate? PostingDate = null,
    IReadOnlyList<InventoryAdjustmentLineInput>? Lines = null) : ICommand<InventoryAdjustmentView>, IVersionedCommand;

/// <summary>INVENTORY_ADJUSTMENT.DISCARD (step 7 brief): Draft to Discarded on the current version; the row stays (R-DOC-06).</summary>
[CommandRules("R-DOC-01", "R-DOC-06", "R-API-02")]
[CommandAudits("Document")]
[CommandEvents("INVENTORY_ADJUSTMENT_DISCARDED")]
[CommandErrors("inventory_adjustment_not_found", "version_stale", "transition_not_allowed")]
[CommandTransition("INVENTORY_ADJUSTMENT", "Draft", "Discarded")]
[Command("INVENTORY_ADJUSTMENT.DISCARD")]
[ScopeKinds(ScopeKind.Company)]
public sealed record DiscardInventoryAdjustment(Guid Id, long ExpectedVersion) : ICommand<InventoryAdjustmentView>, IVersionedCommand;

/// <summary>
/// INVENTORY_ADJUSTMENT.POST (step 8 brief; Sensitive permission): Draft to Posted on the current version. In one
/// transaction the posting service writes the inventory entries, the balanced journal entry, the cache updates,
/// the audit events and INVENTORY_ADJUSTED, or nothing (R-LED-05, R-LED-07). The guards of the state machine run
/// first (R-DOC-01, R-INV-05), the period check after the company row lock (R-LED-04, P6-1: Open posts, SoftClosed only
/// with FISCAL_PERIOD.POST_SOFT_CLOSED in the document's company, P6-8), the stock and cost checks after their rows are
/// locked (R-INV-03, R-LED-08).
/// With the company's four-eyes setting of this document type on, the user who created the document or last changed it is refused (R-SEC-03, D-62).
/// </summary>
[CommandRules("R-LED-05", "R-LED-08", "R-INV-03", "R-INV-05", "R-PP-02", "R-LED-04", "R-DOC-01", "R-DOC-07", "R-DOC-08", "D-69", "D-76", "RR-67", "R-SEC-03")]
[CommandAudits("Document", "DocumentLine")]
[CommandEvents("INVENTORY_ADJUSTED")]
[CommandErrors("number_already_issued", "inventory_adjustment_not_found", "version_stale", "transition_not_allowed", "four_eyes_required", "no_open_lines", "reason_code_required", "item_not_stocked", "item_not_active", "lot_required", "lot_not_allowed", "lot_not_of_item", "posting_date_required", "fiscal_period_not_found", "fiscal_period_not_open", "fiscal_period_soft_closed", "entered_unit_cost_on_outbound", "entered_unit_cost_required", "document_currency_not_base_currency", "stock_insufficient", "posting_rule_missing", "posting_rule_account_not_active", "amount_out_of_range", "number_series_missing", "company_not_active", "warehouse_not_active", "line_unit_not_base_unit")]
[CommandTransition("INVENTORY_ADJUSTMENT", "Draft", "Posted")]
[Command("INVENTORY_ADJUSTMENT.POST")]
[ScopeKinds(ScopeKind.Company)]
public sealed record PostInventoryAdjustment(Guid Id, long ExpectedVersion) : ICommand<InventoryAdjustmentView>, IVersionedCommand;

/// <summary>
/// INVENTORY_ADJUSTMENT.REVERSE (Sensitive permission; D-56, D-74): Posted to Reversed on the current version, the whole
/// document and once. The posting date is the reversal's own: not before the original posting date and in a period that
/// takes postings (R-LED-04). In one transaction the posting service writes one opposite inventory entry per posted line and,
/// when one of them has a cost, one reversing journal entry on the accounts of the original lines (R-LED-01, R-PP-03), or
/// nothing. The document keeps its number and its lines keep their costs. The reason holds 1 to 500 characters after trimming.
/// </summary>
[CommandRules("R-LED-01", "R-LED-04", "R-LED-05", "R-LED-08", "R-INV-03", "R-INV-04", "R-INV-07", "R-INV-09", "R-PP-03", "R-DOC-01", "R-DOC-07", "R-DOC-08", "D-56", "D-74", "D-76")]
[CommandAudits("Document")]
[CommandEvents("INVENTORY_ADJUSTMENT_REVERSED")]
[CommandErrors("number_already_issued", "date_out_of_range", "reason_required", "reason_too_long", "inventory_adjustment_not_found", "version_stale", "transition_not_allowed", "posting_date_required", "reversal_date_before_original", "company_not_active", "item_not_active", "warehouse_not_active", "fiscal_period_not_found", "fiscal_period_not_open", "fiscal_period_soft_closed", "stock_insufficient", "reversal_without_original_accounts", "account_inactive", "number_series_missing", "amount_out_of_range")]
[CommandTransition("INVENTORY_ADJUSTMENT", "Posted", "Reversed")]
[Command("INVENTORY_ADJUSTMENT.REVERSE")]
[ScopeKinds(ScopeKind.Company)]
public sealed record ReverseInventoryAdjustment(Guid Id, long ExpectedVersion, BusinessDate? PostingDate = null, string? Reason = null) : ICommand<InventoryAdjustmentView>, IVersionedCommand;

/// <summary>A line of an inventory adjustment as the API returns it; quantities and costs travel as strings (D-37).</summary>
public sealed record InventoryAdjustmentLineView(
    Guid Id,
    int LineNumber,
    LineStatus LineStatus,
    Guid ItemId,
    string Description,
    decimal Quantity,
    UnitCode UnitCode,
    decimal QuantityBase,
    Guid WarehouseId,
    StockStatus StockStatus,
    decimal? EnteredUnitCost,
    decimal? UnitCost,
    decimal? CostAmount,
    long Version,
    Guid? LotId);

/// <summary>
/// An inventory adjustment with its header, its reason code and its non-Cancelled lines, as every command and the
/// read return it. The document number is empty until posting assigns it (number on post); the reason and the three
/// reversal fields are empty until REVERSE sets them (D-74); the version is the ETag (R-API-02).
/// </summary>
public sealed record InventoryAdjustmentView(
    Guid Id,
    Guid CompanyId,
    string DocumentType,
    DocumentStatus Status,
    string? DocumentNumber,
    string DraftReference,
    BusinessDate DocumentDate,
    BusinessDate? PostingDate,
    CurrencyCode Currency,
    Guid? WarehouseId,
    string? ExternalReference,
    ReasonCode? ReasonCode,
    DateTimeOffset? PostedAt,
    Guid? PostedBy,
    string? Reason,
    DateTimeOffset? ReversedAt,
    Guid? ReversedBy,
    BusinessDate? ReversalPostingDate,
    long Version,
    IReadOnlyList<InventoryAdjustmentLineView> Lines) : IVersionedResult;

/// <summary>GET /v1/kernel/companies/{companyId}/inventory-adjustments/{id} (INVENTORY_ADJUSTMENT.READ, D-47): the scope is the company in the route, checked before anything is loaded.</summary>
[Query("INVENTORY_ADJUSTMENT.READ")]
[ScopeKinds(ScopeKind.Company)]
public sealed record GetInventoryAdjustment(Guid CompanyId, Guid Id) : IQuery<InventoryAdjustmentView>, IScopedRequest
{
    public RequestScope Scope => RequestScope.ForCompany(CompanyId);
}

public static class DocumentRoutes
{
    public const string InventoryAdjustments = "/v1/kernel/inventory-adjustments";
    public const string InventoryAdjustmentUpdate = "/v1/kernel/inventory-adjustments/{id}/update";
    public const string InventoryAdjustmentDiscard = "/v1/kernel/inventory-adjustments/{id}/discard";
    public const string InventoryAdjustmentPost = "/v1/kernel/inventory-adjustments/{id}/post";
    public const string InventoryAdjustmentReverse = "/v1/kernel/inventory-adjustments/{id}/reverse";
    public const string InventoryAdjustment = "/v1/kernel/companies/{companyId}/inventory-adjustments/{id}";

    public const string StockStatusChanges = "/v1/kernel/stock-status-changes";
    public const string StockStatusChangeUpdate = "/v1/kernel/stock-status-changes/{id}/update";
    public const string StockStatusChangeDiscard = "/v1/kernel/stock-status-changes/{id}/discard";
    public const string StockStatusChangePost = "/v1/kernel/stock-status-changes/{id}/post";
    public const string StockStatusChangeReverse = "/v1/kernel/stock-status-changes/{id}/reverse";
    public const string StockStatusChange = "/v1/kernel/companies/{companyId}/stock-status-changes/{id}";

    public const string ManualJournals = "/v1/kernel/manual-journals";
    public const string ManualJournalUpdate = "/v1/kernel/manual-journals/{id}/update";
    public const string ManualJournalDiscard = "/v1/kernel/manual-journals/{id}/discard";
    public const string ManualJournalPost = "/v1/kernel/manual-journals/{id}/post";
    public const string ManualJournalReverse = "/v1/kernel/manual-journals/{id}/reverse";
    public const string ManualJournal = "/v1/kernel/companies/{companyId}/manual-journals/{id}";

    /// <summary>The command routes the composition root maps through the kernel pipeline (brief, API conventions).</summary>
    public static IReadOnlyList<ICommandRoute> Commands { get; } =
    [
        new CommandRoute<CreateInventoryAdjustment, InventoryAdjustmentView>(InventoryAdjustments),
        new CommandRoute<UpdateInventoryAdjustment, InventoryAdjustmentView>(InventoryAdjustmentUpdate),
        new CommandRoute<DiscardInventoryAdjustment, InventoryAdjustmentView>(InventoryAdjustmentDiscard),
        new CommandRoute<PostInventoryAdjustment, InventoryAdjustmentView>(InventoryAdjustmentPost),
        new CommandRoute<ReverseInventoryAdjustment, InventoryAdjustmentView>(InventoryAdjustmentReverse),
        new CommandRoute<CreateStockStatusChange, StockStatusChangeView>(StockStatusChanges),
        new CommandRoute<UpdateStockStatusChange, StockStatusChangeView>(StockStatusChangeUpdate),
        new CommandRoute<DiscardStockStatusChange, StockStatusChangeView>(StockStatusChangeDiscard),
        new CommandRoute<PostStockStatusChange, StockStatusChangeView>(StockStatusChangePost),
        new CommandRoute<ReverseStockStatusChange, StockStatusChangeView>(StockStatusChangeReverse),
        new CommandRoute<CreateManualJournal, ManualJournalView>(ManualJournals),
        new CommandRoute<UpdateManualJournal, ManualJournalView>(ManualJournalUpdate),
        new CommandRoute<DiscardManualJournal, ManualJournalView>(ManualJournalDiscard),
        new CommandRoute<PostManualJournal, ManualJournalView>(ManualJournalPost),
        new CommandRoute<ReverseManualJournal, ManualJournalView>(ManualJournalReverse),
    ];
}
