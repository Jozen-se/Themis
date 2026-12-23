using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Themis.Kernel.Persistence.Migrations;

/// <summary>
/// Milestone 2 step 11, MANUAL_JOURNAL (step 11 brief, P11-1; D-75). Adds to kernel.document_line the nullable columns account_id,
/// referencing kernel.account, and amount, both set exactly on lines of type Account and the amount never 0 (D-15), and the table
/// kernel.manual_journal: the type's header extension keyed by the document id with its company (D-16), with its description and
/// its grants to themis_kernel. The table grants on kernel.document_line cover the new columns. No change to existing rows: none of
/// them is an Account line. Fixed once merged (RR-39).
/// </summary>
internal sealed partial class ManualJournalDocument : Migration
{
    private static readonly string[] IdCompanyIdColumns = ["id", "company_id"];

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "account_id",
            schema: "kernel",
            table: "document_line",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<decimal>(
            name: "amount",
            schema: "kernel",
            table: "document_line",
            type: "numeric(20,4)",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "manual_journal",
            schema: "kernel",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                company_id = table.Column<Guid>(type: "uuid", nullable: false),
                description = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_by = table.Column<Guid>(type: "uuid", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_by = table.Column<Guid>(type: "uuid", nullable: false),
                version = table.Column<long>(type: "bigint", nullable: false, defaultValue: 1L),
                extension = table.Column<string>(type: "jsonb", nullable: false, defaultValueSql: "'{}'::jsonb")
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_manual_journal", x => x.id);
                table.ForeignKey(
                    name: "fk_manual_journal_document_company",
                    columns: x => new { x.id, x.company_id },
                    principalSchema: "kernel",
                    principalTable: "document",
                    principalColumns: IdCompanyIdColumns,
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "IX_document_line_account_id",
            schema: "kernel",
            table: "document_line",
            column: "account_id");

        migrationBuilder.AddCheckConstraint(
            name: "ck_document_line_account_line",
            schema: "kernel",
            table: "document_line",
            sql: "(line_type = 'Account') = (account_id IS NOT NULL) AND (line_type = 'Account') = (amount IS NOT NULL)");

        migrationBuilder.AddCheckConstraint(
            name: "ck_document_line_amount",
            schema: "kernel",
            table: "document_line",
            sql: "amount IS NULL OR amount <> 0");

        migrationBuilder.CreateIndex(
            name: "IX_manual_journal_id_company_id",
            schema: "kernel",
            table: "manual_journal",
            columns: IdCompanyIdColumns,
            unique: true);

        migrationBuilder.AddForeignKey(
            name: "fk_document_line_account",
            schema: "kernel",
            table: "document_line",
            column: "account_id",
            principalSchema: "kernel",
            principalTable: "account",
            principalColumn: "id",
            onDelete: ReferentialAction.Restrict);

        // Explicit grants (Build Brief, database roles): literal SQL, so the script never moves with the privilege matrix.
        migrationBuilder.Sql("GRANT SELECT, INSERT, UPDATE ON \"kernel\".\"manual_journal\" TO \"themis_kernel\";");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "fk_document_line_account",
            schema: "kernel",
            table: "document_line");

        migrationBuilder.DropTable(
            name: "manual_journal",
            schema: "kernel");

        migrationBuilder.DropIndex(
            name: "IX_document_line_account_id",
            schema: "kernel",
            table: "document_line");

        migrationBuilder.DropCheckConstraint(
            name: "ck_document_line_account_line",
            schema: "kernel",
            table: "document_line");

        migrationBuilder.DropCheckConstraint(
            name: "ck_document_line_amount",
            schema: "kernel",
            table: "document_line");

        migrationBuilder.DropColumn(
            name: "account_id",
            schema: "kernel",
            table: "document_line");

        migrationBuilder.DropColumn(
            name: "amount",
            schema: "kernel",
            table: "document_line");
    }
}
