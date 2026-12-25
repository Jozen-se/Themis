using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Contracts.Documents;

/// <summary>Why stock changes status (D-75; Phase 0 Specification, type-specific header fields): a fixed list with no posting effect.</summary>
public enum StockStatusReasonCode
{
    QualityHold,
    Damaged,
    Release,
    Other,
}

/// <summary>
/// One line of a stock status change draft as the client sends it (milestone 2 step 10, P10-3): the item (set up in the
/// document's company, D-43), a positive quantity in the item's base unit, the warehouse (the header's when left out), the status
/// the stock leaves and the status it enters, which is required and differs from the first. Lines are matched by line number,
/// positive and unique in the request.
/// </summary>
public sealed record StockStatusChangeLineInput(
    [property: RequiredMember] int? LineNumber,
    Guid ItemId,
    [property: RequiredMember] decimal? Quantity,
    Guid? WarehouseId = null,
    [property: RequiredMember] StockStatus? StockStatus = null,
    StockStatus? ToStockStatus = null,
    Guid? LotId = null);

/// <summary>
/// STOCK_STATUS_CHANGE.CREATE (milestone 2 step 10; D-75): a Draft for the company in the body, which is the command's scope
/// (R-SEC-01). The currency is the company's base currency, set by the system; the draft reference is the document id. The reason
/// code and the posting date may be empty until POST.
/// </summary>
[CommandRules("R-DOC-01", "R-INV-02", "D-40", "D-75", "D-76")]
[CommandAudits("Document", "DocumentLine", "StockStatusChange")]
[CommandEvents("STOCK_STATUS_CHANGE_CREATED")]
[CommandErrors("document_date_required", "date_out_of_range", "line_number_required", "line_quantity_required", "stock_status_required", "company_required", "external_reference_too_long", "line_number_not_positive", "line_number_duplicate", "line_item_required", "line_quantity_not_positive", "to_stock_status_required", "to_stock_status_same", "value_out_of_range", "line_limit_exceeded", "company_unknown", "warehouse_unknown", "warehouse_other_company", "line_item_unknown", "line_warehouse_required", "line_warehouse_unknown", "line_warehouse_other_company", "line_lot_unknown", "line_lot_other_item", "quantity_precision", "company_not_active", "warehouse_not_active", "item_not_active")]
[CommandTransition("STOCK_STATUS_CHANGE", "Draft", "Draft")]
[Command("STOCK_STATUS_CHANGE.CREATE")]
[ScopeKinds(ScopeKind.Company)]
public sealed record CreateStockStatusChange(
    Guid CompanyId,
    [property: RequiredMember] BusinessDate? DocumentDate,
    StockStatusReasonCode? ReasonCode = null,
    Guid? WarehouseId = null,
    string? ExternalReference = null,
    BusinessDate? PostingDate = null,
    IReadOnlyList<StockStatusChangeLineInput>? Lines = null) : ICommand<StockStatusChangeView>, IScopedRequest
{
    public RequestScope Scope => RequestScope.ForCompany(CompanyId);
}

/// <summary>
/// STOCK_STATUS_CHANGE.UPDATE (milestone 2 step 10): the whole draft on its current version (R-DOC-02, R-API-02). Lines are matched
/// by line number: a new number inserts, an existing one updates, a line left out becomes Cancelled, a cancelled number given again
/// reopens the line with the new values; nothing is deleted. Id from the route; the scope from the record.
/// </summary>
[CommandRules("R-DOC-02", "R-API-02", "R-INV-02", "R-DOC-01", "D-75", "D-76")]
[CommandAudits("Document", "DocumentLine", "StockStatusChange")]
[CommandEvents("STOCK_STATUS_CHANGE_UPDATED")]
[CommandErrors("document_date_required", "date_out_of_range", "line_number_required", "line_quantity_required", "stock_status_required", "external_reference_too_long", "line_number_not_positive", "line_number_duplicate", "line_item_required", "line_quantity_not_positive", "to_stock_status_required", "to_stock_status_same", "value_out_of_range", "line_limit_exceeded", "stock_status_change_not_found", "version_stale", "document_not_draft", "warehouse_unknown", "warehouse_other_company", "line_item_unknown", "line_warehouse_required", "line_warehouse_unknown", "line_warehouse_other_company", "line_lot_unknown", "line_lot_other_item", "quantity_precision", "warehouse_not_active", "item_not_active")]
[CommandTransition("STOCK_STATUS_CHANGE", "Draft", "Draft")]
[Command("STOCK_STATUS_CHANGE.UPDATE")]
[ScopeKinds(ScopeKind.Company)]
public sealed record UpdateStockStatusChange(
    Guid Id,
    long ExpectedVersion,
    [property: RequiredMember] BusinessDate? DocumentDate,
    StockStatusReasonCode? ReasonCode = null,
    Guid? WarehouseId = null,
    string? ExternalReference = null,
    BusinessDate? PostingDate = null,
    IReadOnlyList<StockStatusChangeLineInput>? Lines = null) : ICommand<StockStatusChangeView>, IVersionedCommand;

/// <summary>STOCK_STATUS_CHANGE.DISCARD (milestone 2 step 10): Draft to Discarded on the current version; the row stays (R-DOC-06).</summary>
[CommandRules("R-DOC-01", "R-DOC-06", "R-API-02")]
[CommandAudits("Document")]
[CommandEvents("STOCK_STATUS_CHANGE_DISCARDED")]
[CommandErrors("stock_status_change_not_found", "version_stale", "transition_not_allowed")]
[CommandTransition("STOCK_STATUS_CHANGE", "Draft", "Discarded")]
[Command("STOCK_STATUS_CHANGE.DISCARD")]
[ScopeKinds(ScopeKind.Company)]
public sealed record DiscardStockStatusChange(Guid Id, long ExpectedVersion) : ICommand<StockStatusChangeView>, IVersionedCommand;

