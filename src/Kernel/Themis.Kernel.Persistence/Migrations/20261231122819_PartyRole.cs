using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Themis.Kernel.Persistence.Migrations;

/// <summary>
/// Milestone 3 step 3, release 3-2 (D-88): kernel.party_role, what a company does with a party, one row per party, company and role type
/// (R-MD-05); and item_company.preferred_supplier_role_id, empty on every existing row, which names a role of the row's own company. The
/// new unique key of kernel.address on id and party_id is the target of a role's two default addresses, so that both are addresses of the
/// role's own party. party_role has a company, so it gets the row-level security of every such table (D-79), as literal text. Explicit grants
/// for themis_kernel, no DELETE. The new column takes ACCESS EXCLUSIVE on kernel.item_company without a rewrite; its index and foreign key
/// read that table, and the unique key reads kernel.address under ACCESS EXCLUSIVE; all locks last until the migration commits. Fixed once
/// merged (RR-39).
/// </summary>
internal sealed partial class PartyRole : Migration
{
    private static readonly string[] AddressKeyColumns = ["id", "party_id"];
    private static readonly string[] BillToColumns = ["default_bill_to_address_id", "party_id"];
    private static readonly string[] ShipToColumns = ["default_ship_to_address_id", "party_id"];
    private static readonly string[] PreferredSupplierColumns = ["preferred_supplier_role_id", "company_id"];
    private static readonly string[] RoleKeyColumns = ["id", "company_id"];

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "preferred_supplier_role_id",
            schema: "kernel",
            table: "item_company",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddUniqueConstraint(
            name: "ak_address_id_party_id",
            schema: "kernel",
            table: "address",
            columns: AddressKeyColumns);

