using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;

namespace Themis.Kernel.Contracts.Identity;

/// <summary>
/// SOD_CONFLICT.CREATE (milestone 2 step 13; D-78, P13-9; R-SEC-02, RR-64): a pair of permissions one user may not hold
/// together. Installation scope and Sensitive. Both are permissions of the catalogue a role can hold, and different; the pair is stored in
/// ordinal order, so the same two in either order are one pair (sod_conflict_exists). The command takes the access control lock
/// (Lock order, class 0b) and is refused with segregation_of_duties_conflict while a role holds both permissions, a system role
/// and a role nobody is assigned included (details roleIds), or while a user holds both from now on by the check of
/// ROLE_ASSIGNMENT.ASSIGN (details userIds). No command changes or deletes a pair.
/// </summary>
[CommandRules("D-70", "D-78", "R-LED-08", "R-SEC-02", "RR-45", "RR-64")]
[CommandAudits("SodConflict")]
[CommandEvents("SOD_CONFLICT_CREATED")]
[CommandErrors("permission_unknown", "permission_repeated", "sod_conflict_exists", "segregation_of_duties_conflict")]
[Command("SOD_CONFLICT.CREATE")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record CreateSodConflict(string PermissionA, string PermissionB) : ICommand<SodConflictView>, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>A conflict pair, its permission codes in ordinal order.</summary>
public sealed record SodConflictView(Guid Id, string PermissionA, string PermissionB);

/// <summary>GET /v1/kernel/sod-conflicts (SOD_CONFLICT.READ): the conflict pairs in ordinal order of their codes, at most OrganisationRoutes.ListLimit rows.</summary>
[Query("SOD_CONFLICT.READ")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record ListSodConflicts : IQuery<IReadOnlyList<SodConflictView>>, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>The conflict pair routes (P13-9; Build Brief, API conventions).</summary>
public static class SodConflictRoutes
{
    public const string SodConflicts = "/v1/kernel/sod-conflicts";

    /// <summary>The command routes the composition root maps through the kernel pipeline.</summary>
    public static IReadOnlyList<ICommandRoute> Commands { get; } = [new CommandRoute<CreateSodConflict, SodConflictView>(SodConflicts)];
}
