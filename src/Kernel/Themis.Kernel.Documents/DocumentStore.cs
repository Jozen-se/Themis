using System.Data.Common;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.MasterData;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Documents;

/// <summary>A document header as stored, with the reason code of its INVENTORY_ADJUSTMENT or STOCK_STATUS_CHANGE extension or the description of its MANUAL_JOURNAL one, and that extension's version. CreatedBy and UpdatedBy are the creator and the last changer as read (R-SEC-03), null on a row a command builds itself.</summary>
internal sealed record DocumentRow(
    Guid Id,
    Guid CompanyId,
    string DocumentType,
    DocumentStatusCode Status,
    string? DocumentNumber,
    string DraftReference,
    DateOnly DocumentDate,
    DateOnly? PostingDate,
    string Currency,
    Guid? WarehouseId,
    string? ExternalReference,
    DateTimeOffset? PostedAt,
    Guid? PostedBy,
    long Version,
    ReasonCode? ReasonCode,
    long ExtensionVersion,
    string? Reason = null,
    DateTimeOffset? ReversedAt = null,
    Guid? ReversedBy = null,
    DateOnly? ReversalPostingDate = null,
    StockStatusReasonCode? StatusReasonCode = null,
    string? JournalDescription = null,
    Guid? CreatedBy = null,
    Guid? UpdatedBy = null);

/// <summary>An Item line as stored, with its unit's decimals for presentation (D-37).</summary>
internal sealed record DocumentLineRow(
    Guid Id,
    Guid DocumentId,
    int LineNumber,
    LineStatus LineStatus,
    Guid ItemId,
    string Description,
    decimal Quantity,
    string UnitCode,
    decimal QuantityBase,
    Guid WarehouseId,
    StockStatus StockStatus,
    decimal? EnteredUnitCost,
    decimal? UnitCost,
    decimal? CostAmount,
    long Version,
    int UnitDecimals,
    StockStatus? ToStockStatus = null,
    Guid? LotId = null);

/// <summary>What a line takes from its item in the document's company (D-43): the description snapshot, the base unit and its decimals, and the ItemCompany status the draft commands check (milestone 2 step 7, P7-6).</summary>
internal sealed record ItemSnapshot(string Description, string BaseUnit, int UnitDecimals, MasterDataStatus Status);

/// <summary>What the POST guards read of a line's item in the document's company (Specification, INVENTORY_ADJUSTMENT POST): type, lot tracking, status and posting group.</summary>
internal sealed record ItemPostingData(ItemType ItemType, LotTracking LotTracking, MasterDataStatus Status, Code ItemPostingGroup);

/// <summary>
/// Raw SQL on the command's unit of work as themis_kernel (R-DB-01): reads and writes of document headers, lines
/// and the INVENTORY_ADJUSTMENT and STOCK_STATUS_CHANGE extensions, and the reference lookups the draft commands need. The kernel data
/// context stays in Themis.Kernel.Persistence; this capability reaches the tables through the unit of work only
/// (ARCH-08). Nothing here deletes (R-DOC-06).
/// </summary>
internal static class DocumentStore
{
    private const string DocumentColumns = "d.id, d.company_id, d.document_type, d.status, d.document_number, d.draft_reference, d.document_date, d.posting_date, d.currency, d.warehouse_id, d.external_reference, d.posted_at, d.posted_by, d.version, a.reason_code, coalesce(a.version, s.version, m.version), d.reason, d.reversed_at, d.reversed_by, d.reversal_posting_date, s.reason_code, m.description, d.created_by, d.updated_by";
    private const string LineColumns = "l.id, l.document_id, l.line_number, l.line_status, l.item_id, l.description, l.quantity, l.unit_code, l.quantity_base, l.warehouse_id, l.stock_status, l.entered_unit_cost, l.unit_cost, l.cost_amount, l.version, u.decimals, l.to_stock_status, l.lot_id";

