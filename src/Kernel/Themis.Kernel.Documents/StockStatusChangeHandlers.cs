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

/// <summary>What the stock status change commands share besides <see cref="DocumentDrafts"/>: the stable rejection codes and the view the commands and the read return.</summary>
internal static class StockStatusChangeDrafts
{
    public const string NotFound = "stock_status_change_not_found";
    public const string NotDraft = "document_not_draft";
    public const string VersionStale = "version_stale";

    public static Error NotFoundError(Guid id) => Error.NotFound(NotFound, $"Stock status change {id} does not exist.");

    /// <summary>R-API-02: the version in If-Match must be the row's; the pipeline never stores this rejection.</summary>
    public static Error? VersionCheck(DocumentRow document, long expectedVersion) =>
        document.Version == expectedVersion ? null : Error.PreconditionFailed(VersionStale, $"Stock status change {document.Id} is at version {document.Version}, not {expectedVersion}.");

    /// <summary>The request's lines in the shape the shared draft helpers take.</summary>
    public static IReadOnlyList<DraftLine> Lines(IReadOnlyList<StockStatusChangeLineInput>? inputs) =>
        [.. (inputs ?? []).Select(input => new DraftLine(input.LineNumber!.Value, input.ItemId, input.Quantity!.Value, input.WarehouseId, input.StockStatus!.Value, input.ToStockStatus, EnteredUnitCost: null, input.LotId))];

    public static StockStatusChangeView View(DocumentRow document, IEnumerable<DocumentLineRow> lines) => new(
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
        document.StatusReasonCode,
        document.PostedAt,
        document.PostedBy,
        document.Reason,
        document.ReversedAt,
        document.ReversedBy,
        document.ReversalPostingDate is { } reversalDate ? new BusinessDate(reversalDate) : null,
        document.Version,
        // Specification, shared rules: a Cancelled line stays stored and is left out of the draft the API shows.
        [.. lines.Where(line => line.LineStatus != LineStatus.Cancelled).OrderBy(line => line.LineNumber).Select(LineView)]);

    public static StockStatusChangeLineView LineView(DocumentLineRow line) => new(
        line.Id, line.LineNumber, line.LineStatus, line.ItemId, line.Description, line.Quantity, UnitCode.From(line.UnitCode), line.QuantityBase, line.WarehouseId, line.StockStatus, ToStatus(line), line.UnitCost, line.CostAmount, line.Version, line.LotId);

    /// <summary>P10-3: a line of this type always names the status the stock enters; the validators refuse one without it.</summary>
    public static StockStatus ToStatus(DocumentLineRow line) =>
        line.ToStockStatus ?? throw new InvalidOperationException($"Line {line.LineNumber} of a stock status change names no to status (P10-3).");
}

/// <summary>
/// STOCK_STATUS_CHANGE.CREATE (milestone 2 step 10, P10-3; D-75): a Draft with its extension row and lines, as
/// INVENTORY_ADJUSTMENT.CREATE. The currency is the company's base currency and the draft reference the document id (R-DOC-04). One
/// audit event per row written (R-AUD-01) and one outbox event named by the registry (D-44, D-50).
/// </summary>
internal sealed class CreateStockStatusChangeHandler : ICommandHandler<CreateStockStatusChange, StockStatusChangeView>
{
    private readonly IDocumentStateMachine _stateMachine;
    private readonly IOrganisationReader _organisation;
    private readonly ISettingsReader _settings;

    public CreateStockStatusChangeHandler(IDocumentStateMachine stateMachine, IOrganisationReader organisation, ISettingsReader settings)
    {
        _stateMachine = stateMachine;
        _organisation = organisation;
        _settings = settings;
    }

