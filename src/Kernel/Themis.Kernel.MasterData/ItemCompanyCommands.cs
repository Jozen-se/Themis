using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.MasterData;
using Themis.Kernel.Contracts.Messaging;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.MasterData;

/// <summary>The shared checks of ITEM_COMPANY.CREATE and UPDATE (milestone 2 step 7b; P7-4): the group, the advisory default warehouse and the default units.</summary>
internal static class ItemCompanyChecks
{
    public const string DefaultUnitNotSupported = "default_unit_not_supported";
    public const string Duplicate = "item_company_duplicate";
    public const string ItemCompanyIndex = "ak_item_company_item_company";

    public static Dictionary<string, string> Field(string name) => new(StringComparer.Ordinal) { ["field"] = name };

    /// <summary>P7-4: default units must be ItemUnits of the item, which do not exist until Phase 1, so any default unit is invalid input (400).</summary>
    public static IEnumerable<Error> DefaultUnits(UnitCode? salesUnit, UnitCode? purchaseUnit)
    {
        foreach ((string field, UnitCode? unit) in new (string, UnitCode?)[] { ("defaultSalesUnit", salesUnit), ("defaultPurchaseUnit", purchaseUnit) })
        {
            if (unit is not null)
            {
                yield return Error.Validation(DefaultUnitNotSupported, "Default units are not accepted until ItemUnit exists (Phase 1).", details: Field(field));
            }
        }
    }

    /// <summary>R-API-03: a required member that is omitted, or an enum value that is not defined, is invalid input (400), never a default.</summary>
    public static IEnumerable<Error> Required(Code itemPostingGroup, TaxClass? taxClass, CostingMethod? costingMethod, bool checkCostingMethod, bool? salesAllowed, bool? purchaseAllowed)
    {
        if (itemPostingGroup.Value is null)
        {
            yield return Error.Validation("item_posting_group_required", "An item posting group is required.", details: Field("itemPostingGroup"));
        }

        if (taxClass is not { } tax || !Enum.IsDefined(tax))
        {
            yield return Error.Validation("tax_class_required", "A tax class (Standard, Reduced, Zero or Exempt) is required.", details: Field("taxClass"));
        }

        if (checkCostingMethod && (costingMethod is not { } costing || !Enum.IsDefined(costing)))
        {
            yield return Error.Validation("costing_method_required", "A costing method (MovingAverage) is required.", details: Field("costingMethod"));
        }

        if (salesAllowed is null)
        {
            yield return Error.Validation("sales_allowed_required", "The command names whether the item may be sold.", details: Field("salesAllowed"));
        }

        if (purchaseAllowed is null)
        {
            yield return Error.Validation("purchase_allowed_required", "The command names whether the item may be purchased.", details: Field("purchaseAllowed"));
        }
    }

    /// <summary>The item posting group must exist (400, item_posting_group_unknown).</summary>
    public static async Task<Error?> GroupAsync(IUnitOfWork unitOfWork, Code group, CancellationToken cancellationToken) =>
        await ItemStore.ItemPostingGroupExistsAsync(unitOfWork, group, cancellationToken)
            ? null
            : Error.Validation("item_posting_group_unknown", $"Item posting group {group} does not exist.", details: Field("itemPostingGroup"));

    /// <summary>
    /// R-DOC-01 (P7-4): the default warehouse is advisory. It must exist and belong to the company (400) and be Active when written
    /// (422, warehouse_not_active), as a plain check without a lock; WAREHOUSE.BLOCK and DEACTIVATE never clear it later.
    /// </summary>
    public static async Task<Error?> DefaultWarehouseAsync(IUnitOfWork unitOfWork, Guid warehouseId, Guid companyId, CancellationToken cancellationToken)
    {
        if (await ItemStore.WarehouseAsync(unitOfWork, warehouseId, cancellationToken) is not { } warehouse)
        {
            return Error.Validation("default_warehouse_unknown", $"Warehouse {warehouseId} does not exist.", details: Field("defaultWarehouseId"));
        }

        if (warehouse.CompanyId != companyId)
        {
            return Error.Validation("default_warehouse_other_company", $"Warehouse {warehouseId} belongs to another company.", details: Field("defaultWarehouseId"));
        }

        return warehouse.Status == MasterDataStatus.Active
            ? null
            : Error.Rule(ItemCompanyLifecycle.RuleGuard, CreateItemHandler.DefaultWarehouseNotActiveCode, $"Warehouse {warehouseId} is {warehouse.Status}; only an Active warehouse can be an item's default.", Field("defaultWarehouseId"));
    }
}

