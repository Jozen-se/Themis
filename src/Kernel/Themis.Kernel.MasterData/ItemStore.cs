using System.Data.Common;
using Themis.Kernel.Contracts.MasterData;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.MasterData;

/// <summary>
/// Raw SQL on the command's unit of work as themis_kernel (R-DB-01): reads and inserts of items and their company
/// rows, and the existence checks ITEM.CREATE needs for its references. The kernel data context stays in
/// Themis.Kernel.Persistence; this capability reaches the tables through the unit of work only (ARCH-08).
/// </summary>
internal static class ItemStore
{
    private const string ItemColumns = "i.id, i.item_number, i.description, i.item_type, i.base_unit, i.lot_tracking, i.net_weight_kg, i.sales_multiple, i.min_order_qty, i.version";
    private const string CompanyColumns = "c.id, c.company_id, c.status, c.item_posting_group, c.tax_class, c.costing_method, c.sales_allowed, c.purchase_allowed, c.default_warehouse_id, c.version";

    public static async Task<bool> ItemNumberExistsAsync(IUnitOfWork unitOfWork, Code itemNumber, CancellationToken cancellationToken) =>
        await unitOfWork.ScalarAsync(DatabaseRole.Kernel, "SELECT count(*) FROM kernel.item WHERE item_number = @number", new Dictionary<string, object?> { ["number"] = itemNumber.Value }, cancellationToken) is long count && count > 0;

    public static async Task<int?> UnitDecimalsAsync(IUnitOfWork unitOfWork, UnitCode unit, CancellationToken cancellationToken) =>
        await unitOfWork.ScalarAsync(DatabaseRole.Kernel, "SELECT decimals FROM kernel.unit_of_measure WHERE code = @code", new Dictionary<string, object?> { ["code"] = unit.Value }, cancellationToken) as int?;

    public static async Task<bool> ItemPostingGroupExistsAsync(IUnitOfWork unitOfWork, Code code, CancellationToken cancellationToken) =>
        await unitOfWork.ScalarAsync(DatabaseRole.Kernel, "SELECT count(*) FROM kernel.item_posting_group WHERE code = @code", new Dictionary<string, object?> { ["code"] = code.Value }, cancellationToken) is long count && count > 0;

    /// <summary>
    /// Lock class 1b (R-LED-08, D-71, P5-19): the company row FOR SHARE, as a posting holds it, before ITEM.CREATE checks the
    /// posting profile; a posting profile change, which takes the row FOR UPDATE, waits for this command or this read waits for
    /// it. False when the company does not exist.
    /// </summary>
    public static async Task<bool> LockCompanyForShareAsync(IUnitOfWork unitOfWork, Guid companyId, CancellationToken cancellationToken) =>
        (await unitOfWork.QueryAsync(DatabaseRole.Kernel, "SELECT id FROM kernel.company WHERE id = @id FOR SHARE", new Dictionary<string, object?> { ["id"] = companyId }, reader => reader.GetGuid(0), cancellationToken)).Count == 1;

