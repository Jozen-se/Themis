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
    /// left x right / divisor, rounded once (R-MON-02), without an intermediate overflow (milestone 2 step 9, P9-13): the
    /// decimal expression where it can be computed, so every result it gives today stays as it is, and exact integer
    /// arithmetic on the mantissas where the product alone leaves the decimal range. Throws <see cref="OverflowException"/>
    /// only when the rounded result itself does not fit.
    /// </summary>
    public static decimal MultiplyDivide(decimal left, decimal right, decimal divisor, int decimals, RoundingMode mode)
    {
        try
        {
            return Round(left * right / divisor, decimals, mode);
        }
        catch (OverflowException)
        {
            return ExactMultiplyDivide(left, right, divisor, decimals, mode);
        }
    }

    /// <summary>The same expression on exact integers only; <see cref="MultiplyDivide"/> uses it where decimal overflows.</summary>
    internal static decimal ExactMultiplyDivide(decimal left, decimal right, decimal divisor, int decimals, RoundingMode mode)
    {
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
