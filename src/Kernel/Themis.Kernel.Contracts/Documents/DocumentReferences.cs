using System.Globalization;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Contracts.Documents;

/// <summary>Documents that hold a command off: at most <see cref="DocumentReferences.MaxNamed"/> of them by name, and how many there are.</summary>
internal sealed record NamedDocuments(IReadOnlyList<string> Names, long Total)
{
    /// <summary>The refusal of R-DOC-01 that names them, with the total in its details.</summary>
    public Error Refusal(string code, string message)
    {
        string more = Total > Names.Count ? $" and {Total - Names.Count} more" : string.Empty;
        Dictionary<string, string> details = new(StringComparer.Ordinal) { ["count"] = Total.ToString(CultureInfo.InvariantCulture) };
        return Error.Rule(DocumentReferences.RuleGuard, code, $"{message}: {string.Join("; ", Names)}{more} (R-DOC-01).", details);
    }
}

internal static class DocumentReferences
{
    public const int MaxNamed = 10;
    public const string RuleGuard = "R-DOC-01";
    public const string OpenDocuments = "open_documents";
    public const string RetentionPeriodOpen = "retention_period_open";
}

/// <summary>
/// What the master data commands ask of the documents that name their row (milestone 3 step 5, S5-9, S5-11, D-90), of every type, the kernel's and
/// the modules', implemented in Themis.Kernel.Documents on the caller's unit of work. Open is the registry's flag of the document's status, so no
/// caller lists types or statuses. The reads take no lock: the caller holds the row that CREATE and RELEASE lock FOR SHARE, and asks in a
/// statement after that lock (RR-67). Each answers null when no document is in the way. Internal: no module calls it.
/// </summary>
internal interface IDocumentReferences
{
    /// <summary>The open documents of the company.</summary>
    Task<NamedDocuments?> OpenOfCompanyAsync(IUnitOfWork unitOfWork, Guid companyId, CancellationToken cancellationToken);

    /// <summary>The open documents of the company with the warehouse on the header or on a line that is not Cancelled.</summary>
    Task<NamedDocuments?> OpenOfWarehouseAsync(IUnitOfWork unitOfWork, Guid companyId, Guid warehouseId, CancellationToken cancellationToken);

    /// <summary>The open documents of the company with the item on a line that is not Cancelled.</summary>
    Task<NamedDocuments?> OpenOfItemCompanyAsync(IUnitOfWork unitOfWork, Guid companyId, Guid itemId, CancellationToken cancellationToken);

    /// <summary>The open documents that name the party role.</summary>
    Task<NamedDocuments?> OpenOfPartyRoleAsync(IUnitOfWork unitOfWork, Guid partyRoleId, CancellationToken cancellationToken);

    /// <summary>The documents of every company in an open status other than Draft with the item on a line that is not Cancelled; each name starts with its company's code.</summary>
    Task<NamedDocuments?> OpenPastDraftOfItemAsync(IUnitOfWork unitOfWork, Guid itemId, CancellationToken cancellationToken);

    /// <summary>
    /// The documents of every company that name a role of the party, have an address snapshot stored or were Posted, and whose retention has not ended
    /// at <paramref name="now"/>, those kept longest first; each name holds its company's code and the last day it is kept. Retention ends with the
    /// calendar year that lies document.retention_years after the one in which the document's fiscal year ended (of its posting date, or else its
    /// document date; without a fiscal year, the year of that date), with the setting and the time zone of the document's own company.
    /// </summary>
    Task<NamedDocuments?> RetainedOfPartyAsync(IUnitOfWork unitOfWork, Guid partyId, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>
    /// Erases the values of the party address snapshot, and of every field a module classified, on each document of every company that names a role of
    /// the party, with their audit values (D-73), and answers how many documents had one. No document row, version, audit entry or event changes.
    /// </summary>
    Task<long> EraseOfPartyAsync(IUnitOfWork unitOfWork, Guid partyId, DateTimeOffset now, CancellationToken cancellationToken);
}
