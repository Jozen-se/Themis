using System.Globalization;

namespace Themis.Kernel.Primitives;

/// <summary>
/// The price of a document line for its price unit quantity (Phase 0 Specification, Data types; milestone 3 step 5, S5-3): an exact decimal of
/// at most 14 digits before and 6 after the decimal point, the column numeric(20,6) (R-MON-01, D-37). A value outside that is refused, never
/// rounded; zeros at the end do not count and are not kept. That a price is not negative is a rule of the attribute that holds it, not of
/// this type. An amount of money is not a unit price: it has the currency's minor units.
/// </summary>
public readonly record struct UnitPrice
{
    public const int Precision = 20;
    public const int Scale = 6;
    public const string OutOfRangeCode = "value_out_of_range";

    private UnitPrice(decimal value)
    {
        Value = value;
    }

    public decimal Value { get; }

    /// <summary>The unit price, or 400 value_out_of_range naming the field when the value does not fit numeric(20,6) exactly.</summary>
    public static Result<UnitPrice> Create(decimal value, string field)
    {
        if (TryFrom(value, out UnitPrice price))
        {
            return price;
        }

        return Error.Validation(OutOfRangeCode, $"{field} holds at most {Precision - Scale} digits before and {Scale} after the decimal point.",
            details: new Dictionary<string, string>(StringComparer.Ordinal) { ["field"] = field });
    }

    public static UnitPrice From(decimal value) =>
        TryFrom(value, out UnitPrice price) ? price : throw new ArgumentOutOfRangeException(nameof(value), value, $"A unit price holds at most {Precision - Scale} digits before and {Scale} after the decimal point.");

    /// <summary>Reads what <see cref="ToString"/> writes: digits with an optional sign and decimal point, no exponent.</summary>
    public static UnitPrice Parse(string text) =>
        From(decimal.Parse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture));

    public override string ToString() => Value.ToString(CultureInfo.InvariantCulture);

    private static bool TryFrom(decimal value, out UnitPrice price)
    {
        // The value is compared, not its scale: 1.00000 has five decimals and is 1.
        bool fits = DecimalBounds.FitsNumeric(value, Precision, Scale) && decimal.Round(value, Scale) == value;
        price = fits ? new UnitPrice(DecimalRounding.Trim(value)) : default;
        return fits;
    }
}
