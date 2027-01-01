using System.Data.Common;
using System.Globalization;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.MasterData;
using Themis.Kernel.Contracts.Messaging;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.MasterData;

/// <summary>The codes, names, shared checks and audit fields of the lot commands (milestone 2 step 12, D-76).</summary>
internal static class Lots
{
    public const string AggregateType = "LOT";
    public const string Entity = "Lot";
    public const string Duplicate = "lot_number_duplicate";
    public const string NotFound = "lot_not_found";
    public const string ItemNotLotTracked = "item_not_lot_tracked";
    public const string VersionStale = "version_stale";
    public const string NumberIndex = "ux_lot_item_lot_number";
    public const int TextMaxLength = 100;
    public const int ReasonMaxLength = 500;

    public static Dictionary<string, string> Field(string name) => new(StringComparer.Ordinal) { ["field"] = name };

    /// <summary>P12-3: a text is stored trimmed, and an empty one as none.</summary>
    public static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>P12-3, P12-5: the checks LOT.CREATE and LOT.UPDATE share.</summary>
    public static IEnumerable<Error> Attributes(string? heatNumber, string? supplierLotNumber, BusinessDate? manufacturedOn, BusinessDate? expiresOn)
    {
        if (Text(heatNumber)?.Length > TextMaxLength)
        {
            yield return Error.Validation("heat_number_too_long", $"A heat number holds at most {TextMaxLength} characters.", details: Field("heatNumber"));
        }

        if (Text(supplierLotNumber)?.Length > TextMaxLength)
        {
            yield return Error.Validation("supplier_lot_number_too_long", $"A supplier lot number holds at most {TextMaxLength} characters.", details: Field("supplierLotNumber"));
        }

        foreach (Error error in BusinessDateRange.Check(("manufacturedOn", manufacturedOn), ("expiresOn", expiresOn)))
        {
            yield return error;
        }

        if (manufacturedOn is { } manufactured && expiresOn is { } expires && expires < manufactured)
        {
            yield return Error.Validation("lot_dates_invalid", $"A lot manufactured on {manufactured} cannot expire on {expires}.", details: Field("expiresOn"));
        }
    }

