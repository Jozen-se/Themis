using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Identity;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Identity;

/// <summary>The segregation of duties check of a COMPANY.UPDATE that changes the time zone (milestone 2 step 13, release 13-4; R-SEC-02, D-70, D-78): the check of ROLE.SET_PERMISSIONS, for the users of one company.</summary>
internal sealed class CompanyAccessCheck : ICompanyAccessCheck
{
    private readonly PermissionCatalogue _permissions;

    public CompanyAccessCheck(PermissionCatalogue permissions)
    {
        _permissions = permissions;
    }

    public Task<Result> CheckAsync(ICommandContext context, Guid companyId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        return CheckCoreAsync(context, companyId, cancellationToken).ThenResetRoleAsync(context.UnitOfWork, cancellationToken);
    }

    private async Task<Result> CheckCoreAsync(ICommandContext context, Guid companyId, CancellationToken cancellationToken)
    {
        IUnitOfWork unitOfWork = context.UnitOfWork;
        IReadOnlyList<DatedAssignment> assignments = await RoleAssignmentStore.OfCompanyUsersAsync(unitOfWork, companyId, cancellationToken);
        // Whether an assignment has ended is judged in the new zone too: a move to the west can bring back one that ended today.
        HashSet<Guid> users = [.. assignments.Where(assignment => assignment.CompanyId == companyId && assignment.HasNotEnded(context.Now)).Select(assignment => assignment.UserId)];
        return SegregationOfDuties.CheckAssignments(
            assignments.Where(assignment => users.Contains(assignment.UserId)).Select(assignment => assignment.HeldFrom(context.Now)),
            await RoleStore.ConflictsAsync(unitOfWork, cancellationToken),
            SegregationOfDuties.InstallationScope(_permissions.Definition));
    }
}
