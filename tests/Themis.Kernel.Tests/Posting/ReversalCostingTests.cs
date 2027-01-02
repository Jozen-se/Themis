using CsCheck;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Posting;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Tests.Posting;

/// <summary>
/// The pure parts of a reversal (milestone 2 step 9; D-56, D-74): the order of its lines (P9-3, R-INV-09), the inbound movement
/// at a copied amount (P9-6), and the check of every original against its line (P9-12, R-LED-01), which refuses to link an
/// entry of another document, of another line or of a reversal.
/// </summary>
[Trait("Category", "Unit")]
public sealed class ReversalCostingTests
{
    private const int Minor = 2;
    private const string Sek = "SEK";
    private static readonly Guid Document = Guid.NewGuid();
    private static readonly Guid Journal = Guid.NewGuid();
    private static readonly BalanceKey Key = new(Guid.NewGuid(), Guid.NewGuid(), null, StockStatus.Available);

    // ---- P9-3 ------------------------------------------------------------------------------------------------------

    [Fact]
    public void P9_3_R_INV_09_the_stock_that_comes_back_goes_first_then_the_stock_that_is_taken_out_each_in_line_number_order()
    {
        // The reversal quantities of an original with lines +5, -2, +7, -1.
        StockLine[] lines = [Line(4, 1m), Line(3, -7m), Line(1, -5m), Line(2, 2m)];

        Assert.Equal([2, 4, 1, 3], ReversalStore.Order(lines).Select(line => line.LineNumber));
    }

    /// <summary>
    /// The claim behind P9-3: a document that posted from some stock can always be reversed from the stock it left, whatever the
    /// order of its lines, and at any point the quantity and the value stay at or above 0 (R-INV-03, R-INV-07).
    /// </summary>
    [Fact]
    public void P9_3_D_74_every_postable_document_reverses_from_the_stock_it_left_and_no_step_takes_quantity_or_value_below_0() =>
        Gen.Select(Terms, Gen.Int[0, 50], UnitCost, Gen.Select(Gen.Int[-40, 40].Where(quantity => quantity != 0), UnitCost).List[1, 6])
            .Sample((terms, opening, openingCost, moves) =>
            {
                CostState start = opening == 0 ? CostState.Empty : Stored(MovingAverageCost.Inbound(CostState.Empty, opening, openingCost, terms.MinorUnits, terms.Mode).Value.Next);
                CostState state = start;
                List<(StockLine Reversal, decimal Cost)> posted = [];
                foreach ((int quantity, decimal unitCost) in moves)
                {
                    if (quantity < 0 && state.Quantity < -quantity)
                    {
                        // POST refuses this line; the document of this sample is the lines that post.
                        continue;
                    }

                    Costing costing = quantity > 0
                        ? MovingAverageCost.Inbound(state, quantity, unitCost, terms.MinorUnits, terms.Mode).Value
                        : MovingAverageCost.Outbound(state, -quantity, terms.MinorUnits, terms.Mode);
                    state = Stored(costing.Next);
                    posted.Add((Line(posted.Count + 1, -quantity), Stored(costing.CostAmount)));
                }

                foreach (StockLine line in ReversalStore.Order(posted.Select(row => row.Reversal)))
                {
                    decimal original = posted.Single(row => row.Reversal == line).Cost;
                    // Outbound throws when the quantity is above the stock, so reaching the end proves every line passed the stock check.
                    // The amount is taken as the posting service takes it (P9-6): the size of the stored cost, which may be 0.
                    state = Stored(line.QuantityBase > 0
                        ? MovingAverageCost.InboundAtAmount(state, line.QuantityBase, Math.Abs(original)).Next
                        : MovingAverageCost.Outbound(state, -line.QuantityBase, terms.MinorUnits, terms.Mode).Next);
                    Assert.True(state.Quantity >= 0 && state.Value >= 0);
                }

                Assert.Equal(start.Quantity, state.Quantity);
            });

    /// <summary>The currencies and rounding modes of the property: two decimals and none, both modes (MC-4, merge controls task).</summary>
    private static readonly Gen<(int MinorUnits, RoundingMode Mode)> Terms = Gen.Select(Gen.Bool, Gen.Bool, (decimals, even) => (decimals ? Minor : 0, even ? RoundingMode.HalfEven : RoundingMode.HalfAwayFromZero));

    /// <summary>
    /// Ordinary unit costs and, in one case of three, an edge value (MC-4): 0, costs that round to 0, exact halves for either currency, the
    /// smallest unit of the currency and of the cost scale, and a cost whose amounts reach the largest one of numeric(20,4).
    /// </summary>
    private static readonly Gen<decimal> UnitCost = Gen.Frequency(
        (2, Gen.Int[0, 500].Select(cents => cents / 100m)),
        (1, Gen.OneOf(new[] { 0m, 0.001m, 0.004m, 0.4m, 0.005m, 0.015m, 0.025m, 0.5m, 1.5m, 2.5m, 0.01m, 1m, 0.0000000001m, LargestAmount / 250 }.Select(cost => (IGen<decimal>)Gen.Const(cost)).ToArray())));

