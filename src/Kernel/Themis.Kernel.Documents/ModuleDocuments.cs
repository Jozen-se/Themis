using System.Runtime.CompilerServices;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Messaging;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Contracts.Settings;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Documents;

/// <summary>
/// The document contract for modules (C-8, P31-6) over what the kernel's own document types use: <see cref="DocumentStore"/>,
/// <see cref="DocumentDrafts"/>, the state machine engine and the numbering service.
/// </summary>
internal sealed class ModuleDocuments : IModuleDocuments
{
    public const string NotFound = "document_not_found";
    public const string SourceUnknown = "source_document_unknown";
    public const string SourceLineUnknown = "source_line_unknown";

    /// <summary>How far each transaction has come in the lock order. A whole-command retry (D-41) runs on another unit of work and starts afresh.</summary>
    private readonly ConditionalWeakTable<IUnitOfWork, LockPlace> _places = [];

    private readonly DocumentTypeCatalogue _catalogue;
    private readonly IDocumentStateMachine _stateMachine;
    private readonly IOrganisationReader _organisation;
    private readonly ISettingsReader _settings;
    private readonly INumberSeriesService _numbers;

    public ModuleDocuments(DocumentTypeCatalogue catalogue, IDocumentStateMachine stateMachine, IOrganisationReader organisation, ISettingsReader settings, INumberSeriesService numbers)
    {
        _catalogue = catalogue;
        _stateMachine = stateMachine;
        _organisation = organisation;
        _settings = settings;
        _numbers = numbers;
    }

    // RR-62: each call hands the connection back as themis_app on successful return.
    public Task<Result<ModuleDocument>> CreateAsync(ICommandContext context, string documentType, string verb, ModuleDocumentHeader header, IReadOnlyList<ModuleDocumentLineInput> lines, IReadOnlyDictionary<string, FieldChange>? extensionChanges, CancellationToken cancellationToken) =>
        CreateCoreAsync(context, documentType, verb, header, lines, extensionChanges, cancellationToken).ThenResetRoleAsync(context.UnitOfWork, cancellationToken);

    public Task<Result<ModuleDocument>> ReplaceDraftAsync(ICommandContext context, string documentType, Guid id, long expectedVersion, ModuleDocumentHeader header, IReadOnlyList<ModuleDocumentLineInput> lines, IReadOnlyDictionary<string, FieldChange>? extensionChanges, CancellationToken cancellationToken) =>
        ReplaceDraftCoreAsync(context, documentType, id, expectedVersion, header, lines, extensionChanges, cancellationToken).ThenResetRoleAsync(context.UnitOfWork, cancellationToken);

    public Task<Result<ModuleDocument>> TransitionAsync(ICommandContext context, string documentType, Guid id, string verb, long expectedVersion, IReadOnlyDictionary<string, FieldChange>? extensionChanges, CancellationToken cancellationToken) =>
        TransitionCoreAsync(context, documentType, id, verb, expectedVersion, extensionChanges, cancellationToken).ThenResetRoleAsync(context.UnitOfWork, cancellationToken);

    public Task<Result<ModuleDocument>> LockSourceAsync(ICommandContext context, string documentType, Guid id, IReadOnlyCollection<Guid> lineIds, CancellationToken cancellationToken) =>
        LockSourceCoreAsync(context, documentType, id, lineIds, cancellationToken).ThenResetRoleAsync(context.UnitOfWork, cancellationToken);

    public Task<Result<ModuleDocument>> SystemTransitionAsync(ICommandContext context, Guid id, string verb, IReadOnlyDictionary<string, FieldChange>? extensionChanges, CancellationToken cancellationToken) =>
        SystemTransitionCoreAsync(context, id, verb, extensionChanges, cancellationToken).ThenResetRoleAsync(context.UnitOfWork, cancellationToken);

    public Task<ModuleDocument?> FindAsync(IUnitOfWork unitOfWork, string documentType, Guid id, CancellationToken cancellationToken) =>
        FindCoreAsync(unitOfWork, documentType, id, cancellationToken).ThenResetRoleAsync(unitOfWork, cancellationToken);

