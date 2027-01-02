using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.MasterData;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Contracts.Documents;

/// <summary>
/// The header of a module's draft. Without a currency it takes the company's base currency; a type that declares a party role needs
/// <see cref="PartyRoleId"/>, a role of that type in the document's company, and any other type has none (S5-4, D-90). The draft reference is the
/// document id. Company, currency and party role are fixed at creation.
/// </summary>
public sealed record ModuleDocumentHeader(Guid CompanyId, BusinessDate DocumentDate, BusinessDate? PostingDate = null, Guid? WarehouseId = null, string? ExternalReference = null, CurrencyCode? Currency = null, Guid? PartyRoleId = null);

/// <summary>
/// A line of a module's draft, matched by its number when a draft is replaced. Without a warehouse it takes the header's. A negative quantity
/// is accepted, as it is on an inventory adjustment; a document type that has none refuses it in the module. Without a unit the quantity is
/// in the item's base unit; another unit is one of the item's ItemUnits with the purpose Purchase on a type with a supplier, and Sales on one
/// with a customer (S5-3). The price is for <see cref="PriceUnitQty"/> of the line's unit, 1 when left out; the discount is 0 when left out.
/// </summary>
public sealed record ModuleDocumentLineInput(int LineNumber, Guid ItemId, decimal Quantity, StockStatus StockStatus, Guid? WarehouseId = null, Guid? LotId = null, UnitCode? UnitCode = null, UnitPrice? UnitPrice = null, decimal? PriceUnitQty = null, Percent? DiscountPct = null);

/// <summary>A document of a module's type as stored, with its lines in number order; a Cancelled line is left out, as it is from a kernel draft. The fields after the lines are empty until the command that sets them has run (S5-4).</summary>
public sealed record ModuleDocument(
    Guid Id,
    Guid CompanyId,
    string DocumentType,
    DocumentStatusCode Status,
    string? DocumentNumber,
    BusinessDate DocumentDate,
    BusinessDate? PostingDate,
    CurrencyCode Currency,
    Guid? WarehouseId,
    string? ExternalReference,
    long Version,
    IReadOnlyList<ModuleDocumentLine> Lines,
    Guid? PartyRoleId = null,
    Rate? ExchangeRate = null,
    string? Reason = null,
    DocumentAddressSnapshot? PartyAddress = null,
    DocumentAddressSnapshot? BillTo = null,
    DocumentAddressSnapshot? ShipTo = null,
    DateTimeOffset? PostedAt = null,
    DateTimeOffset? ReversedAt = null,
    BusinessDate? ReversalPostingDate = null);

/// <summary>A line of a <see cref="ModuleDocument"/>. The line net amount and the open quantity in the base unit are what a transition derived, and empty before one did or after the line changed again; the unit cost and the cost amount are what its post stored (R-DOC-05).</summary>
public sealed record ModuleDocumentLine(Guid Id, int LineNumber, LineStatus LineStatus, Guid ItemId, string Description, decimal Quantity, UnitCode UnitCode, decimal QuantityBase, Guid WarehouseId, StockStatus StockStatus, Guid? LotId, long Version,
    UnitPrice? UnitPrice = null, decimal? PriceUnitQty = null, Percent? DiscountPct = null, decimal? LineNetAmount = null, decimal? OpenQuantityBase = null, decimal? UnitCost = null, decimal? CostAmount = null);

/// <summary>One document of a list, without its lines.</summary>
public sealed record ModuleDocumentSummary(
    Guid Id,
    Guid CompanyId,
    string DocumentType,
    DocumentStatusCode Status,
    string? DocumentNumber,
    BusinessDate DocumentDate,
    CurrencyCode Currency,
    Guid? PartyRoleId,
    Guid? WarehouseId,
    string? ExternalReference,
    long Version);

