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

/// <summary>
/// MANUAL_JOURNAL.CREATE (milestone 2 step 11, P11-4; D-75): a Draft with its extension row and lines, as
/// STOCK_STATUS_CHANGE.CREATE. The currency is the company's base currency and the draft reference the document id (R-DOC-04). One
/// audit event per row written (R-AUD-01) and one outbox event named by the registry (D-44, D-50).
/// </summary>
internal sealed class CreateManualJournalHandler : ICommandHandler<CreateManualJournal, ManualJournalView>
{
    private readonly IDocumentStateMachine _stateMachine;
    private readonly IOrganisationReader _organisation;
    private readonly ISettingsReader _settings;

    public CreateManualJournalHandler(IDocumentStateMachine stateMachine, IOrganisationReader organisation, ISettingsReader settings)
    {
        _stateMachine = stateMachine;
        _organisation = organisation;
        _settings = settings;
    }

    public async Task<Result<ManualJournalView>> HandleAsync(CreateManualJournal command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;

        // R-DOC-01: CREATE is a transition like any other; the engine reads it from the registry.
        Result<DocumentTransition> transition = await _stateMachine.ResolveAsync(unitOfWork, DocumentTypes.ManualJournal, DocumentStatus.Draft, DocumentTypes.CreateVerb, cancellationToken);
        if (transition.IsFailure)
        {
            return Result<ManualJournalView>.Failure(transition.Errors);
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

        Guid id = EntityId.New();
        string description = command.Description!.Trim();
        Result<IReadOnlyList<AccountLineRow>> lines = await ManualJournalDrafts.ResolveLinesAsync(unitOfWork, id, command.CompanyId, company.ChartOfAccountsId, description, command.Lines, cancellationToken);
        if (lines.IsFailure)
        {
            return Result<ManualJournalView>.Failure(lines.Errors);
        }

        // The currency is the company's base currency, set by the system; the draft reference is the id as text (Specification, Document).
        DocumentRow document = new(id, command.CompanyId, DocumentTypes.ManualJournal, transition.Value.To, DocumentNumber: null, id.ToString(), command.DocumentDate!.Value.Value, command.PostingDate?.Value,
            company.BaseCurrency.Value, WarehouseId: null, DocumentDrafts.Trimmed(command.ExternalReference), PostedAt: null, PostedBy: null, Version: 1, ReasonCode: null, ExtensionVersion: 1, JournalDescription: description);

        await DocumentStore.InsertDocumentAsync(unitOfWork, document, context.Now, context.Principal.UserId, cancellationToken);
        await ManualJournalStore.InsertAsync(unitOfWork, document, context.Now, context.Principal.UserId, cancellationToken);
        List<DocumentLineEvent> lineEvents = [];
        foreach (AccountLineRow line in lines.Value)
        {
            await ManualJournalStore.InsertLineAsync(unitOfWork, command.CompanyId, line, context.Now, context.Principal.UserId, cancellationToken);
            lineEvents.Add(ManualJournalDrafts.Record(context, null, line, LineChange.Inserted));
        }

        // R-AUD-01 and D-44: one audit event per row written, one outbox event for the document, named by the registry.
        IReadOnlyDictionary<string, FieldChange> headerChanges = DocumentAudit.DocumentChanges(null, document);
        context.Audit.Record(DocumentAudit.DocumentEntity, id, headerChanges);
        context.Audit.Record(DocumentAudit.ManualJournalEntity, id, DocumentAudit.ManualJournalChanges(null, document));
        context.Outbox.Publish(transition.Value.EventName, EventNames.DefaultSchemaVersion, DocumentTypes.ManualJournal, id, command.CompanyId,
            new DocumentEvent(id, DocumentTypes.ManualJournal, document.Status, document.Version, DocumentDrafts.Merge(headerChanges, DocumentAudit.ManualJournalChanges(null, document)), lineEvents));
        return ManualJournalDrafts.View(document, lines.Value);
    }
}

/// <summary>
/// MANUAL_JOURNAL.UPDATE (P11-4): the whole draft on the current version, as STOCK_STATUS_CHANGE.UPDATE. Only a Draft is
/// editable (R-DOC-02), the registry must list the transition (R-DOC-01) and the version in If-Match must be the row's (R-API-02).
/// Lines are matched by number and nothing is deleted. One audit event per changed row, one outbox event.
/// </summary>
internal sealed class UpdateManualJournalHandler : ICommandHandler<UpdateManualJournal, ManualJournalView>
{
    private readonly IDocumentStateMachine _stateMachine;
    private readonly IOrganisationReader _organisation;
    private readonly ISettingsReader _settings;