    public async Task<Result<StockStatusChangeView>> HandleAsync(CreateStockStatusChange command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;

        // R-DOC-01: CREATE is a transition like any other; the engine reads it from the registry.
        Result<DocumentTransition> transition = await _stateMachine.ResolveAsync(unitOfWork, DocumentTypes.StockStatusChange, DocumentStatus.Draft, DocumentTypes.CreateVerb, cancellationToken);
        if (transition.IsFailure)
        {
            return Result<StockStatusChangeView>.Failure(transition.Errors);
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
            return Result<StockStatusChangeView>.Failure(warehouse.Errors);
        }

        Guid id = EntityId.New();
        Result<IReadOnlyList<DocumentLineRow>> lines = await DocumentDrafts.ResolveLinesAsync(unitOfWork, id, command.CompanyId, warehouse.Value, StockStatusChangeDrafts.Lines(command.Lines), packPurpose: null, acceptsBlocked: false, cancellationToken);
        if (lines.IsFailure)
        {
            return Result<StockStatusChangeView>.Failure(lines.Errors);
        }

        // The currency is the company's base currency, set by the system; the draft reference is the id as text (Specification, Document).
        DocumentRow document = new(id, command.CompanyId, DocumentTypes.StockStatusChange, transition.Value.To, DocumentNumber: null, id.ToString(), command.DocumentDate!.Value.Value, command.PostingDate?.Value,
            company.BaseCurrency.Value, warehouse.Value, DocumentDrafts.Trimmed(command.ExternalReference), PostedAt: null, PostedBy: null, Version: 1, ReasonCode: null, ExtensionVersion: 1, StatusReasonCode: command.ReasonCode);

        await DocumentStore.InsertDocumentAsync(unitOfWork, document, context.Now, context.Principal.UserId, cancellationToken);
        await DocumentStore.InsertStockStatusChangeAsync(unitOfWork, document, context.Now, context.Principal.UserId, cancellationToken);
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
        context.Audit.Record(DocumentAudit.StockStatusChangeEntity, id, DocumentAudit.StockStatusChangeChanges(null, document));
        context.Outbox.Publish(transition.Value.EventName, EventNames.DefaultSchemaVersion, DocumentTypes.StockStatusChange, id, command.CompanyId,
            new DocumentEvent(id, DocumentTypes.StockStatusChange, document.Status, document.Version, DocumentDrafts.Merge(headerChanges, DocumentAudit.StockStatusChangeChanges(null, document)), lineEvents));
        return StockStatusChangeDrafts.View(document, lines.Value);
    }
}

/// <summary>
/// STOCK_STATUS_CHANGE.UPDATE (P10-3): the whole draft on the current version, as INVENTORY_ADJUSTMENT.UPDATE. Only a Draft is
/// editable (R-DOC-02), the registry must list the transition (R-DOC-01) and the version in If-Match must be the row's (R-API-02).
/// Lines are matched by number and nothing is deleted. One audit event per changed row, one outbox event.
/// </summary>
internal sealed class UpdateStockStatusChangeHandler : ICommandHandler<UpdateStockStatusChange, StockStatusChangeView>
{
    private readonly IDocumentStateMachine _stateMachine;
    private readonly ISettingsReader _settings;

    public UpdateStockStatusChangeHandler(IDocumentStateMachine stateMachine, ISettingsReader settings)
    {
        _stateMachine = stateMachine;
        _settings = settings;
    }

    public async Task<Result<StockStatusChangeView>> HandleAsync(UpdateStockStatusChange command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;

        DocumentRow? before = await DocumentStore.FindAsync(unitOfWork, command.Id, null, cancellationToken);
        if (before is null || before.DocumentType != DocumentTypes.StockStatusChange)
        {
            return StockStatusChangeDrafts.NotFoundError(command.Id);
        }

        // R-DOC-02: only Draft documents are editable; checked first, so a Discarded draft is refused with this rule, not R-DOC-01.
        if (before.Status != DocumentStatus.Draft)
        {
            return Error.Rule("R-DOC-02", StockStatusChangeDrafts.NotDraft, $"Stock status change {command.Id} is {before.Status}; only a Draft is editable.");
        }

        Result<DocumentTransition> transition = await _stateMachine.ResolveAsync(unitOfWork, before.DocumentType, before.Status, DocumentTypes.UpdateVerb, cancellationToken);
        if (transition.IsFailure)
        {
            return Result<StockStatusChangeView>.Failure(transition.Errors);
        }

        if (StockStatusChangeDrafts.VersionCheck(before, command.ExpectedVersion) is { } stale)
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
            return Result<StockStatusChangeView>.Failure(warehouse.Errors);
        }

