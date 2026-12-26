using System.Globalization;
using Themis.Kernel.Contracts.Identity;
using Themis.Kernel.Contracts.Messaging;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Identity;

/// <summary>The rejection codes of the user, role, role assignment, conflict pair and master data domain commands and of the audit trail query (milestone 2 step 13; D-78), one place so the tests and the pull request can list them.</summary>
internal static class IdentityErrors
{
    public const string RuleUnique = "R-MD-05";
    public const string RuleGuard = "R-DOC-01";
    public const string RuleErasure = "R-MD-03";
    public const string RuleAccess = "R-SEC-01";

    // R-MD-05 (422): a business key that already exists.
    public const string UserSubjectTaken = "user_subject_taken";
    public const string RoleCodeTaken = "role_code_taken";

    // R-SEC-02 (422): the conflict pair already exists; the conflict itself is SegregationOfDuties.ConflictCode.
    public const string SodConflictExists = "sod_conflict_exists";

    // R-DOC-01 (422): a guard without a rule of its own.
    public const string TransitionNotAllowed = "transition_not_allowed";
    public const string RoleIsSystem = "role_is_system";

    // R-MD-03 (422): ANONYMISE while the user still holds an assignment that has not ended.
    public const string UserHasAssignments = "user_has_assignments";

    // R-SEC-01 (422): who may be assigned a role, and where.
    public const string UserNotActive = "user_not_active";
    public const string CompanyNotActive = "company_not_active";

    // 404 and 412.
    public const string UserNotFound = "user_not_found";
    public const string RoleNotFound = "role_not_found";
    public const string RoleAssignmentNotFound = "role_assignment_not_found";
    public const string MasterDataDomainNotFound = "master_data_domain_not_found";
    public const string VersionStale = "version_stale";

    // 400 found inside the transaction, stored as the key's result (Build Brief, Errors).
    public const string UserUnknown = "user_unknown";
    public const string RoleUnknown = "role_unknown";
    public const string CompanyUnknown = "company_unknown";
    public const string SiteUnknown = "site_unknown";
    public const string SiteOtherCompany = "site_other_company";
    public const string ValidFromBeforeBusinessDate = "valid_from_before_business_date";
    public const string ValidToOutOfRange = "valid_to_out_of_range";

    // 400 before the transaction, never stored (RR-51).
    public const string ExternalSubjectRequired = "external_subject_required";
    public const string ExternalSubjectTooLong = "external_subject_too_long";
    public const string ExternalSubjectReserved = "external_subject_reserved";
    public const string DisplayNameRequired = "display_name_required";
    public const string DisplayNameTooLong = "display_name_too_long";
    public const string EmailTooLong = "email_too_long";
    public const string EmailInvalid = "email_invalid";
    public const string IsServiceAccountRequired = "is_service_account_required";
    public const string ReasonRequired = "reason_required";
    public const string ReasonTooLong = "reason_too_long";
    public const string CodeRequired = "code_required";
    public const string NameRequired = "name_required";
    public const string NameTooLong = "name_too_long";
    public const string PermissionsRequired = "permissions_required";
    public const string PermissionRepeated = "permission_repeated";
    public const string PermissionUnknown = "permission_unknown";
    public const string UserRequired = "user_required";
    public const string RoleRequired = "role_required";
    public const string CompanyRequired = "company_required";
    public const string CompanyCodeRequired = "company_code_required";
    public const string ValidFromRequired = "valid_from_required";
    public const string ValidToRequired = "valid_to_required";
    public const string ValidToNotAfterValidFrom = "valid_to_not_after_valid_from";

    // 400 of the paged lists.
    public const string LimitOutOfRange = "limit_out_of_range";

    // 400 of the audit trail query.
    public const string AuditFilterRequired = "audit_filter_required";
    public const string AuditEntityIncomplete = "audit_entity_incomplete";
    public const string AuditRangeInvalid = "audit_range_invalid";
    public const string AuditCursorUnknown = "audit_cursor_unknown";

    public static Error StaleVersion(string what, Guid id, long current, long expected) =>
        Error.PreconditionFailed(VersionStale, $"{what} {id} is at version {current}, not {expected}.");

    public static Error ChangedSince(string what, Guid id, long expected) =>
        Error.PreconditionFailed(VersionStale, $"{what} {id} changed since version {expected} was read.");
}

/// <summary>Shape checks the identity validators share (RR-51): pure, before any business statement, never stored.</summary>
internal static class IdentityValidation
{
    public const int NameMaxLength = 200;
    public const int SubjectMaxLength = 255;
    public const int EmailMaxLength = 320;
    public const int ReasonMaxLength = 500;