    public static async Task<DocumentRow?> FindAsync(IUnitOfWork unitOfWork, Guid id, Guid? companyId, CancellationToken cancellationToken)
    {
        string condition = companyId is null ? "d.id = @id" : "d.id = @id AND d.company_id = @company";
        IReadOnlyList<DocumentRow> rows = await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            $"""
            SELECT {DocumentColumns}
            FROM kernel.document d
            LEFT JOIN kernel.inventory_adjustment a ON a.id = d.id
            LEFT JOIN kernel.stock_status_change s ON s.id = d.id
            LEFT JOIN kernel.manual_journal m ON m.id = d.id
            WHERE {condition}
            """,
            new Dictionary<string, object?> { ["id"] = id, ["company"] = companyId },
            ReadDocument,
            cancellationToken);
        return rows.Count == 0 ? null : rows[0];
    }

    /// <summary>Every Item line of the document (a manual journal's Account lines are read by ManualJournalStore), Cancelled ones included, in line number order.</summary>
    public static Task<IReadOnlyList<DocumentLineRow>> LinesAsync(IUnitOfWork unitOfWork, Guid documentId, CancellationToken cancellationToken) =>
        unitOfWork.QueryAsync(DatabaseRole.Kernel,
            $"""
            SELECT {LineColumns}
            FROM kernel.document_line l
            JOIN kernel.unit_of_measure u ON u.code = l.unit_code
            WHERE l.document_id = @document
            ORDER BY l.line_number
            """,
            new Dictionary<string, object?> { ["document"] = documentId },
            ReadLine,
            cancellationToken);

    /// <summary>The item's description, base unit and the unit's decimals, if the item is set up in the company (its ItemCompany row, D-43); else null.</summary>
    public static async Task<ItemSnapshot?> ItemInCompanyAsync(IUnitOfWork unitOfWork, Guid itemId, Guid companyId, CancellationToken cancellationToken)
    {
        IReadOnlyList<ItemSnapshot> rows = await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            """
            SELECT i.description, i.base_unit, u.decimals, c.status
            FROM kernel.item i
            JOIN kernel.item_company c ON c.item_id = i.id AND c.company_id = @company
            JOIN kernel.unit_of_measure u ON u.code = i.base_unit
            WHERE i.id = @item
            """,
            new Dictionary<string, object?> { ["item"] = itemId, ["company"] = companyId },
            reader => new ItemSnapshot(reader.GetString(0), reader.GetString(1), reader.GetInt32(2), Enum.Parse<MasterDataStatus>(reader.GetString(3))),
            cancellationToken);
        return rows.Count == 0 ? null : rows[0];
    }

    /// <summary>The item's type, lot tracking, company status and posting group, if the item is set up in the company; else null.</summary>
    public static async Task<ItemPostingData?> ItemPostingDataAsync(IUnitOfWork unitOfWork, Guid itemId, Guid companyId, CancellationToken cancellationToken)
    {
        IReadOnlyList<ItemPostingData> rows = await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            """
            SELECT i.item_type, i.lot_tracking, c.status, c.item_posting_group
            FROM kernel.item i
            JOIN kernel.item_company c ON c.item_id = i.id AND c.company_id = @company
            WHERE i.id = @item
            """,
            new Dictionary<string, object?> { ["item"] = itemId, ["company"] = companyId },
            reader => new ItemPostingData(Enum.Parse<ItemType>(reader.GetString(0)), Enum.Parse<LotTracking>(reader.GetString(1)), Enum.Parse<MasterDataStatus>(reader.GetString(2)), Code.From(reader.GetString(3))),
            cancellationToken);
        return rows.Count == 0 ? null : rows[0];
    }

    /// <summary>The item a lot belongs to (D-76), or null when the lot does not exist.</summary>
    public static async Task<Guid?> LotItemAsync(IUnitOfWork unitOfWork, Guid lotId, CancellationToken cancellationToken) =>
        await unitOfWork.ScalarAsync(DatabaseRole.Kernel, "SELECT item_id FROM kernel.lot WHERE id = @id", new Dictionary<string, object?> { ["id"] = lotId }, cancellationToken) as Guid?;

    /// <summary>Lock class 1 of a posting (R-LED-08): the versioned update that increments the version once (R-API-02); 0 rows means the version moved since it was read.</summary>
    public static Task<int> LockForPostingAsync(IUnitOfWork unitOfWork, Guid id, long expectedVersion, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            "UPDATE kernel.document SET version = version + 1, updated_at = @now, updated_by = @by WHERE id = @id AND version = @expected",
            new Dictionary<string, object?> { ["id"] = id, ["expected"] = expectedVersion, ["now"] = now, ["by"] = by.Value },
            cancellationToken);

    /// <summary>The posting's document update: status, number, posted_at and posted_by; the version was taken by the lock (step 8 brief).</summary>
    public static Task MarkPostedAsync(IUnitOfWork unitOfWork, DocumentRow document, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            "UPDATE kernel.document SET status = @status, document_number = @number, posted_at = @postedAt, posted_by = @postedBy, updated_at = @now, updated_by = @by WHERE id = @id",
            new Dictionary<string, object?> { ["id"] = document.Id, ["status"] = document.Status.ToString(), ["number"] = document.DocumentNumber, ["postedAt"] = document.PostedAt, ["postedBy"] = document.PostedBy, ["now"] = now, ["by"] = by.Value },
            cancellationToken);

    /// <summary>The reversal's document update (D-74, P9-1): status, reason and the three reversal fields; the number and the lines stay, and the version was taken by the lock.</summary>
    public static Task MarkReversedAsync(IUnitOfWork unitOfWork, DocumentRow document, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            "UPDATE kernel.document SET status = @status, reason = @reason, reversed_at = @reversedAt, reversed_by = @reversedBy, reversal_posting_date = @reversalDate, updated_at = @now, updated_by = @by WHERE id = @id",
            new Dictionary<string, object?> { ["id"] = document.Id, ["status"] = document.Status.ToString(), ["reason"] = document.Reason, ["reversedAt"] = document.ReversedAt, ["reversedBy"] = document.ReversedBy, ["reversalDate"] = document.ReversalPostingDate, ["now"] = now, ["by"] = by.Value },
            cancellationToken);

    /// <summary>The posting's line update: unit cost and cost amount as on the inventory entry (R-DOC-05), the version advanced.</summary>
    public static Task SetLineCostAsync(IUnitOfWork unitOfWork, DocumentLineRow line, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            "UPDATE kernel.document_line SET unit_cost = @unitCost, cost_amount = @costAmount, updated_at = @now, updated_by = @by, version = @version WHERE id = @id",
            new Dictionary<string, object?> { ["id"] = line.Id, ["unitCost"] = line.UnitCost, ["costAmount"] = line.CostAmount, ["now"] = now, ["by"] = by.Value, ["version"] = line.Version },
            cancellationToken);

    /// <summary>The number of a module's document numbered on create (P31-6), on the row this transaction inserted.</summary>
    public static Task SetNumberAsync(IUnitOfWork unitOfWork, Guid id, string number, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            "UPDATE kernel.document SET document_number = @number WHERE id = @id",
            new Dictionary<string, object?> { ["id"] = id, ["number"] = number },
            cancellationToken);

    /// <summary>Lock class 1a (R-LED-08, D-82): the row of the source document a module's command claims.</summary>
    public static Task LockDocumentAsync(IUnitOfWork unitOfWork, Guid id, CancellationToken cancellationToken) =>
        unitOfWork.ScalarAsync(DatabaseRole.Kernel, "SELECT id FROM kernel.document WHERE id = @id FOR UPDATE", new Dictionary<string, object?> { ["id"] = id }, cancellationToken);

    /// <summary>Lock class 1a, after <see cref="LockDocumentAsync"/>: the claimed lines of that document, in one statement in id order.</summary>
    public static Task LockLinesAsync(IUnitOfWork unitOfWork, Guid documentId, IReadOnlyCollection<Guid> lineIds, CancellationToken cancellationToken) =>
        unitOfWork.QueryAsync(DatabaseRole.Kernel,
            "SELECT id FROM kernel.document_line WHERE document_id = @document AND id = ANY(@ids) ORDER BY id FOR UPDATE",
            new Dictionary<string, object?> { ["document"] = documentId, ["ids"] = lineIds.ToArray() },
            reader => reader.GetGuid(0),
            cancellationToken);

    /// <summary>The company a warehouse belongs to, or null when the warehouse does not exist.</summary>
    /// <summary>The warehouse's company and status, or null when it does not exist (the status since milestone 2 step 7, P7-6).</summary>
    public static async Task<(Guid CompanyId, MasterDataStatus Status)?> WarehouseAsync(IUnitOfWork unitOfWork, Guid warehouseId, CancellationToken cancellationToken)
    {
        IReadOnlyList<(Guid CompanyId, MasterDataStatus Status)> rows = await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            "SELECT company_id, status FROM kernel.warehouse WHERE id = @id",
            new Dictionary<string, object?> { ["id"] = warehouseId },
            reader => (reader.GetGuid(0), Enum.Parse<MasterDataStatus>(reader.GetString(1))),
            cancellationToken);
        return rows.Count == 0 ? null : rows[0];
    }

    public static Task InsertDocumentAsync(IUnitOfWork unitOfWork, DocumentRow document, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            """
            INSERT INTO kernel.document (id, company_id, document_type, status, document_number, draft_reference, document_date, posting_date, currency, warehouse_id, external_reference, created_at, created_by, updated_at, updated_by, version)
            VALUES (@id, @company, @type, @status, @number, @reference, @date, @postingDate, @currency, @warehouse, @external, @now, @by, @now, @by, @version)
            """,
            new Dictionary<string, object?>
            {
                ["id"] = document.Id,
                ["company"] = document.CompanyId,
                ["type"] = document.DocumentType,
                ["status"] = document.Status.ToString(),
                ["number"] = document.DocumentNumber,
                ["reference"] = document.DraftReference,
                ["date"] = document.DocumentDate,
                ["postingDate"] = document.PostingDate,
                ["currency"] = document.Currency,
                ["warehouse"] = document.WarehouseId,
                ["external"] = document.ExternalReference,
                ["now"] = now,
                ["by"] = by.Value,
                ["version"] = document.Version,
            },
            cancellationToken);

    public static Task InsertInventoryAdjustmentAsync(IUnitOfWork unitOfWork, DocumentRow document, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            """
            INSERT INTO kernel.inventory_adjustment (id, company_id, reason_code, created_at, created_by, updated_at, updated_by, version)
            VALUES (@id, @company, @reason, @now, @by, @now, @by, @version)
            """,
            new Dictionary<string, object?>
            {
                ["id"] = document.Id,
                ["company"] = document.CompanyId,
                ["reason"] = document.ReasonCode?.ToString(),
                ["now"] = now,
                ["by"] = by.Value,
                ["version"] = document.ExtensionVersion,
            },
            cancellationToken);

    public static Task InsertStockStatusChangeAsync(IUnitOfWork unitOfWork, DocumentRow document, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            """
            INSERT INTO kernel.stock_status_change (id, company_id, reason_code, created_at, created_by, updated_at, updated_by, version)
            VALUES (@id, @company, @reason, @now, @by, @now, @by, @version)
            """,
            new Dictionary<string, object?>
            {
                ["id"] = document.Id,
                ["company"] = document.CompanyId,
                ["reason"] = document.StatusReasonCode?.ToString(),
                ["now"] = now,
                ["by"] = by.Value,
                ["version"] = document.ExtensionVersion,
            },
            cancellationToken);

    public static Task UpdateStockStatusChangeAsync(IUnitOfWork unitOfWork, DocumentRow document, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            "UPDATE kernel.stock_status_change SET reason_code = @reason, updated_at = @now, updated_by = @by, version = @version WHERE id = @id",
            new Dictionary<string, object?> { ["id"] = document.Id, ["reason"] = document.StatusReasonCode?.ToString(), ["now"] = now, ["by"] = by.Value, ["version"] = document.ExtensionVersion },
            cancellationToken);

    public static Task InsertLineAsync(IUnitOfWork unitOfWork, Guid companyId, DocumentLineRow line, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            """
            INSERT INTO kernel.document_line (id, company_id, document_id, line_number, line_type, item_id, description, quantity, unit_code, quantity_base, warehouse_id, lot_id, stock_status, to_stock_status, entered_unit_cost, unit_cost, cost_amount, line_status, created_at, created_by, updated_at, updated_by, version)
            VALUES (@id, @company, @document, @number, @lineType, @item, @description, @quantity, @unit, @quantityBase, @warehouse, @lot, @stockStatus, @toStockStatus, @enteredCost, @unitCost, @costAmount, @status, @now, @by, @now, @by, @version)
            """,
            LineParameters(line, now, by, new Dictionary<string, object?> { ["company"] = companyId, ["document"] = line.DocumentId, ["lineType"] = DocumentLineType.Item.ToString() }),
            cancellationToken);

    /// <summary>The versioned update of the header (R-API-02, lock class 1 of R-LED-08): 0 rows means the version moved since it was read.</summary>
    public static Task<int> UpdateDocumentAsync(IUnitOfWork unitOfWork, DocumentRow document, long expectedVersion, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            """
            UPDATE kernel.document
            SET status = @status, document_date = @date, posting_date = @postingDate, warehouse_id = @warehouse, external_reference = @external, updated_at = @now, updated_by = @by, version = @version
            WHERE id = @id AND version = @expected
            """,
            new Dictionary<string, object?>
            {
                ["id"] = document.Id,
                ["status"] = document.Status.ToString(),
                ["date"] = document.DocumentDate,
                ["postingDate"] = document.PostingDate,
                ["warehouse"] = document.WarehouseId,
                ["external"] = document.ExternalReference,
                ["now"] = now,
                ["by"] = by.Value,
                ["version"] = document.Version,
                ["expected"] = expectedVersion,
            },
            cancellationToken);

    public static Task UpdateInventoryAdjustmentAsync(IUnitOfWork unitOfWork, DocumentRow document, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            "UPDATE kernel.inventory_adjustment SET reason_code = @reason, updated_at = @now, updated_by = @by, version = @version WHERE id = @id",
            new Dictionary<string, object?> { ["id"] = document.Id, ["reason"] = document.ReasonCode?.ToString(), ["now"] = now, ["by"] = by.Value, ["version"] = document.ExtensionVersion },
            cancellationToken);

    public static Task UpdateLineAsync(IUnitOfWork unitOfWork, DocumentLineRow line, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            """
            UPDATE kernel.document_line
            SET item_id = @item, description = @description, quantity = @quantity, unit_code = @unit, quantity_base = @quantityBase, warehouse_id = @warehouse, lot_id = @lot, stock_status = @stockStatus, to_stock_status = @toStockStatus, entered_unit_cost = @enteredCost, unit_cost = @unitCost, cost_amount = @costAmount, line_status = @status, updated_at = @now, updated_by = @by, version = @version
            WHERE id = @id
            """,
            LineParameters(line, now, by, []),
            cancellationToken);

    private static Dictionary<string, object?> LineParameters(DocumentLineRow line, DateTimeOffset now, UserId by, Dictionary<string, object?> parameters)
    {
        parameters["id"] = line.Id;
        parameters["number"] = line.LineNumber;
        parameters["item"] = line.ItemId;
        parameters["description"] = line.Description;
        parameters["quantity"] = line.Quantity;
        parameters["unit"] = line.UnitCode;
        parameters["quantityBase"] = line.QuantityBase;
        parameters["warehouse"] = line.WarehouseId;
        parameters["lot"] = line.LotId;
        parameters["stockStatus"] = line.StockStatus.ToString();
        parameters["toStockStatus"] = line.ToStockStatus?.ToString();
        parameters["enteredCost"] = line.EnteredUnitCost;
        parameters["unitCost"] = line.UnitCost;
        parameters["costAmount"] = line.CostAmount;
        parameters["status"] = line.LineStatus.ToString();
        parameters["now"] = now;
        parameters["by"] = by.Value;
        parameters["version"] = line.Version;
        return parameters;
    }

    private static DocumentRow ReadDocument(DbDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetGuid(1),
        reader.GetString(2),
        DocumentStatusCode.From(reader.GetString(3)),
        reader.IsDBNull(4) ? null : reader.GetString(4),
        reader.GetString(5),
        reader.GetFieldValue<DateOnly>(6),
        reader.IsDBNull(7) ? null : reader.GetFieldValue<DateOnly>(7),
        reader.GetString(8),
        reader.IsDBNull(9) ? null : reader.GetGuid(9),
        reader.IsDBNull(10) ? null : reader.GetString(10),
        reader.IsDBNull(11) ? null : reader.GetFieldValue<DateTimeOffset>(11),
        reader.IsDBNull(12) ? null : reader.GetGuid(12),
        reader.GetInt64(13),
        reader.IsDBNull(14) ? null : Enum.Parse<ReasonCode>(reader.GetString(14)),
        reader.IsDBNull(15) ? 0 : reader.GetInt64(15),
        reader.IsDBNull(16) ? null : reader.GetString(16),
        reader.IsDBNull(17) ? null : reader.GetFieldValue<DateTimeOffset>(17),
        reader.IsDBNull(18) ? null : reader.GetGuid(18),
        reader.IsDBNull(19) ? null : reader.GetFieldValue<DateOnly>(19),
        reader.IsDBNull(20) ? null : Enum.Parse<StockStatusReasonCode>(reader.GetString(20)),
        reader.IsDBNull(21) ? null : reader.GetString(21),
        reader.GetGuid(22),
        reader.GetGuid(23));

    /// <summary>Quantities read back at the unit's decimals, costs without trailing zeros (D-37).</summary>
    private static DocumentLineRow ReadLine(DbDataReader reader)
    {
        int decimals = reader.GetInt32(15);
        return new DocumentLineRow(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.GetInt32(2),
            Enum.Parse<LineStatus>(reader.GetString(3)),
            reader.GetGuid(4),
            reader.GetString(5),
            DecimalRounding.AtScale(reader.GetDecimal(6), decimals),
            reader.GetString(7),
            DecimalRounding.AtScale(reader.GetDecimal(8), decimals),
            reader.GetGuid(9),
            Enum.Parse<StockStatus>(reader.GetString(10)),
            reader.IsDBNull(11) ? null : DecimalRounding.Trim(reader.GetDecimal(11)),
            reader.IsDBNull(12) ? null : DecimalRounding.Trim(reader.GetDecimal(12)),
            reader.IsDBNull(13) ? null : DecimalRounding.Trim(reader.GetDecimal(13)),
            reader.GetInt64(14),
            decimals,
            reader.IsDBNull(16) ? null : Enum.Parse<StockStatus>(reader.GetString(16)),
            reader.IsDBNull(17) ? null : reader.GetGuid(17));
    }
}
