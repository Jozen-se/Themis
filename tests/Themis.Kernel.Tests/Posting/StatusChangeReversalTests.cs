using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Posting;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Tests.Posting;

/// <summary>
/// The pure parts of a status change's reversal (milestone 2 step 10; P10-8, D-75): its moves in descending line order with the keys
/// swapped, and the check that every line has exactly its two original entries, which refuses to link anything else (R-LED-01).
/// </summary>
[Trait("Category", "Unit")]
public sealed class StatusChangeReversalTests
{
    private static readonly Guid Document = Guid.NewGuid();
    private static readonly Guid LineId = Guid.NewGuid();
    private static readonly BalanceKey Available = new(Guid.NewGuid(), Guid.NewGuid(), null, StockStatus.Available);
    private static readonly BalanceKey Blocked = Available with { StockStatus = StockStatus.Blocked };
    private static readonly BusinessDate June = BusinessDate.Parse("2026-06-15");

    /// <summary>The reversal of a line that moved 4 from Available to Blocked.</summary>
    private static readonly StatusMove Reversal = new(LineId, 1, Blocked, Available, 4m);

    private static readonly StoredStatusEntry Out = new(Guid.NewGuid(), LineId, Available, MovementType.StatusOut, -4m, 0m, June, null, null);
    private static readonly StoredStatusEntry In = new(Guid.NewGuid(), LineId, Blocked, MovementType.StatusIn, 4m, 0m, June, null, null);

    [Fact]
    public void P10_8_D_75_the_moves_go_back_from_the_to_key_to_the_from_key_in_descending_line_number_order()
    {
        // LinesAsync hands over the opposite of the stored, positive quantity.
        (StockLine, StockStatus)[] lines = [(new StockLine(Guid.NewGuid(), 1, Available, -4m), StockStatus.Blocked), (new StockLine(Guid.NewGuid(), 3, Blocked, -2m), StockStatus.Available), (new StockLine(Guid.NewGuid(), 2, Available, -5m), StockStatus.Blocked)];

        Assert.Equal(
            [(3, Available, Blocked, 2m), (2, Blocked, Available, 5m), (1, Blocked, Available, 4m)],
            ReversalStore.Moves(lines).Select(move => (move.LineNumber, move.From, move.To, move.Quantity)));
    }

    [Fact]
    public void P10_8_R_LED_01_the_two_original_entries_of_a_line_match_whatever_order_they_are_read_in() =>
        Assert.Equal(new OriginalStatusEntries(Out, In), ReversalStore.MatchStatus(Document, [Reversal], [In, Out], journalLines: 0)[LineId]);

    [Theory]
    [InlineData("one entry")]
    [InlineData("a third entry")]
    [InlineData("two out")]
    [InlineData("quantity")]
    [InlineData("from key")]
    [InlineData("to key")]
    [InlineData("movement type")]
    [InlineData("a cost")]
    [InlineData("a journal entry")]
    [InlineData("a reversal")]
    [InlineData("another line")]
    [InlineData("a journal line")]
    public void P10_8_R_LED_01_anything_but_the_lines_two_original_entries_is_a_broken_ledger_and_throws(string what)
    {
        StoredStatusEntry[] entries = what switch
        {
            "one entry" => [Out],
            "a third entry" => [Out, In, In with { Id = Guid.NewGuid() }],
            "two out" => [Out, Out with { Id = Guid.NewGuid() }],
            "quantity" => [Out, In with { QuantityBase = 3m }],
            "from key" => [Out with { Key = Blocked }, In],
            "to key" => [Out, In with { Key = Available }],
            "movement type" => [Out with { MovementType = MovementType.AdjustmentOut }, In],
            "a cost" => [Out with { CostAmount = -1m }, In],
            "a journal entry" => [Out, In with { JournalEntryId = Guid.NewGuid() }],
            "a reversal" => [Out with { ReversalOfEntryId = Guid.NewGuid() }, In],
            "another line" => [Out, In with { SourceLineId = Guid.NewGuid() }],
            _ => [Out, In],
        };

        Assert.Throws<InvalidOperationException>(() => ReversalStore.MatchStatus(Document, [Reversal], entries, what == "a journal line" ? 1 : 0));
    }
}