    public UpdateManualJournalHandler(IDocumentStateMachine stateMachine, IOrganisationReader organisation, ISettingsReader settings)
    {
        _stateMachine = stateMachine;
        _organisation = organisation;
        _settings = settings;
    }

    public async Task<Result<ManualJournalView>> HandleAsync(UpdateManualJournal command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;

        DocumentRow? before = await DocumentStore.FindAsync(unitOfWork, command.Id, null, cancellationToken);
        if (before is null || before.DocumentType != DocumentTypes.ManualJournal)
        {
            return ManualJournalDrafts.NotFoundError(command.Id);
        }

        // R-DOC-02: only Draft documents are editable; checked first, so a Discarded draft is refused with this rule, not R-DOC-01.
        if (before.Status != DocumentStatus.Draft)
        {
            return Error.Rule("R-DOC-02", ManualJournalDrafts.NotDraft, $"Manual journal {command.Id} is {before.Status}; only a Draft is editable.");
        }

        Result<DocumentTransition> transition = await _stateMachine.ResolveAsync(unitOfWork, before.DocumentType, before.Status, DocumentTypes.UpdateVerb, cancellationToken);
        if (transition.IsFailure)
        {
            return Result<ManualJournalView>.Failure(transition.Errors);
        }

        if (ManualJournalDrafts.VersionCheck(before, command.ExpectedVersion) is { } stale)
        {
            return stale;
        }

        if (await DocumentDrafts.LineLimitErrorAsync(_settings, unitOfWork, before.CompanyId, command.Lines?.Count ?? 0, cancellationToken) is { } overLimit)
        {
            return overLimit;
        }

        CompanyInfo company = await _organisation.GetCompanyAsync(unitOfWork, before.CompanyId, cancellationToken)
            ?? throw new InvalidOperationException($"Company {before.CompanyId} of manual journal {before.Id} has no row (fk_document_company).");
        string description = command.Description!.Trim();
        Result<IReadOnlyList<AccountLineRow>> wanted = await ManualJournalDrafts.ResolveLinesAsync(unitOfWork, before.Id, before.CompanyId, company.ChartOfAccountsId, description, command.Lines, cancellationToken);
        if (wanted.IsFailure)
        {
            return Result<ManualJournalView>.Failure(wanted.Errors);
        }

        DateTimeOffset now = context.Now;
        UserId by = context.Principal.UserId;

        // The versioned update of the header is the command's own-row lock (R-LED-08, class 1); 0 rows means a concurrent change since the read (R-API-02).
        DocumentRow after = before with
        {
            Status = transition.Value.To,
            DocumentDate = command.DocumentDate!.Value.Value,
            PostingDate = command.PostingDate?.Value,
            ExternalReference = DocumentDrafts.Trimmed(command.ExternalReference),
            Version = before.Version + 1,
            JournalDescription = description,
            ExtensionVersion = string.Equals(before.JournalDescription, description, StringComparison.Ordinal) ? before.ExtensionVersion : before.ExtensionVersion + 1,
        };
        if (await DocumentStore.UpdateDocumentAsync(unitOfWork, after, command.ExpectedVersion, now, by, cancellationToken) != 1)
        {
            return Error.PreconditionFailed(ManualJournalDrafts.VersionStale, $"Manual journal {command.Id} changed since version {command.ExpectedVersion} was read.");
        }

        IReadOnlyDictionary<string, FieldChange> headerChanges = DocumentAudit.DocumentChanges(before, after);
        context.Audit.Record(DocumentAudit.DocumentEntity, after.Id, headerChanges);
        IReadOnlyDictionary<string, FieldChange> extensionChanges = DocumentAudit.ManualJournalChanges(before, after);
        if (extensionChanges.Count > 0)
        {
            await ManualJournalStore.UpdateAsync(unitOfWork, after, now, by, cancellationToken);
            context.Audit.Record(DocumentAudit.ManualJournalEntity, after.Id, extensionChanges);
        }

        (IReadOnlyList<AccountLineRow> stored, IReadOnlyList<DocumentLineEvent> lineEvents) = await ManualJournalDrafts.MergeLinesAsync(context, before.Id, before.CompanyId, wanted.Value, cancellationToken);
        context.Outbox.Publish(transition.Value.EventName, EventNames.DefaultSchemaVersion, DocumentTypes.ManualJournal, after.Id, after.CompanyId,
            new DocumentEvent(after.Id, after.DocumentType, after.Status, after.Version, DocumentDrafts.Merge(headerChanges, extensionChanges), lineEvents));
        return ManualJournalDrafts.View(after, stored);
    }
}

/// <summary>
/// MANUAL_JOURNAL.DISCARD (P11-4): Draft to Discarded on the current version, only where the registry lists it (R-DOC-01); the
/// row and its lines stay (R-DOC-06). One audit event for the document, one outbox event.
/// </summary>
internal sealed class DiscardManualJournalHandler : ICommandHandler<DiscardManualJournal, ManualJournalView>
{
    private readonly IDocumentStateMachine _stateMachine;

