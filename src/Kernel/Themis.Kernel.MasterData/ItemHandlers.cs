using System.Globalization;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.MasterData;
using Themis.Kernel.Contracts.Messaging;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.MasterData;

/// <summary>
/// ITEM.CREATE (step 5 brief): the installation-wide Item and its ItemCompany row in one command (D-43). The item
/// number is stored uppercase and a duplicate is rejected with R-MD-05 (422), and a sales multiple or minimum order
/// quantity finer than the base unit allows with R-INV-02 (422, code quantity_precision). An unknown base unit, item
/// posting group or warehouse, or a warehouse of another company, is a 400 with a field-specific code and no ruleId.
/// All of them are found inside the transaction and therefore stored as the key's result (Build Brief, Errors). Since
/// milestone 2 step 5 it takes the company row FOR SHARE (class 1b) and runs the D-71 completeness check with the new Active
/// ItemCompany row applied, rejecting a gap with R-PP-05 (422, posting_profile_incomplete, every gap named). One
/// audit event and one outbox event per created row, the type in the event name being the row's type (D-44, R-AUD-01).
/// </summary>
internal sealed class CreateItemHandler : ICommandHandler<CreateItem, ItemView>
{
    public const string ItemNumberDuplicateCode = "item_number_duplicate";
    public const string ItemNumberIndex = "ux_item_item_number";
    public const string DefaultWarehouseNotActiveCode = "warehouse_not_active";

    private readonly IItemCreateSeam _seam;
    private readonly IPostingProfileCompleteness _completeness;

    public CreateItemHandler(IItemCreateSeam seam, IPostingProfileCompleteness completeness)
    {
        _seam = seam;
        _completeness = completeness;
    }

    public const string ItemType = "ITEM";
    public const string ItemCompanyType = "ITEM_COMPANY";
    public const string ItemEntity = "Item";
    public const string ItemCompanyEntity = "ItemCompany";

