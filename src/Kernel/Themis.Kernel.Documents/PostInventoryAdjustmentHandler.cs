using System.Globalization;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.MasterData;
using Themis.Kernel.Contracts.Messaging;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Contracts.Settings;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Documents;

/// <summary>
/// INVENTORY_ADJUSTMENT.POST (step 8 brief; milestone 2 step 6): the guards of the state machine before any lock, in
/// this order, each with its rule and its own code: Draft and the listed transition (R-DOC-01); a posting date
/// (R-LED-04); at least one Open line, a reason code, every item Stocked and Active in the company, a lot on the line exactly when the item is lot-tracked (D-76)
/// (guards without a rule of their own, rejected under R-DOC-01 with a code naming the guard); no entered cost on an
/// outbound line (R-INV-05). POST uses each line's stored warehouse and never re-defaults it from the header. The
/// handler evaluates FISCAL_PERIOD.POST_SOFT_CLOSED in the document's company and passes the flag (P6-8); it no longer
/// reads the period, which the posting service resolves after its company row lock and checks there (R-LED-04, P6-1).
/// Then lock class 1, the versioned update of the document row (R-LED-08, R-API-02), the four-eyes check (R-SEC-03), the posting service (R-LED-05,
/// R-LED-07), and the document and line updates with one audit event each (R-AUD-01 as amended by D-51) and
/// INVENTORY_ADJUSTED (D-44, D-50). Ledger rows, caches and series counters get no audit event of their own; they carry
/// or are traced through the command id (D-51).
/// </summary>
internal sealed class PostInventoryAdjustmentHandler : ICommandHandler<PostInventoryAdjustment, InventoryAdjustmentView>
{
    public const string PostingDateRequired = "posting_date_required";
    public const string NoOpenLines = "no_open_lines";
    public const string ReasonCodeRequired = "reason_code_required";
    public const string ItemNotStocked = PostingGuardCodes.ItemNotStocked;
    public const string ItemNotActive = PostingGuardCodes.ItemNotActive;
    public const string LotRequired = PostingGuardCodes.LotRequired;
    public const string LotNotAllowed = PostingGuardCodes.LotNotAllowed;
    public const string EnteredCostOnOutbound = "entered_unit_cost_on_outbound";

    /// <summary>The journal entry's description, before the document number the posting takes.</summary>
    private const string JournalDescription = "Inventory adjustment";

    private readonly IDocumentStateMachine _stateMachine;
    private readonly IAccessControl _accessControl;
    private readonly IPostingService _posting;
    private readonly ISettingsReader _settings;

    public PostInventoryAdjustmentHandler(IDocumentStateMachine stateMachine, IAccessControl accessControl, IPostingService posting, ISettingsReader settings)
    {
        _stateMachine = stateMachine;
        _accessControl = accessControl;
        _posting = posting;
        _settings = settings;
    }

