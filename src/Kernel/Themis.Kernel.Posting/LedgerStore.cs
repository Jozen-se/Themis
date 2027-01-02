using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.MasterData;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Posting;

/// <summary>
/// The company attributes a posting uses, read under the FOR SHARE of lock class 1b (D-65): the base currency, its
/// minor units (R-MON-02), the rounding mode (RR-74), the status and the chart of accounts (P11-7). Nothing else may change them while the share lock is held.
/// </summary>
internal sealed record CompanyTerms(string BaseCurrency, int MinorUnits, RoundingMode RoundingMode, CompanyStatus Status, Guid ChartOfAccountsId);

/// <summary>An account row as the "Before last" lock class returned it (D-69, R-LED-08; the control flag, type and chart since milestone 2 step 11, P11-7).</summary>
internal sealed record LockedJournalAccount(Guid Id, MasterDataStatus Status, bool IsControl, AccountType AccountType, Guid ChartId);

/// <summary>What the posting reads of a line's master data after the company row lock (P7-1), with the item the line's lot belongs to (D-76, P12-8); null where the row is missing or the line names no lot. The factor is that of the item unit with the line's unit code, null when the item has none (D-91).</summary>
internal sealed record LineMasterData(ItemType? ItemType, LotTracking? LotTracking, UnitCode? BaseUnit, MasterDataStatus? ItemStatus, Code? ItemPostingGroup, MasterDataStatus? WarehouseStatus, Guid? LotItemId, decimal? UnitFactor = null);

/// <summary>A locked ItemCostState row (lock class 2).</summary>
internal sealed record CostStateRow(Guid Id, Guid ItemId, CostState State, long Version);

/// <summary>The key of a StockBalance row (D-18, R-INV-01); an empty lot means stock of an item that is not lot-tracked (D-76, P12-9).</summary>
internal sealed record BalanceKey(Guid ItemId, Guid WarehouseId, Guid? LotId, StockStatus StockStatus);

/// <summary>A locked StockBalance row (lock class 3).</summary>
internal sealed record BalanceRow(Guid Id, BalanceKey Key, decimal OnHand, decimal Reserved, long Version);

/// <summary>What every ledger row of one posting shares: its source document, the company, the two dates, the currency of its amounts (R-MON-03) and the document's party role, if it has one (C-20).</summary>
internal sealed record LedgerHeader(Guid DocumentId, Guid CompanyId, BusinessDate PostingDate, BusinessDate DocumentDate, string Currency, Guid? PartyRoleId = null);

/// <summary>A stock line of a posting of either kind: the document line, its balance key and the signed quantity the posting moves.</summary>
internal sealed record StockLine(Guid LineId, int LineNumber, BalanceKey Key, decimal QuantityBase);

/// <summary>
/// A move between two balance keys of one item and warehouse (milestone 2 step 10, P10-5; R-INV-08): the positive quantity leaves
/// <see cref="From"/> and enters <see cref="To"/>. A reversal's move has the original's keys the other way round (P10-8).
/// </summary>
internal sealed record StatusMove(Guid LineId, int LineNumber, BalanceKey From, BalanceKey To, decimal Quantity)
{
    /// <summary>The leg that takes the stock out, on the key the stock check reads.</summary>
    public StockLine Out => new(LineId, LineNumber, From, -Quantity);

    public StockLine In => new(LineId, LineNumber, To, Quantity);
}

/// <summary>A journal entry to write, with its lines (R-LED-02: the amounts sum to 0) and, for a reversal, the entry it reverses (R-LED-01).</summary>
internal sealed record JournalEntryRow(Guid Id, string EntryNumber, Guid FiscalPeriodId, string Description, Guid? ReversalOfEntryId, IReadOnlyList<JournalLineRow> Lines);

/// <summary>A journal line to write; a manual journal's has no role, rule, item or warehouse (P11-6), a line of a stock document always has all four.</summary>
internal sealed record JournalLineRow(Guid Id, int LineNumber, Guid AccountId, string? AccountRole, Guid? PostingRuleId, decimal Amount, Guid? ItemId, Guid? WarehouseId, Guid SourceLineId);

/// <summary>An inventory entry to write (signed quantity and cost, R-INV-06 through the journal entry reference) and, for a reversal, the entry it reverses (R-LED-01).</summary>
internal sealed record InventoryEntryRow(Guid Id, BalanceKey Key, MovementType MovementType, decimal QuantityBase, decimal CostAmount, decimal UnitCost, Guid SourceLineId, Guid? ReversalOfEntryId);