    /// <summary>The largest amount of numeric(20,4), the ledger's money columns.</summary>
    private const decimal LargestAmount = 9999999999999999.9999m;

    /// <summary>An amount as the ledger gives it back: numeric(20,4), whose zero has no sign, unlike the zero of a negated decimal.</summary>
    private static decimal Stored(decimal amount)
    {
        Assert.True(Math.Abs(amount) <= LargestAmount, "The sample left the range of the column, which POST refuses (amount_out_of_range).");
        decimal stored = decimal.Round(amount, 4);
        return stored == 0m ? 0.0000m : stored;
    }

    private static CostState Stored(CostState state) => state with { Value = Stored(state.Value) };

    [Fact]
    public void MC_4_the_zero_of_an_outbound_line_at_no_value_is_negative_in_memory_and_plain_as_stored()
    {
        Costing outbound = MovingAverageCost.Outbound(new CostState(10m, 0m, 0m), 10m, Minor, RoundingMode.HalfEven);

        Assert.True(decimal.IsNegative(outbound.CostAmount));
        Assert.False(decimal.IsNegative(Stored(outbound.CostAmount)));
        // Negating the stored zero again gives the negative one that InboundAtAmount refuses: the defect of 2026-12-23 (R-LED-01).
        Assert.Throws<ArgumentOutOfRangeException>(() => MovingAverageCost.InboundAtAmount(CostState.Empty, 10m, -Stored(outbound.CostAmount)));
    }

    [Fact]
    public void P9_3_in_line_order_a_document_that_added_and_then_removed_the_same_stock_could_not_be_reversed()
    {
        StockLine[] reversal = [Line(1, -10m), Line(2, 10m)];

        // Line order would take 10 out of nothing; the order of P9-3 brings the 10 back first.
        Assert.Throws<ArgumentOutOfRangeException>(() => MovingAverageCost.Outbound(CostState.Empty, 10m, Minor, RoundingMode.HalfAwayFromZero));
        Assert.Equal([2, 1], ReversalStore.Order(reversal).Select(line => line.LineNumber));
    }

    // ---- P9-6 ------------------------------------------------------------------------------------------------------

    [Fact]
    public void P9_6_D_56_an_inbound_movement_at_a_given_amount_takes_that_amount_and_averages_as_step_6()
    {
        // 1 at 2.00 on hand and 3 back for 0.10: the value is the sum of the amounts, the average (2.00 + 0.10) / 4.
        Costing back = MovingAverageCost.InboundAtAmount(new CostState(1m, 2.00m, 2m), 3m, 0.10m);

        Assert.Equal((0.10m, 4m, 2.10m, 0.525m), (back.CostAmount, back.Next.Quantity, back.Next.Value, back.Next.AverageCost));
        Assert.Equal(new CostState(3m, 0m, 0m), MovingAverageCost.InboundAtAmount(CostState.Empty, 3m, 0m).Next);
        Assert.Throws<ArgumentOutOfRangeException>(() => MovingAverageCost.InboundAtAmount(CostState.Empty, 3m, -0.01m));
        Assert.Throws<ArgumentOutOfRangeException>(() => MovingAverageCost.InboundAtAmount(CostState.Empty, 0m, 1m));
    }

    // ---- D-91 ------------------------------------------------------------------------------------------------------

    /// <summary>Purchasing specification, section 7: X is the whole value when the movement empties the stock, else the amount asked for, at most the value on hand.</summary>
    [Theory]
    [InlineData("200", "1800", "100", "1000", "1000", "100", "800", "8")]
    [InlineData("150", "750", "100", "1000", "750", "50", "0", "0")]
    [InlineData("100", "900", "100", "1000", "900", "0", "0", "7")]
    [InlineData("100", "800", "100", "600", "800", "0", "0", "7")]
    [InlineData("100", "0", "100", "1000", "0", "0", "0", "7")]
    [InlineData("200", "1800", "100", "0", "0", "100", "1800", "18")]
    [InlineData("3", "0.02", "1", "0.01", "0.01", "2", "0.01", "0.005")]
    public void R_INV_07_D_91_an_outbound_movement_at_a_given_amount_takes_it_as_far_as_the_value_goes_and_the_whole_value_with_the_last_stock(
        string onHand, string value, string quantity, string asked, string taken, string left, string leftValue, string average)
    {
        Costing costing = MovingAverageCost.OutboundAtAmount(new CostState(D(onHand), D(value), 7m), D(quantity), D(asked));

        Assert.Equal((-D(taken), new CostState(D(left), D(leftValue), D(average))), (costing.CostAmount, costing.Next));

        static decimal D(string text) => decimal.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
    }

    [Fact]
    public void R_INV_03_D_91_an_outbound_movement_at_a_given_amount_takes_no_more_than_there_is_and_no_negative_amount()
    {
        CostState state = new(10m, 50m, 5m);

        Assert.Throws<ArgumentOutOfRangeException>(() => MovingAverageCost.OutboundAtAmount(state, 11m, 1m));
        Assert.Throws<ArgumentOutOfRangeException>(() => MovingAverageCost.OutboundAtAmount(state, 0m, 1m));
        Assert.Throws<ArgumentOutOfRangeException>(() => MovingAverageCost.OutboundAtAmount(state, 1m, -0.01m));
    }

