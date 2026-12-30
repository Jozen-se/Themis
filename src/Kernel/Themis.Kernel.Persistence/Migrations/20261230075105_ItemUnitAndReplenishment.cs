using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Themis.Kernel.Persistence.Migrations;

/// <summary>
/// Milestone 3 step 2, release 2-2 (P32-9, P32-10, P32-12, P32-13; D-86): kernel.item_unit, installation-wide master data without a company, so
/// without row-level security, with a unit code once per item (R-MD-05), a factor above zero and at least one purpose; and four
/// nullable columns on kernel.item_company, whose default purchase unit now references an item unit of the same item. Explicit
/// grants for themis_kernel on the new table, no DELETE. No existing row is rewritten: the new columns are empty, and no command could
/// store a default purchase unit before this migration (default_unit_not_supported), so a row that holds one stops it. The
/// changes take ACCESS EXCLUSIVE on kernel.item_company until the migration commits, and its checks and its index each read the whole
/// table once (docs/operations-notes.md). The foreign key of the new table takes SHARE ROW EXCLUSIVE on kernel.item until the commit,
/// which blocks changes to it but no read, and does not scan it. Fixed once merged (RR-39).
/// </summary>
internal sealed partial class ItemUnitAndReplenishment : Migration
{
    private static readonly string[] DefaultPurchaseUnitColumns = ["item_id", "default_purchase_unit"];
    private static readonly string[] ItemUnitKeyColumns = ["item_id", "unit_code"];

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "lead_time_days",
            schema: "kernel",
            table: "item_company",
            type: "integer",
            nullable: true);

        migrationBuilder.AddColumn<decimal>(
            name: "reorder_point",
            schema: "kernel",
            table: "item_company",
            type: "numeric(20,6)",
            nullable: true);

        migrationBuilder.AddColumn<decimal>(
            name: "reorder_quantity",
            schema: "kernel",
            table: "item_company",
            type: "numeric(20,6)",
            nullable: true);

        migrationBuilder.AddColumn<decimal>(
            name: "safety_stock",
            schema: "kernel",
            table: "item_company",
            type: "numeric(20,6)",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "item_unit",
            schema: "kernel",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                item_id = table.Column<Guid>(type: "uuid", nullable: false),
                unit_code = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                factor_to_base = table.Column<decimal>(type: "numeric(20,10)", nullable: false),
                for_sales = table.Column<bool>(type: "boolean", nullable: false),
                for_purchase = table.Column<bool>(type: "boolean", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_by = table.Column<Guid>(type: "uuid", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_by = table.Column<Guid>(type: "uuid", nullable: false),
                version = table.Column<long>(type: "bigint", nullable: false, defaultValue: 1L),
                extension = table.Column<string>(type: "jsonb", nullable: false, defaultValueSql: "'{}'::jsonb")
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_item_unit", x => x.id);
                table.UniqueConstraint("ak_item_unit_item_unit_code", x => new { x.item_id, x.unit_code });
                table.CheckConstraint("ck_item_unit_factor_to_base_positive", "factor_to_base > 0 AND factor_to_base <> 'NaN'::numeric");
                table.CheckConstraint("ck_item_unit_purposes", "for_sales OR for_purchase");
                table.ForeignKey(
                    name: "fk_item_unit_item",
                    column: x => x.item_id,
                    principalSchema: "kernel",
                    principalTable: "item",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
            });

        // R-MD-03, I-14: explicit grants, no DELETE.
        migrationBuilder.Sql("GRANT SELECT, INSERT, UPDATE ON \"kernel\".\"item_unit\" TO \"themis_kernel\";");

        migrationBuilder.CreateIndex(
            name: "ix_item_company_item_default_purchase_unit",
            schema: "kernel",
            table: "item_company",
            columns: DefaultPurchaseUnitColumns);

        migrationBuilder.AddCheckConstraint(
            name: "ck_item_company_lead_time_days",
            schema: "kernel",
            table: "item_company",
            sql: "lead_time_days IS NULL OR lead_time_days BETWEEN 0 AND 3650");

        migrationBuilder.AddCheckConstraint(
            name: "ck_item_company_reorder_point",
            schema: "kernel",
            table: "item_company",
            sql: "reorder_point IS NULL OR (reorder_point >= 0 AND reorder_point <> 'NaN'::numeric)");

        migrationBuilder.AddCheckConstraint(
            name: "ck_item_company_reorder_quantity",
            schema: "kernel",
            table: "item_company",
            sql: "reorder_quantity IS NULL OR (reorder_quantity >= 0 AND reorder_quantity <> 'NaN'::numeric)");

        migrationBuilder.AddCheckConstraint(
            name: "ck_item_company_safety_stock",
            schema: "kernel",
            table: "item_company",
            sql: "safety_stock IS NULL OR (safety_stock >= 0 AND safety_stock <> 'NaN'::numeric)");

        migrationBuilder.AddForeignKey(
            name: "fk_item_company_default_purchase_unit",
            schema: "kernel",
            table: "item_company",
            columns: DefaultPurchaseUnitColumns,
            principalSchema: "kernel",
            principalTable: "item_unit",
            principalColumns: ItemUnitKeyColumns,
            onDelete: ReferentialAction.Restrict);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "fk_item_company_default_purchase_unit",
            schema: "kernel",
            table: "item_company");

        migrationBuilder.DropTable(
            name: "item_unit",
            schema: "kernel");

        migrationBuilder.DropIndex(
            name: "ix_item_company_item_default_purchase_unit",
            schema: "kernel",
            table: "item_company");

        migrationBuilder.DropCheckConstraint(
            name: "ck_item_company_lead_time_days",
            schema: "kernel",
            table: "item_company");

        migrationBuilder.DropCheckConstraint(
            name: "ck_item_company_reorder_point",
            schema: "kernel",
            table: "item_company");

        migrationBuilder.DropCheckConstraint(
            name: "ck_item_company_reorder_quantity",
            schema: "kernel",
            table: "item_company");

        migrationBuilder.DropCheckConstraint(
            name: "ck_item_company_safety_stock",
            schema: "kernel",
            table: "item_company");

        migrationBuilder.DropColumn(
            name: "lead_time_days",
            schema: "kernel",
            table: "item_company");

        migrationBuilder.DropColumn(
            name: "reorder_point",
            schema: "kernel",
            table: "item_company");

        migrationBuilder.DropColumn(
            name: "reorder_quantity",
            schema: "kernel",
            table: "item_company");

        migrationBuilder.DropColumn(
            name: "safety_stock",
            schema: "kernel",
            table: "item_company");
    }
}
