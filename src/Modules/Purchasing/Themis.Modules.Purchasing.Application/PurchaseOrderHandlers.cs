using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Primitives;
using Themis.Modules.Purchasing.Contracts;
using Themis.Modules.Purchasing.Domain;

namespace Themis.Modules.Purchasing.Application;

/// <summary>
/// PURCHASE_ORDER.CREATE (S5-6, D-90): locks the company, then the supplier role (R-LED-08), so that neither is blocked while the order is written;
/// then what the role gives, the checks, the kernel document with its number and the module's rows, in one transaction (D-41).
/// </summary>
internal sealed class CreatePurchaseOrderHandler : ICommandHandler<CreatePurchaseOrder, PurchaseOrderView>
{
    private readonly IModuleDocuments _documents;
    private readonly PurchaseOrderRows _rows;

    public CreatePurchaseOrderHandler(IModuleDocuments documents, PurchaseOrderRows rows)
    {
        _documents = documents;
        _rows = rows;
    }

    public async Task<Result<PurchaseOrderView>> HandleAsync(CreatePurchaseOrder command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;
        Result<CompanyInfo> company = await _documents.LockCompanyAsync(context, command.CompanyId, cancellationToken);
        if (company.IsFailure)
        {
            return Result<PurchaseOrderView>.Failure(company.Errors);
        }

        Result<PartyRoleView> locked = await _documents.LockPartyRoleAsync(context, PurchasingDocumentTypes.PurchaseOrder, command.SupplierRoleId, cancellationToken);
        if (locked.IsFailure)
        {
            return Result<PurchaseOrderView>.Failure(locked.Errors);
        }

        // R-DOC-01: a Blocked or Inactive role takes no new order; read after the lock, so PARTY_ROLE.BLOCK waits or has been seen.
        PartyRoleView role = locked.Value;
        if (role.Status != MasterDataStatus.Active)
        {
            return Error.Rule(PostingGuardCodes.RuleId, "party_role_not_active", $"Supplier role {role.Id} is {role.Status}; a purchase order needs an Active one.", PurchaseOrderValidation.Field("supplierRoleId"));
        }

        // S5-6: the role gives what the request leaves out. Incoterm and place are one term, so one of the two given keeps both of the role's away.
        bool termGiven = command.Incoterm is not null || PurchaseOrderValidation.Trimmed(command.IncotermPlace) is not null;
        string? incoterm = termGiven ? command.Incoterm : role.Incoterm;
        string? place = PurchaseOrderValidation.Trimmed(termGiven ? command.IncotermPlace : role.IncotermPlace);
        Guid? paymentTermsId = command.PaymentTermsId ?? role.PaymentTermsId;
        if (await _rows.ReferenceErrorAsync(unitOfWork, role.PartyId, paymentTermsId, command.SupplierAddressId, cancellationToken) is { } reference)
        {
            return reference;
        }

        PurchaseOrder desired = new()
        {
            Id = Guid.Empty,
            CompanyId = command.CompanyId,
            RequestedReceiptDate = command.RequestedReceiptDate?.Value,
            Incoterm = incoterm,
            PaymentTermsId = paymentTermsId,
            SupplierAddressId = command.SupplierAddressId,
            CreatedAt = context.Now,
            CreatedBy = context.Principal.UserId.Value,
            UpdatedAt = context.Now,
            UpdatedBy = context.Principal.UserId.Value,
        };
        Result<ModuleDocument> created = await _documents.CreateAsync(context, PurchasingDocumentTypes.PurchaseOrder, DocumentTypes.CreateVerb,
            PurchaseOrderRows.Header(command.CompanyId, command.Currency ?? role.Currency, role.Id, command), PurchaseOrderRows.Lines(command), PurchaseOrder.Changes(null, desired), cancellationToken);
        if (created.IsFailure)
        {
            return Result<PurchaseOrderView>.Failure(created.Errors);
        }

        ModuleDocument document = created.Value;
        desired = desired with { Id = document.Id, IncotermPlace = await StorePlaceAsync(_documents, context, document.Id, place, cancellationToken) };
        (PurchaseOrder order, IReadOnlyDictionary<Guid, PurchaseOrderLine> lines) =
            await _rows.SaveAsync(context, document, before: null, desired, place is null ? null : new FieldChange(null, place), new Dictionary<Guid, PurchaseOrderLine>(), command, cancellationToken);
        return await _rows.ViewAsync(unitOfWork, document, order, lines, cancellationToken);
    }

