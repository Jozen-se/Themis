using System.Globalization;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Documents;

/// <summary>An Account line as stored (D-75, P11-1): its account, its signed amount (D-15) and its description.</summary>
internal sealed record AccountLineRow(
    Guid Id,
    Guid DocumentId,
    int LineNumber,
    LineStatus LineStatus,
    Guid AccountId,
    decimal Amount,
    string Description,
    long Version);

/// <summary>
/// The lines and the header extension of a manual journal (milestone 2 step 11, P11-4): raw SQL on the command's unit of work as
/// themis_kernel (R-DB-01). The header itself is read and written by <see cref="DocumentStore"/>; the lines have statements of their
/// own, because the shared ones are written for Item lines. Nothing here deletes (R-DOC-06).
/// </summary>
internal static class ManualJournalStore
{
    /// <summary>Every line of the manual journal, Cancelled ones included, in line number order; amounts without trailing zeros (D-37).</summary>
    public static Task<IReadOnlyList<AccountLineRow>> LinesAsync(IUnitOfWork unitOfWork, Guid documentId, CancellationToken cancellationToken) =>
        unitOfWork.QueryAsync(DatabaseRole.Kernel,
            """
            SELECT id, document_id, line_number, line_status, account_id, amount, description, version
            FROM kernel.document_line
            WHERE document_id = @document
            ORDER BY line_number
            """,
            new Dictionary<string, object?> { ["document"] = documentId },
            reader => new AccountLineRow(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetInt32(2),
                Enum.Parse<LineStatus>(reader.GetString(3)),
                reader.GetGuid(4),
                DecimalRounding.Trim(reader.GetDecimal(5)),
                reader.GetString(6),
                reader.GetInt64(7)),
            cancellationToken);

    /// <summary>The chart of each of the accounts that exists, by account id.</summary>
    public static async Task<IReadOnlyDictionary<Guid, Guid>> AccountChartsAsync(IUnitOfWork unitOfWork, IEnumerable<Guid> accountIds, CancellationToken cancellationToken) =>
        (await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            "SELECT id, chart_id FROM kernel.account WHERE id = ANY(@ids)",
            new Dictionary<string, object?> { ["ids"] = accountIds.Distinct().ToArray() },
            reader => (Id: reader.GetGuid(0), Chart: reader.GetGuid(1)),
            cancellationToken)).ToDictionary(account => account.Id, account => account.Chart);

    public static Task InsertAsync(IUnitOfWork unitOfWork, DocumentRow document, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            """
            INSERT INTO kernel.manual_journal (id, company_id, description, created_at, created_by, updated_at, updated_by, version)
            VALUES (@id, @company, @description, @now, @by, @now, @by, @version)
            """,
            new Dictionary<string, object?>
            {
                ["id"] = document.Id,
                ["company"] = document.CompanyId,
                ["description"] = document.JournalDescription,
                ["now"] = now,
                ["by"] = by.Value,
                ["version"] = document.ExtensionVersion,
            },
            cancellationToken);

    public static Task UpdateAsync(IUnitOfWork unitOfWork, DocumentRow document, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            "UPDATE kernel.manual_journal SET description = @description, updated_at = @now, updated_by = @by, version = @version WHERE id = @id",
            new Dictionary<string, object?> { ["id"] = document.Id, ["description"] = document.JournalDescription, ["now"] = now, ["by"] = by.Value, ["version"] = document.ExtensionVersion },
            cancellationToken);

    public static Task InsertLineAsync(IUnitOfWork unitOfWork, Guid companyId, AccountLineRow line, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            """
            INSERT INTO kernel.document_line (id, company_id, document_id, line_number, line_type, account_id, amount, description, line_status, created_at, created_by, updated_at, updated_by, version)
            VALUES (@id, @company, @document, @number, @lineType, @account, @amount, @description, @status, @now, @by, @now, @by, @version)
            """,
            LineParameters(line, now, by, new Dictionary<string, object?> { ["company"] = companyId, ["document"] = line.DocumentId, ["number"] = line.LineNumber, ["lineType"] = DocumentLineType.Account.ToString() }),
            cancellationToken);

    public static Task UpdateLineAsync(IUnitOfWork unitOfWork, AccountLineRow line, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            "UPDATE kernel.document_line SET account_id = @account, amount = @amount, description = @description, line_status = @status, updated_at = @now, updated_by = @by, version = @version WHERE id = @id",
            LineParameters(line, now, by, []),
            cancellationToken);

    private static Dictionary<string, object?> LineParameters(AccountLineRow line, DateTimeOffset now, UserId by, Dictionary<string, object?> parameters)
    {
        parameters["id"] = line.Id;
        parameters["account"] = line.AccountId;
        parameters["amount"] = line.Amount;
        parameters["description"] = line.Description;
        parameters["status"] = line.LineStatus.ToString();
        parameters["now"] = now;
        parameters["by"] = by.Value;
        parameters["version"] = line.Version;
        return parameters;
    }
}

