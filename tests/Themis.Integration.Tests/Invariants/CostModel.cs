using System.Collections.Concurrent;
using System.Globalization;
using System.Numerics;
using Npgsql;

namespace Themis.Integration.Tests.Invariants;

/// <summary>
/// An independent model of the moving average (FX-6 of the retest fix brief, RT-09; R-INV-05, R-INV-07, R-INV-08, R-INV-09, D-74, D-75):
/// what a random run expects every posting and every reversal to have written, computed from the document's own lines by the algorithm of
/// the Phase 0 Specification. It is written from the Specification and shares no code with the posting service or the kernel's rounding:
/// the invariant queries compare the ledger with itself, so a posting that costs every line wrongly in the same way keeps them all true.
/// It carries its own quantity, value and average per company and item from document to document, and compares after each one:
/// the entries (quantity, cost, unit cost), the journal lines of each line, every cost state row of every company (so also those the
/// document must not touch), and the last entry each cost state and balance row names (RT-13; Specification, Caches, and step 5).
/// The rounding mode and the currency's decimals come from <see cref="PropertyCompany"/>, not from the database, which is checked against it.
/// The posted lines of the document are compared too: their cost and unit cost are those of their entries, 0 on a status change, and a
/// reversal leaves them as they were. Amounts are compared for equality. The stored average and unit cost may differ from the exact value
/// in one case only (<see cref="Accepts"/>): the quotient cut to what the decimal type holds, 28 or 29 significant digits, is an exact half
/// of the tenth decimal and the exact value is not (the limit step 6 states); those are counted.
/// Not covered: whether a refused command should have been accepted, which account or rule a journal line has, manual journals, and the
/// concurrent variant, whose order of recording the test does not know.
/// </summary>
internal sealed class CostModel(string connectionString, ConcurrentDictionary<string, long> counts)
{
    public const string Compared = "postings and reversals compared with the cost model";
    public const string LongQuotient = "averages and unit costs whose exact quotient has more than 28 digits";
    public const string LastDecimal = "of those, stored with another last decimal than the exact value";

    /// <summary>What the run must have done at least once whatever its seed (RR-149), counted from the documents themselves.</summary>
    public const string InFractions = "postings and reversals of a quantity with decimals";
    public const string InTwoCompanies = "postings and reversals of an item another company stocks too";
    public const string ReversedAtCost = "reversals of a document that had a cost";

    /// <summary>What the receipts' reversals did (D-91), which the run of receipts asks for.</summary>
    public const string WithoutDifference = "receipt lines reversed without a difference";
    public const string WithDifference = "receipt lines reversed with a credit difference";
    public const string WithDebitDifference = "receipt lines reversed with a debit difference";

    private const int UnitCostDecimals = 10;

    private readonly Dictionary<(Guid Company, Guid Item), Stock> _stock = [];
    private readonly Dictionary<Guid, decimal> _postedCost = [];
    private readonly Dictionary<Guid, (decimal Cost, decimal UnitCost)> _postedLines = [];
    private readonly Dictionary<(Guid Company, Guid Item), Guid> _lastCosted = [];
    private readonly Dictionary<BalanceKey, Guid> _lastMoved = [];
    private readonly HashSet<Guid> _companies = [];

    /// <summary>Quantity, value and average of an item in a company; no average before the first inbound line.</summary>
    internal readonly record struct Stock(decimal Quantity, decimal Value, decimal? Average);

    /// <summary>A line of the document: <paramref name="ToStatus"/> is set for a status change only.</summary>
    private sealed record Line(Guid Id, int Number, Guid Item, Guid Warehouse, Guid? Lot, string Status, string? ToStatus, decimal Quantity, decimal? EnteredUnitCost, decimal? UnitCost, decimal? CostAmount, decimal? NetAmount);

    private sealed record Entry(Guid Id, Guid Line, Guid Item, Guid Warehouse, Guid? Lot, string Status, decimal Quantity, decimal Cost, decimal UnitCost);

    private readonly record struct BalanceKey(Guid Company, Guid Item, Guid Warehouse, Guid? Lot, string Status);

    /// <summary>One movement the model expects, in the order it is recorded; <paramref name="Costed"/> is false for the two of a status change, and <paramref name="Received"/> is what a reversed receipt line had cost (D-91).</summary>
    private readonly record struct Movement(Line Line, string Status, decimal Quantity, decimal Cost, bool Costed, decimal? Received = null);

