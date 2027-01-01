using Themis.Kernel.Contracts.Documents;

namespace Themis.Modules.Purchasing.Contracts;

/// <summary>
/// The document types of the Purchasing module with their statuses and state machines (C-17, P31-5), written to the registry by
/// Themis.Migrator on every run. The purchase order is changed in Draft, released, reopened as long as nothing was received, and cancelled from either
/// status (S5-6, D-90); what a receipt does to it comes with milestone 3 step 6.
/// </summary>
public static class PurchasingDocumentTypes
{
    public const string PurchaseOrder = "PURCHASE_ORDER";
    public const string CancelVerb = "CANCEL";
    public const string ReleaseVerb = "RELEASE";
    public const string ReopenVerb = "REOPEN";

    public static DocumentStatusCode Released { get; } = DocumentStatusCode.From("Released");

    public static DocumentStatusCode Cancelled { get; } = DocumentStatusCode.From("Cancelled");

    public static IReadOnlyList<DocumentTypeDefinition> All { get; } =
    [
        new(PurchaseOrder, NumberAssignment.OnCreate, Gapless: false, PostsInventory: false, PostsGeneralLedger: false, PartyRole: "Supplier", [DocumentStatus.Draft, Released, Cancelled],
        [
            new(DocumentTypes.CreateVerb, null, DocumentStatus.Draft, "PURCHASE_ORDER_CREATED"),
            new(DocumentTypes.UpdateVerb, DocumentStatus.Draft, DocumentStatus.Draft, "PURCHASE_ORDER_UPDATED"),
            new(ReleaseVerb, DocumentStatus.Draft, Released, "PURCHASE_ORDER_RELEASED"),
            new(ReopenVerb, Released, DocumentStatus.Draft, "PURCHASE_ORDER_REOPENED"),
            new(CancelVerb, DocumentStatus.Draft, Cancelled, "PURCHASE_ORDER_CANCELLED"),
            new(CancelVerb, Released, Cancelled, "PURCHASE_ORDER_CANCELLED"),
        ]) { OpenStatuses = [DocumentStatus.Draft, Released] },
    ];
}
