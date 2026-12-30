using System.Globalization;
using Themis.FixtureModule.Contracts;
using Themis.FixtureModule.Domain;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Primitives;

namespace Themis.FixtureModule.Application;

/// <summary>CREATE_FROM_ORDER: the order and its named lines locked first (class 1a), then the Draft receipt built from them and the module's claim rows.</summary>
internal sealed class CreateReceiptFromOrderHandler : ICommandHandler<CreateReceiptFromOrder, FixtureDocument>
{
    private readonly IModuleDocuments _documents;
    private readonly IReceivingStore _store;
    private readonly ICounterStore _counters;
    private readonly FixtureFailureInjector _failures;

    public CreateReceiptFromOrderHandler(IModuleDocuments documents, IReceivingStore store, ICounterStore counters, FixtureFailureInjector failures)
    {
        _documents = documents;
        _store = store;
        _counters = counters;
        _failures = failures;
    }

    public async Task<Result<FixtureDocument>> HandleAsync(CreateReceiptFromOrder command, ICommandContext context, CancellationToken cancellationToken)
    {
        IUnitOfWork unitOfWork = context.UnitOfWork;
        Result<ModuleDocument> locked = await _documents.LockSourceAsync(context, FixtureDocumentTypes.Order, command.OrderId, [.. command.Lines.Select(line => line.OrderLineId)], cancellationToken);
        if (locked.IsFailure)
        {
            return Result<FixtureDocument>.Failure(locked.Errors);
        }

        ModuleDocument order = locked.Value;
        if (order.Status != FixtureDocumentTypes.Released && order.Status != FixtureDocumentTypes.PartlyReceived)
        {
            return Error.Rule("R-DOC-01", "order_not_open", $"Order {order.Id} is {order.Status}.");
        }

        Dictionary<Guid, ModuleDocumentLine> orderLines = order.Lines.ToDictionary(line => line.Id);
        List<ModuleDocumentLineInput> lines = [.. command.Lines.Select((line, index) => new ModuleDocumentLineInput(index + 1, orderLines[line.OrderLineId].ItemId, line.Quantity, orderLines[line.OrderLineId].StockStatus, orderLines[line.OrderLineId].WarehouseId))];
        Result<ModuleDocument> created = await _documents.CreateAsync(context, FixtureDocumentTypes.Receipt, FixtureDocumentTypes.CreateFromOrderVerb,
            new ModuleDocumentHeader(order.CompanyId, order.DocumentDate, WarehouseId: order.WarehouseId), lines, new Dictionary<string, FieldChange>(StringComparer.Ordinal) { ["orderId"] = new(null, order.Id.ToString()) }, cancellationToken);
        if (created.IsFailure)
        {
            return Result<FixtureDocument>.Failure(created.Errors);
        }

        foreach ((ModuleDocumentLine receiptLine, ReceiptLineInput input) in created.Value.Lines.Zip(command.Lines))
        {
            await _store.InsertClaimAsync(unitOfWork, new ReceiptClaim(receiptLine.Id, order.CompanyId, created.Value.Id, order.Id, input.OrderLineId, input.Quantity), cancellationToken);
            context.Audit.Record("FixtureReceiptClaim", receiptLine.Id, new Dictionary<string, FieldChange>(StringComparer.Ordinal) { ["orderLineId"] = new(null, input.OrderLineId.ToString()), ["quantity"] = new(null, input.Quantity.ToString(CultureInfo.InvariantCulture)) });
        }

        await _failures.ApplyAsync(new FixtureFailureContext(command.Failure, context.IdempotencyKey.Value, ct => _counters.WriteKernelTableAsync(unitOfWork, ct)), cancellationToken);
        return command.Failure == FixtureFailure.RejectAfterWrite
            ? Error.Rule("R-API-03", "rejected_after_write", "Injected rejection after the business write (fixture).")
            : FixtureDocuments.Snapshot(created.Value);
    }
}

/// <summary>
/// ACCEPT, the shape of a goods receipt's POST without the posting (P31-8): the receipt's own transition (class 1), the order with
/// the claimed lines (class 1a), the module's received quantities, and the order's system transition by what is still open.
/// </summary>
internal sealed class AcceptReceiptHandler : ICommandHandler<AcceptReceipt, FixtureDocument>
{
    private readonly IModuleDocuments _documents;
    private readonly IReceivingStore _store;
    private readonly ICounterStore _counters;
    private readonly FixtureFailureInjector _failures;

    public AcceptReceiptHandler(IModuleDocuments documents, IReceivingStore store, ICounterStore counters, FixtureFailureInjector failures)
    {
        _documents = documents;
        _store = store;
        _counters = counters;
        _failures = failures;
    }

    public async Task<Result<FixtureDocument>> HandleAsync(AcceptReceipt command, ICommandContext context, CancellationToken cancellationToken)
    {
        IUnitOfWork unitOfWork = context.UnitOfWork;
        Result<ModuleDocument> accepted = await _documents.TransitionAsync(context, FixtureDocumentTypes.Receipt, command.Id, FixtureDocumentTypes.AcceptVerb, command.ExpectedVersion, null, cancellationToken);
        if (accepted.IsFailure)
        {
            return Result<FixtureDocument>.Failure(accepted.Errors);
        }

        IReadOnlyList<ReceiptClaim> claims = await _store.ClaimsAsync(unitOfWork, command.Id, cancellationToken);
        Result<ModuleDocument> order = await _documents.LockSourceAsync(context, FixtureDocumentTypes.Order, claims[0].OrderId, [.. claims.Select(claim => claim.OrderLineId)], cancellationToken);
        if (order.IsFailure)
        {
            return Result<FixtureDocument>.Failure(order.Errors);
        }

        Dictionary<string, FieldChange> received = new(StringComparer.Ordinal);
        foreach (ReceiptClaim claim in claims)
        {
            ReceivedChange change = await _store.ReceiveAsync(unitOfWork, claim, cancellationToken);
            FieldChange text = new(change.Before.ToString(CultureInfo.InvariantCulture), change.After.ToString(CultureInfo.InvariantCulture));
            context.Audit.Record("FixtureOrderLineReceipt", claim.OrderLineId, new Dictionary<string, FieldChange>(StringComparer.Ordinal) { ["received"] = text });
            received[$"received.{claim.OrderLineId}"] = text;
        }

        IReadOnlyDictionary<Guid, decimal> total = await _store.ReceivedAsync(unitOfWork, order.Value.Id, cancellationToken);
        bool all = order.Value.Lines.All(line => total.GetValueOrDefault(line.Id) >= line.Quantity);
        // R-DOC-01: the registry decides whether the order may be received; an order cancelled meanwhile refuses here.
        Result<ModuleDocument> moved = await _documents.SystemTransitionAsync(context, order.Value.Id, all ? FixtureDocumentTypes.ReceiveAllVerb : FixtureDocumentTypes.ReceivePartVerb, received, cancellationToken);
        if (moved.IsFailure)
        {
            return Result<FixtureDocument>.Failure(moved.Errors);
        }

        await _failures.ApplyAsync(new FixtureFailureContext(command.Failure, context.IdempotencyKey.Value, ct => _counters.WriteKernelTableAsync(unitOfWork, ct)), cancellationToken);
        return command.Failure == FixtureFailure.RejectAfterWrite
            ? Error.Rule("R-API-03", "rejected_after_write", "Injected rejection after the business write (fixture).")
            : FixtureDocuments.Snapshot(accepted.Value);
    }
}