    /// <summary>Compares what a successful POST or REVERSE of <paramref name="document"/> wrote with what the model expects; the first difference, or null.</summary>
    public async Task<string?> AfterAsync(Guid document, PropertyCompany company, bool reversal, CancellationToken cancellationToken)
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(connectionString, cancellationToken);
        if (_companies.Add(company.Id) && await CompanyDifferenceAsync(connection, company, cancellationToken) is { } fixture)
        {
            return fixture;
        }

        // Printed at the end of the run also when it stays 0.
        counts.TryAdd(LastDecimal, 0);
        IReadOnlyList<Line> lines = await RowsAsync(connection,
            "SELECT id, line_number, item_id, warehouse_id, lot_id, stock_status, to_stock_status, quantity_base, entered_unit_cost, unit_cost, cost_amount, line_net_amount FROM kernel.document_line WHERE document_id = @document AND line_status <> 'Cancelled'",
            reader => new Line(reader.GetGuid(0), reader.GetInt32(1), reader.GetGuid(2), reader.GetGuid(3), Nullable(reader, 4), reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6), reader.GetDecimal(7), reader.IsDBNull(8) ? null : reader.GetDecimal(8), reader.IsDBNull(9) ? null : reader.GetDecimal(9), reader.IsDBNull(10) ? null : reader.GetDecimal(10), reader.IsDBNull(11) ? null : reader.GetDecimal(11)),
            cancellationToken, ("document", document));
        List<Entry> entries = await RowsAsync(connection,
            "SELECT e.id, e.source_line_id, e.item_id, e.warehouse_id, e.lot_id, e.stock_status, e.quantity_base, e.cost_amount, e.unit_cost FROM kernel.inventory_entry e JOIN kernel.document_line l ON l.id = e.source_line_id WHERE l.document_id = @document AND (e.reversal_of_entry_id IS NOT NULL) = @reversal",
            reader => new Entry(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetGuid(3), Nullable(reader, 4), reader.GetString(5), reader.GetDecimal(6), reader.GetDecimal(7), reader.GetDecimal(8)),
            cancellationToken, ("document", document), ("reversal", reversal));
        ILookup<Guid, (string? Role, decimal Amount)> journal = (await RowsAsync(connection,
            "SELECT j.source_line_id, j.account_role, j.amount FROM kernel.journal_line j JOIN kernel.journal_entry e ON e.id = j.journal_entry_id WHERE e.source_document_id = @document AND (e.reversal_of_entry_id IS NOT NULL) = @reversal",
            reader => (Line: reader.GetGuid(0), Role: reader.IsDBNull(1) ? null : reader.GetString(1), Amount: reader.GetDecimal(2)),
            cancellationToken, ("document", document), ("reversal", reversal))).ToLookup(row => row.Line, row => (row.Role, row.Amount));

        bool atCost = false;
        foreach (Movement movement in Expected(company, lines, reversal))
        {
            atCost |= movement.Cost != 0;
            Line line = movement.Line;
            Entry? entry = entries.Find(candidate => candidate.Line == line.Id && (candidate.Item, candidate.Warehouse, candidate.Lot, candidate.Status, candidate.Quantity) == (line.Item, line.Warehouse, line.Lot, movement.Status, movement.Quantity));
            if (entry is null)
            {
                return Text($"line {line.Number}: no entry of {movement.Quantity} {movement.Status}; the entries are {string.Join(", ", entries.Where(candidate => candidate.Line == line.Id))}.");
            }

            entries.Remove(entry);
            if (entry.Cost != movement.Cost)
            {
                return Text($"line {line.Number}: the entry of {movement.Quantity} costs {entry.Cost} and the model expects {movement.Cost} (R-INV-05, R-INV-07, R-MON-02).");
            }

            Fraction unitCost = movement.Cost == 0 ? default : Fraction.Of(movement.Cost) / Fraction.Of(movement.Quantity);
            if (!SameAtTenDecimals(entry.UnitCost, unitCost))
            {
                return Text($"line {line.Number}: the unit cost is {entry.UnitCost} and the model expects {unitCost.Round(UnitCostDecimals, awayFromZero: true)}.");
            }

            if (!reversal)
            {
                // Both entries of a status change cost 0, so either gives the line's values.
                _postedLines[line.Id] = (movement.Cost, entry.UnitCost);
            }

            _lastMoved[new BalanceKey(company.Id, line.Item, line.Warehouse, line.Lot, movement.Status)] = entry.Id;
            if (movement.Costed)
            {
                _lastCosted[(company.Id, line.Item)] = entry.Id;
            }

            // E-01, E-02, E-14 and the reversals: the INVENTORY line carries the entry's cost, the other line the opposite; no cost, no lines (I-02, I-08).
            if (movement.Received is { } received)
            {
                if (ReversedReceiptDifference(movement, received, journal[line.Id]) is { } mirror)
                {
                    return mirror;
                }

                continue;
            }

            decimal[] expected = movement.Cost == 0 ? [] : [movement.Cost, -movement.Cost];
            decimal[] actual = [.. journal[line.Id].OrderBy(row => row.Role == "INVENTORY" ? 0 : 1).Select(row => row.Amount)];
            if (!actual.SequenceEqual(expected) || (actual.Length > 0 && journal[line.Id].Count(row => row.Role == "INVENTORY") != 1))
            {
                return Text($"line {line.Number}: the journal lines are {string.Join(", ", journal[line.Id])} and the model expects INVENTORY {movement.Cost} and the opposite.");
            }
        }

        if (entries.Count > 0)
        {
            return Text($"entries no line of the document explains: {string.Join(", ", entries)}.");
        }

        // R-DOC-05: the posted line repeats the cost and unit cost of its entry, and a reversal does not touch it (D-74).
        if (lines.FirstOrDefault(line => (line.CostAmount, line.UnitCost) != _postedLines[line.Id]) is { } wrong)
        {
            return Text($"line {wrong.Number}: the document line holds cost {wrong.CostAmount} at unit cost {wrong.UnitCost} and its posting has {_postedLines[wrong.Id]} (R-DOC-05).");
        }

        string? difference = await CacheDifferenceAsync(connection, cancellationToken);
        if (difference is null)
        {
            Count(Compared);
            CountIf(InFractions, lines.Any(line => line.Quantity != decimal.Truncate(line.Quantity)));
            CountIf(InTwoCompanies, lines.Any(line => _stock.Keys.Any(key => key.Item == line.Item && key.Company != company.Id)));
            CountIf(ReversedAtCost, reversal && atCost);
        }

        return difference;
    }

    /// <summary>
    /// The journal lines of a reversed receipt line (D-91; purchasing specification, section 7): the accrual takes the whole cost of the receipt, INVENTORY what the stock gave, and the
    /// difference line the rest; an amount of 0 has no line.
    /// </summary>
    private string? ReversedReceiptDifference(Movement movement, decimal received, IEnumerable<(string? Role, decimal Amount)> journal)
    {
        decimal rest = -(received + movement.Cost);
        (string, decimal)[] expected = [.. new[] { ("GOODS_RECEIVED_NOT_INVOICED", received), ("INVENTORY", movement.Cost), ("RECEIPT_REVERSAL_DIFFERENCE", rest) }.Where(line => line.Item2 != 0)];
        (string, decimal)[] actual = [.. journal.Select(row => (row.Role ?? string.Empty, row.Amount)).OrderBy(row => row.Item1, StringComparer.Ordinal)];
        Count(rest == 0 ? WithoutDifference : rest < 0 ? WithDifference : WithDebitDifference);
        return actual.SequenceEqual(expected)
            ? null
            : Text($"line {movement.Line.Number}: the journal lines of the reversed receipt are {string.Join(", ", actual)} and the model expects {string.Join(", ", expected)}.");
    }

    /// <summary>
    /// Whether the reversal of the receipt is refused although the stock is there: a line that cost 0 would take the last stock with a value (R-PP-03, D-91). The state the model carries does not change.
    /// </summary>
    public bool LacksAccounts(Guid company, IReadOnlyList<(Guid Line, Guid Item, decimal Quantity)> lines)
    {
        Dictionary<Guid, Stock> states = [];
        foreach ((Guid line, Guid item, decimal quantity) in lines)
        {
            Stock before = states.TryGetValue(item, out Stock carried) ? carried : _stock.GetValueOrDefault((company, item));
            decimal taken = Mirror(before, quantity, _postedCost[line]);
            if (_postedCost[line] == 0 && taken != 0)
            {
                return true;
            }

            states[item] = After(before, -quantity, -taken);
        }

        return false;
    }

    /// <summary>What a reversed receipt line takes out of the stock: all of it with the last piece, else what the receipt brought, if there is that much.</summary>
    private static decimal Mirror(Stock before, decimal quantity, decimal received) => before.Quantity == quantity || received > before.Value ? before.Value : received;

    /// <summary>
    /// The movements in recording order (R-INV-09), each costed on the state the one before left. A posting takes its lines by number. A
    /// reversal first brings back what the document took out, then takes out what it brought in, each by number, so that stock is there to
    /// take (D-74); a status change is undone from its last line to its first (D-75).
    /// </summary>
    private IEnumerable<Movement> Expected(PropertyCompany company, IReadOnlyList<Line> lines, bool reversal)
    {
        foreach (Line line in lines.Where(line => line.ToStatus is not null).OrderBy(line => reversal ? -line.Number : line.Number))
        {
            // Step 5: quantity moves between the statuses; value and average stay (R-INV-08).
            (string from, string to) = reversal ? (line.ToStatus!, line.Status) : (line.Status, line.ToStatus!);
            yield return new Movement(line, from, -line.Quantity, 0m, Costed: false);
            yield return new Movement(line, to, line.Quantity, 0m, Costed: false);
        }

        foreach (Line line in lines.Where(line => line.ToStatus is null).OrderBy(line => reversal && line.Quantity > 0 ? 1 : 0).ThenBy(line => line.Number))
        {
            Stock before = _stock.GetValueOrDefault((company.Id, line.Item));
            decimal quantity = reversal ? -line.Quantity : line.Quantity;
            // D-56, D-74: what comes back, comes back at the cost it left with. D-91 (E-14): a goods receipt line costs its net amount, already in the company's minor units, and its reversal follows the mirror rule.
            decimal? received = reversal && line.NetAmount is not null ? _postedCost[line.Id] : null;
            decimal cost = received is { } amount ? -Mirror(before, line.Quantity, amount) : reversal && quantity > 0 ? -_postedCost[line.Id] : line.NetAmount ?? Cost(before, quantity, line.EnteredUnitCost, company);
            if (!reversal)
            {
                _postedCost[line.Id] = cost;
            }

            _stock[(company.Id, line.Item)] = After(before, quantity, cost);
            yield return new Movement(line, line.Status, quantity, cost, Costed: true, received);
        }
    }

    /// <summary>The signed cost of a movement (steps 1 to 3): the exact value rounded once to the currency's minor unit in the company's mode.</summary>
    internal static decimal Cost(Stock before, decimal quantity, decimal? enteredUnitCost, PropertyCompany company)
    {
        Fraction exact = quantity < 0 || (enteredUnitCost is null && before.Quantity > 0)
            ? Fraction.Of(quantity) * Fraction.Of(before.Value) / Fraction.Of(before.Quantity)
            : Fraction.Of(quantity) * Fraction.Of(enteredUnitCost ?? before.Average ?? throw new InvalidOperationException("A line without a cost was accepted for an item without stock or average (R-INV-05)."));
        // R-INV-07: a movement that empties the stock takes the whole value.
        return quantity == -before.Quantity ? -before.Value : exact.Round(company.CurrencyDecimals, company.RoundingMode == "HalfAwayFromZero");
    }

    /// <summary>The state after a movement (step 6): the average of what is left, at ten decimals; at zero stock the value is 0 and the last average stays.</summary>
    internal static Stock After(Stock before, decimal quantity, decimal cost)
    {
        (decimal left, decimal value) = (before.Quantity + quantity, before.Value + cost);
        return left > 0 ? new Stock(left, value, (Fraction.Of(value) / Fraction.Of(left)).Round(UnitCostDecimals, awayFromZero: true)) : new Stock(0m, 0m, before.Average);
    }

    private async Task<string?> CacheDifferenceAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        HashSet<(Guid, Guid)> unread = [.. _stock.Keys];
        foreach (((Guid Company, Guid Item) key, Stock stored, Guid? last) in await RowsAsync(connection,
                     "SELECT company_id, item_id, quantity_base, inventory_value, average_cost, last_inventory_entry_id FROM kernel.item_cost_state",
                     reader => ((reader.GetGuid(0), reader.GetGuid(1)), new Stock(reader.GetDecimal(2), reader.GetDecimal(3), reader.IsDBNull(4) ? null : reader.GetDecimal(4)), Nullable(reader, 5)), cancellationToken))
        {
            unread.Remove(key);
            Stock expected = _stock.GetValueOrDefault(key);
            bool sameAverage = expected.Quantity > 0 && stored.Average is { } average
                ? SameAtTenDecimals(average, Fraction.Of(expected.Value) / Fraction.Of(expected.Quantity))
                : stored.Average == expected.Average;
            if ((stored.Quantity, stored.Value) != (expected.Quantity, expected.Value) || !sameAverage)
            {
                return Text($"the cost state of item {key.Item} in company {key.Company} is {stored} and the model expects {expected} (R-INV-05, R-INV-09).");
            }

            // The next line at zero stock is costed at the stored average, whose last decimal may rightly differ.
            _stock[key] = expected with { Average = stored.Average };
            if (last != Last(_lastCosted, key))
            {
                return Text($"the cost state of item {key.Item} in company {key.Company} names entry {last} as its last and the last costed entry is {Last(_lastCosted, key)} (RT-13; Specification, Caches).");
            }
        }

        if (unread.Count > 0)
        {
            return Text($"no cost state row for company and item {string.Join(", ", unread)}.");
        }

        foreach ((BalanceKey key, Guid? last) in await RowsAsync(connection, "SELECT company_id, item_id, warehouse_id, lot_id, stock_status, last_inventory_entry_id FROM kernel.stock_balance",
                     reader => (new BalanceKey(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), Nullable(reader, 3), reader.GetString(4)), Nullable(reader, 5)), cancellationToken))
        {
            if (last != Last(_lastMoved, key))
            {
                return Text($"the balance row {key} names entry {last} as its last and the last entry of its key is {Last(_lastMoved, key)} (RT-13; Specification, Caches).");
            }
        }

        return null;
    }

    private static Guid? Last<TKey>(Dictionary<TKey, Guid> entries, TKey key)
        where TKey : notnull => entries.TryGetValue(key, out Guid entry) ? entry : null;

    /// <summary>The company's row and its currency's agree with <see cref="PropertyCompany"/>, so that a wrong fixture cannot hide a difference.</summary>
    private static async Task<string?> CompanyDifferenceAsync(NpgsqlConnection connection, PropertyCompany company, CancellationToken cancellationToken)
    {
        (string currency, string mode, int decimals) = (await RowsAsync(connection, "SELECT c.base_currency, c.rounding_mode, u.minor_units FROM kernel.company c JOIN kernel.currency u ON u.code = c.base_currency WHERE c.id = @company",
            reader => (reader.GetString(0), reader.GetString(1), reader.GetInt32(2)), cancellationToken, ("company", company.Id)))[0];
        return (currency, mode, decimals) == (company.Currency, company.RoundingMode, company.CurrencyDecimals)
            ? null
            : Text($"company {company.Code} is {currency} with {decimals} decimals in {mode}, and the test's own table says {company.Currency} with {company.CurrencyDecimals} in {company.RoundingMode}.");
    }

    private bool SameAtTenDecimals(decimal stored, Fraction exact)
    {
        CountIf(LongQuotient, exact.HasMoreThanTwentyEightDigits);
        bool accepted = Accepts(stored, exact, out bool lastDecimal);
        CountIf(LastDecimal, accepted && lastDecimal);
        return accepted;
    }

    /// <summary>
    /// True for the exact value at ten decimals, half away from zero, and for what the quotient as the decimal type holds it gives at ten
    /// decimals (<paramref name="lastDecimal"/> where that is another number). The two differ only where cutting the quotient to 28 or 29
    /// digits makes an exact half of the tenth decimal out of a value beside it; a truncated average is not accepted anywhere else (RR-149).
    /// </summary>
    internal static bool Accepts(decimal stored, Fraction exact, out bool lastDecimal)
    {
        lastDecimal = stored != exact.Round(UnitCostDecimals, awayFromZero: true);
        return !lastDecimal || stored == exact.AsDecimalQuotient().Round(UnitCostDecimals, awayFromZero: true);
    }

    private void CountIf(string check, bool made)
    {
        if (made)
        {
            Count(check);
        }
    }

    private void Count(string check) => counts.AddOrUpdate(check, 1, (_, count) => count + 1);

    private static string Text(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

    private static Guid? Nullable(NpgsqlDataReader reader, int column) => reader.IsDBNull(column) ? null : reader.GetGuid(column);

    private static async Task<List<T>> RowsAsync<T>(NpgsqlConnection connection, string sql, Func<NpgsqlDataReader, T> read, CancellationToken cancellationToken, params (string Name, object Value)[] parameters)
    {
        await using NpgsqlCommand command = new(sql, connection);
        foreach ((string name, object value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        List<T> rows = [];
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(read(reader));
        }

        return rows;
    }

    /// <summary>An exact fraction of whole numbers, in lowest terms with a positive denominator, so that nothing is rounded before the one rounding asked for.</summary>
    internal readonly record struct Fraction
    {
        private readonly BigInteger _numerator;
        private readonly BigInteger _belowOne;

        private Fraction(BigInteger numerator, BigInteger denominator)
        {
            BigInteger common = BigInteger.GreatestCommonDivisor(numerator, denominator) * denominator.Sign;
            _numerator = numerator / common;
            _belowOne = (denominator / common) - 1;
        }

        // The default value is then 0/1.
        private BigInteger Denominator => _belowOne + 1;

        /// <summary>The decimal as its digits over a power of ten, read from its text, which holds every digit it has.</summary>
        public static Fraction Of(decimal value)
        {
            string text = value.ToString(CultureInfo.InvariantCulture);
            int point = text.IndexOf('.', StringComparison.Ordinal);
            return new Fraction(BigInteger.Parse(text.Replace(".", string.Empty, StringComparison.Ordinal), CultureInfo.InvariantCulture), BigInteger.Pow(10, point < 0 ? 0 : text.Length - point - 1));
        }

        public static Fraction operator *(Fraction left, Fraction right) => new(left._numerator * right._numerator, left.Denominator * right.Denominator);

        public static Fraction operator /(Fraction left, Fraction right) => new(left._numerator * right.Denominator, left.Denominator * right._numerator);

        /// <summary>The nearest number with the given decimals; exactly between two, the one further from zero or the one whose last digit is even.</summary>
        public decimal Round(int decimals, bool awayFromZero)
        {
            BigInteger scaled = BigInteger.Abs(_numerator) * BigInteger.Pow(10, decimals);
            BigInteger below = scaled / Denominator;
            BigInteger twiceRest = 2 * (scaled - (below * Denominator));
            bool up = twiceRest > Denominator || (twiceRest == Denominator && (awayFromZero || !below.IsEven));
            string digits = (up ? below + 1 : below).ToString(CultureInfo.InvariantCulture).PadLeft(decimals + 1, '0');
            return decimal.Parse($"{(_numerator.Sign < 0 ? "-" : string.Empty)}{digits[..^decimals]}.{digits[^decimals..]}", NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
        }

        /// <summary>The nearest number the decimal type holds: at most 28 decimals and a coefficient below two to the 96th, so 28 or 29 significant digits; exactly between two, the even one.</summary>
        public Fraction AsDecimalQuotient()
        {
            for (int decimals = 28; ; decimals--)
            {
                BigInteger scale = BigInteger.Pow(10, decimals);
                BigInteger below = BigInteger.DivRem(BigInteger.Abs(_numerator) * scale, Denominator, out BigInteger rest);
                bool up = 2 * rest > Denominator || (2 * rest == Denominator && !below.IsEven);
                BigInteger coefficient = up ? below + 1 : below;
                if (coefficient < BigInteger.Pow(2, 96))
                {
                    return new Fraction(_numerator.Sign * coefficient, scale);
                }

                if (decimals == 0)
                {
                    throw new OverflowException("The quotient is beyond the decimal type.");
                }
            }
        }

        /// <summary>True for a fraction that never ends as a decimal number, and for one that ends after more than 28 significant digits.</summary>
        public bool HasMoreThanTwentyEightDigits
        {
            get
            {
                (BigInteger rest, int twos, int fives) = (Denominator, 0, 0);
                for (; rest.IsEven; rest /= 2)
                {
                    twos++;
                }

                for (; rest % 5 == 0; rest /= 5)
                {
                    fives++;
                }

                return !rest.IsOne || BigInteger.Abs(_numerator * BigInteger.Pow(10, Math.Max(twos, fives)) / Denominator) >= BigInteger.Pow(10, 28);
            }
        }
    }
}
