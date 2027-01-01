using Themis.Kernel.Contracts.Persistence;

namespace Themis.Modules.Purchasing.Contracts;

/// <summary>
/// The fields of the module's rows that hold personal data (S5-7, D-73, D-90): the value lies in the kernel's erasable table, the module's
/// column and the audit trail hold a reference, and no outbox event carries it.
/// </summary>
public static class PurchasingClassifiedFields
{
    /// <summary>The audit entity type of the order's extension row; its id is the document's.</summary>
    public const string PurchaseOrderEntity = "PurchaseOrder";

    public const string IncotermPlace = "incotermPlace";

    public static IReadOnlyList<ModuleClassifiedFields> All { get; } = [new(PurchaseOrderEntity, PurchasingDocumentTypes.PurchaseOrder, [IncotermPlace])];
}
