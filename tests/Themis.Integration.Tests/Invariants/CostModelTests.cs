using System.Globalization;

namespace Themis.Integration.Tests.Invariants;

/// <summary>The arithmetic of <see cref="CostModel"/> on cases worked out by hand from the Specification (FX-6), so that a random run compares the product with something right.</summary>
[Trait("Category", "Invariant")]
public sealed class CostModelTests
{
    private static readonly PropertyCompany HalfEven = PropertyCompany.All[0];
    private static readonly PropertyCompany WithoutDecimals = PropertyCompany.All[1];
    private static readonly PropertyCompany HalfAway = PropertyCompany.All[2];

    [Fact]
    public void R_MON_02_RR_74_an_exact_half_goes_to_the_even_digit_or_away_from_zero_on_either_side_of_zero()
    {
        // 6 pieces worth 6.03: one of them is exactly 1.005.
        CostModel.Stock stock = new(6m, 6.03m, 1.005m);
        Assert.Equal((-1.00m, -1.01m), (CostModel.Cost(stock, -1m, null, HalfEven), CostModel.Cost(stock, -1m, null, HalfAway)));
        Assert.Equal((1.00m, 1.01m), (CostModel.Cost(stock, 1m, null, HalfEven), CostModel.Cost(stock, 1m, null, HalfAway)));
        Assert.Equal((2.12m, 2.13m), (CostModel.Cost(default, 1m, 2.125m, HalfEven), CostModel.Cost(default, 1m, 2.125m, HalfAway)));
        Assert.Equal((2m, 4m), (CostModel.Cost(default, 5m, 0.5m, WithoutDecimals), CostModel.Cost(default, 7m, 0.5m, WithoutDecimals)));
    }

    [Fact]
    public void R_INV_07_the_movement_that_empties_the_stock_takes_the_whole_value_and_the_average_stays_for_the_next_inbound_line()
    {
        CostModel.Stock stock = new(3m, 10m, 3.3333333333m);
        Assert.Equal(-10m, CostModel.Cost(stock, -3m, null, HalfEven));
        CostModel.Stock empty = CostModel.After(stock, -3m, -10m);
        Assert.Equal(new CostModel.Stock(0m, 0m, 3.3333333333m), empty);
        Assert.Equal(6.67m, CostModel.Cost(empty, 2m, null, HalfEven));
    }

    [Fact]
    public void R_INV_05_the_average_has_ten_decimals_half_away_from_zero_also_in_a_company_that_rounds_to_even() =>
        Assert.Equal(0.0000000001m, CostModel.After(default, 200_000_000m, 0.01m).Average);

    [Theory]
    [InlineData("99999999999999.999", "9999999999999999.99", "1", "999999999999999989000000000000.00")]
    [InlineData("1", "1", "3", "0.33")]
    [InlineData("-1", "1", "3", "-0.33")]
    [InlineData("0", "5", "3", "0")]
    public void P9_13_a_product_or_quotient_beyond_28_digits_is_rounded_once(string left, string right, string divisor, string expected)
    {
        if (expected.Length > 28)
        {
            // Beyond the decimal type itself: the model refuses to give an amount rather than a rounded one.
            Assert.Throws<OverflowException>(() => Exact(left, right, divisor).Round(2, awayFromZero: false));
            return;
        }

        Assert.Equal(Number(expected), Exact(left, right, divisor).Round(2, awayFromZero: false));
    }

    [Theory]
    [InlineData("1", "3", true)]
    [InlineData("1", "8", false)]
    [InlineData("1234567890123456789012345678", "1", false)]
    [InlineData("3234567890123456789012345677", "2", true)]
    public void P9_13_a_quotient_that_never_ends_or_has_more_than_28_digits_is_known_as_such(string numerator, string denominator, bool isLong) =>
        Assert.Equal(isLong, Exact(numerator, "1", denominator).HasMoreThanTwentyEightDigits);

    private static CostModel.Fraction Exact(string left, string right, string divisor) =>
        CostModel.Fraction.Of(Number(left)) * CostModel.Fraction.Of(Number(right)) / CostModel.Fraction.Of(Number(divisor));

    private static decimal Number(string text) => decimal.Parse(text, CultureInfo.InvariantCulture);
}
