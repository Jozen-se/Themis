using System.Globalization;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Identity;
using Themis.Kernel.Contracts.Messaging;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Identity;

/// <summary>
/// USER.CREATE (milestone 2 step 13; D-78, P13-5): an Active user. The subject is checked before the insert (R-MD-05,
/// user_subject_taken); the unique index ux_user_account_external_subject catches a race (RR-45). The system user's subject
/// and the subject of an anonymised user are taken like any other. INSTALLATION.BOOTSTRAP creates the first administrator
/// through this handler.
/// </summary>
internal sealed class CreateUserHandler : ICommandHandler<CreateUser, UserView>
{
    private readonly IIdentitySeam _seam;

    public CreateUserHandler(IIdentitySeam seam)
    {
        _seam = seam;
    }

    public async Task<Result<UserView>> HandleAsync(CreateUser command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        string subject = command.ExternalSubject.Trim();
        if (await UserStore.FindIdBySubjectAsync(context.UnitOfWork, subject, cancellationToken) is { } existing)
        {
            return Error.Rule(IdentityErrors.RuleUnique, IdentityErrors.UserSubjectTaken, $"User {existing} already has this external subject.");
        }

        await _seam.AfterDuplicateCheckAsync("USER.CREATE", cancellationToken);

        UserRow user = new(EntityId.New(), subject, command.DisplayName.Trim(), IdentityValidation.Trimmed(command.Email), command.IsServiceAccount!.Value, UserStatus.Active, AnonymisedAt: null, Version: 1);
        await UserStore.InsertAsync(context.UnitOfWork, user, context.Now, context.Principal.UserId, cancellationToken);
        context.Audit.Record(IdentityAudit.UserEntity, user.Id, IdentityAudit.UserChanges(null, user));
        context.Outbox.Publish(EventNames.Generated(IdentityAudit.UserType, "CREATE"), EventNames.DefaultSchemaVersion, IdentityAudit.UserType, user.Id, companyId: null, user.ToPayload());
        return user.ToView();
    }
}

/// <summary>
/// The start every command on an existing user shares (P13-5): load it, check the version (R-API-02) and that a user command
/// may touch it at all: neither the system user nor an anonymised one (R-DOC-01, transition_not_allowed).
/// </summary>
internal static class UserCommandStart
{
    public static async Task<Result<UserRow>> LoadAsync(ICommandContext context, Guid id, long expectedVersion, string verb, CancellationToken cancellationToken)
    {
        UserRow? user = await UserStore.FindAsync(context.UnitOfWork, id, cancellationToken);
        if (user is null)
        {
            return Error.NotFound(IdentityErrors.UserNotFound, $"User {id} does not exist.");
        }

        if (user.Version != expectedVersion)
        {
            return IdentityErrors.StaleVersion("User", id, user.Version, expectedVersion);
        }

        if (id == WellKnownUsers.System.Value)
        {
            return Error.Rule(IdentityErrors.RuleGuard, IdentityErrors.TransitionNotAllowed, $"USER.{verb} is not allowed on the system user.");
        }

        return user.AnonymisedAt is not null
            ? Error.Rule(IdentityErrors.RuleGuard, IdentityErrors.TransitionNotAllowed, $"USER.{verb} is not allowed on user {id}: it was anonymised (D-73).")
            : user;
    }

    public static Error WrongStatus(UserRow user, string verb) =>
        Error.Rule(IdentityErrors.RuleGuard, IdentityErrors.TransitionNotAllowed, $"USER.{verb} is not allowed on user {user.Id} in {user.Status}.");
}

