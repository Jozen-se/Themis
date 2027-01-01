using System.Runtime.CompilerServices;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Identity;
using Themis.Kernel.Contracts.MasterData;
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
    public const string CurrencyUnknown = "currency_unknown";
    public const string PartyRoleRequired = "party_role_required";
    public const string PartyRoleUnknown = "party_role_unknown";
    public const string UnitPriceNegative = "unit_price_negative";
    public const string PriceUnitQtyInvalid = "price_unit_qty_invalid";
    public const string DiscountOutOfRange = "discount_out_of_range";
    public const string LinkLineUnknown = "link_line_unknown";
    public const string LinkQuantityInvalid = "link_quantity_invalid";
    public const string LimitOutOfRange = "limit_out_of_range";

    /// <summary>How far each transaction has come in the lock order. A whole-command retry (D-41) runs on another unit of work and starts afresh.</summary>
    private readonly ConditionalWeakTable<IUnitOfWork, LockPlace> _places = [];

    private readonly DocumentTypeCatalogue _catalogue;
    private readonly IDocumentStateMachine _stateMachine;
    private readonly IOrganisationReader _organisation;
    private readonly ISettingsReader _settings;
    private readonly INumberSeriesService _numbers;
    private readonly IMasterDataReader _masterData;
    private readonly PersonalDataCatalogue _classified;

    public ModuleDocuments(DocumentTypeCatalogue catalogue, IDocumentStateMachine stateMachine, IOrganisationReader organisation, ISettingsReader settings, INumberSeriesService numbers, IMasterDataReader masterData, PersonalDataCatalogue classified)
    {
        _catalogue = catalogue;
        _stateMachine = stateMachine;
        _organisation = organisation;
        _settings = settings;
        _numbers = numbers;
        _masterData = masterData;
        _classified = classified;
    }

    // RR-62: each call hands the connection back as themis_app on successful return.
    public Task<Result<ModuleDocument>> CreateAsync(ICommandContext context, string documentType, string verb, ModuleDocumentHeader header, IReadOnlyList<ModuleDocumentLineInput> lines, IReadOnlyDictionary<string, FieldChange>? extensionChanges, CancellationToken cancellationToken) =>
        CreateCoreAsync(context, documentType, verb, header, lines, extensionChanges, cancellationToken).ThenResetRoleAsync(context.UnitOfWork, cancellationToken);

    public Task<Result<ModuleDocument>> ReplaceDraftAsync(ICommandContext context, string documentType, Guid id, long expectedVersion, ModuleDocumentHeader header, IReadOnlyList<ModuleDocumentLineInput> lines, IReadOnlyDictionary<string, FieldChange>? extensionChanges, CancellationToken cancellationToken) =>
        ReplaceDraftCoreAsync(context, documentType, id, expectedVersion, header, lines, extensionChanges, cancellationToken).ThenResetRoleAsync(context.UnitOfWork, cancellationToken);

    public Task<Result<ModuleDocument>> TransitionAsync(ICommandContext context, string documentType, Guid id, string verb, long expectedVersion, IReadOnlyDictionary<string, FieldChange>? extensionChanges, CancellationToken cancellationToken) =>
        TransitionCoreAsync(context, documentType, id, verb, expectedVersion, derived: null, extensionChanges, cancellationToken).ThenResetRoleAsync(context.UnitOfWork, cancellationToken);

    public Task<Result<ModuleDocument>> LockSourceAsync(ICommandContext context, string documentType, Guid id, IReadOnlyCollection<Guid> lineIds, CancellationToken cancellationToken) =>
        LockSourceCoreAsync(context, documentType, id, lineIds, cancellationToken).ThenResetRoleAsync(context.UnitOfWork, cancellationToken);

    public Task<Result<ModuleDocument>> SystemTransitionAsync(ICommandContext context, Guid id, string verb, IReadOnlyDictionary<string, FieldChange>? extensionChanges, CancellationToken cancellationToken) =>
        SystemTransitionCoreAsync(context, id, verb, extensionChanges, cancellationToken).ThenResetRoleAsync(context.UnitOfWork, cancellationToken);

    public Task<ModuleDocument?> FindAsync(IUnitOfWork unitOfWork, string documentType, Guid id, CancellationToken cancellationToken) =>
        FindCoreAsync(unitOfWork, documentType, id, cancellationToken).ThenResetRoleAsync(unitOfWork, cancellationToken);

    public Task<Result<ModuleDocument>> TransitionAsync(ICommandContext context, string documentType, Guid id, string verb, long expectedVersion, ModuleDocumentDerived derived, IReadOnlyDictionary<string, FieldChange>? extensionChanges, CancellationToken cancellationToken) =>
        TransitionCoreAsync(context, documentType, id, verb, expectedVersion, derived, extensionChanges, cancellationToken).ThenResetRoleAsync(context.UnitOfWork, cancellationToken);

    public Task<Result<ModuleDocument>> LockOwnAsync(ICommandContext context, string documentType, Guid id, long expectedVersion, CancellationToken cancellationToken) =>
        LockOwnCoreAsync(context, documentType, id, expectedVersion, cancellationToken).ThenResetRoleAsync(context.UnitOfWork, cancellationToken);

    public Task<Result<CompanyInfo>> LockCompanyAsync(ICommandContext context, Guid companyId, CancellationToken cancellationToken) =>
        LockCompanyCoreAsync(context, companyId, cancellationToken).ThenResetRoleAsync(context.UnitOfWork, cancellationToken);

    public Task<Result<PartyRoleView>> LockPartyRoleAsync(ICommandContext context, string documentType, Guid partyRoleId, CancellationToken cancellationToken) =>
        LockPartyRoleCoreAsync(context, documentType, partyRoleId, cancellationToken).ThenResetRoleAsync(context.UnitOfWork, cancellationToken);

    public Task<IReadOnlyList<ItemUnitView>> LockItemUnitsAsync(ICommandContext context, IReadOnlyCollection<Guid> itemUnitIds, CancellationToken cancellationToken) =>
        LockItemUnitsCoreAsync(context, itemUnitIds, cancellationToken).ThenResetRoleAsync(context.UnitOfWork, cancellationToken);

    public Task<Result<ModuleDocumentPage>> ListAsync(IUnitOfWork unitOfWork, string documentType, Guid companyId, IReadOnlyCollection<DocumentStatusCode>? statuses, Guid? partyRoleId, Guid? after, int? limit, CancellationToken cancellationToken) =>
        ListCoreAsync(unitOfWork, documentType, companyId, statuses, partyRoleId, after, limit, cancellationToken).ThenResetRoleAsync(unitOfWork, cancellationToken);

    public Task<Result<ModuleDocumentLink>> CreateLinkAsync(ICommandContext context, ModuleDocumentLinkInput link, CancellationToken cancellationToken) =>
        CreateLinkCoreAsync(context, link, cancellationToken).ThenResetRoleAsync(context.UnitOfWork, cancellationToken);

    public Task<IReadOnlyList<ModuleDocumentLink>> LinksAsync(IUnitOfWork unitOfWork, Guid documentId, CancellationToken cancellationToken) =>
        DocumentLinkStore.OfDocumentAsync(unitOfWork, documentId, cancellationToken).ThenResetRoleAsync(unitOfWork, cancellationToken);

    public Task<IReadOnlyDictionary<string, Guid>> StoreValuesAsync(ICommandContext context, string documentType, Guid documentId, string entityType, IReadOnlyDictionary<string, string?> values, CancellationToken cancellationToken) =>
        StoreValuesCoreAsync(context, documentType, documentId, entityType, values, cancellationToken).ThenResetRoleAsync(context.UnitOfWork, cancellationToken);

    public Task<IReadOnlyDictionary<Guid, PersonalDataResolution>> ReadValuesAsync(IUnitOfWork unitOfWork, Guid documentId, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) =>
        DocumentValues.ReadAsync(unitOfWork, documentId, ids, cancellationToken).ThenResetRoleAsync(unitOfWork, cancellationToken);

    private async Task<Result<ModuleDocument>> CreateCoreAsync(ICommandContext context, string documentType, string verb, ModuleDocumentHeader header, IReadOnlyList<ModuleDocumentLineInput> lines, IReadOnlyDictionary<string, FieldChange>? extensionChanges, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(header);
        ArgumentNullException.ThrowIfNull(lines);
        DocumentTypeDefinition type = ModuleType(documentType);
        IUnitOfWork unitOfWork = context.UnitOfWork;
        bool numbered = type.NumberAssigned == NumberAssignment.OnCreate;
        LockPlace place = _places.GetOrCreateValue(unitOfWork);
        place.Create(header.CompanyId, header.PartyRoleId, numbered);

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
            return CompanyUnknown(header.CompanyId);
        }

        // R-DOC-01 (P7-7): an Inactive company takes no new documents; a plain check, as for a kernel draft.
        if (company.Status != CompanyStatus.Active)
        {
            return Error.Rule(PostingGuardCodes.RuleId, PostingGuardCodes.CompanyNotActive, $"Company {company.Code} is {company.Status}; an Inactive company takes no new documents.");
        }

        if (header.Currency is { } named && await _masterData.GetCurrencyAsync(unitOfWork, named, cancellationToken) is null)
        {
            return Error.Validation(CurrencyUnknown, $"Currency {named} does not exist.", details: InventoryAdjustmentValidation.LineDetails(null, "currency"));
        }

        if (await PartyRoleErrorAsync(unitOfWork, type, header, cancellationToken) is { } roleErrors)
        {
            return Result<ModuleDocument>.Failure(roleErrors);
        }

        Guid id = EntityId.New();
        Result<ResolvedDraft> draft = await ResolveDraftAsync(unitOfWork, type, id, header, lines, cancellationToken);
        if (draft.IsFailure)
        {
            return Result<ModuleDocument>.Failure(draft.Errors);
        }

        DocumentRow document = new(id, header.CompanyId, type.Code, transition.Value.To, DocumentNumber: null, id.ToString(), header.DocumentDate.Value, header.PostingDate?.Value,
            (header.Currency ?? company.BaseCurrency).Value, draft.Value.WarehouseId, DocumentDrafts.Trimmed(header.ExternalReference), PostedAt: null, PostedBy: null, Version: 1, ReasonCode: null, ExtensionVersion: 0, PartyRoleId: header.PartyRoleId);
        await DocumentStore.InsertDocumentAsync(unitOfWork, document, context.Now, context.Principal.UserId, cancellationToken);
        place.AddCreated(id);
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

        Record(context, transition.Value.EventName, document, DocumentAudit.DocumentChanges(null, document), extensionChanges, lineEvents);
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

        if ((header.Currency is { } currency && currency.Value != before.Currency) || (header.PartyRoleId is { } role && role != before.PartyRoleId))
        {
            throw new InvalidOperationException($"{type.Code} {id} has currency {before.Currency} and party role {before.PartyRoleId?.ToString() ?? "none"}; a draft keeps both.");
        }

        if (ShapeErrors(header, lines) is { Count: > 0 } errors)
        {
            return Result<ModuleDocument>.Failure(errors);
        }

        Result<ResolvedDraft> draft = await ResolveDraftAsync(unitOfWork, type, id, header, lines, cancellationToken);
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
        Record(context, transition.Value.EventName, after, DocumentAudit.DocumentChanges(before, after), extensionChanges, lineEvents);
        return View(after, stored);
    }

    private async Task<Result<ModuleDocument>> TransitionCoreAsync(ICommandContext context, string documentType, Guid id, string verb, long expectedVersion, ModuleDocumentDerived? derived, IReadOnlyDictionary<string, FieldChange>? extensionChanges, CancellationToken cancellationToken)
    {
        if (DocumentTypes.IsSystemVerb(verb))
        {
            throw new InvalidOperationException($"{verb} is a system verb; a command moves its own document by a verb of its own.");
        }

        DocumentTypeDefinition type = ModuleType(documentType);
        IUnitOfWork unitOfWork = context.UnitOfWork;
        _places.GetOrCreateValue(unitOfWork).LockOwn(id);
        return await FindRowAsync(unitOfWork, type.Code, id, cancellationToken) is { } before
            ? await MoveAsync(context, before, verb, expectedVersion, derived, extensionChanges, cancellationToken)
            : NotFoundError(type.Code, id);
    }

    private async Task<Result<ModuleDocument>> LockOwnCoreAsync(ICommandContext context, string documentType, Guid id, long expectedVersion, CancellationToken cancellationToken)
    {
        DocumentTypeDefinition type = ModuleType(documentType);
        IUnitOfWork unitOfWork = context.UnitOfWork;
        _places.GetOrCreateValue(unitOfWork).LockOwn(id);

        // R-LED-08, class 1 (D-90): the exclusive row lock of a command that takes other locks before its versioned write. A second command on the document
        // waits here, and then finds the new version.
        await DocumentStore.LockDocumentAsync(unitOfWork, id, cancellationToken);
        return await FindRowAsync(unitOfWork, type.Code, id, cancellationToken) is not { } row ? NotFoundError(type.Code, id)
            : row.Version != expectedVersion ? Stale(row, expectedVersion)
            : View(row, await DocumentStore.LinesAsync(unitOfWork, id, cancellationToken));
    }

    private async Task<Result<CompanyInfo>> LockCompanyCoreAsync(ICommandContext context, Guid companyId, CancellationToken cancellationToken)
    {
        IUnitOfWork unitOfWork = context.UnitOfWork;
        _places.GetOrCreateValue(unitOfWork).LockCompany(companyId);

        // R-LED-08, class 1b: the row as read in a statement after the lock (RR-67).
        return await DocumentStore.LockCompanyAsync(unitOfWork, companyId, cancellationToken) && await _organisation.GetCompanyAsync(unitOfWork, companyId, cancellationToken) is { } company
            ? company
            : CompanyUnknown(companyId);
    }

    private async Task<Result<PartyRoleView>> LockPartyRoleCoreAsync(ICommandContext context, string documentType, Guid partyRoleId, CancellationToken cancellationToken)
    {
        DocumentTypeDefinition type = ModuleType(documentType);
        IUnitOfWork unitOfWork = context.UnitOfWork;
        Guid companyId = _places.GetOrCreateValue(unitOfWork).LockPartyRole(partyRoleId);
        await DocumentStore.LockPartyRoleAsync(unitOfWork, partyRoleId, cancellationToken);
        return await PartyRoleAsync(unitOfWork, type, companyId, partyRoleId, cancellationToken);
    }

    private Task<IReadOnlyList<ItemUnitView>> LockItemUnitsCoreAsync(ICommandContext context, IReadOnlyCollection<Guid> itemUnitIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(itemUnitIds);
        _places.GetOrCreateValue(context.UnitOfWork).LockItemUnits();
        return DocumentStore.LockItemUnitsAsync(context.UnitOfWork, itemUnitIds, cancellationToken);
    }

    private async Task<Result<ModuleDocumentPage>> ListCoreAsync(IUnitOfWork unitOfWork, string documentType, Guid companyId, IReadOnlyCollection<DocumentStatusCode>? statuses, Guid? partyRoleId, Guid? after, int? limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(unitOfWork);
        string code = ModuleType(documentType).Code;
        int size = limit ?? IdentityPaging.DefaultLimit;
        if (size is < 1 or > IdentityPaging.MaxLimit)
        {
            return Error.Validation(LimitOutOfRange, $"A page holds 1 to {IdentityPaging.MaxLimit} rows.", details: InventoryAdjustmentValidation.LineDetails(null, "limit"));
        }

        IReadOnlyList<DocumentRow> rows = await DocumentStore.ListAsync(unitOfWork, code, companyId, statuses, partyRoleId, after, size + 1, cancellationToken);
        ModuleDocumentSummary[] items = [.. rows.Take(size).Select(row => new ModuleDocumentSummary(row.Id, row.CompanyId, row.DocumentType, row.Status, row.DocumentNumber, new BusinessDate(row.DocumentDate), CurrencyCode.From(row.Currency), row.PartyRoleId, row.WarehouseId, row.ExternalReference, row.Version))];
        return new ModuleDocumentPage(items, rows.Count > size ? items[^1].Id : null);
    }

    private async Task<Result<ModuleDocumentLink>> CreateLinkCoreAsync(ICommandContext context, ModuleDocumentLinkInput link, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(link);
        if (link.FromLineId == link.ToLineId)
        {
            throw new InvalidOperationException($"Line {link.FromLineId} is linked to itself.");
        }

        if (link.QuantityBase <= 0)
        {
            return Error.Validation(LinkQuantityInvalid, "The quantity of a link is above zero.", details: InventoryAdjustmentValidation.LineDetails(null, "quantityBase"));
        }

        if (!Fits(link.QuantityBase, InventoryAdjustmentValidation.QuantityPrecision, InventoryAdjustmentValidation.QuantityScale) || (link.Amount is { } amount && !Fits(amount, InventoryAdjustmentValidation.AmountPrecision, InventoryAdjustmentValidation.AmountScale)))
        {
            return Error.Validation(InventoryAdjustmentValidation.ValueOutOfRangeCode, "The quantity or the amount of the link does not fit its column.", details: InventoryAdjustmentValidation.LineDetails(null, "quantityBase"));
        }

        IUnitOfWork unitOfWork = context.UnitOfWork;
        IReadOnlyDictionary<Guid, Guid> documents = await DocumentLinkStore.DocumentsOfLinesAsync(unitOfWork, link.CompanyId, [link.FromLineId, link.ToLineId], cancellationToken);
        foreach ((Guid line, string field) in new[] { (link.FromLineId, "fromLineId"), (link.ToLineId, "toLineId") })
        {
            if (!documents.TryGetValue(line, out Guid document))
            {
                return Error.Validation(LinkLineUnknown, $"Document line {line} does not exist in company {link.CompanyId}.", details: InventoryAdjustmentValidation.LineDetails(null, field));
            }

            // R-LED-08: the insert's foreign keys share-lock both lines, so the document of each is one this transaction already holds.
            _places.GetOrCreateValue(unitOfWork).RequireHeld(document);
        }

        ModuleDocumentLink stored = new(EntityId.New(), link.CompanyId, documents[link.FromLineId], link.FromLineId, documents[link.ToLineId], link.ToLineId, link.LinkType, DecimalRounding.Trim(link.QuantityBase), link.Amount is { } value ? DecimalRounding.Trim(value) : null);
        await DocumentLinkStore.InsertAsync(unitOfWork, stored, context.Now, context.Principal.UserId, cancellationToken);
        context.Audit.Record(DocumentLinkStore.LinkEntity, stored.Id, DocumentLinkStore.Changes(stored));
        return stored;
    }

    private async Task<IReadOnlyDictionary<string, Guid>> StoreValuesCoreAsync(ICommandContext context, string documentType, Guid documentId, string entityType, IReadOnlyDictionary<string, string?> values, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(values);
        string code = ModuleType(documentType).Code;
        if (!_classified.BelongsToDocumentType(entityType, code) || values.Keys.FirstOrDefault(field => !_classified.IsRegistered(entityType, field)) is not null)
        {
            throw new InvalidOperationException($"{entityType} with the fields {string.Join(", ", values.Keys)} is not registered as classified for {code}; without that the migrator, the audit trail and an erasure do not know them (S5-7).");
        }

        IUnitOfWork unitOfWork = context.UnitOfWork;
        _places.GetOrCreateValue(unitOfWork).RequireOwnOrCreated(documentId);
        (Guid Id, string Field, string Value)[] rows = [.. values.Where(field => field.Value is not null).Select(field => (EntityId.New(), field.Key, field.Value!))];
        await DocumentValues.InsertAsync(context, entityType, documentId, rows, cancellationToken);
        return rows.ToDictionary(row => row.Field, row => row.Id, StringComparer.Ordinal);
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
            ? await MoveAsync(context, before, verb, before.Version, derived: null, extensionChanges, cancellationToken)
            : throw new InvalidOperationException($"Document {id} was not found by the transaction that locked it.");
    }

    private async Task<ModuleDocument?> FindCoreAsync(IUnitOfWork unitOfWork, string documentType, Guid id, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(unitOfWork);
        return await FindRowAsync(unitOfWork, ModuleType(documentType).Code, id, cancellationToken) is { } row
            ? View(row, await DocumentStore.LinesAsync(unitOfWork, id, cancellationToken))
            : null;
    }

    /// <summary>
    /// A transition of an existing document under its versioned update (R-DOC-01, R-API-02), with what it derived (S5-4) and its audit and outbox
    /// event. Everything that can be refused is decided before the first write.
    /// </summary>
    private async Task<Result<ModuleDocument>> MoveAsync(ICommandContext context, DocumentRow before, string verb, long expectedVersion, ModuleDocumentDerived? derived, IReadOnlyDictionary<string, FieldChange>? extensionChanges, CancellationToken cancellationToken)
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

        if (derived?.ExchangeRate is { Value: <= 0m } rate)
        {
            throw new InvalidOperationException($"{before.DocumentType} {verb}: the exchange rate of a document is above 0, not {rate}.");
        }

        DocumentRow after = before with { Status = transition.Value.To, Version = before.Version + 1, Reason = derived?.Reason ?? before.Reason, ExchangeRate = derived?.ExchangeRate?.Value ?? before.ExchangeRate };
        List<DocumentLineRow> lines = [.. (await DocumentStore.LinesAsync(unitOfWork, before.Id, cancellationToken)).Where(line => line.LineStatus != LineStatus.Cancelled)];
        List<(int Index, DocumentLineRow After)> changedLines = [];
        foreach (ModuleDocumentLineDerived line in derived?.Lines ?? [])
        {
            int index = lines.FindIndex(stored => stored.Id == line.LineId);
            Result<DocumentLineRow?> changed = index >= 0 && changedLines.All(earlier => earlier.Index != index)
                ? Derive(lines[index], line)
                : throw new InvalidOperationException($"Line {line.LineId} is not a line of {before.DocumentType} {before.Id}, or is named twice.");
            if (changed.IsFailure)
            {
                return Result<ModuleDocument>.Failure(changed.Errors);
            }

            if (changed.Value is { } row)
            {
                changedLines.Add((index, row));
            }
        }

        List<SnapshotDraft> snapshots = [];
        List<string> emptied = [];
        foreach ((string name, DocumentAddressSource? source) in new[] { (DocumentSnapshots.PartyAddress, derived?.PartyAddress), (DocumentSnapshots.BillTo, derived?.BillTo), (DocumentSnapshots.ShipTo, derived?.ShipTo) })
        {
            if (source is not null)
            {
                SnapshotDraft draft = await DocumentValues.DraftAsync(unitOfWork, _organisation, name, source, cancellationToken);
                snapshots.Add(draft);
                after = WithSnapshot(after, name, DocumentValues.ToJson(draft.Snapshot));
            }
            else if (derived is { AllSnapshots: true } && Snapshot(before, name) is not null)
            {
                emptied.Add(name);
                after = WithSnapshot(after, name, null);
            }
        }

        if (await DocumentStore.UpdateDocumentAsync(unitOfWork, after, expectedVersion, context.Now, context.Principal.UserId, cancellationToken) != 1)
        {
            return Stale(before, expectedVersion);
        }

        Dictionary<string, FieldChange> changes = new(DocumentAudit.DocumentChanges(before, after), StringComparer.Ordinal);
        foreach (SnapshotDraft draft in snapshots)
        {
            await DocumentValues.InsertAsync(context, before.Id, draft, cancellationToken);
            await DocumentValues.AddChangesAsync(unitOfWork, before.Id, Snapshot(before, draft.Name), draft.Name, draft, changes, cancellationToken);
        }

        foreach (string name in emptied)
        {
            await DocumentValues.AddChangesAsync(unitOfWork, before.Id, Snapshot(before, name), name, after: null, changes, cancellationToken);
        }

        List<DocumentLineEvent> lineEvents = [];
        foreach ((int index, DocumentLineRow row) in changedLines)
        {
            await DocumentStore.UpdateLineAsync(unitOfWork, row, context.Now, context.Principal.UserId, cancellationToken);
            DocumentDrafts.Record(context, lineEvents, lines[index], row, LineChange.Changed);
            lines[index] = row;
        }

        Record(context, transition.Value.EventName, after, changes, extensionChanges, lineEvents);
        return View(after, lines);
    }

    private static string? Snapshot(DocumentRow document, string name) => name switch
    {
        DocumentSnapshots.PartyAddress => document.PartyAddressSnapshot,
        DocumentSnapshots.BillTo => document.BillToSnapshot,
        _ => document.ShipToSnapshot,
    };

    private static DocumentRow WithSnapshot(DocumentRow document, string name, string? json) => name switch
    {
        DocumentSnapshots.PartyAddress => document with { PartyAddressSnapshot = json },
        DocumentSnapshots.BillTo => document with { BillToSnapshot = json },
        _ => document with { ShipToSnapshot = json },
    };

    /// <summary>The line with what the transition derived, or null when nothing differs. An amount too large for its column is the caller's input (400); a finer one, or a negative open quantity, is a defect of the handler.</summary>
    private static Result<DocumentLineRow?> Derive(DocumentLineRow line, ModuleDocumentLineDerived derived)
    {
        // R-INV-02: the whole line is open, and an ITEM.UPDATE has since given the item a base unit with fewer decimals than the stored base quantity has.
        if (derived.OpenQuantityBase is { } whole && whole == line.QuantityBase && !Quantity.FitsUnit(whole, line.UnitDecimals))
        {
            return Error.Rule("R-INV-02", Quantity.PrecisionCode, $"Line {line.LineNumber}: base quantity {whole} has more decimals than the item's base unit allows ({line.UnitDecimals}).", InventoryAdjustmentValidation.LineDetails(line.LineNumber, "quantity"));
        }

        if (derived.OpenQuantityBase is < 0
            || (derived.LineNetAmount is { } net && decimal.Round(net, InventoryAdjustmentValidation.AmountScale) != net)
            || (derived.OpenQuantityBase is { } quantity && !Quantity.FitsUnit(quantity, line.UnitDecimals)))
        {
            throw new InvalidOperationException($"Line {line.LineNumber}: a line net amount has at most {InventoryAdjustmentValidation.AmountScale} decimals, and an open quantity is not negative and has at most the base unit's decimals ({line.UnitDecimals}).");
        }

        foreach ((decimal? value, int precision, int scale, string field) in new[]
        {
            (derived.LineNetAmount, InventoryAdjustmentValidation.AmountPrecision, InventoryAdjustmentValidation.AmountScale, "lineNetAmount"),
            (derived.OpenQuantityBase, InventoryAdjustmentValidation.QuantityPrecision, InventoryAdjustmentValidation.QuantityScale, "openQuantityBase"),
        })
        {
            if (value is { } number && !DecimalBounds.FitsNumeric(number, precision, scale))
            {
                return Error.Validation(InventoryAdjustmentValidation.ValueOutOfRangeCode, $"Line {line.LineNumber}: {field} {number} is too large.", details: InventoryAdjustmentValidation.LineDetails(line.LineNumber, field));
            }
        }

        DocumentLineRow after = line with
        {
            LineNetAmount = derived.LineNetAmount is { } amount ? DecimalRounding.Trim(amount) : line.LineNetAmount,
            OpenQuantityBase = derived.OpenQuantityBase is { } open ? DecimalRounding.AtScale(open, line.UnitDecimals) : line.OpenQuantityBase,
        };
        return after == line ? (DocumentLineRow?)null : after with { Version = line.Version + 1 };
    }

    /// <summary>S5-4: a type with a party role has one, which exists in the document's company with that role type; a role on any other type is a defect of the handler.</summary>
    private async Task<IReadOnlyList<Error>?> PartyRoleErrorAsync(IUnitOfWork unitOfWork, DocumentTypeDefinition type, ModuleDocumentHeader header, CancellationToken cancellationToken)
    {
        if (type.PartyRole is null)
        {
            return header.PartyRoleId is null ? null : throw new InvalidOperationException($"{type.Code} declares no party role, so its documents have none.");
        }

        if (header.PartyRoleId is not { } roleId)
        {
            return [Error.Validation(PartyRoleRequired, $"A document of type {type.Code} names a {type.PartyRole}.", details: InventoryAdjustmentValidation.LineDetails(null, "partyRoleId"))];
        }

        Result<PartyRoleView> role = await PartyRoleAsync(unitOfWork, type, header.CompanyId, roleId, cancellationToken);
        return role.IsFailure ? role.Errors : null;
    }

    private async Task<Result<PartyRoleView>> PartyRoleAsync(IUnitOfWork unitOfWork, DocumentTypeDefinition type, Guid companyId, Guid roleId, CancellationToken cancellationToken) =>
        await _organisation.GetPartyRoleAsync(unitOfWork, roleId, cancellationToken) is { } role && role.CompanyId == companyId && role.RoleType.ToString() == type.PartyRole
            ? role
            : Error.Validation(PartyRoleUnknown, $"Party role {roleId} is not a {type.PartyRole ?? "party"} role of company {companyId}.", details: InventoryAdjustmentValidation.LineDetails(null, "partyRoleId"));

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
        .. lines.SelectMany(PriceErrors),
    ];

    /// <summary>The price fields of a line (S5-3): the price is not negative, its price unit quantity is above zero and fits numeric(20,6), and the discount is 0 to 100.</summary>
    private static IEnumerable<Error> PriceErrors(ModuleDocumentLineInput line)
    {
        if (line.UnitPrice is { Value: < 0 } price)
        {
            yield return Error.Validation(UnitPriceNegative, $"Line {line.LineNumber}: the unit price {price} is negative.", details: InventoryAdjustmentValidation.LineDetails(line.LineNumber, "unitPrice"));
        }

        if (line.PriceUnitQty is <= 0)
        {
            yield return Error.Validation(PriceUnitQtyInvalid, $"Line {line.LineNumber}: the price unit quantity is above zero.", details: InventoryAdjustmentValidation.LineDetails(line.LineNumber, "priceUnitQty"));
        }
        else if (line.PriceUnitQty is { } quantity && !Fits(quantity, InventoryAdjustmentValidation.QuantityPrecision, InventoryAdjustmentValidation.QuantityScale))
        {
            yield return Error.Validation(InventoryAdjustmentValidation.ValueOutOfRangeCode, $"Line {line.LineNumber}: the price unit quantity {quantity} has too many digits.", details: InventoryAdjustmentValidation.LineDetails(line.LineNumber, "priceUnitQty"));
        }

        if (line.DiscountPct is { Value: < 0 or > 100 } discount)
        {
            yield return Error.Validation(DiscountOutOfRange, $"Line {line.LineNumber}: the discount {discount} is not between 0 and 100.", details: InventoryAdjustmentValidation.LineDetails(line.LineNumber, "discountPct"));
        }
    }

    /// <summary>The value fits numeric(precision, scale) exactly: neither too large nor finer, so storing it never rounds (R-MON-02).</summary>
    private static bool Fits(decimal value, int precision, int scale) => DecimalBounds.FitsNumeric(value, precision, scale) && decimal.Round(value, scale) == value;

    /// <summary>S5-3: the purpose a pack unit must have follows from the party the type deals with; a type without one is in base units only.</summary>
    private static ItemUnitPurpose? PackPurpose(DocumentTypeDefinition type) => type.PartyRole switch
    {
        nameof(PartyRoleType.Supplier) => ItemUnitPurpose.Purchase,
        nameof(PartyRoleType.Customer) => ItemUnitPurpose.Sales,
        _ => null,
    };

    private async Task<Result<ResolvedDraft>> ResolveDraftAsync(IUnitOfWork unitOfWork, DocumentTypeDefinition type, Guid id, ModuleDocumentHeader header, IReadOnlyList<ModuleDocumentLineInput> lines, CancellationToken cancellationToken)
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

        IReadOnlyList<DraftLine> inputs = [.. lines.Select(line => new DraftLine(line.LineNumber, line.ItemId, line.Quantity, line.WarehouseId, line.StockStatus, ToStockStatus: null, EnteredUnitCost: null, line.LotId,
            line.UnitCode, line.UnitPrice?.Value, line.PriceUnitQty ?? 1m, line.DiscountPct?.Value ?? 0m))];
        Result<IReadOnlyList<DocumentLineRow>> resolved = await DocumentDrafts.ResolveLinesAsync(unitOfWork, id, header.CompanyId, warehouse.Value, inputs, PackPurpose(type), cancellationToken);
        return resolved.IsFailure ? Result<ResolvedDraft>.Failure(resolved.Errors) : new ResolvedDraft(warehouse.Value, resolved.Value);
    }

    /// <summary>
    /// R-AUD-01, D-44: the header's audit event and the document's one outbox event; the lines' audit events are written with the lines. The event
    /// carries no classified field (D-66): the document's own are left out of it, and one among the module's changes, the document's or the module's, is a defect that throws (S5-7).
    /// </summary>
    private void Record(ICommandContext context, string eventName, DocumentRow after, IReadOnlyDictionary<string, FieldChange> changes, IReadOnlyDictionary<string, FieldChange>? extensionChanges, IReadOnlyList<DocumentLineEvent> lineEvents)
    {
        if (extensionChanges?.Keys.FirstOrDefault(field => _classified.IsRegistered(DocumentAudit.DocumentEntity, field) || _classified.IsClassifiedForDocumentType(after.DocumentType, field)) is { } classified)
        {
            throw new InvalidOperationException($"{classified} of {after.DocumentType} holds personal data and cannot be in the outbox event; store it with StoreValuesAsync and audit it with the module's own row.");
        }

        Dictionary<string, FieldChange> published = changes.Where(change => !_classified.IsRegistered(DocumentAudit.DocumentEntity, change.Key)).ToDictionary(change => change.Key, change => change.Value, StringComparer.Ordinal);
        context.Audit.Record(DocumentAudit.DocumentEntity, after.Id, changes);
        context.Outbox.Publish(eventName, EventNames.DefaultSchemaVersion, after.DocumentType, after.Id, after.CompanyId,
            new DocumentEvent(after.Id, after.DocumentType, after.Status, after.Version, extensionChanges is null ? published : DocumentDrafts.Merge(published, extensionChanges), lineEvents));
    }

    private static Error CompanyUnknown(Guid companyId) => Error.Validation("company_unknown", $"Company {companyId} does not exist.");

    private static Error NotFoundError(string documentType, Guid id) => Error.NotFound(NotFound, $"{documentType} {id} does not exist.");

    private static Error Stale(DocumentRow document, long expectedVersion) =>
        Error.PreconditionFailed(InventoryAdjustmentDrafts.VersionStale, $"{document.DocumentType} {document.Id} is not at version {expectedVersion}.");

    private static ModuleDocument View(DocumentRow document, IEnumerable<DocumentLineRow> lines) => new(
        document.Id, document.CompanyId, document.DocumentType, document.Status, document.DocumentNumber, new BusinessDate(document.DocumentDate),
        document.PostingDate is { } postingDate ? new BusinessDate(postingDate) : null, CurrencyCode.From(document.Currency), document.WarehouseId, document.ExternalReference, document.Version,
        [.. lines.Where(line => line.LineStatus != LineStatus.Cancelled).OrderBy(line => line.LineNumber).Select(line => new ModuleDocumentLine(
            line.Id, line.LineNumber, line.LineStatus, line.ItemId, line.Description, line.Quantity, UnitCode.From(line.UnitCode), line.QuantityBase, line.WarehouseId, line.StockStatus, line.LotId, line.Version,
            line.UnitPrice is { } price ? UnitPrice.From(price) : null, line.PriceUnitQty, line.DiscountPct is { } discount ? Percent.From(discount) : null, line.LineNetAmount, line.OpenQuantityBase))],
        document.PartyRoleId, document.ExchangeRate is { } rate ? Rate.From(rate) : null, document.Reason,
        DocumentValues.FromJson(document.PartyAddressSnapshot), DocumentValues.FromJson(document.BillToSnapshot), DocumentValues.FromJson(document.ShipToSnapshot));

    private sealed record ResolvedDraft(Guid? WarehouseId, IReadOnlyList<DocumentLineRow> Lines);
}
