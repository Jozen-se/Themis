using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Identity;
using Themis.Kernel.Contracts.Messaging;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Identity;

/// <summary>What an assignment names; a null start means the company's business date, as RECOVER and the bootstrap assign.</summary>
internal sealed record NewRoleAssignment(Guid UserId, Guid RoleId, Guid CompanyId, Guid? SiteId, BusinessDate? ValidFrom, BusinessDate? ValidTo);

/// <summary>
/// The one way a role assignment is made (milestone 2 step 13; R-SEC-01, R-SEC-02, D-70, D-78, P13-7), shared by
/// ROLE_ASSIGNMENT.ASSIGN, ROLE_ASSIGNMENT.RECOVER and INSTALLATION.BOOTSTRAP. The caller holds the access control lock (Lock
/// order, class 0b). Then the user row, the role row and the company row FOR SHARE, the checks in the order of the
/// Specification, the insert, and the segregation of duties check over the user's assignments as they now stand, from
/// valid_from on. A rejection rolls the insert back to the savepoint (R-API-03).
/// </summary>
internal static class RoleAssigner
{
    public static async Task<Result<RoleAssignmentView>> AssignAsync(ICommandContext context, PermissionCatalogue permissions, NewRoleAssignment request, string? operatorName, string? reason, CancellationToken cancellationToken)
    {
        IUnitOfWork unitOfWork = context.UnitOfWork;
        if (await RoleAssignmentStore.LockUserAsync(unitOfWork, request.UserId, cancellationToken) is not { } userStatus)
        {
            return Error.Validation(IdentityErrors.UserUnknown, $"User {request.UserId} does not exist.", details: IdentityValidation.Field("userId"));
        }

        if (!await RoleAssignmentStore.LockRoleAsync(unitOfWork, request.RoleId, cancellationToken))
        {
            return Error.Validation(IdentityErrors.RoleUnknown, $"Role {request.RoleId} does not exist.", details: IdentityValidation.Field("roleId"));
        }

        if (await RoleAssignmentStore.LockCompanyAsync(unitOfWork, request.CompanyId, cancellationToken) is not { } company)
        {
            return Error.Validation(IdentityErrors.CompanyUnknown, $"Company {request.CompanyId} does not exist.", details: IdentityValidation.Field("companyId"));
        }

        if (request.SiteId is { } siteId)
        {
            Guid? siteCompany = await RoleAssignmentStore.SiteCompanyAsync(unitOfWork, siteId, cancellationToken);
            if (siteCompany is null)
            {
                return Error.Validation(IdentityErrors.SiteUnknown, $"Site {siteId} does not exist.", details: IdentityValidation.Field("siteId"));
            }

            if (siteCompany != request.CompanyId)
            {
                return Error.Validation(IdentityErrors.SiteOtherCompany, $"Site {siteId} belongs to another company than {request.CompanyId}.", details: IdentityValidation.Field("siteId"));
            }
        }

        // R-TIME-01: the start is not before the business date in the company.
        BusinessDate today = BusinessDate.InZone(context.Now, company.TimeZone);
        BusinessDate validFrom = request.ValidFrom ?? today;
        if (validFrom < today)
        {
            return Error.Validation(IdentityErrors.ValidFromBeforeBusinessDate, $"An assignment starts on the company's business date {today} or later, not on {validFrom}.", details: IdentityValidation.Field("validFrom"));
        }

        // R-SEC-01: an anonymised user is Disabled for good, and the system user never acts through the API.
        if (userStatus != UserStatus.Active || request.UserId == WellKnownUsers.System.Value)
        {
            return Error.Rule(IdentityErrors.RuleAccess, IdentityErrors.UserNotActive, $"User {request.UserId} is not an Active user who can hold a role.");
        }

        if (company.Status == CompanyStatus.Inactive)
        {
            return Error.Rule(IdentityErrors.RuleAccess, IdentityErrors.CompanyNotActive, $"Company {request.CompanyId} is Inactive.");
        }

        RoleAssignmentView assignment = new(EntityId.New(), request.UserId, request.RoleId, request.CompanyId, request.SiteId, validFrom, request.ValidTo, context.Principal.UserId.Value, Version: 1);
        await RoleAssignmentStore.InsertAsync(unitOfWork, assignment, context.Now, context.Principal.UserId, cancellationToken);

        // R-SEC-02, D-70: every moment from the start of valid_from in the company on, the new assignment among the user's others.
        DateTimeOffset start = DayStart.Earliest(validFrom, company.TimeZone);
        DateTimeOffset from = start > context.Now ? start : context.Now;
        IReadOnlyList<DatedAssignment> assignments = await RoleAssignmentStore.OfUserAsync(unitOfWork, request.UserId, cancellationToken);
        Result check = SegregationOfDuties.CheckAssignments(
            assignments.Select(row => row.HeldFrom(from)),
            await RoleStore.ConflictsAsync(unitOfWork, cancellationToken),
            SegregationOfDuties.InstallationScope(permissions.Definition));
        if (check.IsFailure)
        {
            return Result<RoleAssignmentView>.Failure(check.Errors);
        }

        Dictionary<string, FieldChange> changes = IdentityAudit.AssignmentChanges(null, assignment);
        if (operatorName is not null)
        {
            // D-78: the system user is the actor; the operator name and the reason say who acted and why.
            changes["operatorName"] = new FieldChange(null, operatorName);
            changes["reason"] = new FieldChange(null, reason);
        }

        context.Audit.Record(IdentityAudit.RoleAssignmentEntity, assignment.Id, changes);
        context.Outbox.Publish(EventNames.Generated(IdentityAudit.RoleAssignmentType, "ASSIGN"), EventNames.DefaultSchemaVersion, IdentityAudit.RoleAssignmentType, assignment.Id, assignment.CompanyId, RoleAssignmentEventPayload.From(assignment, operatorName, reason));
        return assignment;
    }
}