    /// <summary>P12-6: the reason of LOT.BLOCK_LOT and LOT.RELEASE_LOT, 1 to 500 characters after trimming.</summary>
    public static IEnumerable<Error> Reason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            yield return Error.Validation("reason_required", "Blocking or releasing a lot needs a reason.", details: Field("reason"));
        }
        else if (reason.Trim().Length > ReasonMaxLength)
        {
            yield return Error.Validation("reason_too_long", $"The reason holds at most {ReasonMaxLength} characters.", details: Field("reason"));
        }
    }

    /// <summary>R-AUD-01: the fields that changed; a new lot records every field it has.</summary>
    public static Dictionary<string, FieldChange> Changes(LotView? before, LotView after)
    {
        Dictionary<string, FieldChange> changes = new(StringComparer.Ordinal);
        Add(changes, "itemId", before?.ItemId.ToString(), after.ItemId.ToString());
        Add(changes, "lotNumber", before?.LotNumber.Value, after.LotNumber.Value);
        Add(changes, "heatNumber", before?.HeatNumber, after.HeatNumber);
        Add(changes, "supplierLotNumber", before?.SupplierLotNumber, after.SupplierLotNumber);
        Add(changes, "manufacturedOn", before?.ManufacturedOn?.ToString(), after.ManufacturedOn?.ToString());
        Add(changes, "expiresOn", before?.ExpiresOn?.ToString(), after.ExpiresOn?.ToString());
        Add(changes, "status", before?.Status.ToString(), after.Status.ToString());
        Add(changes, "certificateAttachmentId", before?.CertificateAttachmentId?.ToString(), after.CertificateAttachmentId?.ToString());
        Add(changes, "version", before?.Version.ToString(CultureInfo.InvariantCulture), after.Version.ToString(CultureInfo.InvariantCulture));
        return changes;
    }

    private static void Add(Dictionary<string, FieldChange> changes, string field, string? before, string? after)
    {
        if (!string.Equals(before, after, StringComparison.Ordinal))
        {
            changes[field] = new FieldChange(before, after);
        }
    }

    /// <summary>
    /// LOT.BLOCK_LOT and LOT.RELEASE_LOT (P12-6, P12-11): load, version (R-API-02), state (R-DOC-01), then one plain versioned
    /// UPDATE of status and version (R-LED-08, class 1), which a posting's foreign-key KEY SHARE on the lot passes. No other lock
    /// and no effect on stock. The reason has no column: it is in the audit event only.
    /// </summary>
    public static async Task<Result<LotView>> TransitionAsync(Guid id, long expectedVersion, LotStatus to, string command, string eventVerb, string reason, ICommandContext context, CancellationToken cancellationToken)
    {
        IUnitOfWork unitOfWork = context.UnitOfWork;
        LotView? before = await LotStore.FindAsync(unitOfWork, id, cancellationToken);
        if (before is null)
        {
            return Error.NotFound(NotFound, $"Lot {id} does not exist.");
        }

        if (before.Version != expectedVersion)
        {
            return Error.PreconditionFailed(VersionStale, $"Lot {id} is at version {before.Version}, not {expectedVersion}.");
        }

        if (before.Status == to)
        {
            return Error.Rule("R-DOC-01", ItemCompanyLifecycle.TransitionNotAllowed, $"{AggregateType}.{command} is not allowed on lot {before.LotNumber} in {before.Status}.");
        }

        LotView after = before with { Status = to, Version = before.Version + 1 };
        if (await LotStore.UpdateStatusAsync(unitOfWork, after, expectedVersion, context.Now, context.Principal.UserId, cancellationToken) != 1)
        {
            return Error.PreconditionFailed(VersionStale, $"Lot {id} changed since version {expectedVersion} was read.");
        }

        Dictionary<string, FieldChange> changes = Changes(before, after);
        changes["reason"] = new FieldChange(null, reason.Trim());
        Record(context, after, changes, eventVerb);
        return after;
    }

    /// <summary>
    /// The attachment a request names as the lot's certificate (D-89), read without a lock: null without one in the request, and a 400 when
    /// it does not exist or has another owner type. Attachments are never deleted, so the id this returns cannot fail the foreign key.
    /// </summary>
    public static async Task<Result<AttachmentReference?>> FindCertificateAsync(IAttachmentBinding attachments, IUnitOfWork unitOfWork, Guid? attachmentId, CancellationToken cancellationToken)
    {
        if (attachmentId is not { } id)
        {
            return Result<AttachmentReference?>.Success(null);
        }

        AttachmentReference? attachment = await attachments.FindAsync(unitOfWork, id, cancellationToken);
        return attachment?.OwnerType == AttachmentOwnerTypes.Lot
            ? attachment
            : Error.Validation("certificate_attachment_unknown", $"Attachment {id} does not exist or is not one for a lot.", details: Field("certificateAttachmentId"));
    }

    /// <summary>R-ATT-01 (D-89): binds the certificate to the lot this command has just written; the refusal rolls the lot's row back. Null when it is bound to this lot, or there is none.</summary>
    public static async Task<Error?> BindCertificateAsync(IAttachmentBinding attachments, ICommandContext context, AttachmentReference? certificate, LotView lot, CancellationToken cancellationToken) =>
        certificate is null || await attachments.BindAsync(context, certificate, lot.Id, cancellationToken)
            ? null
            : Error.Rule("R-ATT-01", "certificate_attachment_bound", $"Attachment {certificate.Id} is the certificate of another lot; an attachment is bound once.", Field("certificateAttachmentId"));

    /// <summary>R-AUD-01, D-44, D-50: one audit event and one event of an installation-scope aggregate, with no company in its envelope.</summary>
    public static void Record(ICommandContext context, LotView after, IReadOnlyDictionary<string, FieldChange> changes, string eventVerb)
    {
        context.Audit.Record(Entity, after.Id, changes);
        context.Outbox.Publish(EventNames.Generated(AggregateType, eventVerb), EventNames.DefaultSchemaVersion, AggregateType, after.Id, companyId: null, after);
    }
}

