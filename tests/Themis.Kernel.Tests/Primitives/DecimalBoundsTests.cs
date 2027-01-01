using Themis.Kernel.Primitives;

namespace Themis.Kernel.Tests.Primitives;

/// <summary>RR-46: magnitude checks against the numeric columns, exact and without computing a product in decimal (R-MON-01).</summary>
[Trait("Category", "Unit")]
public sealed class DecimalBoundsTests
{
    [Theory]
    [InlineData("0", true)]
    [InlineData("99999999999999.999999", true)]
    [InlineData("-99999999999999.999999", true)]
    [InlineData("100000000000000", false)]
    [InlineData("-100000000000000", false)]
    [InlineData("100000000000000.000001", false)]
    public void RR_46_a_value_fits_numeric_20_6_when_its_integer_part_has_at_most_14_digits(string text, bool fits)
    {
        Assert.Equal(fits, DecimalBounds.FitsNumeric(decimal.Parse(text, System.Globalization.CultureInfo.InvariantCulture), 20, 6));
    }

    [Theory]
    [InlineData("999999999999999999.9999999999", true)]
    [InlineData("1000000000000000000", false)]
    public void RR_46_a_unit_cost_fits_numeric_28_10_when_its_integer_part_has_at_most_18_digits(string text, bool fits)
    {
        Assert.Equal(fits, DecimalBounds.FitsNumeric(decimal.Parse(text, System.Globalization.CultureInfo.InvariantCulture), 28, 10));
    }

    [Theory]
    [InlineData("99999999999999", "100", true)]
    [InlineData("99999999999999", "100.00001", false)]
    [InlineData("10000000000000", "1000", false)]
    [InlineData("9999999999999.5", "1000", true)]
    [InlineData("-99999999999999", "100", true)]
    [InlineData("99999999999999", "999999999999999999", false)]
    [InlineData("0.5", "0.000000001", true)]
    public void RR_46_a_product_fits_numeric_20_4_when_it_is_below_10_to_the_16_computed_exactly_without_overflow(string left, string right, bool fits)
    {
        decimal a = decimal.Parse(left, System.Globalization.CultureInfo.InvariantCulture);
        decimal b = decimal.Parse(right, System.Globalization.CultureInfo.InvariantCulture);

        // 99,999,999,999,999 x 999,999,999,999,999,999 overflows System.Decimal; the check must answer anyway (R-MON-01: no floating point).
        Assert.Equal(fits, DecimalBounds.ProductFitsNumeric(a, b, 20, 4));
        Assert.Equal(fits, DecimalBounds.ProductFitsNumeric(b, a, 20, 4));
    }

    /// <summary>The first case is the one System.Decimal gets wrong: the exact product has sixteen decimals, and its own multiplication answers with six.</summary>
    [Theory]
    [InlineData("10000000000000.000001", "1.0000000001", 6, null)]
    [InlineData("3", "100", 0, "300")]
    [InlineData("4", "2.5", 0, "10")]
    [InlineData("3", "0.5", 0, null)]
    [InlineData("3", "0.5", 1, "1.5")]
    [InlineData("-3", "0.5", 2, "-1.50")]
    [InlineData("0", "0.3333333333", 0, "0")]
    [InlineData("0.000001", "0.0000000001", 15, null)]
    [InlineData("0.000001", "0.0000000001", 16, "0.0000000000000001")]
    public void R_INV_02_S5_3_an_exact_product_is_given_at_the_scale_asked_for_or_not_at_all(string left, string right, int decimals, string? expected)
    {
        decimal a = decimal.Parse(left, System.Globalization.CultureInfo.InvariantCulture);
        decimal b = decimal.Parse(right, System.Globalization.CultureInfo.InvariantCulture);

        Assert.Equal(expected is not null, DecimalBounds.TryMultiplyExact(a, b, decimals, out decimal product));
        Assert.Equal(expected ?? "0", product.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>Against whole numbers made from the digits as text, which no decimal arithmetic touches; the values fit the columns of a line quantity and an item unit factor.</summary>
    [Fact]
    public void R_INV_02_S5_3_the_exact_product_equals_whole_number_arithmetic_for_random_quantities_and_factors()
    {
        Random random = new(20270101);
        int exact = 0;
        for (int run = 0; run < 20_000; run++)
        {
            (string left, string right) = (Digits(random, 8, 6), Digits(random, 6, 10));
            int decimals = random.Next(0, 7);
            System.Numerics.BigInteger whole = Whole(left, 6) * Whole(right, 10);
            System.Numerics.BigInteger unit = System.Numerics.BigInteger.Pow(10, 16 - decimals);

            bool fits = DecimalBounds.TryMultiplyExact(decimal.Parse(left, System.Globalization.CultureInfo.InvariantCulture), decimal.Parse(right, System.Globalization.CultureInfo.InvariantCulture), decimals, out decimal product);

            Assert.True(fits == (whole % unit == 0), $"{left} x {right} at {decimals} decimals");
            if (fits)
            {
                exact++;
                Assert.Equal(whole / unit, Whole(product.ToString(System.Globalization.CultureInfo.InvariantCulture), decimals));
            }
        }

        Assert.InRange(exact, 2_000, 18_000);
    }

    /// <summary>A number with up to the digits before and after the point, often with few after it, so that both answers come up.</summary>
    private static string Digits(Random random, int before, int after)
    {
        string whole = random.NextInt64(0, (long)Math.Pow(10, random.Next(1, before + 1))).ToString(System.Globalization.CultureInfo.InvariantCulture);
        int places = Math.Min(random.Next(0, after + 1), random.Next(0, after + 1));
        return places == 0 ? whole : whole + "." + string.Concat(Enumerable.Range(0, places).Select(_ => (char)('0' + random.Next(0, 10))));
    }

    /// <summary>The text's number times 10 to the power of the scale, as a whole number.</summary>
    private static System.Numerics.BigInteger Whole(string text, int scale)
    {
        string[] parts = text.Split('.');
        return System.Numerics.BigInteger.Parse(parts[0] + (parts.Length > 1 ? parts[1] : string.Empty).PadRight(scale, '0'), System.Globalization.CultureInfo.InvariantCulture);
    }
}
