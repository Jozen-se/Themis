using System.Globalization;
using System.Numerics;
using Themis.Kernel.Primitives;
using Themis.Modules.Purchasing.Domain;

namespace Themis.Kernel.Tests.Purchasing;

/// <summary>The line net amount and the base quantity check of PURCHASE_ORDER.RELEASE (milestone 3 step 5, release 5-3; S5-10, D-90).</summary>
[Trait("Category", "Unit")]
public sealed class PurchaseOrderAmountsTests
{
    [Theory]
    [InlineData("10", "2.5", "1", "0", 2, "25")]
    [InlineData("3", "19.99", "100", "0", 2, "0.60")]
    [InlineData("50", "12.00", "1", "7.5", 2, "555.00")]
    [InlineData("1", "1", "3", "0", 2, "0.33")]
    [InlineData("7", "0", "1", "0", 2, "0")]
    [InlineData("7", "5", "1", "100", 2, "0")]
    [InlineData("1", "1234.5", "1", "0", 0, "1235")]
    [InlineData("1", "1.2345", "1", "0", 3, "1.235")]
    [InlineData("99999999999999.999999", "99999999999999.999999", "1", "0", 2, null)]
    [InlineData("99999999", "99999999", "1", "0", 2, "9999999800000001")]
    [InlineData("99999999", "99999999.999999", "1", "0", 2, "9999999899999900.00")]
    [InlineData("100000000", "100000000", "1", "0", 2, null)]
    [InlineData("100000000", "100000000", "10", "0", 2, "1000000000000000")]
    public void R_MON_02_S5_10_the_net_amount_is_quantity_times_price_less_the_discount_per_price_unit_rounded_once(string quantity, string price, string priceUnit, string discount, int minorUnits, string? expected) =>
        Assert.Equal(expected is null ? null : Number(expected), PurchaseOrderAmounts.LineNet(Number(quantity), Number(price), Number(priceUnit), Number(discount), minorUnits, RoundingMode.HalfAwayFromZero));

    [Theory]
    [InlineData("0.125", "0.13", "0.12")]
    [InlineData("0.135", "0.14", "0.14")]
    public void R_MON_02_S5_10_a_half_follows_the_rounding_mode_of_the_company(string price, string awayFromZero, string even)
    {
        Assert.Equal(Number(awayFromZero), PurchaseOrderAmounts.LineNet(1m, Number(price), 1m, 0m, 2, RoundingMode.HalfAwayFromZero));
        Assert.Equal(Number(even), PurchaseOrderAmounts.LineNet(1m, Number(price), 1m, 0m, 2, RoundingMode.HalfEven));
    }

    /// <summary>Against the same formula on whole numbers, for lines of every size the columns allow.</summary>
    [Fact]
    public void R_MON_02_S5_10_the_net_amount_is_the_exact_one_for_random_lines()
    {
        Random random = new(53);
        int compared = 0;
        for (int i = 0; i < 20000; i++)
        {
            decimal quantity = random.NextInt64(1, (long)Math.Pow(10, random.Next(1, 16))) / 1000000m;
            decimal price = random.NextInt64(0, (long)Math.Pow(10, random.Next(1, 14))) / 1000000m;
            decimal priceUnit = random.Next(1, 100000) / 1000m;
            decimal discount = random.Next(0, 1000001) / 10000m;
            BigInteger numerator = Scaled(quantity, 6) * Scaled(price, 6) * Scaled(100m - discount, 4) * 1000 * 100;
            BigInteger denominator = BigInteger.Pow(10, 12 + 4) * Scaled(priceUnit, 3) * 100;
            BigInteger cents = ((2 * numerator) + denominator) / (2 * denominator);
            decimal? net = PurchaseOrderAmounts.LineNet(quantity, price, priceUnit, discount, 2, RoundingMode.HalfAwayFromZero);
            if (net is { } amount)
            {
                Assert.Equal(cents, Scaled(amount, 2));
                compared++;
            }
        }

        Assert.True(compared > 15000, $"Only {compared} lines had an amount.");
    }

    [Theory]
    [InlineData("300", "3", "100", true)]
    [InlineData("300", "3", "50", false)]
    [InlineData("0.3", "3", "0.1", true)]
    [InlineData("10000000001000.000001", "10000000000000.000001", "1.0000000001", false)]
    [InlineData("1", "99999999999999.999999", "9999999999.9999999999", false)]
    public void R_UOM_01_S5_13_the_base_quantity_is_compared_with_the_exact_product(string quantityBase, string quantity, string factor, bool same) =>
        Assert.Equal(same, PurchaseOrderAmounts.IsBaseQuantity(Number(quantityBase), Number(quantity), Number(factor)));

    private static decimal Number(string text) => decimal.Parse(text, CultureInfo.InvariantCulture);

    private static BigInteger Scaled(decimal value, int decimals) => new(value * (decimal)Math.Pow(10, decimals));
}
