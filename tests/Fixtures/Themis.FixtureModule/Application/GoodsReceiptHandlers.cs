using Themis.FixtureModule.Contracts;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Contracts.Settings;
using Themis.Kernel.Primitives;

namespace Themis.FixtureModule.Application;

internal sealed class CreatePurchaseHandler : ICommandHandler<CreatePurchase, FixtureDocument>
{
    private readonly IModuleDocuments _documents;

    public CreatePurchaseHandler(IModuleDocuments documents)
    {
        _documents = documents;
    }

    public async Task<Result<FixtureDocument>> HandleAsync(CreatePurchase command, ICommandContext context, CancellationToken cancellationToken) =>
        FixtureDocuments.Snapshot(await _documents.CreateAsync(context, FixtureDocumentTypes.Purchase, DocumentTypes.CreateVerb,
            new ModuleDocumentHeader(command.CompanyId, command.DocumentDate, WarehouseId: command.WarehouseId, Currency: command.Currency, PartyRoleId: command.PartyRoleId),
            [.. command.Lines.Select(line => new ModuleDocumentLineInput(line.LineNumber, line.ItemId, line.Quantity, StockStatus.Available, UnitCode: line.UnitCode, UnitPrice: line.UnitPrice, PriceUnitQty: line.PriceUnitQty, DiscountPct: line.DiscountPct))], null, cancellationToken));
}

/// <summary>RELEASE: every line is open in full, and its net amount is calculated.</summary>
internal sealed class ReleasePurchaseHandler : ICommandHandler<ReleasePurchase, FixtureDocument>
{
    private readonly IModuleDocuments _documents;

    public ReleasePurchaseHandler(IModuleDocuments documents)
    {
        _documents = documents;
    }

    public async Task<Result<FixtureDocument>> HandleAsync(ReleasePurchase command, ICommandContext context, CancellationToken cancellationToken)
    {
        Result<ModuleDocument> purchase = await _documents.LockOwnAsync(context, FixtureDocumentTypes.Purchase, command.Id, command.ExpectedVersion, cancellationToken);
        return purchase.IsFailure
            ? Result<FixtureDocument>.Failure(purchase.Errors)
            : FixtureDocuments.Snapshot(await _documents.TransitionAsync(context, FixtureDocumentTypes.Purchase, command.Id, FixtureDocumentTypes.ReleaseVerb, command.ExpectedVersion,
                new ModuleDocumentDerived(Lines: [.. purchase.Value.Lines.Select(line => new ModuleDocumentLineDerived(line.Id, GoodsReceiptLines.Net(line, line.Quantity), line.QuantityBase))]), null, cancellationToken));
    }
}

internal static class GoodsReceiptLines
{
    /// <summary>The amount of a quantity at the line's price, to the two decimals of the currencies the tests use.</summary>
    public static decimal Net(ModuleDocumentLine purchaseLine, decimal quantity) =>
        DecimalRounding.MultiplyDivide(quantity * purchaseLine.UnitPrice!.Value.Value, 100m - purchaseLine.DiscountPct!.Value.Value, purchaseLine.PriceUnitQty!.Value * 100m, 2, RoundingMode.HalfAwayFromZero);
}

/// <summary>CREATE_FROM_ORDER: the purchase with the named lines locked as the source, a Draft in its units, and one link per line in the decided direction (S6-4).</summary>
internal sealed class CreateGoodsReceiptHandler : ICommandHandler<CreateGoodsReceipt, FixtureDocument>
{
    private readonly IModuleDocuments _documents;

    public CreateGoodsReceiptHandler(IModuleDocuments documents)
    {
        _documents = documents;
    }

