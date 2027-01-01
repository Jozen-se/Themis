namespace Themis.Kernel.Contracts.Queries;

/// <summary>
/// The result of a query that answers with a file instead of JSON (D-89): the whole content in memory, its media type and its name. It goes
/// through the same dispatcher, scope, permission and read-only transaction as every query. The endpoint sends it as an attachment, with
/// X-Content-Type-Options nosniff and Cache-Control no-store.
/// </summary>
public sealed record FileContent(ReadOnlyMemory<byte> Bytes, string MediaType, string FileName);

/// <summary>Names the media types a query whose result is <see cref="FileContent"/> may answer with, for the API description; such a query cannot be mapped without it.</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class AnswersFileAttribute : Attribute
{
    public AnswersFileAttribute(params string[] mediaTypes)
    {
        MediaTypes = mediaTypes ?? [];
    }

    public IReadOnlyList<string> MediaTypes { get; }
}