    public async Task<Result<ItemView>> HandleAsync(CreateItem command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;

        // R-MD-05: the item number is unique per installation; Code is already uppercase, so the comparison is too. Two
        // commands racing past this check meet the unique index ux_item_item_number, which the pipeline maps to the
        // same rejection (RR-45, UniqueConstraintRule in KernelMasterDataServices).
        if (await ItemStore.ItemNumberExistsAsync(unitOfWork, command.ItemNumber, cancellationToken))
        {
            return Error.Rule("R-MD-05", ItemNumberDuplicateCode, $"Item number {command.ItemNumber} already exists.");
        }

        await _seam.AfterDuplicateCheckAsync(command.ItemNumber, cancellationToken);

        int? unitDecimals = await ItemStore.UnitDecimalsAsync(unitOfWork, command.BaseUnit, cancellationToken);
        if (unitDecimals is null)
        {
            return Error.Validation("base_unit_unknown", $"Unit {command.BaseUnit} is not a unit of measure.");
        }

        // R-INV-02: quantities in the base unit carry at most the unit's decimals (UnitOfMeasure.decimals); a finer value is a
        // rule violation (422) with the quantity precision code, the field named in the details (Build Brief, Errors).
        if (QuantityPrecisionError(command.SalesMultiple, "salesMultiple", "Sales multiple", command.BaseUnit, unitDecimals.Value) is { } multipleError)
        {
            return multipleError;
        }

        if (QuantityPrecisionError(command.MinOrderQty, "minOrderQty", "Minimum order quantity", command.BaseUnit, unitDecimals.Value) is { } minimumError)
        {
            return minimumError;
        }

        if (ItemCompanyChecks.QuantityPrecision(command.ReorderPoint, command.ReorderQuantity, command.SafetyStock, command.BaseUnit, unitDecimals.Value) is { } quantityError)
        {
            return quantityError;
        }

        if (!await ItemStore.ItemPostingGroupExistsAsync(unitOfWork, command.ItemPostingGroup, cancellationToken))
        {
            return Error.Validation("item_posting_group_unknown", $"Item posting group {command.ItemPostingGroup} does not exist.");
        }

        if (command.DefaultWarehouseId is { } warehouseId)
        {
            if (await ItemStore.WarehouseAsync(unitOfWork, warehouseId, cancellationToken) is not { } warehouse)
            {
                return Error.Validation("default_warehouse_unknown", $"Warehouse {warehouseId} does not exist.");
            }

            if (warehouse.CompanyId != command.CompanyId)
            {
                return Error.Validation("default_warehouse_other_company", $"Warehouse {warehouseId} belongs to another company.");
            }

            // R-DOC-01 (milestone 2 step 7, P7-4): the default warehouse is advisory; it must be Active when written, as a plain check
            // without a lock, and WAREHOUSE.BLOCK and DEACTIVATE never clear it later.
            if (warehouse.Status != MasterDataStatus.Active)
            {
                return Error.Rule("R-DOC-01", DefaultWarehouseNotActiveCode, $"Warehouse {warehouseId} is {warehouse.Status}; only an Active warehouse can be an item's default.", new Dictionary<string, string>(StringComparer.Ordinal) { ["field"] = "defaultWarehouseId" });
            }
        }

        if (command.PreferredSupplierRoleId is { } supplierId && await ItemCompanyChecks.PreferredSupplierAsync(unitOfWork, supplierId, command.CompanyId, cancellationToken) is { } supplierError)
        {
            return supplierError;
        }

        // Lock class 1b (R-LED-08, D-71, P5-19): the company row FOR SHARE, held until commit, before the completeness check reads the
        // profile, so no rule change (FOR UPDATE) can cross this activation; the check's reads run in statements that start after it.
        if (!await ItemStore.LockCompanyForShareAsync(unitOfWork, command.CompanyId, cancellationToken))
        {
            return Error.Validation("company_unknown", $"Company {command.CompanyId} does not exist.");
        }

        // R-PP-05 (D-71, P5-6, P5-17): the new Active ItemCompany row activates the group in the company; the profile must stay complete
        // for every role the item's type makes count, on every date of the horizon. A gap stops the item, never a later posting (D-32).
        IReadOnlyList<PostingProfileGap> gaps = await _completeness.FindGapsAsync(unitOfWork, command.CompanyId, new PendingItemActivation(command.ItemPostingGroup, command.ItemType!.Value), cancellationToken);
        if (gaps.Count > 0)
        {
            return PostingProfileIncomplete.For(gaps, $"Item {command.ItemNumber} in item posting group {command.ItemPostingGroup}");
        }

        await _seam.AfterProfileCheckAsync(command.ItemNumber, cancellationToken);

        ItemCompanyView companyRow = new(
            EntityId.New(),
            command.CompanyId,
            MasterDataStatus.Active,
            command.ItemPostingGroup,
            command.TaxClass!.Value,
            command.CostingMethod!.Value,
            command.SalesAllowed!.Value,
            command.PurchaseAllowed!.Value,
            command.DefaultWarehouseId,
            DefaultPurchaseUnit: null,
            ItemCompanyChecks.AtUnit(command.ReorderPoint, unitDecimals.Value),
            ItemCompanyChecks.AtUnit(command.ReorderQuantity, unitDecimals.Value),
            ItemCompanyChecks.AtUnit(command.SafetyStock, unitDecimals.Value),
            command.LeadTimeDays,
            command.PreferredSupplierRoleId,
            Version: 1);
        // Quantities in the base unit are shown at the unit's decimals and the net weight without trailing zeros, on
        // create and on read alike (D-37, R-INV-02); the owner chose this over the storage scale of numeric(20,6).
        ItemView item = new(
            EntityId.New(),
            command.ItemNumber,
            command.Description.Trim(),
            command.ItemType!.Value,
            command.BaseUnit,
            command.LotTracking!.Value,
            command.NetWeightKg is { } weight ? DecimalRounding.Trim(weight) : null,
            command.SalesMultiple is { } salesMultiple ? DecimalRounding.AtScale(salesMultiple, unitDecimals.Value) : null,
            command.MinOrderQty is { } minOrderQty ? DecimalRounding.AtScale(minOrderQty, unitDecimals.Value) : null,
            Version: 1,
            companyRow);

        await ItemStore.InsertItemAsync(unitOfWork, item, context.Now, context.Principal.UserId, cancellationToken);
        await ItemStore.InsertItemCompanyAsync(unitOfWork, item.Id, companyRow, context.Now, context.Principal.UserId, cancellationToken);

        // R-AUD-01 and D-44: one audit event and one outbox event per created row; the type in the name is the row's.
        // D-50: the item is an installation-scope aggregate (no company in its envelope); the company row carries its company.
        context.Audit.Record(ItemEntity, item.Id, ItemAudit.ItemChanges(item));
        context.Audit.Record(ItemCompanyEntity, companyRow.Id, ItemAudit.ItemCompanyChanges(item.Id, companyRow));
        context.Outbox.Publish(EventNames.Generated(ItemType, "CREATE"), EventNames.DefaultSchemaVersion, ItemType, item.Id, companyId: null, item);
        context.Outbox.Publish(EventNames.Generated(ItemCompanyType, "CREATE"), EventNames.DefaultSchemaVersion, ItemCompanyType, companyRow.Id, companyRow.CompanyId, new ItemCompanyCreated(item.Id, companyRow));
        return item;
    }

