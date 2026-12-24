using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Themis.Kernel.Persistence.Migrations;

/// <summary>
/// Milestone 2 step 12, lots (step 12 brief, P12-1 and P12-13; D-76). Creates kernel.lot, installation-wide like its item, with the lot
/// number unique for the item (R-MD-05) and (id, item_id) as a key; adds the nullable kernel.document_line.lot_id, allowed only on a
/// line with an item; drops the checks that kept lot_id empty on kernel.inventory_entry and kernel.stock_balance (D-18) and gives all
/// three tables a foreign key on (lot_id, item_id), so a lot is always one of the row's own item (I-18). Creates the view
/// reporting.stock_by_lot, owned by themis_migrator and running with its owner's rights, beside reporting.stock_by_warehouse, which is
/// unchanged. Grants for the table and the view; the table grants on kernel.document_line cover the new column. No existing row
/// changes: none has a lot. Down works only while no entry or balance has a lot. Fixed once merged (RR-39).
/// </summary>
internal sealed partial class LotsAndStockByLot : Migration
{
    private static readonly string[] LotItemColumns = ["lot_id", "item_id"];

    private static readonly string[] IdItemColumns = ["id", "item_id"];

    private static readonly string[] ItemLotNumberColumns = ["item_id", "lot_number"];

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropCheckConstraint(
            name: "ck_stock_balance_lot_id",
            schema: "kernel",
            table: "stock_balance");

        migrationBuilder.DropCheckConstraint(
            name: "ck_inventory_entry_lot_id",
            schema: "kernel",
            table: "inventory_entry");