/// <summary>
/// What the manual journal commands share (P11-4): the stable rejection codes, the lines resolved against the company's chart, the
/// lines of an UPDATE matched by number, and the view the commands and the read return.
/// </summary>
internal static class ManualJournalDrafts
{
    public const string NotFound = "manual_journal_not_found";
    public const string NotDraft = "document_not_draft";
    public const string VersionStale = "version_stale";
    public const string AccountUnknown = "account_unknown";

    public static Error NotFoundError(Guid id) => Error.NotFound(NotFound, $"Manual journal {id} does not exist.");

    /// <summary>R-API-02: the version in If-Match must be the row's; the pipeline never stores this rejection.</summary>
    public static Error? VersionCheck(DocumentRow document, long expectedVersion) =>
        document.Version == expectedVersion ? null : Error.PreconditionFailed(VersionStale, $"Manual journal {document.Id} is at version {document.Version}, not {expectedVersion}.");

    /// <summary>
    /// The lines as they will be stored: an account that does not exist is a 400 without a rule, one of another chart than the
    /// company's R-DOC-01 (D-75); plain checks, POST decides on the locked account rows (P11-5). A line without a description takes
    /// the header's as it is at this write.
    /// </summary>
    public static async Task<Result<IReadOnlyList<AccountLineRow>>> ResolveLinesAsync(IUnitOfWork unitOfWork, Guid documentId, Guid companyId, Guid chartId, string description, IReadOnlyList<ManualJournalLineInput>? inputs, CancellationToken cancellationToken)
    {
        IReadOnlyList<ManualJournalLineInput> given = inputs ?? [];
        IReadOnlyDictionary<Guid, Guid> charts = await ManualJournalStore.AccountChartsAsync(unitOfWork, given.Select(input => input.AccountId!.Value), cancellationToken);
        List<AccountLineRow> lines = [];
        foreach (ManualJournalLineInput input in given)
        {
            Guid account = input.AccountId!.Value;
            int lineNumber = input.LineNumber!.Value;
            Dictionary<string, string> details = new(StringComparer.Ordinal) { ["lineNumber"] = lineNumber.ToString(CultureInfo.InvariantCulture), ["field"] = "accountId" };
            if (!charts.TryGetValue(account, out Guid chart))
            {
                return Error.Validation(AccountUnknown, $"Line {lineNumber}: account {account} does not exist.", details: details);
            }

            if (chart != chartId)
            {
                return Error.Rule(PostingGuardCodes.RuleId, PostingGuardCodes.AccountOtherChart, $"Line {lineNumber}: account {account} is not in the chart of accounts of company {companyId}.", details);
            }

            lines.Add(new AccountLineRow(EntityId.New(), documentId, lineNumber, LineStatus.Open, account, DecimalRounding.Trim(input.Amount!.Value), DocumentDrafts.Trimmed(input.Description) ?? description, Version: 1));
        }

        return lines;
    }