    /// <summary>S5-7: the value goes to the kernel's erasable table and the module keeps the id of its row.</summary>
    internal static async Task<Guid?> StorePlaceAsync(IModuleDocuments documents, ICommandContext context, Guid documentId, string? place, CancellationToken cancellationToken)
    {
        if (place is null)
        {
            return null;
        }

        IReadOnlyDictionary<string, Guid> stored = await documents.StoreValuesAsync(context, PurchasingDocumentTypes.PurchaseOrder, documentId, PurchasingClassifiedFields.PurchaseOrderEntity,
            new Dictionary<string, string?>(StringComparer.Ordinal) { [PurchasingClassifiedFields.IncotermPlace] = place }, cancellationToken);
        return stored[PurchasingClassifiedFields.IncotermPlace];
    }
}

/// <summary>PURCHASE_ORDER.UPDATE (S5-6, D-90): locks the order at the request's version (R-API-02), then replaces the whole draft (R-DOC-02). It takes no company and no role lock: a Blocked supplier's draft can still be changed.</summary>
internal sealed class UpdatePurchaseOrderHandler : ICommandHandler<UpdatePurchaseOrder, PurchaseOrderView>
{
    private readonly IModuleDocuments _documents;
    private readonly IOrganisationReader _organisation;
    private readonly IPurchaseOrderStore _store;
    private readonly PurchaseOrderRows _rows;

    public UpdatePurchaseOrderHandler(IModuleDocuments documents, IOrganisationReader organisation, IPurchaseOrderStore store, PurchaseOrderRows rows)
    {
        _documents = documents;
        _organisation = organisation;
        _store = store;
        _rows = rows;
    }

    public async Task<Result<PurchaseOrderView>> HandleAsync(UpdatePurchaseOrder command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;
        Result<ModuleDocument> locked = await _documents.LockOwnAsync(context, PurchasingDocumentTypes.PurchaseOrder, command.Id, command.ExpectedVersion, cancellationToken);
        if (locked.IsFailure)
        {
            return Result<PurchaseOrderView>.Failure(locked.Errors);
        }

        ModuleDocument current = locked.Value;
        if (FixedError(command, current) is { } fixedError)
        {
            return fixedError;
        }

        Guid roleId = current.PartyRoleId!.Value;
        PartyRoleView role = await _organisation.GetPartyRoleAsync(unitOfWork, roleId, cancellationToken) ?? throw new InvalidOperationException($"Purchase order {current.Id} names supplier role {roleId}, which does not exist.");
        if (await _rows.ReferenceErrorAsync(unitOfWork, role.PartyId, command.PaymentTermsId, command.SupplierAddressId, cancellationToken) is { } reference)
        {
            return reference;
        }

        PurchaseOrder before = await _rows.RequireAsync(unitOfWork, current.Id, cancellationToken);
        PurchaseOrder desired = before with
        {
            RequestedReceiptDate = command.RequestedReceiptDate?.Value,
            Incoterm = command.Incoterm,
            PaymentTermsId = command.PaymentTermsId,
            SupplierAddressId = command.SupplierAddressId,
        };
        string? place = PurchaseOrderValidation.Trimmed(command.IncotermPlace);
        IncotermPlaceValue stored = await _rows.PlaceAsync(unitOfWork, before, cancellationToken);
        bool placeChanges = !string.Equals(stored.Text, place, StringComparison.Ordinal);

        // R-DOC-01 (D-73, D-90): a party is anonymised once, so no command could erase a place that is stored after that.
        if (placeChanges && place is not null && await _organisation.GetPartyNameAsync(unitOfWork, role.PartyId, cancellationToken) is { IsAnonymised: true })
        {
            return Error.Rule("R-DOC-01", "party_anonymised", "The supplier of this purchase order was anonymised, so the order takes no new Incoterm place.", PurchaseOrderValidation.Field("incotermPlace"));
        }

        IReadOnlyDictionary<Guid, PurchaseOrderLine> storedLines = await _store.LinesAsync(unitOfWork, current.Id, cancellationToken);
        Result<ModuleDocument> replaced = await _documents.ReplaceDraftAsync(context, PurchasingDocumentTypes.PurchaseOrder, current.Id, command.ExpectedVersion,
            PurchaseOrderRows.Header(current.CompanyId, currency: null, supplierRoleId: null, command), PurchaseOrderRows.Lines(command), PurchaseOrder.Changes(before, desired), cancellationToken);
        if (replaced.IsFailure)
        {
            return Result<PurchaseOrderView>.Failure(replaced.Errors);
        }

        // S5-7: the same text keeps its value row, so an UPDATE that only repeats it leaves no further row of personal data behind.
        // An erased place reads as none, and an UPDATE that gives none keeps the reference, so the order still shows that it was erased (D-90).
        FieldChange? placeChange = null;
        if (placeChanges)
        {
            placeChange = new FieldChange(stored.Text, place);
            desired = desired with { IncotermPlace = await CreatePurchaseOrderHandler.StorePlaceAsync(_documents, context, current.Id, place, cancellationToken) };
        }

        (PurchaseOrder order, IReadOnlyDictionary<Guid, PurchaseOrderLine> lines) = await _rows.SaveAsync(context, replaced.Value, before, desired, placeChange, storedLines, command, cancellationToken);
        return await _rows.ViewAsync(unitOfWork, replaced.Value, order, lines, cancellationToken);
    }

