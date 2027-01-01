using System.Data.Common;
using System.Globalization;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.MasterData;
using Themis.Kernel.Contracts.Messaging;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.MasterData;

/// <summary>The codes, names, shared checks and audit fields of the item unit commands (milestone 3 step 2, P32-9, D-86).</summary>
internal static class ItemUnits
{
    public const string AggregateType = "ITEM_UNIT";
    public const string Entity = "ItemUnit";
    public const string Duplicate = "item_unit_duplicate";
    public const string NotFound = "item_unit_not_found";
    public const string KeyFixed = "item_unit_key_fixed";
    public const string IsBaseUnit = "unit_code_is_base_unit";
    public const string FactorFixed = "item_unit_factor_fixed";
    public const string PurposeInUse = "item_unit_purpose_in_use";
    public const string RuleFactor = "R-UOM-01";
    public const string KeyIndex = "ak_item_unit_item_unit_code";
    public const int MaxNamed = 10;

    public static Dictionary<string, string> Field(string name) => new(StringComparer.Ordinal) { ["field"] = name };

    /// <summary>The purposes as a set in their own order: one named twice counts once.</summary>
    public static IReadOnlyList<ItemUnitPurpose> Purposes(IEnumerable<ItemUnitPurpose> purposes) => [.. purposes.Distinct().Order()];

    /// <summary>At most <see cref="MaxNamed"/> company codes of a refusal, and how many more there are.</summary>
    public static string Named(IReadOnlyList<string> companies) =>
        string.Join(", ", companies.Take(MaxNamed)) + (companies.Count > MaxNamed ? $" and {companies.Count - MaxNamed} more" : string.Empty);

    /// <summary>The checks ITEM_UNIT.CREATE and UPDATE share: a factor above zero that numeric(20,10) holds exactly, and at least one purpose.</summary>
    public static IEnumerable<Error> Attributes(decimal? factorToBase, IReadOnlyList<ItemUnitPurpose>? purposes)
    {
        if (factorToBase is not { } factor)
        {
            yield return Error.Validation("factor_to_base_required", "An item unit has a factor to the base unit.", details: Field("factorToBase"));
        }
        else if (factor <= 0)
        {
            yield return Error.Validation("factor_to_base_not_positive", "The factor to the base unit is above zero.", details: Field("factorToBase"));
        }
        else
        {
            foreach (Error error in Rate.Create(factor, "factorToBase").Errors)
            {
                yield return error;
            }
        }

        if (purposes is null or { Count: 0 })
        {
            yield return Error.Validation("purposes_required", "An item unit has at least one purpose (Sales, Purchase).", details: Field("purposes"));
        }
    }

    /// <summary>R-AUD-01: the fields that changed; a new item unit records every field it has.</summary>
    public static Dictionary<string, FieldChange> Changes(ItemUnitView? before, ItemUnitView after)
    {
        Dictionary<string, FieldChange> changes = new(StringComparer.Ordinal);
        Add("itemId", before?.ItemId.ToString(), after.ItemId.ToString());
        Add("unitCode", before?.UnitCode.Value, after.UnitCode.Value);
        Add("factorToBase", before?.FactorToBase.ToString(), after.FactorToBase.ToString());
        Add("purposes", before is null ? null : string.Join(", ", before.Purposes), string.Join(", ", after.Purposes));
        Add("version", before?.Version.ToString(CultureInfo.InvariantCulture), after.Version.ToString(CultureInfo.InvariantCulture));
        return changes;

        void Add(string name, string? from, string? to)
        {
            if (!string.Equals(from, to, StringComparison.Ordinal))
            {
                changes[name] = new(from, to);
            }
        }
    }
}

/// <summary>
/// ITEM_UNIT.CREATE (P32-9, P32-11, D-86): the item row FOR SHARE first (R-LED-08, lock order row 1), then, in a statement after that lock, the
/// base unit, which the unit code must not be; then the key (R-MD-05; ak_item_unit_item_unit_code catches a race, RR-45) and the insert.
/// No company row is locked: an item unit is installation-wide.
/// </summary>
internal sealed class CreateItemUnitHandler : ICommandHandler<CreateItemUnit, ItemUnitView>
{
    private readonly IItemUnitSeam _seam;

