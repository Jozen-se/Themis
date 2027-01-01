using System.Numerics;

namespace Themis.Kernel.Primitives;

/// <summary>
/// Magnitude checks against the PostgreSQL numeric columns that store money, quantities and costs (RR-46; Specification,
/// Data types): a value fits numeric(precision, scale) when its integer part has at most precision minus scale digits.
/// The product check compares exact integers built from the decimals' mantissas, so no product is ever computed in
/// C# decimal, which could overflow before the comparison (R-MON-01: no floating point anywhere).
/// </summary>
public static class DecimalBounds
{
    /// <summary>True when |value| is below 10^(precision - scale), the largest magnitude numeric(precision, scale) holds.</summary>
    public static bool FitsNumeric(decimal value, int precision, int scale)
    {
        (BigInteger mantissa, int valueScale) = Decompose(value);
        return mantissa < BigInteger.Pow(10, precision - scale + valueScale);
    }

    /// <summary>True when |left x right| is below 10^(precision - scale), computed exactly from the two mantissas.</summary>
    public static bool ProductFitsNumeric(decimal left, decimal right, int precision, int scale)
    {
        (BigInteger leftMantissa, int leftScale) = Decompose(left);
        (BigInteger rightMantissa, int rightScale) = Decompose(right);
        return leftMantissa * rightMantissa < BigInteger.Pow(10, precision - scale + leftScale + rightScale);
    }

    /// <summary>
    /// left x right when the exact product needs at most <paramref name="decimals"/> decimals, else false (R-INV-02; milestone 3 step 5, design
    /// note 5-1). Decided on whole numbers, because the decimal type rounds a product of more than 28 to 29 digits itself: 10000000000000.000001
    /// x 1.0000000001 then looks as if it had six decimals, and has sixteen. A product too large for a decimal is an
    /// <see cref="OverflowException"/>; ask <see cref="ProductFitsNumeric"/> first.
    /// </summary>
    public static bool TryMultiplyExact(decimal left, decimal right, int decimals, out decimal product)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(decimals);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(decimals, 28);
        (BigInteger leftMantissa, int leftScale) = Decompose(left);
        (BigInteger rightMantissa, int rightScale) = Decompose(right);
        BigInteger digits = BigInteger.DivRem(leftMantissa * rightMantissa * BigInteger.Pow(10, decimals), BigInteger.Pow(10, leftScale + rightScale), out BigInteger rest);
        product = 0m;
        if (!rest.IsZero)
        {
            return false;
        }

        int[] bits = decimal.GetBits((decimal)digits);
        product = new decimal(bits[0], bits[1], bits[2], decimal.Sign(left) * decimal.Sign(right) < 0, (byte)decimals);
        return true;
    }

    /// <summary>The absolute mantissa and the scale of a decimal: |value| = mantissa / 10^scale.</summary>
    internal static (BigInteger Mantissa, int Scale) Decompose(decimal value)
    {
        int[] bits = decimal.GetBits(value);
        BigInteger mantissa = ((BigInteger)(uint)bits[2] << 64) | ((BigInteger)(uint)bits[1] << 32) | (uint)bits[0];
        return (mantissa, (bits[3] >> 16) & 0xFF);
    }
}
