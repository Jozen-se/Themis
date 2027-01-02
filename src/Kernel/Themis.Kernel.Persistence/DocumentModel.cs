using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Themis.Kernel.Persistence.Entities.Documents;
using Themis.Kernel.Persistence.Entities.MasterData;
using Themis.Kernel.Persistence.Entities.Organisation;
using Themis.Kernel.Persistence.Entities.Posting;

namespace Themis.Kernel.Persistence;

/// <summary>
/// Maps the document framework of milestone 1 step 7 (Phase 0 Specification, Document framework entities; D-39,
/// D-40) to schema "kernel": the registry tables document_type and document_transition (system-owned, SELECT only
/// for the kernel role), document and document_line with their company scope enforced by composite foreign keys
/// (warehouse, the line's document, the line's item through its ItemCompany row, D-43), the INVENTORY_ADJUSTMENT,
/// STOCK_STATUS_CHANGE and MANUAL_JOURNAL extensions, and number_series with the Specification's rules as constraints: the fiscal year exactly when the
/// scope is PerFiscalYear and of the series' company, one series per company, type and fiscal year, gapless where
/// the type requires it (through the stored type_requires_gapless and its composite foreign key to the registry),
/// JOURNAL_ENTRY series always gapless and PerFiscalYear. Since milestone 3 step 4 also attachment and attachment_content (D-89, R-ATT-01).
/// </summary>
internal static class DocumentModel
{
    private const int CodeLength = 40;
    private const int NameLength = 200;

    /// <summary>Numbering is the one place a document type's gapless flag is read in the database, so the registry keeps the pair as an alternate key.</summary>
    public const string DocumentTypeGaplessKey = "ak_document_type_code_gapless";

    /// <summary>The statuses of a type (C-17): the target of the foreign keys of a document and of both ends of a transition.</summary>
    public const string DocumentTypeStatusKey = "ak_document_type_status_type_status";