/// <summary>A page of a list in id order; <see cref="Next"/> is the last id of the page when more rows follow, and the after of the next call.</summary>
public sealed record ModuleDocumentPage(IReadOnlyList<ModuleDocumentSummary> Items, Guid? Next);

/// <summary>
/// A party's name and address as a document holds them (S5-7, D-73): the address id and the country in plain text, and for every other field
/// that had a value, by the names of <see cref="DocumentSnapshots.AddressFields"/>, the id of its value row, which
/// <see cref="IModuleDocuments.ReadValuesAsync"/> reads.
/// </summary>
public sealed record DocumentAddressSnapshot(Guid AddressId, CountryCode CountryCode, IReadOnlyDictionary<string, Guid> Values);

/// <summary>The three snapshots of a document and their classified fields, as the audit trail and the value rows name them (S5-7).</summary>
public static class DocumentSnapshots
{
    public const string PartyAddress = "partyAddress";
    public const string BillTo = "billTo";
    public const string ShipTo = "shipTo";

    public const string PartyName = "partyName";
    public const string Attention = "attention";
    public const string Line1 = "line1";
    public const string Line2 = "line2";
    public const string PostalCode = "postalCode";
    public const string City = "city";
    public const string Region = "region";

    /// <summary>The fields of one snapshot that are personal data; the address id and the country code are not.</summary>
    public static IReadOnlyList<string> AddressFields { get; } = [PartyName, Attention, Line1, Line2, PostalCode, City, Region];

    /// <summary>Every classified field of a document, such as billTo.line1.</summary>
    public static IReadOnlyList<string> ClassifiedFields { get; } = [.. new[] { PartyAddress, BillTo, ShipTo }.SelectMany(snapshot => AddressFields.Select(field => Field(snapshot, field)))];

    public static string Field(string snapshot, string field) => $"{snapshot}.{field}";
}

/// <summary>Whose name and which address a transition stores on the document; the kernel reads both, so no personal value passes through the module (S5-7).</summary>
public sealed record DocumentAddressSource(Guid PartyId, Guid AddressId);

/// <summary>
/// What a transition or a post derived for one line; null leaves the stored value. The line status is Open or Closed, for a transition of the own document and for the lines of
/// a source (S6-4); Cancelled is the status of a removed line and throws here. The price fields are for the lines of the document that is posted, and throw elsewhere.
/// </summary>
public sealed record ModuleDocumentLineDerived(Guid LineId, decimal? LineNetAmount = null, decimal? OpenQuantityBase = null, LineStatus? LineStatus = null, UnitPrice? UnitPrice = null, decimal? PriceUnitQty = null, Percent? DiscountPct = null);

/// <summary>
/// What a transition derived and stores with the new status, in the same change of the document (S5-4); null leaves the stored value. With
/// <see cref="AllSnapshots"/> the three snapshots are the whole set: one that is null empties what an earlier transition stored (S5-8).
/// </summary>
public sealed record ModuleDocumentDerived(
    string? Reason = null,
    Rate? ExchangeRate = null,
    DocumentAddressSource? PartyAddress = null,
    DocumentAddressSource? BillTo = null,
    DocumentAddressSource? ShipTo = null,
    IReadOnlyList<ModuleDocumentLineDerived>? Lines = null,
    bool AllSnapshots = false);

/// <summary>
/// The post of the command's own document (D-91, S6-3), of a type that declares the movement type Receipt. Every line that is not Cancelled has a line net amount, given here or
/// stored, of 0 or more and within the minor units of the document's currency; the kernel does not recompute it from the price. <see cref="FourEyesSetting"/> is the key
/// of the setting that asks for a second person (R-SEC-03, D-62); without one nobody is refused. <see cref="Changes"/> are the changed fields of the module's extension row, for the outbox event.
/// </summary>
public sealed record ModuleDocumentPosting(
    string DocumentType,
    Guid Id,
    long ExpectedVersion,
    string Verb,
    BusinessDate PostingDate,
    string JournalDescription,
    IReadOnlyList<ModuleDocumentLineDerived> Lines,
    ModuleSourceChange? Source = null,
    string? FourEyesSetting = null,
    IReadOnlyDictionary<string, FieldChange>? Changes = null);