/// <summary>
/// LOT.CREATE (milestone 2 step 12; D-76, P12-3, P12-4): the item row FOR SHARE first (R-LED-08, class 1), its lot tracking read
/// from that locked row, then the number (R-MD-05; the unique index ux_lot_item_lot_number catches a race, RR-45), then the
/// insert of a Released lot, and last the bind of its certificate (R-ATT-01, D-89). No company row is locked: a lot is installation-wide.
/// </summary>
internal sealed class CreateLotHandler : ICommandHandler<CreateLot, LotView>
{
    private readonly ILotCreateSeam _seam;
    private readonly IAttachmentBinding _attachments;

    public CreateLotHandler(ILotCreateSeam seam, IAttachmentBinding attachments)
    {
        _seam = seam;
        _attachments = attachments;
    }

    public async Task<Result<LotView>> HandleAsync(CreateLot command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;

        // Lock class 1 (P12-4, R-LED-08): an ITEM.UPDATE that changes lot_tracking waits for this command and then sees its lot, or
        // this read waits for it and returns the new value (R-MD-06, D-76).
        LotTracking? tracking = await LotStore.LockItemForShareAsync(unitOfWork, command.ItemId, cancellationToken);
        if (tracking is null)
        {
            return Error.Validation("item_unknown", $"Item {command.ItemId} does not exist.", details: Lots.Field("itemId"));
        }

        if (tracking != LotTracking.Required)
        {
            return Error.Rule("R-DOC-01", Lots.ItemNotLotTracked, $"Item {command.ItemId} is not lot-tracked, so it has no lots (D-76).", Lots.Field("itemId"));
        }

        // R-MD-05: the number is unique for the item; two creates racing past this check meet ux_lot_item_lot_number (RR-45).
        if (await LotStore.NumberExistsAsync(unitOfWork, command.ItemId, command.LotNumber, cancellationToken))
        {
            return Error.Rule("R-MD-05", Lots.Duplicate, $"The item already has lot {command.LotNumber}.", Lots.Field("lotNumber"));
        }

        Result<AttachmentReference?> certificate = await Lots.FindCertificateAsync(_attachments, unitOfWork, command.CertificateAttachmentId, cancellationToken);
        if (certificate.IsFailure)
        {
            return certificate.Errors[0];
        }

        await _seam.AfterChecksAsync(command.LotNumber, cancellationToken);

        LotView lot = new(EntityId.New(), command.ItemId, command.LotNumber, Lots.Text(command.HeatNumber), Lots.Text(command.SupplierLotNumber), command.ManufacturedOn, command.ExpiresOn, LotStatus.Released, Version: 1, command.CertificateAttachmentId);
        await LotStore.InsertAsync(unitOfWork, lot, context.Now, context.Principal.UserId, cancellationToken);
        if (await Lots.BindCertificateAsync(_attachments, context, certificate.Value, lot, cancellationToken) is { } bound)
        {
            return bound;
        }

        Lots.Record(context, lot, Lots.Changes(null, lot), "CREATE");
        return lot;
    }
}

/// <summary>LOT.UPDATE (P12-5, P12-11): a full replace of the five changeable fields by one plain versioned UPDATE (R-API-02; R-LED-08, class 1), in both statuses, and then the bind of a certificate the lot did not have before (R-ATT-01, D-89).</summary>
internal sealed class UpdateLotHandler : ICommandHandler<UpdateLot, LotView>
{
    private readonly IAttachmentBinding _attachments;

    public UpdateLotHandler(IAttachmentBinding attachments)
    {
        _attachments = attachments;
    }