    private async Task<Result<ModuleDocument>> CreateCoreAsync(ICommandContext context, string documentType, string verb, ModuleDocumentHeader header, IReadOnlyList<ModuleDocumentLineInput> lines, IReadOnlyDictionary<string, FieldChange>? extensionChanges, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(header);
        ArgumentNullException.ThrowIfNull(lines);
        DocumentTypeDefinition type = ModuleType(documentType);
        IUnitOfWork unitOfWork = context.UnitOfWork;
        bool numbered = type.NumberAssigned == NumberAssignment.OnCreate;
        _places.GetOrCreateValue(unitOfWork).Create(numbered);

        Result<DocumentTransition> transition = await _stateMachine.ResolveAsync(unitOfWork, type.Code, null, verb, cancellationToken);
        if (transition.IsFailure)
        {
            return Result<ModuleDocument>.Failure(transition.Errors);
        }

        if (ShapeErrors(header, lines) is { Count: > 0 } errors)
        {
            return Result<ModuleDocument>.Failure(errors);
        }

        CompanyInfo? company = await _organisation.GetCompanyAsync(unitOfWork, header.CompanyId, cancellationToken);
        if (company is null)
        {
            return Error.Validation("company_unknown", $"Company {header.CompanyId} does not exist.");
        }

        // R-DOC-01 (P7-7): an Inactive company takes no new documents; a plain check, as for a kernel draft.
        if (company.Status != CompanyStatus.Active)
        {
            return Error.Rule(PostingGuardCodes.RuleId, PostingGuardCodes.CompanyNotActive, $"Company {company.Code} is {company.Status}; an Inactive company takes no new documents.");
        }

        Guid id = EntityId.New();
        Result<ResolvedDraft> draft = await ResolveDraftAsync(unitOfWork, id, header, lines, cancellationToken);
        if (draft.IsFailure)
        {
            return Result<ModuleDocument>.Failure(draft.Errors);
        }

        DocumentRow document = new(id, header.CompanyId, type.Code, transition.Value.To, DocumentNumber: null, id.ToString(), header.DocumentDate.Value, header.PostingDate?.Value,
            company.BaseCurrency.Value, draft.Value.WarehouseId, DocumentDrafts.Trimmed(header.ExternalReference), PostedAt: null, PostedBy: null, Version: 1, ReasonCode: null, ExtensionVersion: 0);
        await DocumentStore.InsertDocumentAsync(unitOfWork, document, context.Now, context.Principal.UserId, cancellationToken);
        (IReadOnlyList<DocumentLineRow> stored, IReadOnlyList<DocumentLineEvent> lineEvents) = await DocumentDrafts.MergeLinesAsync(context, id, header.CompanyId, draft.Value.Lines, cancellationToken);

        if (numbered)
        {
            // R-LED-08: the last lock. After the insert, whose foreign key takes the company row FOR KEY SHARE: NUMBER_SERIES.UPDATE holds
            // that row FOR UPDATE while it waits for the series, so the other way round the two could deadlock.
            Result<IReadOnlyList<NumberTaken>> taken = await _numbers.TakeAsync(unitOfWork, header.CompanyId, [new NumberRequest(type.Code)], context.Now, context.Principal.UserId, cancellationToken);
            if (taken.IsFailure)
            {
                return Result<ModuleDocument>.Failure(taken.Errors);
            }

            document = document with { DocumentNumber = taken.Value[0].Number };
            await DocumentStore.SetNumberAsync(unitOfWork, id, document.DocumentNumber, cancellationToken);
        }

        Record(context, transition.Value.EventName, null, document, extensionChanges, lineEvents);
        return View(document, stored);
    }

