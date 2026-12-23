using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Posting;

/// <summary>An inventory entry that names a line of the document to reverse, as stored.</summary>
internal sealed record StoredInventoryEntry(Guid Id, Guid SourceLineId, BalanceKey Key, decimal QuantityBase, decimal CostAmount, BusinessDate DocumentDate, Guid? JournalEntryId, Guid? ReversalOfEntryId);

/// <summary>A journal line of an entry an original inventory entry names, as stored, with that entry's document and reversal link.</summary>
internal sealed record StoredJournalLine(Guid JournalEntryId, Guid SourceDocumentId, Guid? ReversalOfEntryId, Guid? SourceLineId, Guid AccountId, string? AccountRole, Guid? PostingRuleId, decimal Amount, string Currency);

/// <summary>The two journal lines of a costed source line that its reversal copies (R-PP-03): one debit and one credit (D-15).</summary>
internal sealed record OriginalAccounts(StoredJournalLine Debit, StoredJournalLine Credit);

/// <summary>What one line of the document wrote when it was posted: its inventory entry and, when that has a cost, the accounts of its two journal lines.</summary>
internal sealed record OriginalPosting(StoredInventoryEntry Entry, OriginalAccounts? Accounts);

/// <summary>
/// What a reversal reads (milestone 2 step 9, P9-12): the document's posted lines, before the locks of classes 2 and 3 so
/// that their keys are known, and after class 3 the original inventory entries and journal lines, found by those lines and
/// read without a lock, since ledger rows never change (R-LED-06). Every original is checked against its line, so no
/// reversal can link an entry of another document or one that is itself a reversal; a mismatch is a broken ledger, not a
/// rejection, and throws.
/// </summary>
internal static class ReversalStore
{
    /// <summary>
    /// The lines POST wrote entries for, with the opposite of their quantity (P9-6), in the order the reversal works them
    /// (<see cref="Order"/>). The document row is locked (class 1) and a posted document's lines never change (R-DOC-02).
    /// </summary>
    public static async Task<IReadOnlyList<StockLine>> LinesAsync(IUnitOfWork unitOfWork, Guid companyId, Guid documentId, CancellationToken cancellationToken) =>
        Order(await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            """
            SELECT id, line_number, item_id, warehouse_id, stock_status, quantity_base
            FROM kernel.document_line
            WHERE document_id = @document AND company_id = @company AND line_status <> 'Cancelled'
            ORDER BY line_number
            """,
            new Dictionary<string, object?> { ["document"] = documentId, ["company"] = companyId },
            reader => new StockLine(reader.GetGuid(0), reader.GetInt32(1), new BalanceKey(reader.GetGuid(2), reader.GetGuid(3), Enum.Parse<StockStatus>(reader.GetString(4))), -reader.GetDecimal(5)),
            cancellationToken));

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
            SELECT id, source_line_id, item_id, warehouse_id, stock_status, quantity_base, cost_amount, document_date, journal_entry_id, reversal_of_entry_id
            FROM kernel.inventory_entry
            WHERE source_line_id = ANY(@lines) AND company_id = @company
            """,
            new Dictionary<string, object?> { ["lines"] = lines.Select(line => line.LineId).ToArray(), ["company"] = companyId },
            reader => new StoredInventoryEntry(
                reader.GetGuid(0),
                reader.GetGuid(1),
                new BalanceKey(reader.GetGuid(2), reader.GetGuid(3), Enum.Parse<StockStatus>(reader.GetString(4))),
                reader.GetDecimal(5),
                reader.GetDecimal(6),
                new BusinessDate(reader.GetFieldValue<DateOnly>(7)),
                reader.IsDBNull(8) ? null : reader.GetGuid(8),
                reader.IsDBNull(9) ? null : reader.GetGuid(9)),
            cancellationToken);
        IReadOnlyList<StoredJournalLine> journalLines = await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            """
            SELECT l.journal_entry_id, e.source_document_id, e.reversal_of_entry_id, l.source_line_id, l.account_id, l.account_role, l.posting_rule_id, l.amount, l.txn_currency
            FROM kernel.journal_line l
            JOIN kernel.journal_entry e ON e.id = l.journal_entry_id
            WHERE l.journal_entry_id = ANY(@entries) AND l.company_id = @company
            """,
            new Dictionary<string, object?> { ["entries"] = entries.Select(entry => entry.JournalEntryId).OfType<Guid>().Distinct().ToArray(), ["company"] = companyId },
            reader => new StoredJournalLine(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.IsDBNull(2) ? null : reader.GetGuid(2),
                reader.IsDBNull(3) ? null : reader.GetGuid(3),
                reader.GetGuid(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetGuid(6),
                reader.GetDecimal(7),
                reader.GetString(8)),
            cancellationToken);
        return Match(documentId, currency, lines, entries, journalLines);
    }

    /// <summary>
    /// P9-12: each line has exactly one entry, its own (same item, warehouse and stock status, the opposite of the quantity the
    /// reversal moves) and not itself a reversal; a costed entry has exactly two journal lines, one debit and one credit of its
    /// cost with role and rule, in one original journal entry of this document and in the company's currency.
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

    private static InvalidOperationException Broken(Guid documentId, string what) =>
        new($"Document {documentId} cannot be reversed: {what} (R-LED-01, P9-12).");
}