    public async Task<Result<LotView>> HandleAsync(UpdateLot command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;
        LotView? before = await LotStore.FindAsync(unitOfWork, command.Id, cancellationToken);
        if (before is null)
        {
            return Error.NotFound(Lots.NotFound, $"Lot {command.Id} does not exist.");
        }

        if (before.Version != command.ExpectedVersion)
        {
            return Error.PreconditionFailed(Lots.VersionStale, $"Lot {command.Id} is at version {before.Version}, not {command.ExpectedVersion}.");
        }

        Result<AttachmentReference?> certificate = await Lots.FindCertificateAsync(_attachments, unitOfWork, command.CertificateAttachmentId, cancellationToken);
        if (certificate.IsFailure)
        {
            return certificate.Errors[0];
        }

        LotView after = before with
        {
            HeatNumber = Lots.Text(command.HeatNumber),
            SupplierLotNumber = Lots.Text(command.SupplierLotNumber),
            ManufacturedOn = command.ManufacturedOn,
            ExpiresOn = command.ExpiresOn,
            CertificateAttachmentId = command.CertificateAttachmentId,
            Version = before.Version + 1,
        };
        if (await LotStore.UpdateAsync(unitOfWork, after, command.ExpectedVersion, context.Now, context.Principal.UserId, cancellationToken) != 1)
        {
            return Error.PreconditionFailed(Lots.VersionStale, $"Lot {command.Id} changed since version {command.ExpectedVersion} was read.");
        }

        if (await Lots.BindCertificateAsync(_attachments, context, certificate.Value, after, cancellationToken) is { } bound)
        {
            return bound;
        }

        Lots.Record(context, after, Lots.Changes(before, after), "UPDATE");
        return after;
    }
}

/// <summary>LOT.BLOCK_LOT (P12-6): Released to Blocked; see <see cref="Lots.TransitionAsync"/>.</summary>
internal sealed class BlockLotHandler : ICommandHandler<BlockLot, LotView>
{
    public Task<Result<LotView>> HandleAsync(BlockLot command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        return Lots.TransitionAsync(command.Id, command.ExpectedVersion, LotStatus.Blocked, "BLOCK_LOT", "BLOCK", command.Reason!, context, cancellationToken);
    }
}

/// <summary>LOT.RELEASE_LOT (P12-6): Blocked to Released; see <see cref="Lots.TransitionAsync"/>.</summary>
internal sealed class ReleaseLotHandler : ICommandHandler<ReleaseLot, LotView>
{
    public Task<Result<LotView>> HandleAsync(ReleaseLot command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        return Lots.TransitionAsync(command.Id, command.ExpectedVersion, LotStatus.Released, "RELEASE_LOT", "RELEASE", command.Reason!, context, cancellationToken);
    }
}

/// <summary>LOT.CREATE's shape checks before the transaction (RR-51; P12-3).</summary>
internal sealed class CreateLotValidator : ICommandValidator<CreateLot>
{
    public IEnumerable<Error> Validate(CreateLot command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.ItemId == Guid.Empty)
        {
            yield return Error.Validation("item_required", "The item of the lot is named.", details: Lots.Field("itemId"));
        }

        if (command.LotNumber.Value is null)
        {
            yield return Error.Validation("lot_number_required", "A lot has a number.", details: Lots.Field("lotNumber"));
        }

        foreach (Error error in Lots.Attributes(command.HeatNumber, command.SupplierLotNumber, command.ManufacturedOn, command.ExpiresOn))
        {
            yield return error;
        }
    }
}

/// <summary>LOT.UPDATE's shape checks (P12-5), those of LOT.CREATE for the same fields.</summary>
internal sealed class UpdateLotValidator : ICommandValidator<UpdateLot>
{
    public IEnumerable<Error> Validate(UpdateLot command)
    {
        ArgumentNullException.ThrowIfNull(command);
        return Lots.Attributes(command.HeatNumber, command.SupplierLotNumber, command.ManufacturedOn, command.ExpiresOn);
    }
}

/// <summary>LOT.BLOCK_LOT's reason (P12-6).</summary>
internal sealed class BlockLotValidator : ICommandValidator<BlockLot>
{
    public IEnumerable<Error> Validate(BlockLot command)
    {
        ArgumentNullException.ThrowIfNull(command);
        return Lots.Reason(command.Reason);
    }
}

/// <summary>LOT.RELEASE_LOT's reason (P12-6).</summary>
internal sealed class ReleaseLotValidator : ICommandValidator<ReleaseLot>
{
    public IEnumerable<Error> Validate(ReleaseLot command)
    {
        ArgumentNullException.ThrowIfNull(command);
        return Lots.Reason(command.Reason);
    }
}

