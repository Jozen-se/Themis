using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Messaging;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Contracts.Settings;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Documents;

/// <summary>What the inventory adjustment commands share besides <see cref="DocumentDrafts"/>: the stable rejection codes and the view the commands and the read return.</summary>
internal static class InventoryAdjustmentDrafts
{
    public const string NotFound = "inventory_adjustment_not_found";
    public const string NotDraft = "document_not_draft";
    public const string VersionStale = "version_stale";

    public static Error NotFoundError(Guid id) => Error.NotFound(NotFound, $"Inventory adjustment {id} does not exist.");

    /// <summary>R-API-02: the version in If-Match must be the row's; the pipeline never stores this rejection.</summary>
    public static Error? VersionCheck(DocumentRow document, long expectedVersion) =>
        document.Version == expectedVersion ? null : Error.PreconditionFailed(VersionStale, $"Inventory adjustment {document.Id} is at version {document.Version}, not {expectedVersion}.");

    /// <summary>The request's lines in the shape the shared draft helpers take.</summary>
    public static IReadOnlyList<DraftLine> Lines(IReadOnlyList<InventoryAdjustmentLineInput>? inputs) =>
        [.. (inputs ?? []).Select(input => new DraftLine(input.LineNumber!.Value, input.ItemId, input.Quantity!.Value, input.WarehouseId, input.StockStatus!.Value, ToStockStatus: null, input.EnteredUnitCost, input.LotId))];

    public static InventoryAdjustmentView View(DocumentRow document, IEnumerable<DocumentLineRow> lines) => new(
        document.Id,
        document.CompanyId,
        document.DocumentType,
        document.Status.ToDocumentStatus(),
        document.DocumentNumber,
        document.DraftReference,
        new BusinessDate(document.DocumentDate),
        document.PostingDate is { } postingDate ? new BusinessDate(postingDate) : null,
        CurrencyCode.From(document.Currency),
        document.WarehouseId,
        document.ExternalReference,
        document.ReasonCode,
        document.PostedAt,
        document.PostedBy,
        document.Reason,
        document.ReversedAt,
        document.ReversedBy,
        document.ReversalPostingDate is { } reversalDate ? new BusinessDate(reversalDate) : null,
        document.Version,
        // Specification, shared rules: a Cancelled line stays stored and is left out of the draft the API shows.
        [.. lines.Where(line => line.LineStatus != LineStatus.Cancelled).OrderBy(line => line.LineNumber).Select(LineView)]);

    public static InventoryAdjustmentLineView LineView(DocumentLineRow line) => new(
        line.Id, line.LineNumber, line.LineStatus, line.ItemId, line.Description, line.Quantity, UnitCode.From(line.UnitCode), line.QuantityBase, line.WarehouseId, line.StockStatus, line.EnteredUnitCost, line.UnitCost, line.CostAmount, line.Version, line.LotId);
}

/// <summary>
/// INVENTORY_ADJUSTMENT.CREATE (step 7 brief): a Draft with its extension row and lines, the currency the company's
/// base currency, the draft reference the document id (R-DOC-04); allowed because the registry lists CREATE into
/// Draft (R-DOC-01). One audit event per row written (R-AUD-01) and one outbox event for the document, named by the
/// registry (D-44), with the document's company in the envelope (D-50).
/// </summary>
internal sealed class CreateInventoryAdjustmentHandler : ICommandHandler<CreateInventoryAdjustment, InventoryAdjustmentView>
{
    private readonly IDocumentStateMachine _stateMachine;
    private readonly IOrganisationReader _organisation;
    private readonly ISettingsReader _settings;

    public CreateInventoryAdjustmentHandler(IDocumentStateMachine stateMachine, IOrganisationReader organisation, ISettingsReader settings)
    {
        _stateMachine = stateMachine;
        _organisation = organisation;
        _settings = settings;
    }

