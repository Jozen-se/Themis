using System.Globalization;

namespace Themis.Kernel.Primitives;

/// <summary>
/// A percentage (Phase 0 Specification, Data types; milestone 3 step 3, P33-7): an exact decimal of at most 3 digits before and 4 after the
/// decimal point, the column numeric(7,4), where 25 is 25 % (R-MON-01, D-37). A value outside that is refused, never rounded; zeros at the
/// end do not count and are not kept. Which percentages are allowed, such as 0 to 100, is a rule of the attribute that holds it, not of
/// this type.
/// </summary>
public readonly record struct Percent
{
    public const int Precision = 7;
    public const int Scale = 4;
    public const string OutOfRangeCode = "value_out_of_range";

    private Percent(decimal value)
    {
        Value = value;
    }

    public decimal Value { get; }

    /// <summary>The percentage, or 400 value_out_of_range naming the field when the value does not fit numeric(7,4) exactly.</summary>
    public static Result<Percent> Create(decimal value, string field)
    {
        if (TryFrom(value, out Percent percent))
        {
            return percent;
        }

        return Error.Validation(OutOfRangeCode, $"{field} holds at most {Precision - Scale} digits before and {Scale} after the decimal point.",
            details: new Dictionary<string, string>(StringComparer.Ordinal) { ["field"] = field });
    }

    public static Percent From(decimal value) =>
        TryFrom(value, out Percent percent) ? percent : throw new ArgumentOutOfRangeException(nameof(value), value, $"A percentage holds at most {Precision - Scale} digits before and {Scale} after the decimal point.");

    /// <summary>Reads what <see cref="ToString"/> writes: digits with an optional sign and decimal point, no exponent.</summary>
    public static Percent Parse(string text) =>
        From(decimal.Parse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture));

    public override string ToString() => Value.ToString(CultureInfo.InvariantCulture);

    private static bool TryFrom(decimal value, out Percent percent)
    {
        // The value is compared, not its scale: 1.00000 has five decimals and is 1.
        bool fits = DecimalBounds.FitsNumeric(value, Precision, Scale) && decimal.Round(value, Scale) == value;
        percent = fits ? new Percent(DecimalRounding.Trim(value)) : default;
        return fits;
    }
}
