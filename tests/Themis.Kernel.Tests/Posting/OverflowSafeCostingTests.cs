using System.Numerics;
using CsCheck;
using Themis.Kernel.Posting;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Tests.Posting;

/// <summary>
/// The overflow-safe products of the costing algorithm (milestone 2 step 9, P9-13; R-MON-02, RR-83): every result the decimal
/// expression gives stays as it is, a product beyond the decimal range no longer fails when the rounded result fits, and one
/// that does not fit still throws, which the posting service answers as amount_out_of_range. The oracle is a scaled integer
/// computation of its own.
/// </summary>
[Trait("Category", "Unit")]
public sealed class OverflowSafeCostingTests
{
    private const int Minor = 2;

    private static readonly Gen<RoundingMode> Mode = Gen.Bool.Select(away => away ? RoundingMode.HalfAwayFromZero : RoundingMode.HalfEven);

    /// <summary>A positive amount with up to 15 digits before the point and 0 to 10 decimals, the range of the ledger's columns.</summary>
    private static readonly Gen<decimal> Amount = Gen.Select(Gen.Long[1, 999_999_999_999_999], Gen.Int[0, 10], (mantissa, scale) => new decimal((int)(mantissa & 0xFFFFFFFF), (int)(mantissa >> 32), 0, false, (byte)scale));

    [Fact]
    public void P9_13_R_MON_02_every_result_the_decimal_expression_gives_is_unchanged_and_where_it_overflows_the_exact_one_takes_over() =>
        Gen.Select(Amount, Amount, Amount, Mode).Sample((left, right, divisor, mode) =>
        {
            decimal today;
            try
            {
                today = Math.Round(left * right / divisor, Minor, mode == RoundingMode.HalfEven ? MidpointRounding.ToEven : MidpointRounding.AwayFromZero);
            }
            catch (OverflowException)
            {
                BigInteger exact = Oracle(left, right, divisor, Minor, mode);
                if (exact > Mantissa(decimal.MaxValue))
                {
                    Assert.Throws<OverflowException>(() => DecimalRounding.MultiplyDivide(left, right, divisor, Minor, mode));
                    return;
                }

                Assert.Equal(exact, Scaled(DecimalRounding.MultiplyDivide(left, right, divisor, Minor, mode), Minor));
                return;
            }

            Assert.Equal(today, DecimalRounding.MultiplyDivide(left, right, divisor, Minor, mode));
        });

    [Fact]
    public void P9_13_R_MON_02_the_exact_path_rounds_the_exact_value_once_in_the_companys_mode() =>
        Gen.Select(Amount, Amount, Amount, Mode).Where(sample => Oracle(sample.Item1, sample.Item2, sample.Item3, Minor, sample.Item4) <= Mantissa(decimal.MaxValue)).Sample((left, right, divisor, mode) =>
            Scaled(DecimalRounding.ExactMultiplyDivide(left, right, divisor, Minor, mode), Minor) == Oracle(left, right, divisor, Minor, mode));

    [Theory]
    [InlineData("0.5", "0.01", "1", "0.01", "0.00")]
    [InlineData("1.5", "0.01", "1", "0.02", "0.02")]
    [InlineData("2.5", "0.01", "1", "0.03", "0.02")]
    [InlineData("1", "6.03", "6", "1.01", "1.00")]
    [InlineData("1", "1", "3", "0.33", "0.33")]
    public void P9_13_RR_74_the_exact_path_rounds_a_half_as_the_decimal_path_does(string left, string right, string divisor, string away, string even)
    {
        Assert.Equal(D(away), DecimalRounding.ExactMultiplyDivide(D(left), D(right), D(divisor), Minor, RoundingMode.HalfAwayFromZero));
        Assert.Equal(D(even), DecimalRounding.ExactMultiplyDivide(D(left), D(right), D(divisor), Minor, RoundingMode.HalfEven));
        Assert.Equal(D(away), DecimalRounding.MultiplyDivide(D(left), D(right), D(divisor), Minor, RoundingMode.HalfAwayFromZero));
        Assert.Equal(D(even), DecimalRounding.MultiplyDivide(D(left), D(right), D(divisor), Minor, RoundingMode.HalfEven));
    }

    [Fact]
    public void P9_13_an_outbound_and_an_uncosted_inbound_movement_whose_product_leaves_the_decimal_range_cost_exactly_when_the_result_fits()
    {
        // 400,000,000,000,000 x 900,000,000,000,000.00 = 3.6E+29, above the largest decimal of about 7.9E+28.
        CostState state = new(600_000_000_000_000m, 900_000_000_000_000.00m, 1.5m);
        Assert.Throws<OverflowException>(() => 400_000_000_000_000m * state.Value);

        Costing outbound = MovingAverageCost.Outbound(state, 400_000_000_000_000m, Minor, RoundingMode.HalfAwayFromZero);
        Costing inbound = MovingAverageCost.Inbound(state, 400_000_000_000_000m, null, Minor, RoundingMode.HalfEven).Value;

        Assert.Equal((-600_000_000_000_000.00m, 200_000_000_000_000m, 300_000_000_000_000.00m), (outbound.CostAmount, outbound.Next.Quantity, outbound.Next.Value));
        Assert.Equal((600_000_000_000_000.00m, 1_000_000_000_000_000m, 1_500_000_000_000_000.00m), (inbound.CostAmount, inbound.Next.Quantity, inbound.Next.Value));
    }

    [Fact]
    public void P9_13_RR_83_a_cost_that_does_not_fit_a_decimal_still_throws_for_the_posting_service_to_map()
    {
        Assert.Throws<OverflowException>(() => MovingAverageCost.Inbound(CostState.Empty, 999_999_999_999_999m, 999_999_999_999_999m, Minor, RoundingMode.HalfAwayFromZero));
        Assert.Throws<OverflowException>(() => MovingAverageCost.Inbound(new CostState(0m, 0m, 999_999_999_999_999m), 999_999_999_999_999m, null, Minor, RoundingMode.HalfAwayFromZero));
    }

    private static decimal D(string value) => decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture);

    private static BigInteger Scaled(decimal value, int decimals) => Mantissa(value) * BigInteger.Pow(10, decimals) / BigInteger.Pow(10, DecimalRounding.Scale(value));

    private static BigInteger Mantissa(decimal value)
    {
        int[] bits = decimal.GetBits(value);
        return ((BigInteger)(uint)bits[2] << 64) | ((BigInteger)(uint)bits[1] << 32) | (uint)bits[0];
    }

    /// <summary>The positive quotient at the decimals, by floor and an explicit comparison of twice the rest with the denominator.</summary>
    private static BigInteger Oracle(decimal left, decimal right, decimal divisor, int decimals, RoundingMode mode)
    {
        BigInteger numerator = Mantissa(left) * Mantissa(right) * BigInteger.Pow(10, DecimalRounding.Scale(divisor) + decimals);
        BigInteger denominator = Mantissa(divisor) * BigInteger.Pow(10, DecimalRounding.Scale(left) + DecimalRounding.Scale(right));
        BigInteger floor = numerator / denominator;
        BigInteger twiceRest = 2 * (numerator - (floor * denominator));
        bool tie = twiceRest == denominator;
        return twiceRest > denominator || (tie && (mode == RoundingMode.HalfAwayFromZero || !floor.IsEven)) ? floor + 1 : floor;
    }
}
