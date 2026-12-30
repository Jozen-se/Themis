using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Contracts.Documents;

/// <summary>The header of a module's draft. The kernel sets the rest: the currency is the company's base currency, the draft reference the document id.</summary>
public sealed record ModuleDocumentHeader(Guid CompanyId, BusinessDate DocumentDate, BusinessDate? PostingDate = null, Guid? WarehouseId = null, string? ExternalReference = null);

/// <summary>
/// A line of a module's draft, matched by its number when a draft is replaced. Without a warehouse it takes the header's. A negative quantity
/// is accepted, as it is on an inventory adjustment; a document type that has none refuses it in the module.
/// </summary>
public sealed record ModuleDocumentLineInput(int LineNumber, Guid ItemId, decimal Quantity, StockStatus StockStatus, Guid? WarehouseId = null, Guid? LotId = null);

/// <summary>A document of a module's type as stored, with its lines in number order; a Cancelled line is left out, as it is from a kernel draft.</summary>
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
    IReadOnlyList<ModuleDocumentLine> Lines);

/// <summary>A line of a <see cref="ModuleDocument"/>.</summary>
public sealed record ModuleDocumentLine(Guid Id, int LineNumber, LineStatus LineStatus, Guid ItemId, string Description, decimal Quantity, UnitCode UnitCode, decimal QuantityBase, Guid WarehouseId, StockStatus StockStatus, Guid? LotId, long Version);

/// <summary>
/// The document contract for modules (C-8, Phase 1 Specification, part 1, section 12.1; milestone 3 step 1, P31-6): the only way a
/// process module creates, changes, locks and reads the kernel document behind its own document types. The kernel writes the
/// document, its lines, their audit events (R-AUD-01) and the one outbox event the registry names (D-44), as its own role; the module
/// writes and audits its extension rows itself, as its role, in the same transaction (D-41, I-14). Every call hands the connection
/// back as themis_app (RR-62).
/// <para>
/// A call takes its place in the lock order (R-LED-08), and a call out of that order is a defect that throws: first the command's own
/// existing document (<see cref="ReplaceDraftAsync"/>, <see cref="TransitionAsync"/>; class 1), then one source document with its lines
/// (<see cref="LockSourceAsync"/>; class 1a), then a document it creates (<see cref="CreateAsync"/>), whose number, for a type numbered on
/// create, is the last lock. A created document holds no lock another transaction can wait on, so a command that creates its document
/// from a source locks the source first. The order is kept per transaction, for the calls of this contract only.
/// </para>
/// <para>
/// A type that is not declared by a module, a transition into Posted or Reversed (which belongs to the posting service) and a system verb
/// outside <see cref="SystemTransitionAsync"/> are defects too: an exception, a 500, and nothing is kept. Not checked: that the type is the
/// calling module's own, and that the verb is the one of the command that runs.
/// </para>
/// </summary>
/// <remarks>
/// extensionChanges are the changed fields of the module's extension row; they join the header's in the outbox event, whose own fields win.
/// </remarks>
public interface IModuleDocuments
{
    /// <summary>
    /// A Draft of a module's type, created by <paramref name="verb"/> from no status (R-DOC-01, C-17), under the checks of a kernel draft: an
    /// Active company, the line limit, and Active items and warehouses of the company. A type numbered on create gets its number (R-DOC-08).
    /// </summary>
    Task<Result<ModuleDocument>> CreateAsync(ICommandContext context, string documentType, string verb, ModuleDocumentHeader header, IReadOnlyList<ModuleDocumentLineInput> lines, IReadOnlyDictionary<string, FieldChange>? extensionChanges, CancellationToken cancellationToken);

    /// <summary>The command's own Draft replaced as a whole by the type's UPDATE (R-DOC-02), under its versioned update (R-API-02); the company does not change.</summary>
    Task<Result<ModuleDocument>> ReplaceDraftAsync(ICommandContext context, string documentType, Guid id, long expectedVersion, ModuleDocumentHeader header, IReadOnlyList<ModuleDocumentLineInput> lines, IReadOnlyDictionary<string, FieldChange>? extensionChanges, CancellationToken cancellationToken);

    /// <summary>A declared transition of the command's own document (R-DOC-01), under its versioned update (R-API-02).</summary>
    Task<Result<ModuleDocument>> TransitionAsync(ICommandContext context, string documentType, Guid id, string verb, long expectedVersion, IReadOnlyDictionary<string, FieldChange>? extensionChanges, CancellationToken cancellationToken);

    /// <summary>
    /// Locks the source document's row and then <paramref name="lineIds"/> of it in id order (class 1a), and reads both after the locks. Once in a
    /// transaction. The status is the caller's to judge. An unknown source, or a line that is not an Open line of it, is a 400.
    /// </summary>
    Task<Result<ModuleDocument>> LockSourceAsync(ICommandContext context, string documentType, Guid id, IReadOnlyCollection<Guid> lineIds, CancellationToken cancellationToken);

    /// <summary>
    /// A system transition of the source this transaction locked with success, by a verb of <see cref="DocumentTypes.IsSystemVerb"/>, which no command and no
    /// permission carries. Its audit and outbox events name the running command and its user; the document's version advances.
    /// </summary>
    Task<Result<ModuleDocument>> SystemTransitionAsync(ICommandContext context, Guid id, string verb, IReadOnlyDictionary<string, FieldChange>? extensionChanges, CancellationToken cancellationToken);

    /// <summary>The document with its lines, without a lock, for a query, a scope or an early check; null when no document of the type is visible (D-79).</summary>
    Task<ModuleDocument?> FindAsync(IUnitOfWork unitOfWork, string documentType, Guid id, CancellationToken cancellationToken);
}
