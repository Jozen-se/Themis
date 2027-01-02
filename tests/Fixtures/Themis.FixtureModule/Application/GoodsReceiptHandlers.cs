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
        Dictionary<Guid, decimal> open = purchase.Lines.ToDictionary(line => line.Id, line => line.QuantityBase);
        foreach (ModuleSourceLink earlier in await _documents.SourceLinksAsync(context, purchase.Id, cancellationToken))
        {
            if (earlier.Status == DocumentStatus.Posted || earlier.Link.ToDocumentId == receipt.Id)
            {
                open[earlier.Link.FromLineId] -= earlier.Link.QuantityBase;
            }
        }

        if (open.Values.Any(quantity => quantity < 0))
        {
            return Error.Rule("R-DOC-01", "over_received", "More would be received than is open.");
        }

        string? verb = open.Values.All(quantity => quantity == 0) ? FixtureDocumentTypes.ReceiveAllVerb : purchase.Status == FixtureDocumentTypes.Released ? FixtureDocumentTypes.ReceivePartVerb : null;
        return FixtureDocuments.Snapshot(await _documents.PostAsync(context, new ModuleDocumentPosting(
            FixtureDocumentTypes.GoodsReceipt, receipt.Id, command.ExpectedVersion, DocumentTypes.PostVerb, command.PostingDate, "Fixture goods receipt",
            [.. receipt.Lines.Select(line => Priced(line, ordered[links[line.Id].FromLineId]))],
            new ModuleSourceChange(purchase.Id, [.. open.Where(line => line.Value != ordered[line.Key].OpenQuantityBase).Select(line => new ModuleDocumentLineDerived(line.Key, OpenQuantityBase: line.Value, LineStatus: line.Value == 0 ? LineStatus.Closed : LineStatus.Open))], verb),
            SettingKeys.FourEyesGoodsReceipt), cancellationToken));
    }

    /// <summary>S6-3: the receipt line takes the price of its purchase line, and its own amount.</summary>
    private static ModuleDocumentLineDerived Priced(ModuleDocumentLine line, ModuleDocumentLine ordered) =>
        new(line.Id, GoodsReceiptLines.Net(ordered, line.Quantity), UnitPrice: ordered.UnitPrice, PriceUnitQty: ordered.PriceUnitQty, DiscountPct: ordered.DiscountPct);
}

/// <summary>The scope of a command on an existing purchase or goods receipt is the document's company (Build Brief, Authorisation).</summary>
internal sealed class GoodsReceiptScopeResolver : IScopeResolver<ReleasePurchase>, IScopeResolver<CreateGoodsReceipt>, IScopeResolver<UpdateGoodsReceipt>, IScopeResolver<PostGoodsReceipt>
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

    private async Task<Result<RequestScope>> ResolveAsync(IUnitOfWork unitOfWork, string documentType, Guid id, CancellationToken cancellationToken) =>
        await _documents.FindAsync(unitOfWork, documentType, id, cancellationToken) is { } document
            ? RequestScope.ForCompany(document.CompanyId)
            : Error.NotFound("document_not_found", $"{documentType} {id} does not exist.");
}
