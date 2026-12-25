using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Contracts.Identity;

/// <summary>The codes of the roles Themis ships or creates with an installation (D-78; Specification, Role and Operator commands).</summary>
public static class SystemRoles
{
    /// <summary>The one shipped system role: every user, role and role assignment command and read; no command changes it.</summary>
    public const string AccessAdministrator = "ACCESS_ADMINISTRATOR";
}

/// <summary>
/// The identity part of INSTALLATION.BOOTSTRAP (milestone 2 step 13; D-78, P13-2), implemented in Themis.Kernel.Identity on
/// the command's unit of work: the five owner roles, the five master data domains, and the first administrator's assignment
/// of ACCESS_ADMINISTRATOR in the first company from its business date with no end, by the checks of ROLE_ASSIGNMENT.ASSIGN.
/// It writes one audit event and one outbox event per row through the command's context, and it relies on the access control
/// lock (Lock order, class 0b) the caller has taken before its first row lock. The user itself is created by USER.CREATE's handler.
/// </summary>
public interface IInstallationIdentity
{
    Task<Result<RoleAssignmentView>> CreateAsync(ICommandContext context, Guid administratorUserId, Guid companyId, CancellationToken cancellationToken);
}
