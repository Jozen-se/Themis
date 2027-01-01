using Themis.Kernel.Contracts.Documents;

namespace Themis.Modules.Purchasing.Contracts;

/// <summary>
/// The document types of the Purchasing module with their statuses and state machines (C-17, P31-5), written to the registry by
/// Themis.Migrator on every run. The purchase order holds what milestone 3 release 5-2 built: a draft that is changed or cancelled (S5-6, D-90).
/// </summary>
public static class PurchasingDocumentTypes
{
    public const string PurchaseOrder = "PURCHASE_ORDER";
    public const string CancelVerb = "CANCEL";

    public static DocumentStatusCode Cancelled { get; } = DocumentStatusCode.From("Cancelled");

    public static IReadOnlyList<DocumentTypeDefinition> All { get; } =
    [
        new(PurchaseOrder, NumberAssignment.OnCreate, Gapless: false, PostsInventory: false, PostsGeneralLedger: false, PartyRole: "Supplier", [DocumentStatus.Draft, Cancelled],
        [
            new(DocumentTypes.CreateVerb, null, DocumentStatus.Draft, "PURCHASE_ORDER_CREATED"),
            new(DocumentTypes.UpdateVerb, DocumentStatus.Draft, DocumentStatus.Draft, "PURCHASE_ORDER_UPDATED"),
            new(CancelVerb, DocumentStatus.Draft, Cancelled, "PURCHASE_ORDER_CANCELLED"),
        ]) { OpenStatuses = [DocumentStatus.Draft] },
    ];
}
