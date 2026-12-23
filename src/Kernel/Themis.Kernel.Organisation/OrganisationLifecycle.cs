using System.Globalization;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Messaging;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Organisation;

/// <summary>What the company row lock of a lifecycle command is, after its own versioned update (P7-1).</summary>
internal enum CompanyRowLock
{
    /// <summary>No company row lock: UNBLOCK and REACTIVATE of a warehouse, and the company commands, whose own row is the company row.</summary>
    None,

    /// <summary>Lock class 1b, the company row FOR UPDATE: BLOCK and DEACTIVATE, so a posting holding it FOR SHARE finishes first.</summary>
    ForUpdate,
}

/// <summary>
/// One kind of row the organisation lifecycle moves (milestone 2 step 7a, P7-12): how it is found, read, given a new status
/// and version, written by a plain versioned UPDATE of status and version, audited and published.
/// </summary>
internal interface ILifecycleSubject<TView, TStatus>
    where TStatus : struct, Enum
{
    string TypeCode { get; }

    string Entity { get; }

    string NotFoundCode { get; }

    Task<TView?> FindAsync(IUnitOfWork unitOfWork, Guid id, CancellationToken cancellationToken);

    Guid IdOf(TView view);

    Guid CompanyOf(TView view);

    long VersionOf(TView view);

    TStatus StatusOf(TView view);

    string Describe(TView view);

    TView With(TView view, TStatus status, long version);

    Task<int> UpdateStatusAsync(IUnitOfWork unitOfWork, TView after, long expectedVersion, DateTimeOffset now, UserId by, CancellationToken cancellationToken);

    IReadOnlyDictionary<string, FieldChange> Changes(TView before, TView after);

    /// <summary>The payload of the generated event when no reason is recorded (P8-5: a company event never carries the row object).</summary>
    object Payload(TView after);

    object BlockedPayload(TView after, string reason);
}

