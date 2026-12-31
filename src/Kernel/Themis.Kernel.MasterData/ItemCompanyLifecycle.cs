using System.Globalization;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.MasterData;
using Themis.Kernel.Contracts.Messaging;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.MasterData;

/// <summary>The company row lock an ItemCompany lifecycle command takes after its own versioned update (P7-1, P7-2).</summary>
internal enum ItemCompanyCompanyLock
{
    /// <summary>BLOCK and DEACTIVATE: the company row FOR UPDATE, so a posting holding it FOR SHARE finishes first (RR-67).</summary>
    ForUpdate,

    /// <summary>UNBLOCK and REACTIVATE: the company row FOR SHARE, as a posting holds it, before the D-71 check (RR-145).</summary>
    ForShare,
}

/// <summary>
/// The shared order of the ITEM_COMPANY lifecycle commands (milestone 2 step 7a; P7-1, P7-2, P7-12), the pattern of the
/// organisation's lifecycle helper copied here because MasterData cannot reference Organisation (D-26): load, check the
/// version and the state (R-API-02, R-DOC-01), the plain versioned UPDATE of status and version (lock class 1; never
/// SELECT ... FOR UPDATE and never a column of a unique or referenced key, so a posting's foreign-key KEY SHARE on the row
/// passes it), the company row lock (class 1b), the guards in their own statements after the locks, the seam, then one audit
/// event and one generated event for the changed row (R-AUD-01, D-44, D-50).
/// </summary>
internal static class ItemCompanyLifecycle
{
    public const string TypeCode = "ITEM_COMPANY";
    public const string Entity = "ItemCompany";
    public const string NotFound = "item_company_not_found";
    public const string VersionStale = "version_stale";
    public const string TransitionNotAllowed = "transition_not_allowed";
    public const string RuleGuard = "R-DOC-01";

    public static async Task<Result<ItemCompanyRow>> TransitionAsync(
        Guid id,
        long expectedVersion,
        string verb,
        IReadOnlyList<MasterDataStatus> from,
        MasterDataStatus to,
        ItemCompanyCompanyLock companyLock,
        IItemCompanyLifecycleSeam seam,
        ICommandContext context,
        Func<ItemCompanyRow, CancellationToken, Task<IReadOnlyList<Error>>>? guards,
        string? reason,
        CancellationToken cancellationToken)
    {
        IUnitOfWork unitOfWork = context.UnitOfWork;
        ItemCompanyRow? before = await ItemStore.FindItemCompanyAsync(unitOfWork, id, companyId: null, cancellationToken);
        if (before is null)
        {
            return Error.NotFound(NotFound, $"ItemCompany row {id} does not exist.");
        }

        // R-API-02: the version in If-Match must be the row's own, never the item's (P7-4).
        if (before.Version != expectedVersion)
        {
            return Error.PreconditionFailed(VersionStale, $"ItemCompany row {id} is at version {before.Version}, not {expectedVersion}.");
        }

        // R-DOC-01: only the listed transitions of the master data lifecycle (Specification, State machines, part 1).
        if (!from.Contains(before.Status))
        {
            return Error.Rule(RuleGuard, TransitionNotAllowed, $"{TypeCode}.{verb} is not allowed on the row of item {before.ItemId} in {before.Status}.");
        }

        // Lock class 1 (P7-1, R-LED-08): the plain versioned UPDATE of status and version; 0 rows means a change since the read.
        ItemCompanyRow after = before with { Status = to, Version = expectedVersion + 1 };
        if (await ItemStore.UpdateItemCompanyStatusAsync(unitOfWork, after, expectedVersion, context.Now, context.Principal.UserId, cancellationToken) != 1)
        {
            return Error.PreconditionFailed(VersionStale, $"ItemCompany row {id} changed since version {expectedVersion} was read.");
        }

        // Lock class 1b (P7-1, P7-2): BLOCK and DEACTIVATE take the company row FOR UPDATE, so a posting in flight commits first and
        // a later one reads the new status after its own company row lock (RR-67); UNBLOCK and REACTIVATE take it FOR SHARE, so no
        // posting profile rule change (FOR UPDATE) can cross their completeness check (RR-145, D-71).
        if (companyLock == ItemCompanyCompanyLock.ForUpdate)
        {
            await ItemStore.LockCompanyForUpdateAsync(unitOfWork, after.CompanyId, cancellationToken);
        }
        else if (!await ItemStore.LockCompanyForShareAsync(unitOfWork, after.CompanyId, cancellationToken))
        {
            throw new InvalidOperationException($"Company {after.CompanyId} has no row to lock; the ItemCompany row references it.");
        }

        if (guards is not null)
        {
            IReadOnlyList<Error> errors = await guards(after, cancellationToken);
            if (errors.Count > 0)
            {
                return Result<ItemCompanyRow>.Failure(errors);
            }
        }

        await seam.AfterLocksAsync(verb, id, cancellationToken);

        Dictionary<string, FieldChange> changes = new(ItemAudit.ItemCompanyLifecycleChanges(before, after), StringComparer.Ordinal);
        object payload = after;
        if (reason is not null)
        {
            // D-69 (P7-8): the reason has no column; it is recorded in the audit event's changes and in the BLOCKED payload.
            changes["reason"] = new FieldChange(null, reason);
            payload = new ItemCompanyBlockedPayload(after.Id, after.ItemId, after.CompanyId, after.Status, after.ItemPostingGroup, after.TaxClass, after.CostingMethod, after.SalesAllowed, after.PurchaseAllowed, after.DefaultWarehouseId, after.DefaultPurchaseUnit, after.ReorderPoint, after.ReorderQuantity, after.SafetyStock, after.LeadTimeDays, after.PreferredSupplierRoleId, after.Version, reason);
        }

        // R-AUD-01, D-44, D-50: one audit event and one event for the changed row, with its company in the envelope.
        context.Audit.Record(Entity, after.Id, changes);
        context.Outbox.Publish(EventNames.Generated(TypeCode, verb), EventNames.DefaultSchemaVersion, TypeCode, after.Id, after.CompanyId, payload);
        return after;
    }