/// <summary>USER.UPDATE (P13-5): the display name and the email together, on an Active or a Disabled user.</summary>
internal sealed class UpdateUserHandler : ICommandHandler<UpdateUser, UserView>
{
    public async Task<Result<UserView>> HandleAsync(UpdateUser command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        Result<UserRow> loaded = await UserCommandStart.LoadAsync(context, command.Id, command.ExpectedVersion, "UPDATE", cancellationToken);
        if (loaded.IsFailure)
        {
            return Result<UserView>.Failure(loaded.Errors);
        }

        UserRow before = loaded.Value;
        UserRow after = before with { DisplayName = command.DisplayName.Trim(), Email = IdentityValidation.Trimmed(command.Email), Version = before.Version + 1 };

        // Lock class 1 (R-LED-08, R-API-02): the versioned update; 0 rows means the first read was stale.
        if (await UserStore.UpdateAsync(context.UnitOfWork, after, command.ExpectedVersion, context.Now, context.Principal.UserId, cancellationToken) != 1)
        {
            return IdentityErrors.ChangedSince("User", before.Id, command.ExpectedVersion);
        }

        context.Audit.Record(IdentityAudit.UserEntity, after.Id, IdentityAudit.UserChanges(before, after));
        context.Outbox.Publish(EventNames.Generated(IdentityAudit.UserType, "UPDATE"), EventNames.DefaultSchemaVersion, IdentityAudit.UserType, after.Id, companyId: null, after.ToPayload());
        return after.ToView();
    }
}

/// <summary>USER.DISABLE and USER.ENABLE (P13-5): the status change with its reason, which the audit store writes as a reference and no event carries (D-73).</summary>
internal static class UserStatusChange
{
    public static async Task<Result<UserView>> ApplyAsync(ICommandContext context, Guid id, long expectedVersion, string verb, UserStatus from, UserStatus to, string reason, CancellationToken cancellationToken)
    {
        Result<UserRow> loaded = await UserCommandStart.LoadAsync(context, id, expectedVersion, verb, cancellationToken);
        if (loaded.IsFailure)
        {
            return Result<UserView>.Failure(loaded.Errors);
        }

        UserRow before = loaded.Value;
        if (before.Status != from)
        {
            return UserCommandStart.WrongStatus(before, verb);
        }

        UserRow after = before with { Status = to, Version = before.Version + 1 };
        if (await UserStore.UpdateAsync(context.UnitOfWork, after, expectedVersion, context.Now, context.Principal.UserId, cancellationToken) != 1)
        {
            return IdentityErrors.ChangedSince("User", id, expectedVersion);
        }

        Dictionary<string, FieldChange> changes = IdentityAudit.UserChanges(before, after);
        changes["reason"] = new FieldChange(null, reason.Trim());
        context.Audit.Record(IdentityAudit.UserEntity, id, changes);
        context.Outbox.Publish(EventNames.Generated(IdentityAudit.UserType, verb), EventNames.DefaultSchemaVersion, IdentityAudit.UserType, id, companyId: null, after.ToPayload());
        return after.ToView();
    }
}

internal sealed class DisableUserHandler : ICommandHandler<DisableUser, UserView>
{
    public Task<Result<UserView>> HandleAsync(DisableUser command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        return UserStatusChange.ApplyAsync(context, command.Id, command.ExpectedVersion, "DISABLE", UserStatus.Active, UserStatus.Disabled, command.Reason!, cancellationToken);
    }
}

internal sealed class EnableUserHandler : ICommandHandler<EnableUser, UserView>
{
    public Task<Result<UserView>> HandleAsync(EnableUser command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        return UserStatusChange.ApplyAsync(context, command.Id, command.ExpectedVersion, "ENABLE", UserStatus.Disabled, UserStatus.Active, command.Reason!, cancellationToken);
    }
}

/// <summary>
/// USER.ANONYMISE (P13-5; D-66, D-73, D-78). From Disabled (R-DOC-01). Class 1 is the user row by its versioned update; then, in
/// a statement after it, the guard that no assignment of the user is still to end (R-MD-03, user_has_assignments):
/// ROLE_ASSIGNMENT.ASSIGN holds the user row FOR SHARE, so an assignment made meanwhile is either seen here or refused there.
/// Then the effects in the same transaction: the fixed name, no email, the replaced subject, anonymised_at, and every
/// PersonalDataValue row of the user erased. Its audit event holds anonymisedAt, the version, the erased fields by name and
/// the reason, which gets a value row of its own after the erasure.
/// </summary>
internal sealed class AnonymiseUserHandler : ICommandHandler<AnonymiseUser, UserView>
{
    private readonly IIdentitySeam _seam;