    // ---- P9-12 -----------------------------------------------------------------------------------------------------

    [Fact]
    public void P9_12_R_LED_01_the_originals_of_the_documents_own_lines_match_with_their_two_accounts_and_a_zero_cost_line_with_none()
    {
        StockLine costed = Line(1, -5m);
        StockLine free = Line(2, -1m);
        StoredInventoryEntry entry = Entry(costed, 10m);
        StoredInventoryEntry freeEntry = Entry(free, 0m) with { JournalEntryId = null };

        IReadOnlyDictionary<Guid, OriginalPosting> originals = ReversalStore.Match(Document, Sek, [costed, free], [freeEntry, entry], [Posting(costed, -10m), Posting(costed, 10m)]);

        Assert.Equal((entry, 10m, -10m), (originals[costed.LineId].Entry, originals[costed.LineId].Accounts!.Debit.Amount, originals[costed.LineId].Accounts!.Credit.Amount));
        Assert.Equal(new OriginalPosting(freeEntry, null), originals[free.LineId]);
    }

    public static TheoryData<string> Mismatches() =>
    [
        "no posted line", "no entry", "two entries", "entry is a reversal", "other item", "other quantity", "journal of another document", "journal is a reversal",
        "two journal entries", "one journal line", "three journal lines", "other amount", "no role", "no rule", "other currency", "costed without journal lines", "journal lines without a cost",
        "entry of another journal",
    ];

    [Theory]
    [MemberData(nameof(Mismatches))]
    public void P9_12_R_LED_01_an_original_that_does_not_match_its_line_throws_and_no_entry_of_another_document_is_ever_linked(string mismatch)
    {
        StockLine line = Line(1, -5m);
        StoredInventoryEntry entry = Entry(line, 10m);
        StoredJournalLine debit = Posting(line, 10m);
        StoredJournalLine credit = Posting(line, -10m);
        (StockLine[] Lines, StoredInventoryEntry[] Entries, StoredJournalLine[] Journal) broken = mismatch switch
        {
            "no posted line" => ([], [entry], [debit, credit]),
            "no entry" => ([line], [], [debit, credit]),
            "two entries" => ([line], [entry, entry with { Id = Guid.NewGuid() }], [debit, credit]),
            "entry is a reversal" => ([line], [entry with { ReversalOfEntryId = Guid.NewGuid() }], [debit, credit]),
            "other item" => ([line], [entry with { Key = Key with { ItemId = Guid.NewGuid() } }], [debit, credit]),
            "other quantity" => ([line], [entry with { QuantityBase = 4m }], [debit, credit]),
            "journal of another document" => ([line], [entry], [debit with { SourceDocumentId = Guid.NewGuid() }, credit]),
            "journal is a reversal" => ([line], [entry], [debit with { ReversalOfEntryId = Guid.NewGuid() }, credit]),
            "two journal entries" => ([line], [entry], [debit, credit, credit with { JournalEntryId = Guid.NewGuid(), SourceLineId = Guid.NewGuid() }]),
            "one journal line" => ([line], [entry], [debit]),
            "three journal lines" => ([line], [entry], [debit, credit, credit]),
            "other amount" => ([line], [entry], [debit with { Amount = 9m }, credit]),
            "no role" => ([line], [entry], [debit with { AccountRole = null }, credit]),
            "no rule" => ([line], [entry], [debit, credit with { PostingRuleId = null }]),
            "other currency" => ([line], [entry], [debit with { Currency = "EUR" }, credit]),
            "costed without journal lines" => ([line], [entry], []),
            "journal lines without a cost" => ([line], [entry with { CostAmount = 0m }], [debit, credit]),
            "entry of another journal" => ([line], [entry with { JournalEntryId = Guid.NewGuid() }], [debit, credit]),
            _ => throw new ArgumentOutOfRangeException(nameof(mismatch), mismatch, null),
        };

        Assert.Throws<InvalidOperationException>(() => ReversalStore.Match(Document, Sek, broken.Lines, broken.Entries, broken.Journal));
    }

    private static StockLine Line(int number, decimal quantity) => new(Guid.NewGuid(), number, Key, quantity);

    /// <summary>The original entry of a reversal line: the opposite of its quantity.</summary>
    private static StoredInventoryEntry Entry(StockLine line, decimal cost) =>
        new(Guid.NewGuid(), line.LineId, line.Key, -line.QuantityBase, cost, BusinessDate.Parse("2026-06-15"), Journal, null);

    private static StoredJournalLine Posting(StockLine line, decimal amount) =>
        new(Journal, Document, null, line.LineId, Guid.NewGuid(), amount > 0 ? "INVENTORY" : "INVENTORY_ADJUSTMENT", Guid.NewGuid(), amount, Sek);
}
