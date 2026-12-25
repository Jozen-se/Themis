using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Messaging;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Documents;

/// <summary>
/// INVENTORY_ADJUSTMENT.REVERSE (milestone 2 step 9; D-56, D-74): the guards that need no lock, in this order: Posted and the
/// listed transition (R-DOC-01, so a Draft, a Discarded and a Reversed document are refused), the version (R-API-02), a posting
/// date, not before the original one (R-LED-04). The handler evaluates FISCAL_PERIOD.POST_SOFT_CLOSED in the document's company
/// and passes the flag, as POST does (P6-8). Then lock class 1, the versioned update of the document row (R-LED-08), and the
/// posting service, which holds every other guard of the reversal and finds the original entries itself (P9-12). The document
/// becomes Reversed with its reason and reversal fields and keeps its number; its lines are not touched (P9-6). One audit event
/// for the document row, with the reason in its changes as for ACCOUNT.BLOCK, and INVENTORY_ADJUSTMENT_REVERSED with the same
/// header changes and no line events (P9-8, D-44, D-51).
/// </summary>
internal sealed class ReverseInventoryAdjustmentHandler : ICommandHandler<ReverseInventoryAdjustment, InventoryAdjustmentView>
{
    public const string ReversalDateBeforeOriginal = "reversal_date_before_original";

    private readonly IDocumentStateMachine _stateMachine;
    private readonly IAccessControl _accessControl;
    private readonly IPostingService _posting;

    public ReverseInventoryAdjustmentHandler(IDocumentStateMachine stateMachine, IAccessControl accessControl, IPostingService posting)
    {
        _stateMachine = stateMachine;
        _accessControl = accessControl;
        _posting = posting;
    }

    public async Task<Result<InventoryAdjustmentView>> HandleAsync(ReverseInventoryAdjustment command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;

        DocumentRow? before = await DocumentStore.FindAsync(unitOfWork, command.Id, null, cancellationToken);
        if (before is null || before.DocumentType != DocumentTypes.InventoryAdjustment)
        {
            return InventoryAdjustmentDrafts.NotFoundError(command.Id);
        }

        // R-DOC-01: Posted and the listed REVERSE transition; the engine names the event (INVENTORY_ADJUSTMENT_REVERSED, D-44).
        Result<DocumentTransition> transition = await _stateMachine.ResolveAsync(unitOfWork, before.DocumentType, before.Status, DocumentTypes.ReverseVerb, cancellationToken);
        if (transition.IsFailure)
        {
            return Result<InventoryAdjustmentView>.Failure(transition.Errors);
        }

        if (InventoryAdjustmentDrafts.VersionCheck(before, command.ExpectedVersion) is { } stale)
        {
            return stale;
        }

        // R-LED-04: the reversal's own posting date; its period is the posting service's to read and check (P6-1, P9-4).
        if (command.PostingDate is not { } reversalDate)
        {
            return Error.Rule("R-LED-04", PostInventoryAdjustmentHandler.PostingDateRequired, "A reversal needs a posting date in an open period.");
        }

        if (before.PostingDate is not { } originalDate)
        {
            throw new InvalidOperationException($"Inventory adjustment {before.Id} is {before.Status} without a posting date (R-LED-04).");
        }

        if (reversalDate.Value < originalDate)
        {
            return Error.Rule("R-LED-04", ReversalDateBeforeOriginal, $"The reversal's posting date {reversalDate} is before the original posting date {new BusinessDate(originalDate)}.");
        }

        DateTimeOffset now = context.Now;
        UserId by = context.Principal.UserId;

        // P6-8, P9-9 (R-LED-04): evaluated in the document's company, never in another one the user holds it in.
        Result mayPostSoftClosed = await _accessControl.AuthorizeAsync(unitOfWork, context.Principal, FiscalPeriodPermissions.PostSoftClosed, RequestScope.ForCompany(before.CompanyId), now, cancellationToken);

        // R-LED-08, lock class 1: the document row by its versioned update, which increments the version once (R-API-02); a second REVERSE waits here and finds the version moved.
        if (await DocumentStore.LockForPostingAsync(unitOfWork, before.Id, command.ExpectedVersion, now, by, cancellationToken) != 1)
        {
            return Error.PreconditionFailed(InventoryAdjustmentDrafts.VersionStale, $"Inventory adjustment {command.Id} changed since version {command.ExpectedVersion} was read.");
        }

        // R-LED-08, D-61: the lines the answer shows, read on the locked document before the posting service takes the journal entry number; a reversal does not touch them.
        IReadOnlyList<DocumentLineRow> lines = await DocumentStore.LinesAsync(unitOfWork, before.Id, cancellationToken);

        // R-LED-01, R-LED-05: the posting service writes the opposite entries, or the whole command rolls back. It gets no amount, account or entry id (P9-12).
        ReversalPosting reversal = new(before.Id, before.CompanyId, reversalDate, mayPostSoftClosed.IsSuccess, $"Reversal of inventory adjustment {before.DocumentNumber}");
        Result<PostingOutcome> outcome = await _posting.PostAsync(reversal, context, cancellationToken);
        if (outcome.IsFailure)
        {
            return Result<InventoryAdjustmentView>.Failure(outcome.Errors);
        }

        DocumentRow after = before with
        {
            Status = transition.Value.To,
            Reason = command.Reason!.Trim(),
            ReversedAt = now,
            ReversedBy = by.Value,
            ReversalPostingDate = reversalDate.Value,
            Version = before.Version + 1,
        };
        await DocumentStore.MarkReversedAsync(unitOfWork, after, now, by, cancellationToken);
        IReadOnlyDictionary<string, FieldChange> changes = DocumentAudit.DocumentChanges(before, after);
        context.Audit.Record(DocumentAudit.DocumentEntity, after.Id, changes);
        context.Outbox.Publish(transition.Value.EventName, EventNames.DefaultSchemaVersion, DocumentTypes.InventoryAdjustment, after.Id, after.CompanyId,
            new DocumentEvent(after.Id, after.DocumentType, after.Status, after.Version, changes, []));
        return InventoryAdjustmentDrafts.View(after, lines);
    }
}

/// <summary>REVERSE's reason (D-74, P9-4): 1 to 500 characters after trimming, else 400 and nothing is stored, as ACCOUNT.BLOCK.</summary>
internal sealed class ReverseInventoryAdjustmentValidator : ICommandValidator<ReverseInventoryAdjustment>
{
    public const int ReasonMaxLength = 500;

    public IEnumerable<Error> Validate(ReverseInventoryAdjustment command)
    {
        ArgumentNullException.ThrowIfNull(command);
        foreach (Error error in BusinessDateRange.Check(("postingDate", command.PostingDate)))
        {
            yield return error;
        }

        Dictionary<string, string> field = new(StringComparer.Ordinal) { ["field"] = "reason" };
        if (string.IsNullOrWhiteSpace(command.Reason))
        {
            yield return Error.Validation("reason_required", "Reversing an inventory adjustment needs a reason.", details: field);
        }
        else if (command.Reason.Trim().Length > ReasonMaxLength)
        {
            yield return Error.Validation("reason_too_long", $"The reason holds at most {ReasonMaxLength} characters.", details: field);
        }
    }
}