/// <summary>
/// ITEM_COMPANY.CREATE (milestone 2 step 7b; P7-2, P7-3, P7-4, D-72): adds an existing item to another company as an Active row
/// (D-43). The order of the command:
/// <list type="number">
/// <item>plain checks: the group, the company and the advisory default warehouse (P7-4);</item>
/// <item>lock class 1: the item row FOR SHARE before the insert and the company lock (D-72), so it and an ITEM.UPDATE's
/// versioned update of the item wait for each other and both take the item before the company;</item>
/// <item>R-MD-05 (one row per item and company; the unique key catches a race, RR-45), then the insert;</item>
/// <item>lock class 1b: the company row FOR SHARE, then the D-71 check on the item type and group read in a statement after it
/// (R-PP-05, RR-145);</item>
/// <item>the seam, then one audit event and ITEM_COMPANY_CREATED (D-44).</item>
/// </list>
/// </summary>
internal sealed class CreateItemCompanyHandler : ICommandHandler<CreateItemCompany, ItemCompanyRow>
{
    private readonly IItemCompanyLifecycleSeam _seam;
    private readonly IPostingProfileCompleteness _completeness;

    public CreateItemCompanyHandler(IItemCompanyLifecycleSeam seam, IPostingProfileCompleteness completeness)
    {
        _seam = seam;
        _completeness = completeness;
    }

    public async Task<Result<ItemCompanyRow>> HandleAsync(CreateItemCompany command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;

        if (await ItemCompanyChecks.GroupAsync(unitOfWork, command.ItemPostingGroup, cancellationToken) is { } groupError)
        {
            return groupError;
        }

        // A company is never deleted (R-MD-03), so a plain existence check before the insert is safe; the lock comes after the insert (D-72).
        if (!await ItemStore.CompanyExistsAsync(unitOfWork, command.CompanyId, cancellationToken))
        {
            return Error.Validation("company_unknown", $"Company {command.CompanyId} does not exist.", details: ItemCompanyChecks.Field("companyId"));
        }

        if (command.DefaultWarehouseId is { } warehouseId && await ItemCompanyChecks.DefaultWarehouseAsync(unitOfWork, warehouseId, command.CompanyId, cancellationToken) is { } warehouseError)
        {
            return warehouseError;
        }

        // Lock class 1 (D-72, P7-3): the item row FOR SHARE, before the insert and the company row lock.
        if (!await ItemStore.LockItemForShareAsync(unitOfWork, command.ItemId, cancellationToken))
        {
            return Error.Validation("item_unknown", $"Item {command.ItemId} does not exist.", details: ItemCompanyChecks.Field("itemId"));
        }

        // R-MD-05: one row per item and company, whatever its status; two creates racing past this check meet the unique key
        // ak_item_company_item_company, which the pipeline maps to the same rejection (RR-45, UniqueConstraintRule in KernelMasterDataServices).
        if (await ItemStore.ItemCompanyExistsAsync(unitOfWork, command.ItemId, command.CompanyId, cancellationToken))
        {
            return Error.Rule("R-MD-05", ItemCompanyChecks.Duplicate, $"Item {command.ItemId} already has a row in company {command.CompanyId}.");
        }

        ItemCompanyView view = new(EntityId.New(), command.CompanyId, MasterDataStatus.Active, command.ItemPostingGroup, command.TaxClass!.Value, command.CostingMethod!.Value, command.SalesAllowed!.Value, command.PurchaseAllowed!.Value, command.DefaultWarehouseId, Version: 1);
        await ItemStore.InsertItemCompanyAsync(unitOfWork, command.ItemId, view, context.Now, context.Principal.UserId, cancellationToken);
        ItemCompanyRow row = new(view.Id, command.ItemId, view.CompanyId, view.Status, view.ItemPostingGroup, view.TaxClass, view.CostingMethod, view.SalesAllowed, view.PurchaseAllowed, view.DefaultWarehouseId, view.Version);

        // Lock class 1b (P7-2, D-71): the company row FOR SHARE, so no posting profile change (FOR UPDATE) can cross the check below.
        if (!await ItemStore.LockCompanyForShareAsync(unitOfWork, command.CompanyId, cancellationToken))
        {
            throw new InvalidOperationException($"Company {command.CompanyId} has no row to lock; the new ItemCompany row references it.");
        }

        // R-PP-05 (P7-2, RR-145): the new Active row activates its group in the company, with the item type and group read after the lock.
        IReadOnlyList<Error> gaps = await ItemCompanyLifecycle.ActivationCheckAsync(_completeness, unitOfWork, row, cancellationToken);
        if (gaps.Count > 0)
        {
            return Result<ItemCompanyRow>.Failure(gaps);
        }

        await _seam.AfterLocksAsync("CREATE", row.Id, cancellationToken);

        // R-AUD-01, D-44, D-50: one audit event and one event for the created row, with its company in the envelope.
        context.Audit.Record(ItemCompanyLifecycle.Entity, row.Id, ItemAudit.ItemCompanyChanges(row.ItemId, view));
        context.Outbox.Publish(EventNames.Generated(ItemCompanyLifecycle.TypeCode, "CREATE"), EventNames.DefaultSchemaVersion, ItemCompanyLifecycle.TypeCode, row.Id, row.CompanyId, new CreateItemHandler.ItemCompanyCreated(row.ItemId, view));
        return row;
    }
}

