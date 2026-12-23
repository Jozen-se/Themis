using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Themis.Kernel.Persistence.Migrations;

/// <summary>
/// Milestone 2 step 10, STOCK_STATUS_CHANGE (step 10 brief, P10-1; D-75). Adds to kernel.document_line the nullable column
/// to_stock_status, checked to be Available or Blocked and never the line's stock_status, and the table
/// kernel.stock_status_change: the type's header extension keyed by the document id with its company (D-16), with a check on the
/// four reason codes and its grants to themis_kernel. The table grants on kernel.document_line cover the new column. No change to
/// existing rows. Fixed once merged (RR-39).
/// </summary>
internal sealed partial class StockStatusChangeDocument : Migration
{
    private static readonly string[] IdCompanyIdColumns = ["id", "company_id"];

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "to_stock_status",
            schema: "kernel",
            table: "document_line",
            type: "character varying(20)",
            maxLength: 20,
            nullable: true);

        migrationBuilder.CreateTable(
            name: "stock_status_change",
            schema: "kernel",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                company_id = table.Column<Guid>(type: "uuid", nullable: false),
                reason_code = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_by = table.Column<Guid>(type: "uuid", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_by = table.Column<Guid>(type: "uuid", nullable: false),
                version = table.Column<long>(type: "bigint", nullable: false, defaultValue: 1L),
                extension = table.Column<string>(type: "jsonb", nullable: false, defaultValueSql: "'{}'::jsonb")
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_stock_status_change", x => x.id);
                table.CheckConstraint("ck_stock_status_change_reason_code", "reason_code IS NULL OR reason_code IN ('QualityHold', 'Damaged', 'Release', 'Other')");
                table.ForeignKey(
                    name: "fk_stock_status_change_document_company",
                    columns: x => new { x.id, x.company_id },
                    principalSchema: "kernel",
                    principalTable: "document",
                    principalColumns: IdCompanyIdColumns,
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.AddCheckConstraint(
            name: "ck_document_line_to_stock_status",
            schema: "kernel",
            table: "document_line",
            sql: "to_stock_status IS NULL OR to_stock_status IN ('Available', 'Blocked')");

        migrationBuilder.AddCheckConstraint(
            name: "ck_document_line_to_stock_status_differs",
            schema: "kernel",
            table: "document_line",
            sql: "to_stock_status IS NULL OR to_stock_status IS DISTINCT FROM stock_status");

        migrationBuilder.CreateIndex(
            name: "IX_stock_status_change_id_company_id",
            schema: "kernel",
            table: "stock_status_change",
            columns: IdCompanyIdColumns,
            unique: true);

        // Explicit grants (Build Brief, database roles): literal SQL, so the script never moves with the privilege matrix.
        migrationBuilder.Sql("GRANT SELECT, INSERT, UPDATE ON \"kernel\".\"stock_status_change\" TO \"themis_kernel\";");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "stock_status_change",
            schema: "kernel");

        migrationBuilder.DropCheckConstraint(
            name: "ck_document_line_to_stock_status",
            schema: "kernel",
            table: "document_line");

        migrationBuilder.DropCheckConstraint(
            name: "ck_document_line_to_stock_status_differs",
            schema: "kernel",
            table: "document_line");

        migrationBuilder.DropColumn(
            name: "to_stock_status",
            schema: "kernel",
            table: "document_line");
    }
}
