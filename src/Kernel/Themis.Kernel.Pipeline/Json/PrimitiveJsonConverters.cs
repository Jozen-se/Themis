using System.Text.Json;
using System.Text.Json.Serialization;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Pipeline.Json;

/// <summary>
/// The string-valued primitives travel as plain JSON strings: codes, currency, country and unit codes, document statuses, business
/// dates (yyyy-MM-dd), exchange rates (R-MON-01), correlation ids and idempotency keys. Each one parses through the primitive's own factory, so
/// an invalid value is rejected at binding with the factory's message.
/// </summary>
internal sealed class StringPrimitiveConverter<T> : JsonConverter<T>
{
    private readonly Func<string, T> _parse;
    private readonly Func<T, string> _format;

    public StringPrimitiveConverter(Func<string, T> parse, Func<T, string> format)
    {
        _parse = parse;
        _format = format;
    }

    public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException($"Expected a string for {typeToConvert.Name}, found {reader.TokenType}.");
        }

        // RR-61: every parse failure is a JsonException, so the request is a 400 at binding, never a 500. The
        // factories throw ArgumentException for a value outside their rule and FormatException or OverflowException
        // for text they cannot parse at all, such as the date 2026-02-30.
        string text = reader.GetString() ?? string.Empty;
        try
        {
            return _parse(text);
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException or OverflowException)
        {
            throw new JsonException($"'{text}' is not a valid {typeToConvert.Name}: {exception.Message}", exception);
        }
    }

    public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) => writer.WriteStringValue(_format(value));
}

internal static class PrimitiveJsonConverters
{
    /// <summary>The primitive types that are JSON strings, with their converters; the OpenAPI description declares them as strings too.</summary>
    public static IReadOnlyList<JsonConverter> All { get; } =
    [
        new StringPrimitiveConverter<Code>(Code.From, code => code.Value),
        new StringPrimitiveConverter<CurrencyCode>(CurrencyCode.From, code => code.Value),
        new StringPrimitiveConverter<CountryCode>(CountryCode.From, code => code.Value),
        new StringPrimitiveConverter<UnitCode>(UnitCode.From, code => code.Value),
        new StringPrimitiveConverter<DocumentStatusCode>(DocumentStatusCode.From, status => status.Value),
        new StringPrimitiveConverter<BusinessDate>(BusinessDate.Parse, date => date.ToString()),
        new StringPrimitiveConverter<Rate>(Rate.Parse, rate => rate.ToString()),
        new StringPrimitiveConverter<Percent>(Percent.Parse, percent => percent.ToString()),
        new StringPrimitiveConverter<UnitPrice>(UnitPrice.Parse, price => price.ToString()),
        new StringPrimitiveConverter<CorrelationId>(CorrelationId.From, id => id.Value),
        new StringPrimitiveConverter<IdempotencyKey>(IdempotencyKey.From, key => key.Value),
        new AttachmentContentConverter(),
    ];

    public static IReadOnlyList<Type> Types { get; } = [typeof(Code), typeof(CurrencyCode), typeof(CountryCode), typeof(UnitCode), typeof(DocumentStatusCode), typeof(BusinessDate), typeof(Rate), typeof(Percent), typeof(UnitPrice), typeof(CorrelationId), typeof(IdempotencyKey), typeof(AttachmentContent)];
}
