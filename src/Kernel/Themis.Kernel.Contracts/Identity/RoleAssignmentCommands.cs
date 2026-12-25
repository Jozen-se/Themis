using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Contracts.Identity;

/// <summary>
/// ROLE_ASSIGNMENT.ASSIGN (milestone 2 step 13; D-70, D-78, P13-7): a role for a user in a company, narrowed to one of its
/// sites when siteId is given, from validFrom (inclusive) to validTo (exclusive, open when left out) on the company's
/// business date. Installation scope and Sensitive, because a new company has no assignment that could authorise its first
/// one. The user is Active, not anonymised and not the system user (R-SEC-01, user_not_active), the company is not Inactive
/// (company_not_active) and validFrom is not before the company's business date (400). For every day from validFrom on the
/// user may hold no conflict pair in one company, and none anywhere in the installation when the pair has an
/// installation-scope permission (R-SEC-02, segregation_of_duties_conflict). A user may assign a role to themself. Locks:
/// the access control lock (Lock order, class 0b), the user row, the role row, the company row, the last three FOR SHARE.
/// </summary>
[CommandRules("D-70", "D-78", "R-LED-08", "R-SEC-01", "R-SEC-02", "R-TIME-01")]
[CommandAudits("RoleAssignment")]
[CommandEvents("ROLE_ASSIGNMENT_ASSIGNED")]
[CommandErrors("user_required", "role_required", "company_required", "valid_from_required", "date_out_of_range", "valid_to_not_after_valid_from", "user_unknown", "role_unknown", "company_unknown", "site_unknown", "site_other_company", "valid_from_before_business_date", "user_not_active", "company_not_active", "segregation_of_duties_conflict")]
[Command("ROLE_ASSIGNMENT.ASSIGN")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record AssignRole(
    Guid UserId,
    Guid RoleId,
    Guid CompanyId,
    [property: RequiredMember] BusinessDate? ValidFrom,
    BusinessDate? ValidTo = null,
    Guid? SiteId = null) : ICommand<RoleAssignmentView>, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>
/// ROLE_ASSIGNMENT.END (P13-7): sets valid_to on the current version (R-API-02). The date lies from the company's business
/// date, or from valid_from when the assignment has not started, up to the current valid_to (400,
/// valid_to_out_of_range). Two equal dates make an empty period, which is never valid; that is how an assignment that has
/// not started is taken back. No row is ever deleted.
/// </summary>
[CommandRules("D-78", "R-API-02", "R-TIME-01")]
[CommandAudits("RoleAssignment")]
[CommandEvents("ROLE_ASSIGNMENT_ENDED")]
[CommandErrors("valid_to_required", "date_out_of_range", "role_assignment_not_found", "version_stale", "valid_to_out_of_range")]
[Command("ROLE_ASSIGNMENT.END")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record EndRoleAssignment(Guid Id, [property: RequiredMember] BusinessDate? ValidTo, long ExpectedVersion) : ICommand<RoleAssignmentView>, IVersionedCommand;

/// <summary>A role assignment: who holds which role where, from validFrom (inclusive) to validTo (exclusive), who assigned it, and its version (R-API-02).</summary>
public sealed record RoleAssignmentView(
    Guid Id,
    Guid UserId,
    Guid RoleId,
    Guid CompanyId,
    Guid? SiteId,
    BusinessDate ValidFrom,
    BusinessDate? ValidTo,
    Guid AssignedBy,
    long Version) : IVersionedResult;

/// <summary>One page of role assignments in order of id, which is the order of creation; <c>next</c> is the <c>after</c> of the next page, null on the last.</summary>
public sealed record RoleAssignmentPage(IReadOnlyList<RoleAssignmentView> Items, Guid? Next);

/// <summary>GET /v1/kernel/role-assignments/{id} (ROLE_ASSIGNMENT.READ, D-47): a missing assignment is 404; the ETag is the version ROLE_ASSIGNMENT.END needs.</summary>
[Query("ROLE_ASSIGNMENT.READ")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record GetRoleAssignment(Guid Id) : IQuery<RoleAssignmentView>, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>
/// GET /v1/kernel/role-assignments?userId=&amp;roleId=&amp;companyId=&amp;after=&amp;limit= (ROLE_ASSIGNMENT.READ): the assignments,
/// ended ones included, filtered by any of user, role and company, in order of id and paged as <see cref="ListUsers"/>.
/// </summary>
[Query("ROLE_ASSIGNMENT.READ")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record ListRoleAssignments(Guid? UserId = null, Guid? RoleId = null, Guid? CompanyId = null, Guid? After = null, int? Limit = null) : IQuery<RoleAssignmentPage>, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>The role assignment routes (P13-7; Build Brief, API conventions).</summary>
public static class RoleAssignmentRoutes
{
    public const string RoleAssignments = "/v1/kernel/role-assignments";
    public const string RoleAssignment = "/v1/kernel/role-assignments/{id}";
    public const string RoleAssignmentEnd = "/v1/kernel/role-assignments/{id}/end";

    /// <summary>The command routes the composition root maps through the kernel pipeline.</summary>
    public static IReadOnlyList<ICommandRoute> Commands { get; } =
    [
        new CommandRoute<AssignRole, RoleAssignmentView>(RoleAssignments),
        new CommandRoute<EndRoleAssignment, RoleAssignmentView>(RoleAssignmentEnd),
    ];
}

/// <summary>
/// ROLE_ASSIGNMENT.RECOVER (milestone 2 step 13; D-78, P13-7): an operator command that assigns ACCESS_ADMINISTRATOR in the
/// named company to an existing Active user from the company's business date, with no end and with the checks and locks of
/// ROLE_ASSIGNMENT.ASSIGN. It repairs an installation where no user can assign roles any more. The operator name and the
/// reason are in the audit event and the outbox event.
/// </summary>
[CommandRules("D-70", "D-78", "R-LED-08", "R-SEC-01", "R-SEC-02", "R-TIME-01")]
[CommandAudits("RoleAssignment")]
[CommandEvents("ROLE_ASSIGNMENT_ASSIGNED")]
[CommandErrors("operator_name_required", "operator_name_too_long", "reason_required", "reason_too_long", "external_subject_required", "company_code_required", "user_unknown", "company_unknown", "user_not_active", "company_not_active", "segregation_of_duties_conflict")]
[Command("ROLE_ASSIGNMENT.RECOVER")]
[OperatorCommand]
[ScopeKinds(ScopeKind.Installation)]
public sealed record RecoverAccessAdministrator(string ExternalSubject, Code CompanyCode, string? OperatorName, string? Reason) : ICommand<RoleAssignmentView>, IScopedRequest, IOperatorCommand
{
    public RequestScope Scope => RequestScope.Installation;
}