    /// <summary>
    /// R-PP-05 (P7-2, RR-145; D-71, P5-17): the row's group becomes active again, so the profile must stay complete for every role
    /// the item's type makes count. The type and the group are read in a statement after the company row lock.
    /// </summary>
    public static async Task<IReadOnlyList<Error>> ActivationCheckAsync(IPostingProfileCompleteness completeness, IUnitOfWork unitOfWork, ItemCompanyRow row, CancellationToken cancellationToken)
    {
        (ItemType itemType, Code group) = await ItemStore.ActivationDataAsync(unitOfWork, row.Id, cancellationToken);
        IReadOnlyList<PostingProfileGap> gaps = await completeness.FindGapsAsync(unitOfWork, row.CompanyId, new PendingItemActivation(group, itemType), cancellationToken);
        return gaps.Count == 0 ? [] : [PostingProfileIncomplete.For(gaps, $"Activating the row of item {row.ItemId} in item posting group {group}")];
    }

    /// <summary>The ITEM_COMPANY_BLOCKED payload: the row with the reason, which has no column of its own (D-69).</summary>
    internal sealed record ItemCompanyBlockedPayload(Guid Id, Guid ItemId, Guid CompanyId, MasterDataStatus Status, Code ItemPostingGroup, TaxClass TaxClass, CostingMethod CostingMethod, bool SalesAllowed, bool PurchaseAllowed, Guid? DefaultWarehouseId, UnitCode? DefaultPurchaseUnit, decimal? ReorderPoint, decimal? ReorderQuantity, decimal? SafetyStock, int? LeadTimeDays, Guid? PreferredSupplierRoleId, long Version, string Reason);
}

/// <summary>
/// The DEACTIVATE guards of Phase 0 for an ItemCompany row (milestone 2 step 7a, P7-5), the organisation's guards copied
/// for the row (D-26): each read in its own statement after the company row lock and rejected under R-DOC-01, naming at most
/// <see cref="MaxNamed"/> rows.
/// </summary>
internal static class ItemCompanyDeactivationGuards
{
    public const int MaxNamed = 10;
    public const string StockOnHand = "stock_on_hand";
    public const string OpenDocuments = "open_documents";