    /// <summary>The storage scale of a quantity column, numeric(20,6) (Specification, Data types); the validator refuses anything finer.</summary>
    public const int QuantityScale = 6;

    /// <summary>
    /// The R-INV-02 rejection of a quantity finer than the base unit allows, or null when it fits: the same rule, code and
    /// check as <see cref="Quantity.Create"/>, with the field named in the message and the details (Build Brief, Errors).
    /// </summary>
    internal static Error? QuantityPrecisionError(decimal? value, string field, string label, UnitCode unit, int unitDecimals) =>
        value is { } quantity && !Quantity.FitsUnit(quantity, unitDecimals)
            ? Error.Rule("R-INV-02", Quantity.PrecisionCode, $"{label} {quantity} has more decimals than unit {unit} allows ({unitDecimals}).", new Dictionary<string, string> { ["field"] = field })
            : null;

    /// <summary>The ITEM_COMPANY_CREATED payload: the id and fields of the row, with the item it belongs to.</summary>
    internal sealed record ItemCompanyCreated(Guid ItemId, ItemCompanyView Row);
}

/// <summary>Validation before the transaction opens: shape and ranges, never a database lookup (Build Brief, Errors).</summary>
internal sealed class CreateItemValidator : ICommandValidator<CreateItem>
{
    public const int DescriptionMaxLength = 200;

    public IEnumerable<Error> Validate(CreateItem command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.CompanyId == Guid.Empty)
        {
            yield return Error.Validation("company_required", "An item is created in a company.", details: new Dictionary<string, string>(StringComparer.Ordinal) { ["field"] = "companyId" });
        }

        if (command.ItemNumber.Value is null)
        {
            yield return Error.Validation("item_number_required", "An item has a number.", details: new Dictionary<string, string>(StringComparer.Ordinal) { ["field"] = "itemNumber" });
        }

        foreach (Error error in Attributes(command.Description, command.BaseUnit, command.NetWeightKg, command.SalesMultiple, command.MinOrderQty))
        {
            yield return error;
        }

        // R-API-03 (milestone 2 step 7b, owner approval 2026-12-19): an omitted item type or tax class, or an undefined value of an enum
        // sent as an integer, is invalid input (400), never a default and never the check constraint's 500.
        if (command.ItemType is not { } itemType || !Enum.IsDefined(itemType))
        {
            yield return Error.Validation("item_type_required", "An item type (Stocked, NonStocked or Service) is required.", details: new Dictionary<string, string>(StringComparer.Ordinal) { ["field"] = "itemType" });
        }