    public async Task<Result<InventoryAdjustmentView>> HandleAsync(CreateInventoryAdjustment command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;

        // R-DOC-01: CREATE is a transition like any other; the engine reads it from the registry.
        Result<DocumentTransition> transition = await _stateMachine.ResolveAsync(unitOfWork, DocumentTypes.InventoryAdjustment, DocumentStatus.Draft, DocumentTypes.CreateVerb, cancellationToken);
        if (transition.IsFailure)
        {
            return Result<InventoryAdjustmentView>.Failure(transition.Errors);
        }

        CompanyInfo? company = await _organisation.GetCompanyAsync(unitOfWork, command.CompanyId, cancellationToken);
        if (company is null)
        {
            return Error.Validation("company_unknown", $"Company {command.CompanyId} does not exist.");
        }

        // R-DOC-01 (milestone 2 step 7, P7-7): an Inactive company takes no new documents; a plain check, POST decides under its lock.
        if (company.Status != CompanyStatus.Active)
        {
            return Error.Rule(PostingGuardCodes.RuleId, PostingGuardCodes.CompanyNotActive, $"Company {company.Code} is {company.Status}; an Inactive company takes no new documents.");
        }

        if (await DocumentDrafts.LineLimitErrorAsync(_settings, unitOfWork, command.CompanyId, command.Lines?.Count ?? 0, cancellationToken) is { } overLimit)
        {
            return overLimit;
        }

        Result<Guid?> warehouse = await DocumentDrafts.ResolveHeaderWarehouseAsync(unitOfWork, command.CompanyId, command.WarehouseId, acceptsBlocked: false, cancellationToken);
        if (warehouse.IsFailure)
        {
            return Result<InventoryAdjustmentView>.Failure(warehouse.Errors);
        }

        Guid id = EntityId.New();
        Result<IReadOnlyList<DocumentLineRow>> lines = await DocumentDrafts.ResolveLinesAsync(unitOfWork, id, command.CompanyId, warehouse.Value, InventoryAdjustmentDrafts.Lines(command.Lines), packPurpose: null, acceptsBlocked: false, cancellationToken);
        if (lines.IsFailure)
        {
            return Result<InventoryAdjustmentView>.Failure(lines.Errors);
        }

        // The currency is the company's base currency, set by the system; the draft reference is the id as text (Specification, Document).
        DocumentRow document = new(id, command.CompanyId, DocumentTypes.InventoryAdjustment, transition.Value.To, DocumentNumber: null, id.ToString(), command.DocumentDate!.Value.Value, command.PostingDate?.Value,
            company.BaseCurrency.Value, warehouse.Value, DocumentDrafts.Trimmed(command.ExternalReference), PostedAt: null, PostedBy: null, Version: 1, command.ReasonCode, ExtensionVersion: 1);

        await DocumentStore.InsertDocumentAsync(unitOfWork, document, context.Now, context.Principal.UserId, cancellationToken);
        await DocumentStore.InsertInventoryAdjustmentAsync(unitOfWork, document, context.Now, context.Principal.UserId, cancellationToken);
        List<DocumentLineEvent> lineEvents = [];
        foreach (DocumentLineRow line in lines.Value)
        {
            await DocumentStore.InsertLineAsync(unitOfWork, command.CompanyId, line, context.Now, context.Principal.UserId, cancellationToken);
            IReadOnlyDictionary<string, FieldChange> changes = DocumentAudit.LineChanges(null, line);
            context.Audit.Record(DocumentAudit.LineEntity, line.Id, changes);
            lineEvents.Add(new DocumentLineEvent(line.Id, line.LineNumber, LineChange.Inserted, changes));
        }

        // R-AUD-01 and D-44: one audit event per row written, one outbox event for the document, named by the registry.
        IReadOnlyDictionary<string, FieldChange> headerChanges = DocumentAudit.DocumentChanges(null, document);
        context.Audit.Record(DocumentAudit.DocumentEntity, id, headerChanges);
        context.Audit.Record(DocumentAudit.InventoryAdjustmentEntity, id, DocumentAudit.InventoryAdjustmentChanges(null, document));
        context.Outbox.Publish(transition.Value.EventName, EventNames.DefaultSchemaVersion, DocumentTypes.InventoryAdjustment, id, command.CompanyId,
            new DocumentEvent(id, DocumentTypes.InventoryAdjustment, document.Status, document.Version, DocumentDrafts.Merge(headerChanges, DocumentAudit.InventoryAdjustmentChanges(null, document)), lineEvents));
        return InventoryAdjustmentDrafts.View(document, lines.Value);
    }
}

