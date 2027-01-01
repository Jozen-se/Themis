using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.MasterData;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Primitives;
using Themis.Modules.Purchasing.Contracts;
using Themis.Modules.Purchasing.Domain;

namespace Themis.Modules.Purchasing.Application;

/// <summary>
/// PURCHASE_ORDER.RELEASE (S5-8, S5-10, S5-13, D-90). Its locks in the decided order (R-LED-08): the order, the company, the supplier role, the item units
/// of its lines. A guard on a locked row reads after its lock (RR-67). The shared lock on the company also holds off a change of an item's type or base unit, and the
/// BLOCK and DEACTIVATE of its company row or of a warehouse, which need the company row for themselves. It does not hold off an ITEM_COMPANY.UPDATE of
/// purchase_allowed or a SITE.UPDATE of the ship-to address; beside a release they give the result of a release that came first. No lock holds an address
/// either: an ADDRESS.UPDATE can change the text or dates after the choice, and only an anonymised address of the supplier is caught, after the write.
/// </summary>
internal sealed class ReleasePurchaseOrderHandler : ICommandHandler<ReleasePurchaseOrder, PurchaseOrderView>
{
    private readonly IModuleDocuments _documents;
    private readonly IOrganisationReader _organisation;
    private readonly IMasterDataReader _masterData;
    private readonly PurchaseOrderRows _rows;

    public ReleasePurchaseOrderHandler(IModuleDocuments documents, IOrganisationReader organisation, IMasterDataReader masterData, PurchaseOrderRows rows)
    {
        _documents = documents;
        _organisation = organisation;
        _masterData = masterData;
        _rows = rows;
    }

