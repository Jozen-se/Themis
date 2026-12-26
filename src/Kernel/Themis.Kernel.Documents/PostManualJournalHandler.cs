using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Messaging;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Contracts.Settings;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Documents;

/// <summary>
/// MANUAL_JOURNAL.POST (milestone 2 step 11, P11-5, P11-8; D-75, R-LED-07). The guards that need no lock, in the order
/// STOCK_STATUS_CHANGE.POST has them: Draft and the listed transition (R-DOC-01), the version (R-API-02) and a posting date
/// (R-LED-04). The handler evaluates FISCAL_PERIOD.POST_SOFT_CLOSED in the document's company and passes the flag (P6-8). Then lock
/// class 1, the versioned update of the document row (R-LED-08), the four-eyes check (R-SEC-03), and the posting service, which decides every guard on the lines,
/// the company, the period and the accounts itself and writes the journal entry. The document is updated with one audit event
/// (R-AUD-01, D-51); its lines are not touched. JOURNAL_POSTED is published (D-44, D-50).
/// </summary>
internal sealed class PostManualJournalHandler : ICommandHandler<PostManualJournal, ManualJournalView>
{
    private readonly IDocumentStateMachine _stateMachine;
    private readonly IAccessControl _accessControl;
    private readonly IPostingService _posting;
    private readonly ISettingsReader _settings;

    public PostManualJournalHandler(IDocumentStateMachine stateMachine, IAccessControl accessControl, IPostingService posting, ISettingsReader settings)
    {
        _stateMachine = stateMachine;
        _accessControl = accessControl;
        _posting = posting;
        _settings = settings;
    }

    public async Task<Result<ManualJournalView>> HandleAsync(PostManualJournal command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;

        DocumentRow? before = await DocumentStore.FindAsync(unitOfWork, command.Id, null, cancellationToken);
        if (before is null || before.DocumentType != DocumentTypes.ManualJournal)
        {
            return ManualJournalDrafts.NotFoundError(command.Id);
        }

        // R-DOC-01: Draft and the listed POST transition; the engine names the event (JOURNAL_POSTED, D-44).
        Result<DocumentTransition> transition = await _stateMachine.ResolveAsync(unitOfWork, before.DocumentType, before.Status, DocumentTypes.PostVerb, cancellationToken);
        if (transition.IsFailure)
        {
            return Result<ManualJournalView>.Failure(transition.Errors);
        }

        if (ManualJournalDrafts.VersionCheck(before, command.ExpectedVersion) is { } stale)
        {
            return stale;
        }

        // R-LED-04: a posting date; its period is the posting service's to read and check, after its company row lock (P6-1).
        if (before.PostingDate is not { } postingDate)
        {
            return Error.Rule("R-LED-04", PostInventoryAdjustmentHandler.PostingDateRequired, "Posting needs a posting date in an open period.");
        }

        // P11-6: the Open lines as stored; how many there are, their sum and their accounts are the posting service's to decide.
        IReadOnlyList<AccountLineRow> lines = await ManualJournalStore.LinesAsync(unitOfWork, before.Id, cancellationToken);
        IReadOnlyList<JournalPostingLine> open = [.. lines.Where(line => line.LineStatus == LineStatus.Open).Select(line => new JournalPostingLine(line.Id, line.LineNumber, line.AccountId, line.Amount))];

        DateTimeOffset now = context.Now;
        UserId by = context.Principal.UserId;

        // P6-8 (R-LED-04): FISCAL_PERIOD.POST_SOFT_CLOSED is evaluated in the document's company, never in another one the user
        // holds it in; the posting service decides on its locked period read whether the flag is needed.
        Result mayPostSoftClosed = await _accessControl.AuthorizeAsync(unitOfWork, context.Principal, FiscalPeriodPermissions.PostSoftClosed, RequestScope.ForCompany(before.CompanyId), now, cancellationToken);

        // R-LED-08, lock class 1: the document row by its versioned update, which increments the version once (R-API-02).
        if (await DocumentStore.LockForPostingAsync(unitOfWork, before.Id, command.ExpectedVersion, now, by, cancellationToken) != 1)
        {
            return Error.PreconditionFailed(ManualJournalDrafts.VersionStale, $"Manual journal {command.Id} changed since version {command.ExpectedVersion} was read.");
        }

        // R-SEC-03 (D-62, P13-8): decided on the row as it was before the update above, which has now proved it current.
        if (await FourEyes.CheckAsync(_settings, unitOfWork, before, SettingKeys.FourEyesManualJournal, by, cancellationToken) is { } sameUser)
        {
            return sameUser;
        }

        // R-LED-05, R-LED-07: the posting service writes the journal entry, or the whole command rolls back.
        // D-65: the currency's minor units and the rounding mode are the posting service's to read, under its lock of the company row.
        JournalPosting posting = new(before.Id, before.CompanyId, CurrencyCode.From(before.Currency), new BusinessDate(postingDate), new BusinessDate(before.DocumentDate), mayPostSoftClosed.IsSuccess,
            DocumentTypes.ManualJournal, ManualJournalDrafts.Description(before), open);
        Result<PostingOutcome> outcome = await _posting.PostAsync(posting, context, cancellationToken);
        if (outcome.IsFailure)
        {
            return Result<ManualJournalView>.Failure(outcome.Errors);
        }

        // The document update: status, document number, posted_at and posted_by; the version stays as the lock left it.
        DocumentRow after = before with { Status = transition.Value.To, DocumentNumber = outcome.Value.DocumentNumber, PostedAt = now, PostedBy = by.Value, Version = before.Version + 1 };
        await DocumentStore.MarkPostedAsync(unitOfWork, after, now, by, cancellationToken);
        IReadOnlyDictionary<string, FieldChange> headerChanges = DocumentAudit.DocumentChanges(before, after);
        context.Audit.Record(DocumentAudit.DocumentEntity, after.Id, headerChanges);

        // D-44 and D-50: JOURNAL_POSTED, the business name the registry records for POST, with the document's company in the envelope.
        context.Outbox.Publish(transition.Value.EventName, EventNames.DefaultSchemaVersion, DocumentTypes.ManualJournal, after.Id, after.CompanyId,
            new DocumentEvent(after.Id, after.DocumentType, after.Status, after.Version, headerChanges, []));
        return ManualJournalDrafts.View(after, lines);
    }
}
