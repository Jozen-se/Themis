namespace Themis.FixtureModule.Domain;

/// <summary>What a receipt line claims of an order line: the module's own row beside the kernel's line.</summary>
internal sealed record ReceiptClaim(Guid ReceiptLineId, Guid CompanyId, Guid ReceiptId, Guid OrderId, Guid OrderLineId, decimal Quantity);

/// <summary>An order line's received quantity before and after a receipt.</summary>
internal sealed record ReceivedChange(Guid OrderLineId, decimal Before, decimal After);
