using Themis.Kernel.Contracts.Documents;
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
/// the file name of an attachment with step 4 (D-89), and the party name and address fields of a document's snapshots with step 5
/// (D-90); bank accounts join when they are built. The fields a process module classifies are not listed here:
/// <see cref="PersonalDataCatalogue"/> adds them.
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
    public const string DocumentEntity = "Document";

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
        [DocumentEntity] = new HashSet<string>(DocumentSnapshots.ClassifiedFields, StringComparer.Ordinal),
    };

    public static bool IsRegistered(string entityType, string field) =>
        Fields.TryGetValue(entityType, out IReadOnlySet<string>? fields) && fields.Contains(field);
}

/// <summary>
/// The classified fields of one audit entity type of a process module (C-18, S5-7, D-90), declared in the module's Contracts project. The entity
/// type is one whose rows belong to a document of <paramref name="DocumentType"/>, such as the module's extension row. The host registers
/// one per entity type; Themis.Migrator names the same lists.
/// </summary>
public sealed record ModuleClassifiedFields(string EntityType, string DocumentType, IReadOnlyList<string> Fields);

/// <summary>
/// The classified audit fields of the installation in code: the kernel's own (<see cref="PersonalDataRegistry"/>) and those of its modules
/// (S5-7, D-90). The audit store writes a reference in place of every value of these fields, and the document contract keeps them out of its
/// outbox events. An entity type declared twice, by two modules or by a module and the kernel, is refused when the catalogue is built.
/// </summary>
public sealed class PersonalDataCatalogue
{
    private readonly Dictionary<string, IReadOnlySet<string>> _fields;
    private readonly Dictionary<string, ModuleClassifiedFields> _modules = new(StringComparer.Ordinal);

    public PersonalDataCatalogue(IEnumerable<ModuleClassifiedFields> modules)
    {
        ArgumentNullException.ThrowIfNull(modules);
        _fields = new(PersonalDataRegistry.Fields, StringComparer.Ordinal);
        foreach (ModuleClassifiedFields module in modules)
        {
            if (!_fields.TryAdd(module.EntityType, new HashSet<string>(module.Fields, StringComparer.Ordinal)))
            {
                throw new InvalidOperationException($"The classified fields of {module.EntityType} are declared twice; one module, or the kernel, declares them.");
            }

            _modules.Add(module.EntityType, module);
        }
    }

    /// <summary>The kernel's list alone, for what runs without a module: the migrator's seeders.</summary>
    public static PersonalDataCatalogue KernelOnly { get; } = new([]);

    public IReadOnlyDictionary<string, IReadOnlySet<string>> Fields => _fields;

    /// <summary>
    /// The entity types the modules declared. Every value under one of them that belongs to a document naming a role of a party is the party's to
    /// PARTY.ANONYMISE (S5-11, D-90); a field that must stay needs a decision, and a mark here, before a module classifies it.
    /// </summary>
    public IReadOnlyCollection<string> ModuleEntityTypes => _modules.Keys;

    public bool IsRegistered(string entityType, string field) => _fields.TryGetValue(entityType, out IReadOnlySet<string>? fields) && fields.Contains(field);

    /// <summary>True when a module classified the field for an entity type of its document type.</summary>
    public bool IsClassifiedForDocumentType(string documentType, string field) => _modules.Values.Any(module => module.DocumentType == documentType && module.Fields.Contains(field, StringComparer.Ordinal));

    /// <summary>True when a module declared the entity type for its document type.</summary>
    public bool BelongsToDocumentType(string entityType, string documentType) => _modules.TryGetValue(entityType, out ModuleClassifiedFields? module) && module.DocumentType == documentType;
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