/// <summary>GET one lot (LOT.READ): 404 when it does not exist.</summary>
internal sealed class GetLotHandler : IQueryHandler<GetLot, LotView>
{
    public async Task<Result<LotView>> HandleAsync(GetLot query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        LotView? lot = await LotStore.FindAsync(context.UnitOfWork, query.Id, cancellationToken);
        return lot is null ? Error.NotFound(Lots.NotFound, $"Lot {query.Id} does not exist.") : lot;
    }
}

/// <summary>GET the lots of one item (LOT.READ), ordered by lot number, at most OrganisationRoutes.ListLimit rows.</summary>
internal sealed class ListLotsHandler : IQueryHandler<ListLots, IReadOnlyList<LotView>>
{
    public async Task<Result<IReadOnlyList<LotView>>> HandleAsync(ListLots query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        return query.ItemId == Guid.Empty
            ? Error.Validation("item_required", "The lots are listed for one item; name it in itemId.", details: Lots.Field("itemId"))
            : Result<IReadOnlyList<LotView>>.Success(await LotStore.ListAsync(context.UnitOfWork, query.ItemId, query.Status, OrganisationRoutes.ListLimit, cancellationToken));
    }
}

/// <summary>Raw SQL on the command's unit of work as themis_kernel (R-DB-01) for the lot commands and queries. Nothing here deletes a row (R-MD-03, D-76).</summary>
internal static class LotStore
{
    private const string Columns = "id, item_id, lot_number, heat_number, supplier_lot_number, manufactured_on, expires_on, status, version, certificate_attachment_id";

