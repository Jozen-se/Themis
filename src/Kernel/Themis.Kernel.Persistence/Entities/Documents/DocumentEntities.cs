using Themis.Kernel.Persistence.Entities.Organisation;

namespace Themis.Kernel.Persistence.Entities.Documents;

/// <summary>Phase 0 Specification, DocumentType: the table-driven registry (D-40), system-owned, written by Themis.Migrator from the catalogue in code.</summary>
internal sealed class DocumentType : MasterDataRow
{
    public required string Code { get; set; }

    public required string NumberAssigned { get; set; }

    public required bool Gapless { get; set; }

    public required bool PostsInventory { get; set; }

    public required bool PostsGeneralLedger { get; set; }

    public string? PartyRole { get; set; }

    /// <summary>The movement types a posting of the type may write (D-91, S6-3); empty on a type that posts no inventory.</summary>
    public string[] MovementTypes { get; set; } = [];
}

/// <summary>One status a document of the type may have (C-17); system-owned like the type. A document and both ends of a transition reference it.</summary>
internal sealed class DocumentTypeStatus : MasterDataRow
{
    public required string DocumentType { get; set; }

    public required string Status { get; set; }

    /// <summary>A document in this status still has something to come (D-90, S5-9): the DEACTIVATE guards read it from release 5-4.</summary>
    public bool Open { get; set; }
}

/// <summary>One transition of a document type's state machine (R-DOC-01) with the name of the event it writes (D-44); system-owned like the type.</summary>
internal sealed class DocumentTransition : MasterDataRow
{
    public required string DocumentType { get; set; }

    public required string Command { get; set; }

    /// <summary>Null when the command creates the document (C-17); the kernel's own types keep the Draft their CREATE rows have.</summary>
    public string? FromStatus { get; set; }

    public required string ToStatus { get; set; }

    public required string EventName { get; set; }
}

/// <summary>Phase 0 Specification, Document: the shared header of every document type; milestone 1 step 7 holds the columns the brief names.</summary>
internal sealed class Document : MasterDataRow
{
    public required Guid CompanyId { get; set; }

    public required string DocumentType { get; set; }

    public required string Status { get; set; }

    /// <summary>Empty until the type's assignment point; unique per company and type once assigned.</summary>
    public string? DocumentNumber { get; set; }

    /// <summary>The document id as text, stored at CREATE and never changed (R-DOC-04).</summary>
    public required string DraftReference { get; set; }

    public required DateOnly DocumentDate { get; set; }

    public DateOnly? PostingDate { get; set; }

    public required string Currency { get; set; }

    public Guid? WarehouseId { get; set; }

    public string? ExternalReference { get; set; }

    public DateTimeOffset? PostedAt { get; set; }

    public Guid? PostedBy { get; set; }

    /// <summary>The reason given to REVERSE (D-74); later cancel and close-short commands use it too, so it is not tied to Reversed.</summary>
    public string? Reason { get; set; }

    /// <summary>Set with ReversedBy and ReversalPostingDate by REVERSE, and only in status Reversed (D-74).</summary>
    public DateTimeOffset? ReversedAt { get; set; }

    public Guid? ReversedBy { get; set; }

    public DateOnly? ReversalPostingDate { get; set; }

    /// <summary>The supplier or customer role of a module's document, of the document's company (C-22, D-90).</summary>
    public Guid? PartyRoleId { get; set; }

    public decimal? ExchangeRate { get; set; }

    /// <summary>The address id and country code in plain text, every other field a reference to a PersonalDataValue row (D-73, C-18); so the next two.</summary>
    public string? BillToSnapshot { get; set; }

    public string? ShipToSnapshot { get; set; }

    public string? PartyAddressSnapshot { get; set; }
}

/// <summary>Phase 0 Specification, DocumentLine: the company is stored and tied to the document's by a composite foreign key (Company scope convention).</summary>
internal sealed class DocumentLine : MasterDataRow
{
    public required Guid CompanyId { get; set; }

    public required Guid DocumentId { get; set; }

    public required int LineNumber { get; set; }

    public required string LineType { get; set; }

    public Guid? ItemId { get; set; }

    public required string Description { get; set; }

    public decimal? Quantity { get; set; }

    public string? UnitCode { get; set; }

    public decimal? QuantityBase { get; set; }

    public Guid? WarehouseId { get; set; }

    /// <summary>The lot of the line's item, on a stock line of a lot-tracked item (D-76, P12-1).</summary>
    public Guid? LotId { get; set; }

    public string? StockStatus { get; set; }

    /// <summary>The status the stock enters, on a line of STOCK_STATUS_CHANGE only (D-75, P10-1).</summary>
    public string? ToStockStatus { get; set; }

    public decimal? EnteredUnitCost { get; set; }

    public decimal? UnitCost { get; set; }

    public decimal? CostAmount { get; set; }

