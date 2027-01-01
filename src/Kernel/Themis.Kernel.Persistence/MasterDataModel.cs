using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Themis.Kernel.Persistence.Entities.Documents;
using Themis.Kernel.Persistence.Entities.MasterData;
using Themis.Kernel.Persistence.Entities.Organisation;

namespace Themis.Kernel.Persistence;

/// <summary>
/// Maps the master data entities of the Phase 0 Specification (UnitOfMeasure, Currency, ItemPostingGroup, Item,
/// ItemCompany, since milestone 2 step 12 Lot, D-76, and since milestone 3 step 2 PaymentTerms, ExchangeRate and ItemUnit, D-86) to schema "kernel": snake_case names, enums as text with check constraints, codes unique within
/// their scope (R-MD-05), and the references by code the step 5 brief adds: Item.base_unit to UnitOfMeasure,
/// Company.base_currency to Currency, ItemCompany.item_posting_group to ItemPostingGroup. The warehouse reference
/// carries the company (composite key), so a default warehouse always belongs to the row's company.
/// </summary>
internal static class MasterDataModel
{
    private const int CodeLength = 40;
    private const int NameLength = 200;
    private const int LotTextLength = 100;

    public static void Configure(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<UnitOfMeasure>(entity =>
        {
            Common(entity, "unit_of_measure");
            entity.Property(e => e.Code).HasColumnName("code").HasMaxLength(CodeLength);
            entity.Property(e => e.Name).HasColumnName("name").HasMaxLength(NameLength);
            entity.Property(e => e.Dimension).HasColumnName("dimension").HasMaxLength(20);
            entity.Property(e => e.Decimals).HasColumnName("decimals");
            entity.HasAlternateKey(e => e.Code).HasName("ak_unit_of_measure_code");
            entity.ToTable(table =>
            {
                table.HasCheckConstraint("ck_unit_of_measure_dimension", "dimension IN ('Count', 'Mass', 'Length', 'Volume', 'Time')");
                table.HasCheckConstraint("ck_unit_of_measure_decimals", "decimals BETWEEN 0 AND 6");
            });
        });

        modelBuilder.Entity<Currency>(entity =>
        {
            Common(entity, "currency");
            entity.Property(e => e.Code).HasColumnName("code").HasMaxLength(3);
            entity.Property(e => e.Name).HasColumnName("name").HasMaxLength(NameLength);
            entity.Property(e => e.MinorUnits).HasColumnName("minor_units");
            entity.HasAlternateKey(e => e.Code).HasName("ak_currency_code");
            entity.ToTable(table => table.HasCheckConstraint("ck_currency_minor_units", "minor_units BETWEEN 0 AND 3"));
        });

        modelBuilder.Entity<ItemPostingGroup>(entity =>
        {
            Common(entity, "item_posting_group");
            entity.Property(e => e.Code).HasColumnName("code").HasMaxLength(CodeLength);
            entity.Property(e => e.Name).HasColumnName("name").HasMaxLength(NameLength);
            entity.HasAlternateKey(e => e.Code).HasName("ak_item_posting_group_code");
        });

        modelBuilder.Entity<Item>(entity =>
        {
            Common(entity, "item");
            entity.Property(e => e.ItemNumber).HasColumnName("item_number").HasMaxLength(CodeLength);
            entity.Property(e => e.Description).HasColumnName("description").HasMaxLength(NameLength);
            entity.Property(e => e.ItemType).HasColumnName("item_type").HasMaxLength(20);
            entity.Property(e => e.BaseUnit).HasColumnName("base_unit").HasMaxLength(CodeLength);
            entity.Property(e => e.LotTracking).HasColumnName("lot_tracking").HasMaxLength(20);
            entity.Property(e => e.AttributeTemplateId).HasColumnName("attribute_template_id");
            entity.Property(e => e.NetWeightKg).HasColumnName("net_weight_kg").HasColumnType("numeric(20,6)");
            entity.Property(e => e.SalesMultiple).HasColumnName("sales_multiple").HasColumnType("numeric(20,6)");
            entity.Property(e => e.MinOrderQty).HasColumnName("min_order_qty").HasColumnType("numeric(20,6)");
            // R-MD-05: the item number is unique per installation, whatever the status of its company rows.
            entity.HasIndex(e => e.ItemNumber).IsUnique().HasDatabaseName("ux_item_item_number");
            entity.HasOne<UnitOfMeasure>().WithMany().HasForeignKey(e => e.BaseUnit).HasPrincipalKey(u => u.Code).HasConstraintName("fk_item_base_unit").OnDelete(DeleteBehavior.Restrict);
            entity.ToTable(table =>
            {
                table.HasCheckConstraint("ck_item_item_type", "item_type IN ('Stocked', 'NonStocked', 'Service')");
                table.HasCheckConstraint("ck_item_lot_tracking", "lot_tracking IN ('None', 'Required')");
                table.HasCheckConstraint("ck_item_net_weight_kg", "net_weight_kg IS NULL OR net_weight_kg >= 0");
                table.HasCheckConstraint("ck_item_sales_multiple", "sales_multiple IS NULL OR sales_multiple > 0");
                table.HasCheckConstraint("ck_item_min_order_qty", "min_order_qty IS NULL OR min_order_qty > 0");
            });
        });

        modelBuilder.Entity<Lot>(entity =>
        {
            Common(entity, "lot");
            entity.Property(e => e.ItemId).HasColumnName("item_id");
            entity.Property(e => e.LotNumber).HasColumnName("lot_number").HasMaxLength(CodeLength);
            entity.Property(e => e.HeatNumber).HasColumnName("heat_number").HasMaxLength(LotTextLength);
            entity.Property(e => e.SupplierLotNumber).HasColumnName("supplier_lot_number").HasMaxLength(LotTextLength);
            entity.Property(e => e.ManufacturedOn).HasColumnName("manufactured_on");
            entity.Property(e => e.ExpiresOn).HasColumnName("expires_on");
            entity.Property(e => e.Status).HasColumnName("status").HasMaxLength(20);
            entity.Property(e => e.CertificateAttachmentId).HasColumnName("certificate_attachment_id");
            // D-76 (P12-1): (id, item_id) is the target of the foreign keys that keep a line, an entry and a balance on a lot of their own item.
            entity.HasAlternateKey(e => new { e.Id, e.ItemId }).HasName("ak_lot_id_item_id");
            // R-MD-05: the lot number is unique for the item.
            entity.HasIndex(e => new { e.ItemId, e.LotNumber }).IsUnique().HasDatabaseName("ux_lot_item_lot_number");
            entity.HasOne<Item>().WithMany().HasForeignKey(e => e.ItemId).HasConstraintName("fk_lot_item").OnDelete(DeleteBehavior.Restrict);
            // D-89: that the attachment belongs to this lot is held by the one-time bind (R-ATT-01), not by this key.
            entity.HasIndex(e => e.CertificateAttachmentId).HasDatabaseName("ix_lot_certificate_attachment_id");
            entity.HasOne<Attachment>().WithMany().HasForeignKey(e => e.CertificateAttachmentId).HasConstraintName("fk_lot_certificate_attachment").OnDelete(DeleteBehavior.Restrict);
            entity.ToTable(table => table.HasCheckConstraint("ck_lot_status", "status IN ('Released', 'Blocked')"));
        });

        modelBuilder.Entity<PaymentTerms>(entity =>
        {
            Common(entity, "payment_terms");
            entity.Property(e => e.Code).HasColumnName("code").HasMaxLength(CodeLength);
            entity.Property(e => e.Name).HasColumnName("name").HasMaxLength(NameLength);
            entity.Property(e => e.NetDays).HasColumnName("net_days");
            entity.Property(e => e.Basis).HasColumnName("basis").HasMaxLength(20);
            entity.HasAlternateKey(e => e.Code).HasName("ak_payment_terms_code");
            entity.ToTable(table =>
            {
                table.HasCheckConstraint("ck_payment_terms_net_days", "net_days BETWEEN 0 AND 365");
                table.HasCheckConstraint("ck_payment_terms_basis", "basis IN ('DocumentDate', 'EndOfMonth')");
            });
        });

        modelBuilder.Entity<ExchangeRate>(entity =>
        {
            Common(entity, "exchange_rate");
            entity.Property(e => e.FromCurrency).HasColumnName("from_currency").HasMaxLength(3);
            entity.Property(e => e.ToCurrency).HasColumnName("to_currency").HasMaxLength(3);
            entity.Property(e => e.RateDate).HasColumnName("rate_date");
            entity.Property(e => e.Rate).HasColumnName("rate").HasColumnType("numeric(20,10)");
            entity.Property(e => e.RateType).HasColumnName("rate_type").HasMaxLength(20);
            entity.Property(e => e.Source).HasColumnName("source").HasMaxLength(100);
            // R-MD-05: one rate per pair, date and type. The date comes last, so the index also serves the rate lookup (R-MON-03).
            entity.HasIndex(e => new { e.FromCurrency, e.ToCurrency, e.RateType, e.RateDate }).IsUnique().HasDatabaseName("ux_exchange_rate_pair_date_type");
            entity.HasOne<Currency>().WithMany().HasForeignKey(e => e.FromCurrency).HasPrincipalKey(c => c.Code).HasConstraintName("fk_exchange_rate_from_currency").OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Currency>().WithMany().HasForeignKey(e => e.ToCurrency).HasPrincipalKey(c => c.Code).HasConstraintName("fk_exchange_rate_to_currency").OnDelete(DeleteBehavior.Restrict);
            entity.ToTable(table =>
            {
                table.HasCheckConstraint("ck_exchange_rate_currencies_differ", "from_currency <> to_currency");
                // PostgreSQL sorts NaN above every number, so "above zero" alone would let it in.
                table.HasCheckConstraint("ck_exchange_rate_rate_positive", "rate > 0 AND rate <> 'NaN'::numeric");
                table.HasCheckConstraint("ck_exchange_rate_rate_type", "rate_type IN ('Daily', 'Manual')");
                table.HasCheckConstraint("ck_exchange_rate_rate_date_finite", "isfinite(rate_date)");
            });
        });

        modelBuilder.Entity<ItemUnit>(entity =>
        {
            Common(entity, "item_unit");
            entity.Property(e => e.ItemId).HasColumnName("item_id");
            entity.Property(e => e.UnitCode).HasColumnName("unit_code").HasMaxLength(CodeLength);
            entity.Property(e => e.FactorToBase).HasColumnName("factor_to_base").HasColumnType("numeric(20,10)");
            entity.Property(e => e.ForSales).HasColumnName("for_sales");
            entity.Property(e => e.ForPurchase).HasColumnName("for_purchase");
            // R-MD-05: a unit code once per item; also the target of ItemCompany's default purchase unit. No reference to UnitOfMeasure: BOX is not in it.
            entity.HasAlternateKey(e => new { e.ItemId, e.UnitCode }).HasName("ak_item_unit_item_unit_code");
            entity.HasOne<Item>().WithMany().HasForeignKey(e => e.ItemId).HasConstraintName("fk_item_unit_item").OnDelete(DeleteBehavior.Restrict);
            entity.ToTable(table =>
            {
                table.HasCheckConstraint("ck_item_unit_factor_to_base_positive", "factor_to_base > 0 AND factor_to_base <> 'NaN'::numeric");
                table.HasCheckConstraint("ck_item_unit_purposes", "for_sales OR for_purchase");
            });
        });

        modelBuilder.Entity<ItemCompany>(entity =>
        {
            Common(entity, "item_company");
            entity.Property(e => e.ItemId).HasColumnName("item_id");
            entity.Property(e => e.CompanyId).HasColumnName("company_id");
            entity.Property(e => e.Status).HasColumnName("status").HasMaxLength(20);
            entity.Property(e => e.ItemPostingGroup).HasColumnName("item_posting_group").HasMaxLength(CodeLength);
            entity.Property(e => e.TaxClass).HasColumnName("tax_class").HasMaxLength(20);
            entity.Property(e => e.CostingMethod).HasColumnName("costing_method").HasMaxLength(20);
            entity.Property(e => e.SalesAllowed).HasColumnName("sales_allowed");
            entity.Property(e => e.PurchaseAllowed).HasColumnName("purchase_allowed");
            entity.Property(e => e.DefaultWarehouseId).HasColumnName("default_warehouse_id");
            entity.Property(e => e.DefaultSalesUnit).HasColumnName("default_sales_unit").HasMaxLength(CodeLength);
            entity.Property(e => e.DefaultPurchaseUnit).HasColumnName("default_purchase_unit").HasMaxLength(CodeLength);
            entity.Property(e => e.ReorderPoint).HasColumnName("reorder_point").HasColumnType("numeric(20,6)");
            entity.Property(e => e.ReorderQuantity).HasColumnName("reorder_quantity").HasColumnType("numeric(20,6)");
            entity.Property(e => e.SafetyStock).HasColumnName("safety_stock").HasColumnType("numeric(20,6)");
            entity.Property(e => e.LeadTimeDays).HasColumnName("lead_time_days");
            entity.Property(e => e.PreferredSupplierRoleId).HasColumnName("preferred_supplier_role_id");
            // Company scope (D-88): the preferred supplier is a PartyRole of the row's own company; its type and status are the commands' checks.
            entity.HasIndex(e => new { e.PreferredSupplierRoleId, e.CompanyId }).HasDatabaseName("ix_item_company_preferred_supplier_role");
            entity.HasOne<PartyRole>().WithMany().HasForeignKey(e => new { e.PreferredSupplierRoleId, e.CompanyId }).HasPrincipalKey(r => new { r.Id, r.CompanyId })
                .HasConstraintName("fk_item_company_preferred_supplier").OnDelete(DeleteBehavior.Restrict);
            // D-86: a default purchase unit is an ItemUnit of the row's own item; empty means the base unit. Its purpose is the commands' check.
            entity.HasIndex(e => new { e.ItemId, e.DefaultPurchaseUnit }).HasDatabaseName("ix_item_company_item_default_purchase_unit");
            entity.HasOne<ItemUnit>().WithMany().HasForeignKey(e => new { e.ItemId, e.DefaultPurchaseUnit }).HasPrincipalKey(u => new { u.ItemId, u.UnitCode })
                .HasConstraintName("fk_item_company_default_purchase_unit").OnDelete(DeleteBehavior.Restrict);
            // R-MD-05: one row per item and company; since step 7 an alternate key, the target of document_line's item reference (DocumentModel).
            entity.HasOne<Item>().WithMany().HasForeignKey(e => e.ItemId).HasConstraintName("fk_item_company_item").OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Company>().WithMany().HasForeignKey(e => e.CompanyId).HasConstraintName("fk_item_company_company").OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ItemPostingGroup>().WithMany().HasForeignKey(e => e.ItemPostingGroup).HasPrincipalKey(g => g.Code).HasConstraintName("fk_item_company_item_posting_group").OnDelete(DeleteBehavior.Restrict);
            // Company scope: the default warehouse must belong to the row's company (Specification, ItemCompany).
            entity.HasOne<Warehouse>().WithMany().HasForeignKey(e => new { e.DefaultWarehouseId, e.CompanyId }).HasPrincipalKey(w => new { w.Id, w.CompanyId })
                .HasConstraintName("fk_item_company_default_warehouse_company").OnDelete(DeleteBehavior.Restrict);
            entity.ToTable(table =>
            {
                table.HasCheckConstraint("ck_item_company_status", "status IN ('Active', 'Blocked', 'Inactive')");
                table.HasCheckConstraint("ck_item_company_tax_class", "tax_class IN ('Standard', 'Reduced', 'Zero', 'Exempt')");
                table.HasCheckConstraint("ck_item_company_costing_method", "costing_method IN ('MovingAverage')");
                // PostgreSQL sorts NaN above every number, so "0 or more" alone would let it in.
                table.HasCheckConstraint("ck_item_company_reorder_point", "reorder_point IS NULL OR (reorder_point >= 0 AND reorder_point <> 'NaN'::numeric)");
                table.HasCheckConstraint("ck_item_company_reorder_quantity", "reorder_quantity IS NULL OR (reorder_quantity >= 0 AND reorder_quantity <> 'NaN'::numeric)");
                table.HasCheckConstraint("ck_item_company_safety_stock", "safety_stock IS NULL OR (safety_stock >= 0 AND safety_stock <> 'NaN'::numeric)");
                table.HasCheckConstraint("ck_item_company_lead_time_days", "lead_time_days IS NULL OR lead_time_days BETWEEN 0 AND 3650");
            });
        });

        // Step 5 brief: the company's base currency is a required reference to Currency by code.
        modelBuilder.Entity<Company>(entity =>
            entity.HasOne<Currency>().WithMany().HasForeignKey(e => e.BaseCurrency).HasPrincipalKey(c => c.Code).HasConstraintName("fk_company_base_currency").OnDelete(DeleteBehavior.Restrict));
    }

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
