using System.Collections.Concurrent;

namespace Themis.Integration.Tests.Invariants;

/// <summary>The comparison of <see cref="StockWatch"/> fails on what it claims to find and says what it made and what it skipped (MC-5, merge controls task).</summary>
[Trait("Category", "Invariant")]
public sealed class StockWatchTests
{
    private static readonly Guid Company = Guid.NewGuid();
    private static readonly Guid Item = Guid.NewGuid();
    private static readonly StockWatch.StockKey Available = new(Item, Guid.NewGuid(), null, "Available");
    private static readonly StockWatch.StockKey Blocked = Available with { Status = "Blocked" };

    private readonly ConcurrentDictionary<string, long> _counts = new(StringComparer.Ordinal);
    private readonly StockWatch _watch;

    public StockWatchTests() => _watch = new StockWatch(string.Empty, _counts);

    [Fact]
    public void R_LED_01_a_reversal_that_brings_the_quantity_back_is_compared_and_counted()
    {
        Guid document = Guid.NewGuid();
        Assert.Null(After(document, available: 5));
        Assert.Null(After(document, available: 0, reversal: true));
        Assert.Equal((1, 1, 0), Counts());
    }

    [Fact]
    public void R_LED_01_a_reversal_that_moves_another_quantity_or_another_status_is_reported()
    {
        Guid document = Guid.NewGuid();
        Assert.Null(After(document, available: 5));
        Assert.Contains("the reversal moved -4", After(document, available: 1, reversal: true), StringComparison.Ordinal);

        Guid second = Guid.NewGuid();
        Assert.Null(After(second, available: 6));
        Assert.NotNull(After(second, available: 1, blocked: -1, reversal: true));
    }

    [Fact]
    public void R_LED_01_a_quantity_another_document_moved_in_between_is_counted_as_skipped_and_the_moved_quantity_is_still_compared()
    {
        Guid document = Guid.NewGuid();
        Assert.Null(After(document, available: 5));
        Assert.Null(After(Guid.NewGuid(), available: 7));
        Assert.Null(After(document, available: 2, reversal: true));
        Assert.Equal((1, 0, 1), Counts());
    }

    [Fact]
    public void D_75_a_status_change_that_moves_the_stock_value_of_an_item_is_reported()
    {
        Assert.Null(After(Guid.NewGuid(), available: 5, value: 10));
        Assert.Null(After(Guid.NewGuid(), available: 3, blocked: 2, value: 10, statusChange: true));
        Assert.Contains("moved the stock value", After(Guid.NewGuid(), available: 5, value: 10.01m, statusChange: true), StringComparison.Ordinal);
        Assert.Equal(1, _counts[StockWatch.StatusChangeChecked]);
    }

    private string? After(Guid document, decimal available, decimal blocked = 0, decimal value = 0, bool reversal = false, bool statusChange = false) =>
        _watch.After(document, reversal, statusChange, new Dictionary<StockWatch.StockKey, decimal> { [Available] = available, [Blocked] = blocked }, new Dictionary<(Guid Company, Guid Item), decimal> { [(Company, Item)] = value });

    private (long Reversals, long Compared, long Skipped) Counts() =>
        (_counts.GetValueOrDefault(StockWatch.ReversalChecked), _counts.GetValueOrDefault(StockWatch.QuantityCompared), _counts.GetValueOrDefault(StockWatch.QuantitySkipped));
}
