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
    private const string CompanyColumns = "c.id, c.company_id, c.status, c.item_posting_group, c.tax_class, c.costing_method, c.sales_allowed, c.purchase_allowed, c.default_warehouse_id, c.default_purchase_unit, c.reorder_point, c.reorder_quantity, c.safety_stock, c.lead_time_days, c.preferred_supplier_role_id, c.version";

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
            INSERT INTO kernel.item_company (id, item_id, company_id, status, item_posting_group, tax_class, costing_method, sales_allowed, purchase_allowed, default_warehouse_id, default_purchase_unit, reorder_point, reorder_quantity, safety_stock, lead_time_days, preferred_supplier_role_id, created_at, created_by, updated_at, updated_by, version)
            VALUES (@id, @item, @company, @status, @group, @tax, @costing, @sales, @purchase, @warehouse, @purchaseUnit::text, @reorderPoint::numeric, @reorderQuantity::numeric, @safetyStock::numeric, @leadTime::integer, @supplier::uuid, @now, @by, @now, @by, @version)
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
                ["purchaseUnit"] = row.DefaultPurchaseUnit?.Value,
                ["reorderPoint"] = row.ReorderPoint,
                ["reorderQuantity"] = row.ReorderQuantity,
                ["safetyStock"] = row.SafetyStock,
                ["leadTime"] = row.LeadTimeDays,
                ["supplier"] = row.PreferredSupplierRoleId,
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
        int unitDecimals = reader.GetInt32(26);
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
            reader.IsDBNull(19) ? null : UnitCode.From(reader.GetString(19)),
            Quantity(reader, 20, unitDecimals),
            Quantity(reader, 21, unitDecimals),
            Quantity(reader, 22, unitDecimals),
            reader.IsDBNull(23) ? null : reader.GetInt32(23),
            reader.IsDBNull(24) ? null : reader.GetGuid(24),
            reader.GetInt64(25)));
    }

    private static decimal? Quantity(DbDataReader reader, int column, int unitDecimals) =>
        reader.IsDBNull(column) ? null : DecimalRounding.AtScale(reader.GetDecimal(column), unitDecimals);

    // ---- ItemCompany lifecycle (milestone 2 step 7a) -----------------------------------------------------------------

    private const string ItemCompanyRowColumns = "c.id, c.item_id, c.company_id, c.status, c.item_posting_group, c.tax_class, c.costing_method, c.sales_allowed, c.purchase_allowed, c.default_warehouse_id, c.default_purchase_unit, c.reorder_point, c.reorder_quantity, c.safety_stock, c.lead_time_days, c.preferred_supplier_role_id, c.version";

    /// <summary>One ItemCompany row by its id, in the company when one is given (ITEM_COMPANY.READ and the lifecycle commands, P7-4); else null.</summary>
    public static async Task<ItemCompanyRow?> FindItemCompanyAsync(IUnitOfWork unitOfWork, Guid id, Guid? companyId, CancellationToken cancellationToken)
    {
        string inCompany = companyId is null ? string.Empty : " AND c.company_id = @company";
        IReadOnlyList<ItemCompanyRow> rows = await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            $"SELECT {ItemCompanyRowColumns}, u.decimals FROM kernel.item_company c JOIN kernel.item i ON i.id = c.item_id JOIN kernel.unit_of_measure u ON u.code = i.base_unit WHERE c.id = @id{inCompany}",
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
                reader.IsDBNull(10) ? null : UnitCode.From(reader.GetString(10)),
                Quantity(reader, 11, reader.GetInt32(17)),
                Quantity(reader, 12, reader.GetInt32(17)),
                Quantity(reader, 13, reader.GetInt32(17)),
                reader.IsDBNull(14) ? null : reader.GetInt32(14),
                reader.IsDBNull(15) ? null : reader.GetGuid(15),
                reader.GetInt64(16)),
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

    // ---- ITEM.UPDATE and ITEM_COMPANY.CREATE and UPDATE (milestone 2 step 7b) ---------------------------------------

    /// <summary>The installation-wide item by its id, quantities at its base unit's decimals as ITEM.CREATE returns them (D-37); else null.</summary>
    public static async Task<ItemRecord?> FindItemAsync(IUnitOfWork unitOfWork, Guid id, CancellationToken cancellationToken)
    {
        IReadOnlyList<ItemRecord> rows = await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            $"SELECT {ItemColumns}, u.decimals FROM kernel.item i JOIN kernel.unit_of_measure u ON u.code = i.base_unit WHERE i.id = @id",
            new Dictionary<string, object?> { ["id"] = id },
            reader =>
            {
                int unitDecimals = reader.GetInt32(10);
                return new ItemRecord(
                    reader.GetGuid(0),
                    Code.From(reader.GetString(1)),
                    reader.GetString(2),
                    Enum.Parse<ItemType>(reader.GetString(3)),
                    UnitCode.From(reader.GetString(4)),
                    Enum.Parse<LotTracking>(reader.GetString(5)),
                    reader.IsDBNull(6) ? null : DecimalRounding.Trim(reader.GetDecimal(6)),
                    reader.IsDBNull(7) ? null : DecimalRounding.AtScale(reader.GetDecimal(7), unitDecimals),
                    reader.IsDBNull(8) ? null : DecimalRounding.AtScale(reader.GetDecimal(8), unitDecimals),
                    reader.GetInt64(9));
            },
            cancellationToken);
        return rows.Count == 0 ? null : rows[0];
    }

    /// <summary>
    /// Lock class 1 of ITEM.UPDATE (P7-1, P7-3, D-72): the plain versioned UPDATE of the item's changeable columns, never
    /// SELECT ... FOR UPDATE and never the item number (unique) or the id (referenced), so a posting's foreign-key KEY SHARE on
    /// the item passes it while ITEM_COMPANY.CREATE's FOR SHARE waits for it. 0 rows means a change since the read.
    /// </summary>
    public static Task<int> UpdateItemAsync(IUnitOfWork unitOfWork, ItemRecord after, long expectedVersion, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            """
            UPDATE kernel.item
            SET description = @description, item_type = @type, base_unit = @unit, lot_tracking = @lot, net_weight_kg = @weight, sales_multiple = @multiple,
                min_order_qty = @minimum, updated_at = @now, updated_by = @by, version = @version
            WHERE id = @id AND version = @expected
            """,
            new Dictionary<string, object?>
            {
                ["id"] = after.Id,
                ["description"] = after.Description,
                ["type"] = after.ItemType.ToString(),
                ["unit"] = after.BaseUnit.Value,
                ["lot"] = after.LotTracking.ToString(),
                ["weight"] = after.NetWeightKg,
                ["multiple"] = after.SalesMultiple,
                ["minimum"] = after.MinOrderQty,
                ["now"] = now,
                ["by"] = by.Value,
                ["version"] = after.Version,
                ["expected"] = expectedVersion,
            },
            cancellationToken);

    /// <summary>
    /// Lock class 1b of an ITEM.UPDATE that changes item_type, base_unit or lot_tracking (P7-3, D-72): the item's ItemCompany set,
    /// read after the item's own versioned update, and those companies' rows FOR UPDATE in one statement ordered by id, so a
    /// posting holding a company FOR SHARE commits first and a later one reads the new attributes after its own company lock.
    /// Returns the locked company ids.
    /// </summary>
    public static Task<IReadOnlyList<Guid>> LockItemCompaniesForUpdateAsync(IUnitOfWork unitOfWork, Guid itemId, CancellationToken cancellationToken) =>
        unitOfWork.QueryAsync(DatabaseRole.Kernel,
            "SELECT co.id FROM kernel.company co WHERE co.id IN (SELECT c.company_id FROM kernel.item_company c WHERE c.item_id = @item) ORDER BY co.id FOR UPDATE OF co",
            new Dictionary<string, object?> { ["item"] = itemId },
            reader => reader.GetGuid(0),
            cancellationToken);

    /// <summary>R-MD-06 (D-72): whether the item has an inventory entry in any company, read in a statement after the company row locks.</summary>
    public static async Task<bool> HasInventoryEntriesAsync(IUnitOfWork unitOfWork, Guid itemId, CancellationToken cancellationToken) =>
        await unitOfWork.ScalarAsync(DatabaseRole.Kernel, "SELECT EXISTS (SELECT 1 FROM kernel.inventory_entry WHERE item_id = @item)", new Dictionary<string, object?> { ["item"] = itemId }, cancellationToken) is true;

    /// <summary>The companies and groups of the item's Active ItemCompany rows, read in a statement after the company row locks (P7-3, D-72), in company id order.</summary>
    public static Task<IReadOnlyList<(Guid CompanyId, Code ItemPostingGroup)>> ActiveRowsAsync(IUnitOfWork unitOfWork, Guid itemId, CancellationToken cancellationToken) =>
        unitOfWork.QueryAsync(DatabaseRole.Kernel,
            "SELECT c.company_id, c.item_posting_group FROM kernel.item_company c WHERE c.item_id = @item AND c.status = 'Active' ORDER BY c.company_id",
            new Dictionary<string, object?> { ["item"] = itemId },
            reader => (reader.GetGuid(0), Code.From(reader.GetString(1))),
            cancellationToken);

    /// <summary>
    /// Lock class 1 of ITEM_COMPANY.CREATE (P7-3, D-72): the item row FOR SHARE before the insert and the company row lock, so a
    /// concurrent ITEM.UPDATE's versioned update and this command wait for each other and the order is item, then company, for
    /// both. False when the item does not exist.
    /// </summary>
    public static async Task<bool> LockItemForShareAsync(IUnitOfWork unitOfWork, Guid itemId, CancellationToken cancellationToken) =>
        (await unitOfWork.QueryAsync(DatabaseRole.Kernel, "SELECT id FROM kernel.item WHERE id = @id FOR SHARE", new Dictionary<string, object?> { ["id"] = itemId }, reader => reader.GetGuid(0), cancellationToken)).Count == 1;

    /// <summary>
    /// The item's base unit and its decimals. Read in a statement after <see cref="LockItemForShareAsync"/>, it holds until the command
    /// commits, because an ITEM.UPDATE of the base unit waits for that lock (R-MD-06, D-86).
    /// </summary>
    public static async Task<(UnitCode Unit, int Decimals)> BaseUnitAsync(IUnitOfWork unitOfWork, Guid itemId, CancellationToken cancellationToken)
    {
        IReadOnlyList<(UnitCode, int)> rows = await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            "SELECT i.base_unit, u.decimals FROM kernel.item i JOIN kernel.unit_of_measure u ON u.code = i.base_unit WHERE i.id = @id",
            new Dictionary<string, object?> { ["id"] = itemId },
            reader => (UnitCode.From(reader.GetString(0)), reader.GetInt32(1)),
            cancellationToken);
        return rows.Count == 1 ? rows[0] : throw new InvalidOperationException($"Item {itemId} has no row to read after its own lock.");
    }

    /// <summary>
    /// R-MD-06 (D-86): the codes of the companies whose ItemCompany row of the item, in any status, holds a quantity in the base unit; 0 is a
    /// quantity too. ITEM.UPDATE reads them in a statement after its own versioned update and locks none of them: a command that sets
    /// one holds the item row FOR SHARE.
    /// </summary>
    public static Task<IReadOnlyList<string>> CompaniesWithQuantitiesAsync(IUnitOfWork unitOfWork, Guid itemId, CancellationToken cancellationToken) =>
        unitOfWork.QueryAsync(DatabaseRole.Kernel,
            """
            SELECT co.code FROM kernel.item_company c JOIN kernel.company co ON co.id = c.company_id
            WHERE c.item_id = @item AND (c.reorder_point IS NOT NULL OR c.reorder_quantity IS NOT NULL OR c.safety_stock IS NOT NULL)
            ORDER BY co.code
            """,
            new Dictionary<string, object?> { ["item"] = itemId },
            reader => reader.GetString(0),
            cancellationToken);

    /// <summary>Whether the company exists; a company is never deleted (R-MD-03), so the answer holds without a lock.</summary>
    public static async Task<bool> CompanyExistsAsync(IUnitOfWork unitOfWork, Guid companyId, CancellationToken cancellationToken) =>
        await unitOfWork.ScalarAsync(DatabaseRole.Kernel, "SELECT count(*) FROM kernel.company WHERE id = @id", new Dictionary<string, object?> { ["id"] = companyId }, cancellationToken) is long count && count > 0;

    /// <summary>R-MD-05: whether the item already has a row in the company, whatever its status.</summary>
    public static async Task<bool> ItemCompanyExistsAsync(IUnitOfWork unitOfWork, Guid itemId, Guid companyId, CancellationToken cancellationToken) =>
        await unitOfWork.ScalarAsync(DatabaseRole.Kernel, "SELECT count(*) FROM kernel.item_company WHERE item_id = @item AND company_id = @company", new Dictionary<string, object?> { ["item"] = itemId, ["company"] = companyId }, cancellationToken) is long count && count > 0;

    /// <summary>
    /// D-88 (P33-9): the type and status of a PartyRole of the company, or null when the company has no such role. A plain read without a
    /// lock, as the default warehouse has; row-level security hides a role of another company as well (D-79).
    /// </summary>
    public static async Task<(string RoleType, MasterDataStatus Status)?> PartyRoleAsync(IUnitOfWork unitOfWork, Guid roleId, Guid companyId, CancellationToken cancellationToken)
    {
        IReadOnlyList<(string RoleType, MasterDataStatus Status)> rows = await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            "SELECT role_type, status FROM kernel.party_role WHERE id = @id AND company_id = @company",
            new Dictionary<string, object?> { ["id"] = roleId, ["company"] = companyId },
            reader => (reader.GetString(0), Enum.Parse<MasterDataStatus>(reader.GetString(1))),
            cancellationToken);
        return rows.Count == 0 ? null : rows[0];
    }

    /// <summary>
    /// Lock class 1 of ITEM_COMPANY.UPDATE (P7-1, P7-4): the plain versioned UPDATE of the row's changeable columns, never
    /// SELECT ... FOR UPDATE and never item_id or company_id (the referenced key), so a posting's foreign-key KEY SHARE passes it.
    /// </summary>
    public static Task<int> UpdateItemCompanyAsync(IUnitOfWork unitOfWork, ItemCompanyRow after, long expectedVersion, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            """
            UPDATE kernel.item_company
            SET item_posting_group = @group, tax_class = @tax, sales_allowed = @sales, purchase_allowed = @purchase, default_warehouse_id = @warehouse,
                default_purchase_unit = @purchaseUnit::text, reorder_point = @reorderPoint::numeric, reorder_quantity = @reorderQuantity::numeric, safety_stock = @safetyStock::numeric, lead_time_days = @leadTime::integer,
                preferred_supplier_role_id = @supplier::uuid,
                updated_at = @now, updated_by = @by, version = @version
            WHERE id = @id AND version = @expected
            """,
            new Dictionary<string, object?>
            {
                ["id"] = after.Id,
                ["group"] = after.ItemPostingGroup.Value,
                ["tax"] = after.TaxClass.ToString(),
                ["sales"] = after.SalesAllowed,
                ["purchase"] = after.PurchaseAllowed,
                ["warehouse"] = after.DefaultWarehouseId,
                ["purchaseUnit"] = after.DefaultPurchaseUnit?.Value,
                ["reorderPoint"] = after.ReorderPoint,
                ["reorderQuantity"] = after.ReorderQuantity,
                ["safetyStock"] = after.SafetyStock,
                ["leadTime"] = after.LeadTimeDays,
                ["supplier"] = after.PreferredSupplierRoleId,
                ["now"] = now,
                ["by"] = by.Value,
                ["version"] = after.Version,
                ["expected"] = expectedVersion,
            },
            cancellationToken);
}