    public static IEnumerable<Error> Text(string? value, string requiredCode, string tooLongCode, string field, string what, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            yield return Error.Validation(requiredCode, $"{what} is required.", details: Field(field));
        }
        else if (value.Trim().Length > maxLength)
        {
            yield return Error.Validation(tooLongCode, $"{what} holds at most {maxLength} characters.", details: Field(field));
        }
    }

    public static IEnumerable<Error> DisplayName(string? value) =>
        Text(value, IdentityErrors.DisplayNameRequired, IdentityErrors.DisplayNameTooLong, "displayName", "The display name", NameMaxLength);

    public static IEnumerable<Error> Reason(string? value) =>
        Text(value, IdentityErrors.ReasonRequired, IdentityErrors.ReasonTooLong, "reason", "The reason", ReasonMaxLength);

    /// <summary>Optional, at most 320 characters, with exactly one @ (Specification, User commands). No message repeats the value.</summary>
    public static IEnumerable<Error> Email(string? value)
    {
        if (Trimmed(value) is not { } email)
        {
            yield break;
        }

        if (email.Length > EmailMaxLength)
        {
            yield return Error.Validation(IdentityErrors.EmailTooLong, $"The email holds at most {EmailMaxLength} characters.", details: Field("email"));
        }

        if (email.Count(character => character == '@') != 1)
        {
            yield return Error.Validation(IdentityErrors.EmailInvalid, "The email holds exactly one @.", details: Field("email"));
        }
    }

    public static Error? RequiredId(Guid id, string code, string field, string what) =>
        id == Guid.Empty ? Error.Validation(code, $"{what} is required.", details: Field(field)) : null;

    /// <summary>The page size of a paged list: the default when left out, else 1 to the maximum.</summary>
    public static Result<int> Limit(int? limit) =>
        limit switch
        {
            null => IdentityPaging.DefaultLimit,
            < 1 or > IdentityPaging.MaxLimit => Error.Validation(IdentityErrors.LimitOutOfRange, $"A page holds 1 to {IdentityPaging.MaxLimit} rows.", details: Field("limit")),
            { } given => given,
        };

    public static string? Trimmed(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>The details of a 400: details.field is the JSON property of the request that the error names (RR-133).</summary>
    public static Dictionary<string, string> Field(string field) => new(StringComparer.Ordinal) { ["field"] = field };
}

/// <summary>
/// The audit changes and the outbox events of the identity commands (R-AUD-01, D-44, D-50): every field from nothing to its
/// value on create, the fields whose value differs on change, the version always. The user's external subject, display name, email and reason
/// are written here as plain values like any other field; the audit store replaces them with references (D-73), so no handler
/// marks a field. An event payload is an explicit record that carries none of them.
/// </summary>
internal static class IdentityAudit
{
    public const string UserEntity = PersonalDataRegistry.UserEntity;
    public const string RoleEntity = "Role";
    public const string RoleAssignmentEntity = "RoleAssignment";
    public const string MasterDataDomainEntity = "MasterDataDomain";
    public const string SodConflictEntity = "SodConflict";

    public const string UserType = "USER";
    public const string RoleType = "ROLE";
    public const string RoleAssignmentType = "ROLE_ASSIGNMENT";
    public const string MasterDataDomainType = "MASTER_DATA_DOMAIN";
    public const string SodConflictType = "SOD_CONFLICT";

    /// <summary>The event of ROLE.SET_PERMISSIONS, named for what changed (D-44).</summary>
    public static string RolePermissionsChanged { get; } = EventNames.Generated("ROLE_PERMISSIONS", "CHANGE");

    /// <summary>The event of MASTER_DATA_DOMAIN.SET_OWNER, named for what changed (D-44).</summary>
    public static string MasterDataDomainOwnerChanged { get; } = EventNames.Generated("MASTER_DATA_DOMAIN_OWNER", "CHANGE");

    public static Dictionary<string, FieldChange> UserChanges(UserRow? before, UserRow after) => Diff(before is null ? null : Fields(before), Fields(after));

    public static Dictionary<string, FieldChange> RoleChanges(RoleRow? before, RoleRow after) => Diff(before is null ? null : Fields(before), Fields(after));

    public static Dictionary<string, FieldChange> AssignmentChanges(RoleAssignmentView? before, RoleAssignmentView after) => Diff(before is null ? null : Fields(before), Fields(after));

    /// <summary>A permission list as one audit value: the codes in ordinal order, separated by commas.</summary>
    public static string PermissionList(IEnumerable<string> permissions) => string.Join(",", permissions.Order(StringComparer.Ordinal));

    private static Dictionary<string, string?> Fields(UserRow u) => new(StringComparer.Ordinal)
    {
        ["externalSubject"] = u.ExternalSubject,
        ["displayName"] = u.DisplayName,
        ["email"] = u.Email,
        ["isServiceAccount"] = Flag(u.IsServiceAccount),
        ["status"] = u.Status.ToString(),
        ["version"] = Number(u.Version),
    };