    public async Task<Result<PurchaseOrderView>> HandleAsync(ReleasePurchaseOrder command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;
        Result<ModuleDocument> locked = await _documents.LockOwnAsync(context, PurchasingDocumentTypes.PurchaseOrder, command.Id, command.ExpectedVersion, cancellationToken);
        if (locked.IsFailure)
        {
            return Result<PurchaseOrderView>.Failure(locked.Errors);
        }

        ModuleDocument draft = locked.Value;
        if (draft.Status != DocumentStatus.Draft)
        {
            // R-DOC-01: the registry refuses the transition, before a lock or a guard that says nothing about the order's status.
            Result<ModuleDocument> refused = await _documents.TransitionAsync(context, PurchasingDocumentTypes.PurchaseOrder, draft.Id, PurchasingDocumentTypes.ReleaseVerb, draft.Version, extensionChanges: null, cancellationToken);
            return refused.IsFailure
                ? Result<PurchaseOrderView>.Failure(refused.Errors)
                : throw new InvalidOperationException($"Purchase order {draft.Id} is {draft.Status} and was released without its checks.");
        }

        Result<CompanyInfo> lockedCompany = await _documents.LockCompanyAsync(context, draft.CompanyId, cancellationToken);
        if (lockedCompany.IsFailure)
        {
            return Result<PurchaseOrderView>.Failure(lockedCompany.Errors);
        }

        CompanyInfo company = lockedCompany.Value;
        if (company.Status != CompanyStatus.Active)
        {
            return Refused(PostingGuardCodes.CompanyNotActive, $"Company {company.Code} is {company.Status}; an order is released in an Active company only.", "companyId");
        }

        Result<PartyRoleView> lockedRole = await _documents.LockPartyRoleAsync(context, PurchasingDocumentTypes.PurchaseOrder, draft.PartyRoleId!.Value, cancellationToken);
        if (lockedRole.IsFailure)
        {
            return Result<PurchaseOrderView>.Failure(lockedRole.Errors);
        }

        PartyRoleView role = lockedRole.Value;
        if (role.Status != MasterDataStatus.Active)
        {
            return Refused("party_role_not_active", $"Supplier role {role.Id} is {role.Status}; an order is released to an Active one only.", "supplierRoleId");
        }

        Dictionary<Guid, WarehouseInfo> warehouses = [];
        if (draft.WarehouseId is not { } headerId)
        {
            return Refused("header_warehouse_required", "An order is released with a header warehouse, whose site is where the goods go.", "warehouseId");
        }

        WarehouseInfo header = await WarehouseAsync(unitOfWork, warehouses, headerId, cancellationToken);
        if (header.Status != MasterDataStatus.Active)
        {
            return Refused(PostingGuardCodes.WarehouseNotActive, $"Warehouse {header.Code} is {header.Status}; an order is released to an Active one only.", "warehouseId");
        }

        // A Cancelled line is not among the document's lines, and nothing closes a line before the first receipt (milestone 3 step 6).
        if (draft.Lines.Count == 0)
        {
            return Error.Rule(PostingGuardCodes.RuleId, "no_open_lines", "An order is released with at least one open line.");
        }

        if (await LineErrorAsync(context, draft, warehouses, cancellationToken) is { } lineError)
        {
            return lineError;
        }

        PurchaseOrder before = await _rows.RequireAsync(unitOfWork, draft.Id, cancellationToken);
        Result<AddressView> supplier = SupplierAddress(before, await _organisation.GetAddressesAsync(unitOfWork, role.PartyId, cancellationToken), draft.DocumentDate);
        if (supplier.IsFailure)
        {
            return Result<PurchaseOrderView>.Failure(supplier.Errors);
        }

        CurrencyInfo currency = await _masterData.GetCurrencyAsync(unitOfWork, draft.Currency, cancellationToken) ?? throw new InvalidOperationException($"Currency {draft.Currency} of purchase order {draft.Id} does not exist.");
        List<ModuleDocumentLineDerived> lines = [];
        foreach (ModuleDocumentLine line in draft.Lines)
        {
            if (PurchaseOrderAmounts.LineNet(line.Quantity, line.UnitPrice!.Value.Value, line.PriceUnitQty!.Value, line.DiscountPct!.Value.Value, currency.MinorUnits, company.RoundingMode) is not { } net)
            {
                return Error.Validation("value_out_of_range", $"Line {line.LineNumber}: the net amount is too large.", details: PurchaseOrderValidation.Field("unitPrice", line.LineNumber));
            }

            lines.Add(new ModuleDocumentLineDerived(line.Id, net, line.QuantityBase));
        }

        IReadOnlyList<AddressView> own = await _organisation.GetAddressesAsync(unitOfWork, company.PartyId, cancellationToken);
        PurchaseOrder desired = before with { ReleasedAt = Microseconds(context.Now) };
        Result<ModuleDocument> released = await _documents.TransitionAsync(context, PurchasingDocumentTypes.PurchaseOrder, draft.Id, PurchasingDocumentTypes.ReleaseVerb, command.ExpectedVersion,
            new ModuleDocumentDerived(
                PartyAddress: new DocumentAddressSource(role.PartyId, supplier.Value.Id),
                BillTo: Source(company, BillTo(own, draft.DocumentDate)),
                ShipTo: Source(company, own.FirstOrDefault(address => address.Id == header.Site.AddressId && !address.IsAnonymised)),
                Lines: lines,
                AllSnapshots: true),
            PurchaseOrder.Changes(before, desired), cancellationToken);
        if (released.IsFailure)
        {
            return Result<PurchaseOrderView>.Failure(released.Errors);
        }

        // S5-8: no lock holds the address, so it may have been erased after it was chosen. The kernel stores no line of an erased one; the refusal undoes the release.
        if (!released.Value.PartyAddress!.Values.ContainsKey(DocumentSnapshots.Line1))
        {
            return AddressNotValid(supplier.Value.Id, draft.DocumentDate);
        }

        await _rows.SaveReleaseAsync(context, released.Value, before, desired, role.OverDeliveryTolerancePct, cancellationToken);
        return await _rows.ViewAsync(unitOfWork, released.Value, cancellationToken);
    }

