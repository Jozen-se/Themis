using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Identity;
using Themis.Kernel.Contracts.Messaging;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Identity;

/// <summary>
/// SOD_CONFLICT.CREATE (milestone 2 step 13; R-SEC-02, D-70, D-78, P13-9): the access control lock (Lock order, class 0b), which
/// ASSIGN, RECOVER and SET_PERMISSIONS take too, so no holder can appear between the check and the commit; then the pair is new, no
/// role holds both permissions, and no user holds both from now on. The unique index ux_sod_conflict_pair stands behind the check (RR-45).
/// </summary>
internal sealed class CreateSodConflictHandler : ICommandHandler<CreateSodConflict, SodConflictView>
{
    private readonly IIdentitySeam _seam;
    private readonly PermissionCatalogue _permissions;

    public CreateSodConflictHandler(IIdentitySeam seam, PermissionCatalogue permissions)
    {
        _seam = seam;
        _permissions = permissions;
    }

    public async Task<Result<SodConflictView>> HandleAsync(CreateSodConflict command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;
        SodConflictDefinition pair = PermissionCatalog.Pair(command.PermissionA, command.PermissionB);

        // Lock order class 0b (R-LED-08): every read of the check comes after it.
        await unitOfWork.LockAccessControlAsync(cancellationToken);
        await _seam.AfterAccessLockAsync("SOD_CONFLICT.CREATE", cancellationToken);

        if ((await RoleStore.ConflictsAsync(unitOfWork, cancellationToken)).Contains(pair))
        {
            return Error.Rule(SegregationOfDuties.RuleId, IdentityErrors.SodConflictExists, $"The conflict pair {pair.PermissionA} with {pair.PermissionB} already exists.");
        }

        IReadOnlyList<Guid> roles = await RoleStore.HoldingBothAsync(unitOfWork, pair, cancellationToken);
        if (roles.Count > 0)
        {
            return SegregationOfDuties.RoleConflict(pair, roles);
        }

        // R-SEC-02, D-70: the check of the role assignment commands, for this one pair, each assignment cut at its company's business date.
        IReadOnlyList<DatedAssignment> assignments = await RoleAssignmentStore.OfPermissionsAsync(unitOfWork, [pair.PermissionA, pair.PermissionB], cancellationToken);
        Result held = SegregationOfDuties.CheckAssignments(
            assignments.Where(assignment => assignment.HasNotEnded(context.Now)).Select(assignment => assignment.HeldFrom(context.Now)),
            [pair],
            SegregationOfDuties.InstallationScope(_permissions.Definition));
        if (held.IsFailure)
        {
            return Result<SodConflictView>.Failure(held.Errors);
        }

        SodConflictView created = new(EntityId.New(), pair.PermissionA, pair.PermissionB);
        await RoleStore.InsertConflictAsync(unitOfWork, created, context.Now, context.Principal.UserId, cancellationToken);
        context.Audit.Record(IdentityAudit.SodConflictEntity, created.Id, new Dictionary<string, FieldChange>(StringComparer.Ordinal)
        {
            ["permissionA"] = new FieldChange(null, created.PermissionA),
            ["permissionB"] = new FieldChange(null, created.PermissionB),
        });
        context.Outbox.Publish(EventNames.Generated(IdentityAudit.SodConflictType, "CREATE"), EventNames.DefaultSchemaVersion, IdentityAudit.SodConflictType, created.Id, companyId: null, new SodConflictEventPayload(created.Id, created.PermissionA, created.PermissionB));
        return created;
    }
}

/// <summary>
/// The two codes of SOD_CONFLICT.CREATE (RR-51; P13-9): each a permission of the catalogue a role can hold, and not the same one. An
/// operator command is no such permission (D-78), so it is refused like an unknown code.
/// </summary>
internal sealed class CreateSodConflictValidator : ICommandValidator<CreateSodConflict>
{
    private readonly PermissionCatalogue _permissions;

    public CreateSodConflictValidator(PermissionCatalogue permissions)
    {
        _permissions = permissions;
    }

    public IEnumerable<Error> Validate(CreateSodConflict command)
    {
        ArgumentNullException.ThrowIfNull(command);
        foreach ((string field, string? code) in new[] { ("permissionA", command.PermissionA), ("permissionB", command.PermissionB) })
        {
            if (code is null || !_permissions.Contains(code))
            {
                yield return Error.Validation(IdentityErrors.PermissionUnknown, $"'{code}' is not a permission a role can hold.", details: IdentityValidation.Field(field));
            }
        }

        if (command.PermissionA is not null && string.Equals(command.PermissionA, command.PermissionB, StringComparison.Ordinal))
        {
            yield return Error.Validation(IdentityErrors.PermissionRepeated, "A conflict pair names two different permissions.", details: IdentityValidation.Field("permissionB"));
        }
    }
}

/// <summary>GET the conflict pairs (SOD_CONFLICT.READ), in ordinal order, at most OrganisationRoutes.ListLimit rows.</summary>
internal sealed class ListSodConflictsHandler : IQueryHandler<ListSodConflicts, IReadOnlyList<SodConflictView>>
{
    public async Task<Result<IReadOnlyList<SodConflictView>>> HandleAsync(ListSodConflicts query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        return Result<IReadOnlyList<SodConflictView>>.Success(await RoleStore.ListConflictsAsync(context.UnitOfWork, OrganisationRoutes.ListLimit, cancellationToken));
    }
}
