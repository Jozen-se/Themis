using System.Text.Json;
using System.Text.Json.Nodes;

namespace Themis.Kernel.Pipeline.Json;

/// <summary>
/// The checks of a request's text that hold for every member, whatever its type (D-77, R-API-03), made once before
/// binding, so that malformed input is a <see cref="JsonException"/> and the request a 400, never a 500 from the
/// binder, a handler or the database: a character that is no Unicode scalar value (a lone surrogate) and the NUL
/// character, which PostgreSQL text cannot hold, in a value or a member name; a member given twice; and a null in a list.
/// A member given twice in different letter cases is the binder's to refuse (<see cref="ThemisJson.Options"/>), after the
/// members the route and the header decide are taken out (RR-73).
/// </summary>
internal static class RequestText
{
    /// <summary>Reads and checks a request body; a null body has no members.</summary>
    public static async Task<JsonObject> ReadObjectAsync(Stream body, CancellationToken cancellationToken)
    {
        using JsonDocument document = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken);
        Check(document.RootElement);
        return document.RootElement.ValueKind switch
        {
            JsonValueKind.Null => [],
            JsonValueKind.Object => JsonObject.Create(document.RootElement.Clone())!,
            _ => throw new JsonException("The request body must be a JSON object."),
        };
    }

    /// <summary>Refuses the NUL character in a text from the route or the query string.</summary>
    public static void RefuseNul(string text, string member)
    {
        if (text.Contains('\0', StringComparison.Ordinal))
        {
            throw new JsonException($"'{member}' holds the NUL character, which no text may hold.");
        }
    }

    private static void Check(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                RefuseNul(Text(element.GetString), "A value of the request body");
                break;
            case JsonValueKind.Array:
                foreach (JsonElement item in element.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Null)
                    {
                        throw new JsonException("A list in the request body holds null; every entry of a list has a value.");
                    }

                    Check(item);
                }

                break;
            case JsonValueKind.Object:
                HashSet<string> names = new(StringComparer.Ordinal);
                foreach (JsonProperty member in element.EnumerateObject())
                {
                    string name = Text(() => member.Name);
                    RefuseNul(name, "A member name of the request body");
                    if (!names.Add(name))
                    {
                        throw new JsonException($"The member '{name}' appears more than once.");
                    }

                    Check(member.Value);
                }

                break;
            default:
                break;
        }
    }

    /// <summary>The text of a value or a name. System.Text.Json reports a lone surrogate, and bytes that are not UTF-8, as an InvalidOperationException when the text is read.</summary>
    private static string Text(Func<string?> read)
    {
        try
        {
            return read() ?? string.Empty;
        }
        catch (InvalidOperationException exception)
        {
            throw new JsonException("The request body holds text that is not valid Unicode, such as a lone surrogate.", exception);
        }
    }
}