        if (command.LotTracking is not { } lotTracking || !Enum.IsDefined(lotTracking))
        {
            yield return Error.Validation("lot_tracking_required", "Lot tracking (None or Required) is required.", details: new Dictionary<string, string>(StringComparer.Ordinal) { ["field"] = "lotTracking" });
        }

        // The members of the item's row in the company, the same as ITEM_COMPANY.CREATE's (R-API-05).
        foreach (Error error in ItemCompanyChecks.Required(command.ItemPostingGroup, command.TaxClass, command.CostingMethod, checkCostingMethod: true, command.SalesAllowed, command.PurchaseAllowed)
            .Concat(ItemCompanyChecks.Replenishment(command.ReorderPoint, command.ReorderQuantity, command.SafetyStock, command.LeadTimeDays)))
        {
            yield return error;
        }

        // P32-13 (D-86): a new item has no ItemUnit yet, so only an empty default purchase unit, the base unit, can be right.
        if (command.DefaultPurchaseUnit is { } purchaseUnit)
        {
            yield return ItemCompanyChecks.DefaultPurchaseUnitInvalid($"A new item has no item units, so {purchaseUnit} cannot be its default purchase unit; leave it empty for the base unit.");
        }
    }

    /// <summary>The shape checks of the item's own attributes, shared by ITEM.CREATE and, since milestone 2 step 7b, ITEM.UPDATE.</summary>
    public static IEnumerable<Error> Attributes(string? description, UnitCode baseUnit, decimal? netWeightKg, decimal? salesMultiple, decimal? minOrderQty)
    {
        if (string.IsNullOrWhiteSpace(description))
        {
            yield return Error.Validation("description_required", "A description is required.", details: new Dictionary<string, string>(StringComparer.Ordinal) { ["field"] = "description" });
        }
        else if (description.Trim().Length > DescriptionMaxLength)
        {
            yield return Error.Validation("description_too_long", $"A description holds at most {DescriptionMaxLength} characters.");
        }

        if (baseUnit.Value is null)
        {
            yield return Error.Validation("base_unit_required", "An item has a base unit.", details: new Dictionary<string, string>(StringComparer.Ordinal) { ["field"] = "baseUnit" });
        }

        if (netWeightKg is < 0)
        {
            yield return Error.Validation("net_weight_kg_negative", "Net weight is zero or above.");
        }
        else if (netWeightKg is { } weight && DecimalRounding.Scale(weight) > CreateItemHandler.QuantityScale && DecimalRounding.Round(weight, CreateItemHandler.QuantityScale) != weight)
        {
            // A quantity column holds six decimals (Specification, Data types); PostgreSQL would round silently.
            yield return Error.Validation("net_weight_kg_precision", $"Net weight holds at most {CreateItemHandler.QuantityScale} decimals.");
        }

        if (salesMultiple is <= 0)
        {
            yield return Error.Validation("sales_multiple_not_positive", "Sales multiple is above zero.");
        }

        if (minOrderQty is <= 0)
        {
            yield return Error.Validation("min_order_qty_not_positive", "Minimum order quantity is above zero.");
        }

        // RR-46: every quantity fits numeric(20,6), the column that stores it (Specification, Data types).
        foreach ((string field, decimal? value) in new (string, decimal?)[] { ("netWeightKg", netWeightKg), ("salesMultiple", salesMultiple), ("minOrderQty", minOrderQty) })
        {
            if (value is { } quantity && !DecimalBounds.FitsNumeric(quantity, QuantityPrecision, CreateItemHandler.QuantityScale))
            {
                yield return Error.Validation(ValueOutOfRangeCode, $"{field} holds at most {QuantityPrecision - CreateItemHandler.QuantityScale} digits before the decimal point.", details: new Dictionary<string, string>(StringComparer.Ordinal) { ["field"] = field });
            }
        }
    }

    /// <summary>The precision of a quantity column, numeric(20,6) (Specification, Data types).</summary>
    public const int QuantityPrecision = 20;
    public const string ValueOutOfRangeCode = "value_out_of_range";
}

