using System.Globalization;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Identity;
using Themis.Kernel.Contracts.Messaging;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Identity;

/// <summary>
/// ROLE.CREATE (milestone 2 step 13; D-78, P13-6): a role without permissions, never a system role. The code is checked before
/// the insert (R-MD-05, role_code_taken); the unique index ux_role_code catches a race (RR-45).
/// </summary>
internal sealed class CreateRoleHandler : ICommandHandler<CreateRole, RoleView>
{
    private readonly IIdentitySeam _seam;

    public CreateRoleHandler(IIdentitySeam seam)
    {
        _seam = seam;
    }

    public async Task<Result<RoleView>> HandleAsync(CreateRole command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        if (await RoleStore.FindByCodeAsync(context.UnitOfWork, command.Code.Value, cancellationToken) is not null)
        {
            return Error.Rule(IdentityErrors.RuleUnique, IdentityErrors.RoleCodeTaken, $"Role code {command.Code} already exists.");
        }

        await _seam.AfterDuplicateCheckAsync("ROLE.CREATE", cancellationToken);

        RoleRow role = new(EntityId.New(), command.Code, command.Name.Trim(), IsSystem: false, Version: 1);
        await RoleStore.InsertAsync(context.UnitOfWork, role, context.Now, context.Principal.UserId, cancellationToken);
        context.Audit.Record(IdentityAudit.RoleEntity, role.Id, IdentityAudit.RoleChanges(null, role));
        context.Outbox.Publish(EventNames.Generated(IdentityAudit.RoleType, "CREATE"), EventNames.DefaultSchemaVersion, IdentityAudit.RoleType, role.Id, companyId: null, role.ToPayload());
        return role.ToView([]);
    }
}

/// <summary>The start ROLE.UPDATE and ROLE.SET_PERMISSIONS share: load the role, check its version (R-API-02) and that it is not a shipped system role (R-DOC-01, role_is_system).</summary>
internal static class RoleCommandStart
{
    public static async Task<Result<RoleRow>> LoadAsync(ICommandContext context, Guid id, long expectedVersion, string verb, CancellationToken cancellationToken)
    {
        RoleRow? role = await RoleStore.FindAsync(context.UnitOfWork, id, cancellationToken);
        if (role is null)
        {
            return Error.NotFound(IdentityErrors.RoleNotFound, $"Role {id} does not exist.");
        }

        if (role.Version != expectedVersion)
        {
            return IdentityErrors.StaleVersion("Role", id, role.Version, expectedVersion);
        }

        return role.IsSystem
            ? Error.Rule(IdentityErrors.RuleGuard, IdentityErrors.RoleIsSystem, $"ROLE.{verb} is not allowed on {role.Code}: Themis ships it, and no command changes its name or permissions (D-78).")
            : role;
    }
}

/// <summary>ROLE.UPDATE (P13-6): the name.</summary>
internal sealed class UpdateRoleHandler : ICommandHandler<UpdateRole, RoleView>
{
    public async Task<Result<RoleView>> HandleAsync(UpdateRole command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        Result<RoleRow> loaded = await RoleCommandStart.LoadAsync(context, command.Id, command.ExpectedVersion, "UPDATE", cancellationToken);
        if (loaded.IsFailure)
        {
            return Result<RoleView>.Failure(loaded.Errors);
        }

        RoleRow before = loaded.Value;
        RoleRow after = before with { Name = command.Name.Trim(), Version = before.Version + 1 };

        // Lock class 1 (R-LED-08, R-API-02): the versioned update; 0 rows means the first read was stale.
        if (await RoleStore.UpdateAsync(context.UnitOfWork, after, command.ExpectedVersion, context.Now, context.Principal.UserId, cancellationToken) != 1)
        {
            return IdentityErrors.ChangedSince("Role", before.Id, command.ExpectedVersion);
        }

        context.Audit.Record(IdentityAudit.RoleEntity, after.Id, IdentityAudit.RoleChanges(before, after));
        context.Outbox.Publish(EventNames.Generated(IdentityAudit.RoleType, "UPDATE"), EventNames.DefaultSchemaVersion, IdentityAudit.RoleType, after.Id, companyId: null, after.ToPayload());
        return after.ToView(await RoleStore.PermissionsAsync(context.UnitOfWork, after.Id, cancellationToken));
    }
}