/// <summary>
/// ITEM_COMPANY.UPDATE (milestone 2 step 7b; P7-2, P7-4): the row's item posting group, tax class, sales and purchase flags and
/// advisory default warehouse on its current version (R-API-02), from Active or Blocked (R-DOC-01). Lock class 1 is the plain
/// versioned UPDATE of the row. Only when the group changes on a row that update found Active (the version pins the status it
/// read) does the command take the company row FOR SHARE (class 1b) and run the D-71 check on the type and group read after that
/// lock (R-PP-05, RR-145); a group change on a Blocked row runs no check, and UNBLOCK runs it later. Then the seam, one audit
/// event and ITEM_COMPANY_UPDATED (D-44).
/// </summary>
internal sealed class UpdateItemCompanyHandler : ICommandHandler<UpdateItemCompany, ItemCompanyRow>
{
    private readonly IItemCompanyLifecycleSeam _seam;
    private readonly IPostingProfileCompleteness _completeness;

    public UpdateItemCompanyHandler(IItemCompanyLifecycleSeam seam, IPostingProfileCompleteness completeness)
    {
        _seam = seam;
        _completeness = completeness;
    }

    public async Task<Result<ItemCompanyRow>> HandleAsync(UpdateItemCompany command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;

        ItemCompanyRow? before = await ItemStore.FindItemCompanyAsync(unitOfWork, command.Id, companyId: null, cancellationToken);
        if (before is null)
        {
            return Error.NotFound(ItemCompanyLifecycle.NotFound, $"ItemCompany row {command.Id} does not exist.");
        }

        // R-API-02: the version in If-Match must be the row's own, never the item's (P7-4).
        if (before.Version != command.ExpectedVersion)
        {
            return Error.PreconditionFailed(ItemCompanyLifecycle.VersionStale, $"ItemCompany row {command.Id} is at version {before.Version}, not {command.ExpectedVersion}.");
        }

        // R-DOC-01: UPDATE is allowed from Active or Blocked only (Specification, Changing master data; P7-4).
        if (before.Status is not (MasterDataStatus.Active or MasterDataStatus.Blocked))
        {
            return Error.Rule(ItemCompanyLifecycle.RuleGuard, ItemCompanyLifecycle.TransitionNotAllowed, $"{ItemCompanyLifecycle.TypeCode}.UPDATE is not allowed on the row of item {before.ItemId} in {before.Status}.");
        }

        bool groupChanged = command.ItemPostingGroup != before.ItemPostingGroup;
        if (groupChanged && await ItemCompanyChecks.GroupAsync(unitOfWork, command.ItemPostingGroup, cancellationToken) is { } groupError)
        {
            return groupError;
        }

        // P7-4: the default warehouse is checked when the update writes a new one; an unchanged default stays as it is, Active or not.
        if (command.DefaultWarehouseId is { } warehouseId && warehouseId != before.DefaultWarehouseId
            && await ItemCompanyChecks.DefaultWarehouseAsync(unitOfWork, warehouseId, before.CompanyId, cancellationToken) is { } warehouseError)
        {
            return warehouseError;
        }

        ItemCompanyRow after = before with
        {
            ItemPostingGroup = command.ItemPostingGroup,
            TaxClass = command.TaxClass!.Value,
            SalesAllowed = command.SalesAllowed!.Value,
            PurchaseAllowed = command.PurchaseAllowed!.Value,
            DefaultWarehouseId = command.DefaultWarehouseId,
            Version = before.Version + 1,
        };

        // Lock class 1 (P7-1, R-LED-08): the plain versioned UPDATE of the row; 0 rows means a change since the read, so the status the
        // read found is the status this update changed.
        if (await ItemStore.UpdateItemCompanyAsync(unitOfWork, after, command.ExpectedVersion, context.Now, context.Principal.UserId, cancellationToken) != 1)
        {
            return Error.PreconditionFailed(ItemCompanyLifecycle.VersionStale, $"ItemCompany row {command.Id} changed since version {command.ExpectedVersion} was read.");
        }

        if (groupChanged && before.Status == MasterDataStatus.Active)
        {
            // Lock class 1b (P7-2, D-71): the company row FOR SHARE, so no posting profile change (FOR UPDATE) can cross the check below.
            if (!await ItemStore.LockCompanyForShareAsync(unitOfWork, after.CompanyId, cancellationToken))
            {
                throw new InvalidOperationException($"Company {after.CompanyId} has no row to lock; the ItemCompany row references it.");
            }

            // R-PP-05 (P7-2, RR-145): the new group becomes active through this Active row; the type and group are read after the lock.
            IReadOnlyList<Error> gaps = await ItemCompanyLifecycle.ActivationCheckAsync(_completeness, unitOfWork, after, cancellationToken);
            if (gaps.Count > 0)
            {
                return Result<ItemCompanyRow>.Failure(gaps);
            }

            // The milestone 2 step 7b seam of the group change races: after the company row lock and the check, before the writes.
            await _seam.AfterLocksAsync("UPDATE", after.Id, cancellationToken);
        }

        // R-AUD-01, D-44, D-50: one audit event and one event for the changed row, with its company in the envelope.
        context.Audit.Record(ItemCompanyLifecycle.Entity, after.Id, ItemAudit.ItemCompanyUpdateChanges(before, after));
        context.Outbox.Publish(EventNames.Generated(ItemCompanyLifecycle.TypeCode, "UPDATE"), EventNames.DefaultSchemaVersion, ItemCompanyLifecycle.TypeCode, after.Id, after.CompanyId, after);
        return after;
    }
}