/// <summary>
/// STOCK_STATUS_CHANGE.POST (milestone 2 step 10; R-INV-08, D-75): Draft to Posted on the current version. In one transaction the
/// posting service writes a StatusOut and a StatusIn inventory entry per line at cost 0, updates both stock balances, takes the
/// document's number and leaves the item's cost state and the general ledger as they are, or nothing happens (R-LED-05, R-LED-07).
/// Lines are worked in line number order: the status the stock leaves must hold the quantity (R-INV-03), and Available stock its
/// reservations (R-INV-04). A SoftClosed period needs FISCAL_PERIOD.POST_SOFT_CLOSED in the document's company (R-LED-04).
/// With the company's four-eyes setting of this document type on, the user who created the document or last changed it is refused (R-SEC-03, D-62).
/// </summary>
[CommandRules("R-INV-08", "R-LED-05", "R-LED-08", "R-INV-03", "R-INV-04", "R-LED-04", "R-DOC-01", "R-DOC-07", "R-DOC-08", "D-75", "D-76", "RR-67", "R-SEC-03")]
[CommandAudits("Document", "DocumentLine")]
[CommandEvents("STOCK_STATUS_CHANGED")]
[CommandErrors("number_already_issued", "stock_status_change_not_found", "version_stale", "transition_not_allowed", "four_eyes_required", "no_open_lines", "reason_code_required", "item_not_stocked", "item_not_active", "lot_required", "lot_not_allowed", "lot_not_of_item", "posting_date_required", "fiscal_period_not_found", "fiscal_period_not_open", "fiscal_period_soft_closed", "document_currency_not_base_currency", "stock_insufficient", "amount_out_of_range", "number_series_missing", "company_not_active", "warehouse_not_active", "line_unit_not_base_unit")]
[CommandTransition("STOCK_STATUS_CHANGE", "Draft", "Posted")]
[Command("STOCK_STATUS_CHANGE.POST")]
[ScopeKinds(ScopeKind.Company)]
public sealed record PostStockStatusChange(Guid Id, long ExpectedVersion) : ICommand<StockStatusChangeView>, IVersionedCommand;

/// <summary>
/// STOCK_STATUS_CHANGE.REVERSE (milestone 2 step 10; D-74, D-75): Posted to Reversed on the current version, the whole document and
/// once. The posting date is the reversal's own: not before the original posting date and in a period that takes postings
/// (R-LED-04). The lines are reversed in descending line number order, each with two inventory entries linked to the ones they
/// reverse (R-LED-01); a reversal is refused when the stock has since left a status it takes from. No number is taken. The reason
/// holds 1 to 500 characters after trimming.
/// </summary>
[CommandRules("R-LED-01", "R-LED-04", "R-LED-05", "R-LED-08", "R-INV-03", "R-INV-04", "R-INV-08", "R-DOC-01", "D-74", "D-75", "D-76")]
[CommandAudits("Document")]
[CommandEvents("STOCK_STATUS_CHANGE_REVERSED")]
[CommandErrors("date_out_of_range", "reason_required", "reason_too_long", "stock_status_change_not_found", "version_stale", "transition_not_allowed", "posting_date_required", "reversal_date_before_original", "company_not_active", "item_not_active", "warehouse_not_active", "fiscal_period_not_found", "fiscal_period_not_open", "fiscal_period_soft_closed", "stock_insufficient", "amount_out_of_range")]
[CommandTransition("STOCK_STATUS_CHANGE", "Posted", "Reversed")]
[Command("STOCK_STATUS_CHANGE.REVERSE")]
[ScopeKinds(ScopeKind.Company)]
public sealed record ReverseStockStatusChange(Guid Id, long ExpectedVersion, BusinessDate? PostingDate = null, string? Reason = null) : ICommand<StockStatusChangeView>, IVersionedCommand;

/// <summary>A line of a stock status change as the API returns it; quantities and costs travel as strings (D-37). Both costs are 0 once posted (R-INV-08).</summary>
public sealed record StockStatusChangeLineView(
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
    StockStatus ToStockStatus,
    decimal? UnitCost,
    decimal? CostAmount,
    long Version,
    Guid? LotId);

/// <summary>
/// A stock status change with its header, its reason code and its non-Cancelled lines, as every command and the read return it. The
/// document number is empty until posting assigns it; the reason and the three reversal fields are empty until REVERSE sets them
/// (D-74); the version is the ETag (R-API-02).
/// </summary>
public sealed record StockStatusChangeView(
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
    StockStatusReasonCode? ReasonCode,
    DateTimeOffset? PostedAt,
    Guid? PostedBy,
    string? Reason,
    DateTimeOffset? ReversedAt,
    Guid? ReversedBy,
    BusinessDate? ReversalPostingDate,
    long Version,
    IReadOnlyList<StockStatusChangeLineView> Lines) : IVersionedResult;

/// <summary>GET /v1/kernel/companies/{companyId}/stock-status-changes/{id} (STOCK_STATUS_CHANGE.READ, D-47): the scope is the company in the route, checked before anything is loaded.</summary>
[Query("STOCK_STATUS_CHANGE.READ")]
[ScopeKinds(ScopeKind.Company)]
public sealed record GetStockStatusChange(Guid CompanyId, Guid Id) : IQuery<StockStatusChangeView>, IScopedRequest
{
    public RequestScope Scope => RequestScope.ForCompany(CompanyId);
}