/// <summary>
/// Raw SQL on the command's unit of work as themis_kernel (R-DB-01): the locks of classes 2 and 3 in the lock order
/// (R-LED-08), the inserts into the append-only ledgers (R-LED-01, R-LED-06) and the cache updates. The kernel data
/// context stays in Themis.Kernel.Persistence; this capability reaches the tables through the unit of work only
/// (ARCH-08). Nothing here updates or deletes a ledger row.
/// </summary>
internal static class LedgerStore
{
    /// <summary>
    /// Lock class 1b (D-65, Lock order): SELECT ... FOR SHARE of the company row alone, never FOR KEY SHARE, which an
    /// ordinary UPDATE passes. A COMPANY.UPDATE's versioned UPDATE of the row waits until this transaction ends; a
    /// posting that waited behind a committed update reads the row as the update left it. The currency's minor units are
    /// read in a second statement: a join inside the locking statement would be re-checked against the currency row read
    /// before the wait, so a base currency changed meanwhile would make the locked row vanish instead of being seen.
    /// </summary>
    public static async Task<CompanyTerms> LockCompanyTermsAsync(IUnitOfWork unitOfWork, Guid companyId, CancellationToken cancellationToken)
    {
        // Milestone 2 step 7 (P7-7, R-DOC-01): the same locked statement returns the company status, so COMPANY.DEACTIVATE, whose
        // versioned update waits behind this FOR SHARE, cannot cross the posting.
        // P11-7 (R-MD-06): so does the chart of accounts, which a COMPANY.UPDATE may change until the first rule or posting.
        IReadOnlyList<(string Currency, RoundingMode Mode, CompanyStatus Status, Guid Chart)> rows = await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            "SELECT base_currency, rounding_mode, status, chart_of_accounts_id FROM kernel.company WHERE id = @company FOR SHARE",
            new Dictionary<string, object?> { ["company"] = companyId },
            reader => (reader.GetString(0), Enum.Parse<RoundingMode>(reader.GetString(1)), Enum.Parse<CompanyStatus>(reader.GetString(2)), reader.GetGuid(3)),
            cancellationToken);
        if (rows.Count != 1)
        {
            throw new InvalidOperationException($"Company {companyId} has no row to lock for posting (D-65).");
        }