    public AnonymiseUserHandler(IIdentitySeam seam)
    {
        _seam = seam;
    }

    public async Task<Result<UserView>> HandleAsync(AnonymiseUser command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;
        Result<UserRow> loaded = await UserCommandStart.LoadAsync(context, command.Id, command.ExpectedVersion, "ANONYMISE", cancellationToken);
        if (loaded.IsFailure)
        {
            return Result<UserView>.Failure(loaded.Errors);
        }

        UserRow before = loaded.Value;
        if (before.Status != UserStatus.Disabled)
        {
            return UserCommandStart.WrongStatus(before, "ANONYMISE");
        }

        // Lock class 1 (R-LED-08): the versioned update; 0 rows means a change since the read, another ANONYMISE included.
        UserRow locked = before with { Version = before.Version + 1 };
        if (await UserStore.UpdateAsync(unitOfWork, locked, command.ExpectedVersion, context.Now, context.Principal.UserId, cancellationToken) != 1)
        {
            return IdentityErrors.ChangedSince("User", before.Id, command.ExpectedVersion);
        }

        await _seam.AfterVersionedUpdateAsync("USER.ANONYMISE", before.Id, cancellationToken);

        // R-MD-03: in a statement after the row lock.
        IReadOnlyList<DatedAssignment> assignments = await RoleAssignmentStore.OfUserAsync(unitOfWork, before.Id, cancellationToken);
        int open = assignments.Count(assignment => assignment.HasNotEnded(context.Now));
        if (open > 0)
        {
            return Error.Rule(IdentityErrors.RuleErasure, IdentityErrors.UserHasAssignments, $"User {before.Id} has {open} role assignment(s) that have not ended; end them first.");
        }

        await UserStore.AnonymiseAsync(unitOfWork, before.Id, context.Now, cancellationToken);
        await UserStore.EraseValuesAsync(unitOfWork, before.Id, context.Now, cancellationToken);
        UserRow after = locked with { ExternalSubject = UserStore.AnonymisedSubject(before.Id), DisplayName = UserStore.AnonymisedName, Email = null, AnonymisedAt = context.Now };

        // R-AUD-01: the cleared fields by name, never their values.
        Dictionary<string, FieldChange> changes = new(StringComparer.Ordinal)
        {
            ["anonymisedAt"] = new FieldChange(null, context.Now.ToString("O", CultureInfo.InvariantCulture)),
            ["erasedFields"] = new FieldChange(null, before.Email is null ? "externalSubject,displayName" : "externalSubject,displayName,email"),
            ["reason"] = new FieldChange(null, command.Reason!.Trim()),
            ["version"] = new FieldChange(before.Version.ToString(CultureInfo.InvariantCulture), after.Version.ToString(CultureInfo.InvariantCulture)),
        };
        context.Audit.Record(IdentityAudit.UserEntity, after.Id, changes);
        context.Outbox.Publish(EventNames.Generated(IdentityAudit.UserType, "ANONYMISE"), EventNames.DefaultSchemaVersion, IdentityAudit.UserType, after.Id, companyId: null, after.ToPayload());
        return after.ToView();
    }
}

/// <summary>Shape checks of USER.CREATE (RR-51; P13-5).</summary>
internal sealed class CreateUserValidator : ICommandValidator<CreateUser>
{
    public IEnumerable<Error> Validate(CreateUser command)
    {
        ArgumentNullException.ThrowIfNull(command);
        foreach (Error error in IdentityValidation.Text(command.ExternalSubject, IdentityErrors.ExternalSubjectRequired, IdentityErrors.ExternalSubjectTooLong, "externalSubject", "The external subject", IdentityValidation.SubjectMaxLength)
            .Concat(IdentityValidation.DisplayName(command.DisplayName))
            .Concat(IdentityValidation.Email(command.Email)))
        {
            yield return error;
        }

        if (command.ExternalSubject?.Trim().StartsWith(UserStore.AnonymisedSubjectPrefix, StringComparison.OrdinalIgnoreCase) == true)
        {
            yield return Error.Validation(IdentityErrors.ExternalSubjectReserved, $"A subject that starts with \"{UserStore.AnonymisedSubjectPrefix}\" is kept for anonymised users.", details: IdentityValidation.Field("externalSubject"));
        }

        if (command.IsServiceAccount is null)
        {
            yield return Error.Validation(IdentityErrors.IsServiceAccountRequired, "A user names whether it is a service account (true or false).", details: IdentityValidation.Field("isServiceAccount"));
        }
    }
}