    /// <summary>The account of a line of type Account, and only of one (D-75, P11-1).</summary>
    public Guid? AccountId { get; set; }

    /// <summary>The signed amount of a line of type Account, debit positive (D-15, P11-1).</summary>
    public decimal? Amount { get; set; }

    public required string LineStatus { get; set; }

    /// <summary>The price for PriceUnitQty of the line's unit, in the document's currency (C-22); set by a module's document only, as the next four.</summary>
    public decimal? UnitPrice { get; set; }

    public decimal? PriceUnitQty { get; set; }

    public decimal? DiscountPct { get; set; }

    /// <summary>Derived by a transition of the document, as OpenQuantityBase (D-90).</summary>
    public decimal? LineNetAmount { get; set; }

    public decimal? OpenQuantityBase { get; set; }
}

/// <summary>Phase 0 Specification, DocumentLink: a quantity, in the base unit, that one document line takes from another.</summary>
internal sealed class DocumentLink : MasterDataRow
{
    public required Guid CompanyId { get; set; }

    /// <summary>The line the link starts from, such as the order line that a receipt line fulfils.</summary>
    public required Guid FromLineId { get; set; }

    public required Guid ToLineId { get; set; }

    public required string LinkType { get; set; }

    public required decimal QuantityBase { get; set; }

    public decimal? Amount { get; set; }
}

/// <summary>Phase 0 Specification, type-specific header extension of INVENTORY_ADJUSTMENT (D-16, D-39): one row per document, keyed by the document id.</summary>
internal sealed class InventoryAdjustment : MasterDataRow
{
    public required Guid CompanyId { get; set; }

    public string? ReasonCode { get; set; }
}

/// <summary>Phase 0 Specification, type-specific header extension of STOCK_STATUS_CHANGE (D-16, D-39, D-75): one row per document, keyed by the document id.</summary>
internal sealed class StockStatusChange : MasterDataRow
{
    public required Guid CompanyId { get; set; }

    public string? ReasonCode { get; set; }
}

/// <summary>Phase 0 Specification, type-specific header extension of MANUAL_JOURNAL (D-16, D-39, D-75): one row per document, keyed by the document id.</summary>
internal sealed class ManualJournal : MasterDataRow
{
    public required Guid CompanyId { get; set; }

    public required string Description { get; set; }
}

/// <summary>Phase 0 Specification, NumberSeries: the locked row every number is taken from (R-DOC-07).</summary>
internal sealed class NumberSeries : MasterDataRow
{
    /// <summary>Empty for an installation-level series such as PARTY (Specification, NumberSeries; milestone 2 step 3, D-64).</summary>
    public required Guid? CompanyId { get; set; }

    public required string DocumentType { get; set; }

    public required string Scope { get; set; }

    public Guid? FiscalYearId { get; set; }

    public string? Prefix { get; set; }

    /// <summary>Milestone 2 step 6: the prefix with the token {fiscal_year}, required for a PerFiscalYear series and empty otherwise; CREATE_YEAR copies it.</summary>
    public string? PrefixTemplate { get; set; }

    public required int Padding { get; set; }

    public required long NextNumber { get; set; }

    public required bool Gapless { get; set; }

    /// <summary>The registry's gapless flag for the type, tied to it by a composite foreign key, so the check "gapless cannot be switched off where the type requires it" holds in the database.</summary>
    public required bool TypeRequiresGapless { get; set; }
}

/// <summary>Phase 0 Specification, Attachment (milestone 3 step 4; D-89, R-ATT-01): the metadata of a stored file. It has the created fields and no version or updated fields: after the insert only the bind sets owner_id, bound_at and bound_by, once, which a trigger holds.</summary>
internal sealed class Attachment
{
    public required Guid Id { get; init; }

    public required string OwnerType { get; init; }

    /// <summary>Empty until a command of the owner binds the attachment.</summary>
    public Guid? OwnerId { get; set; }

    /// <summary>Empty for an attachment of an installation-wide owner such as a lot (D-79).</summary>
    public Guid? CompanyId { get; init; }

    /// <summary>Classified as personal data (D-66).</summary>
    public required string FileName { get; init; }

    public required string MediaType { get; init; }

    public required long SizeBytes { get; init; }

    public required string Sha256 { get; init; }

    /// <summary>Where the content store keeps the bytes; never shown.</summary>
    public required string StorageKey { get; init; }

    public required string Classification { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public required Guid CreatedBy { get; init; }

    public DateTimeOffset? BoundAt { get; set; }

    public Guid? BoundBy { get; set; }
}

/// <summary>The bytes of an attachment in the PostgreSQL content store (D-89), with the attachment's company; insert-only, which a trigger holds (D-60, R-ATT-01).</summary>
internal sealed class AttachmentContentRow
{
    public required Guid AttachmentId { get; init; }

    public Guid? CompanyId { get; init; }

    public required byte[] Content { get; init; }
}
