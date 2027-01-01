using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.MasterData;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Primitives;
using Themis.Modules.Purchasing.Contracts;
using Themis.Modules.Purchasing.Domain;

namespace Themis.Modules.Purchasing.Application;

/// <summary>The Incoterm place of an order as the document store answers for it (S5-7): its text, or nothing and whether it was erased.</summary>
internal sealed record IncotermPlaceValue(string? Text, bool Erased)
{
    public static IncotermPlaceValue None { get; } = new(null, Erased: false);
}

/// <summary>What the commands and the read of a purchase order share: the checks against master data, the module's rows with their audit entries, and the view (S5-6, D-90).</summary>
internal sealed class PurchaseOrderRows
{
    public const string NotFound = "document_not_found";

    private readonly IModuleDocuments _documents;
    private readonly IOrganisationReader _organisation;
    private readonly IMasterDataReader _masterData;
    private readonly IPurchaseOrderStore _store;

    public PurchaseOrderRows(IModuleDocuments documents, IOrganisationReader organisation, IMasterDataReader masterData, IPurchaseOrderStore store)
    {
        _documents = documents;
        _organisation = organisation;
        _masterData = masterData;
        _store = store;
    }

    /// <summary>The payment terms exist, and the address is one of the supplier's party that is not erased; its validity on a date waits for RELEASE (S5-13).</summary>
    public async Task<Error?> ReferenceErrorAsync(IUnitOfWork unitOfWork, Guid supplierPartyId, Guid? paymentTermsId, Guid? supplierAddressId, CancellationToken cancellationToken)
    {
        if (paymentTermsId is { } termsId && await _masterData.GetPaymentTermsAsync(unitOfWork, termsId, cancellationToken) is null)
        {
            return Error.Validation("payment_terms_unknown", $"Payment terms {termsId} do not exist.", details: PurchaseOrderValidation.Field("paymentTermsId"));
        }

        if (supplierAddressId is { } addressId)
        {
            IReadOnlyList<AddressView> addresses = await _organisation.GetAddressesAsync(unitOfWork, supplierPartyId, cancellationToken);
            if (!addresses.Any(address => address.Id == addressId && !address.IsAnonymised))
            {
                return Error.Validation("supplier_address_unknown", $"Address {addressId} is not an address of the supplier, or it was anonymised.", details: PurchaseOrderValidation.Field("supplierAddressId"));
            }
        }

        return null;
    }

    public static ModuleDocumentHeader Header(Guid companyId, CurrencyCode? currency, Guid? supplierRoleId, IPurchaseOrderFields fields) =>
        new(companyId, fields.DocumentDate!.Value, PostingDate: null, fields.WarehouseId, fields.ExternalReference, currency, supplierRoleId);

    /// <summary>An order line has no stock status and no lot in the request; the kernel's line is Available (S5-6).</summary>
    public static IReadOnlyList<ModuleDocumentLineInput> Lines(IPurchaseOrderFields fields) =>
    [
        .. (fields.Lines ?? []).Select(line => new ModuleDocumentLineInput(line.LineNumber!.Value, line.ItemId, line.Quantity!.Value, StockStatus.Available, line.WarehouseId, LotId: null, line.UnitCode, line.UnitPrice, line.PriceUnitQty, line.DiscountPct)),
    ];

