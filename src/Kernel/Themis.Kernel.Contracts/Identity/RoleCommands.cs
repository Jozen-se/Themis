using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Contracts.Identity;

/// <summary>
/// ROLE.CREATE (milestone 2 step 13; D-78, P13-6): a role without permissions, which ROLE.SET_PERMISSIONS gives it.
/// Installation scope and Sensitive. The code is unique per installation (R-MD-05, role_code_taken) and never changes; the
/// name holds 1 to 200 characters. A role is never deleted.
/// </summary>
[CommandRules("D-78", "R-MD-05", "RR-45")]
[CommandAudits("Role")]
[CommandEvents("ROLE_CREATED")]
[CommandErrors("code_required", "name_required", "name_too_long", "role_code_taken")]
[Command("ROLE.CREATE")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record CreateRole(Code Code, string Name) : ICommand<RoleView>, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>ROLE.UPDATE (P13-6): the name, on the current version (R-API-02). A shipped system role is refused (R-DOC-01, role_is_system).</summary>
[CommandRules("D-78", "R-API-02", "R-DOC-01")]
[CommandAudits("Role")]
[CommandEvents("ROLE_UPDATED")]
[CommandErrors("name_required", "name_too_long", "role_not_found", "version_stale", "role_is_system")]
[Command("ROLE.UPDATE")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record UpdateRole(Guid Id, string Name, long ExpectedVersion) : ICommand<RoleView>, IVersionedCommand;

/// <summary>
/// ROLE.SET_PERMISSIONS (P13-6; R-SEC-02, D-70): the whole list of the role's permissions, each once and each a permission
/// of the catalogue, on the current version (R-API-02); an empty list takes every permission away. Refused with 422 under
/// R-SEC-02 (segregation_of_duties_conflict) when the list holds a conflict pair, or when a user who holds the role in an
/// assignment that has not ended would then hold one; the details name the pair and the user ids. A shipped system role is
/// refused (R-DOC-01, role_is_system). The command takes the access control lock first (Lock order, class 0b), then its role
/// row; the audit event holds the list before and after.
/// </summary>
[CommandRules("D-70", "D-78", "R-API-02", "R-DOC-01", "R-LED-08", "R-SEC-02")]
[CommandAudits("Role")]
[CommandEvents("ROLE_PERMISSIONS_CHANGED")]
[CommandErrors("permissions_required", "permission_repeated", "permission_unknown", "role_not_found", "version_stale", "role_is_system", "segregation_of_duties_conflict")]
[Command("ROLE.SET_PERMISSIONS")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record SetRolePermissions(Guid Id, IReadOnlyList<string> Permissions, long ExpectedVersion) : ICommand<RoleView>, IVersionedCommand;

/// <summary>A role with its permission codes in ordinal order and its version (R-API-02). isSystem marks a shipped role no command changes (D-78).</summary>
public sealed record RoleView(Guid Id, Code Code, string Name, bool IsSystem, IReadOnlyList<string> Permissions, long Version) : IVersionedResult;

/// <summary>A role in the list, without its permissions.</summary>
public sealed record RoleSummary(Guid Id, Code Code, string Name, bool IsSystem, long Version);

/// <summary>GET /v1/kernel/roles/{id} (ROLE.READ, D-47): the role with its permissions; a missing role is 404; the ETag is the version.</summary>
[Query("ROLE.READ")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record GetRole(Guid Id) : IQuery<RoleView>, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>GET /v1/kernel/roles (ROLE.READ): the roles ordered by code, at most OrganisationRoutes.ListLimit rows.</summary>
[Query("ROLE.READ")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record ListRoles : IQuery<IReadOnlyList<RoleSummary>>, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>The role routes (P13-6; Build Brief, API conventions).</summary>
public static class RoleRoutes
{
    public const string Roles = "/v1/kernel/roles";
    public const string Role = "/v1/kernel/roles/{id}";
    public const string RoleUpdate = "/v1/kernel/roles/{id}/update";
    public const string RoleSetPermissions = "/v1/kernel/roles/{id}/set-permissions";

    /// <summary>The command routes the composition root maps through the kernel pipeline.</summary>
    public static IReadOnlyList<ICommandRoute> Commands { get; } =
    [
        new CommandRoute<CreateRole, RoleView>(Roles),
        new CommandRoute<UpdateRole, RoleView>(RoleUpdate),
        new CommandRoute<SetRolePermissions, RoleView>(RoleSetPermissions),
    ];
}
