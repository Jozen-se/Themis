using System.Globalization;
using System.Text.Json;
using Themis.Kernel.Pipeline.Json;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Tests.Primitives;

/// <summary>The unit price type (milestone 3 step 5, S5-3; R-MON-01, D-37): exact, bounded by numeric(20,6), refused and never rounded, a string in JSON.</summary>
[Trait("Category", "Unit")]
public sealed class UnitPriceTests
{
    [Theory]
    [InlineData("99999999999999.999999", "99999999999999.999999")]
    [InlineData("0.000001", "0.000001")]
    [InlineData("12.50000000", "12.5")]
    [InlineData("100", "100")]
    [InlineData("0", "0")]
    [InlineData("-2.5", "-2.5")]
    public void S5_3_R_MON_01_D_37_a_value_of_fourteen_digits_and_six_decimals_is_kept_exactly_without_zeros_at_the_end(string value, string expected)
    {
        Result<UnitPrice> price = UnitPrice.Create(decimal.Parse(value, CultureInfo.InvariantCulture), "unitPrice");

        Assert.True(price.IsSuccess);
        Assert.Equal(expected, price.Value.ToString());
        Assert.Equal($"\"{expected}\"", JsonSerializer.Serialize(price.Value, ThemisJson.Options));
        Assert.Equal(price.Value, JsonSerializer.Deserialize<UnitPrice>($"\"{expected}\"", ThemisJson.Options));
    }

    [Theory]
    [InlineData("100000000000000")]
    [InlineData("-100000000000000")]
    [InlineData("0.0000001")]
    [InlineData("99999999999999.9999999")]
    public void S5_3_R_MON_01_more_digits_or_more_decimals_is_value_out_of_range_and_never_rounded(string value)
    {
        decimal number = decimal.Parse(value, CultureInfo.InvariantCulture);

        Error error = Assert.Single(UnitPrice.Create(number, "unitPrice").Errors);

        Assert.Equal(("value_out_of_range", ErrorKind.Validation, "unitPrice"), (error.Code, error.Kind, error.Details!["field"]));
        Assert.Throws<ArgumentOutOfRangeException>(() => UnitPrice.From(number));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<UnitPrice>($"\"{value}\"", ThemisJson.Options));
    }

    [Theory]
    [InlineData("12.5")]
    [InlineData("\"1e1\"")]
    [InlineData("\"\"")]
    [InlineData("\"5 SEK\"")]
    public void S5_3_D_37_a_unit_price_is_read_from_a_plain_decimal_string_only(string json) =>
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<UnitPrice>(json, ThemisJson.Options));
}