    /// <summary>
    /// Lock class 1 of LOT.CREATE (P12-4, D-76): the item row FOR SHARE before the insert, returning the lot tracking of the locked
    /// row; null when the item does not exist.
    /// </summary>
    public static async Task<LotTracking?> LockItemForShareAsync(IUnitOfWork unitOfWork, Guid itemId, CancellationToken cancellationToken)
    {
        IReadOnlyList<LotTracking> rows = await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            "SELECT lot_tracking FROM kernel.item WHERE id = @id FOR SHARE",
            new Dictionary<string, object?> { ["id"] = itemId },
            reader => Enum.Parse<LotTracking>(reader.GetString(0)),
            cancellationToken);
        return rows.Count == 0 ? null : rows[0];
    }

    /// <summary>R-MD-06 (D-76): whether the item has a lot, read by ITEM.UPDATE in a statement after its own versioned update.</summary>
    public static async Task<bool> ItemHasLotsAsync(IUnitOfWork unitOfWork, Guid itemId, CancellationToken cancellationToken) =>
        await unitOfWork.ScalarAsync(DatabaseRole.Kernel, "SELECT EXISTS (SELECT 1 FROM kernel.lot WHERE item_id = @item)", new Dictionary<string, object?> { ["item"] = itemId }, cancellationToken) is true;

    public static async Task<bool> NumberExistsAsync(IUnitOfWork unitOfWork, Guid itemId, Code lotNumber, CancellationToken cancellationToken) =>
        await unitOfWork.ScalarAsync(DatabaseRole.Kernel, "SELECT EXISTS (SELECT 1 FROM kernel.lot WHERE item_id = @item AND lot_number = @number)",
            new Dictionary<string, object?> { ["item"] = itemId, ["number"] = lotNumber.Value }, cancellationToken) is true;

    public static async Task<LotView?> FindAsync(IUnitOfWork unitOfWork, Guid id, CancellationToken cancellationToken)
    {
        IReadOnlyList<LotView> rows = await unitOfWork.QueryAsync(DatabaseRole.Kernel, $"SELECT {Columns} FROM kernel.lot WHERE id = @id",
            new Dictionary<string, object?> { ["id"] = id }, Read, cancellationToken);
        return rows.Count == 0 ? null : rows[0];
    }

    public static Task<IReadOnlyList<LotView>> ListAsync(IUnitOfWork unitOfWork, Guid itemId, LotStatus? status, int limit, CancellationToken cancellationToken)
    {
        string ofStatus = status is null ? string.Empty : " AND status = @status";
        return unitOfWork.QueryAsync(DatabaseRole.Kernel, $"SELECT {Columns} FROM kernel.lot WHERE item_id = @item{ofStatus} ORDER BY lot_number LIMIT @limit",
            new Dictionary<string, object?> { ["item"] = itemId, ["status"] = status?.ToString(), ["limit"] = limit }, Read, cancellationToken);
    }

    public static Task InsertAsync(IUnitOfWork unitOfWork, LotView lot, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            """
            INSERT INTO kernel.lot (id, item_id, lot_number, heat_number, supplier_lot_number, manufactured_on, expires_on, status, created_at, created_by, updated_at, updated_by, version, certificate_attachment_id)
            VALUES (@id, @item, @number, @heat::text, @supplier::text, @manufactured::date, @expires::date, @status, @now, @by, @now, @by, @version, @certificate::uuid)
            """,
            new Dictionary<string, object?>
            {
                ["id"] = lot.Id,
                ["item"] = lot.ItemId,
                ["number"] = lot.LotNumber.Value,
                ["heat"] = lot.HeatNumber,
                ["supplier"] = lot.SupplierLotNumber,
                ["manufactured"] = lot.ManufacturedOn?.Value,
                ["expires"] = lot.ExpiresOn?.Value,
                ["status"] = lot.Status.ToString(),
                ["now"] = now,
                ["by"] = by.Value,
                ["version"] = lot.Version,
                ["certificate"] = lot.CertificateAttachmentId,
            },
            cancellationToken);

    /// <summary>Lock class 1 (R-LED-08, P12-11): the plain versioned UPDATE of the five changeable fields, no column of a key; 0 rows means the version is stale (R-API-02).</summary>
    public static Task<int> UpdateAsync(IUnitOfWork unitOfWork, LotView after, long expectedVersion, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            """
            UPDATE kernel.lot
            SET heat_number = @heat::text, supplier_lot_number = @supplier::text, manufactured_on = @manufactured::date, expires_on = @expires::date,
                certificate_attachment_id = @certificate::uuid,
                updated_at = @now, updated_by = @by, version = @version
            WHERE id = @id AND version = @expected
            """,
            new Dictionary<string, object?>
            {
                ["id"] = after.Id,
                ["heat"] = after.HeatNumber,
                ["supplier"] = after.SupplierLotNumber,
                ["manufactured"] = after.ManufacturedOn?.Value,
                ["expires"] = after.ExpiresOn?.Value,
                ["certificate"] = after.CertificateAttachmentId,
                ["now"] = now,
                ["by"] = by.Value,
                ["version"] = after.Version,
                ["expected"] = expectedVersion,
            },
            cancellationToken);

    /// <summary>Lock class 1 (R-LED-08, P12-11): the plain versioned UPDATE of the status; 0 rows means the version is stale (R-API-02).</summary>
    public static Task<int> UpdateStatusAsync(IUnitOfWork unitOfWork, LotView after, long expectedVersion, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            "UPDATE kernel.lot SET status = @status, updated_at = @now, updated_by = @by, version = @version WHERE id = @id AND version = @expected",
            new Dictionary<string, object?> { ["id"] = after.Id, ["status"] = after.Status.ToString(), ["now"] = now, ["by"] = by.Value, ["version"] = after.Version, ["expected"] = expectedVersion },
            cancellationToken);

    private static LotView Read(DbDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetGuid(1),
        Code.From(reader.GetString(2)),
        reader.IsDBNull(3) ? null : reader.GetString(3),
        reader.IsDBNull(4) ? null : reader.GetString(4),
        reader.IsDBNull(5) ? null : new BusinessDate(reader.GetFieldValue<DateOnly>(5)),
        reader.IsDBNull(6) ? null : new BusinessDate(reader.GetFieldValue<DateOnly>(6)),
        Enum.Parse<LotStatus>(reader.GetString(7)),
        reader.GetInt64(8),
        reader.IsDBNull(9) ? null : reader.GetGuid(9));
}