/// <summary>GET item by id in a company (ITEM.READ): the row's absence in that company is a 404 (step 5 brief).</summary>
internal sealed class GetItemHandler : IQueryHandler<GetItem, ItemView>
{
    public async Task<Result<ItemView>> HandleAsync(GetItem query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        ItemView? item = await ItemStore.FindInCompanyAsync(context.UnitOfWork, query.CompanyId, query.Id, null, cancellationToken);
        return item is null ? Error.NotFound("item_not_found", $"Item {query.Id} has no row in company {query.CompanyId}.") : item;
    }
}

/// <summary>GET item by item number in a company (ITEM.READ).</summary>
internal sealed class GetItemByNumberHandler : IQueryHandler<GetItemByNumber, ItemView>
{
    public async Task<Result<ItemView>> HandleAsync(GetItemByNumber query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        ItemView? item = await ItemStore.FindInCompanyAsync(context.UnitOfWork, query.CompanyId, null, query.ItemNumber, cancellationToken);
        return item is null ? Error.NotFound("item_not_found", $"Item {query.ItemNumber} has no row in company {query.CompanyId}.") : item;
    }
}

/// <summary>The changed fields of the audit events (R-AUD-01): every field from nothing to its created value.</summary>
internal static class ItemAudit
{
    public static IReadOnlyDictionary<string, FieldChange> ItemChanges(ItemView item) => new Dictionary<string, FieldChange>(StringComparer.Ordinal)
    {
        ["itemNumber"] = new(null, item.ItemNumber.Value),
        ["description"] = new(null, item.Description),
        ["itemType"] = new(null, item.ItemType.ToString()),
        ["baseUnit"] = new(null, item.BaseUnit.Value),
        ["lotTracking"] = new(null, item.LotTracking.ToString()),
        ["netWeightKg"] = new(null, Text(item.NetWeightKg)),
        ["salesMultiple"] = new(null, Text(item.SalesMultiple)),
        ["minOrderQty"] = new(null, Text(item.MinOrderQty)),
    };

    public static IReadOnlyDictionary<string, FieldChange> ItemCompanyChanges(Guid itemId, ItemCompanyView row) => new Dictionary<string, FieldChange>(StringComparer.Ordinal)
    {
        ["itemId"] = new(null, itemId.ToString()),
        ["companyId"] = new(null, row.CompanyId.ToString()),
        ["status"] = new(null, row.Status.ToString()),
        ["itemPostingGroup"] = new(null, row.ItemPostingGroup.Value),
        ["taxClass"] = new(null, row.TaxClass.ToString()),
        ["costingMethod"] = new(null, row.CostingMethod.ToString()),
        ["salesAllowed"] = new(null, row.SalesAllowed ? "True" : "False"),
        ["purchaseAllowed"] = new(null, row.PurchaseAllowed ? "True" : "False"),
        ["defaultWarehouseId"] = new(null, row.DefaultWarehouseId?.ToString()),
        ["defaultPurchaseUnit"] = new(null, row.DefaultPurchaseUnit?.Value),
        ["reorderPoint"] = new(null, Text(row.ReorderPoint)),
        ["reorderQuantity"] = new(null, Text(row.ReorderQuantity)),
        ["safetyStock"] = new(null, Text(row.SafetyStock)),
        ["leadTimeDays"] = new(null, row.LeadTimeDays?.ToString(CultureInfo.InvariantCulture)),
        ["preferredSupplierRoleId"] = new(null, row.PreferredSupplierRoleId?.ToString()),
    };