    public CreateItemUnitHandler(IItemUnitSeam seam)
    {
        _seam = seam;
    }

    public async Task<Result<ItemUnitView>> HandleAsync(CreateItemUnit command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;

        // Lock class 1 (R-MD-06, D-86): an ITEM.UPDATE of the base unit waits for this command and then sees its unit, or this lock waits for
        // it and the read below returns the new base unit.
        if (!await ItemStore.LockItemForShareAsync(unitOfWork, command.ItemId, cancellationToken))
        {
            return Error.Validation("item_unknown", $"Item {command.ItemId} does not exist.", details: ItemUnits.Field("itemId"));
        }

        (UnitCode baseUnit, _) = await ItemStore.BaseUnitAsync(unitOfWork, command.ItemId, cancellationToken);
        if (command.UnitCode == baseUnit)
        {
            return Error.Validation(ItemUnits.IsBaseUnit, $"{baseUnit} is the base unit of the item, which needs no item unit.", details: ItemUnits.Field("unitCode"));
        }

        // R-MD-05: the code is unique for the item; two creates racing past this check meet ak_item_unit_item_unit_code (RR-45).
        if (await ItemUnitStore.FindIdAsync(unitOfWork, command.ItemId, command.UnitCode, cancellationToken) is not null)
        {
            return Error.Rule("R-MD-05", ItemUnits.Duplicate, $"The item already has unit {command.UnitCode}.", ItemUnits.Field("unitCode"));
        }

        await _seam.AfterLocksAsync("CREATE", cancellationToken);

        ItemUnitView unit = new(EntityId.New(), command.ItemId, command.UnitCode, Rate.From(command.FactorToBase!.Value), ItemUnits.Purposes(command.Purposes!), Version: 1);
        await ItemUnitStore.InsertAsync(unitOfWork, unit, context.Now, context.Principal.UserId, cancellationToken);

        // R-AUD-01, D-44, D-50: one audit event and one event of an installation-scope aggregate, with no company in its envelope.
        context.Audit.Record(ItemUnits.Entity, unit.Id, ItemUnits.Changes(null, unit));
        context.Outbox.Publish(EventNames.Generated(ItemUnits.AggregateType, "CREATE"), EventNames.DefaultSchemaVersion, ItemUnits.AggregateType, unit.Id, companyId: null, unit);
        return unit;
    }
}

/// <summary>
/// ITEM_UNIT.UPDATE (P32-9 to P32-11, P32-13, D-86): the versioned update of the row (R-API-02, R-LED-08, lock class 1), then its two guards, each in
/// a statement after it: a changed factor against the lines that use the unit (R-UOM-01), and a removed purpose Purchase against the
/// ItemCompany rows that name the unit. An ITEM_COMPANY command that names it holds this row FOR SHARE until it commits. That the
/// transition which makes a line used does the same comes with the first such transition, milestone 3 step 5.
/// </summary>
internal sealed class UpdateItemUnitHandler : ICommandHandler<UpdateItemUnit, ItemUnitView>
{
    private readonly IItemUnitSeam _seam;

    public UpdateItemUnitHandler(IItemUnitSeam seam)
    {
        _seam = seam;
    }