/// <summary>
/// ROLE.SET_PERMISSIONS (P13-6; R-SEC-02, D-70): the access control lock (Lock order, class 0b), the role row by its versioned
/// update (class 1), then the rows that differ are deleted and inserted, and the check runs on the rows as they now stand: the
/// list itself, and every user who holds the role in an assignment that has not ended, over all of that user's assignments
/// from the business date of each one's company on. A rejection rolls the writes back to the savepoint (R-API-03).
/// </summary>
internal sealed class SetRolePermissionsHandler : ICommandHandler<SetRolePermissions, RoleView>
{
    private readonly IIdentitySeam _seam;
    private readonly PermissionCatalogue _permissions;

    public SetRolePermissionsHandler(IIdentitySeam seam, PermissionCatalogue permissions)
    {
        _seam = seam;
        _permissions = permissions;
    }

    public async Task<Result<RoleView>> HandleAsync(SetRolePermissions command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;

        // Lock order class 0b (R-LED-08, P13-7): before any row lock; every read of the check comes after it.
        await unitOfWork.LockAccessControlAsync(cancellationToken);
        await _seam.AfterAccessLockAsync("ROLE.SET_PERMISSIONS", cancellationToken);

        Result<RoleRow> loaded = await RoleCommandStart.LoadAsync(context, command.Id, command.ExpectedVersion, "SET_PERMISSIONS", cancellationToken);
        if (loaded.IsFailure)
        {
            return Result<RoleView>.Failure(loaded.Errors);
        }

        RoleRow after = loaded.Value with { Version = loaded.Value.Version + 1 };
        if (await RoleStore.UpdateAsync(unitOfWork, after, command.ExpectedVersion, context.Now, context.Principal.UserId, cancellationToken) != 1)
        {
            return IdentityErrors.ChangedSince("Role", after.Id, command.ExpectedVersion);
        }

        IReadOnlyList<SodConflictDefinition> conflicts = await RoleStore.ConflictsAsync(unitOfWork, cancellationToken);
        Result ownList = SegregationOfDuties.Check($"Role {after.Code}", command.Permissions, conflicts);
        if (ownList.IsFailure)
        {
            return Result<RoleView>.Failure(ownList.Errors);
        }

        IReadOnlyList<string> before = await RoleStore.PermissionsAsync(unitOfWork, after.Id, cancellationToken);
        string[] permissions = [.. command.Permissions.Order(StringComparer.Ordinal)];
        await RoleStore.RemovePermissionsAsync(unitOfWork, after.Id, [.. before.Except(permissions, StringComparer.Ordinal)], cancellationToken);
        await RoleStore.AddPermissionsAsync(unitOfWork, after.Id, [.. permissions.Except(before, StringComparer.Ordinal)], context.Now, context.Principal.UserId, cancellationToken);

        IReadOnlyList<DatedAssignment> assignments = await RoleAssignmentStore.OfHoldersAsync(unitOfWork, after.Id, cancellationToken);
        HashSet<Guid> holders = [.. assignments.Where(assignment => assignment.RoleId == after.Id && assignment.HasNotEnded(context.Now)).Select(assignment => assignment.UserId)];
        Result held = SegregationOfDuties.CheckAssignments(
            assignments.Where(assignment => holders.Contains(assignment.UserId)).Select(assignment => assignment.HeldFrom(context.Now)),
            conflicts,
            SegregationOfDuties.InstallationScope(_permissions.Definition));
        if (held.IsFailure)
        {
            return Result<RoleView>.Failure(held.Errors);
        }

        // R-AUD-01 (P13-6): one audit event of the role with the list before and after.
        Dictionary<string, FieldChange> changes = new(StringComparer.Ordinal)
        {
            ["permissions"] = new FieldChange(IdentityAudit.PermissionList(before), IdentityAudit.PermissionList(permissions)),
            ["version"] = new FieldChange(loaded.Value.Version.ToString(CultureInfo.InvariantCulture), after.Version.ToString(CultureInfo.InvariantCulture)),
        };
        context.Audit.Record(IdentityAudit.RoleEntity, after.Id, changes);
        context.Outbox.Publish(IdentityAudit.RolePermissionsChanged, EventNames.DefaultSchemaVersion, IdentityAudit.RoleType, after.Id, companyId: null, new RolePermissionsEventPayload(after.Id, after.Code, permissions, after.Version));
        return after.ToView(permissions);
    }
}

