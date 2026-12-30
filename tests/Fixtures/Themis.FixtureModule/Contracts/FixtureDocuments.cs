using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Primitives;

namespace Themis.FixtureModule.Contracts;

/// <summary>A line of an order: Available stock of an item, at the header's warehouse.</summary>
public sealed record OrderLineInput(int LineNumber, Guid ItemId, decimal Quantity);

/// <summary>A claim of a receipt on one line of its order.</summary>
public sealed record ReceiptLineInput(Guid OrderLineId, decimal Quantity);

/// <summary>A Draft order; its number is taken on create.</summary>
[Command(FixtureDocumentTypes.Order + ".CREATE")]
public sealed record CreateOrder(Guid CompanyId, BusinessDate DocumentDate, Guid WarehouseId, IReadOnlyList<OrderLineInput> Lines, FixtureFailure Failure = FixtureFailure.None) : ICommand<FixtureDocument>, IScopedRequest
{
    public RequestScope Scope => RequestScope.ForCompany(CompanyId);
}

[Command(FixtureDocumentTypes.Order + ".UPDATE")]
public sealed record UpdateOrder(Guid Id, long ExpectedVersion, BusinessDate DocumentDate, Guid WarehouseId, IReadOnlyList<OrderLineInput> Lines) : ICommand<FixtureDocument>, IVersionedCommand;

[Command(FixtureDocumentTypes.Order + ".RELEASE")]
public sealed record ReleaseOrder(Guid Id, long ExpectedVersion) : ICommand<FixtureDocument>, IVersionedCommand;

[Command(FixtureDocumentTypes.Order + ".CANCEL")]
public sealed record CancelOrder(Guid Id, long ExpectedVersion) : ICommand<FixtureDocument>, IVersionedCommand;

/// <summary>A Draft receipt of lines of an order (CREATE_FROM_ORDER), with one claim row of the module's own per line.</summary>
[Command(FixtureDocumentTypes.Receipt + "." + FixtureDocumentTypes.CreateFromOrderVerb)]
public sealed record CreateReceiptFromOrder(Guid OrderId, IReadOnlyList<ReceiptLineInput> Lines, FixtureFailure Failure = FixtureFailure.None) : ICommand<FixtureDocument>;

/// <summary>Accepts a receipt: its own transition, the order and its claimed lines locked, the received quantities, and the order's system transition.</summary>
[Command(FixtureDocumentTypes.Receipt + "." + FixtureDocumentTypes.AcceptVerb)]
public sealed record AcceptReceipt(Guid Id, long ExpectedVersion, FixtureFailure Failure = FixtureFailure.None) : ICommand<FixtureDocument>, IVersionedCommand;

/// <summary>An order or a receipt after a command.</summary>
public sealed record FixtureDocument(Guid Id, string? DocumentNumber, DocumentStatusCode Status, long Version, IReadOnlyList<FixtureDocumentLine> Lines) : IVersionedResult;

public sealed record FixtureDocumentLine(Guid Id, int LineNumber, Guid ItemId, decimal Quantity);