    public async Task<Result<ItemUnitView>> HandleAsync(UpdateItemUnit command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;
        ItemUnitView? before = await ItemUnitStore.FindAsync(unitOfWork, command.Id, cancellationToken);
        if (before is null)
        {
            return Error.NotFound(ItemUnits.NotFound, $"Item unit {command.Id} does not exist.");
        }

        if (before.Version != command.ExpectedVersion)
        {
            return Error.PreconditionFailed(ItemCompanyLifecycle.VersionStale, $"Item unit {command.Id} is at version {before.Version}, not {command.ExpectedVersion}.");
        }

        ItemUnitView after = before with { FactorToBase = Rate.From(command.FactorToBase!.Value), Purposes = ItemUnits.Purposes(command.Purposes!), Version = before.Version + 1 };
        if (await ItemUnitStore.UpdateAsync(unitOfWork, after, command.ExpectedVersion, context.Now, context.Principal.UserId, cancellationToken) != 1)
        {
            return Error.PreconditionFailed(ItemCompanyLifecycle.VersionStale, $"Item unit {command.Id} changed since version {command.ExpectedVersion} was read.");
        }

        List<Error> errors = [];

        // R-UOM-01 (C-29, D-86): the factor is fixed from the first use; the same factor sent again is no change.
        if (after.FactorToBase != before.FactorToBase && await ItemUnitStore.IsUsedAsync(unitOfWork, before.ItemId, before.UnitCode, cancellationToken))
        {
            errors.Add(Error.Rule(ItemUnits.RuleFactor, ItemUnits.FactorFixed, $"The factor of unit {before.UnitCode} is fixed since a document that is no longer a draft uses it; a different factor needs a new unit code (R-UOM-01).", ItemUnits.Field("factorToBase")));
        }

        // R-DOC-01 (P32-13, D-86): a default purchase unit keeps the purpose Purchase.
        if (before.Purposes.Contains(ItemUnitPurpose.Purchase) && !after.Purposes.Contains(ItemUnitPurpose.Purchase)
            && await ItemUnitStore.CompaniesWithDefaultPurchaseUnitAsync(unitOfWork, before.ItemId, before.UnitCode, cancellationToken) is { Count: > 0 } companies)
        {
            errors.Add(Error.Rule(ItemCompanyLifecycle.RuleGuard, ItemUnits.PurposeInUse, $"Unit {before.UnitCode} is the item's default purchase unit in {ItemUnits.Named(companies)}, so it keeps the purpose Purchase (R-DOC-01).", ItemUnits.Field("purposes")));
        }

        if (errors.Count > 0)
        {
            return Result<ItemUnitView>.Failure(errors);
        }

        await _seam.AfterLocksAsync("UPDATE", cancellationToken);
        context.Audit.Record(ItemUnits.Entity, after.Id, ItemUnits.Changes(before, after));
        context.Outbox.Publish(EventNames.Generated(ItemUnits.AggregateType, "UPDATE"), EventNames.DefaultSchemaVersion, ItemUnits.AggregateType, after.Id, companyId: null, after);
        return after;
    }
}

/// <summary>ITEM_UNIT.CREATE's shape checks before the transaction (RR-51, R-API-05).</summary>
internal sealed class CreateItemUnitValidator : ICommandValidator<CreateItemUnit>
{
    public IEnumerable<Error> Validate(CreateItemUnit command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.ItemId == Guid.Empty)
        {
            yield return Error.Validation("item_required", "The item of the unit is named.", details: ItemUnits.Field("itemId"));
        }

        if (command.UnitCode.Value is null)
        {
            yield return Error.Validation("unit_code_required", "An item unit has a unit code.", details: ItemUnits.Field("unitCode"));
        }

        foreach (Error error in ItemUnits.Attributes(command.FactorToBase, command.Purposes))
        {
            yield return error;
        }
    }
}

/// <summary>P32-9: the item and the unit code are fixed from creation, so a request carrying one is invalid input (400, item_unit_key_fixed).</summary>
internal sealed class UpdateItemUnitValidator : ICommandValidator<UpdateItemUnit>
{
    public IEnumerable<Error> Validate(UpdateItemUnit command)
    {
        ArgumentNullException.ThrowIfNull(command);
        foreach ((string field, bool sent) in new[] { ("itemId", command.ItemId is not null), ("unitCode", command.UnitCode is not null) })
        {
            if (sent)
            {
                yield return Error.Validation(ItemUnits.KeyFixed, $"The item and the code of an item unit never change; ITEM_UNIT.UPDATE takes no {field}.", details: ItemUnits.Field(field));
            }
        }

        foreach (Error error in ItemUnits.Attributes(command.FactorToBase, command.Purposes))
        {
            yield return error;
        }
    }
}

/// <summary>GET one item unit (ITEM_UNIT.READ): 404 when it does not exist.</summary>
internal sealed class GetItemUnitHandler : IQueryHandler<GetItemUnit, ItemUnitView>
{
    public async Task<Result<ItemUnitView>> HandleAsync(GetItemUnit query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        ItemUnitView? unit = await ItemUnitStore.FindAsync(context.UnitOfWork, query.Id, cancellationToken);
        return unit is null ? Error.NotFound(ItemUnits.NotFound, $"Item unit {query.Id} does not exist.") : unit;
    }
}

