using Themis.FixtureModule.Contracts;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Primitives;

namespace Themis.FixtureModule.Application;

/// <summary>What the order and receipt handlers share.</summary>
internal static class FixtureDocuments
{
    public static Result<FixtureDocument> Snapshot(Result<ModuleDocument> result) =>
        result.IsFailure ? Result<FixtureDocument>.Failure(result.Errors) : Snapshot(result.Value);

    public static FixtureDocument Snapshot(ModuleDocument document) =>
        new(document.Id, document.DocumentNumber, document.Status, document.Version, [.. document.Lines.Select(line => new FixtureDocumentLine(line.Id, line.LineNumber, line.ItemId, line.Quantity))]);

    public static IReadOnlyList<ModuleDocumentLineInput> Lines(IReadOnlyList<OrderLineInput> lines) =>
        [.. lines.Select(line => new ModuleDocumentLineInput(line.LineNumber, line.ItemId, line.Quantity, StockStatus.Available))];
}

internal sealed class CreateOrderHandler : ICommandHandler<CreateOrder, FixtureDocument>
{
    private readonly IModuleDocuments _documents;
    private readonly ICounterStore _counters;
    private readonly FixtureFailureInjector _failures;

    public CreateOrderHandler(IModuleDocuments documents, ICounterStore counters, FixtureFailureInjector failures)
    {
        _documents = documents;
        _counters = counters;
        _failures = failures;
    }

    public async Task<Result<FixtureDocument>> HandleAsync(CreateOrder command, ICommandContext context, CancellationToken cancellationToken)
    {
        Result<ModuleDocument> created = await _documents.CreateAsync(context, FixtureDocumentTypes.Order, DocumentTypes.CreateVerb,
            new ModuleDocumentHeader(command.CompanyId, command.DocumentDate, WarehouseId: command.WarehouseId), FixtureDocuments.Lines(command.Lines), null, cancellationToken);
        if (created.IsSuccess)
        {
            await _failures.ApplyAsync(new FixtureFailureContext(command.Failure, context.IdempotencyKey.Value, ct => _counters.WriteKernelTableAsync(context.UnitOfWork, ct)), cancellationToken);
        }

        return FixtureDocuments.Snapshot(created);
    }
}

internal sealed class UpdateOrderHandler : ICommandHandler<UpdateOrder, FixtureDocument>
{
    private readonly IModuleDocuments _documents;

    public UpdateOrderHandler(IModuleDocuments documents)
    {
        _documents = documents;
    }

    public async Task<Result<FixtureDocument>> HandleAsync(UpdateOrder command, ICommandContext context, CancellationToken cancellationToken)
    {
        if (await _documents.FindAsync(context.UnitOfWork, FixtureDocumentTypes.Order, command.Id, cancellationToken) is not { } order)
        {
            return Error.NotFound("document_not_found", $"Order {command.Id} does not exist.");
        }

        return FixtureDocuments.Snapshot(await _documents.ReplaceDraftAsync(context, FixtureDocumentTypes.Order, command.Id, command.ExpectedVersion,
            new ModuleDocumentHeader(order.CompanyId, command.DocumentDate, WarehouseId: command.WarehouseId), FixtureDocuments.Lines(command.Lines), null, cancellationToken));
    }
}

internal sealed class ReleaseOrderHandler : ICommandHandler<ReleaseOrder, FixtureDocument>
{
    private readonly IModuleDocuments _documents;

    public ReleaseOrderHandler(IModuleDocuments documents)
    {
        _documents = documents;
    }

    public async Task<Result<FixtureDocument>> HandleAsync(ReleaseOrder command, ICommandContext context, CancellationToken cancellationToken) =>
        FixtureDocuments.Snapshot(await _documents.TransitionAsync(context, FixtureDocumentTypes.Order, command.Id, FixtureDocumentTypes.ReleaseVerb, command.ExpectedVersion, null, cancellationToken));
}

internal sealed class CancelOrderHandler : ICommandHandler<CancelOrder, FixtureDocument>
{
    private readonly IModuleDocuments _documents;

    public CancelOrderHandler(IModuleDocuments documents)
    {
        _documents = documents;
    }

    public async Task<Result<FixtureDocument>> HandleAsync(CancelOrder command, ICommandContext context, CancellationToken cancellationToken) =>
        FixtureDocuments.Snapshot(await _documents.TransitionAsync(context, FixtureDocumentTypes.Order, command.Id, FixtureDocumentTypes.CancelVerb, command.ExpectedVersion, null, cancellationToken));
}

/// <summary>The scope of a command on an existing order or receipt is the document's company (Build Brief, Authorisation).</summary>
internal sealed class FixtureDocumentScopeResolver : IScopeResolver<UpdateOrder>, IScopeResolver<ReleaseOrder>, IScopeResolver<CancelOrder>, IScopeResolver<CreateReceiptFromOrder>, IScopeResolver<AcceptReceipt>
{
    private readonly IModuleDocuments _documents;

    public FixtureDocumentScopeResolver(IModuleDocuments documents)
    {
        _documents = documents;
    }

    public Task<Result<RequestScope>> ResolveAsync(UpdateOrder request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) => ResolveAsync(unitOfWork, FixtureDocumentTypes.Order, request.Id, cancellationToken);

    public Task<Result<RequestScope>> ResolveAsync(ReleaseOrder request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) => ResolveAsync(unitOfWork, FixtureDocumentTypes.Order, request.Id, cancellationToken);

    public Task<Result<RequestScope>> ResolveAsync(CancelOrder request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) => ResolveAsync(unitOfWork, FixtureDocumentTypes.Order, request.Id, cancellationToken);

    public Task<Result<RequestScope>> ResolveAsync(CreateReceiptFromOrder request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) => ResolveAsync(unitOfWork, FixtureDocumentTypes.Order, request.OrderId, cancellationToken);

    public Task<Result<RequestScope>> ResolveAsync(AcceptReceipt request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) => ResolveAsync(unitOfWork, FixtureDocumentTypes.Receipt, request.Id, cancellationToken);

    private async Task<Result<RequestScope>> ResolveAsync(IUnitOfWork unitOfWork, string documentType, Guid id, CancellationToken cancellationToken) =>
        await _documents.FindAsync(unitOfWork, documentType, id, cancellationToken) is { } document
            ? RequestScope.ForCompany(document.CompanyId)
            : Error.NotFound("document_not_found", $"{documentType} {id} does not exist.");
}