    public async Task<Result<FixtureDocument>> HandleAsync(CreateGoodsReceipt command, ICommandContext context, CancellationToken cancellationToken)
    {
        Result<ModuleDocument> locked = await _documents.LockSourceAsync(context, FixtureDocumentTypes.Purchase, command.PurchaseId, [.. command.Lines.Select(line => line.PurchaseLineId)], cancellationToken);
        if (locked.IsFailure)
        {
            return Result<FixtureDocument>.Failure(locked.Errors);
        }

        ModuleDocument purchase = locked.Value;
        Dictionary<Guid, ModuleDocumentLine> ordered = purchase.Lines.ToDictionary(line => line.Id);
        Result<ModuleDocument> created = await _documents.CreateAsync(context, FixtureDocumentTypes.GoodsReceipt, FixtureDocumentTypes.CreateFromOrderVerb,
            new ModuleDocumentHeader(purchase.CompanyId, command.DocumentDate, WarehouseId: purchase.WarehouseId, Currency: purchase.Currency, PartyRoleId: purchase.PartyRoleId),
            [.. command.Lines.Select((line, index) => new ModuleDocumentLineInput(index + 1, ordered[line.PurchaseLineId].ItemId, line.Quantity, line.StockStatus, LotId: line.LotId, UnitCode: ordered[line.PurchaseLineId].UnitCode))], null, cancellationToken);
        if (created.IsFailure)
        {
            return Result<FixtureDocument>.Failure(created.Errors);
        }

        foreach ((ModuleDocumentLine received, GoodsReceiptLineInput input) in created.Value.Lines.Zip(command.Lines))
        {
            Result<ModuleDocumentLink> link = await _documents.CreateLinkAsync(context, new ModuleDocumentLinkInput(purchase.CompanyId, input.PurchaseLineId, received.Id, DocumentLinkType.Fulfils, received.QuantityBase), cancellationToken);
            if (link.IsFailure)
            {
                return Result<FixtureDocument>.Failure(link.Errors);
            }
        }

        return FixtureDocuments.Snapshot(created.Value);
    }
}

internal sealed class UpdateGoodsReceiptHandler : ICommandHandler<UpdateGoodsReceipt, FixtureDocument>
{
    private readonly IModuleDocuments _documents;

    public UpdateGoodsReceiptHandler(IModuleDocuments documents)
    {
        _documents = documents;
    }

    public async Task<Result<FixtureDocument>> HandleAsync(UpdateGoodsReceipt command, ICommandContext context, CancellationToken cancellationToken)
    {
        Result<ModuleDocument> own = await _documents.LockOwnAsync(context, FixtureDocumentTypes.GoodsReceipt, command.Id, command.ExpectedVersion, cancellationToken);
        if (own.IsFailure)
        {
            return Result<FixtureDocument>.Failure(own.Errors);
        }

        ModuleDocument receipt = own.Value;
        return FixtureDocuments.Snapshot(await _documents.ReplaceDraftAsync(context, FixtureDocumentTypes.GoodsReceipt, command.Id, command.ExpectedVersion,
            new ModuleDocumentHeader(receipt.CompanyId, receipt.DocumentDate, WarehouseId: receipt.WarehouseId, ExternalReference: command.ExternalReference),
            [.. receipt.Lines.Select(line => new ModuleDocumentLineInput(line.LineNumber, line.ItemId, line.Quantity, line.StockStatus, line.WarehouseId, line.LotId, line.UnitCode, line.UnitPrice, line.PriceUnitQty, line.DiscountPct))], null, cancellationToken));
    }
}

/// <summary>
/// POST in the order of S6-5: the receipt, its purchase with the received lines, the company, the supplier exclusively, and then the post call, which changes the purchase too. What was
/// received before is the sum of the links to Posted receipts, read after the lock of the purchase, so that two receipts of one line never both see it open.
/// </summary>
internal sealed class PostGoodsReceiptHandler : ICommandHandler<PostGoodsReceipt, FixtureDocument>
{
    private readonly IModuleDocuments _documents;

    public PostGoodsReceiptHandler(IModuleDocuments documents)
    {
        _documents = documents;
    }

