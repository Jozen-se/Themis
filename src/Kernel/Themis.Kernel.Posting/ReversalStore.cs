using System.Data.Common;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Posting;

/// <summary>An inventory entry that names a line of the document to reverse, as stored.</summary>
internal sealed record StoredInventoryEntry(Guid Id, Guid SourceLineId, BalanceKey Key, decimal QuantityBase, decimal CostAmount, BusinessDate DocumentDate, Guid? JournalEntryId, Guid? ReversalOfEntryId, Guid? PartyRoleId = null);

/// <summary>A journal line of an entry an original inventory entry names, as stored, with that entry's document and reversal link.</summary>
internal sealed record StoredJournalLine(Guid JournalEntryId, Guid SourceDocumentId, Guid? ReversalOfEntryId, Guid? SourceLineId, Guid AccountId, string? AccountRole, Guid? PostingRuleId, decimal Amount, string Currency);

/// <summary>The two journal lines of a costed source line that its reversal copies (R-PP-03): one debit and one credit (D-15).</summary>
internal sealed record OriginalAccounts(StoredJournalLine Debit, StoredJournalLine Credit);

/// <summary>What one line of the document wrote when it was posted: its inventory entry and, when that has a cost, the accounts of its two journal lines.</summary>
internal sealed record OriginalPosting(StoredInventoryEntry Entry, OriginalAccounts? Accounts);

/// <summary>What a reversal undoes, read from the document's lines: costed lines in the order of P9-3, or the status moves of a status change in the order of P10-8; never both.</summary>
internal sealed record ReversalLines(IReadOnlyList<StockLine> Costed, IReadOnlyList<StatusMove> Moves);

/// <summary>An inventory entry that names a line of the status change to reverse, as stored.</summary>
internal sealed record StoredStatusEntry(Guid Id, Guid SourceLineId, BalanceKey Key, MovementType MovementType, decimal QuantityBase, decimal CostAmount, BusinessDate DocumentDate, Guid? JournalEntryId, Guid? ReversalOfEntryId);

/// <summary>The two entries a status move wrote when it was posted (P10-8).</summary>
internal sealed record OriginalStatusEntries(StoredStatusEntry Out, StoredStatusEntry In);

/// <summary>An Open line of the manual journal to reverse, as stored on the document (P11-9).</summary>
internal sealed record StoredAccountLine(Guid LineId, int LineNumber, Guid AccountId, decimal Amount);

/// <summary>A journal entry that names the manual journal as its source, as stored.</summary>
internal sealed record StoredJournalEntry(Guid Id, BusinessDate DocumentDate, Guid? ReversalOfEntryId);

/// <summary>What a manual journal wrote when it was posted: its one journal entry and that entry's lines in the order of the document's lines (P11-9).</summary>
internal sealed record OriginalJournal(StoredJournalEntry Entry, IReadOnlyList<JournalPostingLine> Lines);

/// <summary>
/// What a reversal reads (milestone 2 step 9, P9-12): the document's posted lines, before the locks of classes 2 and 3 so
/// that their keys are known, and after class 3 the original inventory entries and journal lines, found by those lines and
/// read without a lock, since ledger rows never change (R-LED-06). Every original is checked against its line, so no
/// reversal can link an entry of another document or one that is itself a reversal; a mismatch is a broken ledger, not a
/// rejection, and throws. A manual journal has no stock lines: its original journal entry is found by the document (P11-9).
/// </summary>
internal static class ReversalStore
{
    /// <summary>
    /// The lines POST wrote entries for, with the opposite of their quantity (P9-6), in the order the reversal works them
    /// (<see cref="Order"/>), each in its line's lot (D-76, P12-10). The document row is locked (class 1) and a posted document's lines never change (R-DOC-02).
    /// A line with a to status is a status move: it goes back from its to key to its from key (P10-8, <see cref="Moves"/>).
    /// </summary>
    public static async Task<ReversalLines> LinesAsync(IUnitOfWork unitOfWork, Guid companyId, Guid documentId, CancellationToken cancellationToken)
    {
        IReadOnlyList<(StockLine Line, StockStatus? To)> lines = await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            """
            SELECT id, line_number, item_id, warehouse_id, stock_status, quantity_base, to_stock_status, lot_id
            FROM kernel.document_line
            WHERE document_id = @document AND company_id = @company AND line_status <> 'Cancelled'
            ORDER BY line_number
            """,
            new Dictionary<string, object?> { ["document"] = documentId, ["company"] = companyId },
            reader => (
                new StockLine(reader.GetGuid(0), reader.GetInt32(1), new BalanceKey(reader.GetGuid(2), reader.GetGuid(3), reader.IsDBNull(7) ? null : reader.GetGuid(7), Enum.Parse<StockStatus>(reader.GetString(4))), -reader.GetDecimal(5)),
                reader.IsDBNull(6) ? (StockStatus?)null : Enum.Parse<StockStatus>(reader.GetString(6))),
            cancellationToken);
        if (lines.All(row => row.To is null))
        {
            return new ReversalLines(Order(lines.Select(row => row.Line)), []);
        }