/// <summary>GET the units of one item (ITEM_UNIT.READ), ordered by unit code, at most OrganisationRoutes.ListLimit rows.</summary>
internal sealed class ListItemUnitsHandler : IQueryHandler<ListItemUnits, IReadOnlyList<ItemUnitView>>
{
    public async Task<Result<IReadOnlyList<ItemUnitView>>> HandleAsync(ListItemUnits query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        return query.ItemId == Guid.Empty
            ? Error.Validation("item_required", "The units are listed for one item; name it in itemId.", details: ItemUnits.Field("itemId"))
            : Result<IReadOnlyList<ItemUnitView>>.Success(await ItemUnitStore.ListAsync(context.UnitOfWork, query.ItemId, OrganisationRoutes.ListLimit, cancellationToken));
    }
}

/// <summary>Raw SQL on the command's unit of work as themis_kernel (R-DB-01) for the item units. Nothing here deletes a row (R-MD-03).</summary>
internal static class ItemUnitStore
{
    private const string Columns = "id, item_id, unit_code, factor_to_base, for_sales, for_purchase, version";

    /// <summary>The id of the item's unit with the code, or null when it has none; the id never changes and the row is never deleted.</summary>
    public static async Task<Guid?> FindIdAsync(IUnitOfWork unitOfWork, Guid itemId, UnitCode unit, CancellationToken cancellationToken) =>
        await unitOfWork.ScalarAsync(DatabaseRole.Kernel, "SELECT id FROM kernel.item_unit WHERE item_id = @item AND unit_code = @unit", Key(itemId, unit), cancellationToken) is Guid id ? id : null;

    /// <summary>R-MD-06 (D-86): whether the item has an item unit, read by ITEM.UPDATE in a statement after its own versioned update.</summary>
    public static async Task<bool> ItemHasUnitsAsync(IUnitOfWork unitOfWork, Guid itemId, CancellationToken cancellationToken) =>
        await unitOfWork.ScalarAsync(DatabaseRole.Kernel, "SELECT EXISTS (SELECT 1 FROM kernel.item_unit WHERE item_id = @item)", new Dictionary<string, object?> { ["item"] = itemId }, cancellationToken) is true;

    /// <summary>
    /// The item unit row FOR SHARE for an ITEM_COMPANY command that names it (P32-13; lock order, row 1), and whether the locked row has the purpose
    /// Purchase.
    /// </summary>
    public static async Task<bool> LockForShareAsync(IUnitOfWork unitOfWork, Guid id, CancellationToken cancellationToken) =>
        await unitOfWork.QueryAsync(DatabaseRole.Kernel, "SELECT for_purchase FROM kernel.item_unit WHERE id = @id FOR SHARE", new Dictionary<string, object?> { ["id"] = id }, reader => reader.GetBoolean(0), cancellationToken) is [true];

    /// <summary>
    /// R-UOM-01 as C-29 narrows it: whether a line of the item with the unit, in any line status, stands on a document of any type and company that is
    /// neither Draft nor Discarded. Read in installation context, which sees every company (D-79).
    /// </summary>
    public static async Task<bool> IsUsedAsync(IUnitOfWork unitOfWork, Guid itemId, UnitCode unit, CancellationToken cancellationToken) =>
        await unitOfWork.ScalarAsync(DatabaseRole.Kernel,
            """
            SELECT EXISTS (
                SELECT 1 FROM kernel.document_line l JOIN kernel.document d ON d.id = l.document_id
                WHERE l.item_id = @item AND l.unit_code = @unit AND d.status NOT IN ('Draft', 'Discarded'))
            """,
            Key(itemId, unit), cancellationToken) is true;

    /// <summary>The codes of the companies whose ItemCompany row, in any status, names the unit as its default purchase unit (P32-13).</summary>
    public static Task<IReadOnlyList<string>> CompaniesWithDefaultPurchaseUnitAsync(IUnitOfWork unitOfWork, Guid itemId, UnitCode unit, CancellationToken cancellationToken) =>
        unitOfWork.QueryAsync(DatabaseRole.Kernel,
            "SELECT co.code FROM kernel.item_company c JOIN kernel.company co ON co.id = c.company_id WHERE c.item_id = @item AND c.default_purchase_unit = @unit ORDER BY co.code",
            Key(itemId, unit), reader => reader.GetString(0), cancellationToken);

