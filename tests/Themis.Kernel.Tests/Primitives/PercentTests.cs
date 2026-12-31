using System.Globalization;
using System.Text.Json;
using Themis.Kernel.Pipeline.Json;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Tests.Primitives;

/// <summary>The percentage type (milestone 3 step 3, P33-7; R-MON-01, D-37): exact, bounded by numeric(7,4), refused and never rounded, a string in JSON.</summary>
[Trait("Category", "Unit")]
public sealed class PercentTests
{
    [Theory]
    [InlineData("999.9999", "999.9999")]
    [InlineData("0.0001", "0.0001")]
    [InlineData("12.50000000", "12.5")]
    [InlineData("100", "100")]
    [InlineData("0", "0")]
    [InlineData("-2.5", "-2.5")]
    public void P33_7_R_MON_01_D_37_a_value_of_three_digits_and_four_decimals_is_kept_exactly_without_zeros_at_the_end(string value, string expected)
    {
        Result<Percent> percent = Percent.Create(decimal.Parse(value, CultureInfo.InvariantCulture), "tolerance");

        Assert.True(percent.IsSuccess);
        Assert.Equal(expected, percent.Value.ToString());
        Assert.Equal($"\"{expected}\"", JsonSerializer.Serialize(percent.Value, ThemisJson.Options));
        Assert.Equal(percent.Value, JsonSerializer.Deserialize<Percent>($"\"{expected}\"", ThemisJson.Options));
    }

    [Theory]
    [InlineData("1000")]
    [InlineData("-1000")]
    [InlineData("0.00001")]
    [InlineData("999.99999")]
    public void P33_7_R_MON_01_more_digits_or_more_decimals_is_value_out_of_range_and_never_rounded(string value)
    {
        decimal number = decimal.Parse(value, CultureInfo.InvariantCulture);

        Error error = Assert.Single(Percent.Create(number, "tolerance").Errors);

        Assert.Equal(("value_out_of_range", ErrorKind.Validation, "tolerance"), (error.Code, error.Kind, error.Details!["field"]));
        Assert.Throws<ArgumentOutOfRangeException>(() => Percent.From(number));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<Percent>($"\"{value}\"", ThemisJson.Options));
    }

    [Theory]
    [InlineData("12.5")]
    [InlineData("\"1e1\"")]
    [InlineData("\"\"")]
    [InlineData("\"5 %\"")]
    public void P33_7_D_37_a_percentage_is_read_from_a_plain_decimal_string_only(string json) =>
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<Percent>(json, ThemisJson.Options));
}
