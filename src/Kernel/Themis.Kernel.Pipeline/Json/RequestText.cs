using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Themis.Kernel.Contracts.Documents;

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
    /// <summary>Reads and checks a body without a file's content in it, as the operator tool's.</summary>
    public static Task<JsonObject> ReadObjectAsync(Stream body, CancellationToken cancellationToken) =>
        ReadObjectAsync(body, new HashSet<string>(StringComparer.OrdinalIgnoreCase), cancellationToken);

    /// <summary>
    /// Reads and checks a request body; a null body has no members. The text of a root member in <paramref name="contentMembers"/> is not
    /// scanned (D-89): it is the base64 of a file, which its converter decodes or refuses. Its name is checked like every other.
    /// </summary>
    public static async Task<JsonObject> ReadObjectAsync(Stream body, IReadOnlySet<string> contentMembers, CancellationToken cancellationToken)
    {
        using JsonDocument document = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken);
        Check(document.RootElement, contentMembers);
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

    /// <summary>The members of a request type that hold a file's content, compared as the binder compares names, without regard to letter case.</summary>
    public static IReadOnlySet<string> ContentMembersOf(Type request) =>
        request.GetProperties().Where(member => member.PropertyType == typeof(AttachmentContent)).Select(member => member.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>A text without an escaped surrogate, which no base64 has: a lone one breaks the binder (D-77), so such a text is scanned like any other.</summary>
    private static bool IsFileText(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        ReadOnlySpan<byte> raw = JsonMarshal.GetRawUtf8Value(value);
        return raw.IndexOf("\\ud"u8) < 0 && raw.IndexOf("\\uD"u8) < 0;
    }

    private static void Check(JsonElement element, IReadOnlySet<string>? contentMembers = null)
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

                    if (contentMembers?.Contains(name) != true || !IsFileText(member.Value))
                    {
                        Check(member.Value);
                    }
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
