using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace Themis.Kernel.Contracts.Documents;

/// <summary>
/// A document status by its name: a capital letter followed by letters, at most 20 (R-DOC-01, C-17). Which statuses a document may have is a
/// property of its type (<see cref="DocumentTypeDefinition.Statuses"/>), held by kernel.document_type_status and enforced
/// there by foreign keys; this type checks the shape only. The four statuses of the kernel's own types convert from
/// <see cref="DocumentStatus"/>.
/// </summary>
public readonly partial record struct DocumentStatusCode
{
    private DocumentStatusCode(string value)
    {
        Value = value;
    }

    public string Value { get; }

    [GeneratedRegex("^[A-Z][A-Za-z]{0,19}\\z")]
    private static partial Regex Pattern();

    public static DocumentStatusCode From(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return TryFrom(value, out DocumentStatusCode status)
            ? status
            : throw new ArgumentException($"'{value}' is not a document status: a capital letter followed by letters, at most 20.", nameof(value));
    }

    public static bool TryFrom(string? value, [NotNullWhen(true)] out DocumentStatusCode status)
    {
        if (value is not null && Pattern().IsMatch(value))
        {
            status = new DocumentStatusCode(value);
            return true;
        }

        status = default;
        return false;
    }

    public static DocumentStatusCode FromDocumentStatus(DocumentStatus status) => new(status.ToString());

    public static implicit operator DocumentStatusCode(DocumentStatus status) => FromDocumentStatus(status);

    /// <summary>The status as the closed list of the kernel's own types, for their views; a status of a module's type is no member of it and throws.</summary>
    public DocumentStatus ToDocumentStatus() => Enum.Parse<DocumentStatus>(Value);

    public override string ToString() => Value;
}