    public async Task<Result<FixtureDocument>> HandleAsync(PostGoodsReceipt command, ICommandContext context, CancellationToken cancellationToken)
    {
        Result<ModuleDocument> own = await _documents.LockOwnAsync(context, FixtureDocumentTypes.GoodsReceipt, command.Id, command.ExpectedVersion, cancellationToken);
        if (own.IsFailure)
        {
            return Result<FixtureDocument>.Failure(own.Errors);
        }

        ModuleDocument receipt = own.Value;
        // A link is never changed, so this read needs no lock.
        Dictionary<Guid, ModuleDocumentLink> links = (await _documents.LinksAsync(context.UnitOfWork, receipt.Id, cancellationToken)).ToDictionary(link => link.ToLineId);
        Result<ModuleDocument> source = await _documents.LockSourceAsync(context, FixtureDocumentTypes.Purchase, links.Values.First().FromDocumentId, [.. links.Values.Select(link => link.FromLineId).Distinct()], cancellationToken, anyLineStatus: true);
        if (source.IsFailure)
        {
            return Result<FixtureDocument>.Failure(source.Errors);
        }

        Result<CompanyInfo> company = await _documents.LockCompanyAsync(context, receipt.CompanyId, cancellationToken);
        if (company.IsFailure)
        {
            return Result<FixtureDocument>.Failure(company.Errors);
        }

        Result<PartyRoleView> supplier = await _documents.LockPartyRoleAsync(context, FixtureDocumentTypes.GoodsReceipt, receipt.PartyRoleId!.Value, cancellationToken, PartyRoleLock.Exclusive);
        if (supplier.IsFailure)
        {
            return Result<FixtureDocument>.Failure(supplier.Errors);
        }

        if (supplier.Value.Status == MasterDataStatus.Inactive)
        {
            return Error.Rule("R-DOC-01", "party_role_not_active", "The supplier is Inactive.");
        }

        ModuleDocument purchase = source.Value;
        Dictionary<Guid, ModuleDocumentLine> ordered = purchase.Lines.ToDictionary(line => line.Id);
        Dictionary<Guid, decimal> received = await PurchaseReceipts.ReceivedAsync(_documents, context, purchase, link => link.Status == DocumentStatus.Posted || link.Link.ToDocumentId == receipt.Id, cancellationToken);
        if (purchase.Lines.Any(line => received[line.Id] > line.QuantityBase))
        {
            return Error.Rule("R-DOC-01", "over_received", "More would be received than is open.");
        }

        return FixtureDocuments.Snapshot(await _documents.PostAsync(context, new ModuleDocumentPosting(
            FixtureDocumentTypes.GoodsReceipt, receipt.Id, command.ExpectedVersion, DocumentTypes.PostVerb, command.PostingDate, "Fixture goods receipt",
            [.. receipt.Lines.Select(line => Priced(line, ordered[links[line.Id].FromLineId]))],
            PurchaseReceipts.Change(purchase, received),
            SettingKeys.FourEyesGoodsReceipt), cancellationToken));
    }

    /// <summary>S6-3: the receipt line takes the price of its purchase line, and its own amount.</summary>
    private static ModuleDocumentLineDerived Priced(ModuleDocumentLine line, ModuleDocumentLine ordered) =>
        new(line.Id, GoodsReceiptLines.Net(ordered, line.Quantity), UnitPrice: ordered.UnitPrice, PriceUnitQty: ordered.PriceUnitQty, DiscountPct: ordered.DiscountPct);
}

/// <summary>What a post and a reversal write on the purchase (S6-7), from the quantities its receipts bring, summed anew each time.</summary>
internal static class PurchaseReceipts
{
    /// <summary>The base quantity received per line of the locked purchase, over the links the caller counts.</summary>
    public static async Task<Dictionary<Guid, decimal>> ReceivedAsync(IModuleDocuments documents, ICommandContext context, ModuleDocument purchase, Func<ModuleSourceLink, bool> counts, CancellationToken cancellationToken)
    {
        Dictionary<Guid, decimal> received = purchase.Lines.ToDictionary(line => line.Id, _ => 0m);
        foreach (ModuleSourceLink link in (await documents.SourceLinksAsync(context, purchase.Id, cancellationToken)).Where(counts))
        {
            received[link.Link.FromLineId] += link.Link.QuantityBase;
        }

        return received;
    }

    /// <summary>
    /// The open quantities that differ, and the status: Received when every line is received in full or Closed, Released when nothing is received, else
    /// PartlyReceived, tested in this order. A Closed line stays Closed with 0 open; no status of a line changes here.
    /// </summary>
    public static ModuleSourceChange Change(ModuleDocument purchase, Dictionary<Guid, decimal> received)
    {
        Dictionary<Guid, decimal> open = purchase.Lines.ToDictionary(line => line.Id, line => line.LineStatus == LineStatus.Closed ? 0m : Math.Max(0m, line.QuantityBase - received[line.Id]));
        (DocumentStatusCode status, string verb) = open.Values.All(quantity => quantity == 0) ? (FixtureDocumentTypes.Received, FixtureDocumentTypes.ReceiveAllVerb)
            : received.Values.All(quantity => quantity == 0) ? (FixtureDocumentTypes.Released, FixtureDocumentTypes.ReceiveNoneVerb)
            : (FixtureDocumentTypes.PartlyReceived, FixtureDocumentTypes.ReceivePartVerb);
        return new ModuleSourceChange(purchase.Id, [.. purchase.Lines.Where(line => line.OpenQuantityBase != open[line.Id]).Select(line => new ModuleDocumentLineDerived(line.Id, OpenQuantityBase: open[line.Id]))], status == purchase.Status ? null : verb);
    }
}