/// <summary>
/// The shared order of the warehouse and company lifecycle commands (milestone 2 step 7a; P7-1, P7-12): load, check the
/// version and the state (R-API-02, R-DOC-01), the plain versioned UPDATE of status and version (lock class 1; never
/// SELECT ... FOR UPDATE and never a column of a unique or referenced key, so a posting's foreign-key KEY SHARE passes it),
/// the company row FOR UPDATE where the command blocks or deactivates (class 1b), every guard in its own statement after
/// the locks, the seam, then one audit event and one generated event for the changed row (R-AUD-01, D-44, D-50). AccountLifecycle
/// stays as it is; MasterData copies this pattern for ItemCompany (D-26).
/// </summary>
internal static class OrganisationLifecycle
{
    public static async Task<Result<TView>> TransitionAsync<TView, TStatus>(
        ILifecycleSubject<TView, TStatus> subject,
        Guid id,
        long expectedVersion,
        string verb,
        IReadOnlyList<TStatus> from,
        TStatus to,
        CompanyRowLock companyLock,
        IOrganisationLifecycleSeam seam,
        ICommandContext context,
        Func<TView, CancellationToken, Task<IReadOnlyList<Error>>>? guards,
        string? reason,
        CancellationToken cancellationToken)
        where TView : class
        where TStatus : struct, Enum
    {
        IUnitOfWork unitOfWork = context.UnitOfWork;
        TView? before = await subject.FindAsync(unitOfWork, id, cancellationToken);
        if (before is null)
        {
            return Error.NotFound(subject.NotFoundCode, $"{subject.Entity} {id} does not exist.");
        }

        // R-API-02: the version in If-Match must be the row's.
        if (subject.VersionOf(before) != expectedVersion)
        {
            return Error.PreconditionFailed(OrganisationErrors.VersionStale, $"{subject.Entity} {id} is at version {subject.VersionOf(before)}, not {expectedVersion}.");
        }

        // R-DOC-01: only the listed transitions of the master data lifecycle (Specification, State machines, part 1).
        if (!from.Contains(subject.StatusOf(before)))
        {
            return Error.Rule(OrganisationErrors.RuleGuard, OrganisationErrors.TransitionNotAllowed, $"{subject.TypeCode}.{verb} is not allowed on {subject.Describe(before)} in {subject.StatusOf(before)}.");
        }

        // Lock class 1 (P7-1, R-LED-08): the plain versioned UPDATE of status and version; 0 rows means a change since the read.
        TView after = subject.With(before, to, expectedVersion + 1);
        if (await subject.UpdateStatusAsync(unitOfWork, after, expectedVersion, context.Now, context.Principal.UserId, cancellationToken) != 1)
        {
            return Error.PreconditionFailed(OrganisationErrors.VersionStale, $"{subject.Entity} {id} changed since version {expectedVersion} was read.");
        }

        // Lock class 1b (P7-1, RR-67): BLOCK and DEACTIVATE take the company row FOR UPDATE after their own row, so a posting that
        // holds it FOR SHARE commits first and a posting that comes later reads the new status after its own company row lock.
        if (companyLock == CompanyRowLock.ForUpdate)
        {
            await OrganisationStore.LockCompanyForUpdateAsync(unitOfWork, subject.CompanyOf(after), cancellationToken);
        }

        if (guards is not null)
        {
            IReadOnlyList<Error> errors = await guards(after, cancellationToken);
            if (errors.Count > 0)
            {
                return Result<TView>.Failure(errors);
            }
        }

        await seam.AfterLocksAsync(subject.TypeCode, verb, id, cancellationToken);

        Dictionary<string, FieldChange> changes = new(subject.Changes(before, after), StringComparer.Ordinal);
        object payload = subject.Payload(after);
        if (reason is not null)
        {
            // D-69 (P7-8): the reason has no column; it is recorded in the audit event's changes and in the BLOCKED payload.
            changes["reason"] = new FieldChange(null, reason);
            payload = subject.BlockedPayload(after, reason);
        }

        // R-AUD-01, D-44, D-50: one audit event and one event for the changed row, with the row's company in the envelope.
        context.Audit.Record(subject.Entity, subject.IdOf(after), changes);
        context.Outbox.Publish(EventNames.Generated(subject.TypeCode, verb), EventNames.DefaultSchemaVersion, subject.TypeCode, subject.IdOf(after), subject.CompanyOf(after), payload);
        return after;
    }
}

/// <summary>
/// The DEACTIVATE guards of Phase 0 (milestone 2 step 7a, P7-5), each read in its own statement after the company row lock
/// and rejected under R-DOC-01, naming at most <see cref="MaxNamed"/> rows. Open items and reservations are checked by the
/// modules that create them.
/// </summary>
internal static class DeactivationGuards
{
    public const int MaxNamed = 10;
    public const string StockOnHand = "stock_on_hand";
    public const string OpenDocuments = "open_documents";