/// <summary>ITEM_COMPANY.CREATE's shape checks before the transaction (Build Brief, Errors): a company, an item, a defined tax class and costing method (R-API-03) and no default units (P7-4).</summary>
internal sealed class CreateItemCompanyValidator : ICommandValidator<CreateItemCompany>
{
    public IEnumerable<Error> Validate(CreateItemCompany command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.CompanyId == Guid.Empty)
        {
            yield return Error.Validation("company_required", "An item is added to a company.", details: ItemCompanyChecks.Field("companyId"));
        }

        if (command.ItemId == Guid.Empty)
        {
            yield return Error.Validation("item_required", "The item to add is named.", details: ItemCompanyChecks.Field("itemId"));
        }

        foreach (Error error in ItemCompanyChecks.Required(command.ItemPostingGroup, command.TaxClass, command.CostingMethod, checkCostingMethod: true, command.SalesAllowed, command.PurchaseAllowed))
        {
            yield return error;
        }

        foreach (Error error in ItemCompanyChecks.DefaultUnits(command.DefaultSalesUnit, command.DefaultPurchaseUnit))
        {
            yield return error;
        }
    }
}

/// <summary>ITEM_COMPANY.UPDATE's shape checks before the transaction: every required column named (R-API-03) and no default units (P7-4).</summary>
internal sealed class UpdateItemCompanyValidator : ICommandValidator<UpdateItemCompany>
{
    public IEnumerable<Error> Validate(UpdateItemCompany command)
    {
        ArgumentNullException.ThrowIfNull(command);
        return ItemCompanyChecks.Required(command.ItemPostingGroup, command.TaxClass, costingMethod: null, checkCostingMethod: false, command.SalesAllowed, command.PurchaseAllowed)
            .Concat(ItemCompanyChecks.DefaultUnits(command.DefaultSalesUnit, command.DefaultPurchaseUnit));
    }
}
