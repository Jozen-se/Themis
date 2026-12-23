using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Posting;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Tests.Posting;

/// <summary>
/// The pure part of a manual journal's reversal (milestone 2 step 11; P11-9, D-75): the document has exactly one original journal entry
/// whose lines are its Open lines, and anything else is a broken ledger that is never reversed (R-LED-01).
/// </summary>
[Trait("Category", "Unit")]
public sealed class ManualJournalReversalTests
{
    private static readonly Guid Document = Guid.NewGuid();
    private static readonly StoredAccountLine Debit = new(Guid.NewGuid(), 1, Guid.NewGuid(), 100m);
    private static readonly StoredAccountLine Credit = new(Guid.NewGuid(), 2, Guid.NewGuid(), -100m);
    private static readonly StoredJournalEntry Entry = new(Guid.NewGuid(), BusinessDate.Parse("2026-06-14"), null);

    [Fact]
    public void P11_9_R_LED_01_the_original_entry_matches_and_its_lines_come_back_in_line_number_order()
    {
        OriginalJournal original = ReversalStore.MatchJournal(Document, "SEK", [Credit, Debit], [Entry], [Line(Credit), Line(Debit)], inventoryEntries: 0);

        Assert.Equal(Entry, original.Entry);
        Assert.Equal([new JournalPostingLine(Debit.LineId, 1, Debit.AccountId, 100m), new JournalPostingLine(Credit.LineId, 2, Credit.AccountId, -100m)], original.Lines);
    }

    [Theory]
    [InlineData("no entry")]
    [InlineData("two entries")]
    [InlineData("a reversal")]
    [InlineData("a missing line")]
    [InlineData("an extra line")]
    [InlineData("a line twice")]
    [InlineData("account")]
    [InlineData("amount")]
    [InlineData("currency")]
    [InlineData("a role")]
    [InlineData("a rule")]
    [InlineData("an inventory entry")]
    [InlineData("no lines")]
    public void P11_9_R_LED_01_anything_but_the_one_original_entry_of_the_Open_lines_is_a_broken_ledger_and_throws(string what)
    {
        StoredJournalEntry[] entries = what switch
        {
            "no entry" => [],
            "two entries" => [Entry, Entry with { Id = Guid.NewGuid() }],
            "a reversal" => [Entry with { ReversalOfEntryId = Guid.NewGuid() }],
            _ => [Entry],
        };
        StoredJournalLine[] journal = what switch
        {
            "a missing line" => [Line(Debit)],
            "an extra line" => [Line(Debit), Line(Credit), Line(Credit) with { SourceLineId = Guid.NewGuid() }],
            "a line twice" => [Line(Debit), Line(Credit), Line(Credit)],
            "account" => [Line(Debit), Line(Credit) with { AccountId = Guid.NewGuid() }],
            "amount" => [Line(Debit), Line(Credit) with { Amount = -99m }],
            "currency" => [Line(Debit), Line(Credit) with { Currency = "EUR" }],
            "a role" => [Line(Debit), Line(Credit) with { AccountRole = AccountRoles.Inventory }],
            "a rule" => [Line(Debit), Line(Credit) with { PostingRuleId = Guid.NewGuid() }],
            "no lines" => [],
            _ => [Line(Debit), Line(Credit)],
        };

        Assert.Throws<InvalidOperationException>(() => ReversalStore.MatchJournal(Document, "SEK", what == "no lines" ? [] : [Debit, Credit], entries, journal, what == "an inventory entry" ? 1 : 0));
    }

    private static StoredJournalLine Line(StoredAccountLine line) => new(Entry.Id, Document, null, line.LineId, line.AccountId, null, null, line.Amount, "SEK");
}
