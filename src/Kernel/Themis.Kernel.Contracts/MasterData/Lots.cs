using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Contracts.MasterData;

/// <summary>
/// LOT.CREATE (milestone 2 step 12; D-76, P12-3, P12-4): a Released lot of a lot-tracked item, installation-wide like the
/// item (D-43). The lot number is unique for the item (R-MD-05, 422 also under a race, RR-45). The item row is read FOR SHARE
/// before the insert (R-LED-08, class 1) and must have lot tracking Required (R-DOC-01, item_not_lot_tracked), so an ITEM.UPDATE
/// that switches it off cannot cross the command (R-MD-06). Heat number and supplier lot number hold at most 100 characters
/// after trimming, and an empty one is stored as none; the expiry date is not before the manufacturing date and is recorded
/// only. The certificate is an attachment of owner type Lot that no other lot has; the command binds it to the lot (R-ATT-01, D-89).
/// Installation scope.
/// </summary>
[CommandRules("D-76", "R-DOC-01", "R-MD-05", "RR-45", "R-MD-06", "R-LED-08", "D-43", "R-ATT-01", "D-89")]
[CommandAudits("Lot", "Attachment")]
[CommandEvents("LOT_CREATED", "ATTACHMENT_BOUND")]
[CommandErrors("date_out_of_range", "item_required", "lot_number_required", "heat_number_too_long", "supplier_lot_number_too_long", "lot_dates_invalid", "item_unknown", "item_not_lot_tracked", "lot_number_duplicate", "certificate_attachment_unknown", "certificate_attachment_bound")]
[Command("LOT.CREATE")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record CreateLot(
    Guid ItemId,
    Code LotNumber,
    string? HeatNumber = null,
    string? SupplierLotNumber = null,
    BusinessDate? ManufacturedOn = null,
    BusinessDate? ExpiresOn = null,
    Guid? CertificateAttachmentId = null) : ICommand<LotView>, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>
/// LOT.UPDATE (milestone 2 step 12; D-76, P12-5): a full replace of heat number, supplier lot number, manufacturing date,
/// expiry date and certificate on the current version (R-API-02), in both statuses, with the checks of LOT.CREATE; an omitted value is
/// cleared. An earlier certificate stays bound to the lot and readable (R-ATT-01, D-89). The item and the lot number are fixed from creation
/// and not part of the command. Installation scope.
/// </summary>
[CommandRules("D-76", "R-API-02", "R-LED-08", "R-ATT-01", "D-89")]
[CommandAudits("Lot", "Attachment")]
[CommandEvents("LOT_UPDATED", "ATTACHMENT_BOUND")]
[CommandErrors("date_out_of_range", "heat_number_too_long", "supplier_lot_number_too_long", "lot_dates_invalid", "lot_not_found", "version_stale", "certificate_attachment_unknown", "certificate_attachment_bound")]
[Command("LOT.UPDATE")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record UpdateLot(
    Guid Id,
    long ExpectedVersion,
    string? HeatNumber = null,
    string? SupplierLotNumber = null,
    BusinessDate? ManufacturedOn = null,
    BusinessDate? ExpiresOn = null,
    Guid? CertificateAttachmentId = null) : ICommand<LotView>, IVersionedCommand, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>
/// LOT.BLOCK_LOT (milestone 2 step 12; D-76, P12-6): Released to Blocked on the current version, with a reason of 1 to 500
/// characters after trimming, kept in the audit event only. No stock and no posting changes: a Blocked lot can still be
/// adjusted and moved between stock statuses in Phase 0. A lot that is Blocked already is 422 (R-DOC-01). Installation scope.
/// </summary>
[CommandRules("D-76", "R-API-02", "R-DOC-01", "R-LED-08")]
[CommandAudits("Lot")]
[CommandEvents("LOT_BLOCKED")]
[CommandErrors("reason_required", "reason_too_long", "lot_not_found", "version_stale", "transition_not_allowed")]
[Command("LOT.BLOCK_LOT")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record BlockLot(Guid Id, string? Reason, long ExpectedVersion) : ICommand<LotView>, IVersionedCommand, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>
/// LOT.RELEASE_LOT (milestone 2 step 12; D-76, P12-6): Blocked to Released on the current version, with a reason under the
/// rules of LOT.BLOCK_LOT. A lot that is Released already is 422 (R-DOC-01). Installation scope.
/// </summary>
[CommandRules("D-76", "R-API-02", "R-DOC-01", "R-LED-08")]
[CommandAudits("Lot")]
[CommandEvents("LOT_RELEASED")]
[CommandErrors("reason_required", "reason_too_long", "lot_not_found", "version_stale", "transition_not_allowed")]
[Command("LOT.RELEASE_LOT")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record ReleaseLot(Guid Id, string? Reason, long ExpectedVersion) : ICommand<LotView>, IVersionedCommand, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>A lot as the commands and queries return it (Specification, Lot; D-76).</summary>
public sealed record LotView(
    Guid Id,
    Guid ItemId,
    Code LotNumber,
    string? HeatNumber,
    string? SupplierLotNumber,
    BusinessDate? ManufacturedOn,
    BusinessDate? ExpiresOn,
    LotStatus Status,
    long Version,
    Guid? CertificateAttachmentId = null) : IVersionedResult;

/// <summary>GET /v1/kernel/lots/{id} (LOT.READ): installation scope; a missing lot is 404 (lot_not_found).</summary>
[Query("LOT.READ")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record GetLot(Guid Id) : IQuery<LotView>, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>GET /v1/kernel/lots?itemId= (LOT.READ): the lots of one item ordered by lot number, of one status when it is given, at most <see cref="Organisation.OrganisationRoutes.ListLimit"/> rows; without an item it is 400 (item_required).</summary>
[Query("LOT.READ")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record ListLots(Guid ItemId, LotStatus? Status = null) : IQuery<IReadOnlyList<LotView>>, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>The lot routes (step 12 brief, P12-2; Build Brief, API conventions).</summary>
public static class LotRoutes
{
    public const string Lots = "/v1/kernel/lots";
    public const string Lot = "/v1/kernel/lots/{id}";
    public const string LotUpdate = "/v1/kernel/lots/{id}/update";
    public const string LotBlock = "/v1/kernel/lots/{id}/block";
    public const string LotRelease = "/v1/kernel/lots/{id}/release";

    /// <summary>The command routes the composition root maps through the kernel pipeline.</summary>
    public static IReadOnlyList<ICommandRoute> Commands { get; } =
    [
        new CommandRoute<CreateLot, LotView>(Lots),
        new CommandRoute<UpdateLot, LotView>(LotUpdate),
        new CommandRoute<BlockLot, LotView>(LotBlock),
        new CommandRoute<ReleaseLot, LotView>(LotRelease),
    ];
}