/// <summary>
/// INVENTORY_ADJUSTMENT.UPDATE (step 7 brief): the whole draft on the current version. Only a Draft is editable
/// (R-DOC-02, checked before the engine), the registry must list UPDATE from Draft (R-DOC-01), and the version in
/// If-Match must be the row's (R-API-02). Lines are matched by line number: a new number inserts, an existing one
/// updates when its content differs, a line left out becomes Cancelled, a cancelled number given again reopens
/// the line with the new values; nothing is deleted. One audit event per changed row (document, each line
/// inserted, changed, cancelled or reopened, the extension when the reason code changes), one outbox event.
/// </summary>
internal sealed class UpdateInventoryAdjustmentHandler : ICommandHandler<UpdateInventoryAdjustment, InventoryAdjustmentView>
{
    private readonly IDocumentStateMachine _stateMachine;
    private readonly ISettingsReader _settings;

    public UpdateInventoryAdjustmentHandler(IDocumentStateMachine stateMachine, ISettingsReader settings)
    {
        _stateMachine = stateMachine;
        _settings = settings;
    }

    public async Task<Result<InventoryAdjustmentView>> HandleAsync(UpdateInventoryAdjustment command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;

        DocumentRow? before = await DocumentStore.FindAsync(unitOfWork, command.Id, null, cancellationToken);
        if (before is null || before.DocumentType != DocumentTypes.InventoryAdjustment)
        {
            return InventoryAdjustmentDrafts.NotFoundError(command.Id);
        }

        // R-DOC-02: only Draft documents are editable; checked first, so a Discarded draft is refused with this rule, not R-DOC-01.
        if (before.Status != DocumentStatus.Draft)
        {
            return Error.Rule("R-DOC-02", InventoryAdjustmentDrafts.NotDraft, $"Inventory adjustment {command.Id} is {before.Status}; only a Draft is editable.");
        }

        Result<DocumentTransition> transition = await _stateMachine.ResolveAsync(unitOfWork, before.DocumentType, before.Status, DocumentTypes.UpdateVerb, cancellationToken);
        if (transition.IsFailure)
        {
            return Result<InventoryAdjustmentView>.Failure(transition.Errors);
        }

        if (InventoryAdjustmentDrafts.VersionCheck(before, command.ExpectedVersion) is { } stale)
        {
            return stale;
        }

        if (await DocumentDrafts.LineLimitErrorAsync(_settings, unitOfWork, before.CompanyId, command.Lines?.Count ?? 0, cancellationToken) is { } overLimit)
        {
            return overLimit;
        }

        Result<Guid?> warehouse = await DocumentDrafts.ResolveHeaderWarehouseAsync(unitOfWork, before.CompanyId, command.WarehouseId, acceptsBlocked: false, cancellationToken);
        if (warehouse.IsFailure)
        {
            return Result<InventoryAdjustmentView>.Failure(warehouse.Errors);
        }

        Result<IReadOnlyList<DocumentLineRow>> wanted = await DocumentDrafts.ResolveLinesAsync(unitOfWork, before.Id, before.CompanyId, warehouse.Value, InventoryAdjustmentDrafts.Lines(command.Lines), packPurpose: null, acceptsBlocked: false, cancellationToken);
        if (wanted.IsFailure)
        {
            return Result<InventoryAdjustmentView>.Failure(wanted.Errors);
        }

        DateTimeOffset now = context.Now;
        UserId by = context.Principal.UserId;

        // The versioned update of the header is the command's own-row lock (R-LED-08, class 1); 0 rows means a concurrent change since the read (R-API-02).
        DocumentRow after = before with
        {
            Status = transition.Value.To,
            DocumentDate = command.DocumentDate!.Value.Value,
            PostingDate = command.PostingDate?.Value,
            WarehouseId = warehouse.Value,
            ExternalReference = DocumentDrafts.Trimmed(command.ExternalReference),
            Version = before.Version + 1,
            ReasonCode = command.ReasonCode,
            ExtensionVersion = before.ReasonCode == command.ReasonCode ? before.ExtensionVersion : before.ExtensionVersion + 1,
        };
        if (await DocumentStore.UpdateDocumentAsync(unitOfWork, after, command.ExpectedVersion, now, by, cancellationToken) != 1)
        {
            return Error.PreconditionFailed(InventoryAdjustmentDrafts.VersionStale, $"Inventory adjustment {command.Id} changed since version {command.ExpectedVersion} was read.");
        }

        IReadOnlyDictionary<string, FieldChange> headerChanges = DocumentAudit.DocumentChanges(before, after);
        context.Audit.Record(DocumentAudit.DocumentEntity, after.Id, headerChanges);
        IReadOnlyDictionary<string, FieldChange> extensionChanges = DocumentAudit.InventoryAdjustmentChanges(before, after);
        if (extensionChanges.Count > 0)
        {
            await DocumentStore.UpdateInventoryAdjustmentAsync(unitOfWork, after, now, by, cancellationToken);
            context.Audit.Record(DocumentAudit.InventoryAdjustmentEntity, after.Id, extensionChanges);
        }

        (IReadOnlyList<DocumentLineRow> stored, IReadOnlyList<DocumentLineEvent> lineEvents) = await DocumentDrafts.MergeLinesAsync(context, before.Id, before.CompanyId, wanted.Value, cancellationToken);
        context.Outbox.Publish(transition.Value.EventName, EventNames.DefaultSchemaVersion, DocumentTypes.InventoryAdjustment, after.Id, after.CompanyId,
            new DocumentEvent(after.Id, after.DocumentType, after.Status, after.Version, DocumentDrafts.Merge(headerChanges, extensionChanges), lineEvents));
        return InventoryAdjustmentDrafts.View(after, stored);
    }
}