    /// <summary>
    /// Writes the module's rows of a draft the kernel has stored and records their audit entries, one for the order and one per line whose own fields
    /// changed (R-AUD-01). <paramref name="desired"/> carries the fields of the request; its version and dates are set here. A line's row is found by the
    /// kernel line's id, so a reopened line goes on with the row it had. Returns the order as stored.
    /// </summary>
    public async Task<(PurchaseOrder Order, IReadOnlyDictionary<Guid, PurchaseOrderLine> Lines)> SaveAsync(
        ICommandContext context, ModuleDocument document, PurchaseOrder? before, PurchaseOrder desired, FieldChange? placeChange, IReadOnlyDictionary<Guid, PurchaseOrderLine> storedLines, IPurchaseOrderFields fields, CancellationToken cancellationToken)
    {
        Dictionary<string, FieldChange> changes = PurchaseOrder.Changes(before, desired);
        if (placeChange is not null)
        {
            // The audit writer replaces the text by a reference (D-66); it never enters the outbox event.
            changes[PurchasingClassifiedFields.IncotermPlace] = placeChange;
        }

        PurchaseOrder order = before ?? desired;
        bool orderChanged = before is null || changes.Count > 0 || before.IncotermPlace != desired.IncotermPlace;
        if (orderChanged)
        {
            order = desired with { Version = before is null ? 1 : before.Version + 1, UpdatedAt = context.Now, UpdatedBy = context.Principal.UserId.Value };
            changes["version"] = new FieldChange(RowChanges.Text(before?.Version), RowChanges.Text(order.Version));
            context.Audit.Record(PurchasingClassifiedFields.PurchaseOrderEntity, order.Id, changes);
        }

        Dictionary<Guid, PurchaseOrderLine> lines = new(storedLines);
        List<PurchaseOrderLine> added = [];
        List<PurchaseOrderLine> changed = [];
        Dictionary<int, PurchaseOrderLineInput> inputs = (fields.Lines ?? []).ToDictionary(line => line.LineNumber!.Value);
        foreach (ModuleDocumentLine line in document.Lines)
        {
            PurchaseOrderLineInput input = inputs[line.LineNumber];
            PurchaseOrderLine? stored = lines.GetValueOrDefault(line.Id);
            PurchaseOrderLine after = (stored ?? NewLine(context, document, line)) with { ExpectedDate = input.ExpectedDate?.Value, SupplierItemNumber = PurchaseOrderValidation.Trimmed(input.SupplierItemNumber) };
            Dictionary<string, FieldChange> lineChanges = PurchaseOrderLine.Changes(stored, after);
            if (lineChanges.Count == 0)
            {
                continue;
            }

            after = after with { Version = stored is null ? 1 : stored.Version + 1, UpdatedAt = context.Now, UpdatedBy = context.Principal.UserId.Value };
            lineChanges["version"] = new FieldChange(RowChanges.Text(stored?.Version), RowChanges.Text(after.Version));
            context.Audit.Record("PurchaseOrderLine", after.Id, lineChanges);
            lines[after.Id] = after;
            (stored is null ? added : changed).Add(after);
        }

        await _store.SaveAsync(context.UnitOfWork, orderChanged ? order : null, before is null, added, changed, cancellationToken);
        return (order, lines);
    }

    /// <summary>
    /// What a RELEASE writes in the module's rows (S5-10): its time, and the role's over-receipt tolerance on every line of the order. Each row that changes gets
    /// its audit entry (R-AUD-01); a line whose tolerance is the one it has is left alone.
    /// </summary>
    public async Task SaveReleaseAsync(ICommandContext context, ModuleDocument document, PurchaseOrder before, PurchaseOrder desired, Percent tolerance, CancellationToken cancellationToken)
    {
        Dictionary<string, FieldChange> changes = PurchaseOrder.Changes(before, desired);
        PurchaseOrder order = desired with { Version = before.Version + 1, UpdatedAt = context.Now, UpdatedBy = context.Principal.UserId.Value };
        changes["version"] = new FieldChange(RowChanges.Text(before.Version), RowChanges.Text(order.Version));
        context.Audit.Record(PurchasingClassifiedFields.PurchaseOrderEntity, order.Id, changes);

        IReadOnlyDictionary<Guid, PurchaseOrderLine> stored = await _store.LinesAsync(context.UnitOfWork, document.Id, cancellationToken);
        List<PurchaseOrderLine> changed = [];
        foreach (ModuleDocumentLine line in document.Lines)
        {
            PurchaseOrderLine current = stored[line.Id];
            PurchaseOrderLine after = current with { OverReceiptTolerancePct = tolerance.Value };
            Dictionary<string, FieldChange> lineChanges = PurchaseOrderLine.Changes(current, after);
            if (lineChanges.Count == 0)
            {
                continue;
            }

            after = after with { Version = current.Version + 1, UpdatedAt = context.Now, UpdatedBy = context.Principal.UserId.Value };
            lineChanges["version"] = new FieldChange(RowChanges.Text(current.Version), RowChanges.Text(after.Version));
            context.Audit.Record("PurchaseOrderLine", after.Id, lineChanges);
            changed.Add(after);
        }

        await _store.SaveAsync(context.UnitOfWork, order, isNew: false, [], changed, cancellationToken);
    }

    /// <summary>The Incoterm place behind the order's reference (S5-7), for a caller the pipeline has authorised for the order.</summary>
    public async Task<IncotermPlaceValue> PlaceAsync(IUnitOfWork unitOfWork, PurchaseOrder order, CancellationToken cancellationToken) =>
        order.IncotermPlace is { } reference
            ? Place(order, await _documents.ReadValuesAsync(unitOfWork, order.Id, [reference], cancellationToken))
            : IncotermPlaceValue.None;

    /// <summary>The order and its lines as the API shows them, read on the caller's unit of work.</summary>
    public async Task<PurchaseOrderView> ViewAsync(IUnitOfWork unitOfWork, ModuleDocument document, CancellationToken cancellationToken) =>
        await ViewAsync(unitOfWork, document, await RequireAsync(unitOfWork, document.Id, cancellationToken), await _store.LinesAsync(unitOfWork, document.Id, cancellationToken), cancellationToken);