        (string currency, RoundingMode mode, CompanyStatus status, Guid chart) = rows[0];
        object? minorUnits = await unitOfWork.ScalarAsync(DatabaseRole.Kernel, "SELECT minor_units FROM kernel.currency WHERE code = @code", new Dictionary<string, object?> { ["code"] = currency }, cancellationToken);
        return minorUnits is int units ? new CompanyTerms(currency, units, mode, status, chart) : throw new InvalidOperationException($"Currency {currency} of company {companyId} has no row (fk_company_base_currency).");
    }

    /// <summary>
    /// Milestone 2 step 7 (P7-1, RR-67, item part): in one statement after the class 1b company row lock, for each line in line
    /// order, what the posting relies on that a master data command can change: the ItemCompany status and item posting group,
    /// the item's type, lot tracking and base unit, and the warehouse status. Every command that blocks or deactivates one of
    /// these rows takes the company row FOR UPDATE after its own update, so this read is final for the posting; a lot keeps its item
    /// from creation and is never deleted (D-76), so its read is final without a lock. No row here is locked beyond the foreign keys' KEY SHARE of the writes that follow. A line whose item has no row in the company, or whose
    /// warehouse is not in it, reads nulls. The factor of a line's item unit is read here too, for the lines that carry a unit (D-91): one that a
    /// line of a document past Draft uses does not change (R-UOM-01), and the foreign keys need no row of it.
    /// </summary>
    public static Task<IReadOnlyList<LineMasterData>> ReadLineMasterDataAsync(IUnitOfWork unitOfWork, Guid companyId, IReadOnlyList<StockLine> lines, IReadOnlyList<StockMovement> movements, CancellationToken cancellationToken) =>
        unitOfWork.QueryAsync(DatabaseRole.Kernel,
            """
            SELECT l.ord, i.item_type, i.lot_tracking, i.base_unit, c.status, c.item_posting_group, w.status, lo.item_id, u.factor_to_base
            FROM unnest(@items::uuid[], @warehouses::uuid[], @lots::uuid[], @units::text[]) WITH ORDINALITY AS l(item_id, warehouse_id, lot_id, unit_code, ord)
            LEFT JOIN kernel.item_company c ON c.item_id = l.item_id AND c.company_id = @company
            LEFT JOIN kernel.item i ON i.id = c.item_id
            LEFT JOIN kernel.warehouse w ON w.id = l.warehouse_id AND w.company_id = @company
            LEFT JOIN kernel.lot lo ON lo.id = l.lot_id
            LEFT JOIN kernel.item_unit u ON u.item_id = l.item_id AND u.unit_code = l.unit_code
            ORDER BY l.ord
            """,
            new Dictionary<string, object?>
            {
                ["company"] = companyId,
                ["items"] = lines.Select(line => line.Key.ItemId).ToArray(),
                ["warehouses"] = lines.Select(line => line.Key.WarehouseId).ToArray(),
                ["lots"] = lines.Select(line => line.Key.LotId).ToArray(),
                ["units"] = movements.Select(movement => movement.UnitCode.Value).ToArray(),
            },
            reader => new LineMasterData(
                reader.IsDBNull(1) ? null : Enum.Parse<ItemType>(reader.GetString(1)),
                reader.IsDBNull(2) ? null : Enum.Parse<LotTracking>(reader.GetString(2)),
                reader.IsDBNull(3) ? null : UnitCode.From(reader.GetString(3)),
                reader.IsDBNull(4) ? null : Enum.Parse<MasterDataStatus>(reader.GetString(4)),
                reader.IsDBNull(5) ? null : Code.From(reader.GetString(5)),
                reader.IsDBNull(6) ? null : Enum.Parse<MasterDataStatus>(reader.GetString(6)),
                reader.IsDBNull(7) ? null : reader.GetGuid(7),
                reader.IsDBNull(8) ? null : reader.GetDecimal(8)),
            cancellationToken);

    /// <summary>
    /// The account lock class (D-69, R-LED-08): after resolution and just before the number series, the accounts the
    /// posting resolved, FOR SHARE on the account table alone, in id order, in one statement. The status read from this
    /// locked result decides (R-PP-02): an ACCOUNT.BLOCK or DEACTIVATE that holds the row makes the posting wait and
    /// then see its outcome, and one that comes later waits until the posting commits. A manual journal also decides on the control
    /// flag and the chart of these rows (R-ACC-01, P11-7), so an ACCOUNT.UPDATE cannot cross it.
    /// </summary>
    public static Task<IReadOnlyList<LockedJournalAccount>> LockAccountsAsync(IUnitOfWork unitOfWork, IReadOnlyList<Guid> accountIds, CancellationToken cancellationToken) =>
        unitOfWork.QueryAsync(DatabaseRole.Kernel,
            "SELECT id, status, is_control, account_type, chart_id FROM kernel.account WHERE id = ANY(@ids) ORDER BY id FOR SHARE",
            new Dictionary<string, object?> { ["ids"] = accountIds.Distinct().Order().ToArray() },
            reader => new LockedJournalAccount(reader.GetGuid(0), Enum.Parse<MasterDataStatus>(reader.GetString(1)), reader.GetBoolean(2), Enum.Parse<AccountType>(reader.GetString(3)), reader.GetGuid(4)),
            cancellationToken);

    /// <summary>Lock class 2: insert the missing ItemCostState rows in one ordered statement, then lock them all in one SELECT ... ORDER BY item_id FOR UPDATE.</summary>
    public static async Task<IReadOnlyList<CostStateRow>> LockCostStatesAsync(IUnitOfWork unitOfWork, Guid companyId, IReadOnlyList<Guid> itemIds, DateTimeOffset now, UserId by, CancellationToken cancellationToken)
    {
        Guid[] items = [.. itemIds.Distinct().Order()];
        Guid[] ids = [.. items.Select(_ => EntityId.New())];
        await unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            """
            INSERT INTO kernel.item_cost_state (id, company_id, item_id, quantity_base, inventory_value, average_cost, created_at, created_by, updated_at, updated_by)
            SELECT t.id, @company, t.item_id, 0, 0, NULL, @now, @by, @now, @by
            FROM unnest(@ids, @items) AS t(id, item_id)
            ORDER BY t.item_id
            ON CONFLICT (company_id, item_id) DO NOTHING
            """,
            new Dictionary<string, object?> { ["company"] = companyId, ["ids"] = ids, ["items"] = items, ["now"] = now, ["by"] = by.Value },
            cancellationToken);
        return await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            """
            SELECT id, item_id, quantity_base, inventory_value, average_cost, version
            FROM kernel.item_cost_state
            WHERE company_id = @company AND item_id = ANY(@items)
            ORDER BY item_id
            FOR UPDATE
            """,
            new Dictionary<string, object?> { ["company"] = companyId, ["items"] = items },
            reader => new CostStateRow(reader.GetGuid(0), reader.GetGuid(1), new CostState(reader.GetDecimal(2), reader.GetDecimal(3), reader.IsDBNull(4) ? null : reader.GetDecimal(4)), reader.GetInt64(5)),
            cancellationToken);
    }

    /// <summary>Lock class 3: the same for StockBalance, ordered by company, item, warehouse, lot (stock without one last, as PostgreSQL sorts nulls) and stock status. A key without a lot matches the row without one (D-76, P12-9).</summary>
    public static async Task<IReadOnlyList<BalanceRow>> LockBalancesAsync(IUnitOfWork unitOfWork, Guid companyId, IReadOnlyList<BalanceKey> keys, DateTimeOffset now, UserId by, CancellationToken cancellationToken)
    {
        BalanceKey[] ordered = [.. keys.Distinct().OrderBy(k => k.ItemId).ThenBy(k => k.WarehouseId).ThenBy(k => k.LotId is null).ThenBy(k => k.LotId).ThenBy(k => k.StockStatus.ToString(), StringComparer.Ordinal)];
        Guid[] ids = [.. ordered.Select(_ => EntityId.New())];
        Guid[] items = [.. ordered.Select(k => k.ItemId)];
        Guid[] warehouses = [.. ordered.Select(k => k.WarehouseId)];
        Guid?[] lots = [.. ordered.Select(k => k.LotId)];
        string[] statuses = [.. ordered.Select(k => k.StockStatus.ToString())];
        Dictionary<string, object?> parameters = new() { ["company"] = companyId, ["ids"] = ids, ["items"] = items, ["warehouses"] = warehouses, ["lots"] = lots, ["statuses"] = statuses, ["now"] = now, ["by"] = by.Value };
        await unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            """
            INSERT INTO kernel.stock_balance (id, company_id, item_id, warehouse_id, lot_id, stock_status, on_hand_base, reserved_base, created_at, created_by, updated_at, updated_by)
            SELECT t.id, @company, t.item_id, t.warehouse_id, t.lot_id, t.stock_status, 0, 0, @now, @by, @now, @by
            FROM unnest(@ids, @items, @warehouses, @lots::uuid[], @statuses) AS t(id, item_id, warehouse_id, lot_id, stock_status)
            ORDER BY t.item_id, t.warehouse_id, t.lot_id, t.stock_status
            ON CONFLICT (company_id, item_id, warehouse_id, lot_id, stock_status) DO NOTHING
            """,
            parameters,
            cancellationToken);
        return await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            """
            SELECT b.id, b.item_id, b.warehouse_id, b.lot_id, b.stock_status, b.on_hand_base, b.reserved_base, b.version
            FROM kernel.stock_balance b
            WHERE b.company_id = @company
              AND EXISTS (SELECT 1 FROM unnest(@items, @warehouses, @lots::uuid[], @statuses) AS t(item_id, warehouse_id, lot_id, stock_status)
                          WHERE t.item_id = b.item_id AND t.warehouse_id = b.warehouse_id AND t.lot_id IS NOT DISTINCT FROM b.lot_id AND t.stock_status = b.stock_status)
            ORDER BY b.company_id, b.item_id, b.warehouse_id, b.lot_id, b.stock_status
            FOR UPDATE
            """,
            parameters,
            reader => new BalanceRow(reader.GetGuid(0), new BalanceKey(reader.GetGuid(1), reader.GetGuid(2), reader.IsDBNull(3) ? null : reader.GetGuid(3), Enum.Parse<StockStatus>(reader.GetString(4))), reader.GetDecimal(5), reader.GetDecimal(6), reader.GetInt64(7)),
            cancellationToken);
    }

    public static async Task InsertJournalEntryAsync(IUnitOfWork unitOfWork, LedgerHeader header, JournalEntryRow entry, Guid commandId, DateTimeOffset recordedAt, UserId recordedBy, CancellationToken cancellationToken)
    {
        await unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            """
            INSERT INTO kernel.journal_entry (id, company_id, entry_number, fiscal_period_id, posting_date, document_date, source_document_id, command_id, description, reversal_of_entry_id, recorded_at, recorded_by)
            VALUES (@id, @company, @number, @period, @postingDate, @documentDate, @document, @command, @description, @reversalOf, @at, @by)
            """,
            new Dictionary<string, object?>
            {
                ["id"] = entry.Id,
                ["company"] = header.CompanyId,
                ["number"] = entry.EntryNumber,
                ["period"] = entry.FiscalPeriodId,
                ["postingDate"] = header.PostingDate.Value,
                ["documentDate"] = header.DocumentDate.Value,
                ["document"] = header.DocumentId,
                ["command"] = commandId,
                ["description"] = entry.Description,
                ["reversalOf"] = entry.ReversalOfEntryId,
                ["at"] = recordedAt,
                ["by"] = recordedBy.Value,
            },
            cancellationToken);
        foreach (JournalLineRow line in entry.Lines)
        {
            // D-15: amounts signed debit positive; the transaction currency is the company currency in milestone 1 (R-MON-03).
            await unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
                """
                INSERT INTO kernel.journal_line (id, journal_entry_id, company_id, line_number, account_id, account_role, posting_rule_id, amount, txn_currency, txn_amount, item_id, warehouse_id, source_line_id, party_role_id)
                VALUES (@id, @entry, @company, @number, @account, @role, @rule, @amount, @currency, @amount, @item, @warehouse, @line, @partyRole)
                """,
                new Dictionary<string, object?>
                {
                    ["id"] = line.Id,
                    ["entry"] = entry.Id,
                    ["company"] = header.CompanyId,
                    ["number"] = line.LineNumber,
                    ["account"] = line.AccountId,
                    ["role"] = line.AccountRole,
                    ["rule"] = line.PostingRuleId,
                    ["amount"] = line.Amount,
                    ["currency"] = header.Currency,
                    ["item"] = line.ItemId,
                    ["warehouse"] = line.WarehouseId,
                    ["line"] = line.SourceLineId,
                    ["partyRole"] = header.PartyRoleId,
                },
                cancellationToken);
        }
    }

    public static Task InsertInventoryEntryAsync(IUnitOfWork unitOfWork, LedgerHeader header, InventoryEntryRow entry, Guid? journalEntryId, Guid commandId, DateTimeOffset recordedAt, UserId recordedBy, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            """
            INSERT INTO kernel.inventory_entry (id, company_id, item_id, warehouse_id, lot_id, stock_status, movement_type, quantity_base, cost_amount, unit_cost, posting_date, document_date, source_line_id, journal_entry_id, party_role_id, reversal_of_entry_id, command_id, recorded_at, recorded_by)
            VALUES (@id, @company, @item, @warehouse, @lot, @status, @movement, @quantity, @cost, @unitCost, @postingDate, @documentDate, @line, @journal, @partyRole, @reversalOf, @command, @at, @by)
            """,
            new Dictionary<string, object?>
            {
                ["id"] = entry.Id,
                ["company"] = header.CompanyId,
                ["item"] = entry.Key.ItemId,
                ["warehouse"] = entry.Key.WarehouseId,
                ["lot"] = entry.Key.LotId,
                ["status"] = entry.Key.StockStatus.ToString(),
                ["movement"] = entry.MovementType.ToString(),
                ["quantity"] = entry.QuantityBase,
                ["cost"] = entry.CostAmount,
                ["unitCost"] = entry.UnitCost,
                ["postingDate"] = header.PostingDate.Value,
                ["documentDate"] = header.DocumentDate.Value,
                ["line"] = entry.SourceLineId,
                ["journal"] = journalEntryId,
                ["partyRole"] = header.PartyRoleId,
                ["reversalOf"] = entry.ReversalOfEntryId,
                ["command"] = commandId,
                ["at"] = recordedAt,
                ["by"] = recordedBy.Value,
            },
            cancellationToken);

    public static Task UpdateCostStateAsync(IUnitOfWork unitOfWork, CostStateRow row, CostState state, Guid lastEntryId, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            "UPDATE kernel.item_cost_state SET quantity_base = @quantity, inventory_value = @value, average_cost = @average, last_inventory_entry_id = @entry, updated_at = @now, updated_by = @by, version = version + 1 WHERE id = @id",
            new Dictionary<string, object?> { ["id"] = row.Id, ["quantity"] = state.Quantity, ["value"] = state.Value, ["average"] = state.AverageCost, ["entry"] = lastEntryId, ["now"] = now, ["by"] = by.Value },
            cancellationToken);

    public static Task UpdateBalanceAsync(IUnitOfWork unitOfWork, BalanceRow row, decimal onHand, Guid lastEntryId, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            "UPDATE kernel.stock_balance SET on_hand_base = @onHand, last_inventory_entry_id = @entry, updated_at = @now, updated_by = @by, version = version + 1 WHERE id = @id",
            new Dictionary<string, object?> { ["id"] = row.Id, ["onHand"] = onHand, ["entry"] = lastEntryId, ["now"] = now, ["by"] = by.Value },
            cancellationToken);
}
