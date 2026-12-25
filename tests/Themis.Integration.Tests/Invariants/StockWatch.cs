using System.Collections.Concurrent;
using System.Globalization;
using Npgsql;

namespace Themis.Integration.Tests.Invariants;

/// <summary>
/// What a random run compares after every posting and every reversal (MC-5, merge controls task; R-LED-01, D-74, D-75), read from
/// kernel.stock_balance and kernel.item_cost_state, which I-03 and I-04 tie to the ledger after the same command.
/// After a reversal, always: per item, warehouse, lot and stock status the reversal moved exactly the opposite of what the posting of
/// its document moved, and nothing else. After a reversal, per item, warehouse, lot and stock status its document moved: the quantity is
/// what it was before that posting. That comparison is skipped where another document moved the same item, warehouse, lot and stock status
/// between the two, because its quantity then rightly remains. After the posting and the reversal of a status change: the stock value
/// of every item is unchanged in every company (a warehouse belongs to one company, so the other keys need no company). Each check made or skipped is counted.
/// </summary>
internal sealed class StockWatch(string connectionString, ConcurrentDictionary<string, long> counts)
{
    public const string ReversalChecked = "reversals that took back exactly what the posting moved";
    public const string QuantityCompared = "quantities equal to those before the posting";
    public const string QuantitySkipped = "quantities not compared, moved by another document in between";
    public const string StatusChangeChecked = "status changes that left every stock value unchanged";

    private readonly Dictionary<Guid, Posting> _postings = [];
    private readonly List<Dictionary<StockKey, decimal>> _movements = [];
    private Dictionary<StockKey, decimal> _quantities = [];
    private Dictionary<(Guid Company, Guid Item), decimal> _values = [];

    internal readonly record struct StockKey(Guid Item, Guid Warehouse, Guid? Lot, string Status);

    private sealed record Posting(int Movement, Dictionary<StockKey, decimal> Before);

    /// <summary>Compares the stock after a successful posting or reversal of <paramref name="document"/> with the stock before it; the first difference, or null.</summary>
    public async Task<string?> AfterAsync(Guid document, bool reversal, bool statusChange, CancellationToken cancellationToken)
    {
        (Dictionary<StockKey, decimal> quantities, Dictionary<(Guid Company, Guid Item), decimal> values) = await ReadAsync(cancellationToken);
        return After(document, reversal, statusChange, quantities, values);
    }

    /// <summary>The comparison itself, on the stock as read.</summary>
    internal string? After(Guid document, bool reversal, bool statusChange, Dictionary<StockKey, decimal> quantities, Dictionary<(Guid Company, Guid Item), decimal> values)
    {
        (Dictionary<StockKey, decimal> before, Dictionary<(Guid Company, Guid Item), decimal> valuesBefore) = (_quantities, _values);
        (_quantities, _values) = (quantities, values);
        Dictionary<StockKey, decimal> moved = quantities.Keys.Union(before.Keys)
            .Select(key => (Key: key, Quantity: quantities.GetValueOrDefault(key) - before.GetValueOrDefault(key)))
            .Where(change => change.Quantity != 0)
            .ToDictionary(change => change.Key, change => change.Quantity);
        _movements.Add(moved);

        if (statusChange)
        {
            foreach ((Guid Company, Guid Item) item in values.Keys.Union(valuesBefore.Keys))
            {
                if (values.GetValueOrDefault(item) != valuesBefore.GetValueOrDefault(item))
                {
                    return Invariant($"the status change moved the stock value of item {item.Item} in company {item.Company} from {valuesBefore.GetValueOrDefault(item)} to {values.GetValueOrDefault(item)} (D-75).");
                }
            }

            Count(StatusChangeChecked);
        }

        if (!reversal)
        {
            _postings[document] = new Posting(_movements.Count - 1, before);
            return null;
        }

        Posting posting = _postings[document];
        Dictionary<StockKey, decimal> original = _movements[posting.Movement];
        foreach (StockKey key in original.Keys.Union(moved.Keys))
        {
            if (moved.GetValueOrDefault(key) != -original.GetValueOrDefault(key))
            {
                return Invariant($"the reversal moved {moved.GetValueOrDefault(key)} of {key}; the posting moved {original.GetValueOrDefault(key)} (R-LED-01, D-74).");
            }
        }

        Count(ReversalChecked);
        foreach (StockKey key in original.Keys)
        {
            if (_movements.Skip(posting.Movement + 1).SkipLast(1).Any(other => other.ContainsKey(key)))
            {
                Count(QuantitySkipped);
                continue;
            }

            if (quantities.GetValueOrDefault(key) != posting.Before.GetValueOrDefault(key))
            {
                return Invariant($"the quantity of {key} is {quantities.GetValueOrDefault(key)} after the reversal and was {posting.Before.GetValueOrDefault(key)} before the posting (R-LED-01, D-74).");
            }

            Count(QuantityCompared);
        }

        return null;
    }

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

    private void Count(string check) => counts.AddOrUpdate(check, 1, (_, count) => count + 1);

    private async Task<(Dictionary<StockKey, decimal> Quantities, Dictionary<(Guid Company, Guid Item), decimal> Values)> ReadAsync(CancellationToken cancellationToken)
    {
        Dictionary<StockKey, decimal> quantities = [];
        Dictionary<(Guid Company, Guid Item), decimal> values = [];
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(connectionString, cancellationToken);
        await using NpgsqlCommand command = new("SELECT item_id, warehouse_id, stock_status, on_hand_base, lot_id FROM kernel.stock_balance; SELECT company_id, item_id, inventory_value FROM kernel.item_cost_state", connection);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            quantities.Add(new StockKey(reader.GetGuid(0), reader.GetGuid(1), reader.IsDBNull(4) ? null : reader.GetGuid(4), reader.GetString(2)), reader.GetDecimal(3));
        }

        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            values.Add((reader.GetGuid(0), reader.GetGuid(1)), reader.GetDecimal(2));
        }

        return (quantities, values);
    }
}
