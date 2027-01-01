using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Themis.Kernel.Persistence.Migrations;

/// <summary>
/// Milestone 3 step 5, release 5-1 (D-90, C-22): what the document contract needs for the purchase order. kernel.document gains the party
/// role, the exchange rate and the three address snapshots; kernel.document_line the price fields, the line net amount and the open
/// quantity, all empty on every existing row. The line's unit loses its foreign key, because it may be the code of an item unit (S5-3).
/// kernel.document_link is new and has a company, so it gets the row-level security of every such table (D-79), as literal text, and explicit
/// grants for themis_kernel, no DELETE. kernel.document_type_status.open is true on the Draft of the kernel's three posting types, one
/// SYSTEM.MIGRATE event per row (D-51). The two large tables are changed last, in one statement each, so that their checks share one scan:
/// ACCESS EXCLUSIVE on kernel.document and kernel.document_line and SHARE ROW EXCLUSIVE on kernel.party_role last until the migration
/// commits, and no document is written or read meanwhile. Fixed once merged (RR-39).
/// </summary>
internal sealed partial class DocumentContractPurchaseOrder : Migration
{
    /// <summary>The system user of every seeded row (WellKnownUsers.System), as literal text so the migration never reads code.</summary>
    private const string SystemUserId = "00000000-0000-7000-8000-000000000001";

    private const string CommandId = "00000000-0000-7000-8000-000000000e00";

    private static readonly string[] LineKeyColumns = ["id", "company_id"];
    private static readonly string[] FromLineColumns = ["from_line_id", "company_id"];
    private static readonly string[] ToLineColumns = ["to_line_id", "company_id"];
    private static readonly string[] LinesTypeColumns = ["from_line_id", "to_line_id", "link_type"];

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "open",
            schema: "kernel",
            table: "document_type_status",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        // D-90 (S5-9): a draft of the kernel's three posting types still has something to come.
        migrationBuilder.Sql(
            "WITH changed AS (UPDATE kernel.document_type_status SET open = true, updated_at = now(), updated_by = '" + SystemUserId + "', version = version + 1 " +
            "WHERE status = 'Draft' AND document_type IN ('INVENTORY_ADJUSTMENT', 'STOCK_STATUS_CHANGE', 'MANUAL_JOURNAL') RETURNING id) " +
            "INSERT INTO kernel.audit_event (id, command_id, occurred_at, user_id, command_name, entity_type, entity_id, changes) " +
            "SELECT gen_random_uuid(), '" + CommandId + "', now(), '" + SystemUserId + "', 'SYSTEM.MIGRATE', 'DocumentTypeStatus', id, " +
            "jsonb_build_object('open', jsonb_build_object('before', 'False', 'after', 'True')) FROM changed;");

