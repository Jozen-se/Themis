using Themis.Kernel.Primitives;

namespace Themis.Modules.Purchasing.Domain;

/// <summary>What a RELEASE calculates for a line (S5-10, D-90), exactly: the decimal type drops digits of a long product without a sign of it.</summary>
internal static class PurchaseOrderAmounts
{
    /// <summary>The most decimals of a quantity and a price together: six each.</summary>
    private const int ProductDecimals = 12;
    private const int AmountPrecision = 20;
    private const int AmountScale = 4;

    /// <summary>
    /// quantity x unit price x (100 - discount) / (price unit quantity x 100), rounded once to the currency's minor units (R-MON-02). Null when the amount does not
    /// fit its column, or quantity times price is beyond what a decimal holds at twelve decimals (about 79 thousand million million).
    /// </summary>
    public static decimal? LineNet(decimal quantity, decimal unitPrice, decimal priceUnitQty, decimal discountPct, int minorUnits, RoundingMode mode)
    {
        try
        {
            if (!DecimalBounds.TryMultiplyExact(quantity, unitPrice, ProductDecimals, out decimal gross))
            {
                throw new ArgumentException($"{quantity} x {unitPrice} has more than {ProductDecimals} decimals; a quantity and a price have six each.");
            }

            decimal net = DecimalRounding.MultiplyDivide(gross, 100m - discountPct, priceUnitQty * 100m, minorUnits, mode);
            return DecimalBounds.FitsNumeric(net, AmountPrecision, AmountScale) ? net : null;
        }
        catch (OverflowException)
        {
            return null;
        }
    }

    /// <summary>R-UOM-01: whether the stored base quantity is still the exact product of the quantity and the unit's factor.</summary>
    public static bool IsBaseQuantity(decimal quantityBase, decimal quantity, decimal factor)
    {
        try
        {
            return DecimalBounds.TryMultiplyExact(quantity, factor, 6, out decimal product) && product == quantityBase;
        }
        catch (OverflowException)
        {
            return false;
        }
    }
}
