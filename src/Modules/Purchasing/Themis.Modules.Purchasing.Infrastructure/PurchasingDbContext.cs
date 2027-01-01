using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Themis.Kernel.Contracts.Persistence;
using Themis.Modules.Purchasing.Contracts;
using Themis.Modules.Purchasing.Domain;

namespace Themis.Modules.Purchasing.Infrastructure;

/// <summary>
/// The Purchasing module's data context (D-26), enlisted in the command's connection and transaction (D-41). Every
/// asynchronous statement switches to themis_purchasing first through <see cref="PurchasingRoleInterceptor"/> (R-DB-01,
/// RR-62). It maps the module's tables; the kernel tables its foreign keys name are in the model as keys only, are never part of a
/// migration of the module, and are refused to its role.
/// </summary>
internal sealed class PurchasingDbContext : DbContext
{
    /// <summary>The module's own history of migrations, beside the kernel's (S5-5, D-90).</summary>
    public const string MigrationsHistoryTable = "__ef_migrations_history";

    private const string KernelSchema = "kernel";

    public PurchasingDbContext(DbContextOptions<PurchasingDbContext> options)
        : base(options)
    {
    }

    public DbSet<PurchaseOrder> PurchaseOrders => Set<PurchaseOrder>();

    public DbSet<PurchaseOrderLine> PurchaseOrderLines => Set<PurchaseOrderLine>();

    public static async Task<PurchasingDbContext> OnUnitOfWorkAsync(IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        UnitOfWorkConnection shared = await unitOfWork.ForRoleAsync(PurchasingRoleInterceptor.Role, cancellationToken);
        DbContextOptions<PurchasingDbContext> options = new DbContextOptionsBuilder<PurchasingDbContext>()
            .UseNpgsql(shared.Connection)
            .AddInterceptors(new PurchasingRoleInterceptor(unitOfWork))
            .Options;
        PurchasingDbContext context = new(options);
        await context.Database.UseTransactionAsync(shared.Transaction, cancellationToken);
        return context;
    }

    /// <summary>The context Themis.Migrator uses: its own connection as themis_migrator, no role switching.</summary>
    public static PurchasingDbContext ForMigrations(string migratorConnectionString) => new(
        new DbContextOptionsBuilder<PurchasingDbContext>()
            .UseNpgsql(migratorConnectionString, npgsql => npgsql.MigrationsHistoryTable(MigrationsHistoryTable, PurchasingContracts.SchemaName))
            .Options);

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(PurchasingContracts.SchemaName);
        KernelKey<KernelDocument>(modelBuilder, "document", "ak_document_id_company_id");
        KernelKey<KernelDocumentLine>(modelBuilder, "document_line", "ak_document_line_id_company_id");
        KernelTable<KernelPaymentTerms>(modelBuilder, "payment_terms");
        KernelTable<KernelAddress>(modelBuilder, "address");