    public static async Task<ItemUnitView?> FindAsync(IUnitOfWork unitOfWork, Guid id, CancellationToken cancellationToken)
    {
        IReadOnlyList<ItemUnitView> rows = await unitOfWork.QueryAsync(DatabaseRole.Kernel, $"SELECT {Columns} FROM kernel.item_unit WHERE id = @id",
            new Dictionary<string, object?> { ["id"] = id }, Read, cancellationToken);
        return rows.Count == 0 ? null : rows[0];
    }

    public static async Task<ItemUnitView?> FindByCodeAsync(IUnitOfWork unitOfWork, Guid itemId, UnitCode unit, CancellationToken cancellationToken) =>
        await unitOfWork.QueryAsync(DatabaseRole.Kernel, $"SELECT {Columns} FROM kernel.item_unit WHERE item_id = @item AND unit_code = @unit", Key(itemId, unit), Read, cancellationToken) is [var found] ? found : null;

    public static Task<IReadOnlyList<ItemUnitView>> ListAsync(IUnitOfWork unitOfWork, Guid itemId, int limit, CancellationToken cancellationToken) =>
        unitOfWork.QueryAsync(DatabaseRole.Kernel, $"SELECT {Columns} FROM kernel.item_unit WHERE item_id = @item ORDER BY unit_code LIMIT @limit",
            new Dictionary<string, object?> { ["item"] = itemId, ["limit"] = limit }, Read, cancellationToken);

    public static Task InsertAsync(IUnitOfWork unitOfWork, ItemUnitView unit, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            """
            INSERT INTO kernel.item_unit (id, item_id, unit_code, factor_to_base, for_sales, for_purchase, created_at, created_by, updated_at, updated_by, version)
            VALUES (@id, @item, @unit, @factor, @sales, @purchase, @now, @by, @now, @by, @version)
            """,
            new Dictionary<string, object?>(Values(unit, now, by)) { ["item"] = unit.ItemId, ["unit"] = unit.UnitCode.Value },
            cancellationToken);

    /// <summary>Lock class 1 (R-LED-08): the plain versioned UPDATE of the factor and the purposes, no column of the key, so a foreign-key KEY SHARE passes it; 0 rows means the version is stale (R-API-02).</summary>
    public static Task<int> UpdateAsync(IUnitOfWork unitOfWork, ItemUnitView after, long expectedVersion, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            """
            UPDATE kernel.item_unit
            SET factor_to_base = @factor, for_sales = @sales, for_purchase = @purchase, updated_at = @now, updated_by = @by, version = @version
            WHERE id = @id AND version = @expected
            """,
            new Dictionary<string, object?>(Values(after, now, by)) { ["expected"] = expectedVersion },
            cancellationToken);

    private static Dictionary<string, object?> Key(Guid itemId, UnitCode unit) => new() { ["item"] = itemId, ["unit"] = unit.Value };

    private static Dictionary<string, object?> Values(ItemUnitView unit, DateTimeOffset now, UserId by) => new()
    {
        ["id"] = unit.Id,
        ["factor"] = unit.FactorToBase.Value,
        ["sales"] = unit.Purposes.Contains(ItemUnitPurpose.Sales),
        ["purchase"] = unit.Purposes.Contains(ItemUnitPurpose.Purchase),
        ["now"] = now,
        ["by"] = by.Value,
        ["version"] = unit.Version,
    };

    private static ItemUnitView Read(DbDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetGuid(1),
        UnitCode.From(reader.GetString(2)),
        Rate.From(reader.GetDecimal(3)),
        [.. new[] { (ItemUnitPurpose.Sales, reader.GetBoolean(4)), (ItemUnitPurpose.Purchase, reader.GetBoolean(5)) }.Where(purpose => purpose.Item2).Select(purpose => purpose.Item1)],
        reader.GetInt64(6));
}
