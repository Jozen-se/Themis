using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Messaging;
using Themis.Kernel.Contracts.Posting;

namespace Themis.FixtureModule.Contracts;

/// <summary>
/// Document types declared as a process module declares its own (C-17, P31-5): an order-like type with statuses the kernel's types do
/// not have, one of its commands allowed from two of them and two system transitions, and a receipt-like type created by a verb other
/// than CREATE, whose ACCEPT stands in for a posting (P31-8); and, since
/// milestone 3 step 6, a purchase and a goods receipt with the declarations the real ones have or will have, the second of which posts and is reversed (D-91, S6-3). Themis.Migrator does not know them; a test writes them to the registry of
/// a database of its own through the migrator's seeder.
/// </summary>
public static class FixtureDocumentTypes
{
    public const string Order = "FIXTURE_ORDER";
    public const string Receipt = "FIXTURE_RECEIPT";
    public const string Purchase = "FIXTURE_PURCHASE";
    public const string GoodsReceipt = "FIXTURE_GOODS_RECEIPT";

    public const string ReleaseVerb = "RELEASE";
    public const string ReopenVerb = "REOPEN";
    public const string CancelVerb = "CANCEL";
    public const string CreateFromOrderVerb = "CREATE_FROM_ORDER";
    public const string AcceptVerb = "ACCEPT";

    /// <summary>The system verbs of the order (P31-6), one per target status; the receipt's ACCEPT asks for them.</summary>
    public const string ReceivePartVerb = DocumentTypes.SystemVerbPrefix + "RECEIVE_PART";
    public const string ReceiveAllVerb = DocumentTypes.SystemVerbPrefix + "RECEIVE_ALL";

    /// <summary>The purchase is Released again when a reversal leaves nothing received (S6-7).</summary>
    public const string ReceiveNoneVerb = DocumentTypes.SystemVerbPrefix + "RECEIVE_NONE";

    public static DocumentStatusCode Draft { get; } = DocumentStatus.Draft;
    public static DocumentStatusCode Released { get; } = DocumentStatusCode.From("Released");
    public static DocumentStatusCode PartlyReceived { get; } = DocumentStatusCode.From("PartlyReceived");
    public static DocumentStatusCode Received { get; } = DocumentStatusCode.From("Received");
    public static DocumentStatusCode Cancelled { get; } = DocumentStatusCode.From("Cancelled");
    public static DocumentStatusCode Accepted { get; } = DocumentStatusCode.From("Accepted");

    public static IReadOnlyList<DocumentTypeDefinition> All { get; } =
    [
        new(Order, NumberAssignment.OnCreate, Gapless: false, PostsInventory: false, PostsGeneralLedger: false, PartyRole: null, [Draft, Released, PartlyReceived, Received, Cancelled],
        [
            new(DocumentTypes.CreateVerb, null, Draft, EventNames.Generated(Order, DocumentTypes.CreateVerb)),
            new(DocumentTypes.UpdateVerb, Draft, Draft, EventNames.Generated(Order, DocumentTypes.UpdateVerb)),
            new(ReleaseVerb, Draft, Released, EventNames.Generated(Order, ReleaseVerb)),
            new(ReopenVerb, Released, Draft, EventNames.Generated(Order, ReopenVerb)),
            new(CancelVerb, Draft, Cancelled, "FIXTURE_ORDER_CANCELLED"),
            new(CancelVerb, Released, Cancelled, "FIXTURE_ORDER_CANCELLED"),
            new(ReceivePartVerb, Released, PartlyReceived, "FIXTURE_ORDER_PARTLY_RECEIVED"),
            new(ReceivePartVerb, PartlyReceived, PartlyReceived, "FIXTURE_ORDER_PARTLY_RECEIVED"),
            new(ReceiveAllVerb, Released, Received, "FIXTURE_ORDER_RECEIVED"),
            new(ReceiveAllVerb, PartlyReceived, Received, "FIXTURE_ORDER_RECEIVED"),
        ]) { OpenStatuses = [Draft] },
        new(Receipt, NumberAssignment.OnPost, Gapless: false, PostsInventory: false, PostsGeneralLedger: false, PartyRole: null, [Draft, Accepted, DocumentStatus.Posted, DocumentStatus.Discarded],
        [
            new(CreateFromOrderVerb, null, Draft, "FIXTURE_RECEIPT_CREATED"),
            new(DocumentTypes.UpdateVerb, Draft, Draft, EventNames.Generated(Receipt, DocumentTypes.UpdateVerb)),
            new(DocumentTypes.DiscardVerb, Draft, DocumentStatus.Discarded, EventNames.Generated(Receipt, DocumentTypes.DiscardVerb)),
            new(AcceptVerb, Draft, Accepted, EventNames.Generated(Receipt, AcceptVerb)),
            new(DocumentTypes.PostVerb, Draft, DocumentStatus.Posted, EventNames.Generated(Receipt, DocumentTypes.PostVerb)),
        ]) { OpenStatuses = [Draft] },
        new(Purchase, NumberAssignment.OnCreate, Gapless: false, PostsInventory: false, PostsGeneralLedger: false, PartyRole: "Supplier", [Draft, Released, PartlyReceived, Received, Cancelled],
        [
            new(DocumentTypes.CreateVerb, null, Draft, EventNames.Generated(Purchase, DocumentTypes.CreateVerb)),
            new(ReleaseVerb, Draft, Released, EventNames.Generated(Purchase, ReleaseVerb)),
            new(CancelVerb, Released, Cancelled, "FIXTURE_PURCHASE_CANCELLED"),
            new(ReceivePartVerb, Released, PartlyReceived, "FIXTURE_PURCHASE_PARTLY_RECEIVED"),
            new(ReceiveAllVerb, Released, Received, "FIXTURE_PURCHASE_RECEIVED"),
            new(ReceiveAllVerb, PartlyReceived, Received, "FIXTURE_PURCHASE_RECEIVED"),
            new(ReceivePartVerb, Received, PartlyReceived, "FIXTURE_PURCHASE_PARTLY_RECEIVED"),
            new(ReceiveNoneVerb, PartlyReceived, Released, EventNames.Generated(Purchase, ReleaseVerb)),
            new(ReceiveNoneVerb, Received, Released, EventNames.Generated(Purchase, ReleaseVerb)),
        ]) { OpenStatuses = [Draft, Released, PartlyReceived] },
        new(GoodsReceipt, NumberAssignment.OnPost, Gapless: false, PostsInventory: true, PostsGeneralLedger: true, PartyRole: "Supplier", [Draft, DocumentStatus.Posted, DocumentStatus.Discarded, DocumentStatus.Reversed],
        [
            new(CreateFromOrderVerb, null, Draft, "FIXTURE_GOODS_RECEIPT_CREATED"),
            new(DocumentTypes.UpdateVerb, Draft, Draft, EventNames.Generated(GoodsReceipt, DocumentTypes.UpdateVerb)),
            new(DocumentTypes.DiscardVerb, Draft, DocumentStatus.Discarded, EventNames.Generated(GoodsReceipt, DocumentTypes.DiscardVerb)),
            new(DocumentTypes.PostVerb, Draft, DocumentStatus.Posted, "FIXTURE_GOODS_RECEIVED"),
            new(DocumentTypes.ReverseVerb, DocumentStatus.Posted, DocumentStatus.Reversed, "FIXTURE_GOODS_RECEIPT_REVERSED"),
        ]) { OpenStatuses = [Draft], MovementTypes = [MovementType.Receipt] },
    ];
}