    public static void Configure(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<DocumentType>(entity =>
        {
            Common(entity, "document_type");
            entity.Property(e => e.Code).HasColumnName("code").HasMaxLength(CodeLength);
            entity.Property(e => e.NumberAssigned).HasColumnName("number_assigned").HasMaxLength(20);
            entity.Property(e => e.Gapless).HasColumnName("gapless");
            entity.Property(e => e.PostsInventory).HasColumnName("posts_inventory");
            entity.Property(e => e.PostsGeneralLedger).HasColumnName("posts_general_ledger");
            entity.Property(e => e.PartyRole).HasColumnName("party_role").HasMaxLength(CodeLength);
            entity.Property(e => e.MovementTypes).HasColumnName("movement_types").HasColumnType("character varying(20)[]").HasDefaultValueSql("'{}'::character varying[]");
            entity.HasAlternateKey(e => e.Code).HasName("ak_document_type_code");
            entity.HasAlternateKey(e => new { e.Code, e.Gapless }).HasName(DocumentTypeGaplessKey);
            entity.ToTable(table =>
            {
                table.HasCheckConstraint("ck_document_type_number_assigned", "number_assigned IN ('OnCreate', 'OnPost', 'NumberingOnly')");
                // Specification, DocumentType: a numbering-only row has no documents, so it posts nothing and names no party role.
                table.HasCheckConstraint("ck_document_type_numbering_only", "number_assigned <> 'NumberingOnly' OR (posts_inventory = false AND posts_general_ledger = false AND party_role IS NULL)");
                // D-91 (S6-3): the declared movement types are those an inventory entry can have, and only a type that posts inventory has any.
                table.HasCheckConstraint("ck_document_type_movement_types", $"movement_types <@ ARRAY[{LedgerModel.MovementTypeList}]::character varying[] AND (cardinality(movement_types) = 0 OR posts_inventory)");
            });
        });

        modelBuilder.Entity<DocumentTypeStatus>(entity =>
        {
            Common(entity, "document_type_status");
            entity.Property(e => e.DocumentType).HasColumnName("document_type").HasMaxLength(CodeLength);
            entity.Property(e => e.Status).HasColumnName("status").HasMaxLength(20);
            entity.Property(e => e.Open).HasColumnName("open").HasDefaultValue(false);
            // R-DOC-01, C-17: the pair is what a document and both ends of a transition reference, so the database refuses a status the type does not have.
            entity.HasAlternateKey(e => new { e.DocumentType, e.Status }).HasName(DocumentTypeStatusKey);
            entity.HasOne<DocumentType>().WithMany().HasForeignKey(e => e.DocumentType).HasPrincipalKey(t => t.Code).HasConstraintName("fk_document_type_status_type").OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<DocumentTransition>(entity =>
        {
            Common(entity, "document_transition");
            entity.Property(e => e.DocumentType).HasColumnName("document_type").HasMaxLength(CodeLength);
            entity.Property(e => e.Command).HasColumnName("command").HasMaxLength(CodeLength);
            entity.Property(e => e.FromStatus).HasColumnName("from_status").HasMaxLength(20);
            entity.Property(e => e.ToStatus).HasColumnName("to_status").HasMaxLength(20);
            entity.Property(e => e.EventName).HasColumnName("event_name").HasMaxLength(81);
            // R-DOC-01: one row per type, command and from-status; the engine allows only what is listed. A command that creates a document has no from-status (C-17), which counts as one value here.
            entity.HasIndex(e => new { e.DocumentType, e.Command, e.FromStatus }).IsUnique().AreNullsDistinct(false).HasDatabaseName("ux_document_transition_type_command_from");
            entity.HasOne<DocumentType>().WithMany().HasForeignKey(e => e.DocumentType).HasPrincipalKey(t => t.Code).HasConstraintName("fk_document_transition_type").OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<DocumentTypeStatus>().WithMany().HasForeignKey(e => new { e.DocumentType, e.FromStatus }).HasPrincipalKey(s => new { s.DocumentType, s.Status }).HasConstraintName("fk_document_transition_from_status").OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<DocumentTypeStatus>().WithMany().HasForeignKey(e => new { e.DocumentType, e.ToStatus }).HasPrincipalKey(s => new { s.DocumentType, s.Status }).HasConstraintName("fk_document_transition_to_status").OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<Document>(entity =>
        {
            Common(entity, "document");
            entity.Property(e => e.CompanyId).HasColumnName("company_id");
            entity.Property(e => e.DocumentType).HasColumnName("document_type").HasMaxLength(CodeLength);
            entity.Property(e => e.Status).HasColumnName("status").HasMaxLength(20);
            entity.Property(e => e.DocumentNumber).HasColumnName("document_number").HasMaxLength(CodeLength);
            entity.Property(e => e.DraftReference).HasColumnName("draft_reference").HasMaxLength(CodeLength);
            entity.Property(e => e.DocumentDate).HasColumnName("document_date");
            entity.Property(e => e.PostingDate).HasColumnName("posting_date");
            entity.Property(e => e.Currency).HasColumnName("currency").HasMaxLength(3);
            entity.Property(e => e.WarehouseId).HasColumnName("warehouse_id");
            entity.Property(e => e.ExternalReference).HasColumnName("external_reference").HasMaxLength(NameLength);
            entity.Property(e => e.PostedAt).HasColumnName("posted_at");
            entity.Property(e => e.PostedBy).HasColumnName("posted_by");
            entity.Property(e => e.Reason).HasColumnName("reason");
            entity.Property(e => e.ReversedAt).HasColumnName("reversed_at");
            entity.Property(e => e.ReversedBy).HasColumnName("reversed_by");
            entity.Property(e => e.ReversalPostingDate).HasColumnName("reversal_posting_date");
            // Milestone 3 step 5 (D-90, C-22): empty on every document of the kernel's own types. The snapshots hold references to personal data values, never a value (D-73).
            entity.Property(e => e.PartyRoleId).HasColumnName("party_role_id");
            entity.Property(e => e.ExchangeRate).HasColumnName("exchange_rate").HasColumnType("numeric(20,10)");
            entity.Property(e => e.BillToSnapshot).HasColumnName("bill_to_snapshot").HasColumnType("jsonb");
            entity.Property(e => e.ShipToSnapshot).HasColumnName("ship_to_snapshot").HasColumnType("jsonb");
            entity.Property(e => e.PartyAddressSnapshot).HasColumnName("party_address_snapshot").HasColumnType("jsonb");
            // Company scope: (id, company_id) is the target of the line's and the extension's composite foreign keys.
            entity.HasAlternateKey(e => new { e.Id, e.CompanyId }).HasName("ak_document_id_company_id");
            // Specification, Document: the number is unique per company and type once assigned.
            entity.HasIndex(e => new { e.CompanyId, e.DocumentType, e.DocumentNumber }).IsUnique().HasDatabaseName("ux_document_company_type_number").HasFilter("document_number IS NOT NULL");
            entity.HasIndex(e => new { e.CompanyId, e.DocumentType, e.Status }).HasDatabaseName("ix_document_company_type_status");
            entity.HasOne<Company>().WithMany().HasForeignKey(e => e.CompanyId).HasConstraintName("fk_document_company").OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<DocumentType>().WithMany().HasForeignKey(e => e.DocumentType).HasPrincipalKey(t => t.Code).HasConstraintName("fk_document_type").OnDelete(DeleteBehavior.Restrict);
            // R-DOC-01, C-17: the status is one the document's own type declares.
            entity.HasOne<DocumentTypeStatus>().WithMany().HasForeignKey(e => new { e.DocumentType, e.Status }).HasPrincipalKey(s => new { s.DocumentType, s.Status }).HasConstraintName("fk_document_type_status").OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Currency>().WithMany().HasForeignKey(e => e.Currency).HasPrincipalKey(c => c.Code).HasConstraintName("fk_document_currency").OnDelete(DeleteBehavior.Restrict);
            // Company scope: the header's default warehouse belongs to the document's company.
            entity.HasOne<Warehouse>().WithMany().HasForeignKey(e => new { e.WarehouseId, e.CompanyId }).HasPrincipalKey(w => new { w.Id, w.CompanyId })
                .HasConstraintName("fk_document_warehouse_company").OnDelete(DeleteBehavior.Restrict);
            // Company scope: the party role is one of the document's company (C-22).
            entity.HasOne<PartyRole>().WithMany().HasForeignKey(e => new { e.PartyRoleId, e.CompanyId }).HasPrincipalKey(r => new { r.Id, r.CompanyId })
                .HasConstraintName("fk_document_party_role_company").OnDelete(DeleteBehavior.Restrict);
            entity.ToTable(table =>
            {
                // D-77: no date is one of PostgreSQL's infinities, which the first and last calendar day would be stored as (RT-01).
                table.HasCheckConstraint("ck_document_dates_finite", "isfinite(document_date) AND (posting_date IS NULL OR isfinite(posting_date)) AND (reversal_posting_date IS NULL OR isfinite(reversal_posting_date))");
                // D-74 (P9-1): the three reversal fields are set together, exactly in status Reversed; reason is not part of it, since other commands will set it.
                table.HasCheckConstraint("ck_document_reversal", "(status = 'Reversed') = (reversed_at IS NOT NULL) AND (status = 'Reversed') = (reversed_by IS NOT NULL) AND (status = 'Reversed') = (reversal_posting_date IS NOT NULL)");
                table.HasCheckConstraint("ck_document_exchange_rate", "exchange_rate IS NULL OR exchange_rate > 0");
                table.HasCheckConstraint("ck_document_snapshots", "(bill_to_snapshot IS NULL OR jsonb_typeof(bill_to_snapshot) = 'object') AND (ship_to_snapshot IS NULL OR jsonb_typeof(ship_to_snapshot) = 'object') AND (party_address_snapshot IS NULL OR jsonb_typeof(party_address_snapshot) = 'object')");
            });
        });

        modelBuilder.Entity<DocumentLine>(entity =>
        {
            Common(entity, "document_line");
            entity.Property(e => e.CompanyId).HasColumnName("company_id");
            entity.Property(e => e.DocumentId).HasColumnName("document_id");
            entity.Property(e => e.LineNumber).HasColumnName("line_number");
            entity.Property(e => e.LineType).HasColumnName("line_type").HasMaxLength(20);
            entity.Property(e => e.ItemId).HasColumnName("item_id");
            entity.Property(e => e.Description).HasColumnName("description").HasMaxLength(NameLength);
            entity.Property(e => e.Quantity).HasColumnName("quantity").HasColumnType("numeric(20,6)");
            entity.Property(e => e.UnitCode).HasColumnName("unit_code").HasMaxLength(CodeLength);
            entity.Property(e => e.QuantityBase).HasColumnName("quantity_base").HasColumnType("numeric(20,6)");
            entity.Property(e => e.WarehouseId).HasColumnName("warehouse_id");
            entity.Property(e => e.LotId).HasColumnName("lot_id");
            entity.Property(e => e.StockStatus).HasColumnName("stock_status").HasMaxLength(20);
            entity.Property(e => e.ToStockStatus).HasColumnName("to_stock_status").HasMaxLength(20);
            entity.Property(e => e.EnteredUnitCost).HasColumnName("entered_unit_cost").HasColumnType("numeric(28,10)");
            entity.Property(e => e.UnitCost).HasColumnName("unit_cost").HasColumnType("numeric(28,10)");
            entity.Property(e => e.CostAmount).HasColumnName("cost_amount").HasColumnType("numeric(20,4)");
            entity.Property(e => e.AccountId).HasColumnName("account_id");
            entity.Property(e => e.Amount).HasColumnName("amount").HasColumnType("numeric(20,4)");
            entity.Property(e => e.LineStatus).HasColumnName("line_status").HasMaxLength(20);
            // Milestone 3 step 5 (D-90, C-22): the price fields and the two derived ones, empty on every line of the kernel's own types.
            entity.Property(e => e.UnitPrice).HasColumnName("unit_price").HasColumnType("numeric(20,6)");
            entity.Property(e => e.PriceUnitQty).HasColumnName("price_unit_qty").HasColumnType("numeric(20,6)");
            entity.Property(e => e.DiscountPct).HasColumnName("discount_pct").HasColumnType("numeric(7,4)");
            entity.Property(e => e.LineNetAmount).HasColumnName("line_net_amount").HasColumnType("numeric(20,4)");
            entity.Property(e => e.OpenQuantityBase).HasColumnName("open_quantity_base").HasColumnType("numeric(20,6)");
            entity.HasAlternateKey(e => new { e.Id, e.CompanyId }).HasName("ak_document_line_id_company_id");
            // Shared rules for every document type: line numbers are unique within the document.
            entity.HasIndex(e => new { e.DocumentId, e.LineNumber }).IsUnique().HasDatabaseName("ux_document_line_document_number");
            // Company scope: the line's company is its document's company.
            entity.HasOne<Document>().WithMany().HasForeignKey(e => new { e.DocumentId, e.CompanyId }).HasPrincipalKey(d => new { d.Id, d.CompanyId })
                .HasConstraintName("fk_document_line_document_company").OnDelete(DeleteBehavior.Restrict);
            // D-43: the item is set up in the document's company; (item_id, company_id) references its ItemCompany row.
            entity.HasOne<ItemCompany>().WithMany().HasForeignKey(e => new { e.ItemId, e.CompanyId }).HasPrincipalKey(c => new { c.ItemId, c.CompanyId })
                .HasConstraintName("fk_document_line_item_company").OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Warehouse>().WithMany().HasForeignKey(e => new { e.WarehouseId, e.CompanyId }).HasPrincipalKey(w => new { w.Id, w.CompanyId })
                .HasConstraintName("fk_document_line_warehouse_company").OnDelete(DeleteBehavior.Restrict);
            // D-76 (P12-1): the lot is one of the line's own item; ck_document_line_lot_item closes the case of a line without an item.
            entity.HasOne<Lot>().WithMany().HasForeignKey(e => new { e.LotId, e.ItemId }).HasPrincipalKey(l => new { l.Id, l.ItemId })
                .HasConstraintName("fk_document_line_lot_item").OnDelete(DeleteBehavior.Restrict);
            // The unit has no foreign key (D-90, S5-3): it is the item's base unit or the code of one of its ItemUnits, which the kernel checks when it writes the line.
            entity.HasOne<Account>().WithMany().HasForeignKey(e => e.AccountId).HasConstraintName("fk_document_line_account").OnDelete(DeleteBehavior.Restrict);
            entity.ToTable(table =>
            {
                table.HasCheckConstraint("ck_document_line_line_number", "line_number > 0");
                table.HasCheckConstraint("ck_document_line_line_type", "line_type IN ('Item', 'Charge', 'Account', 'Allocation', 'Text')");
                table.HasCheckConstraint("ck_document_line_stock_status", "stock_status IS NULL OR stock_status IN ('Available', 'Blocked')");
                // D-75 (P10-1): set on STOCK_STATUS_CHANGE lines only, and never the status the stock leaves.
                table.HasCheckConstraint("ck_document_line_to_stock_status", "to_stock_status IS NULL OR to_stock_status IN ('Available', 'Blocked')");
                table.HasCheckConstraint("ck_document_line_to_stock_status_differs", "to_stock_status IS NULL OR to_stock_status IS DISTINCT FROM stock_status");
                table.HasCheckConstraint("ck_document_line_lot_item", "lot_id IS NULL OR item_id IS NOT NULL");
                table.HasCheckConstraint("ck_document_line_line_status", "line_status IN ('Open', 'Closed', 'Cancelled')");
                // Specification, DocumentLine: an Item line carries its item, quantity, unit, base quantity, warehouse and stock status; a quantity is never 0 (I-02).
                table.HasCheckConstraint("ck_document_line_item_line", "line_type <> 'Item' OR (item_id IS NOT NULL AND quantity IS NOT NULL AND unit_code IS NOT NULL AND quantity_base IS NOT NULL AND warehouse_id IS NOT NULL AND stock_status IS NOT NULL)");
                table.HasCheckConstraint("ck_document_line_quantity", "quantity IS NULL OR quantity <> 0");
                table.HasCheckConstraint("ck_document_line_entered_unit_cost", "entered_unit_cost IS NULL OR entered_unit_cost >= 0");
                // D-75, D-15 (P11-1): an Account line has its account and its signed amount, a line of another type has neither, and an amount is never 0 (I-02).
                table.HasCheckConstraint("ck_document_line_account_line", "(line_type = 'Account') = (account_id IS NOT NULL) AND (line_type = 'Account') = (amount IS NOT NULL)");
                // H1-5 (D-80; D-75, P11-2): an account line carries no item field. Not named: the description, the line status and the two fields above are its own.
                table.HasCheckConstraint("ck_document_line_account_line_item_fields", "line_type <> 'Account' OR (item_id IS NULL AND quantity IS NULL AND unit_code IS NULL AND quantity_base IS NULL AND warehouse_id IS NULL AND lot_id IS NULL AND stock_status IS NULL AND to_stock_status IS NULL AND entered_unit_cost IS NULL AND unit_cost IS NULL AND cost_amount IS NULL AND unit_price IS NULL AND price_unit_qty IS NULL AND discount_pct IS NULL AND line_net_amount IS NULL AND open_quantity_base IS NULL)");
                table.HasCheckConstraint("ck_document_line_amount", "amount IS NULL OR amount <> 0");
                table.HasCheckConstraint("ck_document_line_unit_price", "unit_price IS NULL OR unit_price >= 0");
                table.HasCheckConstraint("ck_document_line_price_unit_qty", "price_unit_qty IS NULL OR price_unit_qty > 0");
                table.HasCheckConstraint("ck_document_line_discount_pct", "discount_pct IS NULL OR discount_pct BETWEEN 0 AND 100");
                table.HasCheckConstraint("ck_document_line_open_quantity_base", "open_quantity_base IS NULL OR open_quantity_base >= 0");
            });
        });

        modelBuilder.Entity<DocumentLink>(entity =>
        {
            Common(entity, "document_link");
            entity.Property(e => e.CompanyId).HasColumnName("company_id");
            entity.Property(e => e.FromLineId).HasColumnName("from_line_id");
            entity.Property(e => e.ToLineId).HasColumnName("to_line_id");
            entity.Property(e => e.LinkType).HasColumnName("link_type").HasMaxLength(20);
            entity.Property(e => e.QuantityBase).HasColumnName("quantity_base").HasColumnType("numeric(20,6)");
            entity.Property(e => e.Amount).HasColumnName("amount").HasColumnType("numeric(20,4)");
            // One link of a kind between two lines: a second could only count the quantity twice (D-90, design note 5-1).
            entity.HasIndex(e => new { e.FromLineId, e.ToLineId, e.LinkType }).IsUnique().HasDatabaseName("ux_document_link_lines_type");
            // Company scope: both lines are of the link's company.
            entity.HasOne<DocumentLine>().WithMany().HasForeignKey(e => new { e.FromLineId, e.CompanyId }).HasPrincipalKey(l => new { l.Id, l.CompanyId })
                .HasConstraintName("fk_document_link_from_line_company").OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<DocumentLine>().WithMany().HasForeignKey(e => new { e.ToLineId, e.CompanyId }).HasPrincipalKey(l => new { l.Id, l.CompanyId })
                .HasConstraintName("fk_document_link_to_line_company").OnDelete(DeleteBehavior.Restrict);
            entity.ToTable(table =>
            {
                table.HasCheckConstraint("ck_document_link_type", "link_type IN ('Fulfils', 'Bills', 'Corrects', 'Returns')");
                table.HasCheckConstraint("ck_document_link_quantity_base", "quantity_base > 0");
                table.HasCheckConstraint("ck_document_link_lines_differ", "from_line_id <> to_line_id");
            });
        });

        modelBuilder.Entity<InventoryAdjustment>(entity =>
        {
            Common(entity, "inventory_adjustment");
            entity.Property(e => e.CompanyId).HasColumnName("company_id");
            entity.Property(e => e.ReasonCode).HasColumnName("reason_code").HasMaxLength(20);
            // D-16: a one-to-one extension keyed by the document id; the company travels with it (Company scope convention).
            entity.HasOne<Document>().WithOne().HasForeignKey<InventoryAdjustment>(e => new { e.Id, e.CompanyId }).HasPrincipalKey<Document>(d => new { d.Id, d.CompanyId })
                .HasConstraintName("fk_inventory_adjustment_document_company").OnDelete(DeleteBehavior.Restrict);
            entity.ToTable(table => table.HasCheckConstraint("ck_inventory_adjustment_reason_code", "reason_code IS NULL OR reason_code IN ('OpeningBalance', 'CountDifference', 'Scrap', 'Other')"));
        });

        modelBuilder.Entity<StockStatusChange>(entity =>
        {
            Common(entity, "stock_status_change");
            entity.Property(e => e.CompanyId).HasColumnName("company_id");
            entity.Property(e => e.ReasonCode).HasColumnName("reason_code").HasMaxLength(20);
            // D-16, D-75: as inventory_adjustment, a one-to-one extension keyed by the document id with its company.
            entity.HasOne<Document>().WithOne().HasForeignKey<StockStatusChange>(e => new { e.Id, e.CompanyId }).HasPrincipalKey<Document>(d => new { d.Id, d.CompanyId })
                .HasConstraintName("fk_stock_status_change_document_company").OnDelete(DeleteBehavior.Restrict);
            entity.ToTable(table => table.HasCheckConstraint("ck_stock_status_change_reason_code", "reason_code IS NULL OR reason_code IN ('QualityHold', 'Damaged', 'Release', 'Other')"));
        });

        modelBuilder.Entity<ManualJournal>(entity =>
        {
            Common(entity, "manual_journal");
            entity.Property(e => e.CompanyId).HasColumnName("company_id");
            entity.Property(e => e.Description).HasColumnName("description").HasMaxLength(NameLength);
            // D-16, D-75 (P11-1): as stock_status_change, a one-to-one extension keyed by the document id with its company.
            entity.HasOne<Document>().WithOne().HasForeignKey<ManualJournal>(e => new { e.Id, e.CompanyId }).HasPrincipalKey<Document>(d => new { d.Id, d.CompanyId })
                .HasConstraintName("fk_manual_journal_document_company").OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<Attachment>(entity =>
        {
            entity.ToTable("attachment");
            entity.HasKey(e => e.Id).HasName("pk_attachment");
            entity.Property(e => e.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(e => e.OwnerType).HasColumnName("owner_type").HasMaxLength(CodeLength);
            entity.Property(e => e.OwnerId).HasColumnName("owner_id");
            entity.Property(e => e.CompanyId).HasColumnName("company_id");
            entity.Property(e => e.FileName).HasColumnName("file_name").HasMaxLength(NameLength);
            entity.Property(e => e.MediaType).HasColumnName("media_type").HasMaxLength(100);
            entity.Property(e => e.SizeBytes).HasColumnName("size_bytes");
            entity.Property(e => e.Sha256).HasColumnName("sha256").HasMaxLength(64);
            entity.Property(e => e.StorageKey).HasColumnName("storage_key").HasMaxLength(200);
            entity.Property(e => e.Classification).HasColumnName("classification").HasMaxLength(20);
            entity.Property(e => e.CreatedAt).HasColumnName("created_at");
            entity.Property(e => e.CreatedBy).HasColumnName("created_by");
            entity.Property(e => e.BoundAt).HasColumnName("bound_at");
            entity.Property(e => e.BoundBy).HasColumnName("bound_by");
            entity.HasAlternateKey(e => e.StorageKey).HasName("ak_attachment_storage_key");
            entity.HasIndex(e => new { e.OwnerType, e.OwnerId, e.CreatedAt, e.Id }).HasDatabaseName("ix_attachment_owner");
            entity.HasIndex(e => e.CompanyId).HasDatabaseName("ix_attachment_company_id");
            entity.HasOne<Company>().WithMany().HasForeignKey(e => e.CompanyId).HasConstraintName("fk_attachment_company").OnDelete(DeleteBehavior.Restrict);
            entity.ToTable(table =>
            {
                // D-89, R-ATT-01: the lists of milestone 3 step 4; a later owner type or media type needs a migration. PersonalData is refused, because a file cannot be erased.
                table.HasCheckConstraint("ck_attachment_owner_type", "owner_type IN ('Lot')");
                table.HasCheckConstraint("ck_attachment_media_type", "media_type IN ('application/pdf', 'image/png', 'image/jpeg', 'image/tiff')");
                table.HasCheckConstraint("ck_attachment_classification", "classification IN ('Internal', 'Customer')");
                table.HasCheckConstraint("ck_attachment_size_bytes", "size_bytes > 0");
                table.HasCheckConstraint("ck_attachment_sha256", "sha256 ~ '^[0-9a-f]{64}$'");
                table.HasCheckConstraint("ck_attachment_file_name", "btrim(file_name) <> ''");
                table.HasCheckConstraint("ck_attachment_bound", "(owner_id IS NULL) = (bound_at IS NULL) AND (owner_id IS NULL) = (bound_by IS NULL)");
            });
        });

        modelBuilder.Entity<AttachmentContentRow>(entity =>
        {
            entity.ToTable("attachment_content");
            entity.HasKey(e => e.AttachmentId).HasName("pk_attachment_content");
            entity.Property(e => e.AttachmentId).HasColumnName("attachment_id").ValueGeneratedNever();
            entity.Property(e => e.CompanyId).HasColumnName("company_id");
            entity.Property(e => e.Content).HasColumnName("content");
            entity.HasIndex(e => e.CompanyId).HasDatabaseName("ix_attachment_content_company_id");
            entity.HasOne<Attachment>().WithOne().HasForeignKey<AttachmentContentRow>(e => e.AttachmentId).HasConstraintName("fk_attachment_content_attachment").OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Company>().WithMany().HasForeignKey(e => e.CompanyId).HasConstraintName("fk_attachment_content_company").OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<NumberSeries>(entity =>
        {
            Common(entity, "number_series");
            entity.Property(e => e.CompanyId).HasColumnName("company_id");
            entity.Property(e => e.DocumentType).HasColumnName("document_type").HasMaxLength(CodeLength);
            entity.Property(e => e.Scope).HasColumnName("scope").HasMaxLength(20);
            entity.Property(e => e.FiscalYearId).HasColumnName("fiscal_year_id");
            entity.Property(e => e.Prefix).HasColumnName("prefix").HasMaxLength(CodeLength);
            entity.Property(e => e.PrefixTemplate).HasColumnName("prefix_template");
            entity.Property(e => e.Padding).HasColumnName("padding");
            entity.Property(e => e.NextNumber).HasColumnName("next_number");
            entity.Property(e => e.Gapless).HasColumnName("gapless");
            entity.Property(e => e.TypeRequiresGapless).HasColumnName("type_requires_gapless");
            // Specification, NumberSeries: one series per company, document type and fiscal year; a continuous series has none.
            entity.HasIndex(e => new { e.CompanyId, e.DocumentType, e.FiscalYearId }).IsUnique().AreNullsDistinct(false).HasDatabaseName("ux_number_series_company_type_year");
            entity.HasOne<Company>().WithMany().HasForeignKey(e => e.CompanyId).HasConstraintName("fk_number_series_company").OnDelete(DeleteBehavior.Restrict);
            // The type's gapless flag travels in type_requires_gapless, so the check below can read it (Specification, NumberSeries: copied from the document type).
            entity.HasOne<DocumentType>().WithMany().HasForeignKey(e => new { e.DocumentType, e.TypeRequiresGapless }).HasPrincipalKey(t => new { t.Code, t.Gapless })
                .HasConstraintName("fk_number_series_type_gapless").OnDelete(DeleteBehavior.Restrict);
            // Company scope: a per-fiscal-year series names a fiscal year of its own company.
            entity.HasOne<FiscalYear>().WithMany().HasForeignKey(e => new { e.FiscalYearId, e.CompanyId }).HasPrincipalKey(y => new { y.Id, y.CompanyId })
                .HasConstraintName("fk_number_series_fiscal_year_company").OnDelete(DeleteBehavior.Restrict);
            entity.ToTable(table =>
            {
                table.HasCheckConstraint("ck_number_series_scope", "scope IN ('Continuous', 'PerFiscalYear')");
                table.HasCheckConstraint("ck_number_series_fiscal_year", "(scope = 'PerFiscalYear') = (fiscal_year_id IS NOT NULL)");
                // Specification, NumberSeries: an installation-level series (empty company) is always Continuous, so the composite key to a fiscal year is never skipped (milestone 2 step 3, D-64).
                table.HasCheckConstraint("ck_number_series_installation_continuous", "company_id IS NOT NULL OR scope = 'Continuous'");
                table.HasCheckConstraint("ck_number_series_gapless", "type_requires_gapless = false OR gapless = true");
                table.HasCheckConstraint("ck_number_series_journal_entry", "document_type <> 'JOURNAL_ENTRY' OR (gapless = true AND scope = 'PerFiscalYear')");
                table.HasCheckConstraint("ck_number_series_padding", "padding BETWEEN 0 AND 20");
                table.HasCheckConstraint("ck_number_series_next_number", "next_number >= 1");
                // Milestone 2 step 6 (Specification, NumberSeries): a PerFiscalYear series has a template with {fiscal_year} exactly once, a Continuous series none.
                table.HasCheckConstraint("ck_number_series_prefix_template",
                    "CASE WHEN scope = 'PerFiscalYear' THEN prefix_template IS NOT NULL AND length(prefix_template) - length(replace(prefix_template, '{fiscal_year}', '')) = 13 ELSE prefix_template IS NULL END");
            });
        });

        // D-43 and Specification, DocumentLine: the line references (item_id, company_id) of the ItemCompany row, so the
        // step 5 unique index becomes an alternate key.
        modelBuilder.Entity<ItemCompany>(entity => entity.HasAlternateKey(e => new { e.ItemId, e.CompanyId }).HasName("ak_item_company_item_company"));
    }

    /// <summary>The common fields of every entity (Conventions).</summary>
    private static void Common<T>(EntityTypeBuilder<T> entity, string table)
        where T : MasterDataRow
    {
        entity.ToTable(table);
        entity.HasKey(e => e.Id).HasName($"pk_{table}");
        entity.Property(e => e.Id).HasColumnName("id");
        entity.Property(e => e.CreatedAt).HasColumnName("created_at");
        entity.Property(e => e.CreatedBy).HasColumnName("created_by");
        entity.Property(e => e.UpdatedAt).HasColumnName("updated_at");
        entity.Property(e => e.UpdatedBy).HasColumnName("updated_by");
        entity.Property(e => e.Version).HasColumnName("version").HasDefaultValue(1L);
        entity.Property(e => e.Extension).HasColumnName("extension").HasColumnType("jsonb").HasDefaultValueSql("'{}'::jsonb");
    }
}