    /// <summary>S5-6: company, supplier role and currency do not change after CREATE; each may be sent back as it is.</summary>
    private static Error? FixedError(UpdatePurchaseOrder command, ModuleDocument current)
    {
        if (command.CompanyId is { } companyId && companyId != current.CompanyId)
        {
            return Error.Validation("company_fixed", "The company of a purchase order does not change; cancel the order and create another.", details: PurchaseOrderValidation.Field("companyId"));
        }

        if (command.SupplierRoleId is { } roleId && roleId != current.PartyRoleId)
        {
            return Error.Validation("party_role_fixed", "The supplier role of a purchase order does not change; cancel the order and create another.", details: PurchaseOrderValidation.Field("supplierRoleId"));
        }

        return command.Currency is { } currency && currency != current.Currency
            ? Error.Validation("currency_fixed", "The currency of a purchase order does not change; cancel the order and create another.", details: PurchaseOrderValidation.Field("currency"))
            : null;
    }
}

/// <summary>PURCHASE_ORDER.CANCEL (S5-6, D-90): the declared transition from Draft or Released with its reason; the module's rows, and what a release stored, stay as they are.</summary>
internal sealed class CancelPurchaseOrderHandler : ICommandHandler<CancelPurchaseOrder, PurchaseOrderView>
{
    private readonly IModuleDocuments _documents;
    private readonly PurchaseOrderRows _rows;

    public CancelPurchaseOrderHandler(IModuleDocuments documents, PurchaseOrderRows rows)
    {
        _documents = documents;
        _rows = rows;
    }

    public async Task<Result<PurchaseOrderView>> HandleAsync(CancelPurchaseOrder command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        Result<ModuleDocument> cancelled = await _documents.TransitionAsync(context, PurchasingDocumentTypes.PurchaseOrder, command.Id, PurchasingDocumentTypes.CancelVerb, command.ExpectedVersion,
            new ModuleDocumentDerived(Reason: PurchaseOrderValidation.Trimmed(command.Reason)), extensionChanges: null, cancellationToken);
        return cancelled.IsFailure
            ? Result<PurchaseOrderView>.Failure(cancelled.Errors)
            : await _rows.ViewAsync(context.UnitOfWork, cancelled.Value, cancellationToken);
    }
}