        migrationBuilder.CreateTable(
            name: "party_role",
            schema: "kernel",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                party_id = table.Column<Guid>(type: "uuid", nullable: false),
                company_id = table.Column<Guid>(type: "uuid", nullable: false),
                role_type = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                payment_terms_id = table.Column<Guid>(type: "uuid", nullable: false),
                party_posting_group = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                vat_status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                incoterm = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: true),
                incoterm_place = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                default_bill_to_address_id = table.Column<Guid>(type: "uuid", nullable: true),
                default_ship_to_address_id = table.Column<Guid>(type: "uuid", nullable: true),
                complete_delivery_only = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                over_delivery_tolerance_pct = table.Column<decimal>(type: "numeric(7,4)", nullable: false, defaultValue: 0m),
                valid_from = table.Column<DateOnly>(type: "date", nullable: false),
                valid_to = table.Column<DateOnly>(type: "date", nullable: true),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_by = table.Column<Guid>(type: "uuid", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_by = table.Column<Guid>(type: "uuid", nullable: false),
                version = table.Column<long>(type: "bigint", nullable: false, defaultValue: 1L),
                extension = table.Column<string>(type: "jsonb", nullable: false, defaultValueSql: "'{}'::jsonb")
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_party_role", x => x.id);
                table.UniqueConstraint("ak_party_role_id_company_id", x => new { x.id, x.company_id });
                table.UniqueConstraint("ak_party_role_party_company_role_type", x => new { x.party_id, x.company_id, x.role_type });
                table.CheckConstraint("ck_party_role_incoterm", "incoterm IS NULL OR incoterm IN ('EXW', 'FCA', 'CPT', 'CIP', 'DAP', 'DPU', 'DDP', 'FAS', 'FOB', 'CFR', 'CIF')");
                table.CheckConstraint("ck_party_role_over_delivery_tolerance_pct", "over_delivery_tolerance_pct BETWEEN 0 AND 100");
                table.CheckConstraint("ck_party_role_party_posting_group", "party_posting_group IN ('Domestic', 'EU', 'NonEU')");
                table.CheckConstraint("ck_party_role_role_type", "role_type IN ('Customer', 'Supplier', 'Carrier')");
                table.CheckConstraint("ck_party_role_status", "status IN ('Active', 'Blocked', 'Inactive')");
                table.CheckConstraint("ck_party_role_validity", "isfinite(valid_from) AND (valid_to IS NULL OR (isfinite(valid_to) AND valid_to > valid_from))");
                table.CheckConstraint("ck_party_role_vat_status", "vat_status IN ('Registered', 'NotRegistered')");
                table.ForeignKey(
                    name: "fk_party_role_company",
                    column: x => x.company_id,
                    principalSchema: "kernel",
                    principalTable: "company",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "fk_party_role_currency",
                    column: x => x.currency,
                    principalSchema: "kernel",
                    principalTable: "currency",
                    principalColumn: "code",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "fk_party_role_default_bill_to_address",
                    columns: x => new { x.default_bill_to_address_id, x.party_id },
                    principalSchema: "kernel",
                    principalTable: "address",
                    principalColumns: AddressKeyColumns,
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "fk_party_role_default_ship_to_address",
                    columns: x => new { x.default_ship_to_address_id, x.party_id },
                    principalSchema: "kernel",
                    principalTable: "address",
                    principalColumns: AddressKeyColumns,
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "fk_party_role_party",
                    column: x => x.party_id,
                    principalSchema: "kernel",
                    principalTable: "party",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "fk_party_role_payment_terms",
                    column: x => x.payment_terms_id,
                    principalSchema: "kernel",
                    principalTable: "payment_terms",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "ix_item_company_preferred_supplier_role",
            schema: "kernel",
            table: "item_company",
            columns: PreferredSupplierColumns);

        migrationBuilder.CreateIndex(
            name: "ix_party_role_company_id",
            schema: "kernel",
            table: "party_role",
            column: "company_id");

        migrationBuilder.CreateIndex(
            name: "ix_party_role_currency",
            schema: "kernel",
            table: "party_role",
            column: "currency");

        migrationBuilder.CreateIndex(
            name: "ix_party_role_default_bill_to_address",
            schema: "kernel",
            table: "party_role",
            columns: BillToColumns);

        migrationBuilder.CreateIndex(
            name: "ix_party_role_default_ship_to_address",
            schema: "kernel",
            table: "party_role",
            columns: ShipToColumns);

        migrationBuilder.CreateIndex(
            name: "ix_party_role_payment_terms_id",
            schema: "kernel",
            table: "party_role",
            column: "payment_terms_id");

        migrationBuilder.AddForeignKey(
            name: "fk_item_company_preferred_supplier",
            schema: "kernel",
            table: "item_company",
            columns: PreferredSupplierColumns,
            principalSchema: "kernel",
            principalTable: "party_role",
            principalColumns: RoleKeyColumns,
            onDelete: ReferentialAction.Restrict);

        // Row-level security on company scope (D-28, D-79), as migration RowLevelSecurity gave the tables before it; literal text (RR-39).
        migrationBuilder.Sql("ALTER TABLE kernel.party_role ENABLE ROW LEVEL SECURITY;");
        migrationBuilder.Sql("ALTER TABLE kernel.party_role FORCE ROW LEVEL SECURITY;");
        migrationBuilder.Sql("CREATE POLICY rls_migrator_all ON kernel.party_role AS PERMISSIVE FOR ALL TO themis_migrator USING (true) WITH CHECK (true);");
        migrationBuilder.Sql("CREATE POLICY rls_kernel_select ON kernel.party_role AS PERMISSIVE FOR SELECT TO themis_kernel USING (kernel.company_visible(company_id));");
        migrationBuilder.Sql("CREATE POLICY rls_kernel_insert ON kernel.party_role AS PERMISSIVE FOR INSERT TO themis_kernel WITH CHECK (kernel.company_writable(company_id));");
        migrationBuilder.Sql("CREATE POLICY rls_kernel_update ON kernel.party_role AS PERMISSIVE FOR UPDATE TO themis_kernel USING (kernel.company_writable(company_id)) WITH CHECK (kernel.company_writable(company_id));");
        migrationBuilder.Sql("CREATE POLICY rls_kernel_delete ON kernel.party_role AS PERMISSIVE FOR DELETE TO themis_kernel USING (kernel.company_writable(company_id));");

        // Explicit grants per table as literal text, fixed once merged (RR-39); the privilege matrix is the expected state the I-14 test checks.
        migrationBuilder.Sql("GRANT SELECT, INSERT, UPDATE ON \"kernel\".\"party_role\" TO \"themis_kernel\";");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "fk_item_company_preferred_supplier",
            schema: "kernel",
            table: "item_company");

        migrationBuilder.DropTable(
            name: "party_role",
            schema: "kernel");

        migrationBuilder.DropIndex(
            name: "ix_item_company_preferred_supplier_role",
            schema: "kernel",
            table: "item_company");

        migrationBuilder.DropUniqueConstraint(
            name: "ak_address_id_party_id",
            schema: "kernel",
            table: "address");

        migrationBuilder.DropColumn(
            name: "preferred_supplier_role_id",
            schema: "kernel",
            table: "item_company");
    }
}
