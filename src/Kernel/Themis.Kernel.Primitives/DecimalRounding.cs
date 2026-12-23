using System.Numerics;

namespace Themis.Kernel.Primitives;

/// <summary>Exact decimal rounding at the defined points (R-MON-02). Never used for intermediate results.</summary>
public static class DecimalRounding
{
    public static decimal Round(decimal value, int decimals, RoundingMode mode = RoundingMode.HalfAwayFromZero)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(decimals);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(decimals, 28);

        return mode switch
        {
            RoundingMode.HalfAwayFromZero => Math.Round(value, decimals, MidpointRounding.AwayFromZero),
            RoundingMode.HalfEven => Math.Round(value, decimals, MidpointRounding.ToEven),
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown rounding mode."),
        };
    }

    /// <summary>
    /// left x right / divisor as the exact value rounded once (R-MON-02; Specification, costing step 6; milestone 2 step 9,
    /// P9-13): computed on integers built from the decimals' mantissas, because the decimal type rounds a product or quotient
    /// of more than 28 to 29 digits itself, which would round such a cost twice, and overflows on a large product. Throws
    /// <see cref="OverflowException"/> only when the rounded result does not fit a decimal at the given decimals.
    /// </summary>
    public static decimal MultiplyDivide(decimal left, decimal right, decimal divisor, int decimals, RoundingMode mode)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(decimals);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(decimals, 28);
        (BigInteger leftMantissa, int leftScale) = DecimalBounds.Decompose(left);
        (BigInteger rightMantissa, int rightScale) = DecimalBounds.Decompose(right);
        (BigInteger divisorMantissa, int divisorScale) = DecimalBounds.Decompose(divisor);
        BigInteger numerator = leftMantissa * rightMantissa * BigInteger.Pow(10, divisorScale + decimals);
        BigInteger denominator = divisorMantissa * BigInteger.Pow(10, leftScale + rightScale);
        BigInteger quotient = BigInteger.DivRem(numerator, denominator, out BigInteger remainder);
        int half = (remainder * 2).CompareTo(denominator);
        bool up = mode switch
        {
            RoundingMode.HalfAwayFromZero => half >= 0,
            RoundingMode.HalfEven => half > 0 || (half == 0 && !quotient.IsEven),
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown rounding mode."),
        };
        // The conversion throws OverflowException when the rounded result does not fit a decimal.
        int[] bits = decimal.GetBits((decimal)(up ? quotient + 1 : quotient));
        bool negative = (decimal.Sign(left) * decimal.Sign(right) * decimal.Sign(divisor)) < 0;
        return new decimal(bits[0], bits[1], bits[2], negative, (byte)decimals);
    }

    /// <summary>The number of decimal places a value carries, as stored in its scale.</summary>
    public static int Scale(decimal value) => (decimal.GetBits(value)[3] >> 16) & 0xFF;

    /// <summary>The same value without trailing zeros: 0.125000 reads back as 0.125 (D-37).</summary>
    public static decimal Trim(decimal value) => value / 1.0000000000000000000000000000m;

    /// <summary>
    /// The same value at exactly the unit's decimals, as a quantity is shown in its unit (R-INV-02): 10 pieces at 0
    /// decimals is 10, 0.25 kilograms at 3 decimals is 0.250. A value finer than the unit keeps its own scale; the
    /// caller has already refused it. Never rounds.
    /// </summary>
    public static decimal AtScale(decimal value, int decimals)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(decimals);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(decimals, 28);
        return Trim(value) + new decimal(0, 0, 0, false, (byte)decimals);
    }
}