/// <summary>ROLE_ASSIGNMENT.ASSIGN (P13-7): the access control lock, then <see cref="RoleAssigner"/>. assigned_by is the principal; a user may assign to themself.</summary>
internal sealed class AssignRoleHandler : ICommandHandler<AssignRole, RoleAssignmentView>
{
    private readonly IIdentitySeam _seam;
    private readonly PermissionCatalogue _permissions;

    public AssignRoleHandler(IIdentitySeam seam, PermissionCatalogue permissions)
    {
        _seam = seam;
        _permissions = permissions;
    }

    public async Task<Result<RoleAssignmentView>> HandleAsync(AssignRole command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);

        // Lock order class 0b (R-LED-08): before any row lock; every read of the check comes after it.
        await context.UnitOfWork.LockAccessControlAsync(cancellationToken);
        await _seam.AfterAccessLockAsync("ROLE_ASSIGNMENT.ASSIGN", cancellationToken);
        return await RoleAssigner.AssignAsync(context, _permissions, new NewRoleAssignment(command.UserId, command.RoleId, command.CompanyId, command.SiteId, command.ValidFrom!.Value, command.ValidTo), operatorName: null, reason: null, cancellationToken);
    }
}

/// <summary>ROLE_ASSIGNMENT.RECOVER (P13-7; D-78): ACCESS_ADMINISTRATOR for the user of the subject in the company of the code, from its business date with no end.</summary>
internal sealed class RecoverAccessAdministratorHandler : ICommandHandler<RecoverAccessAdministrator, RoleAssignmentView>
{
    private readonly IIdentitySeam _seam;
    private readonly PermissionCatalogue _permissions;

    public RecoverAccessAdministratorHandler(IIdentitySeam seam, PermissionCatalogue permissions)
    {
        _seam = seam;
        _permissions = permissions;
    }

    public async Task<Result<RoleAssignmentView>> HandleAsync(RecoverAccessAdministrator command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;
        await unitOfWork.LockAccessControlAsync(cancellationToken);
        await _seam.AfterAccessLockAsync("ROLE_ASSIGNMENT.RECOVER", cancellationToken);

        if (await UserStore.FindIdBySubjectAsync(unitOfWork, command.ExternalSubject.Trim(), cancellationToken) is not { } userId)
        {
            return Error.Validation(IdentityErrors.UserUnknown, "No user has this external subject.", details: IdentityValidation.Field("externalSubject"));
        }

        if (await RoleAssignmentStore.CompanyIdByCodeAsync(unitOfWork, command.CompanyCode, cancellationToken) is not { } companyId)
        {
            return Error.Validation(IdentityErrors.CompanyUnknown, $"Company {command.CompanyCode} does not exist.", details: IdentityValidation.Field("companyCode"));
        }

        Guid roleId = await AccessAdministratorRole.IdAsync(unitOfWork, cancellationToken);
        return await RoleAssigner.AssignAsync(context, _permissions, new NewRoleAssignment(userId, roleId, companyId, SiteId: null, ValidFrom: null, ValidTo: null), command.OperatorName!.Trim(), command.Reason!.Trim(), cancellationToken);
    }
}