/// <summary>
/// What a post or a reversal changes on the source this transaction locked (S6-3): open quantities and line statuses, one new version of the document and, with a system verb, its status. Only then does
/// it publish an event, in which <see cref="Changes"/> join. A system verb that leads to the status the source has already is a defect that throws.
/// </summary>
public sealed record ModuleSourceChange(Guid Id, IReadOnlyList<ModuleDocumentLineDerived> Lines, string? SystemVerb = null, IReadOnlyDictionary<string, FieldChange>? Changes = null);

/// <summary>
/// The reversal of the command's own posted document (D-74 as amended by D-91), of a type that declares the movement type Receipt: always the whole document. The kernel
/// finds what it posted itself, so nothing here names an amount, a line or an account. The reason has 1 to 500 characters, which the command's validator has checked. The
/// module computes the open quantities of the source, as for a post. <see cref="Changes"/> are the changed fields of the module's extension row, for the outbox event.
/// </summary>
public sealed record ModuleDocumentReversal(
    string DocumentType,
    Guid Id,
    long ExpectedVersion,
    string Verb,
    BusinessDate PostingDate,
    string Reason,
    string JournalDescription,
    ModuleSourceChange? Source = null,
    IReadOnlyDictionary<string, FieldChange>? Changes = null);

/// <summary>How a command locks a party role: Shared with other documents of the role, or Exclusive against them too, for a command that decides on what they have written (S6-5). A row that only refers to the role waits for neither.</summary>
public enum PartyRoleLock
{
    Shared,
    Exclusive,
}

/// <summary>How one document line relates to another (Phase 0 Specification, DocumentLink).</summary>
public enum DocumentLinkType
{
    Fulfils,
    Bills,
    Corrects,
    Returns,
}

/// <summary>
/// A link to create between two lines of documents of the company; the quantity is in the base unit and above zero. It goes from the line that is fulfilled, billed, returned or
/// corrected (the source's) to the line that does so: from the order line to the receipt line. The contract does not check the direction, because it does not know which type
/// fulfils which, and <see cref="IModuleDocuments.SourceLinksAsync"/> does not count a link written the other way round.
/// </summary>
public sealed record ModuleDocumentLinkInput(Guid CompanyId, Guid FromLineId, Guid ToLineId, DocumentLinkType LinkType, decimal QuantityBase, decimal? Amount = null);

/// <summary>A link from a line of the locked source, with the type and the status of the document it leads to.</summary>
public sealed record ModuleSourceLink(ModuleDocumentLink Link, string DocumentType, DocumentStatusCode Status);

/// <summary>A link as stored, with the documents its lines belong to.</summary>
public sealed record ModuleDocumentLink(Guid Id, Guid CompanyId, Guid FromDocumentId, Guid FromLineId, Guid ToDocumentId, Guid ToLineId, DocumentLinkType LinkType, decimal QuantityBase, decimal? Amount);