    private async Task<Result<ModuleDocument>> ReplaceDraftCoreAsync(ICommandContext context, string documentType, Guid id, long expectedVersion, ModuleDocumentHeader header, IReadOnlyList<ModuleDocumentLineInput> lines, IReadOnlyDictionary<string, FieldChange>? extensionChanges, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(header);
        ArgumentNullException.ThrowIfNull(lines);
        DocumentTypeDefinition type = ModuleType(documentType);
        IUnitOfWork unitOfWork = context.UnitOfWork;
        _places.GetOrCreateValue(unitOfWork).LockOwn(id);

        if (await FindRowAsync(unitOfWork, type.Code, id, cancellationToken) is not { } before)
        {
            return NotFoundError(type.Code, id);
        }

        // R-DOC-02 before the engine, as for a kernel draft.
        if (before.Status != DocumentStatus.Draft)
        {
            return Error.Rule("R-DOC-02", InventoryAdjustmentDrafts.NotDraft, $"{type.Code} {id} is {before.Status}; only a Draft is editable.");
        }

        Result<DocumentTransition> transition = await _stateMachine.ResolveAsync(unitOfWork, type.Code, before.Status, DocumentTypes.UpdateVerb, cancellationToken);
        if (transition.IsFailure)
        {
            return Result<ModuleDocument>.Failure(transition.Errors);
        }

        if (before.Version != expectedVersion)
        {
            return Stale(before, expectedVersion);
        }

        if (header.CompanyId != before.CompanyId)
        {
            throw new InvalidOperationException($"{type.Code} {id} belongs to company {before.CompanyId}; a draft keeps its company.");
        }

        if (ShapeErrors(header, lines) is { Count: > 0 } errors)
        {
            return Result<ModuleDocument>.Failure(errors);
        }

        Result<ResolvedDraft> draft = await ResolveDraftAsync(unitOfWork, id, header, lines, cancellationToken);
        if (draft.IsFailure)
        {
            return Result<ModuleDocument>.Failure(draft.Errors);
        }

        DocumentRow after = before with
        {
            Status = transition.Value.To,
            DocumentDate = header.DocumentDate.Value,
            PostingDate = header.PostingDate?.Value,
            WarehouseId = draft.Value.WarehouseId,
            ExternalReference = DocumentDrafts.Trimmed(header.ExternalReference),
            Version = before.Version + 1,
        };
        if (await DocumentStore.UpdateDocumentAsync(unitOfWork, after, expectedVersion, context.Now, context.Principal.UserId, cancellationToken) != 1)
        {
            return Stale(before, expectedVersion);
        }

        (IReadOnlyList<DocumentLineRow> stored, IReadOnlyList<DocumentLineEvent> lineEvents) = await DocumentDrafts.MergeLinesAsync(context, id, before.CompanyId, draft.Value.Lines, cancellationToken);
        Record(context, transition.Value.EventName, before, after, extensionChanges, lineEvents);
        return View(after, stored);
    }

    private async Task<Result<ModuleDocument>> TransitionCoreAsync(ICommandContext context, string documentType, Guid id, string verb, long expectedVersion, IReadOnlyDictionary<string, FieldChange>? extensionChanges, CancellationToken cancellationToken)
    {
        if (DocumentTypes.IsSystemVerb(verb))
        {
            throw new InvalidOperationException($"{verb} is a system verb; a command moves its own document by a verb of its own.");
        }

        DocumentTypeDefinition type = ModuleType(documentType);
        IUnitOfWork unitOfWork = context.UnitOfWork;
        _places.GetOrCreateValue(unitOfWork).LockOwn(id);
        return await FindRowAsync(unitOfWork, type.Code, id, cancellationToken) is { } before
            ? await MoveAsync(context, before, verb, expectedVersion, extensionChanges, cancellationToken)
            : NotFoundError(type.Code, id);
    }

    private async Task<Result<ModuleDocument>> LockSourceCoreAsync(ICommandContext context, string documentType, Guid id, IReadOnlyCollection<Guid> lineIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lineIds);
        DocumentTypeDefinition type = ModuleType(documentType);
        IUnitOfWork unitOfWork = context.UnitOfWork;
        LockPlace place = _places.GetOrCreateValue(unitOfWork);
        place.LockSource(id);

        // R-LED-08, class 1a: the document row, then the claimed lines in one statement in id order. What is decided is read after both.
        await DocumentStore.LockDocumentAsync(unitOfWork, id, cancellationToken);
        await DocumentStore.LockLinesAsync(unitOfWork, id, lineIds, cancellationToken);
        if (await FindRowAsync(unitOfWork, type.Code, id, cancellationToken) is not { } source)
        {
            return Error.Validation(SourceUnknown, $"{type.Code} {id} does not exist.");
        }

        ModuleDocument view = View(source, await DocumentStore.LinesAsync(unitOfWork, id, cancellationToken));
        Guid[] missing = [.. lineIds.Except(view.Lines.Where(line => line.LineStatus == LineStatus.Open).Select(line => line.Id))];
        if (missing.Length > 0)
        {
            return Error.Validation(SourceLineUnknown, $"{type.Code} {id} has no Open line {string.Join(", ", missing)}.");
        }

