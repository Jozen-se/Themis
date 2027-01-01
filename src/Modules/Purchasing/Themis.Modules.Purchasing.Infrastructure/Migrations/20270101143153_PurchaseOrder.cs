using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Themis.Modules.Purchasing.Infrastructure.Migrations;

/// <summary>
/// Milestone 3 step 5, release 5-2 (D-90, D-16): the first tables of a process module. purchasing.purchase_order and purchasing.purchase_order_line
/// hold what only the purchase order has, one to one with kernel.document and kernel.document_line, whose company travels with the key. Both have a
/// company, so they get the row-level security of every such table (D-79) for themis_purchasing, and explicit grants without DELETE, as literal
/// text. The policies call kernel.company_visible and kernel.company_writable, so the module's role gets EXECUTE on these two. incoterm_place is
/// the id of a row of kernel.personal_data_value (S5-7), without a foreign key, as every such reference. released_at and
/// over_receipt_tolerance_pct are written by nothing before RELEASE is built (release 5-3). The foreign keys take SHARE ROW EXCLUSIVE on the four
/// kernel tables they name until the migration commits; no existing row is read or changed. Fixed once merged (RR-39).
/// </summary>
internal sealed partial class PurchaseOrder : Migration
{
    private static readonly string[] KeyColumns = ["id", "company_id"];
    private static readonly string[] LineOrderColumns = ["purchase_order_id", "company_id"];

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(
            name: "purchasing");