/// <summary>The shipped role, which Themis.Migrator seeds with the permission catalogue on every run (D-78, P13-4).</summary>
internal static class AccessAdministratorRole
{
    public static async Task<Guid> IdAsync(IUnitOfWork unitOfWork, CancellationToken cancellationToken) =>
        (await RoleStore.FindByCodeAsync(unitOfWork, SystemRoles.AccessAdministrator, cancellationToken))?.Id
            ?? throw new InvalidOperationException($"The role {SystemRoles.AccessAdministrator} is missing: run Themis.Migrator, which seeds it with the permission catalogue (D-78).");
}

/// <summary>
/// ROLE_ASSIGNMENT.END (P13-7): valid_to on the current version, from the company's business date, or from valid_from when that is
/// later, up to the current valid_to. It takes no access control lock: ending an assignment can create no conflict.
/// </summary>
internal sealed class EndRoleAssignmentHandler : ICommandHandler<EndRoleAssignment, RoleAssignmentView>
{
    public async Task<Result<RoleAssignmentView>> HandleAsync(EndRoleAssignment command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;
        RoleAssignmentView? before = await RoleAssignmentStore.FindAsync(unitOfWork, command.Id, cancellationToken);
        if (before is null)
        {
            return Error.NotFound(IdentityErrors.RoleAssignmentNotFound, $"Role assignment {command.Id} does not exist.");
        }

        if (before.Version != command.ExpectedVersion)
        {
            return IdentityErrors.StaleVersion("Role assignment", command.Id, before.Version, command.ExpectedVersion);
        }

        // R-TIME-01: the business date in the assignment's company.
        BusinessDate today = BusinessDate.InZone(context.Now, await RoleAssignmentStore.CompanyTimeZoneAsync(unitOfWork, before.CompanyId, cancellationToken));
        BusinessDate earliest = before.ValidFrom > today ? before.ValidFrom : today;
        BusinessDate validTo = command.ValidTo!.Value;
        if (validTo < earliest || (before.ValidTo is { } latest && validTo > latest))
        {
            return Error.Validation(IdentityErrors.ValidToOutOfRange,
                $"The assignment ends on {earliest} at the earliest{(before.ValidTo is { } end ? $" and on {end}, its present end, at the latest" : string.Empty)}, not on {validTo}.", details: IdentityValidation.Field("validTo"));
        }

        // Lock class 1 (R-LED-08, R-API-02): the versioned update; 0 rows means the first read was stale.
        RoleAssignmentView after = before with { ValidTo = validTo, Version = before.Version + 1 };
        if (await RoleAssignmentStore.EndAsync(unitOfWork, after, command.ExpectedVersion, context.Now, context.Principal.UserId, cancellationToken) != 1)
        {
            return IdentityErrors.ChangedSince("Role assignment", before.Id, command.ExpectedVersion);
        }

        context.Audit.Record(IdentityAudit.RoleAssignmentEntity, after.Id, IdentityAudit.AssignmentChanges(before, after));
        context.Outbox.Publish(EventNames.Generated(IdentityAudit.RoleAssignmentType, "END"), EventNames.DefaultSchemaVersion, IdentityAudit.RoleAssignmentType, after.Id, after.CompanyId, RoleAssignmentEventPayload.From(after));
        return after;
    }
}

/// <summary>Shape checks of ROLE_ASSIGNMENT.ASSIGN (RR-51; P13-7).</summary>
internal sealed class AssignRoleValidator : ICommandValidator<AssignRole>
{
    public IEnumerable<Error> Validate(AssignRole command)
    {
        ArgumentNullException.ThrowIfNull(command);
        Error?[] required =
        [
            IdentityValidation.RequiredId(command.UserId, IdentityErrors.UserRequired, "userId", "A user"),
            IdentityValidation.RequiredId(command.RoleId, IdentityErrors.RoleRequired, "roleId", "A role"),
            IdentityValidation.RequiredId(command.CompanyId, IdentityErrors.CompanyRequired, "companyId", "A company"),
            command.ValidFrom is null ? Error.Validation(IdentityErrors.ValidFromRequired, "The date the assignment starts is required.", details: IdentityValidation.Field("validFrom")) : null,
            command.ValidFrom is { } from && command.ValidTo is { } to && to <= from
                ? Error.Validation(IdentityErrors.ValidToNotAfterValidFrom, $"The end {to} is not after the start {from}: valid_to is the first day the assignment is no longer valid.", details: IdentityValidation.Field("validTo"))
                : null,
        ];
        return required.OfType<Error>().Concat(BusinessDateRange.Check(("validFrom", command.ValidFrom), ("validTo", command.ValidTo)));
    }
}

