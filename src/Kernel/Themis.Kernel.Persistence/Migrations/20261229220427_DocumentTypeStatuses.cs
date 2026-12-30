using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Themis.Kernel.Persistence.Migrations;

/// <summary>
/// Milestone 3 step 1, release 1-2 (P31-5, P31-9; C-17): the statuses a document may have become a property of its type. Adds the
/// registry table kernel.document_type_status, read-only for themis_kernel as document_type is, and fills it for the three document
/// types an existing database holds, with one audit event per row (R-AUD-01); on a new database it writes none, because
/// Themis.Migrator writes the registry after the migrations. A document and both ends of a transition then reference a status of
/// their own type, which replaces three checks on four fixed values; ck_document_reversal stays. from_status becomes optional: a
/// command that creates a document starts from no status. No existing row changes. It reads the whole of kernel.document, for one
/// index and one foreign key; the statements that also block reads of that table come last. Fixed once merged (RR-39).
/// </summary>
internal sealed partial class DocumentTypeStatuses : Migration
{
    private static readonly string[] TypeStatusColumns = ["document_type", "status"];
    private static readonly string[] TypeFromStatusColumns = ["document_type", "from_status"];
    private static readonly string[] TypeToStatusColumns = ["document_type", "to_status"];
    private static readonly string[] TypeCommandFromColumns = ["document_type", "command", "from_status"];

    /// <summary>The system user of every seeded row (WellKnownUsers.System), as literal text so the migration never reads code.</summary>
    private const string SystemUserId = "00000000-0000-7000-8000-000000000001";