        return lines.All(row => row.To is not null)
            ? new ReversalLines([], Moves(lines.Select(row => (row.Line, row.To!.Value))))
            : throw Broken(documentId, "it mixes status moves with costed lines");
    }

    /// <summary>
    /// P10-8 (D-75): the moves of a status change's reversal, each from the original to key back to the original from key, in
    /// descending line number order, the exact opposite of the order POST worked them in. The stored quantity is positive, so the
    /// line's reversal quantity is negative.
    /// </summary>
    public static IReadOnlyList<StatusMove> Moves(IEnumerable<(StockLine Reversal, StockStatus To)> lines) =>
        [.. lines.OrderByDescending(row => row.Reversal.LineNumber)
            .Select(row => new StatusMove(row.Reversal.LineId, row.Reversal.LineNumber, row.Reversal.Key with { StockStatus = row.To }, row.Reversal.Key, -row.Reversal.QuantityBase))];

    /// <summary>
    /// R-INV-09 (D-74, P9-3): first the movements that bring stock back (the original outbound lines), then the ones that take
    /// it out (the original inbound lines), each group in line number order, so a document that added and removed the same
    /// stock reverses whatever the order of its lines was.
    /// </summary>
    public static IReadOnlyList<StockLine> Order(IEnumerable<StockLine> reversalLines) =>
        [.. reversalLines.OrderBy(line => line.QuantityBase > 0 ? 0 : 1).ThenBy(line => line.LineNumber)];

    /// <summary>The original posting of every reversal line, by line id.</summary>
    public static async Task<IReadOnlyDictionary<Guid, OriginalPosting>> OriginalsAsync(IUnitOfWork unitOfWork, Guid companyId, Guid documentId, string currency, IReadOnlyList<StockLine> lines, CancellationToken cancellationToken)
    {
        IReadOnlyList<StoredInventoryEntry> entries = await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            """
            SELECT id, source_line_id, item_id, warehouse_id, stock_status, quantity_base, cost_amount, document_date, journal_entry_id, reversal_of_entry_id, lot_id, party_role_id
            FROM kernel.inventory_entry
            WHERE source_line_id = ANY(@lines) AND company_id = @company
            """,
            new Dictionary<string, object?> { ["lines"] = lines.Select(line => line.LineId).ToArray(), ["company"] = companyId },
            reader => new StoredInventoryEntry(
                reader.GetGuid(0),
                reader.GetGuid(1),
                new BalanceKey(reader.GetGuid(2), reader.GetGuid(3), reader.IsDBNull(10) ? null : reader.GetGuid(10), Enum.Parse<StockStatus>(reader.GetString(4))),
                reader.GetDecimal(5),
                reader.GetDecimal(6),
                new BusinessDate(reader.GetFieldValue<DateOnly>(7)),
                reader.IsDBNull(8) ? null : reader.GetGuid(8),
                reader.IsDBNull(9) ? null : reader.GetGuid(9),
                reader.IsDBNull(11) ? null : reader.GetGuid(11)),
            cancellationToken);
        IReadOnlyList<StoredJournalLine> journalLines = await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            """
            SELECT l.journal_entry_id, e.source_document_id, e.reversal_of_entry_id, l.source_line_id, l.account_id, l.account_role, l.posting_rule_id, l.amount, l.txn_currency
            FROM kernel.journal_line l
            JOIN kernel.journal_entry e ON e.id = l.journal_entry_id
            WHERE l.journal_entry_id = ANY(@entries) AND l.company_id = @company
            """,
            new Dictionary<string, object?> { ["entries"] = entries.Select(entry => entry.JournalEntryId).OfType<Guid>().Distinct().ToArray(), ["company"] = companyId },
            ReadJournalLine,
            cancellationToken);
        return Match(documentId, currency, lines, entries, journalLines);
    }

    /// <summary>
    /// P9-12: each line has exactly one entry, its own (same item, warehouse, lot and stock status, the opposite of the quantity the
    /// reversal moves) and not itself a reversal; a costed entry has exactly two journal lines, one debit and one credit of its
    /// cost with role and rule, in one original journal entry of this document and in the company's currency. All entries name the same
    /// party role or none (C-20), which the reversal copies.
    /// </summary>
    public static IReadOnlyDictionary<Guid, OriginalPosting> Match(Guid documentId, string currency, IReadOnlyList<StockLine> lines, IReadOnlyList<StoredInventoryEntry> entries, IReadOnlyList<StoredJournalLine> journalLines)
    {
        if (lines.Count == 0)
        {
            throw Broken(documentId, "it has no posted line");
        }

        if (journalLines.Any(line => line.SourceDocumentId != documentId || line.ReversalOfEntryId is not null) || journalLines.Select(line => line.JournalEntryId).Distinct().Count() > 1)
        {
            throw Broken(documentId, "its entries do not share one original journal entry of the document");
        }

        if (entries.Select(entry => entry.PartyRoleId).Distinct().Count() > 1)
        {
            throw Broken(documentId, "its entries do not share one party role");
        }

        ILookup<Guid, StoredInventoryEntry> entriesByLine = entries.ToLookup(entry => entry.SourceLineId);
        ILookup<Guid?, StoredJournalLine> journalByLine = journalLines.ToLookup(line => line.SourceLineId);
        Dictionary<Guid, OriginalPosting> originals = [];
        foreach (StockLine line in lines)
        {
            StoredInventoryEntry[] own = [.. entriesByLine[line.LineId]];
            if (own is not [{ ReversalOfEntryId: null } entry] || entry.Key != line.Key || entry.QuantityBase != -line.QuantityBase)
            {
                throw Broken(documentId, $"line {line.LineNumber} does not match exactly one original inventory entry");
            }

            StoredJournalLine[] accounts = [.. journalByLine[line.LineId].OrderByDescending(journalLine => journalLine.Amount)];
            if (entry.CostAmount == 0 && accounts.Length == 0)
            {
                originals[line.LineId] = new OriginalPosting(entry, null);
                continue;
            }

            decimal size = Math.Abs(entry.CostAmount);
            if (accounts is not [var debit, var credit] || size == 0 || debit.Amount != size || credit.Amount != -size
                || accounts.Any(account => account.JournalEntryId != entry.JournalEntryId || account.AccountRole is null || account.PostingRuleId is null || account.Currency != currency))
            {
                throw Broken(documentId, $"line {line.LineNumber} does not match exactly two original journal lines of its cost");
            }

            originals[line.LineId] = new OriginalPosting(entry, new OriginalAccounts(debit, credit));
        }

        return originals;
    }

    /// <summary>
    /// The two original entries of every move of a status change, by line id (P10-8), read after class 3 without a lock like
    /// <see cref="OriginalsAsync"/>, with the number of journal lines that name the document's lines, which must be 0 (R-INV-08).
    /// </summary>
    public static async Task<IReadOnlyDictionary<Guid, OriginalStatusEntries>> StatusOriginalsAsync(IUnitOfWork unitOfWork, Guid companyId, Guid documentId, IReadOnlyList<StatusMove> moves, CancellationToken cancellationToken)
    {
        Guid[] lines = [.. moves.Select(move => move.LineId)];
        IReadOnlyList<StoredStatusEntry> entries = await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            """
            SELECT id, source_line_id, item_id, warehouse_id, stock_status, movement_type, quantity_base, cost_amount, document_date, journal_entry_id, reversal_of_entry_id, lot_id
            FROM kernel.inventory_entry
            WHERE source_line_id = ANY(@lines) AND company_id = @company
            """,
            new Dictionary<string, object?> { ["lines"] = lines, ["company"] = companyId },
            reader => new StoredStatusEntry(
                reader.GetGuid(0),
                reader.GetGuid(1),
                new BalanceKey(reader.GetGuid(2), reader.GetGuid(3), reader.IsDBNull(11) ? null : reader.GetGuid(11), Enum.Parse<StockStatus>(reader.GetString(4))),
                Enum.Parse<MovementType>(reader.GetString(5)),
                reader.GetDecimal(6),
                reader.GetDecimal(7),
                new BusinessDate(reader.GetFieldValue<DateOnly>(8)),
                reader.IsDBNull(9) ? null : reader.GetGuid(9),
                reader.IsDBNull(10) ? null : reader.GetGuid(10)),
            cancellationToken);
        object? journalLines = await unitOfWork.ScalarAsync(DatabaseRole.Kernel,
            "SELECT count(*) FROM kernel.journal_line WHERE source_line_id = ANY(@lines) AND company_id = @company",
            new Dictionary<string, object?> { ["lines"] = lines, ["company"] = companyId },
            cancellationToken);
        return MatchStatus(documentId, moves, entries, (long)journalLines!);
    }

    /// <summary>
    /// P10-8: each line has exactly its two entries, one StatusOut on the original from key and one StatusIn on the original to key,
    /// of the line's quantity, at cost 0, without a journal entry and neither itself a reversal, and no journal line names a line.
    /// </summary>
    public static IReadOnlyDictionary<Guid, OriginalStatusEntries> MatchStatus(Guid documentId, IReadOnlyList<StatusMove> moves, IReadOnlyList<StoredStatusEntry> entries, long journalLines)
    {
        if (journalLines != 0)
        {
            throw Broken(documentId, "a status change has journal lines (R-INV-08)");
        }

        ILookup<Guid, StoredStatusEntry> byLine = entries.ToLookup(entry => entry.SourceLineId);
        Dictionary<Guid, OriginalStatusEntries> originals = [];
        foreach (StatusMove move in moves)
        {
            // The reversal moves From -> To, so the original moved To -> From.
            StoredStatusEntry[] own = [.. byLine[move.LineId].OrderBy(entry => entry.QuantityBase)];
            if (own is not [{ MovementType: MovementType.StatusOut } left, { MovementType: MovementType.StatusIn } entered]
                || left.Key != move.To || left.QuantityBase != -move.Quantity || entered.Key != move.From || entered.QuantityBase != move.Quantity
                || own.Any(entry => entry.CostAmount != 0 || entry.JournalEntryId is not null || entry.ReversalOfEntryId is not null))
            {
                throw Broken(documentId, $"line {move.LineNumber} does not match exactly one StatusOut and one StatusIn entry");
            }

            originals[move.LineId] = new OriginalStatusEntries(left, entered);
        }

        return originals;
    }

    /// <summary>
    /// P11-9: the type of the document to reverse, read after the company row lock and before any line read; the document row is
    /// locked (class 1) and its type never changes.
    /// </summary>
    public static async Task<DocumentTypeDefinition> DocumentTypeAsync(IUnitOfWork unitOfWork, DocumentTypeCatalogue types, Guid companyId, Guid documentId, CancellationToken cancellationToken) =>
        await unitOfWork.ScalarAsync(DatabaseRole.Kernel,
            "SELECT document_type FROM kernel.document WHERE id = @document AND company_id = @company",
            new Dictionary<string, object?> { ["document"] = documentId, ["company"] = companyId },
            cancellationToken) is string type
            ? types.Get(type)
            : throw Broken(documentId, $"company {companyId} has no such document");

    /// <summary>
    /// The original journal entry of a manual journal, found by the document itself (P11-9), with the journal lines and the number of
    /// inventory entries that name one of its lines, all read without a lock, since ledger rows never change (R-LED-06).
    /// </summary>
    public static async Task<OriginalJournal> JournalOriginalAsync(IUnitOfWork unitOfWork, Guid companyId, Guid documentId, string currency, CancellationToken cancellationToken)
    {
        Dictionary<string, object?> document = new() { ["document"] = documentId, ["company"] = companyId };
        IReadOnlyList<StoredAccountLine> lines = await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            """
            SELECT id, line_number, account_id, amount
            FROM kernel.document_line
            WHERE document_id = @document AND company_id = @company AND line_status = 'Open'
            ORDER BY line_number
            """,
            document,
            reader => new StoredAccountLine(reader.GetGuid(0), reader.GetInt32(1), reader.GetGuid(2), reader.GetDecimal(3)),
            cancellationToken);
        IReadOnlyList<StoredJournalEntry> entries = await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            "SELECT id, document_date, reversal_of_entry_id FROM kernel.journal_entry WHERE source_document_id = @document AND company_id = @company",
            document,
            reader => new StoredJournalEntry(reader.GetGuid(0), new BusinessDate(reader.GetFieldValue<DateOnly>(1)), reader.IsDBNull(2) ? null : reader.GetGuid(2)),
            cancellationToken);
        IReadOnlyList<StoredJournalLine> journalLines = await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            """
            SELECT l.journal_entry_id, e.source_document_id, e.reversal_of_entry_id, l.source_line_id, l.account_id, l.account_role, l.posting_rule_id, l.amount, l.txn_currency
            FROM kernel.journal_line l
            JOIN kernel.journal_entry e ON e.id = l.journal_entry_id
            WHERE e.source_document_id = @document AND e.company_id = @company
            """,
            document,
            ReadJournalLine,
            cancellationToken);
        object? inventoryEntries = await unitOfWork.ScalarAsync(DatabaseRole.Kernel,
            "SELECT count(*) FROM kernel.inventory_entry e JOIN kernel.document_line l ON l.id = e.source_line_id WHERE l.document_id = @document AND l.company_id = @company",
            document,
            cancellationToken);
        return MatchJournal(documentId, currency, lines, entries, journalLines, (long)inventoryEntries!);
    }

    /// <summary>
    /// P11-9: the document has exactly one journal entry, not itself a reversal, no inventory entry, and one journal line per Open
    /// line with that line's account and amount in the company's currency and no account role or posting rule.
    /// </summary>
    public static OriginalJournal MatchJournal(Guid documentId, string currency, IReadOnlyList<StoredAccountLine> lines, IReadOnlyList<StoredJournalEntry> entries, IReadOnlyList<StoredJournalLine> journalLines, long inventoryEntries)
    {
        if (inventoryEntries != 0)
        {
            throw Broken(documentId, "a manual journal has inventory entries");
        }

        if (entries is not [{ ReversalOfEntryId: null } entry])
        {
            throw Broken(documentId, "it does not have exactly one original journal entry and no reversing one");
        }

        ILookup<Guid?, StoredJournalLine> byLine = journalLines.ToLookup(line => line.SourceLineId);
        foreach (StoredAccountLine line in lines)
        {
            if (byLine[line.LineId].ToArray() is not [{ AccountRole: null, PostingRuleId: null } own] || own.AccountId != line.AccountId || own.Amount != line.Amount || own.Currency != currency)
            {
                throw Broken(documentId, $"line {line.LineNumber} does not match exactly one original journal line");
            }
        }

        return lines.Count == journalLines.Count && lines.Count > 0
            ? new OriginalJournal(entry, [.. lines.OrderBy(line => line.LineNumber).Select(line => new JournalPostingLine(line.LineId, line.LineNumber, line.AccountId, line.Amount))])
            : throw Broken(documentId, "its journal lines are not those of its Open lines");
    }

    private static StoredJournalLine ReadJournalLine(DbDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetGuid(1),
        reader.IsDBNull(2) ? null : reader.GetGuid(2),
        reader.IsDBNull(3) ? null : reader.GetGuid(3),
        reader.GetGuid(4),
        reader.IsDBNull(5) ? null : reader.GetString(5),
        reader.IsDBNull(6) ? null : reader.GetGuid(6),
        reader.GetDecimal(7),
        reader.GetString(8));

    private static InvalidOperationException Broken(Guid documentId, string what) =>
        new($"Document {documentId} cannot be reversed: {what} (R-LED-01, P9-12).");
}