/// <summary>Shape checks of ROLE_ASSIGNMENT.END (RR-51; P13-7).</summary>
internal sealed class EndRoleAssignmentValidator : ICommandValidator<EndRoleAssignment>
{
    public IEnumerable<Error> Validate(EndRoleAssignment command)
    {
        ArgumentNullException.ThrowIfNull(command);
        return command.ValidTo is null
            ? [Error.Validation(IdentityErrors.ValidToRequired, "The date the assignment ends is required.", details: IdentityValidation.Field("validTo"))]
            : BusinessDateRange.Check(("validTo", command.ValidTo));
    }
}

/// <summary>Shape checks of ROLE_ASSIGNMENT.RECOVER (RR-51; P13-7).</summary>
internal sealed class RecoverAccessAdministratorValidator : ICommandValidator<RecoverAccessAdministrator>
{
    public IEnumerable<Error> Validate(RecoverAccessAdministrator command)
    {
        ArgumentNullException.ThrowIfNull(command);
        foreach (Error error in OperatorCommandValidation.Validate(command))
        {
            yield return error;
        }

        if (string.IsNullOrWhiteSpace(command.ExternalSubject))
        {
            yield return Error.Validation(IdentityErrors.ExternalSubjectRequired, "The external subject of the user is required.", details: IdentityValidation.Field("externalSubject"));
        }

        if (command.CompanyCode.Value is null)
        {
            yield return Error.Validation(IdentityErrors.CompanyCodeRequired, "The code of the company is required.", details: IdentityValidation.Field("companyCode"));
        }
    }
}

/// <summary>The scope of ROLE_ASSIGNMENT.END: installation scope once the assignment is loaded; a missing one is 404.</summary>
internal sealed class RoleAssignmentScopeResolver : IScopeResolver<EndRoleAssignment>
{
    public async Task<Result<RequestScope>> ResolveAsync(EndRoleAssignment request, IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return await RoleAssignmentStore.FindAsync(unitOfWork, request.Id, cancellationToken) is null
            ? Error.NotFound(IdentityErrors.RoleAssignmentNotFound, $"Role assignment {request.Id} does not exist.")
            : RequestScope.Installation;
    }
}

/// <summary>GET one role assignment (ROLE_ASSIGNMENT.READ): 404 when it does not exist; the ETag is the version END needs.</summary>
internal sealed class GetRoleAssignmentHandler : IQueryHandler<GetRoleAssignment, RoleAssignmentView>
{
    public async Task<Result<RoleAssignmentView>> HandleAsync(GetRoleAssignment query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        RoleAssignmentView? assignment = await RoleAssignmentStore.FindAsync(context.UnitOfWork, query.Id, cancellationToken);
        return assignment is null ? Error.NotFound(IdentityErrors.RoleAssignmentNotFound, $"Role assignment {query.Id} does not exist.") : assignment;
    }
}

/// <summary>GET the role assignments (ROLE_ASSIGNMENT.READ) by user, role or company, paged in order of id; ended ones are listed.</summary>
internal sealed class ListRoleAssignmentsHandler : IQueryHandler<ListRoleAssignments, RoleAssignmentPage>
{
    public async Task<Result<RoleAssignmentPage>> HandleAsync(ListRoleAssignments query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        Result<int> limit = IdentityValidation.Limit(query.Limit);
        if (limit.IsFailure)
        {
            return Result<RoleAssignmentPage>.Failure(limit.Errors);
        }

        // One row more than the page tells whether another page follows.
        IReadOnlyList<RoleAssignmentView> rows = await RoleAssignmentStore.ListAsync(context.UnitOfWork, query, limit.Value + 1, cancellationToken);
        RoleAssignmentView[] items = [.. rows.Take(limit.Value)];
        return new RoleAssignmentPage(items, rows.Count > limit.Value ? items[^1].Id : null);
    }
}
