using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.MasterData;
using Themis.Kernel.Contracts.Messaging;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.MasterData;

/// <summary>
/// ITEM.UPDATE (milestone 2 step 7b; P7-3, D-72, R-MD-06): the installation-wide item on its current version (R-API-02).
/// The order of the command:
/// <list type="number">
/// <item>load, the version, the fixed item number (R-MD-06, item_number_fixed), the base unit and the R-INV-02 precision of
/// the quantities in it;</item>
/// <item>lock class 1: the plain versioned UPDATE of the item row (never SELECT ... FOR UPDATE, never the unique item number),
/// which ITEM_COMPANY.CREATE's FOR SHARE of the item waits for (D-72);</item>
/// <item>only when item_type, base_unit or lot_tracking changes, lock class 1b: the companies of the item's ItemCompany rows,
/// read after class 1, FOR UPDATE in one statement ordered by id; then, in statements after that lock, the R-MD-06 trigger (the
/// item's first inventory entry in any company; for lot_tracking also its first lot, D-76; for base_unit also an ItemUnit of the item or a replenishment quantity on one of its ItemCompany rows, D-86; for item_type and base_unit also an open document past Draft with the item on a line, D-90) and, for a type change, the D-71 check with the new type in each company
/// where the item's row is Active (R-PP-05);</item>
/// <item>the seam, then one audit event and ITEM_UPDATED only, with no company in its envelope (D-44, D-50, P7-9).</item>
/// </list>
/// Other changes take no company lock (P7-3).
/// </summary>
internal sealed class UpdateItemHandler : ICommandHandler<UpdateItem, ItemRecord>
{
    public const string NotFound = "item_not_found";
    public const string RuleFixed = "R-MD-06";
    public const string ItemNumberFixed = "item_number_fixed";
    public const string ItemTypeFixed = "item_type_fixed";
    public const string BaseUnitFixed = "base_unit_fixed";
    public const string LotTrackingFixed = "lot_tracking_fixed";

    private readonly IItemUpdateSeam _seam;
    private readonly IPostingProfileCompleteness _completeness;
    private readonly IDocumentReferences _documents;

    public UpdateItemHandler(IItemUpdateSeam seam, IPostingProfileCompleteness completeness, IDocumentReferences documents)
    {
        _documents = documents;
        _seam = seam;
        _completeness = completeness;
    }

