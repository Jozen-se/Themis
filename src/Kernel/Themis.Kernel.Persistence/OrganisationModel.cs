using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Themis.Kernel.Persistence.Entities.MasterData;
using Themis.Kernel.Persistence.Entities.Organisation;

namespace Themis.Kernel.Persistence;

/// <summary>
/// Maps the organisation entities of the Phase 0 Specification (Installation, Party, Address, Contact, PartyRole, ChartOfAccounts, Company,
/// Site, Warehouse, FiscalYear, FiscalPeriod) to schema "kernel": snake_case names, enums as text with check
/// constraints, codes unique within the scope their attribute names (R-MD-05), and the company scope convention
/// enforced by composite foreign keys where the company is derived from a parent.
/// </summary>
internal static class OrganisationModel
{
    private const int CodeLength = 40;
    private const int NameLength = 200;

    public static void Configure(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Installation>(entity =>
        {
            Common(entity, "installation");
            entity.Property(e => e.Code).HasColumnName("code").HasMaxLength(CodeLength);
            entity.Property(e => e.Name).HasColumnName("name").HasMaxLength(NameLength);
            entity.Property(e => e.Status).HasColumnName("status").HasMaxLength(20);
            entity.Property(e => e.DefaultLocale).HasColumnName("default_locale").HasMaxLength(35);
            entity.HasIndex(e => e.Code).IsUnique().HasDatabaseName("ux_installation_code");
            entity.ToTable(table => table.HasCheckConstraint("ck_installation_status", "status IN ('Active', 'Suspended')"));
        });

        modelBuilder.Entity<Party>(entity =>
        {
            Common(entity, "party");
            entity.Property(e => e.PartyNumber).HasColumnName("party_number").HasMaxLength(CodeLength);
            entity.Property(e => e.PartyType).HasColumnName("party_type").HasMaxLength(20);
            entity.Property(e => e.Name).HasColumnName("name").HasMaxLength(NameLength);
            entity.Property(e => e.OrganisationNumber).HasColumnName("organisation_number").HasMaxLength(50);
            entity.Property(e => e.VatNumber).HasColumnName("vat_number").HasMaxLength(50);
            entity.Property(e => e.CountryCode).HasColumnName("country_code").HasMaxLength(2);
            entity.Property(e => e.Language).HasColumnName("language").HasMaxLength(35);
            entity.Property(e => e.Status).HasColumnName("status").HasMaxLength(20);
            // R-MD-01, D-73, P8-6 (milestone 2 step 8a): three nullable keys, each with a plain index, replace the single duplicate_key.
            entity.Property(e => e.DuplicateKeyOrganisation).HasColumnName("duplicate_key_organisation").HasMaxLength(260);
            entity.Property(e => e.DuplicateKeyVat).HasColumnName("duplicate_key_vat").HasMaxLength(260);
            entity.Property(e => e.DuplicateKeyName).HasColumnName("duplicate_key_name").HasMaxLength(260);
            // D-88 (milestone 3 step 3): no index, since a match on the postal key always has a name key, whose index finds the rows.
            entity.Property(e => e.DuplicateKeyPostal).HasColumnName("duplicate_key_postal").HasMaxLength(20);
            entity.Property(e => e.IsSoleTrader).HasColumnName("is_sole_trader");
            entity.Property(e => e.AnonymisedAt).HasColumnName("anonymised_at");
            entity.HasIndex(e => e.PartyNumber).IsUnique().HasDatabaseName("ux_party_party_number");
            entity.HasIndex(e => e.DuplicateKeyOrganisation).HasDatabaseName("ix_party_duplicate_key_organisation");
            entity.HasIndex(e => e.DuplicateKeyVat).HasDatabaseName("ix_party_duplicate_key_vat");
            entity.HasIndex(e => e.DuplicateKeyName).HasDatabaseName("ix_party_duplicate_key_name");
            entity.ToTable(table =>
            {
                table.HasCheckConstraint("ck_party_party_type", "party_type IN ('Organisation', 'Person')");
                table.HasCheckConstraint("ck_party_status", "status IN ('Active', 'Blocked', 'Inactive')");
                // D-73 (milestone 2 step 8a): is_sole_trader marks an Organisation party only; a Person party is personal data as a whole.
                table.HasCheckConstraint("ck_party_sole_trader", "party_type = 'Organisation' OR NOT is_sole_trader");
            });
        });

        // Milestone 3 step 3 (D-88). ex_address_legal_no_overlap (R-MD-02) is written in the migration: the model has no exclusion constraint.
        modelBuilder.Entity<Address>(entity =>
        {
            Common(entity, "address");
            entity.Property(e => e.PartyId).HasColumnName("party_id");
            entity.Property(e => e.IsLegal).HasColumnName("is_legal");
            entity.Property(e => e.IsBillTo).HasColumnName("is_bill_to");
            entity.Property(e => e.IsShipTo).HasColumnName("is_ship_to");
            entity.Property(e => e.Attention).HasColumnName("attention").HasMaxLength(NameLength);
            entity.Property(e => e.Line1).HasColumnName("line1").HasMaxLength(NameLength);
            entity.Property(e => e.Line2).HasColumnName("line2").HasMaxLength(NameLength);
            entity.Property(e => e.PostalCode).HasColumnName("postal_code").HasMaxLength(20);
            entity.Property(e => e.City).HasColumnName("city").HasMaxLength(100);
            entity.Property(e => e.Region).HasColumnName("region").HasMaxLength(100);
            entity.Property(e => e.CountryCode).HasColumnName("country_code").HasMaxLength(2);
            entity.Property(e => e.ValidFrom).HasColumnName("valid_from");
            entity.Property(e => e.ValidTo).HasColumnName("valid_to");
            entity.Property(e => e.IsAnonymised).HasColumnName("is_anonymised").HasDefaultValue(false);
            entity.HasIndex(e => e.PartyId).HasDatabaseName("ix_address_party_id");
            // The target of a role's default addresses (D-88): an address together with its party.
            entity.HasAlternateKey(e => new { e.Id, e.PartyId }).HasName("ak_address_id_party_id");
            entity.HasOne<Party>().WithMany().HasForeignKey(e => e.PartyId).HasConstraintName("fk_address_party").OnDelete(DeleteBehavior.Restrict);
            entity.ToTable(table =>
            {
                table.HasCheckConstraint("ck_address_purposes", "is_legal OR is_bill_to OR is_ship_to");
                table.HasCheckConstraint("ck_address_validity", "isfinite(valid_from) AND (valid_to IS NULL OR (isfinite(valid_to) AND valid_to > valid_from))");
                table.HasCheckConstraint("ck_address_anonymised", "NOT is_anonymised OR (line1 = 'Anonymised' AND postal_code = 'Anonymised' AND city = 'Anonymised' AND attention IS NULL AND line2 IS NULL AND region IS NULL)");
            });
        });

        modelBuilder.Entity<Contact>(entity =>
        {
            Common(entity, "contact");
            entity.Property(e => e.PartyId).HasColumnName("party_id");
            entity.Property(e => e.Name).HasColumnName("name").HasMaxLength(NameLength);
            entity.Property(e => e.Email).HasColumnName("email").HasMaxLength(254);
            entity.Property(e => e.Phone).HasColumnName("phone").HasMaxLength(50);
            entity.Property(e => e.JobTitle).HasColumnName("job_title").HasMaxLength(100);
            entity.Property(e => e.ForOrdering).HasColumnName("for_ordering");
            entity.Property(e => e.ForInvoicing).HasColumnName("for_invoicing");
            entity.Property(e => e.ForDelivery).HasColumnName("for_delivery");
            entity.Property(e => e.ForCertificates).HasColumnName("for_certificates");
            entity.Property(e => e.Status).HasColumnName("status").HasMaxLength(20);
            entity.Property(e => e.IsAnonymised).HasColumnName("is_anonymised").HasDefaultValue(false);
            entity.HasIndex(e => e.PartyId).HasDatabaseName("ix_contact_party_id");
            entity.HasOne<Party>().WithMany().HasForeignKey(e => e.PartyId).HasConstraintName("fk_contact_party").OnDelete(DeleteBehavior.Restrict);
            entity.ToTable(table =>
            {
                table.HasCheckConstraint("ck_contact_status", "status IN ('Active', 'Inactive')");
                table.HasCheckConstraint("ck_contact_anonymised", "NOT is_anonymised OR (status = 'Inactive' AND name = 'Anonymised contact' AND email IS NULL AND phone IS NULL AND job_title IS NULL)");
            });
        });

        modelBuilder.Entity<PartyRole>(entity =>
        {
            Common(entity, "party_role");
            entity.Property(e => e.PartyId).HasColumnName("party_id");
            entity.Property(e => e.CompanyId).HasColumnName("company_id");
            entity.Property(e => e.RoleType).HasColumnName("role_type").HasMaxLength(20);
            entity.Property(e => e.Status).HasColumnName("status").HasMaxLength(20);
            entity.Property(e => e.Currency).HasColumnName("currency").HasMaxLength(3);
            entity.Property(e => e.PaymentTermsId).HasColumnName("payment_terms_id");
            entity.Property(e => e.PartyPostingGroup).HasColumnName("party_posting_group").HasMaxLength(20);
            entity.Property(e => e.VatStatus).HasColumnName("vat_status").HasMaxLength(20);
            entity.Property(e => e.Incoterm).HasColumnName("incoterm").HasMaxLength(3);
            entity.Property(e => e.IncotermPlace).HasColumnName("incoterm_place").HasMaxLength(100);
            entity.Property(e => e.DefaultBillToAddressId).HasColumnName("default_bill_to_address_id");
            entity.Property(e => e.DefaultShipToAddressId).HasColumnName("default_ship_to_address_id");
            entity.Property(e => e.CompleteDeliveryOnly).HasColumnName("complete_delivery_only").HasDefaultValue(false);
            entity.Property(e => e.OverDeliveryTolerancePct).HasColumnName("over_delivery_tolerance_pct").HasColumnType("numeric(7,4)").HasDefaultValue(0m);
            entity.Property(e => e.ValidFrom).HasColumnName("valid_from");
            entity.Property(e => e.ValidTo).HasColumnName("valid_to");
            // R-MD-05 (D-88): one role per party, company and role type.
            entity.HasAlternateKey(e => new { e.PartyId, e.CompanyId, e.RoleType }).HasName("ak_party_role_party_company_role_type");
            // The target of item_company's preferred supplier: a role together with its company.
            entity.HasAlternateKey(e => new { e.Id, e.CompanyId }).HasName("ak_party_role_id_company_id");
            entity.HasIndex(e => e.CompanyId).HasDatabaseName("ix_party_role_company_id");
            entity.HasIndex(e => e.Currency).HasDatabaseName("ix_party_role_currency");
            entity.HasIndex(e => e.PaymentTermsId).HasDatabaseName("ix_party_role_payment_terms_id");
            entity.HasIndex(e => new { e.DefaultBillToAddressId, e.PartyId }).HasDatabaseName("ix_party_role_default_bill_to_address");
            entity.HasIndex(e => new { e.DefaultShipToAddressId, e.PartyId }).HasDatabaseName("ix_party_role_default_ship_to_address");
            entity.HasOne<Party>().WithMany().HasForeignKey(e => e.PartyId).HasConstraintName("fk_party_role_party").OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Company>().WithMany().HasForeignKey(e => e.CompanyId).HasConstraintName("fk_party_role_company").OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Currency>().WithMany().HasForeignKey(e => e.Currency).HasPrincipalKey(c => c.Code).HasConstraintName("fk_party_role_currency").OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<PaymentTerms>().WithMany().HasForeignKey(e => e.PaymentTermsId).HasConstraintName("fk_party_role_payment_terms").OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Address>().WithMany().HasForeignKey(e => new { e.DefaultBillToAddressId, e.PartyId }).HasPrincipalKey(a => new { a.Id, a.PartyId })
                .HasConstraintName("fk_party_role_default_bill_to_address").OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Address>().WithMany().HasForeignKey(e => new { e.DefaultShipToAddressId, e.PartyId }).HasPrincipalKey(a => new { a.Id, a.PartyId })
                .HasConstraintName("fk_party_role_default_ship_to_address").OnDelete(DeleteBehavior.Restrict);
            entity.ToTable(table =>
            {
                table.HasCheckConstraint("ck_party_role_role_type", "role_type IN ('Customer', 'Supplier', 'Carrier')");
                table.HasCheckConstraint("ck_party_role_status", "status IN ('Active', 'Blocked', 'Inactive')");
                table.HasCheckConstraint("ck_party_role_party_posting_group", "party_posting_group IN ('Domestic', 'EU', 'NonEU')");
                table.HasCheckConstraint("ck_party_role_vat_status", "vat_status IN ('Registered', 'NotRegistered')");
                table.HasCheckConstraint("ck_party_role_incoterm", "incoterm IS NULL OR incoterm IN ('EXW', 'FCA', 'CPT', 'CIP', 'DAP', 'DPU', 'DDP', 'FAS', 'FOB', 'CFR', 'CIF')");
                // A NaN is above every number for PostgreSQL, so BETWEEN refuses it.
                table.HasCheckConstraint("ck_party_role_over_delivery_tolerance_pct", "over_delivery_tolerance_pct BETWEEN 0 AND 100");
                table.HasCheckConstraint("ck_party_role_validity", "isfinite(valid_from) AND (valid_to IS NULL OR (isfinite(valid_to) AND valid_to > valid_from))");
            });
        });

        modelBuilder.Entity<ChartOfAccounts>(entity =>
        {
            Common(entity, "chart_of_accounts");
            entity.Property(e => e.Code).HasColumnName("code").HasMaxLength(CodeLength);
            entity.Property(e => e.Name).HasColumnName("name").HasMaxLength(NameLength);
            entity.Property(e => e.Template).HasColumnName("template").HasMaxLength(NameLength);
            entity.HasIndex(e => e.Code).IsUnique().HasDatabaseName("ux_chart_of_accounts_code");
        });

        modelBuilder.Entity<Company>(entity =>
        {
            Common(entity, "company");
            entity.Property(e => e.Code).HasColumnName("code").HasMaxLength(CodeLength);
            entity.Property(e => e.PartyId).HasColumnName("party_id");
            entity.Property(e => e.LegalName).HasColumnName("legal_name").HasMaxLength(NameLength);
            entity.Property(e => e.OrganisationNumber).HasColumnName("organisation_number").HasMaxLength(50);
            entity.Property(e => e.OrganisationNumberNormalised).HasColumnName("organisation_number_normalised").HasMaxLength(50);
            entity.Property(e => e.VatNumber).HasColumnName("vat_number").HasMaxLength(50);
            entity.Property(e => e.CountryCode).HasColumnName("country_code").HasMaxLength(2);
            entity.Property(e => e.BaseCurrency).HasColumnName("base_currency").HasMaxLength(3);
            entity.Property(e => e.TimeZone).HasColumnName("time_zone").HasMaxLength(64);
            entity.Property(e => e.FiscalYearStartMonth).HasColumnName("fiscal_year_start_month");
            entity.Property(e => e.ChartOfAccountsId).HasColumnName("chart_of_accounts_id");
            entity.Property(e => e.RoundingMode).HasColumnName("rounding_mode").HasMaxLength(20);
            entity.Property(e => e.TaxRoundingLevel).HasColumnName("tax_rounding_level").HasMaxLength(20);
            entity.Property(e => e.PaymentTolerance).HasColumnName("payment_tolerance").HasColumnType("numeric(20,4)");
            entity.Property(e => e.Status).HasColumnName("status").HasMaxLength(20);
            entity.HasIndex(e => e.Code).IsUnique().HasDatabaseName("ux_company_code");
            // D-64: a party is the own party of at most one company; two companies never share an organisation number in one country (R-MD-05).
            entity.HasIndex(e => e.PartyId).IsUnique().HasDatabaseName("ux_company_party");
            entity.HasIndex(e => new { e.CountryCode, e.OrganisationNumberNormalised }).IsUnique().HasDatabaseName("ux_company_country_organisation_number");
            entity.HasOne<Party>().WithMany().HasForeignKey(e => e.PartyId).HasConstraintName("fk_company_party").OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ChartOfAccounts>().WithMany().HasForeignKey(e => e.ChartOfAccountsId).HasConstraintName("fk_company_chart_of_accounts").OnDelete(DeleteBehavior.Restrict);
            // D-69 (milestone 2 step 5, P5-11): a posting profile rule references (id, chart_of_accounts_id), so its chart is its company's.
            entity.HasAlternateKey(e => new { e.Id, e.ChartOfAccountsId }).HasName("ak_company_id_chart_of_accounts");
            entity.ToTable(table =>
            {
                table.HasCheckConstraint("ck_company_status", "status IN ('Active', 'Inactive')");
                table.HasCheckConstraint("ck_company_rounding_mode", "rounding_mode IN ('HalfAwayFromZero', 'HalfEven')");
                table.HasCheckConstraint("ck_company_tax_rounding_level", "tax_rounding_level IN ('Line', 'Document')");
                table.HasCheckConstraint("ck_company_fiscal_year_start_month", "fiscal_year_start_month BETWEEN 1 AND 12");
            });
        });

        modelBuilder.Entity<Site>(entity =>
        {
            Common(entity, "site");
            entity.Property(e => e.CompanyId).HasColumnName("company_id");
            entity.Property(e => e.Code).HasColumnName("code").HasMaxLength(CodeLength);
            entity.Property(e => e.Name).HasColumnName("name").HasMaxLength(NameLength);
            entity.Property(e => e.AddressId).HasColumnName("address_id");
            entity.Property(e => e.TimeZone).HasColumnName("time_zone").HasMaxLength(64);
            entity.HasIndex(e => new { e.CompanyId, e.Code }).IsUnique().HasDatabaseName("ux_site_company_code");
            // Company scope: (id, company_id) is the target of the warehouse's composite foreign key.
            entity.HasAlternateKey(e => new { e.Id, e.CompanyId }).HasName("ak_site_id_company_id");
            entity.HasOne<Company>().WithMany().HasForeignKey(e => e.CompanyId).HasConstraintName("fk_site_company").OnDelete(DeleteBehavior.Restrict);
            // D-88: the address exists; that it belongs to the company's own party is checked by the SITE commands.
            entity.HasIndex(e => e.AddressId).HasDatabaseName("ix_site_address_id");
            entity.HasOne<Address>().WithMany().HasForeignKey(e => e.AddressId).HasConstraintName("fk_site_address").OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<Warehouse>(entity =>
        {
            Common(entity, "warehouse");
            entity.Property(e => e.SiteId).HasColumnName("site_id");
            entity.Property(e => e.CompanyId).HasColumnName("company_id");
            entity.Property(e => e.Code).HasColumnName("code").HasMaxLength(CodeLength);
            entity.Property(e => e.Name).HasColumnName("name").HasMaxLength(NameLength);
            entity.Property(e => e.IsDefault).HasColumnName("is_default");
            entity.Property(e => e.Status).HasColumnName("status").HasMaxLength(20);
            entity.HasIndex(e => new { e.CompanyId, e.Code }).IsUnique().HasDatabaseName("ux_warehouse_company_code");
            entity.HasIndex(e => e.SiteId).IsUnique().HasDatabaseName("ux_warehouse_site_default").HasFilter("is_default");
            // Company scope: the stored company must be the site's company (Conventions, Company scope).
            entity.HasOne<Site>().WithMany().HasForeignKey(e => new { e.SiteId, e.CompanyId }).HasPrincipalKey(s => new { s.Id, s.CompanyId })
                .HasConstraintName("fk_warehouse_site_company").OnDelete(DeleteBehavior.Restrict);
            entity.ToTable(table => table.HasCheckConstraint("ck_warehouse_status", "status IN ('Active', 'Blocked', 'Inactive')"));
        });

        modelBuilder.Entity<FiscalYear>(entity =>
        {
            Common(entity, "fiscal_year");
            entity.Property(e => e.CompanyId).HasColumnName("company_id");
            entity.Property(e => e.Code).HasColumnName("code").HasMaxLength(CodeLength);
            entity.Property(e => e.StartDate).HasColumnName("start_date");
            entity.Property(e => e.EndDate).HasColumnName("end_date");
            entity.Property(e => e.Status).HasColumnName("status").HasMaxLength(20);
            entity.HasIndex(e => new { e.CompanyId, e.Code }).IsUnique().HasDatabaseName("ux_fiscal_year_company_code");
            entity.HasAlternateKey(e => new { e.Id, e.CompanyId }).HasName("ak_fiscal_year_id_company_id");
            entity.HasOne<Company>().WithMany().HasForeignKey(e => e.CompanyId).HasConstraintName("fk_fiscal_year_company").OnDelete(DeleteBehavior.Restrict);
            entity.ToTable(table =>
            {
                table.HasCheckConstraint("ck_fiscal_year_status", "status IN ('Open', 'Closed')");
                table.HasCheckConstraint("ck_fiscal_year_dates", "start_date <= end_date");
            });
        });

        modelBuilder.Entity<FiscalPeriod>(entity =>
        {
            Common(entity, "fiscal_period");
            entity.Property(e => e.FiscalYearId).HasColumnName("fiscal_year_id");
            entity.Property(e => e.CompanyId).HasColumnName("company_id");
            entity.Property(e => e.PeriodNumber).HasColumnName("period_number");
            entity.Property(e => e.StartDate).HasColumnName("start_date");
            entity.Property(e => e.EndDate).HasColumnName("end_date");
            entity.Property(e => e.Status).HasColumnName("status").HasMaxLength(20);
            entity.HasIndex(e => new { e.FiscalYearId, e.PeriodNumber }).IsUnique().HasDatabaseName("ux_fiscal_period_year_number");
            entity.HasIndex(e => new { e.CompanyId, e.StartDate }).HasDatabaseName("ix_fiscal_period_company_start");
            // Company scope: the stored company must be the fiscal year's company (Conventions, Company scope).
            entity.HasOne<FiscalYear>().WithMany().HasForeignKey(e => new { e.FiscalYearId, e.CompanyId }).HasPrincipalKey(y => new { y.Id, y.CompanyId })
                .HasConstraintName("fk_fiscal_period_year_company").OnDelete(DeleteBehavior.Restrict);
            entity.ToTable(table =>
            {
                table.HasCheckConstraint("ck_fiscal_period_status", "status IN ('Open', 'SoftClosed', 'Closed')");
                table.HasCheckConstraint("ck_fiscal_period_number", "period_number BETWEEN 1 AND 18");
                table.HasCheckConstraint("ck_fiscal_period_dates", "start_date <= end_date");
            });
        });
    }

    /// <summary>The common fields of every master data entity (Conventions).</summary>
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