        migrationBuilder.CreateTable(
            name: "purchase_order",
            schema: "purchasing",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                company_id = table.Column<Guid>(type: "uuid", nullable: false),
                requested_receipt_date = table.Column<DateOnly>(type: "date", nullable: true),
                incoterm = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: true),
                incoterm_place = table.Column<Guid>(type: "uuid", nullable: true),
                payment_terms_id = table.Column<Guid>(type: "uuid", nullable: true),
                supplier_address_id = table.Column<Guid>(type: "uuid", nullable: true),
                released_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_by = table.Column<Guid>(type: "uuid", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_by = table.Column<Guid>(type: "uuid", nullable: false),
                version = table.Column<long>(type: "bigint", nullable: false, defaultValue: 1L),
                extension = table.Column<string>(type: "jsonb", nullable: false, defaultValueSql: "'{}'::jsonb")
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_purchase_order", x => x.id);
                table.UniqueConstraint("ak_purchase_order_id_company_id", x => new { x.id, x.company_id });
                table.CheckConstraint("ck_purchase_order_dates_finite", "(requested_receipt_date IS NULL OR isfinite(requested_receipt_date)) AND (released_at IS NULL OR isfinite(released_at))");
                table.CheckConstraint("ck_purchase_order_incoterm", "incoterm IS NULL OR incoterm IN ('EXW', 'FCA', 'CPT', 'CIP', 'DAP', 'DPU', 'DDP', 'FAS', 'FOB', 'CFR', 'CIF')");
                table.ForeignKey(
                    name: "fk_purchase_order_document_company",
                    columns: x => new { x.id, x.company_id },
                    principalSchema: "kernel",
                    principalTable: "document",
                    principalColumns: KeyColumns,
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "fk_purchase_order_payment_terms",
                    column: x => x.payment_terms_id,
                    principalSchema: "kernel",
                    principalTable: "payment_terms",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "fk_purchase_order_supplier_address",
                    column: x => x.supplier_address_id,
                    principalSchema: "kernel",
                    principalTable: "address",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "purchase_order_line",
            schema: "purchasing",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                purchase_order_id = table.Column<Guid>(type: "uuid", nullable: false),
                company_id = table.Column<Guid>(type: "uuid", nullable: false),
                expected_date = table.Column<DateOnly>(type: "date", nullable: true),
                over_receipt_tolerance_pct = table.Column<decimal>(type: "numeric(7,4)", nullable: true),
                supplier_item_number = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_by = table.Column<Guid>(type: "uuid", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_by = table.Column<Guid>(type: "uuid", nullable: false),
                version = table.Column<long>(type: "bigint", nullable: false, defaultValue: 1L),
                extension = table.Column<string>(type: "jsonb", nullable: false, defaultValueSql: "'{}'::jsonb")
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_purchase_order_line", x => x.id);
                table.UniqueConstraint("ak_purchase_order_line_id_company_id", x => new { x.id, x.company_id });
                table.CheckConstraint("ck_purchase_order_line_expected_date_finite", "expected_date IS NULL OR isfinite(expected_date)");
                table.CheckConstraint("ck_purchase_order_line_over_receipt_tolerance_pct", "over_receipt_tolerance_pct IS NULL OR over_receipt_tolerance_pct BETWEEN 0 AND 100");
                table.CheckConstraint("ck_purchase_order_line_supplier_item_number", "supplier_item_number IS NULL OR btrim(supplier_item_number) <> ''");
                table.ForeignKey(
                    name: "fk_purchase_order_line_document_line_company",
                    columns: x => new { x.id, x.company_id },
                    principalSchema: "kernel",
                    principalTable: "document_line",
                    principalColumns: KeyColumns,
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "fk_purchase_order_line_order_company",
                    columns: x => new { x.purchase_order_id, x.company_id },
                    principalSchema: "purchasing",
                    principalTable: "purchase_order",
                    principalColumns: KeyColumns,
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "ix_purchase_order_payment_terms_id",
            schema: "purchasing",
            table: "purchase_order",
            column: "payment_terms_id");

        migrationBuilder.CreateIndex(
            name: "ix_purchase_order_supplier_address_id",
            schema: "purchasing",
            table: "purchase_order",
            column: "supplier_address_id");

        migrationBuilder.CreateIndex(
            name: "ix_purchase_order_line_order",
            schema: "purchasing",
            table: "purchase_order_line",
            columns: LineOrderColumns);

        // D-79: the row-level security of a table with a company, literal since a merged migration is fixed (RR-39).
        migrationBuilder.Sql("ALTER TABLE purchasing.purchase_order ENABLE ROW LEVEL SECURITY;");
        migrationBuilder.Sql("ALTER TABLE purchasing.purchase_order FORCE ROW LEVEL SECURITY;");
        migrationBuilder.Sql("CREATE POLICY rls_migrator_all ON purchasing.purchase_order AS PERMISSIVE FOR ALL TO themis_migrator USING (true) WITH CHECK (true);");
        migrationBuilder.Sql("CREATE POLICY rls_purchasing_select ON purchasing.purchase_order AS PERMISSIVE FOR SELECT TO themis_purchasing USING (kernel.company_visible(company_id));");
        migrationBuilder.Sql("CREATE POLICY rls_purchasing_insert ON purchasing.purchase_order AS PERMISSIVE FOR INSERT TO themis_purchasing WITH CHECK (kernel.company_writable(company_id));");
        migrationBuilder.Sql("CREATE POLICY rls_purchasing_update ON purchasing.purchase_order AS PERMISSIVE FOR UPDATE TO themis_purchasing USING (kernel.company_writable(company_id)) WITH CHECK (kernel.company_writable(company_id));");
        migrationBuilder.Sql("CREATE POLICY rls_purchasing_delete ON purchasing.purchase_order AS PERMISSIVE FOR DELETE TO themis_purchasing USING (kernel.company_writable(company_id));");

        migrationBuilder.Sql("ALTER TABLE purchasing.purchase_order_line ENABLE ROW LEVEL SECURITY;");
        migrationBuilder.Sql("ALTER TABLE purchasing.purchase_order_line FORCE ROW LEVEL SECURITY;");
        migrationBuilder.Sql("CREATE POLICY rls_migrator_all ON purchasing.purchase_order_line AS PERMISSIVE FOR ALL TO themis_migrator USING (true) WITH CHECK (true);");
        migrationBuilder.Sql("CREATE POLICY rls_purchasing_select ON purchasing.purchase_order_line AS PERMISSIVE FOR SELECT TO themis_purchasing USING (kernel.company_visible(company_id));");
        migrationBuilder.Sql("CREATE POLICY rls_purchasing_insert ON purchasing.purchase_order_line AS PERMISSIVE FOR INSERT TO themis_purchasing WITH CHECK (kernel.company_writable(company_id));");
        migrationBuilder.Sql("CREATE POLICY rls_purchasing_update ON purchasing.purchase_order_line AS PERMISSIVE FOR UPDATE TO themis_purchasing USING (kernel.company_writable(company_id)) WITH CHECK (kernel.company_writable(company_id));");
        migrationBuilder.Sql("CREATE POLICY rls_purchasing_delete ON purchasing.purchase_order_line AS PERMISSIVE FOR DELETE TO themis_purchasing USING (kernel.company_writable(company_id));");

        // Explicit grants per table, literal as well; PurchasingPrivileges is the expected state the I-14 test checks. The policies need the two functions.
        migrationBuilder.Sql("GRANT SELECT, INSERT, UPDATE ON \"purchasing\".\"purchase_order\" TO \"themis_purchasing\";");
        migrationBuilder.Sql("GRANT SELECT, INSERT, UPDATE ON \"purchasing\".\"purchase_order_line\" TO \"themis_purchasing\";");
        migrationBuilder.Sql("GRANT EXECUTE ON FUNCTION kernel.company_visible(uuid), kernel.company_writable(uuid) TO themis_purchasing;");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "purchase_order_line",
            schema: "purchasing");

        migrationBuilder.DropTable(
            name: "purchase_order",
            schema: "purchasing");

        migrationBuilder.Sql("REVOKE EXECUTE ON FUNCTION kernel.company_visible(uuid), kernel.company_writable(uuid) FROM themis_purchasing;");
    }
}