    /// <summary>S5-13: the first line that cannot be bought as it stands, in line order. The units are locked before a factor is compared (R-UOM-01).</summary>
    private async Task<Error?> LineErrorAsync(ICommandContext context, ModuleDocument draft, Dictionary<Guid, WarehouseInfo> warehouses, CancellationToken cancellationToken)
    {
        IUnitOfWork unitOfWork = context.UnitOfWork;
        Dictionary<Guid, ItemView> items = [];
        foreach (Guid itemId in draft.Lines.Select(line => line.ItemId).Distinct())
        {
            items[itemId] = await _masterData.GetItemInCompanyAsync(unitOfWork, draft.CompanyId, itemId, cancellationToken) ?? throw new InvalidOperationException($"Item {itemId} of purchase order {draft.Id} is not an item of its company.");
        }

        // The item and the code of a unit never change and no unit is removed, so a plain read finds which rows to lock.
        HashSet<Guid> unitIds = [];
        foreach ((Guid itemId, UnitCode code) in draft.Lines.Where(line => line.UnitCode != items[line.ItemId].BaseUnit).Select(line => (line.ItemId, line.UnitCode)).Distinct())
        {
            if (await _masterData.GetItemUnitAsync(unitOfWork, itemId, code, cancellationToken) is { } found)
            {
                unitIds.Add(found.Id);
            }
        }

        IReadOnlyList<ItemUnitView> units = unitIds.Count == 0 ? [] : await _documents.LockItemUnitsAsync(context, unitIds, cancellationToken);
        foreach (ModuleDocumentLine line in draft.Lines)
        {
            ItemView item = items[line.ItemId];
            Error Refuse(string code, string message, string field) => Error.Rule(PostingGuardCodes.RuleId, code, $"Line {line.LineNumber}: {message}", PurchaseOrderValidation.Field(field, line.LineNumber));
            if (item.ItemType != ItemType.Stocked)
            {
                return Refuse(PostingGuardCodes.ItemNotStocked, $"item {item.ItemNumber} is not a Stocked item.", "itemId");
            }

            if (item.Company.Status != MasterDataStatus.Active)
            {
                return Refuse(PostingGuardCodes.ItemNotActive, $"item {item.ItemNumber} is {item.Company.Status} in the company.", "itemId");
            }

            if (!item.Company.PurchaseAllowed)
            {
                return Refuse("item_purchase_not_allowed", $"item {item.ItemNumber} may not be purchased in the company.", "itemId");
            }

            bool isBase = line.UnitCode == item.BaseUnit;
            ItemUnitView? unit = isBase ? null : units.FirstOrDefault(candidate => candidate.ItemId == line.ItemId && candidate.UnitCode == line.UnitCode && candidate.Purposes.Contains(ItemUnitPurpose.Purchase));
            if (!isBase && unit is null)
            {
                return Refuse("line_unit_not_allowed", $"unit {line.UnitCode} is neither the base unit {item.BaseUnit} of item {item.ItemNumber} nor one of its units for Purchase.", "unitCode");
            }

            if (line.UnitPrice is null)
            {
                return Refuse("unit_price_required", "an order is released with a price on every line; zero is a price.", "unitPrice");
            }

            WarehouseInfo warehouse = await WarehouseAsync(unitOfWork, warehouses, line.WarehouseId, cancellationToken);
            if (warehouse.Status != MasterDataStatus.Active)
            {
                return Refuse(PostingGuardCodes.WarehouseNotActive, $"warehouse {warehouse.Code} is {warehouse.Status}.", "warehouseId");
            }

            if (!PurchaseOrderAmounts.IsBaseQuantity(line.QuantityBase, line.Quantity, unit?.FactorToBase.Value ?? 1m))
            {
                return Refuse("line_base_quantity_stale", $"the base quantity {line.QuantityBase} is not {line.Quantity} {line.UnitCode} at its present factor; update the order to calculate it again.", "quantity");
            }
        }

        return null;
    }