    /// <summary>The company a warehouse belongs to, or null when the warehouse does not exist.</summary>
    /// <summary>The warehouse's company and status, or null when it does not exist (the status since milestone 2 step 7, P7-4).</summary>
    public static async Task<(Guid CompanyId, MasterDataStatus Status)?> WarehouseAsync(IUnitOfWork unitOfWork, Guid warehouseId, CancellationToken cancellationToken)
    {
        IReadOnlyList<(Guid CompanyId, MasterDataStatus Status)> rows = await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            "SELECT company_id, status FROM kernel.warehouse WHERE id = @id",
            new Dictionary<string, object?> { ["id"] = warehouseId },
            reader => (reader.GetGuid(0), Enum.Parse<MasterDataStatus>(reader.GetString(1))),
            cancellationToken);
        return rows.Count == 0 ? null : rows[0];
    }

    public static Task InsertItemAsync(IUnitOfWork unitOfWork, ItemView item, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            """
            INSERT INTO kernel.item (id, item_number, description, item_type, base_unit, lot_tracking, net_weight_kg, sales_multiple, min_order_qty, created_at, created_by, updated_at, updated_by, version)
            VALUES (@id, @number, @description, @type, @unit, @lot, @weight, @multiple, @minimum, @now, @by, @now, @by, @version)
            """,
            new Dictionary<string, object?>
            {
                ["id"] = item.Id,
                ["number"] = item.ItemNumber.Value,
                ["description"] = item.Description,
                ["type"] = item.ItemType.ToString(),
                ["unit"] = item.BaseUnit.Value,
                ["lot"] = item.LotTracking.ToString(),
                ["weight"] = item.NetWeightKg,
                ["multiple"] = item.SalesMultiple,
                ["minimum"] = item.MinOrderQty,
                ["now"] = now,
                ["by"] = by.Value,
                ["version"] = item.Version,
            },
            cancellationToken);

    public static Task InsertItemCompanyAsync(IUnitOfWork unitOfWork, Guid itemId, ItemCompanyView row, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            """
            INSERT INTO kernel.item_company (id, item_id, company_id, status, item_posting_group, tax_class, costing_method, sales_allowed, purchase_allowed, default_warehouse_id, created_at, created_by, updated_at, updated_by, version)
            VALUES (@id, @item, @company, @status, @group, @tax, @costing, @sales, @purchase, @warehouse, @now, @by, @now, @by, @version)
            """,
            new Dictionary<string, object?>
            {
                ["id"] = row.Id,
                ["item"] = itemId,
                ["company"] = row.CompanyId,
                ["status"] = row.Status.ToString(),
                ["group"] = row.ItemPostingGroup.Value,
                ["tax"] = row.TaxClass.ToString(),
                ["costing"] = row.CostingMethod.ToString(),
                ["sales"] = row.SalesAllowed,
                ["purchase"] = row.PurchaseAllowed,
                ["warehouse"] = row.DefaultWarehouseId,
                ["now"] = now,
                ["by"] = by.Value,
                ["version"] = row.Version,
            },
            cancellationToken);

    /// <summary>The item with the company's row, by id or by item number; null when the item has no row in that company.</summary>
    public static async Task<ItemView?> FindInCompanyAsync(IUnitOfWork unitOfWork, Guid companyId, Guid? itemId, Code? itemNumber, CancellationToken cancellationToken)
    {
        string condition = itemId is not null ? "i.id = @item" : "i.item_number = @number";
        IReadOnlyList<ItemView> rows = await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            $"""
            SELECT {ItemColumns}, {CompanyColumns}, u.decimals
            FROM kernel.item i
            JOIN kernel.item_company c ON c.item_id = i.id AND c.company_id = @company
            JOIN kernel.unit_of_measure u ON u.code = i.base_unit
            WHERE {condition}
            """,
            new Dictionary<string, object?> { ["company"] = companyId, ["item"] = itemId, ["number"] = itemNumber?.Value },
            Read,
            cancellationToken);
        return rows.Count == 0 ? null : rows[0];
    }

    /// <summary>Quantities read back at the unit's decimals and the net weight without trailing zeros, as the create returned them (D-37).</summary>
    private static ItemView Read(DbDataReader reader)
    {
        int unitDecimals = reader.GetInt32(20);
        return new ItemView(
        reader.GetGuid(0),
        Code.From(reader.GetString(1)),
        reader.GetString(2),
        Enum.Parse<ItemType>(reader.GetString(3)),
        UnitCode.From(reader.GetString(4)),
        Enum.Parse<LotTracking>(reader.GetString(5)),
        reader.IsDBNull(6) ? null : DecimalRounding.Trim(reader.GetDecimal(6)),
        reader.IsDBNull(7) ? null : DecimalRounding.AtScale(reader.GetDecimal(7), unitDecimals),
        reader.IsDBNull(8) ? null : DecimalRounding.AtScale(reader.GetDecimal(8), unitDecimals),
        reader.GetInt64(9),
        new ItemCompanyView(
            reader.GetGuid(10),
            reader.GetGuid(11),
            Enum.Parse<MasterDataStatus>(reader.GetString(12)),
            Code.From(reader.GetString(13)),
            Enum.Parse<TaxClass>(reader.GetString(14)),
            Enum.Parse<CostingMethod>(reader.GetString(15)),
            reader.GetBoolean(16),
            reader.GetBoolean(17),
            reader.IsDBNull(18) ? null : reader.GetGuid(18),
            reader.GetInt64(19)));
    }

    // ---- ItemCompany lifecycle (milestone 2 step 7a) -----------------------------------------------------------------

    private const string ItemCompanyRowColumns = "c.id, c.item_id, c.company_id, c.status, c.item_posting_group, c.tax_class, c.costing_method, c.sales_allowed, c.purchase_allowed, c.default_warehouse_id, c.version";

    /// <summary>One ItemCompany row by its id, in the company when one is given (ITEM_COMPANY.READ and the lifecycle commands, P7-4); else null.</summary>
    public static async Task<ItemCompanyRow?> FindItemCompanyAsync(IUnitOfWork unitOfWork, Guid id, Guid? companyId, CancellationToken cancellationToken)
    {
        string inCompany = companyId is null ? string.Empty : " AND c.company_id = @company";
        IReadOnlyList<ItemCompanyRow> rows = await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            $"SELECT {ItemCompanyRowColumns} FROM kernel.item_company c WHERE c.id = @id{inCompany}",
            new Dictionary<string, object?> { ["id"] = id, ["company"] = companyId },
            reader => new ItemCompanyRow(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetGuid(2),
                Enum.Parse<MasterDataStatus>(reader.GetString(3)),
                Code.From(reader.GetString(4)),
                Enum.Parse<TaxClass>(reader.GetString(5)),
                Enum.Parse<CostingMethod>(reader.GetString(6)),
                reader.GetBoolean(7),
                reader.GetBoolean(8),
                reader.IsDBNull(9) ? null : reader.GetGuid(9),
                reader.GetInt64(10)),
            cancellationToken);
        return rows.Count == 0 ? null : rows[0];
    }

    /// <summary>
    /// Lock class 1 of the ITEM_COMPANY lifecycle commands (P7-1): the plain versioned UPDATE of status and version, never
    /// SELECT ... FOR UPDATE and never a column of a unique or referenced key ((item_id, company_id) is referenced by stock
    /// balances, cost states, inventory entries and document lines), so a posting's foreign-key KEY SHARE passes it.
    /// </summary>
    public static Task<int> UpdateItemCompanyStatusAsync(IUnitOfWork unitOfWork, ItemCompanyRow after, long expectedVersion, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            "UPDATE kernel.item_company SET status = @status, updated_at = @now, updated_by = @by, version = @version WHERE id = @id AND version = @expected",
            new Dictionary<string, object?> { ["id"] = after.Id, ["status"] = after.Status.ToString(), ["version"] = after.Version, ["expected"] = expectedVersion, ["now"] = now, ["by"] = by.Value },
            cancellationToken);

    /// <summary>Lock class 1b of ITEM_COMPANY.BLOCK and DEACTIVATE (P7-1, RR-67): the company row FOR UPDATE, after the row's own versioned update.</summary>
    public static async Task LockCompanyForUpdateAsync(IUnitOfWork unitOfWork, Guid companyId, CancellationToken cancellationToken)
    {
        IReadOnlyList<Guid> locked = await unitOfWork.QueryAsync(DatabaseRole.Kernel, "SELECT id FROM kernel.company WHERE id = @company FOR UPDATE", new Dictionary<string, object?> { ["company"] = companyId }, reader => reader.GetGuid(0), cancellationToken);
        if (locked.Count != 1)
        {
            throw new InvalidOperationException($"Company {companyId} has no row to lock; the ItemCompany row references it.");
        }
    }

    /// <summary>The item type and the row's item posting group, read in a statement after the company row lock (P7-2): what the D-71 check of an activation needs.</summary>
    public static async Task<(ItemType ItemType, Code ItemPostingGroup)> ActivationDataAsync(IUnitOfWork unitOfWork, Guid itemCompanyId, CancellationToken cancellationToken)
    {
        IReadOnlyList<(ItemType, Code)> rows = await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            "SELECT i.item_type, c.item_posting_group FROM kernel.item_company c JOIN kernel.item i ON i.id = c.item_id WHERE c.id = @id",
            new Dictionary<string, object?> { ["id"] = itemCompanyId },
            reader => (Enum.Parse<ItemType>(reader.GetString(0)), Code.From(reader.GetString(1))),
            cancellationToken);
        return rows.Count == 1 ? rows[0] : throw new InvalidOperationException($"ItemCompany row {itemCompanyId} has no row to read after its own update.");
    }
}
