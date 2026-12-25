using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;

namespace Themis.Kernel.Contracts.Identity;

/// <summary>
/// USER.CREATE (milestone 2 step 13; D-78, P13-5): an Active user for an identity provider subject; no user is created at
/// sign-in (D-12). Installation scope and Sensitive. The external subject holds 1 to 255 characters and is unique per
/// installation (R-MD-05, user_subject_taken); the display name 1 to 200; the email, when given, at most 320 with one @.
/// The display name and the email are personal data (D-73): audit events refer to them, and USER_CREATED carries the id,
/// the status and the service account flag only.
/// </summary>
[CommandRules("D-73", "D-78", "R-MD-05", "RR-45")]
[CommandAudits("User")]
[CommandEvents("USER_CREATED")]
[CommandErrors("external_subject_required", "external_subject_too_long", "external_subject_reserved", "display_name_required", "display_name_too_long", "email_too_long", "email_invalid", "is_service_account_required", "user_subject_taken")]
[Command("USER.CREATE")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record CreateUser(
    string ExternalSubject,
    string DisplayName,
    [property: RequiredMember] bool? IsServiceAccount,
    string? Email = null) : ICommand<UserView>, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>
/// USER.UPDATE (P13-5): the display name and the email together, on the current version (R-API-02); an omitted email clears
/// it. The system user and an anonymised user take no user command (R-DOC-01, transition_not_allowed).
/// </summary>
[CommandRules("D-73", "D-78", "R-API-02", "R-DOC-01")]
[CommandAudits("User")]
[CommandEvents("USER_UPDATED")]
[CommandErrors("display_name_required", "display_name_too_long", "email_too_long", "email_invalid", "user_not_found", "version_stale", "transition_not_allowed")]
[Command("USER.UPDATE")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record UpdateUser(Guid Id, string DisplayName, long ExpectedVersion, string? Email = null) : ICommand<UserView>, IVersionedCommand;

/// <summary>
/// USER.DISABLE (P13-5): Active to Disabled on the current version, with a reason of 1 to 500 characters. The user is refused
/// from the next request on (403 user_disabled). A user may disable themself; an installation where nobody can assign roles
/// is repaired with the operator tool (D-78).
/// </summary>
[CommandRules("D-78", "R-API-02", "R-DOC-01")]
[CommandAudits("User")]
[CommandEvents("USER_DISABLED")]
[CommandErrors("reason_required", "reason_too_long", "user_not_found", "version_stale", "transition_not_allowed")]
[Command("USER.DISABLE")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record DisableUser(Guid Id, string? Reason, long ExpectedVersion) : ICommand<UserView>, IVersionedCommand;

/// <summary>USER.ENABLE (P13-5): Disabled to Active on the current version, with a reason; an anonymised user stays Disabled (R-DOC-01, transition_not_allowed).</summary>
[CommandRules("D-78", "R-API-02", "R-DOC-01")]
[CommandAudits("User")]
[CommandEvents("USER_ENABLED")]
[CommandErrors("reason_required", "reason_too_long", "user_not_found", "version_stale", "transition_not_allowed")]
[Command("USER.ENABLE")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record EnableUser(Guid Id, string? Reason, long ExpectedVersion) : ICommand<UserView>, IVersionedCommand;

/// <summary>
/// USER.ANONYMISE (P13-5; D-73, D-78): erases a user's personal data. This cannot be undone. The user is Disabled and not the
/// system user (transition_not_allowed) and has no role assignment that has not ended (R-MD-03, user_has_assignments). The
/// display name becomes a fixed text, the email is emptied, the external subject becomes anonymised:&lt;user id&gt;, every
/// PersonalDataValue row of the user loses its value, and anonymised_at is set; after that every user command on the row is
/// refused (transition_not_allowed). The reason must hold no personal data: it is written after the erasure.
/// </summary>
[CommandRules("D-66", "D-73", "D-78", "R-API-02", "R-DOC-01", "R-MD-03")]
[CommandAudits("User")]
[CommandEvents("USER_ANONYMISED")]
[CommandErrors("reason_required", "reason_too_long", "user_not_found", "version_stale", "transition_not_allowed", "user_has_assignments")]
[Command("USER.ANONYMISE")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record AnonymiseUser(Guid Id, string? Reason, long ExpectedVersion) : ICommand<UserView>, IVersionedCommand;

/// <summary>A user as the commands and queries return it, with its version (R-API-02). An anonymised user shows the fixed name and no email.</summary>
public sealed record UserView(
    Guid Id,
    string ExternalSubject,
    string DisplayName,
    string? Email,
    bool IsServiceAccount,
    UserStatus Status,
    DateTimeOffset? AnonymisedAt,
    long Version) : IVersionedResult;

/// <summary>One page of users in order of id, which is the order of creation; <c>next</c> is the <c>after</c> of the next page, null on the last.</summary>
public sealed record UserPage(IReadOnlyList<UserView> Items, Guid? Next);

/// <summary>GET /v1/kernel/users/{id} (USER.READ, D-47): installation scope; a missing user is 404; the ETag is the version.</summary>
[Query("USER.READ")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record GetUser(Guid Id) : IQuery<UserView>, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>
/// GET /v1/kernel/users?after=&amp;limit= (USER.READ): the users in order of id, those after the given id, at most limit a page
/// (1 to <see cref="IdentityPaging.MaxLimit"/>, <see cref="IdentityPaging.DefaultLimit"/> when left out; 400 limit_out_of_range).
/// </summary>
[Query("USER.READ")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record ListUsers(Guid? After = null, int? Limit = null) : IQuery<UserPage>, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>The page sizes of the user and role assignment lists (milestone 2 step 13; Specification, User commands).</summary>
public static class IdentityPaging
{
    public const int DefaultLimit = 100;
    public const int MaxLimit = 200;
}

/// <summary>The user routes (P13-5; Build Brief, API conventions).</summary>
public static class UserRoutes
{
    public const string Users = "/v1/kernel/users";
    public const string User = "/v1/kernel/users/{id}";
    public const string UserUpdate = "/v1/kernel/users/{id}/update";
    public const string UserDisable = "/v1/kernel/users/{id}/disable";
    public const string UserEnable = "/v1/kernel/users/{id}/enable";
    public const string UserAnonymise = "/v1/kernel/users/{id}/anonymise";

    /// <summary>The command routes the composition root maps through the kernel pipeline.</summary>
    public static IReadOnlyList<ICommandRoute> Commands { get; } =
    [
        new CommandRoute<CreateUser, UserView>(Users),
        new CommandRoute<UpdateUser, UserView>(UserUpdate),
        new CommandRoute<DisableUser, UserView>(UserDisable),
        new CommandRoute<EnableUser, UserView>(UserEnable),
        new CommandRoute<AnonymiseUser, UserView>(UserAnonymise),
    ];
}