    public async Task<Result<InventoryAdjustmentView>> HandleAsync(PostInventoryAdjustment command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;

        DocumentRow? before = await DocumentStore.FindAsync(unitOfWork, command.Id, null, cancellationToken);
        if (before is null || before.DocumentType != DocumentTypes.InventoryAdjustment)
        {
            return InventoryAdjustmentDrafts.NotFoundError(command.Id);
        }

        // R-DOC-01: Draft and the listed POST transition; the engine names the event (INVENTORY_ADJUSTED, D-44).
        Result<DocumentTransition> transition = await _stateMachine.ResolveAsync(unitOfWork, before.DocumentType, before.Status, DocumentTypes.PostVerb, cancellationToken);
        if (transition.IsFailure)
        {
            return Result<InventoryAdjustmentView>.Failure(transition.Errors);
        }

        if (InventoryAdjustmentDrafts.VersionCheck(before, command.ExpectedVersion) is { } stale)
        {
            return stale;
        }

        // R-LED-04: a posting date; its period is the posting service's to read and check, after its company row lock (P6-1).
        if (before.PostingDate is not { } postingDate)
        {
            return Error.Rule("R-LED-04", PostingDateRequired, "Posting needs a posting date in an open period.");
        }

        // The guards without a rule of their own, under R-DOC-01 with a code naming the guard (Specification, shared rules).
        IReadOnlyList<DocumentLineRow> lines = await DocumentStore.LinesAsync(unitOfWork, before.Id, cancellationToken);
        List<DocumentLineRow> open = [.. lines.Where(line => line.LineStatus == LineStatus.Open)];
        if (open.Count == 0)
        {
            return Error.Rule("R-DOC-01", NoOpenLines, "Posting needs at least one Open line.");
        }

        if (before.ReasonCode is not { } reasonCode)
        {
            return Error.Rule("R-DOC-01", ReasonCodeRequired, "Posting needs a reason code.");
        }

        PostingRole stock = new(AccountRoles.Inventory);
        PostingRole adjustment = new(AccountRoles.InventoryAdjustment, reasonCode);
        List<PostingMovement> movements = [];
        foreach (DocumentLineRow line in open)
        {
            Dictionary<string, string> details = new(StringComparer.Ordinal) { ["lineNumber"] = line.LineNumber.ToString(CultureInfo.InvariantCulture) };
            ItemPostingData? item = await DocumentStore.ItemPostingDataAsync(unitOfWork, line.ItemId, before.CompanyId, cancellationToken);
            if (item is null || item.ItemType != ItemType.Stocked)
            {
                return Error.Rule("R-DOC-01", ItemNotStocked, $"Line {line.LineNumber}: item {line.ItemId} is not a Stocked item.", details);
            }

            if (item.Status != MasterDataStatus.Active)
            {
                return Error.Rule("R-DOC-01", ItemNotActive, $"Line {line.LineNumber}: item {line.ItemId} is {item.Status} in the company.", details);
            }

            // D-76 (P12-8): a lot-tracked item needs a lot on the line, and another item takes none.
            if (item.LotTracking == LotTracking.Required && line.LotId is null)
            {
                return Error.Rule("R-DOC-01", LotRequired, $"Line {line.LineNumber}: item {line.ItemId} is lot-tracked and needs a lot.", details);
            }

            if (item.LotTracking == LotTracking.None && line.LotId is not null)
            {
                return Error.Rule("R-DOC-01", LotNotAllowed, $"Line {line.LineNumber}: item {line.ItemId} is not lot-tracked and takes no lot.", details);
            }

            // R-INV-05: an outbound line's cost comes from the algorithm; an entered cost on it is refused.
            if (line.QuantityBase < 0 && line.EnteredUnitCost is not null)
            {
                return Error.Rule("R-INV-05", EnteredCostOnOutbound, $"Line {line.LineNumber}: an outbound line takes its cost from the moving average, not from an entered unit cost.", details);
            }

            // The line's stored warehouse, stock status and unit, never re-defaulted from the header (Specification, DocumentLine.warehouse_id).
            // P7-1 (RR-67): these checks are early ones on a read before any lock; the posting service decides on its read after the
            // company row lock, where it also checks the unit against the base unit and the warehouse status, and takes the group.
            // E-01 (inbound: debit INVENTORY, credit INVENTORY_ADJUSTMENT) and E-02 (outbound: the reverse).
            bool inbound = line.QuantityBase > 0;
            movements.Add(new PostingMovement(line.Id, line.LineNumber, line.ItemId, line.WarehouseId, line.StockStatus, UnitCode.From(line.UnitCode), line.QuantityBase,
                inbound ? MovementType.AdjustmentIn : MovementType.AdjustmentOut, line.EnteredUnitCost, Debit: inbound ? stock : adjustment, Credit: inbound ? adjustment : stock, line.LotId));
        }

        DateTimeOffset now = context.Now;
        UserId by = context.Principal.UserId;

        // P6-8 (R-LED-04): FISCAL_PERIOD.POST_SOFT_CLOSED is evaluated in the document's company, never in another one the user
        // holds it in; the posting service decides on its locked period read whether the flag is needed.
        Result mayPostSoftClosed = await _accessControl.AuthorizeAsync(unitOfWork, context.Principal, FiscalPeriodPermissions.PostSoftClosed, RequestScope.ForCompany(before.CompanyId), now, cancellationToken);

        // R-LED-08, lock class 1: the document row by its versioned update, which increments the version once (R-API-02).
        if (await DocumentStore.LockForPostingAsync(unitOfWork, before.Id, command.ExpectedVersion, now, by, cancellationToken) != 1)
        {
            return Error.PreconditionFailed(InventoryAdjustmentDrafts.VersionStale, $"Inventory adjustment {command.Id} changed since version {command.ExpectedVersion} was read.");
        }

        // R-SEC-03 (D-62, P13-8): decided on the row as it was before the update above, which has now proved it current.
        if (await FourEyes.CheckAsync(_settings, unitOfWork, before, SettingKeys.FourEyesInventoryAdjustment, by, cancellationToken) is { } sameUser)
        {
            return sameUser;
        }

        // R-LED-05, R-LED-07: the posting service writes the ledgers and caches, or the whole command rolls back.
        // D-65: the currency's minor units and the rounding mode are the posting service's to read, under its lock of the company row.
        NewPosting posting = new(before.Id, before.CompanyId, CurrencyCode.From(before.Currency), new BusinessDate(postingDate), new BusinessDate(before.DocumentDate), mayPostSoftClosed.IsSuccess,
            DocumentTypes.InventoryAdjustment, JournalDescription, movements);
        Result<PostingOutcome> outcome = await _posting.PostAsync(posting, context, cancellationToken);
        if (outcome.IsFailure)
        {
            return Result<InventoryAdjustmentView>.Failure(outcome.Errors);
        }

        // The document update: status, document number, posted_at and posted_by; the version stays as the lock left it.
        DocumentRow after = before with { Status = transition.Value.To, DocumentNumber = outcome.Value.DocumentNumber, PostedAt = now, PostedBy = by.Value, Version = before.Version + 1 };
        await DocumentStore.MarkPostedAsync(unitOfWork, after, now, by, cancellationToken);
        IReadOnlyDictionary<string, FieldChange> headerChanges = DocumentAudit.DocumentChanges(before, after);
        context.Audit.Record(DocumentAudit.DocumentEntity, after.Id, headerChanges);

        // The line updates: unit cost and cost amount as on the inventory entries (R-DOC-05), one audit event each.
        Dictionary<Guid, PostedLine> posted = outcome.Value.Lines.ToDictionary(line => line.LineId);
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

        // D-44 and D-50: INVENTORY_ADJUSTED, the business name the registry records for POST, with the document's company in the envelope.
        context.Outbox.Publish(transition.Value.EventName, EventNames.DefaultSchemaVersion, DocumentTypes.InventoryAdjustment, after.Id, after.CompanyId,
            new DocumentEvent(after.Id, after.DocumentType, after.Status, after.Version, headerChanges, lineEvents));
        return InventoryAdjustmentDrafts.View(after, stored);
    }
}
