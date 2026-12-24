using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Themis.Kernel.Pipeline.Json;

/// <summary>
/// The one JSON configuration of the API: web defaults (camelCase, case-insensitive), enums as strings, decimals
/// as strings through <see cref="DecimalJsonConverter"/> (D-37) and the string-valued primitives (codes, business
/// dates) as strings. Integers such as versions stay JSON numbers.
/// </summary>
internal static class ThemisJson
{
    public static JsonSerializerOptions Options { get; } = Create(JsonIgnoreCondition.Never);

    /// <summary>Problem details omit absent members (ruleId when no rule failed) instead of writing null.</summary>
    public static JsonSerializerOptions ProblemOptions { get; } = Create(JsonIgnoreCondition.WhenWritingNull);

    /// <summary>
    /// Applies the API's number and enum rules to another options instance, such as the host's HTTP JSON options,
    /// so the OpenAPI description and minimal API responses follow the same contract (D-37): decimals as strings,
    /// integers strictly as numbers, enums as strings.
    /// </summary>
    public static void Apply(JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.NumberHandling = JsonNumberHandling.Strict;
        options.Converters.Add(new DecimalJsonConverter());
        // D-77: an enum value travels by its name only; a number, also inside a string, may be no value of the enum and is a 400.
        options.Converters.Add(new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false));
        foreach (JsonConverter converter in PrimitiveJsonConverters.All)
        {
            options.Converters.Add(converter);
        }
    }

    private static JsonSerializerOptions Create(JsonIgnoreCondition ignoreCondition)
    {
        JsonSerializerOptions options = new(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = ignoreCondition,
            // D-77: a member given twice, also in another letter case, since members match without regard to it, is a JsonException and not the last value.
            AllowDuplicateProperties = false,
        };
        Apply(options);
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }
}

/// <summary>
/// Writes every decimal as a JSON string with its scale intact ("2500000.00") and reads strings and numbers (D-37,
/// R-MON-01). Only decimals are affected: the global number-handling option would turn integers into strings too.
/// The text is parsed exactly: the exponent form is refused on input because it hides the scale a money or quantity
/// value carries, and so is a number of more digits than decimal holds, which it would round (D-77).
/// </summary>
internal sealed class DecimalJsonConverter : JsonConverter<decimal>
{
    private const NumberStyles AcceptedStyles = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;

    /// <summary>D-77: every number of up to 28 significant digits and 28 decimals is held exactly.</summary>
    private const int MaxDigits = 28;

    public override decimal Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Number:
                // Read from the number's own text: Utf8JsonReader.TryGetDecimal takes the exponent form and rounds.
                return Parse(Encoding.UTF8.GetString(reader.HasValueSequence ? reader.ValueSequence.ToArray() : reader.ValueSpan));
            case JsonTokenType.String:
                return Parse(reader.GetString() ?? string.Empty);
            default:
                throw new JsonException($"Expected a decimal as a string or a number, found {reader.TokenType}.");
        }
    }

    /// <summary>
    /// RR-61, D-77: text that is no plain decimal number, one outside the decimal range (1e400) included, is a
    /// JsonException, so the request is a 400; so is a number that decimal could only hold rounded.
    /// </summary>
    private static decimal Parse(string text)
    {
        if (!decimal.TryParse(text, AcceptedStyles, CultureInfo.InvariantCulture, out decimal value))
        {
            throw new JsonException($"'{text}' is not a decimal number in the decimal range and without an exponent. Decimals are sent as strings such as \"12.50\" or as plain JSON numbers (D-37).");
        }

        int point = text.IndexOf('.', StringComparison.Ordinal);
        int decimals = point < 0 ? 0 : text.Length - point - 1;
        int significant = text.TrimStart('-', '+', '0', '.').Count(char.IsAsciiDigit);
        return significant <= MaxDigits && decimals <= MaxDigits
            ? value
            : throw new JsonException($"'{text}' has more than {MaxDigits} significant digits or decimals, more than a decimal holds exactly (D-37).");
    }

    public override void Write(Utf8JsonWriter writer, decimal value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString(CultureInfo.InvariantCulture));
}
