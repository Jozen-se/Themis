using System.Text.Json;
using System.Text.Json.Serialization;
using Themis.Kernel.Contracts.Documents;

namespace Themis.Kernel.Pipeline.Json;

/// <summary>
/// The content of an attachment (D-89): a base64 text in the request, decoded here, once per request. A text that is not base64 binds to
/// <see cref="AttachmentContent.NotBase64"/>, which the command's validator answers; any other JSON value is a 400 at binding. Written, it is
/// the sha256 of the bytes and nothing else: only the request fingerprint writes a command (R-API-04), so the content counts by its checksum.
/// </summary>
internal sealed class AttachmentContentConverter : JsonConverter<AttachmentContent>
{
    public override AttachmentContent Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException($"Expected a base64 string, found {reader.TokenType}.");
        }

        return reader.TryGetBytesFromBase64(out byte[]? bytes) ? AttachmentContent.From(bytes) : AttachmentContent.NotBase64;
    }

    public override void Write(Utf8JsonWriter writer, AttachmentContent value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.IsBase64 ? value.Sha256 : "not base64");
}