    /// <summary>stock_on_hand: any stock_balance row of the company, or of one warehouse, whose on-hand or reserved quantity is not zero, in any status and lot.</summary>
    public static async Task<Error?> StockOnHandAsync(IUnitOfWork unitOfWork, Guid companyId, Guid? warehouseId, string what, CancellationToken cancellationToken)
    {
        string ofWarehouse = warehouseId is null ? string.Empty : " AND b.warehouse_id = @warehouse";
        IReadOnlyList<(string Text, long Total)> rows = await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            $"""
            SELECT concat('item ', i.item_number, ' in warehouse ', w.code, ', ', b.stock_status, ': on hand ', trim_scale(b.on_hand_base), ', reserved ', trim_scale(b.reserved_base)), count(*) OVER ()
            FROM kernel.stock_balance b
            JOIN kernel.item i ON i.id = b.item_id
            JOIN kernel.warehouse w ON w.id = b.warehouse_id
            WHERE b.company_id = @company{ofWarehouse} AND (b.on_hand_base <> 0 OR b.reserved_base <> 0)
            ORDER BY i.item_number, w.code, b.stock_status
            LIMIT {MaxNamed}
            """,
            new Dictionary<string, object?> { ["company"] = companyId, ["warehouse"] = warehouseId },
            reader => (reader.GetString(0), reader.GetInt64(1)),
            cancellationToken);
        return rows.Count == 0 ? null : Named(StockOnHand, $"{what} cannot be deactivated while stock is on hand or reserved", rows);
    }

    /// <summary>
    /// open_documents: for a warehouse, a Draft INVENTORY_ADJUSTMENT or STOCK_STATUS_CHANGE (P10-13) of the company with the
    /// warehouse on its header or on a line that is not Cancelled; for the company (<paramref name="warehouseId"/> null), a Draft of any document type.
    /// </summary>
    public static async Task<Error?> OpenDocumentsAsync(IUnitOfWork unitOfWork, Guid companyId, Guid? warehouseId, string what, CancellationToken cancellationToken)
    {
        string condition = warehouseId is null
            ? string.Empty
            : " AND d.document_type IN ('INVENTORY_ADJUSTMENT', 'STOCK_STATUS_CHANGE') AND (d.warehouse_id = @warehouse OR EXISTS (SELECT 1 FROM kernel.document_line l WHERE l.document_id = d.id AND l.warehouse_id = @warehouse AND l.line_status <> 'Cancelled'))";
        IReadOnlyList<(string Text, long Total)> rows = await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            $"""
            SELECT concat(d.document_type, ' ', d.draft_reference), count(*) OVER ()
            FROM kernel.document d
            WHERE d.company_id = @company AND d.status = 'Draft'{condition}
            ORDER BY d.document_type, d.draft_reference
            LIMIT {MaxNamed}
            """,
            new Dictionary<string, object?> { ["company"] = companyId, ["warehouse"] = warehouseId },
            reader => (reader.GetString(0), reader.GetInt64(1)),
            cancellationToken);
        return rows.Count == 0 ? null : Named(OpenDocuments, $"{what} cannot be deactivated while Draft documents reference it", rows);
    }

    private static Error Named(string code, string message, IReadOnlyList<(string Text, long Total)> rows)
    {
        long total = rows[0].Total;
        string more = total > rows.Count ? $" and {total - rows.Count} more" : string.Empty;
        Dictionary<string, string> details = new(StringComparer.Ordinal) { ["count"] = total.ToString(CultureInfo.InvariantCulture) };
        return Error.Rule(OrganisationErrors.RuleGuard, code, $"{message}: {string.Join("; ", rows.Select(row => row.Text))}{more} (R-DOC-01).", details);
    }
}

/// <summary>The BLOCK reason rule (D-69, P7-8) for the organisation's lifecycle commands: required, at most 500 characters, 400 before the transaction.</summary>
internal static class BlockReason
{
    public const int MaxLength = 500;

    public static IEnumerable<Error> Validate(string? reason, string what)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            yield return Error.Validation(OrganisationErrors.ReasonRequired, $"Blocking {what} needs a reason.", details: OrganisationValidation.Field("reason"));
        }
        else if (reason.Trim().Length > MaxLength)
        {
            yield return Error.Validation(OrganisationErrors.ReasonTooLong, $"The reason holds at most {MaxLength} characters.", details: OrganisationValidation.Field("reason"));
        }
    }
}

/// <summary>
/// A test seam (milestone 2 step 7a; docs/development/test-seams.md): every warehouse and company lifecycle command calls it
/// once after its locks (its versioned update and, for BLOCK and DEACTIVATE of a warehouse, the company row FOR UPDATE) and
/// its guards, before its audit and outbox writes, so the race tests can hold the command while a posting or another command waits. Internal to the
/// organisation capability; the production registration does nothing.
/// </summary>
internal interface IOrganisationLifecycleSeam
{
    Task AfterLocksAsync(string typeCode, string verb, Guid id, CancellationToken cancellationToken);
}