/// <summary>Every command on an existing order takes its scope from it (Build Brief, Authorisation); an unknown one is 404 before the permission is checked, as for every kernel document.</summary>
internal sealed class PurchaseOrderScopeResolver : IScopeResolver<UpdatePurchaseOrder>, IScopeResolver<ReleasePurchaseOrder>, IScopeResolver<ReopenPurchaseOrder>, IScopeResolver<CancelPurchaseOrder>
{
    private readonly IModuleDocuments _documents;

    public PurchaseOrderScopeResolver(IModuleDocuments documents)
    {
        _documents = documents;
    }

    public Task<Result<RequestScope>> ResolveAsync(UpdatePurchaseOrder request, IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ResolveAsync(request.Id, unitOfWork, cancellationToken);
    }

    public Task<Result<RequestScope>> ResolveAsync(ReleasePurchaseOrder request, IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ResolveAsync(request.Id, unitOfWork, cancellationToken);
    }

    public Task<Result<RequestScope>> ResolveAsync(ReopenPurchaseOrder request, IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ResolveAsync(request.Id, unitOfWork, cancellationToken);
    }

    public Task<Result<RequestScope>> ResolveAsync(CancelPurchaseOrder request, IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ResolveAsync(request.Id, unitOfWork, cancellationToken);
    }

    private async Task<Result<RequestScope>> ResolveAsync(Guid id, IUnitOfWork unitOfWork, CancellationToken cancellationToken) =>
        await _documents.FindAsync(unitOfWork, PurchasingDocumentTypes.PurchaseOrder, id, cancellationToken) is { } document
            ? RequestScope.ForCompany(document.CompanyId)
            : Error.NotFound(PurchaseOrderRows.NotFound, $"{PurchasingDocumentTypes.PurchaseOrder} {id} does not exist.");
}

/// <summary>GET one order of the company (PURCHASE_ORDER.READ); an order of another company is 404 (D-79).</summary>
internal sealed class GetPurchaseOrderHandler : IQueryHandler<GetPurchaseOrder, PurchaseOrderView>
{
    private readonly IModuleDocuments _documents;
    private readonly PurchaseOrderRows _rows;

    public GetPurchaseOrderHandler(IModuleDocuments documents, PurchaseOrderRows rows)
    {
        _documents = documents;
        _rows = rows;
    }

    public async Task<Result<PurchaseOrderView>> HandleAsync(GetPurchaseOrder query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        ModuleDocument? document = await _documents.FindAsync(context.UnitOfWork, PurchasingDocumentTypes.PurchaseOrder, query.Id, cancellationToken);
        return document is null || document.CompanyId != query.CompanyId
            ? Error.NotFound(PurchaseOrderRows.NotFound, $"{PurchasingDocumentTypes.PurchaseOrder} {query.Id} does not exist in company {query.CompanyId}.")
            : await _rows.ViewAsync(context.UnitOfWork, document, cancellationToken);
    }
}

/// <summary>GET a page of the company's orders (PURCHASE_ORDER.READ) from the kernel document alone: it reads no row of the module and no personal value.</summary>
internal sealed class ListPurchaseOrdersHandler : IQueryHandler<ListPurchaseOrders, PurchaseOrderPage>
{
    private readonly IModuleDocuments _documents;

    public ListPurchaseOrdersHandler(IModuleDocuments documents)
    {
        _documents = documents;
    }

    public async Task<Result<PurchaseOrderPage>> HandleAsync(ListPurchaseOrders query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        Result<ModuleDocumentPage> page = await _documents.ListAsync(context.UnitOfWork, PurchasingDocumentTypes.PurchaseOrder, query.CompanyId, query.Status is { } status ? [status] : null, query.SupplierRoleId, query.After, query.Limit, cancellationToken);
        return page.IsFailure
            ? Result<PurchaseOrderPage>.Failure(page.Errors)
            : new PurchaseOrderPage(
                [.. page.Value.Items.Select(item => new PurchaseOrderSummary(item.Id, item.CompanyId, item.Status, item.DocumentNumber, item.DocumentDate, item.PartyRoleId!.Value, item.Currency, item.WarehouseId, item.ExternalReference, item.Version))],
                page.Value.Next);
    }
}