    public async Task<Result<ItemRecord>> HandleAsync(UpdateItem command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;

        ItemRecord? before = await ItemStore.FindItemAsync(unitOfWork, command.Id, cancellationToken);
        if (before is null)
        {
            return Error.NotFound(NotFound, $"Item {command.Id} does not exist.");
        }

        // R-API-02: the version in If-Match is the item's own.
        if (before.Version != command.ExpectedVersion)
        {
            return Error.PreconditionFailed(ItemCompanyLifecycle.VersionStale, $"Item {command.Id} is at version {before.Version}, not {command.ExpectedVersion}.");
        }

        // R-MD-06 (D-72): the item number is fixed from creation; an equal number in the body is ignored.
        if (command.ItemNumber is { } number && number != before.ItemNumber)
        {
            return Error.Rule(RuleFixed, ItemNumberFixed, $"The number of item {before.ItemNumber} never changes (R-MD-06).", Field("itemNumber"));
        }

        int? unitDecimals = await ItemStore.UnitDecimalsAsync(unitOfWork, command.BaseUnit, cancellationToken);
        if (unitDecimals is null)
        {
            return Error.Validation("base_unit_unknown", $"Unit {command.BaseUnit} is not a unit of measure.", details: Field("baseUnit"));
        }

        // R-INV-02: quantities in the base unit carry at most the (new) base unit's decimals.
        if (CreateItemHandler.QuantityPrecisionError(command.SalesMultiple, "salesMultiple", "Sales multiple", command.BaseUnit, unitDecimals.Value) is { } multipleError)
        {
            return multipleError;
        }

        if (CreateItemHandler.QuantityPrecisionError(command.MinOrderQty, "minOrderQty", "Minimum order quantity", command.BaseUnit, unitDecimals.Value) is { } minimumError)
        {
            return minimumError;
        }

        ItemRecord after = before with
        {
            Description = command.Description.Trim(),
            ItemType = command.ItemType!.Value,
            BaseUnit = command.BaseUnit,
            LotTracking = command.LotTracking!.Value,
            NetWeightKg = command.NetWeightKg is { } weight ? DecimalRounding.Trim(weight) : null,
            SalesMultiple = command.SalesMultiple is { } salesMultiple ? DecimalRounding.AtScale(salesMultiple, unitDecimals.Value) : null,
            MinOrderQty = command.MinOrderQty is { } minOrderQty ? DecimalRounding.AtScale(minOrderQty, unitDecimals.Value) : null,
            Version = before.Version + 1,
        };

        // Lock class 1 (P7-1, P7-3, R-LED-08): the plain versioned UPDATE of the item row; 0 rows means a change since the read.
        if (await ItemStore.UpdateItemAsync(unitOfWork, after, command.ExpectedVersion, context.Now, context.Principal.UserId, cancellationToken) != 1)
        {
            return Error.PreconditionFailed(ItemCompanyLifecycle.VersionStale, $"Item {command.Id} changed since version {command.ExpectedVersion} was read.");
        }

        bool typeChanged = after.ItemType != before.ItemType;
        bool unitChanged = after.BaseUnit != before.BaseUnit;
        bool lotChanged = after.LotTracking != before.LotTracking;
        if (typeChanged || unitChanged || lotChanged)
        {
            // Lock class 1b (D-72): the companies of the item's ItemCompany rows, read after class 1, FOR UPDATE in one statement in id
            // order. A posting holding one of them FOR SHARE commits first, so the trigger below sees its entry; a later posting waits and
            // reads the new attributes after its own company row lock (line_unit_not_base_unit, item_not_stocked, lot_required; RR-67).
            await ItemStore.LockItemCompaniesForUpdateAsync(unitOfWork, before.Id, cancellationToken);

            // R-MD-06 (D-72): the trigger, read in its own statement after the company row locks.
            if (await ItemStore.HasInventoryEntriesAsync(unitOfWork, before.Id, cancellationToken))
            {
                List<Error> errors = [];
                if (typeChanged)
                {
                    errors.Add(Error.Rule(RuleFixed, ItemTypeFixed, $"The type of item {before.ItemNumber} is fixed since its first inventory entry (R-MD-06, D-72).", Field("itemType")));
                }

                if (unitChanged)
                {
                    errors.Add(Error.Rule(RuleFixed, BaseUnitFixed, $"The base unit of item {before.ItemNumber} is fixed since its first inventory entry (R-MD-06, D-72).", Field("baseUnit")));
                }

                if (lotChanged)
                {
                    errors.Add(Error.Rule(RuleFixed, LotTrackingFixed, $"The lot tracking of item {before.ItemNumber} is fixed since its first inventory entry (R-MD-06, D-72).", Field("lotTracking")));
                }

                return Result<ItemRecord>.Failure(errors);
            }

            // R-MD-06 (D-76, P12-4): a lot fixes lot_tracking before any entry does. LOT.CREATE holds the item row FOR SHARE, so this
            // statement, after the class 1 update, sees every lot whose creation read the old value.
            List<Error> triggers = [];
            if (lotChanged && await LotStore.ItemHasLotsAsync(unitOfWork, before.Id, cancellationToken))
            {
                triggers.Add(Error.Rule(RuleFixed, LotTrackingFixed, $"The lot tracking of item {before.ItemNumber} is fixed since its first lot (R-MD-06, D-76).", Field("lotTracking")));
            }

            // R-MD-06 (D-86, S2-3): a pack factor and a replenishment quantity are in the base unit, and nothing converts them. Both are read
            // after the class 1 update, without a lock: ITEM_UNIT.CREATE and an ITEM_COMPANY.CREATE or UPDATE that sets a quantity hold the
            // item row FOR SHARE, so whichever of them committed first is seen here.
            if (unitChanged && await ItemUnitStore.ItemHasUnitsAsync(unitOfWork, before.Id, cancellationToken))
            {
                triggers.Add(Error.Rule(RuleFixed, BaseUnitFixed, $"The base unit of item {before.ItemNumber} is fixed while the item has item units, whose factors are in it (R-MD-06, D-86).", Field("baseUnit")));
            }

            if (unitChanged && await ItemStore.CompaniesWithQuantitiesAsync(unitOfWork, before.Id, cancellationToken) is { Count: > 0 } companies)
            {
                triggers.Add(Error.Rule(RuleFixed, BaseUnitFixed, $"The base unit of item {before.ItemNumber} is fixed while its row in a company holds a reorder point, a reorder quantity or a safety stock: {ItemUnits.Named(companies)} (R-MD-06, D-86).", Field("baseUnit")));
            }

            // R-DOC-01 (S5-9, D-90): a Released order was judged with the old type and unit. Its RELEASE held the company row FOR SHARE, so it is
            // seen here. A Draft does not count: its own RELEASE or POST judges it with what the item is then.
            if ((typeChanged || unitChanged) && await _documents.OpenPastDraftOfItemAsync(unitOfWork, before.Id, cancellationToken) is { } open)
            {
                triggers.Add(open.Refusal(DocumentReferences.OpenDocuments, $"The type and the base unit of item {before.ItemNumber} cannot change while open documents past Draft name it"));
            }

            if (triggers.Count > 0)
            {
                return Result<ItemRecord>.Failure(triggers);
            }

            // R-PP-05 (D-71 as amended by D-72): any type change runs the completeness check with the new type in each company where the
            // item's row is Active, read after the company row locks; a Blocked or Inactive row runs it on its UNBLOCK or REACTIVATE (RR-145).
            if (typeChanged)
            {
                List<PostingProfileGap> gaps = [];
                foreach ((Guid companyId, Code group) in await ItemStore.ActiveRowsAsync(unitOfWork, before.Id, cancellationToken))
                {
                    gaps.AddRange(await _completeness.FindGapsAsync(unitOfWork, companyId, new PendingItemActivation(group, after.ItemType), cancellationToken));
                }

                if (gaps.Count > 0)
                {
                    return PostingProfileIncomplete.For(gaps, $"Changing item {before.ItemNumber} to {after.ItemType}");
                }
            }
        }

        await _seam.AfterLocksAsync(before.Id, cancellationToken);

        // R-AUD-01, D-44, D-50: one audit event and ITEM_UPDATED only; the item is an installation-scope aggregate (P7-9).
        context.Audit.Record(CreateItemHandler.ItemEntity, after.Id, ItemAudit.ItemUpdateChanges(before, after));
        context.Outbox.Publish(EventNames.Generated(CreateItemHandler.ItemType, "UPDATE"), EventNames.DefaultSchemaVersion, CreateItemHandler.ItemType, after.Id, companyId: null, after);
        return after;
    }