    public DiscardManualJournalHandler(IDocumentStateMachine stateMachine)
    {
        _stateMachine = stateMachine;
    }

    public async Task<Result<ManualJournalView>> HandleAsync(DiscardManualJournal command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;

        DocumentRow? before = await DocumentStore.FindAsync(unitOfWork, command.Id, null, cancellationToken);
        if (before is null || before.DocumentType != DocumentTypes.ManualJournal)
        {
            return ManualJournalDrafts.NotFoundError(command.Id);
        }

        Result<DocumentTransition> transition = await _stateMachine.ResolveAsync(unitOfWork, before.DocumentType, before.Status, DocumentTypes.DiscardVerb, cancellationToken);
        if (transition.IsFailure)
        {
            return Result<ManualJournalView>.Failure(transition.Errors);
        }

        if (ManualJournalDrafts.VersionCheck(before, command.ExpectedVersion) is { } stale)
        {
            return stale;
        }

        DocumentRow after = before with { Status = transition.Value.To, Version = before.Version + 1 };
        if (await DocumentStore.UpdateDocumentAsync(unitOfWork, after, command.ExpectedVersion, context.Now, context.Principal.UserId, cancellationToken) != 1)
        {
            return Error.PreconditionFailed(ManualJournalDrafts.VersionStale, $"Manual journal {command.Id} changed since version {command.ExpectedVersion} was read.");
        }

        IReadOnlyDictionary<string, FieldChange> changes = DocumentAudit.DocumentChanges(before, after);
        context.Audit.Record(DocumentAudit.DocumentEntity, after.Id, changes);
        context.Outbox.Publish(transition.Value.EventName, EventNames.DefaultSchemaVersion, DocumentTypes.ManualJournal, after.Id, after.CompanyId,
            new DocumentEvent(after.Id, after.DocumentType, after.Status, after.Version, changes, []));
        IReadOnlyList<AccountLineRow> lines = await ManualJournalStore.LinesAsync(unitOfWork, after.Id, cancellationToken);
        return ManualJournalDrafts.View(after, lines);
    }
}

/// <summary>
/// The scope of a command on an existing manual journal: the document's company (Build Brief, Authorisation:
/// scope-checked after the record is loaded, inside the transaction). A missing document is 404.
/// </summary>
internal sealed class ManualJournalScopeResolver : IScopeResolver<UpdateManualJournal>, IScopeResolver<DiscardManualJournal>, IScopeResolver<PostManualJournal>, IScopeResolver<ReverseManualJournal>
{
    public Task<Result<RequestScope>> ResolveAsync(ReverseManualJournal request, IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ResolveAsync(request.Id, unitOfWork, cancellationToken);
    }

    public Task<Result<RequestScope>> ResolveAsync(PostManualJournal request, IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ResolveAsync(request.Id, unitOfWork, cancellationToken);
    }

    public Task<Result<RequestScope>> ResolveAsync(UpdateManualJournal request, IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ResolveAsync(request.Id, unitOfWork, cancellationToken);
    }

    public Task<Result<RequestScope>> ResolveAsync(DiscardManualJournal request, IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ResolveAsync(request.Id, unitOfWork, cancellationToken);
    }

    private static async Task<Result<RequestScope>> ResolveAsync(Guid id, IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        DocumentRow? document = await DocumentStore.FindAsync(unitOfWork, id, null, cancellationToken);
        return document is null || document.DocumentType != DocumentTypes.ManualJournal
            ? ManualJournalDrafts.NotFoundError(id)
            : RequestScope.ForCompany(document.CompanyId);
    }
}

/// <summary>GET manual journal by id in a company (MANUAL_JOURNAL.READ, D-47): header, description and the non-Cancelled lines; the ETag is the version (R-API-02).</summary>
internal sealed class GetManualJournalHandler : IQueryHandler<GetManualJournal, ManualJournalView>
{
    public async Task<Result<ManualJournalView>> HandleAsync(GetManualJournal query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        DocumentRow? document = await DocumentStore.FindAsync(context.UnitOfWork, query.Id, query.CompanyId, cancellationToken);
        if (document is null || document.DocumentType != DocumentTypes.ManualJournal)
        {
            return Error.NotFound(ManualJournalDrafts.NotFound, $"Manual journal {query.Id} does not exist in company {query.CompanyId}.");
        }

        IReadOnlyList<AccountLineRow> lines = await ManualJournalStore.LinesAsync(context.UnitOfWork, document.Id, cancellationToken);
        return ManualJournalDrafts.View(document, lines);
    }
}