/// <summary>The production seam: nothing happens between the guards and the writes.</summary>
internal sealed class NoOrganisationLifecycleSeam : IOrganisationLifecycleSeam
{
    public Task AfterLocksAsync(string typeCode, string verb, Guid id, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>The ACCOUNT_BLOCKED pattern for warehouses (D-69): the warehouse with the reason, which has no column of its own.</summary>
internal sealed record WarehouseBlockedPayload(Guid Id, Guid SiteId, Guid CompanyId, Code Code, string Name, bool IsDefault, MasterDataStatus Status, long Version, string Reason);

/// <summary>The warehouse as a lifecycle subject (P7-6).</summary>
internal sealed class WarehouseSubject : ILifecycleSubject<WarehouseView, MasterDataStatus>
{
    public static WarehouseSubject Instance { get; } = new();

    public string TypeCode => OrganisationAudit.WarehouseType;

    public string Entity => OrganisationAudit.WarehouseEntity;

    public string NotFoundCode => OrganisationErrors.WarehouseNotFound;

    public Task<WarehouseView?> FindAsync(IUnitOfWork unitOfWork, Guid id, CancellationToken cancellationToken) => OrganisationStore.FindWarehouseAsync(unitOfWork, id, companyId: null, cancellationToken);

    public Guid IdOf(WarehouseView view) => view.Id;

    public Guid CompanyOf(WarehouseView view) => view.CompanyId;

    public long VersionOf(WarehouseView view) => view.Version;

    public MasterDataStatus StatusOf(WarehouseView view) => view.Status;

    public string Describe(WarehouseView view) => $"warehouse {view.Code}";

    public WarehouseView With(WarehouseView view, MasterDataStatus status, long version) => view with { Status = status, Version = version };

    public Task<int> UpdateStatusAsync(IUnitOfWork unitOfWork, WarehouseView after, long expectedVersion, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        OrganisationStore.UpdateWarehouseStatusAsync(unitOfWork, after.Id, after.Status, after.Version, expectedVersion, now, by, cancellationToken);

    public IReadOnlyDictionary<string, FieldChange> Changes(WarehouseView before, WarehouseView after) => OrganisationAudit.WarehouseChanges(before, after);

    public object Payload(WarehouseView after) => after;

    public object BlockedPayload(WarehouseView after, string reason) =>
        new WarehouseBlockedPayload(after.Id, after.SiteId, after.CompanyId, after.Code, after.Name, after.IsDefault, after.Status, after.Version, reason);
}

/// <summary>The company as a lifecycle subject (P7-7): Active and Inactive only.</summary>
internal sealed class CompanySubject : ILifecycleSubject<CompanyInfo, CompanyStatus>
{
    public static CompanySubject Instance { get; } = new();

    public string TypeCode => OrganisationAudit.CompanyType;

    public string Entity => OrganisationAudit.CompanyEntity;

    public string NotFoundCode => OrganisationErrors.CompanyNotFound;

    public Task<CompanyInfo?> FindAsync(IUnitOfWork unitOfWork, Guid id, CancellationToken cancellationToken) => OrganisationStore.FindCompanyAsync(unitOfWork, id, cancellationToken);

    public Guid IdOf(CompanyInfo view) => view.Id;

    public Guid CompanyOf(CompanyInfo view) => view.Id;

    public long VersionOf(CompanyInfo view) => view.Version;

    public CompanyStatus StatusOf(CompanyInfo view) => view.Status;

    public string Describe(CompanyInfo view) => $"company {view.Code}";

    public CompanyInfo With(CompanyInfo view, CompanyStatus status, long version) => view with { Status = status, Version = version };

    public Task<int> UpdateStatusAsync(IUnitOfWork unitOfWork, CompanyInfo after, long expectedVersion, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        OrganisationStore.UpdateCompanyStatusAsync(unitOfWork, after.Id, after.Status, after.Version, expectedVersion, now, by, cancellationToken);

    public IReadOnlyDictionary<string, FieldChange> Changes(CompanyInfo before, CompanyInfo after) => OrganisationAudit.CompanyChanges(before, after);

    // D-66, P8-5 (milestone 2 step 8a): COMPANY_DEACTIVATED and COMPANY_REACTIVATED carry the explicit payload without the classified fields.
    public object Payload(CompanyInfo after) => CompanyEventPayload.From(after);

    public object BlockedPayload(CompanyInfo after, string reason) => throw new InvalidOperationException("A company has no BLOCK (Specification, State machines, part 1).");
}

/// <summary>WAREHOUSE.BLOCK (milestone 2 step 7a; P7-6, P7-8): Active to Blocked; the class 1 update, the company row FOR UPDATE, then the default guard.</summary>
internal sealed class BlockWarehouseHandler : ICommandHandler<BlockWarehouse, WarehouseView>
{
    private readonly IOrganisationLifecycleSeam _seam;

    public BlockWarehouseHandler(IOrganisationLifecycleSeam seam)
    {
        _seam = seam;
    }

    public Task<Result<WarehouseView>> HandleAsync(BlockWarehouse command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        return OrganisationLifecycle.TransitionAsync(WarehouseSubject.Instance, command.Id, command.ExpectedVersion, "BLOCK", [MasterDataStatus.Active], MasterDataStatus.Blocked, CompanyRowLock.ForUpdate, _seam, context,
            (warehouse, _) => Task.FromResult<IReadOnlyList<Error>>(WarehouseGuards.NotDefault(warehouse, "blocked") is { } error ? [error] : []),
            command.Reason!.Trim(), cancellationToken);
    }
}

/// <summary>WAREHOUSE.UNBLOCK (milestone 2 step 7a, P7-6): Blocked to Active; no guard and no company row lock.</summary>
internal sealed class UnblockWarehouseHandler : ICommandHandler<UnblockWarehouse, WarehouseView>
{
    private readonly IOrganisationLifecycleSeam _seam;

    public UnblockWarehouseHandler(IOrganisationLifecycleSeam seam)
    {
        _seam = seam;
    }

    public Task<Result<WarehouseView>> HandleAsync(UnblockWarehouse command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        return OrganisationLifecycle.TransitionAsync(WarehouseSubject.Instance, command.Id, command.ExpectedVersion, "UNBLOCK", [MasterDataStatus.Blocked], MasterDataStatus.Active, CompanyRowLock.None, _seam, context, guards: null, reason: null, cancellationToken);
    }
}

/// <summary>
/// WAREHOUSE.DEACTIVATE (milestone 2 step 7a; P7-5, P7-6): Active or Blocked to Inactive; the class 1 update, the company row
/// FOR UPDATE, then every guard in its own statement: not the site's default, stock_on_hand, open_documents. Every failing
/// guard is reported.
/// </summary>
internal sealed class DeactivateWarehouseHandler : ICommandHandler<DeactivateWarehouse, WarehouseView>
{
    private readonly IOrganisationLifecycleSeam _seam;

    public DeactivateWarehouseHandler(IOrganisationLifecycleSeam seam)
    {
        _seam = seam;
    }

    public Task<Result<WarehouseView>> HandleAsync(DeactivateWarehouse command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        return OrganisationLifecycle.TransitionAsync(WarehouseSubject.Instance, command.Id, command.ExpectedVersion, "DEACTIVATE", [MasterDataStatus.Active, MasterDataStatus.Blocked], MasterDataStatus.Inactive, CompanyRowLock.ForUpdate, _seam, context,
            GuardsAsync, reason: null, cancellationToken);

        async Task<IReadOnlyList<Error>> GuardsAsync(WarehouseView warehouse, CancellationToken ct)
        {
            List<Error> errors = [];
            if (WarehouseGuards.NotDefault(warehouse, "deactivated") is { } notDefault)
            {
                errors.Add(notDefault);
            }

            string what = $"Warehouse {warehouse.Code}";
            if (await DeactivationGuards.StockOnHandAsync(context.UnitOfWork, warehouse.CompanyId, warehouse.Id, what, ct) is { } stock)
            {
                errors.Add(stock);
            }

            if (await DeactivationGuards.OpenDocumentsAsync(context.UnitOfWork, warehouse.CompanyId, warehouse.Id, what, ct) is { } drafts)
            {
                errors.Add(drafts);
            }

            return errors;
        }
    }
}

/// <summary>WAREHOUSE.REACTIVATE (milestone 2 step 7a, P7-6): Inactive to Active; no guard and no company row lock.</summary>
internal sealed class ReactivateWarehouseHandler : ICommandHandler<ReactivateWarehouse, WarehouseView>
{
    private readonly IOrganisationLifecycleSeam _seam;

    public ReactivateWarehouseHandler(IOrganisationLifecycleSeam seam)
    {
        _seam = seam;
    }

    public Task<Result<WarehouseView>> HandleAsync(ReactivateWarehouse command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        return OrganisationLifecycle.TransitionAsync(WarehouseSubject.Instance, command.Id, command.ExpectedVersion, "REACTIVATE", [MasterDataStatus.Inactive], MasterDataStatus.Active, CompanyRowLock.None, _seam, context, guards: null, reason: null, cancellationToken);
    }
}

internal static class WarehouseGuards
{
    public const string WarehouseIsDefault = "warehouse_is_default";

    /// <summary>
    /// R-DOC-01 (P7-6): a site's default warehouse is neither blocked nor deactivated; the default is cleared or moved first. The
    /// flag is read from the row the versioned update found: any default change gives the row a new version, so it is final.
    /// </summary>
    public static Error? NotDefault(WarehouseView warehouse, string action) =>
        warehouse.IsDefault
            ? Error.Rule(OrganisationErrors.RuleGuard, WarehouseIsDefault, $"Warehouse {warehouse.Code} is its site's default and cannot be {action}; clear the default or move it to another warehouse first.")
            : null;
}

/// <summary>
/// COMPANY.DEACTIVATE (milestone 2 step 7a; P7-5, P7-7): Active to Inactive. The class 1 update of the company row waits behind
/// a posting's FOR SHARE and holds the row; then stock_on_hand and open_documents for the whole company, each in its own
/// statement. Only the status changes (R-MD-03).
/// </summary>
internal sealed class DeactivateCompanyHandler : ICommandHandler<DeactivateCompany, CompanyInfo>
{
    private readonly IOrganisationLifecycleSeam _seam;

    public DeactivateCompanyHandler(IOrganisationLifecycleSeam seam)
    {
        _seam = seam;
    }

    public Task<Result<CompanyInfo>> HandleAsync(DeactivateCompany command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        return OrganisationLifecycle.TransitionAsync(CompanySubject.Instance, command.Id, command.ExpectedVersion, "DEACTIVATE", [CompanyStatus.Active], CompanyStatus.Inactive, CompanyRowLock.None, _seam, context,
            GuardsAsync, reason: null, cancellationToken);

        async Task<IReadOnlyList<Error>> GuardsAsync(CompanyInfo company, CancellationToken ct)
        {
            List<Error> errors = [];
            string what = $"Company {company.Code}";
            if (await DeactivationGuards.StockOnHandAsync(context.UnitOfWork, company.Id, warehouseId: null, what, ct) is { } stock)
            {
                errors.Add(stock);
            }

            if (await DeactivationGuards.OpenDocumentsAsync(context.UnitOfWork, company.Id, warehouseId: null, what, ct) is { } drafts)
            {
                errors.Add(drafts);
            }

            return errors;
        }
    }
}

/// <summary>COMPANY.REACTIVATE (milestone 2 step 7a, P7-7): Inactive to Active, with no guard; nothing ended on DEACTIVATE.</summary>
internal sealed class ReactivateCompanyHandler : ICommandHandler<ReactivateCompany, CompanyInfo>
{
    private readonly IOrganisationLifecycleSeam _seam;

    public ReactivateCompanyHandler(IOrganisationLifecycleSeam seam)
    {
        _seam = seam;
    }

    public Task<Result<CompanyInfo>> HandleAsync(ReactivateCompany command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        return OrganisationLifecycle.TransitionAsync(CompanySubject.Instance, command.Id, command.ExpectedVersion, "REACTIVATE", [CompanyStatus.Inactive], CompanyStatus.Active, CompanyRowLock.None, _seam, context, guards: null, reason: null, cancellationToken);
    }
}

/// <summary>WAREHOUSE.BLOCK's reason (D-69, P7-8).</summary>
internal sealed class BlockWarehouseValidator : ICommandValidator<BlockWarehouse>
{
    public IEnumerable<Error> Validate(BlockWarehouse command)
    {
        ArgumentNullException.ThrowIfNull(command);
        return BlockReason.Validate(command.Reason, "a warehouse");
    }
}

/// <summary>
/// The scopes of the lifecycle commands on an existing row (Build Brief, Authorisation): a warehouse command takes the
/// warehouse's company and site, as WAREHOUSE.UPDATE does; a company command takes the company. A missing row is 404.
/// </summary>
internal sealed class LifecycleScopeResolver :
    IScopeResolver<BlockWarehouse>,
    IScopeResolver<UnblockWarehouse>,
    IScopeResolver<DeactivateWarehouse>,
    IScopeResolver<ReactivateWarehouse>,
    IScopeResolver<DeactivateCompany>,
    IScopeResolver<ReactivateCompany>
{
    public Task<Result<RequestScope>> ResolveAsync(BlockWarehouse request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) => WarehouseAsync(NotNull(request).Id, unitOfWork, cancellationToken);

    public Task<Result<RequestScope>> ResolveAsync(UnblockWarehouse request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) => WarehouseAsync(NotNull(request).Id, unitOfWork, cancellationToken);

    public Task<Result<RequestScope>> ResolveAsync(DeactivateWarehouse request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) => WarehouseAsync(NotNull(request).Id, unitOfWork, cancellationToken);

    public Task<Result<RequestScope>> ResolveAsync(ReactivateWarehouse request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) => WarehouseAsync(NotNull(request).Id, unitOfWork, cancellationToken);

    public Task<Result<RequestScope>> ResolveAsync(DeactivateCompany request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) => CompanyAsync(NotNull(request).Id, unitOfWork, cancellationToken);

    public Task<Result<RequestScope>> ResolveAsync(ReactivateCompany request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) => CompanyAsync(NotNull(request).Id, unitOfWork, cancellationToken);

    private static T NotNull<T>(T request)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(request);
        return request;
    }

    private static async Task<Result<RequestScope>> WarehouseAsync(Guid id, IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        WarehouseView? warehouse = await OrganisationStore.FindWarehouseAsync(unitOfWork, id, companyId: null, cancellationToken);
        return warehouse is null ? Error.NotFound(OrganisationErrors.WarehouseNotFound, $"Warehouse {id} does not exist.") : RequestScope.ForSite(warehouse.CompanyId, warehouse.SiteId);
    }

    private static async Task<Result<RequestScope>> CompanyAsync(Guid id, IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        CompanyInfo? company = await OrganisationStore.FindCompanyAsync(unitOfWork, id, cancellationToken);
        return company is null ? Error.NotFound(OrganisationErrors.CompanyNotFound, $"Company {id} does not exist.") : RequestScope.ForCompany(company.Id);
    }
}
