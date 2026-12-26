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
/// STOCK_STATUS_CHANGE.POST (milestone 2 step 10, P10-4; R-INV-08, D-75). The guards that need no lock, in the order
/// INVENTORY_ADJUSTMENT.POST has them: Draft and the listed transition (R-DOC-01), the version (R-API-02), a posting date (R-LED-04), at
/// least one Open line and a reason code (R-DOC-01). The handler evaluates FISCAL_PERIOD.POST_SOFT_CLOSED in the document's company and
/// passes the flag (P6-8). Then lock class 1, the versioned update of the document row (R-LED-08), the four-eyes check (R-SEC-03), and the posting service, which
/// decides every guard on master data, period and stock on its own locked reads and writes both entries of each line. The document and
/// its lines are updated with one audit event each (R-AUD-01, D-51), and STOCK_STATUS_CHANGED is published (D-44, D-50).
/// </summary>
internal sealed class PostStockStatusChangeHandler : ICommandHandler<PostStockStatusChange, StockStatusChangeView>
{
    /// <summary>The description the posting request carries; a status change writes no journal entry, so nothing stores it (R-INV-08).</summary>
    private const string JournalDescription = "Stock status change";

    private readonly IDocumentStateMachine _stateMachine;
    private readonly IAccessControl _accessControl;
    private readonly IPostingService _posting;
    private readonly ISettingsReader _settings;

    public PostStockStatusChangeHandler(IDocumentStateMachine stateMachine, IAccessControl accessControl, IPostingService posting, ISettingsReader settings)
    {
        _stateMachine = stateMachine;
        _accessControl = accessControl;
        _posting = posting;
        _settings = settings;
    }

