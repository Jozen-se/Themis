using System.Globalization;

namespace Themis.Kernel.Primitives;

/// <summary>
/// An exchange rate (Phase 0 Specification, Data types; milestone 3 step 2, P32-1): an exact decimal of at most 10 digits before
/// and 10 after the decimal point, the column numeric(20,10) (R-MON-01, D-37). A value outside that is refused, never rounded;
/// zeros at the end do not count and are not kept. That a rate is above zero is a rule of the attribute that holds it, not of
/// this type.
/// </summary>
public readonly record struct Rate
{
    public const int Precision = 20;
    public const int Scale = 10;
    public const string OutOfRangeCode = "value_out_of_range";

    private Rate(decimal value)
    {
        Value = value;
    }

    /// <summary>1, the rate of a currency to itself.</summary>
    public static Rate One { get; } = new(1m);

    public decimal Value { get; }

    /// <summary>The rate, or 400 value_out_of_range naming the field when the value does not fit numeric(20,10) exactly.</summary>
    public static Result<Rate> Create(decimal value, string field)
    {
        if (TryFrom(value, out Rate rate))
        {
            return rate;
        }

        return Error.Validation(OutOfRangeCode, $"{field} holds at most {Precision - Scale} digits before and {Scale} after the decimal point.",
            details: new Dictionary<string, string>(StringComparer.Ordinal) { ["field"] = field });
    }

    public static Rate From(decimal value) =>
        TryFrom(value, out Rate rate) ? rate : throw new ArgumentOutOfRangeException(nameof(value), value, $"A rate holds at most {Precision - Scale} digits before and {Scale} after the decimal point.");

    /// <summary>Reads what <see cref="ToString"/> writes: digits with an optional sign and decimal point, no exponent.</summary>
    public static Rate Parse(string text) =>
        From(decimal.Parse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture));

    public override string ToString() => Value.ToString(CultureInfo.InvariantCulture);

    private static bool TryFrom(decimal value, out Rate rate)
    {
        // The value is compared, not its scale: 1.00000000000 has eleven decimals and is 1.
        bool fits = DecimalBounds.FitsNumeric(value, Precision, Scale) && decimal.Round(value, Scale) == value;
        rate = fits ? new Rate(DecimalRounding.Trim(value)) : default;
        return fits;
    }
}