    /// <summary>The same with the module's rows at hand. Every personal value of the order, its place and its three addresses, is read in one call (S5-7).</summary>
    public async Task<PurchaseOrderView> ViewAsync(IUnitOfWork unitOfWork, ModuleDocument document, PurchaseOrder order, IReadOnlyDictionary<Guid, PurchaseOrderLine> lines, CancellationToken cancellationToken)
    {
        List<Guid> references = [.. new[] { document.PartyAddress, document.BillTo, document.ShipTo }.OfType<DocumentAddressSnapshot>().SelectMany(snapshot => snapshot.Values.Values)];
        if (order.IncotermPlace is { } place)
        {
            references.Add(place);
        }

        IReadOnlyDictionary<Guid, PersonalDataResolution> values = references.Count == 0
            ? new Dictionary<Guid, PersonalDataResolution>()
            : await _documents.ReadValuesAsync(unitOfWork, document.Id, references, cancellationToken);
        return new PurchaseOrderView(
            document.Id, document.CompanyId, document.DocumentType, document.Status, document.DocumentNumber, document.DocumentDate, document.PartyRoleId!.Value, document.Currency, document.WarehouseId, document.ExternalReference,
            Date(order.RequestedReceiptDate), order.SupplierAddressId, order.PaymentTermsId, order.Incoterm, Place(order, values).Text, Place(order, values).Erased, document.Reason,
            order.ReleasedAt, Address(document, document.PartyAddress, values), Address(document, document.BillTo, values), Address(document, document.ShipTo, values), document.Version,
            [
                .. document.Lines.Select(line => new PurchaseOrderLineView(
                    line.Id, line.LineNumber, line.LineStatus, line.ItemId, line.Description, line.Quantity, line.UnitCode, line.QuantityBase, line.UnitPrice, line.PriceUnitQty!.Value, line.DiscountPct!.Value, line.WarehouseId,
                    Date(lines[line.Id].ExpectedDate), lines[line.Id].SupplierItemNumber, line.LineNetAmount, line.OpenQuantityBase, lines[line.Id].OverReceiptTolerancePct is { } tolerance ? Percent.From(tolerance) : null)),
            ]);
    }

    /// <summary>CREATE writes the document and the module's row in one transaction, so a document without its row is a defect.</summary>
    public async Task<PurchaseOrder> RequireAsync(IUnitOfWork unitOfWork, Guid id, CancellationToken cancellationToken) =>
        await _store.FindAsync(unitOfWork, id, cancellationToken) ?? throw new InvalidOperationException($"Document {id} is a {PurchasingDocumentTypes.PurchaseOrder} without its row in purchasing.purchase_order.");

    private static IncotermPlaceValue Place(PurchaseOrder order, IReadOnlyDictionary<Guid, PersonalDataResolution> values)
    {
        if (order.IncotermPlace is not { } reference)
        {
            return IncotermPlaceValue.None;
        }

        PersonalDataResolution place = Value(order.Id, reference, values);
        return new IncotermPlaceValue(place.Value, place.State == PersonalDataState.Erased);
    }

    private static PurchaseOrderAddressView? Address(ModuleDocument document, DocumentAddressSnapshot? snapshot, IReadOnlyDictionary<Guid, PersonalDataResolution> values)
    {
        if (snapshot is null)
        {
            return null;
        }

        Dictionary<string, PersonalDataResolution> fields = snapshot.Values.ToDictionary(field => field.Key, field => Value(document.Id, field.Value, values), StringComparer.Ordinal);
        string? Text(string field) => fields.GetValueOrDefault(field)?.Value;
        return new PurchaseOrderAddressView(snapshot.AddressId, snapshot.CountryCode, Text(DocumentSnapshots.PartyName), Text(DocumentSnapshots.Attention), Text(DocumentSnapshots.Line1), Text(DocumentSnapshots.Line2),
            Text(DocumentSnapshots.PostalCode), Text(DocumentSnapshots.City), Text(DocumentSnapshots.Region), fields.Values.Any(value => value.State == PersonalDataState.Erased));
    }

    private static PersonalDataResolution Value(Guid orderId, Guid reference, IReadOnlyDictionary<Guid, PersonalDataResolution> values) =>
        values.GetValueOrDefault(reference) ?? throw new InvalidOperationException($"Purchase order {orderId} refers to value {reference}, which is not a value of the order.");

    private static BusinessDate? Date(DateOnly? value) => value is { } date ? new BusinessDate(date) : null;

    private static PurchaseOrderLine NewLine(ICommandContext context, ModuleDocument document, ModuleDocumentLine line) => new()
    {
        Id = line.Id,
        PurchaseOrderId = document.Id,
        CompanyId = document.CompanyId,
        CreatedAt = context.Now,
        CreatedBy = context.Principal.UserId.Value,
        UpdatedAt = context.Now,
        UpdatedBy = context.Principal.UserId.Value,
    };
}