    public async Task<Result<StockStatusChangeView>> HandleAsync(PostStockStatusChange command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;

        DocumentRow? before = await DocumentStore.FindAsync(unitOfWork, command.Id, null, cancellationToken);
        if (before is null || before.DocumentType != DocumentTypes.StockStatusChange)
        {
            return StockStatusChangeDrafts.NotFoundError(command.Id);
        }

        // R-DOC-01: Draft and the listed POST transition; the engine names the event (STOCK_STATUS_CHANGED, D-44).
        Result<DocumentTransition> transition = await _stateMachine.ResolveAsync(unitOfWork, before.DocumentType, before.Status, DocumentTypes.PostVerb, cancellationToken);
        if (transition.IsFailure)
        {
            return Result<StockStatusChangeView>.Failure(transition.Errors);
        }

        if (StockStatusChangeDrafts.VersionCheck(before, command.ExpectedVersion) is { } stale)
        {
            return stale;
        }

        // R-LED-04: a posting date; its period is the posting service's to read and check, after its company row lock (P6-1).
        if (before.PostingDate is not { } postingDate)
        {
            return Error.Rule("R-LED-04", PostInventoryAdjustmentHandler.PostingDateRequired, "Posting needs a posting date in an open period.");
        }

        // The guards without a rule of their own, under R-DOC-01 with a code naming the guard (Specification, shared rules).
        IReadOnlyList<DocumentLineRow> lines = await DocumentStore.LinesAsync(unitOfWork, before.Id, cancellationToken);
        List<DocumentLineRow> open = [.. lines.Where(line => line.LineStatus == LineStatus.Open)];
        if (open.Count == 0)
        {
            return Error.Rule("R-DOC-01", PostInventoryAdjustmentHandler.NoOpenLines, "Posting needs at least one Open line.");
        }

        if (before.StatusReasonCode is null)
        {
            return Error.Rule("R-DOC-01", PostInventoryAdjustmentHandler.ReasonCodeRequired, "Posting needs a reason code.");
        }

        // P10-4, P10-5: the lines as stored, the warehouse never re-defaulted from the header. The posting service checks item,
        // warehouse and unit on its read after the company row lock (RR-67) and owns the cost of 0, so no cost or account is passed.
        List<StatusMovement> movements = [.. open.Select(line => new StatusMovement(line.Id, line.LineNumber, line.ItemId, line.WarehouseId, line.StockStatus, StockStatusChangeDrafts.ToStatus(line), UnitCode.From(line.UnitCode), line.QuantityBase, line.LotId))];

        DateTimeOffset now = context.Now;
        UserId by = context.Principal.UserId;

        // P6-8 (R-LED-04): FISCAL_PERIOD.POST_SOFT_CLOSED is evaluated in the document's company, never in another one the user
        // holds it in; the posting service decides on its locked period read whether the flag is needed.
        Result mayPostSoftClosed = await _accessControl.AuthorizeAsync(unitOfWork, context.Principal, FiscalPeriodPermissions.PostSoftClosed, RequestScope.ForCompany(before.CompanyId), now, cancellationToken);

        // R-LED-08, lock class 1: the document row by its versioned update, which increments the version once (R-API-02).
        if (await DocumentStore.LockForPostingAsync(unitOfWork, before.Id, command.ExpectedVersion, now, by, cancellationToken) != 1)
        {
            return Error.PreconditionFailed(StockStatusChangeDrafts.VersionStale, $"Stock status change {command.Id} changed since version {command.ExpectedVersion} was read.");
        }

        // R-SEC-03 (D-62, P13-8): decided on the row as it was before the update above, which has now proved it current.
        if (await FourEyes.CheckAsync(_settings, unitOfWork, before, SettingKeys.FourEyesStockStatusChange, by, cancellationToken) is { } sameUser)
        {
            return sameUser;
        }

        // R-LED-05, R-LED-07: the posting service writes the ledgers and caches, or the whole command rolls back.
        // D-65: the currency's minor units and the rounding mode are the posting service's to read, under its lock of the company row.
        NewPosting posting = new(before.Id, before.CompanyId, CurrencyCode.From(before.Currency), new BusinessDate(postingDate), new BusinessDate(before.DocumentDate), mayPostSoftClosed.IsSuccess,
            DocumentTypes.StockStatusChange, JournalDescription, movements);
        Result<PostingOutcome> outcome = await _posting.PostAsync(posting, context, cancellationToken);
        if (outcome.IsFailure)
        {
            return Result<StockStatusChangeView>.Failure(outcome.Errors);
        }

        // The document update: status, document number, posted_at and posted_by; the version stays as the lock left it.
        DocumentRow after = before with { Status = transition.Value.To, DocumentNumber = outcome.Value.DocumentNumber, PostedAt = now, PostedBy = by.Value, Version = before.Version + 1 };
        await DocumentStore.MarkPostedAsync(unitOfWork, after, now, by, cancellationToken);
        IReadOnlyDictionary<string, FieldChange> headerChanges = DocumentAudit.DocumentChanges(before, after);
        context.Audit.Record(DocumentAudit.DocumentEntity, after.Id, headerChanges);

        // P10-7: unit cost and cost amount as on both inventory entries of the line (R-DOC-05), which is 0 (R-INV-08); one audit event per line.
        Dictionary<Guid, PostedLine> posted = outcome.Value.Lines.GroupBy(line => line.LineId).ToDictionary(entries => entries.Key, entries => entries.First());
        List<DocumentLineEvent> lineEvents = [];
        List<DocumentLineRow> stored = [];
        foreach (DocumentLineRow line in lines)
        {
            if (!posted.TryGetValue(line.Id, out PostedLine? costed))
            {
                stored.Add(line);
                continue;
            }

            DocumentLineRow updated = line with { UnitCost = DecimalRounding.Trim(costed.UnitCost), CostAmount = DecimalRounding.Trim(costed.CostAmount), Version = line.Version + 1 };
            await DocumentStore.SetLineCostAsync(unitOfWork, updated, now, by, cancellationToken);
            IReadOnlyDictionary<string, FieldChange> changes = DocumentAudit.LineChanges(line, updated);
            context.Audit.Record(DocumentAudit.LineEntity, updated.Id, changes);
            lineEvents.Add(new DocumentLineEvent(updated.Id, updated.LineNumber, LineChange.Posted, changes));
            stored.Add(updated);
        }

        // D-44 and D-50: STOCK_STATUS_CHANGED, the business name the registry records for POST, with the document's company in the envelope.
        context.Outbox.Publish(transition.Value.EventName, EventNames.DefaultSchemaVersion, DocumentTypes.StockStatusChange, after.Id, after.CompanyId,
            new DocumentEvent(after.Id, after.DocumentType, after.Status, after.Version, headerChanges, lineEvents));
        return StockStatusChangeDrafts.View(after, stored);
    }
}