    private static Dictionary<string, string> Field(string name) => new(StringComparer.Ordinal) { ["field"] = name };
}

/// <summary>ITEM.UPDATE's shape checks before the transaction (Build Brief, Errors): the item's own attributes, as ITEM.CREATE checks them.</summary>
internal sealed class UpdateItemValidator : ICommandValidator<UpdateItem>
{
    public IEnumerable<Error> Validate(UpdateItem command)
    {
        ArgumentNullException.ThrowIfNull(command);
        foreach (Error error in CreateItemValidator.Attributes(command.Description, command.BaseUnit, command.NetWeightKg, command.SalesMultiple, command.MinOrderQty))
        {
            yield return error;
        }

        // R-API-03: a full-replacement body names every required member; an omitted or undefined enum is invalid input, never a default.
        if (command.ItemType is not { } itemType || !Enum.IsDefined(itemType))
        {
            yield return Error.Validation("item_type_required", "An item type (Stocked, NonStocked or Service) is required.", details: new Dictionary<string, string>(StringComparer.Ordinal) { ["field"] = "itemType" });
        }

        if (command.LotTracking is not { } lotTracking || !Enum.IsDefined(lotTracking))
        {
            yield return Error.Validation("lot_tracking_required", "Lot tracking (None or Required) is required.", details: new Dictionary<string, string>(StringComparer.Ordinal) { ["field"] = "lotTracking" });
        }
    }
}

/// <summary>
/// A test seam (milestone 2 step 7b; docs/development/test-seams.md): ITEM.UPDATE calls it once after its locks (its versioned
/// update and, when item_type, base_unit or lot_tracking changes, the company rows FOR UPDATE) and its checks, before its audit
/// and outbox writes, so the race tests can hold the command while a posting, an ITEM_COMPANY.CREATE or an UNBLOCK waits.
/// Internal to the master data capability; the production registration does nothing.
/// </summary>
internal interface IItemUpdateSeam
{
    Task AfterLocksAsync(Guid itemId, CancellationToken cancellationToken);
}

/// <summary>The production seam: nothing happens between the checks and the writes.</summary>
internal sealed class NoItemUpdateSeam : IItemUpdateSeam
{
    public Task AfterLocksAsync(Guid itemId, CancellationToken cancellationToken) => Task.CompletedTask;
}