/// <summary>
/// The document contract for modules (C-8, Phase 1 Specification, part 1, section 12.1; milestone 3 step 1, P31-6): the only way a
/// process module creates, changes, locks and reads the kernel document behind its own document types. The kernel writes the
/// document, its lines, their audit events (R-AUD-01) and the one outbox event the registry names (D-44), as its own role; the module
/// writes and audits its extension rows itself, as its role, in the same transaction (D-41, I-14). Every call hands the connection
/// back as themis_app (RR-62).
/// <para>
/// A call takes its place in the lock order (R-LED-08), and a call out of that order is a defect that throws: first the command's own
/// existing document (<see cref="LockOwnAsync"/>, or the first <see cref="ReplaceDraftAsync"/> or transition of it; class 1), then one source
/// document with its lines (<see cref="LockSourceAsync"/>; class 1a), then the company (<see cref="LockCompanyAsync"/>; class 1b), the party role
/// (<see cref="LockPartyRoleAsync"/>) and the item units (<see cref="LockItemUnitsAsync"/>), then a document it creates (<see cref="CreateAsync"/>), whose number, for a type numbered on
/// create, is the last lock. A command takes only the locks it needs, each at most once, and the role only after its company. The document it has
/// locked as its own may be changed after the later locks, until it creates, posts or reverses a document. <see cref="PostAsync"/> or <see cref="ReverseAsync"/> comes last: the posting service takes the cost states, the balances,
/// the accounts and the number series (D-91, S6-5), and no lock of this contract and no further change of the document follows it. A created document holds no lock another transaction can wait on, so a command that creates its document
/// from a source locks the source first. The order is kept per transaction, for the calls of this contract only.
/// </para>
/// <para>
/// A type that is not declared by a module, a transition into Posted or Reversed (which only <see cref="PostAsync"/>, <see cref="ReverseAsync"/> and the posting service make) and a system verb
/// outside <see cref="SystemTransitionAsync"/> are defects too: an exception, a 500, and nothing is kept. Not checked: that the type is the
/// calling module's own, and that the verb is the one of the command that runs.
/// </para>
/// </summary>
/// <remarks>
/// extensionChanges are the changed fields of the module's extension row; they join the header's in the outbox event, whose own fields win. A
/// field the module registered as classified (<see cref="ModuleClassifiedFields"/>) is a defect there and throws: no event carries personal data (D-66).
/// </remarks>
public interface IModuleDocuments
{
    /// <summary>
    /// A Draft of a module's type, created by <paramref name="verb"/> from no status (R-DOC-01, C-17), under the checks of a kernel draft: an
    /// Active company, the line limit, and Active items and warehouses of the company. A type numbered on create gets its number (R-DOC-08).
    /// </summary>
    Task<Result<ModuleDocument>> CreateAsync(ICommandContext context, string documentType, string verb, ModuleDocumentHeader header, IReadOnlyList<ModuleDocumentLineInput> lines, IReadOnlyDictionary<string, FieldChange>? extensionChanges, CancellationToken cancellationToken);

    /// <summary>
    /// The command's own Draft replaced as a whole by the type's UPDATE (R-DOC-02), under its versioned update (R-API-02). The company, the currency
    /// and the party role do not change: another one is a defect that throws, and an empty currency or party role keeps the stored one. A line that
    /// changes loses the line net amount and the open quantity an earlier transition derived.
    /// </summary>
    Task<Result<ModuleDocument>> ReplaceDraftAsync(ICommandContext context, string documentType, Guid id, long expectedVersion, ModuleDocumentHeader header, IReadOnlyList<ModuleDocumentLineInput> lines, IReadOnlyDictionary<string, FieldChange>? extensionChanges, CancellationToken cancellationToken);

    /// <summary>A declared transition of the command's own document (R-DOC-01), under its versioned update (R-API-02).</summary>
    Task<Result<ModuleDocument>> TransitionAsync(ICommandContext context, string documentType, Guid id, string verb, long expectedVersion, IReadOnlyDictionary<string, FieldChange>? extensionChanges, CancellationToken cancellationToken);

    /// <summary>
    /// The same with what the transition derived (S5-4): the status, the reason, the exchange rate, the snapshots and the line fields are one change of
    /// the document. The kernel reads the names and addresses at this moment and stores the values as rows the document refers to (S5-7); nothing is
    /// stored for the name of an anonymised party or the fields of an anonymised address. A line that is not one of the document's, or an address
    /// that is not the party's, is a defect that throws. An open quantity that is the line's own base quantity, and finer than the item's present base
    /// unit allows, is refused (422, R-INV-02): the base unit changed after the line was written.
    /// </summary>
    Task<Result<ModuleDocument>> TransitionAsync(ICommandContext context, string documentType, Guid id, string verb, long expectedVersion, ModuleDocumentDerived derived, IReadOnlyDictionary<string, FieldChange>? extensionChanges, CancellationToken cancellationToken);