        place.AcceptSource();
        return view;
    }

    private async Task<Result<ModuleDocument>> SystemTransitionCoreAsync(ICommandContext context, Guid id, string verb, IReadOnlyDictionary<string, FieldChange>? extensionChanges, CancellationToken cancellationToken)
    {
        if (!DocumentTypes.IsSystemVerb(verb))
        {
            throw new InvalidOperationException($"{verb} is not a system verb ({DocumentTypes.SystemVerbPrefix}...).");
        }

        IUnitOfWork unitOfWork = context.UnitOfWork;
        _places.GetOrCreateValue(unitOfWork).RequireSource(id);
        return await DocumentStore.FindAsync(unitOfWork, id, null, cancellationToken) is { } before
            ? await MoveAsync(context, before, verb, before.Version, extensionChanges, cancellationToken)
            : throw new InvalidOperationException($"Document {id} was not found by the transaction that locked it.");
    }

    private async Task<ModuleDocument?> FindCoreAsync(IUnitOfWork unitOfWork, string documentType, Guid id, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(unitOfWork);
        return await FindRowAsync(unitOfWork, ModuleType(documentType).Code, id, cancellationToken) is { } row
            ? View(row, await DocumentStore.LinesAsync(unitOfWork, id, cancellationToken))
            : null;
    }

    /// <summary>A transition of an existing document under its versioned update (R-DOC-01, R-API-02), with its audit and outbox event.</summary>
    private async Task<Result<ModuleDocument>> MoveAsync(ICommandContext context, DocumentRow before, string verb, long expectedVersion, IReadOnlyDictionary<string, FieldChange>? extensionChanges, CancellationToken cancellationToken)
    {
        IUnitOfWork unitOfWork = context.UnitOfWork;
        Result<DocumentTransition> transition = await _stateMachine.ResolveAsync(unitOfWork, before.DocumentType, before.Status, verb, cancellationToken);
        if (transition.IsFailure)
        {
            return Result<ModuleDocument>.Failure(transition.Errors);
        }

        // R-LED-05, D-74: Posted without ledger entries, or Reversed without the reversal's fields, would be a document the ledgers do not know.
        if (transition.Value.To == DocumentStatus.Posted || transition.Value.To == DocumentStatus.Reversed)
        {
            throw new InvalidOperationException($"{before.DocumentType} {verb} moves a document to {transition.Value.To}; only a posting does that.");
        }

        if (before.Version != expectedVersion)
        {
            return Stale(before, expectedVersion);
        }

        DocumentRow after = before with { Status = transition.Value.To, Version = before.Version + 1 };
        if (await DocumentStore.UpdateDocumentAsync(unitOfWork, after, expectedVersion, context.Now, context.Principal.UserId, cancellationToken) != 1)
        {
            return Stale(before, expectedVersion);
        }

        Record(context, transition.Value.EventName, before, after, extensionChanges, []);
        return View(after, await DocumentStore.LinesAsync(unitOfWork, before.Id, cancellationToken));
    }

    /// <summary>The definition of a type a module declares; the kernel's own types have their own commands.</summary>
    private DocumentTypeDefinition ModuleType(string documentType) =>
        _catalogue.Find(documentType) is { IsNumberingOnly: false } type && DocumentTypes.Find(documentType) is null
            ? type
            : throw new InvalidOperationException($"{documentType} is not a document type a module of this host declares.");

    private static async Task<DocumentRow?> FindRowAsync(IUnitOfWork unitOfWork, string documentType, Guid id, CancellationToken cancellationToken) =>
        await DocumentStore.FindAsync(unitOfWork, id, null, cancellationToken) is { } row && row.DocumentType == documentType ? row : null;

    /// <summary>The shape checks of a kernel draft, which run in a validator there: a value no column holds is a 400, not a database error.</summary>
    private static List<Error> ShapeErrors(ModuleDocumentHeader header, IReadOnlyList<ModuleDocumentLineInput> lines) =>
    [
        .. InventoryAdjustmentValidation.Header(header.DocumentDate, header.PostingDate, header.ExternalReference),
        .. InventoryAdjustmentValidation.Lines([.. lines.Select(line => new InventoryAdjustmentLineInput(line.LineNumber, line.ItemId, line.Quantity, line.WarehouseId, line.StockStatus, EnteredUnitCost: null, line.LotId))]),
    ];

    private async Task<Result<ResolvedDraft>> ResolveDraftAsync(IUnitOfWork unitOfWork, Guid id, ModuleDocumentHeader header, IReadOnlyList<ModuleDocumentLineInput> lines, CancellationToken cancellationToken)
    {
        if (await DocumentDrafts.LineLimitErrorAsync(_settings, unitOfWork, header.CompanyId, lines.Count, cancellationToken) is { } overLimit)
        {
            return overLimit;
        }

        Result<Guid?> warehouse = await DocumentDrafts.ResolveHeaderWarehouseAsync(unitOfWork, header.CompanyId, header.WarehouseId, cancellationToken);
        if (warehouse.IsFailure)
        {
            return Result<ResolvedDraft>.Failure(warehouse.Errors);
        }

        IReadOnlyList<DraftLine> inputs = [.. lines.Select(line => new DraftLine(line.LineNumber, line.ItemId, line.Quantity, line.WarehouseId, line.StockStatus, ToStockStatus: null, EnteredUnitCost: null, line.LotId))];
        Result<IReadOnlyList<DocumentLineRow>> resolved = await DocumentDrafts.ResolveLinesAsync(unitOfWork, id, header.CompanyId, warehouse.Value, inputs, cancellationToken);
        return resolved.IsFailure ? Result<ResolvedDraft>.Failure(resolved.Errors) : new ResolvedDraft(warehouse.Value, resolved.Value);
    }

    /// <summary>R-AUD-01, D-44: the header's audit event and the document's one outbox event; the lines' audit events are written with the lines.</summary>
    private static void Record(ICommandContext context, string eventName, DocumentRow? before, DocumentRow after, IReadOnlyDictionary<string, FieldChange>? extensionChanges, IReadOnlyList<DocumentLineEvent> lineEvents)
    {
        IReadOnlyDictionary<string, FieldChange> changes = DocumentAudit.DocumentChanges(before, after);
        context.Audit.Record(DocumentAudit.DocumentEntity, after.Id, changes);
        context.Outbox.Publish(eventName, EventNames.DefaultSchemaVersion, after.DocumentType, after.Id, after.CompanyId,
            new DocumentEvent(after.Id, after.DocumentType, after.Status, after.Version, extensionChanges is null ? changes : DocumentDrafts.Merge(changes, extensionChanges), lineEvents));
    }

    private static Error NotFoundError(string documentType, Guid id) => Error.NotFound(NotFound, $"{documentType} {id} does not exist.");

    private static Error Stale(DocumentRow document, long expectedVersion) =>
        Error.PreconditionFailed(InventoryAdjustmentDrafts.VersionStale, $"{document.DocumentType} {document.Id} is not at version {expectedVersion}.");

    private static ModuleDocument View(DocumentRow document, IEnumerable<DocumentLineRow> lines) => new(
        document.Id, document.CompanyId, document.DocumentType, document.Status, document.DocumentNumber, new BusinessDate(document.DocumentDate),
        document.PostingDate is { } postingDate ? new BusinessDate(postingDate) : null, CurrencyCode.From(document.Currency), document.WarehouseId, document.ExternalReference, document.Version,
        [.. lines.Where(line => line.LineStatus != LineStatus.Cancelled).OrderBy(line => line.LineNumber).Select(line => new ModuleDocumentLine(
            line.Id, line.LineNumber, line.LineStatus, line.ItemId, line.Description, line.Quantity, UnitCode.From(line.UnitCode), line.QuantityBase, line.WarehouseId, line.StockStatus, line.LotId, line.Version))]);

    private sealed record ResolvedDraft(Guid? WarehouseId, IReadOnlyList<DocumentLineRow> Lines);

    /// <summary>
    /// R-LED-08: own existing document, then the source, then a created document, a number last. A step back, a second document in one of the
    /// first two places, or anything created after a number is a defect of the handler, found before a statement is sent.
    /// </summary>
    private sealed class LockPlace
    {
        private Guid? _own;
        private Guid? _source;
        private bool _sourceAccepted;
        private bool _created;
        private bool _numberTaken;

        public void LockOwn(Guid id)
        {
            if (_source is not null || _created || (_own is { } own && own != id))
            {
                throw OutOfOrder($"its own document {id}");
            }

            _own = id;
        }

        public void LockSource(Guid id)
        {
            if (_source is not null || _created || _own == id)
            {
                throw OutOfOrder($"the source document {id}");
            }

            _source = id;
        }

        /// <summary>The locked source is of the type asked for and has the claimed lines; a refused one keeps its place in the order and takes no system transition.</summary>
        public void AcceptSource() => _sourceAccepted = true;

        public void Create(bool numbered)
        {
            if (_numberTaken)
            {
                throw OutOfOrder("a document created after a number was taken");
            }

            _created = true;
            _numberTaken = numbered;
        }

        public void RequireSource(Guid id)
        {
            if (_source != id || !_sourceAccepted)
            {
                throw new InvalidOperationException($"Document {id} is not the source this transaction locked and accepted; only that one takes a system transition.");
            }
        }

        private static InvalidOperationException OutOfOrder(string what) =>
            new($"R-LED-08: a command locks its own existing document, then one source document, and then creates a document, a number last; it asked for {what} out of that order.");
    }
}