    private async Task<WarehouseInfo> WarehouseAsync(IUnitOfWork unitOfWork, Dictionary<Guid, WarehouseInfo> read, Guid id, CancellationToken cancellationToken)
    {
        if (!read.TryGetValue(id, out WarehouseInfo? warehouse))
        {
            warehouse = await _organisation.GetWarehouseAsync(unitOfWork, id, cancellationToken) ?? throw new InvalidOperationException($"Warehouse {id} of a purchase order does not exist.");
            read[id] = warehouse;
        }

        return warehouse;
    }

    /// <summary>S5-8: the address the order names, whatever its purpose, or the supplier's Legal one; either is valid on the document date and not erased.</summary>
    private static Result<AddressView> SupplierAddress(PurchaseOrder order, IReadOnlyList<AddressView> addresses, BusinessDate date)
    {
        IEnumerable<AddressView> valid = addresses.Where(address => IsValid(address, date));
        if (order.SupplierAddressId is { } named)
        {
            return valid.FirstOrDefault(address => address.Id == named) is { } address ? address : AddressNotValid(named, date);
        }

        return valid.FirstOrDefault(address => address.Purposes.Contains(AddressPurpose.Legal)) is { } legal
            ? legal
            : Refused("supplier_address_missing", $"The supplier has no Legal address on {date}, and the order names no other.", "supplierAddressId");
    }

    /// <summary>S5-8: the company's BillTo address of the date with the latest first day, then the lowest id; else its Legal one; else none.</summary>
    private static AddressView? BillTo(IReadOnlyList<AddressView> addresses, BusinessDate date)
    {
        IReadOnlyList<AddressView> valid = [.. addresses.Where(address => IsValid(address, date)).OrderByDescending(address => address.ValidFrom).ThenBy(address => address.Id)];
        return valid.FirstOrDefault(address => address.Purposes.Contains(AddressPurpose.BillTo)) ?? valid.FirstOrDefault(address => address.Purposes.Contains(AddressPurpose.Legal));
    }

    private static bool IsValid(AddressView address, BusinessDate date) => !address.IsAnonymised && address.ValidFrom <= date && (address.ValidTo is not { } end || date < end);

    private static DocumentAddressSource? Source(CompanyInfo company, AddressView? address) => address is null ? null : new DocumentAddressSource(company.PartyId, address.Id);

    private static Error AddressNotValid(Guid addressId, BusinessDate date) => Refused("supplier_address_not_valid", $"Address {addressId} is not valid on {date}, or it was anonymised.", "supplierAddressId");

    private static Error Refused(string code, string message, string field) => Error.Rule(PostingGuardCodes.RuleId, code, message, PurchaseOrderValidation.Field(field));

    /// <summary>The time at the precision of its column, so that the answer of the command and a later read show the same one.</summary>
    private static DateTimeOffset Microseconds(DateTimeOffset value) => value.AddTicks(-(value.Ticks % TimeSpan.TicksPerMicrosecond));
}

/// <summary>PURCHASE_ORDER.REOPEN (S5-6, D-90): the declared transition and nothing else; what the release stored stays until the next one. It asks for no Active company or supplier, as UPDATE does not.</summary>
internal sealed class ReopenPurchaseOrderHandler : ICommandHandler<ReopenPurchaseOrder, PurchaseOrderView>
{
    private readonly IModuleDocuments _documents;
    private readonly PurchaseOrderRows _rows;

    public ReopenPurchaseOrderHandler(IModuleDocuments documents, PurchaseOrderRows rows)
    {
        _documents = documents;
        _rows = rows;
    }

    public async Task<Result<PurchaseOrderView>> HandleAsync(ReopenPurchaseOrder command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        Result<ModuleDocument> reopened = await _documents.TransitionAsync(context, PurchasingDocumentTypes.PurchaseOrder, command.Id, PurchasingDocumentTypes.ReopenVerb, command.ExpectedVersion, extensionChanges: null, cancellationToken);
        return reopened.IsFailure
            ? Result<PurchaseOrderView>.Failure(reopened.Errors)
            : await _rows.ViewAsync(context.UnitOfWork, reopened.Value, cancellationToken);
    }
}