        Result<IReadOnlyList<DocumentLineRow>> wanted = await DocumentDrafts.ResolveLinesAsync(unitOfWork, before.Id, before.CompanyId, warehouse.Value, StockStatusChangeDrafts.Lines(command.Lines), packPurpose: null, acceptsBlocked: false, cancellationToken);
        if (wanted.IsFailure)
        {
            return Result<StockStatusChangeView>.Failure(wanted.Errors);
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
            StatusReasonCode = command.ReasonCode,
            ExtensionVersion = before.StatusReasonCode == command.ReasonCode ? before.ExtensionVersion : before.ExtensionVersion + 1,
        };
        if (await DocumentStore.UpdateDocumentAsync(unitOfWork, after, command.ExpectedVersion, now, by, cancellationToken) != 1)
        {
            return Error.PreconditionFailed(StockStatusChangeDrafts.VersionStale, $"Stock status change {command.Id} changed since version {command.ExpectedVersion} was read.");
        }

        IReadOnlyDictionary<string, FieldChange> headerChanges = DocumentAudit.DocumentChanges(before, after);
        context.Audit.Record(DocumentAudit.DocumentEntity, after.Id, headerChanges);
        IReadOnlyDictionary<string, FieldChange> extensionChanges = DocumentAudit.StockStatusChangeChanges(before, after);
        if (extensionChanges.Count > 0)
        {
            await DocumentStore.UpdateStockStatusChangeAsync(unitOfWork, after, now, by, cancellationToken);
            context.Audit.Record(DocumentAudit.StockStatusChangeEntity, after.Id, extensionChanges);
        }

        (IReadOnlyList<DocumentLineRow> stored, IReadOnlyList<DocumentLineEvent> lineEvents) = await DocumentDrafts.MergeLinesAsync(context, before.Id, before.CompanyId, wanted.Value, cancellationToken);
        context.Outbox.Publish(transition.Value.EventName, EventNames.DefaultSchemaVersion, DocumentTypes.StockStatusChange, after.Id, after.CompanyId,
            new DocumentEvent(after.Id, after.DocumentType, after.Status, after.Version, DocumentDrafts.Merge(headerChanges, extensionChanges), lineEvents));
        return StockStatusChangeDrafts.View(after, stored);
    }
}

/// <summary>
/// STOCK_STATUS_CHANGE.DISCARD (P10-2): Draft to Discarded on the current version, only where the registry lists it (R-DOC-01); the
/// row and its lines stay (R-DOC-06). One audit event for the document, one outbox event.
/// </summary>
internal sealed class DiscardStockStatusChangeHandler : ICommandHandler<DiscardStockStatusChange, StockStatusChangeView>
{
    private readonly IDocumentStateMachine _stateMachine;

    public DiscardStockStatusChangeHandler(IDocumentStateMachine stateMachine)
    {
        _stateMachine = stateMachine;
    }