    /// <summary>
    /// Locks the command's own existing document before the locks that come after it, and reads it (class 1, D-90). A second command on the document waits
    /// here. 404 when it does not exist, 412 when it is not at the version (R-API-02); the change itself is still a versioned update.
    /// </summary>
    Task<Result<ModuleDocument>> LockOwnAsync(ICommandContext context, string documentType, Guid id, long expectedVersion, CancellationToken cancellationToken);

    /// <summary>
    /// Posts the command's own document (D-91, S6-3): the stock and journal entries of its lines by the posting service (R-LED-05, E-14), the document with its number, dates and costs, and the
    /// change of its source, each written once. The command holds the document (<see cref="LockOwnAsync"/>), its company, its party role and, when it changes one, the
    /// source, which is of the same company; else the call is a defect that throws. Refusals are those of the transition, the version (412), the four-eyes rule and the posting service.
    /// </summary>
    Task<Result<ModuleDocument>> PostAsync(ICommandContext context, ModuleDocumentPosting posting, CancellationToken cancellationToken);

    /// <summary>
    /// Reverses the command's own document (D-91): the posting service writes the opposite entries by the mirror rule, the accrual exactly and the stock as far as it allows (R-LED-01,
    /// R-LED-05), the document becomes Reversed with its reason, date and user, and the source is changed, each written once; number and lines stay. The command holds the document
    /// (<see cref="LockOwnAsync"/>), its company and, when it changes one, the source, which is of the same company; else the call is a defect that throws. It needs no lock on the party
    /// role. Refusals are those of the transition, the version (412), a date before the original's (R-LED-04) and the posting service.
    /// </summary>
    Task<Result<ModuleDocument>> ReverseAsync(ICommandContext context, ModuleDocumentReversal reversal, CancellationToken cancellationToken);

    /// <summary>Locks the company row, shared, and reads the company after the lock (class 1b, RR-67): its status does not change until the command ends. An unknown company is a 400.</summary>
    Task<Result<CompanyInfo>> LockCompanyAsync(ICommandContext context, Guid companyId, CancellationToken cancellationToken);

    /// <summary>
    /// Locks the party role, shared unless <paramref name="mode"/> says otherwise, after the company of this transaction, and reads it after the lock. A role that does not exist, or is of another
    /// company or of another role type than the document type's, is a 400. Its status is the caller's to judge.
    /// </summary>
    Task<Result<PartyRoleView>> LockPartyRoleAsync(ICommandContext context, string documentType, Guid partyRoleId, CancellationToken cancellationToken, PartyRoleLock mode = PartyRoleLock.Shared);

    /// <summary>Locks the item units, shared and in id order, and returns them as locked: no factor changes until the command ends (R-UOM-01). A unit that does not exist is left out.</summary>
    Task<IReadOnlyList<ItemUnitView>> LockItemUnitsAsync(ICommandContext context, IReadOnlyCollection<Guid> itemUnitIds, CancellationToken cancellationToken);

    /// <summary>
    /// Locks the source document's row and then <paramref name="lineIds"/> of it in id order (class 1a), and reads both after the locks. Once in a
    /// transaction. The status is the caller's to judge. An unknown source, or a line that is not an Open line of it, is a 400; with
    /// <paramref name="anyLineStatus"/> a Closed line is locked and returned too, and only a Cancelled one is refused.
    /// </summary>
    Task<Result<ModuleDocument>> LockSourceAsync(ICommandContext context, string documentType, Guid id, IReadOnlyCollection<Guid> lineIds, CancellationToken cancellationToken, bool anyLineStatus = false);