        migrationBuilder.AddColumn<Guid>(
            name: "lot_id",
            schema: "kernel",
            table: "document_line",
            type: "uuid",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "lot",
            schema: "kernel",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                item_id = table.Column<Guid>(type: "uuid", nullable: false),
                lot_number = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                heat_number = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                supplier_lot_number = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                manufactured_on = table.Column<DateOnly>(type: "date", nullable: true),
                expires_on = table.Column<DateOnly>(type: "date", nullable: true),
                status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_by = table.Column<Guid>(type: "uuid", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_by = table.Column<Guid>(type: "uuid", nullable: false),
                version = table.Column<long>(type: "bigint", nullable: false, defaultValue: 1L),
                extension = table.Column<string>(type: "jsonb", nullable: false, defaultValueSql: "'{}'::jsonb")
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_lot", x => x.id);
                table.UniqueConstraint("ak_lot_id_item_id", x => new { x.id, x.item_id });
                table.CheckConstraint("ck_lot_status", "status IN ('Released', 'Blocked')");
                table.ForeignKey(
                    name: "fk_lot_item",
                    column: x => x.item_id,
                    principalSchema: "kernel",
                    principalTable: "item",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "IX_stock_balance_lot_id_item_id",
            schema: "kernel",
            table: "stock_balance",
            columns: LotItemColumns);

        migrationBuilder.CreateIndex(
            name: "IX_inventory_entry_lot_id_item_id",
            schema: "kernel",
            table: "inventory_entry",
            columns: LotItemColumns);

        migrationBuilder.CreateIndex(
            name: "IX_document_line_lot_id_item_id",
            schema: "kernel",
            table: "document_line",
            columns: LotItemColumns);

        migrationBuilder.AddCheckConstraint(
            name: "ck_document_line_lot_item",
            schema: "kernel",
            table: "document_line",
            sql: "lot_id IS NULL OR item_id IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "ux_lot_item_lot_number",
            schema: "kernel",
            table: "lot",
            columns: ItemLotNumberColumns,
            unique: true);

        migrationBuilder.AddForeignKey(
            name: "fk_document_line_lot_item",
            schema: "kernel",
            table: "document_line",
            columns: LotItemColumns,
            principalSchema: "kernel",
            principalTable: "lot",
            principalColumns: IdItemColumns,
            onDelete: ReferentialAction.Restrict);

        migrationBuilder.AddForeignKey(
            name: "fk_inventory_entry_lot_item",
            schema: "kernel",
            table: "inventory_entry",
            columns: LotItemColumns,
            principalSchema: "kernel",
            principalTable: "lot",
            principalColumns: IdItemColumns,
            onDelete: ReferentialAction.Restrict);

        migrationBuilder.AddForeignKey(
            name: "fk_stock_balance_lot_item",
            schema: "kernel",
            table: "stock_balance",
            columns: LotItemColumns,
            principalSchema: "kernel",
            principalTable: "lot",
            principalColumns: IdItemColumns,
            onDelete: ReferentialAction.Restrict);

        // P12-13 (D-76): on hand per lot from the balance cache (I-03), fixed here as literal text once merged (RR-39).
        migrationBuilder.Sql(
            """
            CREATE VIEW reporting.stock_by_lot AS
            SELECT b.company_id,
                   c.code AS company_code,
                   b.item_id,
                   i.item_number,
                   i.description AS item_description,
                   b.warehouse_id,
                   w.code AS warehouse_code,
                   b.lot_id,
                   l.lot_number,
                   l.status AS lot_status,
                   b.stock_status,
                   i.base_unit AS unit_code,
                   b.on_hand_base AS on_hand
            FROM kernel.stock_balance b
            JOIN kernel.company c ON c.id = b.company_id
            JOIN kernel.item i ON i.id = b.item_id
            JOIN kernel.warehouse w ON w.id = b.warehouse_id
            LEFT JOIN kernel.lot l ON l.id = b.lot_id
            WHERE b.on_hand_base <> 0
            """);
        migrationBuilder.Sql("COMMENT ON VIEW reporting.stock_by_lot IS 'Current stock quantity per company, item, warehouse, lot and stock status with the status of the lot (D-76), from the balance cache; the lot is empty for stock without one, and rows without stock are left out. It has no value: cost is per company and item (R-INV-05).'");

        // Explicit grants (Build Brief, database roles): literal SQL, so the script never moves with the privilege matrix.
        migrationBuilder.Sql("GRANT SELECT, INSERT, UPDATE ON \"kernel\".\"lot\" TO \"themis_kernel\";");
        migrationBuilder.Sql("GRANT SELECT ON \"reporting\".\"stock_by_lot\" TO \"themis_reporting\";");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("DROP VIEW IF EXISTS reporting.stock_by_lot");

        migrationBuilder.DropForeignKey(
            name: "fk_document_line_lot_item",
            schema: "kernel",
            table: "document_line");

        migrationBuilder.DropForeignKey(
            name: "fk_inventory_entry_lot_item",
            schema: "kernel",
            table: "inventory_entry");

        migrationBuilder.DropForeignKey(
            name: "fk_stock_balance_lot_item",
            schema: "kernel",
            table: "stock_balance");

        migrationBuilder.DropTable(
            name: "lot",
            schema: "kernel");

        migrationBuilder.DropIndex(
            name: "IX_stock_balance_lot_id_item_id",
            schema: "kernel",
            table: "stock_balance");

        migrationBuilder.DropIndex(
            name: "IX_inventory_entry_lot_id_item_id",
            schema: "kernel",
            table: "inventory_entry");

        migrationBuilder.DropIndex(
            name: "IX_document_line_lot_id_item_id",
            schema: "kernel",
            table: "document_line");

        migrationBuilder.DropCheckConstraint(
            name: "ck_document_line_lot_item",
            schema: "kernel",
            table: "document_line");

        migrationBuilder.DropColumn(
            name: "lot_id",
            schema: "kernel",
            table: "document_line");

        migrationBuilder.AddCheckConstraint(
            name: "ck_stock_balance_lot_id",
            schema: "kernel",
            table: "stock_balance",
            sql: "lot_id IS NULL");

        migrationBuilder.AddCheckConstraint(
            name: "ck_inventory_entry_lot_id",
            schema: "kernel",
            table: "inventory_entry",
            sql: "lot_id IS NULL");
    }
}
