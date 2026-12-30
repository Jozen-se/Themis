using System.Text.Json;
using Themis.Kernel.Pipeline.Json;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Tests.Primitives;

/// <summary>The exchange rate type (P32-1; R-MON-01, D-37): exact, bounded by numeric(20,10), refused and never rounded, a string in JSON.</summary>
[Trait("Category", "Unit")]
public sealed class RateTests
{
    [Theory]
    [InlineData("11.2345678901", "11.2345678901")]
    [InlineData("0.0000000001", "0.0000000001")]
    [InlineData("9999999999.9999999999", "9999999999.9999999999")]
    [InlineData("1.50000000000000", "1.5")]
    [InlineData("100", "100")]
    [InlineData("0", "0")]
    [InlineData("-2.5", "-2.5")]
    public void P32_1_R_MON_01_a_value_of_ten_digits_and_ten_decimals_is_kept_exactly_without_zeros_at_the_end(string value, string expected)
    {
        Result<Rate> rate = Rate.Create(decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture), "rate");

        Assert.True(rate.IsSuccess);
        Assert.Equal(expected, rate.Value.ToString());
        Assert.Equal($"\"{expected}\"", JsonSerializer.Serialize(rate.Value, ThemisJson.Options));
        Assert.Equal(rate.Value, JsonSerializer.Deserialize<Rate>($"\"{expected}\"", ThemisJson.Options));
    }

    [Theory]
    [InlineData("10000000000")]
    [InlineData("-10000000000")]
    [InlineData("0.00000000001")]
    [InlineData("1.00000000005")]
    [InlineData("9999999999.99999999999")]
    public void P32_1_R_MON_01_more_digits_or_more_decimals_is_value_out_of_range_and_never_rounded(string value)
    {
        decimal number = decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture);

        Error error = Assert.Single(Rate.Create(number, "rate").Errors);

        Assert.Equal(("value_out_of_range", ErrorKind.Validation), (error.Code, error.Kind));
        Assert.Equal("rate", error.Details!["field"]);
        Assert.Throws<ArgumentOutOfRangeException>(() => Rate.From(number));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<Rate>($"\"{value}\"", ThemisJson.Options));
    }

    [Theory]
    [InlineData("11.25")]
    [InlineData("\"1e2\"")]
    [InlineData("\"\"")]
    [InlineData("\"x\"")]
    public void P32_1_D_37_a_rate_is_read_from_a_plain_decimal_string_only(string json) =>
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<Rate>(json, ThemisJson.Options));
}