    public async Task<Result<StockStatusChangeView>> HandleAsync(DiscardStockStatusChange command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;

        DocumentRow? before = await DocumentStore.FindAsync(unitOfWork, command.Id, null, cancellationToken);
        if (before is null || before.DocumentType != DocumentTypes.StockStatusChange)
        {
            return StockStatusChangeDrafts.NotFoundError(command.Id);
        }

        Result<DocumentTransition> transition = await _stateMachine.ResolveAsync(unitOfWork, before.DocumentType, before.Status, DocumentTypes.DiscardVerb, cancellationToken);
        if (transition.IsFailure)
        {
            return Result<StockStatusChangeView>.Failure(transition.Errors);
        }

        if (StockStatusChangeDrafts.VersionCheck(before, command.ExpectedVersion) is { } stale)
        {
            return stale;
        }

        DocumentRow after = before with { Status = transition.Value.To, Version = before.Version + 1 };
        if (await DocumentStore.UpdateDocumentAsync(unitOfWork, after, command.ExpectedVersion, context.Now, context.Principal.UserId, cancellationToken) != 1)
        {
            return Error.PreconditionFailed(StockStatusChangeDrafts.VersionStale, $"Stock status change {command.Id} changed since version {command.ExpectedVersion} was read.");
        }

        IReadOnlyDictionary<string, FieldChange> changes = DocumentAudit.DocumentChanges(before, after);
        context.Audit.Record(DocumentAudit.DocumentEntity, after.Id, changes);
        context.Outbox.Publish(transition.Value.EventName, EventNames.DefaultSchemaVersion, DocumentTypes.StockStatusChange, after.Id, after.CompanyId,
            new DocumentEvent(after.Id, after.DocumentType, after.Status, after.Version, changes, []));
        IReadOnlyList<DocumentLineRow> lines = await DocumentStore.LinesAsync(unitOfWork, after.Id, cancellationToken);
        return StockStatusChangeDrafts.View(after, lines);
    }
}

/// <summary>
/// The scope of a command on an existing stock status change: the document's company (Build Brief, Authorisation:
/// scope-checked after the record is loaded, inside the transaction). A missing document is 404.
/// </summary>
internal sealed class StockStatusChangeScopeResolver : IScopeResolver<UpdateStockStatusChange>, IScopeResolver<DiscardStockStatusChange>, IScopeResolver<PostStockStatusChange>, IScopeResolver<ReverseStockStatusChange>
{
    public Task<Result<RequestScope>> ResolveAsync(ReverseStockStatusChange request, IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ResolveAsync(request.Id, unitOfWork, cancellationToken);
    }

    public Task<Result<RequestScope>> ResolveAsync(PostStockStatusChange request, IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ResolveAsync(request.Id, unitOfWork, cancellationToken);
    }

    public Task<Result<RequestScope>> ResolveAsync(UpdateStockStatusChange request, IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ResolveAsync(request.Id, unitOfWork, cancellationToken);
    }

    public Task<Result<RequestScope>> ResolveAsync(DiscardStockStatusChange request, IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ResolveAsync(request.Id, unitOfWork, cancellationToken);
    }

    private static async Task<Result<RequestScope>> ResolveAsync(Guid id, IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        DocumentRow? document = await DocumentStore.FindAsync(unitOfWork, id, null, cancellationToken);
        return document is null || document.DocumentType != DocumentTypes.StockStatusChange
            ? StockStatusChangeDrafts.NotFoundError(id)
            : RequestScope.ForCompany(document.CompanyId);
    }
}

/// <summary>GET stock status change by id in a company (STOCK_STATUS_CHANGE.READ, D-47): header, reason code and the non-Cancelled lines; the ETag is the version (R-API-02).</summary>
internal sealed class GetStockStatusChangeHandler : IQueryHandler<GetStockStatusChange, StockStatusChangeView>
{
    public async Task<Result<StockStatusChangeView>> HandleAsync(GetStockStatusChange query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        DocumentRow? document = await DocumentStore.FindAsync(context.UnitOfWork, query.Id, query.CompanyId, cancellationToken);
        if (document is null || document.DocumentType != DocumentTypes.StockStatusChange)
        {
            return Error.NotFound(StockStatusChangeDrafts.NotFound, $"Stock status change {query.Id} does not exist in company {query.CompanyId}.");
        }

        IReadOnlyList<DocumentLineRow> lines = await DocumentStore.LinesAsync(context.UnitOfWork, document.Id, cancellationToken);
        return StockStatusChangeDrafts.View(document, lines);
    }
}
