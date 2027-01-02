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
    Guid? UpdatedBy = null,
    Guid? PartyRoleId = null,
    decimal? ExchangeRate = null,
    string? PartyAddressSnapshot = null,
    string? BillToSnapshot = null,
    string? ShipToSnapshot = null);

/// <summary>An Item line as stored, with the decimals of the unit its base quantity is in, for presentation (D-37). The last five are a module's (C-22): the price fields, and the two a transition derives.</summary>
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
    Guid? LotId = null,
    decimal? UnitPrice = null,
    decimal? PriceUnitQty = null,
    decimal? DiscountPct = null,
    decimal? LineNetAmount = null,
    decimal? OpenQuantityBase = null);

/// <summary>A pack unit of an item as a line uses it (S5-3): its factor, and the decimals of the unit of measure with its code, or null for a pack code that is none.</summary>
internal sealed record PackUnit(decimal FactorToBase, int? Decimals);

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
    private const string DocumentColumns = "d.id, d.company_id, d.document_type, d.status, d.document_number, d.draft_reference, d.document_date, d.posting_date, d.currency, d.warehouse_id, d.external_reference, d.posted_at, d.posted_by, d.version, a.reason_code, coalesce(a.version, s.version, m.version), d.reason, d.reversed_at, d.reversed_by, d.reversal_posting_date, s.reason_code, m.description, d.created_by, d.updated_by, d.party_role_id, d.exchange_rate, d.party_address_snapshot, d.bill_to_snapshot, d.ship_to_snapshot";
    private const string LineColumns = "l.id, l.document_id, l.line_number, l.line_status, l.item_id, l.description, l.quantity, l.unit_code, l.quantity_base, l.warehouse_id, l.stock_status, l.entered_unit_cost, l.unit_cost, l.cost_amount, l.version, u.decimals, l.to_stock_status, l.lot_id, CASE WHEN p.id IS NULL THEN coalesce(u.decimals, b.decimals) ELSE b.decimals END, l.unit_price, l.price_unit_qty, l.discount_pct, l.line_net_amount, l.open_quantity_base";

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

    /// <summary>A page of the documents of one type in a company, in id order, without their lines; the caller asks for one row more than it returns.</summary>
    public static Task<IReadOnlyList<DocumentRow>> ListAsync(IUnitOfWork unitOfWork, string documentType, Guid companyId, IReadOnlyCollection<DocumentStatusCode>? statuses, Guid? partyRoleId, Guid? after, int limit, CancellationToken cancellationToken)
    {
        string inStatus = statuses is null ? string.Empty : " AND d.status = ANY(@statuses)";
        string ofRole = partyRoleId is null ? string.Empty : " AND d.party_role_id = @role";
        string afterId = after is null ? string.Empty : " AND d.id > @after";
        return unitOfWork.QueryAsync(DatabaseRole.Kernel,
            $"""
            SELECT {DocumentColumns}
            FROM kernel.document d
            LEFT JOIN kernel.inventory_adjustment a ON a.id = d.id
            LEFT JOIN kernel.stock_status_change s ON s.id = d.id
            LEFT JOIN kernel.manual_journal m ON m.id = d.id
            WHERE d.company_id = @company AND d.document_type = @type{inStatus}{ofRole}{afterId}
            ORDER BY d.id
            LIMIT @limit
            """,
            new Dictionary<string, object?> { ["company"] = companyId, ["type"] = documentType, ["statuses"] = statuses?.Select(status => status.Value).ToArray(), ["role"] = partyRoleId, ["after"] = after, ["limit"] = limit },
            ReadDocument,
            cancellationToken);
    }

    /// <summary>
    /// Every Item line of the document (a manual journal's Account lines are read by ManualJournalStore), Cancelled ones included, in line number
    /// order. A line in a pack unit has a unit code that need not be a unit of measure (S5-3), so that table is joined for its decimals only and
    /// leaves no line out.
    /// </summary>
    public static Task<IReadOnlyList<DocumentLineRow>> LinesAsync(IUnitOfWork unitOfWork, Guid documentId, CancellationToken cancellationToken) =>
        unitOfWork.QueryAsync(DatabaseRole.Kernel,
            $"""
            SELECT {LineColumns}
            FROM kernel.document_line l
            JOIN kernel.item i ON i.id = l.item_id
            JOIN kernel.unit_of_measure b ON b.code = i.base_unit
            LEFT JOIN kernel.unit_of_measure u ON u.code = l.unit_code
            LEFT JOIN kernel.item_unit p ON p.item_id = l.item_id AND p.unit_code = l.unit_code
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

    /// <summary>The item's pack unit with the code and the purpose (S5-3, R-UOM-01), or null when it has none.</summary>
    public static async Task<PackUnit?> PackUnitAsync(IUnitOfWork unitOfWork, Guid itemId, UnitCode unit, ItemUnitPurpose purpose, CancellationToken cancellationToken)
    {
        IReadOnlyList<PackUnit> rows = await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            """
            SELECT p.factor_to_base, u.decimals
            FROM kernel.item_unit p
            LEFT JOIN kernel.unit_of_measure u ON u.code = p.unit_code
            WHERE p.item_id = @item AND p.unit_code = @unit AND CASE WHEN @purchase THEN p.for_purchase ELSE p.for_sales END
            """,
            new Dictionary<string, object?> { ["item"] = itemId, ["unit"] = unit.Value, ["purchase"] = purpose == ItemUnitPurpose.Purchase },
            reader => new PackUnit(reader.GetDecimal(0), reader.IsDBNull(1) ? null : reader.GetInt32(1)),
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

    /// <summary>The post of a module's document (D-91, S6-3) in one versioned update (R-API-02) of a row this transaction holds: status, number, posting date, exchange rate, posted_at and posted_by.</summary>
    public static Task<int> PostDocumentAsync(IUnitOfWork unitOfWork, DocumentRow document, long expectedVersion, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            """
            UPDATE kernel.document
            SET status = @status, document_number = @number, posting_date = @postingDate, exchange_rate = @rate, posted_at = @postedAt, posted_by = @postedBy, updated_at = @now, updated_by = @by, version = @version
            WHERE id = @id AND version = @expected
            """,
            new Dictionary<string, object?> { ["id"] = document.Id, ["status"] = document.Status.ToString(), ["number"] = document.DocumentNumber, ["postingDate"] = document.PostingDate, ["rate"] = document.ExchangeRate, ["postedAt"] = document.PostedAt, ["postedBy"] = document.PostedBy, ["now"] = now, ["by"] = by.Value, ["version"] = document.Version, ["expected"] = expectedVersion },
            cancellationToken);

    /// <summary>The reversal of a module's document (D-91) in one versioned update (R-API-02) of a row this transaction holds: status, reason and the three reversal fields; number, posting date and lines stay.</summary>
    public static Task<int> ReverseDocumentAsync(IUnitOfWork unitOfWork, DocumentRow document, long expectedVersion, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            """
            UPDATE kernel.document
            SET status = @status, reason = @reason, reversed_at = @reversedAt, reversed_by = @reversedBy, reversal_posting_date = @reversalDate, updated_at = @now, updated_by = @by, version = @version
            WHERE id = @id AND version = @expected
            """,
            new Dictionary<string, object?> { ["id"] = document.Id, ["status"] = document.Status.ToString(), ["reason"] = document.Reason, ["reversedAt"] = document.ReversedAt, ["reversedBy"] = document.ReversedBy, ["reversalDate"] = document.ReversalPostingDate, ["now"] = now, ["by"] = by.Value, ["version"] = document.Version, ["expected"] = expectedVersion },
            cancellationToken);

    /// <summary>The statuses of those of the documents that exist with the type.</summary>
    public static async Task<IReadOnlyDictionary<Guid, DocumentStatusCode>> StatusesAsync(IUnitOfWork unitOfWork, string documentType, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) =>
        (await unitOfWork.QueryAsync(DatabaseRole.Kernel, "SELECT id, status FROM kernel.document WHERE document_type = @type AND id = ANY(@ids)",
            new Dictionary<string, object?> { ["type"] = documentType, ["ids"] = ids.ToArray() }, reader => (Id: reader.GetGuid(0), Status: DocumentStatusCode.From(reader.GetString(1))), cancellationToken)).ToDictionary(row => row.Id, row => row.Status);

    /// <summary>The number of a module's document numbered on create (P31-6), on the row this transaction inserted.</summary>
    public static Task SetNumberAsync(IUnitOfWork unitOfWork, Guid id, string number, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            "UPDATE kernel.document SET document_number = @number WHERE id = @id",
            new Dictionary<string, object?> { ["id"] = id, ["number"] = number },
            cancellationToken);

    /// <summary>The document row, exclusive (R-LED-08): lock class 1a for the source document a module's command claims (D-82), and class 1 for its own document when it takes other locks before its write (D-90).</summary>
    public static Task LockDocumentAsync(IUnitOfWork unitOfWork, Guid id, CancellationToken cancellationToken) =>
        unitOfWork.ScalarAsync(DatabaseRole.Kernel, "SELECT id FROM kernel.document WHERE id = @id FOR UPDATE", new Dictionary<string, object?> { ["id"] = id }, cancellationToken);

    /// <summary>Lock class 1a, after <see cref="LockDocumentAsync"/>: the claimed lines of that document, in one statement in id order.</summary>
    public static Task LockLinesAsync(IUnitOfWork unitOfWork, Guid documentId, IReadOnlyCollection<Guid> lineIds, CancellationToken cancellationToken) =>
        unitOfWork.QueryAsync(DatabaseRole.Kernel,
            "SELECT id FROM kernel.document_line WHERE document_id = @document AND id = ANY(@ids) ORDER BY id FOR UPDATE",
            new Dictionary<string, object?> { ["document"] = documentId, ["ids"] = lineIds.ToArray() },
            reader => reader.GetGuid(0),
            cancellationToken);

    /// <summary>Lock class 1b (R-LED-08, D-90): the company row of a module's command, shared with postings and with other documents; a COMPANY command waits for it. False when no such company is visible.</summary>
    public static async Task<bool> LockCompanyAsync(IUnitOfWork unitOfWork, Guid id, CancellationToken cancellationToken) =>
        await unitOfWork.ScalarAsync(DatabaseRole.Kernel, "SELECT id FROM kernel.company WHERE id = @id FOR SHARE", new Dictionary<string, object?> { ["id"] = id }, cancellationToken) is Guid;

    /// <summary>After the company row (D-90): the party role of the document, shared; a PARTY_ROLE command waits for it. Exclusive (D-91, S6-5) it waits for other documents' locks on the role too, and a row that refers to the role, such as a ledger row, is still inserted.</summary>
    public static async Task<bool> LockPartyRoleAsync(IUnitOfWork unitOfWork, Guid id, PartyRoleLock mode, CancellationToken cancellationToken) =>
        await unitOfWork.ScalarAsync(DatabaseRole.Kernel, mode == PartyRoleLock.Exclusive ? "SELECT id FROM kernel.party_role WHERE id = @id FOR NO KEY UPDATE" : "SELECT id FROM kernel.party_role WHERE id = @id FOR SHARE", new Dictionary<string, object?> { ["id"] = id }, cancellationToken) is Guid;

    /// <summary>After the party role (D-90): the item units of the document's lines, shared, in one statement in id order, and the rows as locked; an ITEM_UNIT.UPDATE waits for them.</summary>
    public static Task<IReadOnlyList<ItemUnitView>> LockItemUnitsAsync(IUnitOfWork unitOfWork, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) =>
        unitOfWork.QueryAsync(DatabaseRole.Kernel,
            "SELECT id, item_id, unit_code, factor_to_base, for_sales, for_purchase, version FROM kernel.item_unit WHERE id = ANY(@ids) ORDER BY id FOR SHARE",
            new Dictionary<string, object?> { ["ids"] = ids.ToArray() },
            reader => new ItemUnitView(reader.GetGuid(0), reader.GetGuid(1), UnitCode.From(reader.GetString(2)), Rate.From(reader.GetDecimal(3)),
                [.. new[] { (ItemUnitPurpose.Sales, reader.GetBoolean(4)), (ItemUnitPurpose.Purchase, reader.GetBoolean(5)) }.Where(purpose => purpose.Item2).Select(purpose => purpose.Item1)], reader.GetInt64(6)),
            cancellationToken);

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
            INSERT INTO kernel.document (id, company_id, document_type, status, document_number, draft_reference, document_date, posting_date, currency, warehouse_id, external_reference, party_role_id, created_at, created_by, updated_at, updated_by, version)
            VALUES (@id, @company, @type, @status, @number, @reference, @date, @postingDate, @currency, @warehouse, @external, CAST(@partyRole AS uuid), @now, @by, @now, @by, @version)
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
                ["partyRole"] = document.PartyRoleId,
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
            INSERT INTO kernel.document_line (id, company_id, document_id, line_number, line_type, item_id, description, quantity, unit_code, quantity_base, warehouse_id, lot_id, stock_status, to_stock_status, entered_unit_cost, unit_cost, cost_amount, unit_price, price_unit_qty, discount_pct, line_net_amount, open_quantity_base, line_status, created_at, created_by, updated_at, updated_by, version)
            VALUES (@id, @company, @document, @number, @lineType, @item, @description, @quantity, @unit, @quantityBase, @warehouse, @lot, @stockStatus, @toStockStatus, @enteredCost, @unitCost, @costAmount, CAST(@unitPrice AS numeric), CAST(@priceUnitQty AS numeric), CAST(@discount AS numeric), CAST(@net AS numeric), CAST(@openQuantity AS numeric), @status, @now, @by, @now, @by, @version)
            """,
            LineParameters(line, now, by, new Dictionary<string, object?> { ["company"] = companyId, ["document"] = line.DocumentId, ["lineType"] = DocumentLineType.Item.ToString() }),
            cancellationToken);

    /// <summary>The versioned update of the header (R-API-02, lock class 1 of R-LED-08): 0 rows means the version moved since it was read.</summary>
    public static Task<int> UpdateDocumentAsync(IUnitOfWork unitOfWork, DocumentRow document, long expectedVersion, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            """
            UPDATE kernel.document
            SET status = @status, document_date = @date, posting_date = @postingDate, warehouse_id = @warehouse, external_reference = @external, reason = @reason, exchange_rate = CAST(@rate AS numeric),
                party_address_snapshot = CAST(@partyAddress AS jsonb), bill_to_snapshot = CAST(@billTo AS jsonb), ship_to_snapshot = CAST(@shipTo AS jsonb), updated_at = @now, updated_by = @by, version = @version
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
                ["reason"] = document.Reason,
                ["rate"] = document.ExchangeRate,
                ["partyAddress"] = document.PartyAddressSnapshot,
                ["billTo"] = document.BillToSnapshot,
                ["shipTo"] = document.ShipToSnapshot,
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
            SET item_id = @item, description = @description, quantity = @quantity, unit_code = @unit, quantity_base = @quantityBase, warehouse_id = @warehouse, lot_id = @lot, stock_status = @stockStatus, to_stock_status = @toStockStatus, entered_unit_cost = @enteredCost, unit_cost = @unitCost, cost_amount = @costAmount,
                unit_price = CAST(@unitPrice AS numeric), price_unit_qty = CAST(@priceUnitQty AS numeric), discount_pct = CAST(@discount AS numeric), line_net_amount = CAST(@net AS numeric), open_quantity_base = CAST(@openQuantity AS numeric), line_status = @status, updated_at = @now, updated_by = @by, version = @version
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
        parameters["unitPrice"] = line.UnitPrice;
        parameters["priceUnitQty"] = line.PriceUnitQty;
        parameters["discount"] = line.DiscountPct;
        parameters["net"] = line.LineNetAmount;
        parameters["openQuantity"] = line.OpenQuantityBase;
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
        reader.GetGuid(23),
        reader.IsDBNull(24) ? null : reader.GetGuid(24),
        Trimmed(reader, 25),
        reader.IsDBNull(26) ? null : reader.GetString(26),
        reader.IsDBNull(27) ? null : reader.GetString(27),
        reader.IsDBNull(28) ? null : reader.GetString(28));

    private static decimal? Trimmed(DbDataReader reader, int column) => reader.IsDBNull(column) ? null : DecimalRounding.Trim(reader.GetDecimal(column));

    /// <summary>A quantity read back at the unit's decimals, or without trailing zeros in a pack unit that is no unit of measure; costs and prices without trailing zeros (D-37).</summary>
    private static DocumentLineRow ReadLine(DbDataReader reader)
    {
        int? decimals = reader.IsDBNull(15) ? null : reader.GetInt32(15);
        int baseDecimals = reader.GetInt32(18);
        return new DocumentLineRow(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.GetInt32(2),
            Enum.Parse<LineStatus>(reader.GetString(3)),
            reader.GetGuid(4),
            reader.GetString(5),
            DocumentDrafts.AtUnit(reader.GetDecimal(6), decimals),
            reader.GetString(7),
            DecimalRounding.AtScale(reader.GetDecimal(8), baseDecimals),
            reader.GetGuid(9),
            Enum.Parse<StockStatus>(reader.GetString(10)),
            Trimmed(reader, 11),
            Trimmed(reader, 12),
            Trimmed(reader, 13),
            reader.GetInt64(14),
            baseDecimals,
            reader.IsDBNull(16) ? null : Enum.Parse<StockStatus>(reader.GetString(16)),
            reader.IsDBNull(17) ? null : reader.GetGuid(17),
            Trimmed(reader, 19),
            Trimmed(reader, 20),
            Trimmed(reader, 21),
            Trimmed(reader, 22),
            reader.IsDBNull(23) ? null : DecimalRounding.AtScale(reader.GetDecimal(23), baseDecimals));
    }
}