        modelBuilder.Entity<PurchaseOrder>(entity =>
        {
            Common(entity, "purchase_order");
            entity.Property(e => e.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(e => e.CompanyId).HasColumnName("company_id");
            entity.Property(e => e.RequestedReceiptDate).HasColumnName("requested_receipt_date");
            entity.Property(e => e.Incoterm).HasColumnName("incoterm").HasMaxLength(3);
            // S5-7, D-73: the id of the value's row in kernel.personal_data_value, without a foreign key, as every such reference of the kernel's own.
            entity.Property(e => e.IncotermPlace).HasColumnName("incoterm_place");
            entity.Property(e => e.PaymentTermsId).HasColumnName("payment_terms_id");
            entity.Property(e => e.SupplierAddressId).HasColumnName("supplier_address_id");
            entity.Property(e => e.ReleasedAt).HasColumnName("released_at");
            entity.Property(e => e.CreatedAt).HasColumnName("created_at");
            entity.Property(e => e.CreatedBy).HasColumnName("created_by");
            entity.Property(e => e.UpdatedAt).HasColumnName("updated_at");
            entity.Property(e => e.UpdatedBy).HasColumnName("updated_by");
            entity.HasAlternateKey(e => new { e.Id, e.CompanyId }).HasName("ak_purchase_order_id_company_id");
            entity.HasIndex(e => e.PaymentTermsId).HasDatabaseName("ix_purchase_order_payment_terms_id");
            entity.HasIndex(e => e.SupplierAddressId).HasDatabaseName("ix_purchase_order_supplier_address_id");
            // D-16: one-to-one with the kernel document, whose company travels with it (Company scope convention).
            entity.HasOne<KernelDocument>().WithOne().HasForeignKey<PurchaseOrder>(e => new { e.Id, e.CompanyId }).HasPrincipalKey<KernelDocument>(d => new { d.Id, d.CompanyId })
                .HasConstraintName("fk_purchase_order_document_company").OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<KernelPaymentTerms>().WithMany().HasForeignKey(e => e.PaymentTermsId).HasConstraintName("fk_purchase_order_payment_terms").OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<KernelAddress>().WithMany().HasForeignKey(e => e.SupplierAddressId).HasConstraintName("fk_purchase_order_supplier_address").OnDelete(DeleteBehavior.Restrict);
            entity.ToTable(table =>
            {
                table.HasCheckConstraint("ck_purchase_order_incoterm", $"incoterm IS NULL OR incoterm IN ({string.Join(", ", Incoterms.All.Select(code => $"'{code}'"))})");
                table.HasCheckConstraint("ck_purchase_order_dates_finite", "(requested_receipt_date IS NULL OR isfinite(requested_receipt_date)) AND (released_at IS NULL OR isfinite(released_at))");
            });
        });

        modelBuilder.Entity<PurchaseOrderLine>(entity =>
        {
            Common(entity, "purchase_order_line");
            entity.Property(e => e.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(e => e.PurchaseOrderId).HasColumnName("purchase_order_id");
            entity.Property(e => e.CompanyId).HasColumnName("company_id");
            entity.Property(e => e.ExpectedDate).HasColumnName("expected_date");
            entity.Property(e => e.OverReceiptTolerancePct).HasColumnName("over_receipt_tolerance_pct").HasColumnType("numeric(7,4)");
            entity.Property(e => e.SupplierItemNumber).HasColumnName("supplier_item_number").HasMaxLength(40);
            entity.Property(e => e.CreatedAt).HasColumnName("created_at");
            entity.Property(e => e.CreatedBy).HasColumnName("created_by");
            entity.Property(e => e.UpdatedAt).HasColumnName("updated_at");
            entity.Property(e => e.UpdatedBy).HasColumnName("updated_by");
            entity.HasAlternateKey(e => new { e.Id, e.CompanyId }).HasName("ak_purchase_order_line_id_company_id");
            entity.HasIndex(e => new { e.PurchaseOrderId, e.CompanyId }).HasDatabaseName("ix_purchase_order_line_order");
            entity.HasOne<KernelDocumentLine>().WithOne().HasForeignKey<PurchaseOrderLine>(e => new { e.Id, e.CompanyId }).HasPrincipalKey<KernelDocumentLine>(l => new { l.Id, l.CompanyId })
                .HasConstraintName("fk_purchase_order_line_document_line_company").OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<PurchaseOrder>().WithMany().HasForeignKey(e => new { e.PurchaseOrderId, e.CompanyId }).HasPrincipalKey(o => new { o.Id, o.CompanyId })
                .HasConstraintName("fk_purchase_order_line_order_company").OnDelete(DeleteBehavior.Restrict);
            entity.ToTable(table =>
            {
                table.HasCheckConstraint("ck_purchase_order_line_expected_date_finite", "expected_date IS NULL OR isfinite(expected_date)");
                table.HasCheckConstraint("ck_purchase_order_line_over_receipt_tolerance_pct", "over_receipt_tolerance_pct IS NULL OR over_receipt_tolerance_pct BETWEEN 0 AND 100");
                table.HasCheckConstraint("ck_purchase_order_line_supplier_item_number", "supplier_item_number IS NULL OR btrim(supplier_item_number) <> ''");
            });
        });
    }

    /// <summary>Table, key and the customer field of R-EXT-01, which no code of the module reads or writes.</summary>
    private static void Common<T>(EntityTypeBuilder<T> entity, string table)
        where T : class
    {
        entity.ToTable(table);
        entity.HasKey("Id").HasName($"pk_{table}");
        entity.Property<long>("Version").HasColumnName("version").HasDefaultValue(1L).ValueGeneratedNever();
        entity.Property<string>("Extension").IsRequired().HasColumnName("extension").HasColumnType("jsonb").HasDefaultValueSql("'{}'::jsonb").Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
    }

    private static void KernelTable<T>(ModelBuilder modelBuilder, string table)
        where T : class
    {
        EntityTypeBuilder<T> entity = modelBuilder.Entity<T>();
        entity.ToTable(table, KernelSchema, builder => builder.ExcludeFromMigrations());
        entity.HasKey("Id").HasName($"pk_{table}");
        entity.Property<Guid>("Id").HasColumnName("id").ValueGeneratedNever();
    }

    private static void KernelKey<T>(ModelBuilder modelBuilder, string table, string companyKey)
        where T : class
    {
        KernelTable<T>(modelBuilder, table);
        EntityTypeBuilder<T> entity = modelBuilder.Entity<T>();
        entity.Property<Guid>("CompanyId").HasColumnName("company_id");
        entity.HasAlternateKey("Id", "CompanyId").HasName(companyKey);
    }
}

/// <summary>The keys of kernel tables the module's foreign keys name; never read or written (D-26).</summary>
internal sealed record KernelDocument(Guid Id, Guid CompanyId);

/// <inheritdoc cref="KernelDocument"/>
internal sealed record KernelDocumentLine(Guid Id, Guid CompanyId);

/// <inheritdoc cref="KernelDocument"/>
internal sealed record KernelPaymentTerms(Guid Id);

/// <inheritdoc cref="KernelDocument"/>
internal sealed record KernelAddress(Guid Id);

/// <summary>Lets the EF tooling (dotnet ef migrations add) build the context without a database.</summary>
internal sealed class PurchasingDbContextDesignTimeFactory : IDesignTimeDbContextFactory<PurchasingDbContext>
{
    public PurchasingDbContext CreateDbContext(string[] args) => PurchasingDbContext.ForMigrations(PurchasingMigrations.DesignTimeConnectionString);
}