/// <summary>Shape checks of USER.UPDATE (RR-51; P13-5).</summary>
internal sealed class UpdateUserValidator : ICommandValidator<UpdateUser>
{
    public IEnumerable<Error> Validate(UpdateUser command)
    {
        ArgumentNullException.ThrowIfNull(command);
        return IdentityValidation.DisplayName(command.DisplayName).Concat(IdentityValidation.Email(command.Email));
    }
}

/// <summary>The reason of USER.DISABLE, USER.ENABLE and USER.ANONYMISE (RR-51; P13-5): required, at most 500 characters.</summary>
internal sealed class UserReasonValidator : ICommandValidator<DisableUser>, ICommandValidator<EnableUser>, ICommandValidator<AnonymiseUser>
{
    public IEnumerable<Error> Validate(DisableUser command) => IdentityValidation.Reason(command?.Reason);

    public IEnumerable<Error> Validate(EnableUser command) => IdentityValidation.Reason(command?.Reason);

    public IEnumerable<Error> Validate(AnonymiseUser command) => IdentityValidation.Reason(command?.Reason);
}

/// <summary>The scope of a command on an existing user: installation scope once the user is loaded (Build Brief, Authorisation); a missing user is 404.</summary>
internal sealed class UserScopeResolver : IScopeResolver<UpdateUser>, IScopeResolver<DisableUser>, IScopeResolver<EnableUser>, IScopeResolver<AnonymiseUser>
{
    public Task<Result<RequestScope>> ResolveAsync(UpdateUser request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) => ResolveAsync(request.Id, unitOfWork, cancellationToken);

    public Task<Result<RequestScope>> ResolveAsync(DisableUser request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) => ResolveAsync(request.Id, unitOfWork, cancellationToken);

    public Task<Result<RequestScope>> ResolveAsync(EnableUser request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) => ResolveAsync(request.Id, unitOfWork, cancellationToken);

    public Task<Result<RequestScope>> ResolveAsync(AnonymiseUser request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) => ResolveAsync(request.Id, unitOfWork, cancellationToken);

    private static async Task<Result<RequestScope>> ResolveAsync(Guid id, IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        return await UserStore.FindAsync(unitOfWork, id, cancellationToken) is null
            ? Error.NotFound(IdentityErrors.UserNotFound, $"User {id} does not exist.")
            : RequestScope.Installation;
    }
}

/// <summary>GET one user (USER.READ): 404 when it does not exist; the ETag is its version.</summary>
internal sealed class GetUserHandler : IQueryHandler<GetUser, UserView>
{
    public async Task<Result<UserView>> HandleAsync(GetUser query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        UserRow? user = await UserStore.FindAsync(context.UnitOfWork, query.Id, cancellationToken);
        return user is null ? Error.NotFound(IdentityErrors.UserNotFound, $"User {query.Id} does not exist.") : user.ToView();
    }
}

/// <summary>GET the users (USER.READ), paged in order of id; the system user and anonymised users are listed.</summary>
internal sealed class ListUsersHandler : IQueryHandler<ListUsers, UserPage>
{
    public async Task<Result<UserPage>> HandleAsync(ListUsers query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        Result<int> limit = IdentityValidation.Limit(query.Limit);
        if (limit.IsFailure)
        {
            return Result<UserPage>.Failure(limit.Errors);
        }

        // One row more than the page tells whether another page follows.
        IReadOnlyList<UserRow> rows = await UserStore.ListAsync(context.UnitOfWork, query.After, limit.Value + 1, cancellationToken);
        UserView[] items = [.. rows.Take(limit.Value).Select(row => row.ToView())];
        return new UserPage(items, rows.Count > limit.Value ? items[^1].Id : null);
    }
}