    private const string CommandId = "00000000-0000-7000-8000-000000000d00";

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "document_type_status",
            schema: "kernel",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                document_type = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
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
                table.PrimaryKey("pk_document_type_status", x => x.id);
                table.UniqueConstraint("ak_document_type_status_type_status", x => new { x.document_type, x.status });
                table.ForeignKey(
                    name: "fk_document_type_status_type",
                    column: x => x.document_type,
                    principalSchema: "kernel",
                    principalTable: "document_type",
                    principalColumn: "code",
                    onDelete: ReferentialAction.Restrict);
            });

        // Explicit grants (Build Brief, database roles): literal SQL, so the script never moves with the privilege matrix.
        migrationBuilder.Sql("GRANT SELECT ON \"kernel\".\"document_type_status\" TO \"themis_kernel\";");

        // The four statuses of the types that existing rows may name, before anything references them (R-AUD-01, D-51: one event per row, one command id).
        migrationBuilder.Sql(
            "WITH added AS (INSERT INTO kernel.document_type_status (id, document_type, status, created_at, created_by, updated_at, updated_by) " +
            "SELECT gen_random_uuid(), t.code, s.status, now(), '" + SystemUserId + "', now(), '" + SystemUserId + "' " +
            "FROM kernel.document_type t CROSS JOIN (VALUES ('Draft'), ('Posted'), ('Discarded'), ('Reversed')) AS s(status) " +
            "WHERE t.code IN ('INVENTORY_ADJUSTMENT', 'STOCK_STATUS_CHANGE', 'MANUAL_JOURNAL') RETURNING id, document_type, status) " +
            "INSERT INTO kernel.audit_event (id, command_id, occurred_at, user_id, command_name, entity_type, entity_id, changes) " +
            "SELECT gen_random_uuid(), '" + CommandId + "', now(), '" + SystemUserId + "', 'SYSTEM.MIGRATE', 'DocumentTypeStatus', id, " +
            "jsonb_build_object('documentType', jsonb_build_object('before', NULL, 'after', document_type), 'status', jsonb_build_object('before', NULL, 'after', status)) FROM added;");

        // The transitions: a few rows per document type.
        migrationBuilder.DropCheckConstraint(
            name: "ck_document_transition_from_status",
            schema: "kernel",
            table: "document_transition");

        migrationBuilder.DropCheckConstraint(
            name: "ck_document_transition_to_status",
            schema: "kernel",
            table: "document_transition");

        migrationBuilder.DropIndex(
            name: "ux_document_transition_type_command_from",
            schema: "kernel",
            table: "document_transition");

        migrationBuilder.AlterColumn<string>(
            name: "from_status",
            schema: "kernel",
            table: "document_transition",
            type: "character varying(20)",
            maxLength: 20,
            nullable: true,
            oldClrType: typeof(string),
            oldType: "character varying(20)",
            oldMaxLength: 20);

        migrationBuilder.CreateIndex(
            name: "ux_document_transition_type_command_from",
            schema: "kernel",
            table: "document_transition",
            columns: TypeCommandFromColumns,
            unique: true)
            .Annotation("Npgsql:NullsDistinct", false);

        migrationBuilder.CreateIndex(
            name: "IX_document_transition_document_type_from_status",
            schema: "kernel",
            table: "document_transition",
            columns: TypeFromStatusColumns);

        migrationBuilder.CreateIndex(
            name: "IX_document_transition_document_type_to_status",
            schema: "kernel",
            table: "document_transition",
            columns: TypeToStatusColumns);

        migrationBuilder.AddForeignKey(
            name: "fk_document_transition_from_status",
            schema: "kernel",
            table: "document_transition",
            columns: TypeFromStatusColumns,
            principalSchema: "kernel",
            principalTable: "document_type_status",
            principalColumns: TypeStatusColumns,
            onDelete: ReferentialAction.Restrict);

        migrationBuilder.AddForeignKey(
            name: "fk_document_transition_to_status",
            schema: "kernel",
            table: "document_transition",
            columns: TypeToStatusColumns,
            principalSchema: "kernel",
            principalTable: "document_type_status",
            principalColumns: TypeStatusColumns,
            onDelete: ReferentialAction.Restrict);

        // The documents: the two statements that read the whole table block its writes only.
        migrationBuilder.CreateIndex(
            name: "IX_document_document_type_status",
            schema: "kernel",
            table: "document",
            columns: TypeStatusColumns);

        migrationBuilder.AddForeignKey(
            name: "fk_document_type_status",
            schema: "kernel",
            table: "document",
            columns: TypeStatusColumns,
            principalSchema: "kernel",
            principalTable: "document_type_status",
            principalColumns: TypeStatusColumns,
            onDelete: ReferentialAction.Restrict);

        // Last, because each of these blocks the reads of kernel.document too, from here to the commit.
        migrationBuilder.DropIndex(
            name: "IX_document_document_type",
            schema: "kernel",
            table: "document");

        migrationBuilder.DropCheckConstraint(
            name: "ck_document_status",
            schema: "kernel",
            table: "document");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Refused by the checks and by NOT NULL while a document type with other statuses is registered. The audit events stay (D-60).
        migrationBuilder.AddCheckConstraint(
            name: "ck_document_status",
            schema: "kernel",
            table: "document",
            sql: "status IN ('Draft', 'Posted', 'Discarded', 'Reversed')");

        migrationBuilder.CreateIndex(
            name: "IX_document_document_type",
            schema: "kernel",
            table: "document",
            column: "document_type");

        migrationBuilder.DropForeignKey(
            name: "fk_document_type_status",
            schema: "kernel",
            table: "document");

        migrationBuilder.DropIndex(
            name: "IX_document_document_type_status",
            schema: "kernel",
            table: "document");

        migrationBuilder.DropForeignKey(
            name: "fk_document_transition_from_status",
            schema: "kernel",
            table: "document_transition");

        migrationBuilder.DropForeignKey(
            name: "fk_document_transition_to_status",
            schema: "kernel",
            table: "document_transition");

        migrationBuilder.DropIndex(
            name: "IX_document_transition_document_type_from_status",
            schema: "kernel",
            table: "document_transition");

        migrationBuilder.DropIndex(
            name: "IX_document_transition_document_type_to_status",
            schema: "kernel",
            table: "document_transition");

        migrationBuilder.DropIndex(
            name: "ux_document_transition_type_command_from",
            schema: "kernel",
            table: "document_transition");

        migrationBuilder.Sql("ALTER TABLE kernel.document_transition ALTER COLUMN from_status SET NOT NULL;");

        migrationBuilder.CreateIndex(
            name: "ux_document_transition_type_command_from",
            schema: "kernel",
            table: "document_transition",
            columns: TypeCommandFromColumns,
            unique: true);

        migrationBuilder.AddCheckConstraint(
            name: "ck_document_transition_from_status",
            schema: "kernel",
            table: "document_transition",
            sql: "from_status IN ('Draft', 'Posted', 'Discarded', 'Reversed')");

        migrationBuilder.AddCheckConstraint(
            name: "ck_document_transition_to_status",
            schema: "kernel",
            table: "document_transition",
            sql: "to_status IN ('Draft', 'Posted', 'Discarded', 'Reversed')");

        migrationBuilder.DropTable(
            name: "document_type_status",
            schema: "kernel");
    }
}
