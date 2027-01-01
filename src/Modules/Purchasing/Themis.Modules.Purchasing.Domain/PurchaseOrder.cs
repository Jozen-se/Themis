using System.Globalization;
using Themis.Kernel.Contracts.Persistence;

namespace Themis.Modules.Purchasing.Domain;

/// <summary>
/// The module's own row of a purchase order, one to one with the kernel document of the same id (D-16, S5-6, D-90). The Incoterm place is personal
/// data: <see cref="IncotermPlace"/> is the id of its value row, never the text (S5-7, D-73). ReleasedAt is the time of the last RELEASE and stays when the order is reopened.
/// </summary>
internal sealed record PurchaseOrder
{
    public required Guid Id { get; init; }

    public required Guid CompanyId { get; init; }

    public DateOnly? RequestedReceiptDate { get; init; }

    public string? Incoterm { get; init; }

    public Guid? IncotermPlace { get; init; }

    public Guid? PaymentTermsId { get; init; }

    public Guid? SupplierAddressId { get; init; }

    public DateTimeOffset? ReleasedAt { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public required Guid CreatedBy { get; init; }

    public required DateTimeOffset UpdatedAt { get; init; }

    public required Guid UpdatedBy { get; init; }

    public long Version { get; init; } = 1;

    /// <summary>
    /// The fields that differ, without the version and without the Incoterm place: what the outbox event may carry (S5-12, D-66). The audit entry adds the
    /// place, whose text the audit store replaces with a reference.
    /// </summary>
    public static Dictionary<string, FieldChange> Changes(PurchaseOrder? before, PurchaseOrder after)
    {
        Dictionary<string, FieldChange> changes = new(StringComparer.Ordinal);
        RowChanges.Add(changes, "requestedReceiptDate", RowChanges.Text(before?.RequestedReceiptDate), RowChanges.Text(after.RequestedReceiptDate));
        RowChanges.Add(changes, "incoterm", before?.Incoterm, after.Incoterm);
        RowChanges.Add(changes, "paymentTermsId", before?.PaymentTermsId?.ToString(), after.PaymentTermsId?.ToString());
        RowChanges.Add(changes, "supplierAddressId", before?.SupplierAddressId?.ToString(), after.SupplierAddressId?.ToString());
        RowChanges.Add(changes, "releasedAt", RowChanges.Text(before?.ReleasedAt), RowChanges.Text(after.ReleasedAt));
        return changes;
    }
}

/// <summary>
/// The module's own row of an order line, one to one with the kernel line of the same id (S5-6, D-90). It stays when the kernel line is Cancelled and is
/// used again when the line reopens. OverReceiptTolerancePct is copied from the supplier role at RELEASE.
/// </summary>
internal sealed record PurchaseOrderLine
{
    public required Guid Id { get; init; }

    public required Guid PurchaseOrderId { get; init; }

    public required Guid CompanyId { get; init; }

    public DateOnly? ExpectedDate { get; init; }

    public decimal? OverReceiptTolerancePct { get; init; }

    public string? SupplierItemNumber { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public required Guid CreatedBy { get; init; }

    public required DateTimeOffset UpdatedAt { get; init; }

    public required Guid UpdatedBy { get; init; }

    public long Version { get; init; } = 1;

    /// <summary>The fields that differ, for the audit entry; empty when nothing but the version would change.</summary>
    public static Dictionary<string, FieldChange> Changes(PurchaseOrderLine? before, PurchaseOrderLine after)
    {
        Dictionary<string, FieldChange> changes = new(StringComparer.Ordinal);
        RowChanges.Add(changes, "purchaseOrderId", before?.PurchaseOrderId.ToString(), after.PurchaseOrderId.ToString());
        RowChanges.Add(changes, "expectedDate", RowChanges.Text(before?.ExpectedDate), RowChanges.Text(after.ExpectedDate));
        RowChanges.Add(changes, "supplierItemNumber", before?.SupplierItemNumber, after.SupplierItemNumber);
        RowChanges.Add(changes, "overReceiptTolerancePct", RowChanges.Text(before?.OverReceiptTolerancePct), RowChanges.Text(after.OverReceiptTolerancePct));
        return changes;
    }
}

/// <summary>Field changes as the audit trail names them: text, dates as yyyy-MM-dd, only what differs (R-AUD-01).</summary>
internal static class RowChanges
{
    public static void Add(Dictionary<string, FieldChange> changes, string field, string? before, string? after)
    {
        if (!string.Equals(before, after, StringComparison.Ordinal))
        {
            changes[field] = new FieldChange(before, after);
        }
    }

    public static string? Text(DateOnly? value) => value?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static string? Text(DateTimeOffset? value) => value?.ToString("O", CultureInfo.InvariantCulture);

    /// <summary>Without trailing zeros, so that 5 and the 5.0000 of the column are one value.</summary>
    public static string? Text(decimal? value) => value?.ToString("0.####", CultureInfo.InvariantCulture);

    public static string? Text(long? value) => value?.ToString(CultureInfo.InvariantCulture);
}