/// <summary>
/// INVENTORY_ADJUSTMENT.DISCARD (step 7 brief): Draft to Discarded on the current version, allowed only where the
/// registry lists it (R-DOC-01, so a second DISCARD is refused with that rule); the row and its lines stay
/// (R-DOC-06). One audit event for the document, one outbox event named by the registry.
/// </summary>
internal sealed class DiscardInventoryAdjustmentHandler : ICommandHandler<DiscardInventoryAdjustment, InventoryAdjustmentView>
{
    private readonly IDocumentStateMachine _stateMachine;

    public DiscardInventoryAdjustmentHandler(IDocumentStateMachine stateMachine)
    {
        _stateMachine = stateMachine;
    }

    public async Task<Result<InventoryAdjustmentView>> HandleAsync(DiscardInventoryAdjustment command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;

        DocumentRow? before = await DocumentStore.FindAsync(unitOfWork, command.Id, null, cancellationToken);
        if (before is null || before.DocumentType != DocumentTypes.InventoryAdjustment)
        {
            return InventoryAdjustmentDrafts.NotFoundError(command.Id);
        }

        Result<DocumentTransition> transition = await _stateMachine.ResolveAsync(unitOfWork, before.DocumentType, before.Status, DocumentTypes.DiscardVerb, cancellationToken);
        if (transition.IsFailure)
        {
            return Result<InventoryAdjustmentView>.Failure(transition.Errors);
        }

        if (InventoryAdjustmentDrafts.VersionCheck(before, command.ExpectedVersion) is { } stale)
        {
            return stale;
        }

        DocumentRow after = before with { Status = transition.Value.To, Version = before.Version + 1 };
        if (await DocumentStore.UpdateDocumentAsync(unitOfWork, after, command.ExpectedVersion, context.Now, context.Principal.UserId, cancellationToken) != 1)
        {
            return Error.PreconditionFailed(InventoryAdjustmentDrafts.VersionStale, $"Inventory adjustment {command.Id} changed since version {command.ExpectedVersion} was read.");
        }

        IReadOnlyDictionary<string, FieldChange> changes = DocumentAudit.DocumentChanges(before, after);
        context.Audit.Record(DocumentAudit.DocumentEntity, after.Id, changes);
        context.Outbox.Publish(transition.Value.EventName, EventNames.DefaultSchemaVersion, DocumentTypes.InventoryAdjustment, after.Id, after.CompanyId,
            new DocumentEvent(after.Id, after.DocumentType, after.Status, after.Version, changes, []));
        IReadOnlyList<DocumentLineRow> lines = await DocumentStore.LinesAsync(unitOfWork, after.Id, cancellationToken);
        return InventoryAdjustmentDrafts.View(after, lines);
    }
}