    private static Dictionary<string, string?> Fields(RoleRow r) => new(StringComparer.Ordinal)
    {
        ["code"] = r.Code.Value,
        ["name"] = r.Name,
        ["isSystem"] = Flag(r.IsSystem),
        ["version"] = Number(r.Version),
    };

    private static Dictionary<string, string?> Fields(RoleAssignmentView a) => new(StringComparer.Ordinal)
    {
        ["userId"] = a.UserId.ToString(),
        ["roleId"] = a.RoleId.ToString(),
        ["companyId"] = a.CompanyId.ToString(),
        ["siteId"] = a.SiteId?.ToString(),
        ["validFrom"] = a.ValidFrom.ToString(),
        ["validTo"] = a.ValidTo?.ToString(),
        ["assignedBy"] = a.AssignedBy.ToString(),
        ["version"] = Number(a.Version),
    };

    private static string Flag(bool value) => value ? "True" : "False";

    private static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static Dictionary<string, FieldChange> Diff(Dictionary<string, string?>? before, Dictionary<string, string?> after)
    {
        Dictionary<string, FieldChange> changes = new(StringComparer.Ordinal);
        foreach ((string field, string? value) in after)
        {
            string? previous = before?[field];
            if (before is null || !string.Equals(previous, value, StringComparison.Ordinal))
            {
                changes[field] = new FieldChange(previous, value);
            }
        }

        return changes;
    }
}

/// <summary>The payload of every USER event (D-73, D-78): the id, the status and the service account flag, and nothing else. Schema version 1.</summary>
internal sealed record UserEventPayload(Guid Id, UserStatus Status, bool IsServiceAccount);

/// <summary>The payload of ROLE_CREATED and ROLE_UPDATED. Schema version 1.</summary>
internal sealed record RoleEventPayload(Guid Id, Code Code, string Name, bool IsSystem, long Version);

/// <summary>The payload of ROLE_PERMISSIONS_CHANGED: the whole list after the change. Schema version 1.</summary>
internal sealed record RolePermissionsEventPayload(Guid Id, Code Code, IReadOnlyList<string> Permissions, long Version);

/// <summary>
/// The payload of the ROLE_ASSIGNMENT events. The operator name and the reason are those of ROLE_ASSIGNMENT.RECOVER (D-78) and
/// null for every other command. Schema version 1.
/// </summary>
internal sealed record RoleAssignmentEventPayload(
    Guid Id,
    Guid UserId,
    Guid RoleId,
    Guid CompanyId,
    Guid? SiteId,
    BusinessDate ValidFrom,
    BusinessDate? ValidTo,
    long Version,
    string? OperatorName = null,
    string? Reason = null)
{
    public static RoleAssignmentEventPayload From(RoleAssignmentView a, string? operatorName = null, string? reason = null) =>
        new(a.Id, a.UserId, a.RoleId, a.CompanyId, a.SiteId, a.ValidFrom, a.ValidTo, a.Version, operatorName, reason);
}

/// <summary>The payload of MASTER_DATA_DOMAIN_CREATED and MASTER_DATA_DOMAIN_OWNER_CHANGED. Schema version 1.</summary>
internal sealed record MasterDataDomainEventPayload(Guid Id, string Code, Guid OwnerRoleId, long Version);

/// <summary>The payload of SOD_CONFLICT_CREATED. Schema version 1.</summary>
internal sealed record SodConflictEventPayload(Guid Id, string PermissionA, string PermissionB);

/// <summary>
/// The test seam of the identity commands (milestone 2 step 13; docs/development/test-seams.md): it lets a race test hold a
/// command after its duplicate check, after the access control lock or after its versioned update while another one runs.
/// Internal to the identity capability; the production registration does nothing.
/// </summary>
internal interface IIdentitySeam
{
    /// <summary>USER.CREATE and ROLE.CREATE, after the check of the unique key and before the insert (RR-45).</summary>
    Task AfterDuplicateCheckAsync(string command, CancellationToken cancellationToken);

    /// <summary>ASSIGN, RECOVER, SET_PERMISSIONS and SOD_CONFLICT.CREATE, once the access control lock is held and before any row lock (lock order, class 0b).</summary>
    Task AfterAccessLockAsync(string command, CancellationToken cancellationToken);

    /// <summary>The user commands, after the versioned update of the user row (lock order, class 1) and before the guards that read after it.</summary>
    Task AfterVersionedUpdateAsync(string command, Guid id, CancellationToken cancellationToken);
}

/// <summary>The production seam: nothing happens.</summary>
internal sealed class NoIdentitySeam : IIdentitySeam
{
    public Task AfterDuplicateCheckAsync(string command, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task AfterAccessLockAsync(string command, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task AfterVersionedUpdateAsync(string command, Guid id, CancellationToken cancellationToken) => Task.CompletedTask;
}