    /// <summary>stock_on_hand: any stock_balance row of the item in the company whose on-hand or reserved quantity is not zero, in any warehouse, status and lot.</summary>
    public static async Task<Error?> StockOnHandAsync(IUnitOfWork unitOfWork, ItemCompanyRow row, CancellationToken cancellationToken)
    {
        IReadOnlyList<(string Text, long Total)> rows = await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            $"""
            SELECT concat('warehouse ', w.code, ', ', b.stock_status, ': on hand ', trim_scale(b.on_hand_base), ', reserved ', trim_scale(b.reserved_base)), count(*) OVER ()
            FROM kernel.stock_balance b
            JOIN kernel.warehouse w ON w.id = b.warehouse_id
            WHERE b.company_id = @company AND b.item_id = @item AND (b.on_hand_base <> 0 OR b.reserved_base <> 0)
            ORDER BY w.code, b.stock_status
            LIMIT {MaxNamed}
            """,
            new Dictionary<string, object?> { ["company"] = row.CompanyId, ["item"] = row.ItemId },
            reader => (reader.GetString(0), reader.GetInt64(1)),
            cancellationToken);
        return rows.Count == 0 ? null : Named(StockOnHand, $"The row of item {row.ItemId} cannot be deactivated while stock is on hand or reserved", rows);
    }

    /// <summary>open_documents: a Draft INVENTORY_ADJUSTMENT or STOCK_STATUS_CHANGE (P10-13) of the company with a line on the item that is not Cancelled.</summary>
    public static async Task<Error?> OpenDocumentsAsync(IUnitOfWork unitOfWork, ItemCompanyRow row, CancellationToken cancellationToken)
    {
        IReadOnlyList<(string Text, long Total)> rows = await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            $"""
            SELECT concat(d.document_type, ' ', d.draft_reference), count(*) OVER ()
            FROM kernel.document d
            WHERE d.company_id = @company AND d.status = 'Draft' AND d.document_type IN ('INVENTORY_ADJUSTMENT', 'STOCK_STATUS_CHANGE')
              AND EXISTS (SELECT 1 FROM kernel.document_line l WHERE l.document_id = d.id AND l.item_id = @item AND l.line_status <> 'Cancelled')
            ORDER BY d.draft_reference
            LIMIT {MaxNamed}
            """,
            new Dictionary<string, object?> { ["company"] = row.CompanyId, ["item"] = row.ItemId },
            reader => (reader.GetString(0), reader.GetInt64(1)),
            cancellationToken);
        return rows.Count == 0 ? null : Named(OpenDocuments, $"The row of item {row.ItemId} cannot be deactivated while Draft documents reference it", rows);
    }

    private static Error Named(string code, string message, IReadOnlyList<(string Text, long Total)> rows)
    {
        long total = rows[0].Total;
        string more = total > rows.Count ? $" and {total - rows.Count} more" : string.Empty;
        Dictionary<string, string> details = new(StringComparer.Ordinal) { ["count"] = total.ToString(CultureInfo.InvariantCulture) };
        return Error.Rule(ItemCompanyLifecycle.RuleGuard, code, $"{message}: {string.Join("; ", rows.Select(row => row.Text))}{more} (R-DOC-01).", details);
    }
}

/// <summary>
/// A test seam (milestone 2 step 7a; docs/development/test-seams.md): every ITEM_COMPANY lifecycle command calls it once after
/// its locks (its versioned update and the company row lock) and its guards, before its audit and outbox writes, so the race tests can hold the command
/// while a posting or a posting profile rule command waits. Since milestone 2 step 7b ITEM_COMPANY.CREATE calls it after its
/// item and company row locks and its D-71 check (verb CREATE), and ITEM_COMPANY.UPDATE after its company row lock and its D-71
/// check when the group changes on an Active row, and since milestone 3 step 2 also when it holds the item row or an item unit row
/// FOR SHARE (verb UPDATE). Internal to the master data capability; the production
/// registration does nothing.
/// </summary>
internal interface IItemCompanyLifecycleSeam
{
    Task AfterLocksAsync(string verb, Guid itemCompanyId, CancellationToken cancellationToken);
}