/// <summary>
/// The scope of a command on an existing inventory adjustment: the document's company (Build Brief, Authorisation:
/// scope-checked after the record is loaded, inside the transaction). A missing document is 404.
/// </summary>
internal sealed class InventoryAdjustmentScopeResolver : IScopeResolver<UpdateInventoryAdjustment>, IScopeResolver<DiscardInventoryAdjustment>, IScopeResolver<PostInventoryAdjustment>, IScopeResolver<ReverseInventoryAdjustment>
{
    public Task<Result<RequestScope>> ResolveAsync(ReverseInventoryAdjustment request, IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ResolveAsync(request.Id, unitOfWork, cancellationToken);
    }

    public Task<Result<RequestScope>> ResolveAsync(PostInventoryAdjustment request, IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ResolveAsync(request.Id, unitOfWork, cancellationToken);
    }

    public Task<Result<RequestScope>> ResolveAsync(UpdateInventoryAdjustment request, IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ResolveAsync(request.Id, unitOfWork, cancellationToken);
    }

    public Task<Result<RequestScope>> ResolveAsync(DiscardInventoryAdjustment request, IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ResolveAsync(request.Id, unitOfWork, cancellationToken);
    }

    private static async Task<Result<RequestScope>> ResolveAsync(Guid id, IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        DocumentRow? document = await DocumentStore.FindAsync(unitOfWork, id, null, cancellationToken);
        return document is null || document.DocumentType != DocumentTypes.InventoryAdjustment
            ? InventoryAdjustmentDrafts.NotFoundError(id)
            : RequestScope.ForCompany(document.CompanyId);
    }
}

/// <summary>GET inventory adjustment by id in a company (INVENTORY_ADJUSTMENT.READ, D-47): header, reason code and the non-Cancelled lines; the ETag is the version (R-API-02).</summary>
internal sealed class GetInventoryAdjustmentHandler : IQueryHandler<GetInventoryAdjustment, InventoryAdjustmentView>
{
    public async Task<Result<InventoryAdjustmentView>> HandleAsync(GetInventoryAdjustment query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        DocumentRow? document = await DocumentStore.FindAsync(context.UnitOfWork, query.Id, query.CompanyId, cancellationToken);
        if (document is null || document.DocumentType != DocumentTypes.InventoryAdjustment)
        {
            return Error.NotFound(InventoryAdjustmentDrafts.NotFound, $"Inventory adjustment {query.Id} does not exist in company {query.CompanyId}.");
        }

        IReadOnlyList<DocumentLineRow> lines = await DocumentStore.LinesAsync(context.UnitOfWork, document.Id, cancellationToken);
        return InventoryAdjustmentDrafts.View(document, lines);
    }
}
