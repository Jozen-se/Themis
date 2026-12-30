using Themis.Kernel.Contracts.Documents;

namespace Themis.Modules.Purchasing.Contracts;

/// <summary>
/// The document types of the Purchasing module with their statuses and state machines (C-17, P31-5), written to the registry by
/// Themis.Migrator on every run. Empty until the first purchasing document (milestone 3 step 5).
/// </summary>
public static class PurchasingDocumentTypes
{
    public static IReadOnlyList<DocumentTypeDefinition> All { get; } = [];
}
