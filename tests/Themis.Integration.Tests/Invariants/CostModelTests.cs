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

    [Theory]
    // Beside a half: the quotient of 28 or 29 digits is the half itself, and either last decimal is accepted.
    [InlineData("5000000000000000", "0.011", "454545454545454545.4545454545", "454545454545454545.4545454546")]
    // Whole quantities and short quotients: one last decimal only, whether the other comes from truncating or from rounding up.
    [InlineData("2", "3", "0.6666666667", null)]
    [InlineData("10", "3", "3.3333333333", null)]
    [InlineData("1", "8", "0.125", null)]
    [InlineData("9999999999999999.99", "7", "1428571428571428.57", null)]
    public void R_INV_05_RR_149_an_average_is_accepted_one_last_decimal_off_only_where_the_decimal_type_makes_a_half_of_it(string value, string quantity, string exact, string? other)
    {
        CostModel.Fraction average = Exact(value, "1", quantity);
        for (int step = -2; step <= 2; step++)
        {
            decimal stored = average.Round(10, awayFromZero: true) + (step * 0.0000000001m);
            bool accepted = CostModel.Accepts(stored, average, out bool lastDecimal);

            Assert.Equal((stored == Number(exact) || (other is not null && stored == Number(other)), step != 0), (accepted, lastDecimal));
        }
    }

    [Theory]
    [InlineData("5000000000000000", "0.011")]
    [InlineData("9999999999999999.99", "0.017")]
    [InlineData("1", "3")]
    [InlineData("2", "3")]
    [InlineData("-10", "7")]
    [InlineData("9999999999999999.99", "0.001")]
    public void P9_13_the_quotient_as_the_decimal_type_holds_it_is_the_one_a_decimal_division_gives(string numerator, string denominator) =>
        Assert.Equal(CostModel.Fraction.Of(Number(numerator) / Number(denominator)), Exact(numerator, "1", denominator).AsDecimalQuotient());

    private static CostModel.Fraction Exact(string left, string right, string divisor) =>
        CostModel.Fraction.Of(Number(left)) * CostModel.Fraction.Of(Number(right)) / CostModel.Fraction.Of(Number(divisor));

    private static decimal Number(string text) => decimal.Parse(text, CultureInfo.InvariantCulture);
}
