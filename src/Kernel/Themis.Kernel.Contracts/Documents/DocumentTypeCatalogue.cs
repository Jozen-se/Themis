using Themis.Kernel.Contracts.Messaging;

namespace Themis.Kernel.Contracts.Documents;

/// <summary>
/// The document types one process module declares in its Contracts project (C-17, P31-5), in the form of <see cref="DocumentTypes.All"/>.
/// The host registers one per module; Themis.Migrator names the same lists.
/// </summary>
public sealed record ModuleDocumentTypes(IReadOnlyList<DocumentTypeDefinition> Types);

/// <summary>
/// The document types of the installation in code: the kernel's own and those of its modules (D-40, C-17). Themis.Migrator writes the
/// combined catalogue to the registry on every run; the host reads it where a module's type counts as well as the kernel's:
/// NUMBER_SERIES.CREATE. The architecture test of the command catalogue holds declared event names to it. A list that breaks a registry rule, such as a code two modules declare, is
/// refused when the catalogue is built.
/// </summary>
public sealed class DocumentTypeCatalogue
{
    private readonly Dictionary<string, DocumentTypeDefinition> _byCode;

    public DocumentTypeCatalogue(IEnumerable<ModuleDocumentTypes> modules)
    {
        ArgumentNullException.ThrowIfNull(modules);
        All = [.. DocumentTypes.All, .. modules.SelectMany(module => module.Types)];
        IReadOnlyList<string> violations = DocumentTypes.Violations(All);
        if (violations.Count > 0)
        {
            throw new InvalidOperationException($"The document type catalogue breaks a registry rule: {string.Join(" ", violations)}");
        }

        _byCode = All.ToDictionary(type => type.Code, StringComparer.Ordinal);
        EventTypeNames = EventNames.RegisteredWith(All);
    }

    /// <summary>The kernel's types first, then each module's in the order given.</summary>
    public IReadOnlyList<DocumentTypeDefinition> All { get; }

    /// <summary>Every event type name the installation publishes (D-44): the master data names and those of every transition in the catalogue.</summary>
    public IReadOnlySet<string> EventTypeNames { get; }

    public DocumentTypeDefinition? Find(string code) => _byCode.GetValueOrDefault(code);

    public DocumentTypeDefinition Get(string code) => Find(code) ?? throw new ArgumentException($"{code} is not a document type.", nameof(code));
}