/// <summary>The production seam: nothing happens between the guards and the writes.</summary>
internal sealed class NoItemCompanyLifecycleSeam : IItemCompanyLifecycleSeam
{
    public Task AfterLocksAsync(string verb, Guid itemCompanyId, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>ITEM_COMPANY.BLOCK (milestone 2 step 7a; P7-1, P7-8): Active to Blocked; the class 1 update, then the company row FOR UPDATE.</summary>
internal sealed class BlockItemCompanyHandler : ICommandHandler<BlockItemCompany, ItemCompanyRow>
{
    private readonly IItemCompanyLifecycleSeam _seam;

    public BlockItemCompanyHandler(IItemCompanyLifecycleSeam seam)
    {
        _seam = seam;
    }

    public Task<Result<ItemCompanyRow>> HandleAsync(BlockItemCompany command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        return ItemCompanyLifecycle.TransitionAsync(command.Id, command.ExpectedVersion, "BLOCK", [MasterDataStatus.Active], MasterDataStatus.Blocked, ItemCompanyCompanyLock.ForUpdate, _seam, context, guards: null, command.Reason!.Trim(), cancellationToken);
    }
}

/// <summary>ITEM_COMPANY.UNBLOCK (milestone 2 step 7a; P7-2, RR-145): Blocked to Active; the class 1 update, the company row FOR SHARE, then the D-71 check.</summary>
internal sealed class UnblockItemCompanyHandler : ICommandHandler<UnblockItemCompany, ItemCompanyRow>
{
    private readonly IItemCompanyLifecycleSeam _seam;
    private readonly IPostingProfileCompleteness _completeness;

    public UnblockItemCompanyHandler(IItemCompanyLifecycleSeam seam, IPostingProfileCompleteness completeness)
    {
        _seam = seam;
        _completeness = completeness;
    }

    public Task<Result<ItemCompanyRow>> HandleAsync(UnblockItemCompany command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        return ItemCompanyLifecycle.TransitionAsync(command.Id, command.ExpectedVersion, "UNBLOCK", [MasterDataStatus.Blocked], MasterDataStatus.Active, ItemCompanyCompanyLock.ForShare, _seam, context,
            (row, ct) => ItemCompanyLifecycle.ActivationCheckAsync(_completeness, context.UnitOfWork, row, ct), reason: null, cancellationToken);
    }
}

/// <summary>
/// ITEM_COMPANY.DEACTIVATE (milestone 2 step 7a; P7-1, P7-5): Active or Blocked to Inactive; the class 1 update, the company row
/// FOR UPDATE, then stock_on_hand and open_documents, each in its own statement. Every failing guard is reported.
/// </summary>
internal sealed class DeactivateItemCompanyHandler : ICommandHandler<DeactivateItemCompany, ItemCompanyRow>
{
    private readonly IItemCompanyLifecycleSeam _seam;

    public DeactivateItemCompanyHandler(IItemCompanyLifecycleSeam seam)
    {
        _seam = seam;
    }

    public Task<Result<ItemCompanyRow>> HandleAsync(DeactivateItemCompany command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        return ItemCompanyLifecycle.TransitionAsync(command.Id, command.ExpectedVersion, "DEACTIVATE", [MasterDataStatus.Active, MasterDataStatus.Blocked], MasterDataStatus.Inactive, ItemCompanyCompanyLock.ForUpdate, _seam, context,
            GuardsAsync, reason: null, cancellationToken);

        async Task<IReadOnlyList<Error>> GuardsAsync(ItemCompanyRow row, CancellationToken ct)
        {
            List<Error> errors = [];
            if (await ItemCompanyDeactivationGuards.StockOnHandAsync(context.UnitOfWork, row, ct) is { } stock)
            {
                errors.Add(stock);
            }

            if (await ItemCompanyDeactivationGuards.OpenDocumentsAsync(context.UnitOfWork, row, ct) is { } drafts)
            {
                errors.Add(drafts);
            }

            return errors;
        }
    }
}

/// <summary>ITEM_COMPANY.REACTIVATE (milestone 2 step 7a; P7-2, RR-145): Inactive to Active; the class 1 update, the company row FOR SHARE, then the D-71 check.</summary>
internal sealed class ReactivateItemCompanyHandler : ICommandHandler<ReactivateItemCompany, ItemCompanyRow>
{
    private readonly IItemCompanyLifecycleSeam _seam;
    private readonly IPostingProfileCompleteness _completeness;

    public ReactivateItemCompanyHandler(IItemCompanyLifecycleSeam seam, IPostingProfileCompleteness completeness)
    {
        _seam = seam;
        _completeness = completeness;
    }

    public Task<Result<ItemCompanyRow>> HandleAsync(ReactivateItemCompany command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        return ItemCompanyLifecycle.TransitionAsync(command.Id, command.ExpectedVersion, "REACTIVATE", [MasterDataStatus.Inactive], MasterDataStatus.Active, ItemCompanyCompanyLock.ForShare, _seam, context,
            (row, ct) => ItemCompanyLifecycle.ActivationCheckAsync(_completeness, context.UnitOfWork, row, ct), reason: null, cancellationToken);
    }
}

/// <summary>ITEM_COMPANY.BLOCK's reason (D-69, P7-8): required, at most 500 characters, 400 before the transaction; the organisation's rule copied (D-26).</summary>
internal sealed class BlockItemCompanyValidator : ICommandValidator<BlockItemCompany>
{
    public const int ReasonMaxLength = 500;

    public IEnumerable<Error> Validate(BlockItemCompany command)
    {
        ArgumentNullException.ThrowIfNull(command);
        Dictionary<string, string> field = new(StringComparer.Ordinal) { ["field"] = "reason" };
        if (string.IsNullOrWhiteSpace(command.Reason))
        {
            yield return Error.Validation("reason_required", "Blocking an item in a company needs a reason.", details: field);
        }
        else if (command.Reason.Trim().Length > ReasonMaxLength)
        {
            yield return Error.Validation("reason_too_long", $"The reason holds at most {ReasonMaxLength} characters.", details: field);
        }
    }
}

/// <summary>The scope of an ITEM_COMPANY command (Build Brief, Authorisation): the row's company, read from the row; a missing row is 404.</summary>
internal sealed class ItemCompanyScopeResolver :
    IScopeResolver<BlockItemCompany>,
    IScopeResolver<UnblockItemCompany>,
    IScopeResolver<DeactivateItemCompany>,
    IScopeResolver<ReactivateItemCompany>,
    IScopeResolver<UpdateItemCompany>
{
    public Task<Result<RequestScope>> ResolveAsync(BlockItemCompany request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) => ResolveAsync(NotNull(request).Id, unitOfWork, cancellationToken);

    public Task<Result<RequestScope>> ResolveAsync(UnblockItemCompany request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) => ResolveAsync(NotNull(request).Id, unitOfWork, cancellationToken);

    public Task<Result<RequestScope>> ResolveAsync(DeactivateItemCompany request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) => ResolveAsync(NotNull(request).Id, unitOfWork, cancellationToken);

    public Task<Result<RequestScope>> ResolveAsync(ReactivateItemCompany request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) => ResolveAsync(NotNull(request).Id, unitOfWork, cancellationToken);

    public Task<Result<RequestScope>> ResolveAsync(UpdateItemCompany request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) => ResolveAsync(NotNull(request).Id, unitOfWork, cancellationToken);

    private static T NotNull<T>(T request)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(request);
        return request;
    }

    private static async Task<Result<RequestScope>> ResolveAsync(Guid id, IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        ItemCompanyRow? row = await ItemStore.FindItemCompanyAsync(unitOfWork, id, companyId: null, cancellationToken);
        return row is null ? Error.NotFound(ItemCompanyLifecycle.NotFound, $"ItemCompany row {id} does not exist.") : RequestScope.ForCompany(row.CompanyId);
    }
}

/// <summary>GET one ItemCompany row in a company (ITEM_COMPANY.READ, P7-4): a row of another company is 404; the ETag carries the row's version.</summary>
internal sealed class GetItemCompanyHandler : IQueryHandler<GetItemCompany, ItemCompanyRow>
{
    public async Task<Result<ItemCompanyRow>> HandleAsync(GetItemCompany query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        ItemCompanyRow? row = await ItemStore.FindItemCompanyAsync(context.UnitOfWork, query.Id, query.CompanyId, cancellationToken);
        return row is null ? Error.NotFound(ItemCompanyLifecycle.NotFound, $"ItemCompany row {query.Id} does not exist in company {query.CompanyId}.") : row;
    }
}