    /// <summary>The changed fields of an ItemCompany lifecycle command (milestone 2 step 7a): the status and the version.</summary>
    public static IReadOnlyDictionary<string, FieldChange> ItemCompanyLifecycleChanges(ItemCompanyRow before, ItemCompanyRow after) => new Dictionary<string, FieldChange>(StringComparer.Ordinal)
    {
        ["status"] = new(before.Status.ToString(), after.Status.ToString()),
        ["version"] = new(before.Version.ToString(CultureInfo.InvariantCulture), after.Version.ToString(CultureInfo.InvariantCulture)),
    };

    /// <summary>The changed fields of ITEM.UPDATE (milestone 2 step 7b): each attribute that changed, from its old to its new value, and the version.</summary>
    public static IReadOnlyDictionary<string, FieldChange> ItemUpdateChanges(ItemRecord before, ItemRecord after)
    {
        Dictionary<string, FieldChange> changes = new(StringComparer.Ordinal);
        Add("description", before.Description, after.Description);
        Add("itemType", before.ItemType.ToString(), after.ItemType.ToString());
        Add("baseUnit", before.BaseUnit.Value, after.BaseUnit.Value);
        Add("lotTracking", before.LotTracking.ToString(), after.LotTracking.ToString());
        Add("netWeightKg", Text(before.NetWeightKg), Text(after.NetWeightKg));
        Add("salesMultiple", Text(before.SalesMultiple), Text(after.SalesMultiple));
        Add("minOrderQty", Text(before.MinOrderQty), Text(after.MinOrderQty));
        changes["version"] = new(before.Version.ToString(CultureInfo.InvariantCulture), after.Version.ToString(CultureInfo.InvariantCulture));
        return changes;

        void Add(string name, string? from, string? to)
        {
            if (!string.Equals(from, to, StringComparison.Ordinal))
            {
                changes[name] = new(from, to);
            }
        }
    }

    /// <summary>The changed fields of ITEM_COMPANY.UPDATE (milestone 2 step 7b): each column that changed, and the version.</summary>
    public static IReadOnlyDictionary<string, FieldChange> ItemCompanyUpdateChanges(ItemCompanyRow before, ItemCompanyRow after)
    {
        Dictionary<string, FieldChange> changes = new(StringComparer.Ordinal);
        Add("itemPostingGroup", before.ItemPostingGroup.Value, after.ItemPostingGroup.Value);
        Add("taxClass", before.TaxClass.ToString(), after.TaxClass.ToString());
        Add("salesAllowed", before.SalesAllowed ? "True" : "False", after.SalesAllowed ? "True" : "False");
        Add("purchaseAllowed", before.PurchaseAllowed ? "True" : "False", after.PurchaseAllowed ? "True" : "False");
        Add("defaultWarehouseId", before.DefaultWarehouseId?.ToString(), after.DefaultWarehouseId?.ToString());
        Add("defaultPurchaseUnit", before.DefaultPurchaseUnit?.Value, after.DefaultPurchaseUnit?.Value);
        Add("reorderPoint", Text(before.ReorderPoint), Text(after.ReorderPoint));
        Add("reorderQuantity", Text(before.ReorderQuantity), Text(after.ReorderQuantity));
        Add("safetyStock", Text(before.SafetyStock), Text(after.SafetyStock));
        Add("leadTimeDays", before.LeadTimeDays?.ToString(CultureInfo.InvariantCulture), after.LeadTimeDays?.ToString(CultureInfo.InvariantCulture));
        Add("preferredSupplierRoleId", before.PreferredSupplierRoleId?.ToString(), after.PreferredSupplierRoleId?.ToString());
        changes["version"] = new(before.Version.ToString(CultureInfo.InvariantCulture), after.Version.ToString(CultureInfo.InvariantCulture));
        return changes;

        void Add(string name, string? from, string? to)
        {
            if (!string.Equals(from, to, StringComparison.Ordinal))
            {
                changes[name] = new(from, to);
            }
        }
    }

    private static string? Text(decimal? value) => value?.ToString(CultureInfo.InvariantCulture);
}
