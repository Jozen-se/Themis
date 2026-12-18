using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Contracts.MasterData;

/// <summary>
/// One ItemCompany row as the ITEM_COMPANY commands and ITEM_COMPANY.READ return it (milestone 2 step 7a, P7-4): the
/// item it belongs to, its company and its own version, which its ETag carries (R-API-02); the item's version never
/// stands for it.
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
/// no stock on hand or reserved of the item in the company in any warehouse, status and lot (stock_on_hand), and no Draft
/// inventory adjustment of the company with a line on the item (open_documents); each names at most 10 rows.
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
    public const string Block = "/v1/kernel/item-companies/{id}/block";
    public const string Unblock = "/v1/kernel/item-companies/{id}/unblock";
    public const string Deactivate = "/v1/kernel/item-companies/{id}/deactivate";
    public const string Reactivate = "/v1/kernel/item-companies/{id}/reactivate";

    /// <summary>The command routes the composition root maps through the kernel pipeline.</summary>
    public static IReadOnlyList<ICommandRoute> Commands { get; } =
    [
        new CommandRoute<BlockItemCompany, ItemCompanyRow>(Block),
        new CommandRoute<UnblockItemCompany, ItemCompanyRow>(Unblock),
        new CommandRoute<DeactivateItemCompany, ItemCompanyRow>(Deactivate),
        new CommandRoute<ReactivateItemCompany, ItemCompanyRow>(Reactivate),
    ];
}