    /// <summary>
    /// Specification, shared rules, as <see cref="DocumentDrafts.MergeLinesAsync"/>: a new number inserts, a changed line updates, a
    /// line left out becomes Cancelled, a cancelled number given again reopens; nothing is deleted. One audit event per changed line
    /// (R-AUD-01). Returns the lines as stored, without the Cancelled ones, and the line events.
    /// </summary>
    public static async Task<(IReadOnlyList<AccountLineRow> Stored, IReadOnlyList<DocumentLineEvent> Events)> MergeLinesAsync(ICommandContext context, Guid documentId, Guid companyId, IReadOnlyList<AccountLineRow> wanted, CancellationToken cancellationToken)
    {
        IUnitOfWork unitOfWork = context.UnitOfWork;
        Dictionary<int, AccountLineRow> left = (await ManualJournalStore.LinesAsync(unitOfWork, documentId, cancellationToken)).ToDictionary(line => line.LineNumber);
        List<DocumentLineEvent> events = [];
        List<AccountLineRow> stored = [];
        foreach (AccountLineRow line in wanted)
        {
            if (!left.Remove(line.LineNumber, out AccountLineRow? current))
            {
                await ManualJournalStore.InsertLineAsync(unitOfWork, companyId, line, context.Now, context.Principal.UserId, cancellationToken);
                events.Add(Record(context, null, line, LineChange.Inserted));
                stored.Add(line);
                continue;
            }

            bool reopened = current.LineStatus == LineStatus.Cancelled;
            AccountLineRow changed = line with { Id = current.Id, LineStatus = reopened ? LineStatus.Open : current.LineStatus, Version = current.Version };
            if (changed == current)
            {
                stored.Add(current);
                continue;
            }

            stored.Add(await UpdateAsync(current, changed, reopened ? LineChange.Reopened : LineChange.Changed));
        }

        foreach (AccountLineRow line in left.Values.Where(line => line.LineStatus != LineStatus.Cancelled))
        {
            await UpdateAsync(line, line with { LineStatus = LineStatus.Cancelled }, LineChange.Cancelled);
        }

        return (stored, events);

        async Task<AccountLineRow> UpdateAsync(AccountLineRow before, AccountLineRow after, LineChange change)
        {
            AccountLineRow updated = after with { Version = before.Version + 1 };
            await ManualJournalStore.UpdateLineAsync(unitOfWork, updated, context.Now, context.Principal.UserId, cancellationToken);
            events.Add(Record(context, before, updated, change));
            return updated;
        }
    }

    /// <summary>One audit event for a written line (R-AUD-01) and the line's part of the document's event.</summary>
    public static DocumentLineEvent Record(ICommandContext context, AccountLineRow? before, AccountLineRow after, LineChange change)
    {
        IReadOnlyDictionary<string, FieldChange> changes = DocumentAudit.LineChanges(before, after);
        context.Audit.Record(DocumentAudit.LineEntity, after.Id, changes);
        return new DocumentLineEvent(after.Id, after.LineNumber, change, changes);
    }

    public static ManualJournalView View(DocumentRow document, IEnumerable<AccountLineRow> lines) => new(
        document.Id,
        document.CompanyId,
        document.DocumentType,
        document.Status.ToDocumentStatus(),
        document.DocumentNumber,
        document.DraftReference,
        new BusinessDate(document.DocumentDate),
        document.PostingDate is { } postingDate ? new BusinessDate(postingDate) : null,
        CurrencyCode.From(document.Currency),
        Description(document),
        document.ExternalReference,
        document.PostedAt,
        document.PostedBy,
        document.Reason,
        document.ReversedAt,
        document.ReversedBy,
        document.ReversalPostingDate is { } reversalDate ? new BusinessDate(reversalDate) : null,
        document.Version,
        // Specification, shared rules: a Cancelled line stays stored and is left out of the draft the API shows.
        [.. lines.Where(line => line.LineStatus != LineStatus.Cancelled).OrderBy(line => line.LineNumber)
            .Select(line => new ManualJournalLineView(line.Id, line.LineNumber, line.LineStatus, line.AccountId, line.Amount, line.Description, line.Version))]);

    /// <summary>The header's description, which every manual journal has (manual_journal.description is not null).</summary>
    public static string Description(DocumentRow document) =>
        document.JournalDescription ?? throw new InvalidOperationException($"Manual journal {document.Id} has no manual_journal row (P11-1).");
}