        migrationBuilder.CreateTable(
            name: "document_link",
            schema: "kernel",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                company_id = table.Column<Guid>(type: "uuid", nullable: false),
                from_line_id = table.Column<Guid>(type: "uuid", nullable: false),
                to_line_id = table.Column<Guid>(type: "uuid", nullable: false),
                link_type = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                quantity_base = table.Column<decimal>(type: "numeric(20,6)", nullable: false),
                amount = table.Column<decimal>(type: "numeric(20,4)", nullable: true),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_by = table.Column<Guid>(type: "uuid", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_by = table.Column<Guid>(type: "uuid", nullable: false),
                version = table.Column<long>(type: "bigint", nullable: false, defaultValue: 1L),
                extension = table.Column<string>(type: "jsonb", nullable: false, defaultValueSql: "'{}'::jsonb")
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_document_link", x => x.id);
                table.CheckConstraint("ck_document_link_lines_differ", "from_line_id <> to_line_id");
                table.CheckConstraint("ck_document_link_quantity_base", "quantity_base > 0");
                table.CheckConstraint("ck_document_link_type", "link_type IN ('Fulfils', 'Bills', 'Corrects', 'Returns')");
                table.ForeignKey(
                    name: "fk_document_link_from_line_company",
                    columns: x => new { x.from_line_id, x.company_id },
                    principalSchema: "kernel",
                    principalTable: "document_line",
                    principalColumns: LineKeyColumns,
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "fk_document_link_to_line_company",
                    columns: x => new { x.to_line_id, x.company_id },
                    principalSchema: "kernel",
                    principalTable: "document_line",
                    principalColumns: LineKeyColumns,
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "IX_document_link_from_line_id_company_id",
            schema: "kernel",
            table: "document_link",
            columns: FromLineColumns);

        migrationBuilder.CreateIndex(
            name: "IX_document_link_to_line_id_company_id",
            schema: "kernel",
            table: "document_link",
            columns: ToLineColumns);

        migrationBuilder.CreateIndex(
            name: "ux_document_link_lines_type",
            schema: "kernel",
            table: "document_link",
            columns: LinesTypeColumns,
            unique: true);

        // Row-level security on company scope (D-28, D-79), as migration RowLevelSecurity gave the tables before it; literal text (RR-39).
        migrationBuilder.Sql("ALTER TABLE kernel.document_link ENABLE ROW LEVEL SECURITY;");
        migrationBuilder.Sql("ALTER TABLE kernel.document_link FORCE ROW LEVEL SECURITY;");
        migrationBuilder.Sql("CREATE POLICY rls_migrator_all ON kernel.document_link AS PERMISSIVE FOR ALL TO themis_migrator USING (true) WITH CHECK (true);");
        migrationBuilder.Sql("CREATE POLICY rls_kernel_select ON kernel.document_link AS PERMISSIVE FOR SELECT TO themis_kernel USING (kernel.company_visible(company_id));");
        migrationBuilder.Sql("CREATE POLICY rls_kernel_insert ON kernel.document_link AS PERMISSIVE FOR INSERT TO themis_kernel WITH CHECK (kernel.company_writable(company_id));");
        migrationBuilder.Sql("CREATE POLICY rls_kernel_update ON kernel.document_link AS PERMISSIVE FOR UPDATE TO themis_kernel USING (kernel.company_writable(company_id)) WITH CHECK (kernel.company_writable(company_id));");
        migrationBuilder.Sql("CREATE POLICY rls_kernel_delete ON kernel.document_link AS PERMISSIVE FOR DELETE TO themis_kernel USING (kernel.company_writable(company_id));");

        // Explicit grants as literal text, fixed once merged (RR-39); the privilege matrix is the expected state the I-14 test checks.
        migrationBuilder.Sql("GRANT SELECT, INSERT, UPDATE ON \"kernel\".\"document_link\" TO \"themis_kernel\";");

        // The two large tables last, one statement each: the checks of one statement share one scan of the table.
        migrationBuilder.Sql(
            "ALTER TABLE kernel.document " +
            "ADD COLUMN party_role_id uuid, " +
            "ADD COLUMN exchange_rate numeric(20,10), " +
            "ADD COLUMN bill_to_snapshot jsonb, " +
            "ADD COLUMN ship_to_snapshot jsonb, " +
            "ADD COLUMN party_address_snapshot jsonb, " +
            "ADD CONSTRAINT ck_document_exchange_rate CHECK (exchange_rate IS NULL OR exchange_rate > 0), " +
            "ADD CONSTRAINT ck_document_snapshots CHECK ((bill_to_snapshot IS NULL OR jsonb_typeof(bill_to_snapshot) = 'object') AND (ship_to_snapshot IS NULL OR jsonb_typeof(ship_to_snapshot) = 'object') AND (party_address_snapshot IS NULL OR jsonb_typeof(party_address_snapshot) = 'object')), " +
            "ADD CONSTRAINT fk_document_party_role_company FOREIGN KEY (party_role_id, company_id) REFERENCES kernel.party_role (id, company_id) ON DELETE RESTRICT;");
        migrationBuilder.Sql("CREATE INDEX \"IX_document_party_role_id_company_id\" ON kernel.document (party_role_id, company_id);");

        migrationBuilder.Sql(
            "ALTER TABLE kernel.document_line " +
            "DROP CONSTRAINT fk_document_line_unit, " +
            "DROP CONSTRAINT ck_document_line_account_line_item_fields, " +
            "ADD COLUMN unit_price numeric(20,6), " +
            "ADD COLUMN price_unit_qty numeric(20,6), " +
            "ADD COLUMN discount_pct numeric(7,4), " +
            "ADD COLUMN line_net_amount numeric(20,4), " +
            "ADD COLUMN open_quantity_base numeric(20,6), " +
            "ADD CONSTRAINT ck_document_line_account_line_item_fields CHECK (line_type <> 'Account' OR (item_id IS NULL AND quantity IS NULL AND unit_code IS NULL AND quantity_base IS NULL AND warehouse_id IS NULL AND lot_id IS NULL AND stock_status IS NULL AND to_stock_status IS NULL AND entered_unit_cost IS NULL AND unit_cost IS NULL AND cost_amount IS NULL AND unit_price IS NULL AND price_unit_qty IS NULL AND discount_pct IS NULL AND line_net_amount IS NULL AND open_quantity_base IS NULL)), " +
            "ADD CONSTRAINT ck_document_line_unit_price CHECK (unit_price IS NULL OR unit_price >= 0), " +
            "ADD CONSTRAINT ck_document_line_price_unit_qty CHECK (price_unit_qty IS NULL OR price_unit_qty > 0), " +
            "ADD CONSTRAINT ck_document_line_discount_pct CHECK (discount_pct IS NULL OR discount_pct BETWEEN 0 AND 100), " +
            "ADD CONSTRAINT ck_document_line_open_quantity_base CHECK (open_quantity_base IS NULL OR open_quantity_base >= 0);");
        migrationBuilder.Sql("DROP INDEX kernel.\"IX_document_line_unit_code\";");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "fk_document_party_role_company",
            schema: "kernel",
            table: "document");

        migrationBuilder.DropTable(
            name: "document_link",
            schema: "kernel");

        migrationBuilder.DropCheckConstraint(
            name: "ck_document_line_account_line_item_fields",
            schema: "kernel",
            table: "document_line");

        migrationBuilder.DropCheckConstraint(
            name: "ck_document_line_discount_pct",
            schema: "kernel",
            table: "document_line");

        migrationBuilder.DropCheckConstraint(
            name: "ck_document_line_open_quantity_base",
            schema: "kernel",
            table: "document_line");

        migrationBuilder.DropCheckConstraint(
            name: "ck_document_line_price_unit_qty",
            schema: "kernel",
            table: "document_line");

        migrationBuilder.DropCheckConstraint(
            name: "ck_document_line_unit_price",
            schema: "kernel",
            table: "document_line");

        migrationBuilder.DropIndex(
            name: "IX_document_party_role_id_company_id",
            schema: "kernel",
            table: "document");

        migrationBuilder.DropCheckConstraint(
            name: "ck_document_exchange_rate",
            schema: "kernel",
            table: "document");

        migrationBuilder.DropCheckConstraint(
            name: "ck_document_snapshots",
            schema: "kernel",
            table: "document");

        migrationBuilder.DropColumn(
            name: "open",
            schema: "kernel",
            table: "document_type_status");

        migrationBuilder.DropColumn(
            name: "discount_pct",
            schema: "kernel",
            table: "document_line");

        migrationBuilder.DropColumn(
            name: "line_net_amount",
            schema: "kernel",
            table: "document_line");

        migrationBuilder.DropColumn(
            name: "open_quantity_base",
            schema: "kernel",
            table: "document_line");

        migrationBuilder.DropColumn(
            name: "price_unit_qty",
            schema: "kernel",
            table: "document_line");

        migrationBuilder.DropColumn(
            name: "unit_price",
            schema: "kernel",
            table: "document_line");

        migrationBuilder.DropColumn(
            name: "bill_to_snapshot",
            schema: "kernel",
            table: "document");

        migrationBuilder.DropColumn(
            name: "exchange_rate",
            schema: "kernel",
            table: "document");

        migrationBuilder.DropColumn(
            name: "party_address_snapshot",
            schema: "kernel",
            table: "document");

        migrationBuilder.DropColumn(
            name: "party_role_id",
            schema: "kernel",
            table: "document");

        migrationBuilder.DropColumn(
            name: "ship_to_snapshot",
            schema: "kernel",
            table: "document");

        migrationBuilder.CreateIndex(
            name: "IX_document_line_unit_code",
            schema: "kernel",
            table: "document_line",
            column: "unit_code");

        migrationBuilder.AddCheckConstraint(
            name: "ck_document_line_account_line_item_fields",
            schema: "kernel",
            table: "document_line",
            sql: "line_type <> 'Account' OR (item_id IS NULL AND quantity IS NULL AND unit_code IS NULL AND quantity_base IS NULL AND warehouse_id IS NULL AND lot_id IS NULL AND stock_status IS NULL AND to_stock_status IS NULL AND entered_unit_cost IS NULL AND unit_cost IS NULL AND cost_amount IS NULL)");

        migrationBuilder.AddForeignKey(
            name: "fk_document_line_unit",
            schema: "kernel",
            table: "document_line",
            column: "unit_code",
            principalSchema: "kernel",
            principalTable: "unit_of_measure",
            principalColumn: "code",
            onDelete: ReferentialAction.Restrict);
    }
}
