using Themis.Kernel.Contracts.Security;

namespace Themis.Kernel.Contracts.Persistence;

/// <summary>
/// The classified audit fields per audit entity type (milestone 2 step 8a; D-66, D-73, P8-3). The kernel's reference
/// function writes every listed field of an audit event's changes as a PersonalDataValue row and puts
/// <c>{"ref": "&lt;row id&gt;"}</c> in place of each value that is not null, for every audit event the audit store writes and
/// for the rows the organisation fixture seeder seeds, so no handler marks a field and none can forget one. The party's
/// duplicate keys are classified too, but they are never audited (P8-3). Field names are the audit changes' names.
/// The user's external subject, display name, email and the reason of its commands joined with step 13, the fields of
/// an address and of a contact, and the incoterm place and the BLOCK reason of a party role, with milestone 3 step 3 (D-88), and
/// the file name of an attachment with step 4 (D-89); bank accounts join when they are built.
/// </summary>
public static class PersonalDataRegistry
{
    public const string PartyEntity = "Party";
    public const string CompanyEntity = "Company";
    public const string UserEntity = "User";
    public const string AddressEntity = "Address";
    public const string ContactEntity = "Contact";
    public const string PartyRoleEntity = "PartyRole";
    public const string AttachmentEntity = "Attachment";

    /// <summary>The registered fields of each entity type, compared ordinally.</summary>
    public static IReadOnlyDictionary<string, IReadOnlySet<string>> Fields { get; } = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
    {
        [PartyEntity] = new HashSet<string>(StringComparer.Ordinal) { "name", "organisationNumber", "vatNumber", "reason", "duplicateOverrideReason" },
        [CompanyEntity] = new HashSet<string>(StringComparer.Ordinal) { "legalName", "organisationNumber", "vatNumber", "duplicateOverrideReason" },
        [UserEntity] = new HashSet<string>(StringComparer.Ordinal) { "externalSubject", "displayName", "email", "reason" },
        [AddressEntity] = new HashSet<string>(StringComparer.Ordinal) { "attention", "line1", "line2", "postalCode", "city", "region", "duplicateOverrideReason" },
        [ContactEntity] = new HashSet<string>(StringComparer.Ordinal) { "name", "email", "phone", "jobTitle" },
        [PartyRoleEntity] = new HashSet<string>(StringComparer.Ordinal) { "incotermPlace", "reason" },
        [AttachmentEntity] = new HashSet<string>(StringComparer.Ordinal) { "fileName" },
    };

    public static bool IsRegistered(string entityType, string field) =>
        Fields.TryGetValue(entityType, out IReadOnlySet<string>? fields) && fields.Contains(field);
}

/// <summary>The permission that lets a caller read a classified value through the resolver (D-73; Sensitive, installation scope).</summary>
public static class AuditPermissions
{
    public const string ReadPersonalData = "AUDIT.READ_PERSONAL_DATA";
}

/// <summary>What the resolver answers for one PersonalDataValue id (D-66, D-73).</summary>
public enum PersonalDataState
{
    /// <summary>The caller holds AUDIT.READ_PERSONAL_DATA and the value is not erased.</summary>
    Value,

    /// <summary>The caller lacks AUDIT.READ_PERSONAL_DATA; the value is not shown.</summary>
    Restricted,

    /// <summary>The value was erased by ANONYMISE; shown as erased to every caller.</summary>
    Erased,
}

/// <summary>One resolved reference: the state, and the value only when the state is <see cref="PersonalDataState.Value"/>.</summary>
public sealed record PersonalDataResolution(PersonalDataState State, string? Value);

/// <summary>
/// Resolves audit references to personal data values (milestone 2 step 8a; D-66, D-73, P8-14), on the caller's unit of work
/// as themis_kernel. AUDIT.READ_PERSONAL_DATA is checked once per call at installation scope; an erased row answers erased
/// for every caller. An id with no PersonalDataValue row is left out of the answer, which the audit
/// trail query (AUDIT.READ) shows as unavailable.
/// </summary>
public interface IPersonalDataResolver
{
    Task<IReadOnlyDictionary<Guid, PersonalDataResolution>> ResolveAsync(IUnitOfWork unitOfWork, Principal principal, IReadOnlyCollection<Guid> ids, DateTimeOffset now, CancellationToken cancellationToken);
}