/// <summary>REVERSE in the order of S6-5: the receipt, its purchase with the received lines whatever their status, the company, and then the reverse call, which changes the purchase too. The supplier is not locked.</summary>
internal sealed class ReverseGoodsReceiptHandler : ICommandHandler<ReverseGoodsReceipt, FixtureDocument>
{
    private readonly IModuleDocuments _documents;

    public ReverseGoodsReceiptHandler(IModuleDocuments documents)
    {
        _documents = documents;
    }

    public async Task<Result<FixtureDocument>> HandleAsync(ReverseGoodsReceipt command, ICommandContext context, CancellationToken cancellationToken)
    {
        Result<ModuleDocument> own = await _documents.LockOwnAsync(context, FixtureDocumentTypes.GoodsReceipt, command.Id, command.ExpectedVersion, cancellationToken);
        if (own.IsFailure)
        {
            return Result<FixtureDocument>.Failure(own.Errors);
        }

        IReadOnlyList<ModuleDocumentLink> links = await _documents.LinksAsync(context.UnitOfWork, command.Id, cancellationToken);
        Result<ModuleDocument> source = await _documents.LockSourceAsync(context, FixtureDocumentTypes.Purchase, links[0].FromDocumentId, [.. links.Select(link => link.FromLineId).Distinct()], cancellationToken, anyLineStatus: true);
        if (source.IsFailure)
        {
            return Result<FixtureDocument>.Failure(source.Errors);
        }

        Result<CompanyInfo> company = await _documents.LockCompanyAsync(context, own.Value.CompanyId, cancellationToken);
        if (company.IsFailure)
        {
            return Result<FixtureDocument>.Failure(company.Errors);
        }

        Dictionary<Guid, decimal> received = await PurchaseReceipts.ReceivedAsync(_documents, context, source.Value, link => link.Status == DocumentStatus.Posted && link.Link.ToDocumentId != command.Id, cancellationToken);
        return FixtureDocuments.Snapshot(await _documents.ReverseAsync(context, new ModuleDocumentReversal(
            FixtureDocumentTypes.GoodsReceipt, command.Id, command.ExpectedVersion, DocumentTypes.ReverseVerb, command.PostingDate, command.Reason, $"Reversal of fixture goods receipt {own.Value.DocumentNumber}",
            PurchaseReceipts.Change(source.Value, received)), cancellationToken));
    }
}

/// <summary>The scope of a command on an existing purchase or goods receipt is the document's company (Build Brief, Authorisation).</summary>
internal sealed class GoodsReceiptScopeResolver : IScopeResolver<ReleasePurchase>, IScopeResolver<CreateGoodsReceipt>, IScopeResolver<UpdateGoodsReceipt>, IScopeResolver<PostGoodsReceipt>, IScopeResolver<ReverseGoodsReceipt>
{
    private readonly IModuleDocuments _documents;

    public GoodsReceiptScopeResolver(IModuleDocuments documents)
    {
        _documents = documents;
    }

    public Task<Result<RequestScope>> ResolveAsync(ReleasePurchase request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) => ResolveAsync(unitOfWork, FixtureDocumentTypes.Purchase, request.Id, cancellationToken);

    public Task<Result<RequestScope>> ResolveAsync(CreateGoodsReceipt request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) => ResolveAsync(unitOfWork, FixtureDocumentTypes.Purchase, request.PurchaseId, cancellationToken);

    public Task<Result<RequestScope>> ResolveAsync(UpdateGoodsReceipt request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) => ResolveAsync(unitOfWork, FixtureDocumentTypes.GoodsReceipt, request.Id, cancellationToken);

    public Task<Result<RequestScope>> ResolveAsync(PostGoodsReceipt request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) => ResolveAsync(unitOfWork, FixtureDocumentTypes.GoodsReceipt, request.Id, cancellationToken);

    public Task<Result<RequestScope>> ResolveAsync(ReverseGoodsReceipt request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) => ResolveAsync(unitOfWork, FixtureDocumentTypes.GoodsReceipt, request.Id, cancellationToken);

    private async Task<Result<RequestScope>> ResolveAsync(IUnitOfWork unitOfWork, string documentType, Guid id, CancellationToken cancellationToken) =>
        await _documents.FindAsync(unitOfWork, documentType, id, cancellationToken) is { } document
            ? RequestScope.ForCompany(document.CompanyId)
            : Error.NotFound("document_not_found", $"{documentType} {id} does not exist.");
}
