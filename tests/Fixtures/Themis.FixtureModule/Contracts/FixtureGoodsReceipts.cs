using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Primitives;

namespace Themis.FixtureModule.Contracts;

/// <summary>A line of a purchase: an item at the header's warehouse, in its base unit or in a pack unit for Purchase, with its price.</summary>
public sealed record PurchaseLineInput(int LineNumber, Guid ItemId, decimal Quantity, UnitPrice UnitPrice, UnitCode? UnitCode = null, decimal? PriceUnitQty = null, Percent? DiscountPct = null);

/// <summary>What a goods receipt takes of one line of its purchase, in that line's unit.</summary>
public sealed record GoodsReceiptLineInput(Guid PurchaseLineId, decimal Quantity, StockStatus StockStatus = StockStatus.Available, Guid? LotId = null);

/// <summary>A Draft purchase from a supplier, in the company's base currency unless another is named.</summary>
[Command(FixtureDocumentTypes.Purchase + ".CREATE")]
public sealed record CreatePurchase(Guid CompanyId, BusinessDate DocumentDate, Guid WarehouseId, Guid PartyRoleId, IReadOnlyList<PurchaseLineInput> Lines, CurrencyCode? Currency = null) : ICommand<FixtureDocument>, IScopedRequest
{
    public RequestScope Scope => RequestScope.ForCompany(CompanyId);
}

[Command(FixtureDocumentTypes.Purchase + ".RELEASE")]
public sealed record ReleasePurchase(Guid Id, long ExpectedVersion) : ICommand<FixtureDocument>, IVersionedCommand;

/// <summary>A Draft goods receipt of lines of a purchase, each linked from the purchase line to the receipt line.</summary>
[Command(FixtureDocumentTypes.GoodsReceipt + "." + FixtureDocumentTypes.CreateFromOrderVerb)]
public sealed record CreateGoodsReceipt(Guid PurchaseId, BusinessDate DocumentDate, IReadOnlyList<GoodsReceiptLineInput> Lines) : ICommand<FixtureDocument>;

/// <summary>Changes the external reference of a Draft goods receipt and keeps its lines.</summary>
[Command(FixtureDocumentTypes.GoodsReceipt + ".UPDATE")]
public sealed record UpdateGoodsReceipt(Guid Id, long ExpectedVersion, string ExternalReference) : ICommand<FixtureDocument>, IVersionedCommand;

/// <summary>Posts a goods receipt (S6-5): stock and accrual by the kernel, and what is still open on the purchase.</summary>
[Command(FixtureDocumentTypes.GoodsReceipt + ".POST")]
public sealed record PostGoodsReceipt(Guid Id, long ExpectedVersion, BusinessDate PostingDate) : ICommand<FixtureDocument>, IVersionedCommand;

/// <summary>Reverses a Posted goods receipt as a whole (S6-7, D-91); the reason is the caller's to give, since the fixture has no validator for it.</summary>
[Command(FixtureDocumentTypes.GoodsReceipt + "." + DocumentTypes.ReverseVerb)]
public sealed record ReverseGoodsReceipt(Guid Id, long ExpectedVersion, BusinessDate PostingDate, string Reason) : ICommand<FixtureDocument>, IVersionedCommand;