/// <summary>Shape checks of ROLE.CREATE (RR-51; P13-6).</summary>
internal sealed class CreateRoleValidator : ICommandValidator<CreateRole>
{
    public IEnumerable<Error> Validate(CreateRole command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Code.Value is null)
        {
            yield return Error.Validation(IdentityErrors.CodeRequired, "A role needs a code.", details: IdentityValidation.Field("code"));
        }

        foreach (Error error in RoleName(command.Name))
        {
            yield return error;
        }
    }

    internal static IEnumerable<Error> RoleName(string? name) =>
        IdentityValidation.Text(name, IdentityErrors.NameRequired, IdentityErrors.NameTooLong, "name", "The name", IdentityValidation.NameMaxLength);
}

/// <summary>Shape checks of ROLE.UPDATE (RR-51; P13-6).</summary>
internal sealed class UpdateRoleValidator : ICommandValidator<UpdateRole>
{
    public IEnumerable<Error> Validate(UpdateRole command)
    {
        ArgumentNullException.ThrowIfNull(command);
        return CreateRoleValidator.RoleName(command.Name);
    }
}

/// <summary>
/// The list of ROLE.SET_PERMISSIONS (RR-51; P13-6): given, each code once and each a permission of the catalogue a role can hold.
/// An operator command is in the catalogue but is no such permission (D-78), so it is refused like an unknown code.
/// </summary>
internal sealed class SetRolePermissionsValidator : ICommandValidator<SetRolePermissions>
{
    private readonly PermissionCatalogue _permissions;

    public SetRolePermissionsValidator(PermissionCatalogue permissions)
    {
        _permissions = permissions;
    }

    public IEnumerable<Error> Validate(SetRolePermissions command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Permissions is null)
        {
            yield return Error.Validation(IdentityErrors.PermissionsRequired, "The whole list of permission codes is required; an empty list takes every permission away.", details: IdentityValidation.Field("permissions"));
            yield break;
        }

        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (string? code in command.Permissions)
        {
            if (code is null || !_permissions.Contains(code))
            {
                yield return Error.Validation(IdentityErrors.PermissionUnknown, $"'{code}' is not a permission a role can hold.", details: IdentityValidation.Field("permissions"));
            }
            else if (!seen.Add(code))
            {
                yield return Error.Validation(IdentityErrors.PermissionRepeated, $"Permission {code} is given more than once.", details: IdentityValidation.Field("permissions"));
            }
        }
    }
}

/// <summary>The scope of a command on an existing role: installation scope once the role is loaded (Build Brief, Authorisation); a missing role is 404.</summary>
internal sealed class RoleScopeResolver : IScopeResolver<UpdateRole>, IScopeResolver<SetRolePermissions>
{
    public Task<Result<RequestScope>> ResolveAsync(UpdateRole request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) => ResolveAsync(request.Id, unitOfWork, cancellationToken);

    public Task<Result<RequestScope>> ResolveAsync(SetRolePermissions request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) => ResolveAsync(request.Id, unitOfWork, cancellationToken);

    private static async Task<Result<RequestScope>> ResolveAsync(Guid id, IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        return await RoleStore.FindAsync(unitOfWork, id, cancellationToken) is null
            ? Error.NotFound(IdentityErrors.RoleNotFound, $"Role {id} does not exist.")
            : RequestScope.Installation;
    }
}

/// <summary>GET one role with its permissions (ROLE.READ): 404 when it does not exist; the ETag is its version.</summary>
internal sealed class GetRoleHandler : IQueryHandler<GetRole, RoleView>
{
    public async Task<Result<RoleView>> HandleAsync(GetRole query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        RoleRow? role = await RoleStore.FindAsync(context.UnitOfWork, query.Id, cancellationToken);
        return role is null
            ? Error.NotFound(IdentityErrors.RoleNotFound, $"Role {query.Id} does not exist.")
            : role.ToView(await RoleStore.PermissionsAsync(context.UnitOfWork, role.Id, cancellationToken));
    }
}

/// <summary>GET the roles (ROLE.READ), ordered by code, at most OrganisationRoutes.ListLimit rows, without their permissions.</summary>
internal sealed class ListRolesHandler : IQueryHandler<ListRoles, IReadOnlyList<RoleSummary>>
{
    public async Task<Result<IReadOnlyList<RoleSummary>>> HandleAsync(ListRoles query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        IReadOnlyList<RoleRow> rows = await RoleStore.ListAsync(context.UnitOfWork, OrganisationRoutes.ListLimit, cancellationToken);
        return Result<IReadOnlyList<RoleSummary>>.Success([.. rows.Select(row => row.ToSummary())]);
    }
}