    /// <summary>
    /// A system transition of the source this transaction locked with success, by a verb of <see cref="DocumentTypes.IsSystemVerb"/>, which no command and no
    /// permission carries. Its audit and outbox events name the running command and its user; the document's version advances.
    /// </summary>
    Task<Result<ModuleDocument>> SystemTransitionAsync(ICommandContext context, Guid id, string verb, IReadOnlyDictionary<string, FieldChange>? extensionChanges, CancellationToken cancellationToken);

    /// <summary>The document with its lines, without a lock, for a query, a scope or an early check; null when no document of the type is visible (D-79).</summary>
    Task<ModuleDocument?> FindAsync(IUnitOfWork unitOfWork, string documentType, Guid id, CancellationToken cancellationToken);

    /// <summary>
    /// The documents of the type in one company, in id order, without a lock: those after <paramref name="after"/>, in one of
    /// <paramref name="statuses"/> and of <paramref name="partyRoleId"/> when given. A page holds 1 to 200 rows, 100 when left out; else 400.
    /// </summary>
    Task<Result<ModuleDocumentPage>> ListAsync(IUnitOfWork unitOfWork, string documentType, Guid companyId, IReadOnlyCollection<DocumentStatusCode>? statuses, Guid? partyRoleId, Guid? after, int? limit, CancellationToken cancellationToken);

    /// <summary>
    /// Links two lines (Phase 0 Specification, DocumentLink), with an audit event. Both documents are ones this transaction created, locked as its own or
    /// locked as its source; else the call is a defect that throws. A line that does not exist in the company is a 400. A link is never changed or deleted.
    /// </summary>
    Task<Result<ModuleDocumentLink>> CreateLinkAsync(ICommandContext context, ModuleDocumentLinkInput link, CancellationToken cancellationToken);

    /// <summary>The links from and to the lines of a document, without a lock, in id order.</summary>
    Task<IReadOnlyList<ModuleDocumentLink>> LinksAsync(IUnitOfWork unitOfWork, Guid documentId, CancellationToken cancellationToken);

    /// <summary>
    /// The links from the lines of the source this transaction locked with success, in id order, with the status of each document they lead to. A Posted document's status is final for the
    /// command, because a command that posts or reverses it holds the source first; a Draft one can still be discarded meanwhile. A source that is not held is a defect that throws.
    /// </summary>
    Task<IReadOnlyList<ModuleSourceLink>> SourceLinksAsync(ICommandContext context, Guid sourceId, CancellationToken cancellationToken);

    /// <summary>The statuses of those of the ids that are documents of the type, in one statement without a lock; an id that is not one, or is not visible (D-79), is left out.</summary>
    Task<IReadOnlyDictionary<Guid, DocumentStatusCode>> StatusesAsync(IUnitOfWork unitOfWork, string documentType, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    /// <summary>
    /// Stores classified values of the module's own row of a document (S5-7, D-73) and returns the id of each value's row, which the module keeps in
    /// place of the value; a null value gets none. The document is one this transaction created or locked as its own, and the entity type
    /// and its fields are registered for the document's type (<see cref="ModuleClassifiedFields"/>); else the call is a defect that throws.
    /// </summary>
    Task<IReadOnlyDictionary<string, Guid>> StoreValuesAsync(ICommandContext context, string documentType, Guid documentId, string entityType, IReadOnlyDictionary<string, string?> values, CancellationToken cancellationToken);

    /// <summary>
    /// The values behind the references of one document, for a query that has read the document under its own READ permission (S5-7): the value, or
    /// Erased; an id that is not a value of this document is left out, and so is every id when the document is not visible in the company of the unit
    /// of work (D-79). A reference of one of the document's audit events is left out too: the audit trail has a permission of its own. Not
    /// checked, because the contract cannot: that the caller did check its permission.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, PersonalDataResolution>> ReadValuesAsync(IUnitOfWork unitOfWork, Guid documentId, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);
}
