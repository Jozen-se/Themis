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
    /// The options a query is bound with (milestone 2 step 13, P13-5): a route value and a query string value are always text, so an integer
    /// such as a page size is read from its text here, and here only. A request body keeps the strict rule (D-37).
    /// </summary>
    public static JsonSerializerOptions QueryOptions { get; } = Create(JsonIgnoreCondition.Never, queryIntegers: true);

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
        // D-77: an enum value travels by its name only, never as a number. What a request may send is narrower still: ExactEnumNameConverterFactory.
        options.Converters.Add(new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false));
        foreach (JsonConverter converter in PrimitiveJsonConverters.All)
        {
            options.Converters.Add(converter);
        }
    }

    private static JsonSerializerOptions Create(JsonIgnoreCondition ignoreCondition, bool queryIntegers = false)
    {
        JsonSerializerOptions options = new(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = ignoreCondition,
            // D-77: a member given twice, also in another letter case, since members match without regard to it, is a JsonException and not the last value.
            AllowDuplicateProperties = false,
        };
        // Before the converter of Apply, which stays for the OpenAPI description: that one also reads joined names.
        options.Converters.Add(new ExactEnumNameConverterFactory());
        if (queryIntegers)
        {
            options.Converters.Add(new QueryIntegerConverter());
            options.Converters.Add(new QueryInstantConverter());
        }

        Apply(options);
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }
}

/// <summary>
/// Reads an integer of a query from its text (milestone 2 step 13, P13-5): digits with an optional minus sign. A plus sign, a
/// space, a decimal point, an exponent and a number out of range are a JsonException, so the request is a 400.
/// </summary>
internal sealed class QueryIntegerConverter : JsonConverter<int>
{
    public override int Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        string? text = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
        return text is not null && !text.StartsWith('+') && int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int value)
            ? value
            : throw new JsonException("Expected a whole number written with digits only, such as 50.");
    }

    public override void Write(Utf8JsonWriter writer, int value, JsonSerializerOptions options) => writer.WriteNumberValue(value);
}

/// <summary>
/// Reads an instant of a query from its text (milestone 2 step 13, P13-12): ISO 8601 with a UTC offset or Z. Without one the text would
/// be read in the time zone of the server, so the same request would mean another moment on another machine; it is a 400 instead.
/// </summary>
internal sealed class QueryInstantConverter : JsonConverter<DateTimeOffset>
{
    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        // A DateTime read from text without an offset has no kind; both reads take the same ISO 8601 forms.
        return reader.TokenType == JsonTokenType.String && reader.TryGetDateTimeOffset(out DateTimeOffset value) && reader.GetDateTime().Kind != DateTimeKind.Unspecified
            ? value
            : throw new JsonException("Expected an instant with a UTC offset, such as 2026-01-31T08:00:00Z.");
    }

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) => writer.WriteStringValue(value);
}

/// <summary>
/// Reads an enum value only from exactly one of its defined names (D-77, R-API-03). The string converter alone also takes
/// names joined by commas ("Reduced,Zero") as the sum of their values, which is another value or none at all, and a
/// name in another letter case or with spaces around it. Writing stays with that converter.
/// </summary>
internal sealed class ExactEnumNameConverterFactory : JsonConverterFactory
{
    private static readonly JsonStringEnumConverter Names = new(namingPolicy: null, allowIntegerValues: false);

    public override bool CanConvert(Type typeToConvert) => typeToConvert.IsEnum;

    public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options) =>
        (JsonConverter)Activator.CreateInstance(typeof(ExactEnumNameConverter<>).MakeGenericType(typeToConvert), Names.CreateConverter(typeToConvert, options))!;

    private sealed class ExactEnumNameConverter<TEnum>(JsonConverter<TEnum> names) : JsonConverter<TEnum>
        where TEnum : struct, Enum
    {
        private static readonly HashSet<string> Defined = new(Enum.GetNames<TEnum>(), StringComparer.Ordinal);

        public override TEnum Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.TokenType == JsonTokenType.String && Defined.Contains(reader.GetString()!)
                ? names.Read(ref reader, typeToConvert, options)
                : throw EnumNameRefusal.For<TEnum>();

        public override void Write(Utf8JsonWriter writer, TEnum value, JsonSerializerOptions options) => names.Write(writer, value, options);

        public override TEnum ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => names.ReadAsPropertyName(ref reader, typeToConvert, options);

        public override void WriteAsPropertyName(Utf8JsonWriter writer, TEnum value, JsonSerializerOptions options) => names.WriteAsPropertyName(writer, value, options);
    }
}

/// <summary>
/// The refusal of a malformed enumeration value (D-77, R-API-03; H1-3, D-80): it names the field and the allowed values and no type of
/// the implementation. The converter does not know the field; the serializer sets <see cref="JsonException.Path"/> on the way out, so
/// the text with the field is made where the exception is caught.
/// </summary>
internal static class EnumNameRefusal
{
    private const string Allowed = "Themis.AllowedNames";

    public static JsonException For<TEnum>()
        where TEnum : struct, Enum
    {
        string allowed = $"is one of {string.Join(", ", Enum.GetNames<TEnum>())}, sent as that name (D-77).";
        return new JsonException($"The value {allowed}") { Data = { [Allowed] = allowed } };
    }

    /// <summary>The member as the request holds it, such as roundingMode or lines[0].stockStatus; null for any other refusal.</summary>
    public static string? FieldOf(JsonException exception) =>
        exception.Data.Contains(Allowed) && exception.Path is { } path && path.StartsWith("$.", StringComparison.Ordinal) ? path[2..] : null;

    /// <summary>What the caller is told: the exception's own message, with the field's name for an enumeration value.</summary>
    public static string Describe(JsonException exception) =>
        FieldOf(exception) is { } field ? $"'{field}' {exception.Data[Allowed]}" : exception.Message;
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
