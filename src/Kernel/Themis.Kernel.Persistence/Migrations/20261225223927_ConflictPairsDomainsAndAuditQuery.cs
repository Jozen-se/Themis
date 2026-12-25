using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Themis.Kernel.Persistence.Migrations;

/// <summary>
/// Milestone 2 step 13, release 13-2 (D-78; Specification, Conflict pair commands, Master data domains, Audit trail query):
/// the grants SOD_CONFLICT.CREATE and MASTER_DATA_DOMAIN.SET_OWNER need, INSERT on the conflict pairs and UPDATE of the owner role,
/// version and changed-by columns of the master data domains; and the three indexes of the audit trail query, by entity, user and
/// command, each in the order the query pages in (time, id); the first two replace the entity index and the user's foreign key index.
/// No row changes.
/// Fixed once merged (RR-39).
/// </summary>
internal sealed partial class ConflictPairsDomainsAndAuditQuery : Migration
{
    private static readonly string[] CommandTimeColumns = ["command_id", "occurred_at", "id"];
    private static readonly string[] EntityTimeColumns = ["entity_type", "entity_id", "occurred_at", "id"];
    private static readonly string[] UserTimeColumns = ["user_id", "occurred_at", "id"];
    private static readonly string[] EntityColumns = ["entity_type", "entity_id"];

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_audit_event_user_id",
            schema: "kernel",
            table: "audit_event");

        migrationBuilder.DropIndex(
            name: "ix_audit_event_entity",
            schema: "kernel",
            table: "audit_event");

        migrationBuilder.CreateIndex(
            name: "ix_audit_event_command_time",
            schema: "kernel",
            table: "audit_event",
            columns: CommandTimeColumns);

        migrationBuilder.CreateIndex(
            name: "ix_audit_event_entity_time",
            schema: "kernel",
            table: "audit_event",
            columns: EntityTimeColumns);

        migrationBuilder.CreateIndex(
            name: "ix_audit_event_user_time",
            schema: "kernel",
            table: "audit_event",
            columns: UserTimeColumns);

        migrationBuilder.Sql("GRANT INSERT ON \"kernel\".\"sod_conflict\" TO \"themis_kernel\";");
        migrationBuilder.Sql("GRANT UPDATE (\"owner_role_id\", \"version\", \"updated_at\", \"updated_by\") ON \"kernel\".\"master_data_domain\" TO \"themis_kernel\";");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("REVOKE UPDATE (\"owner_role_id\", \"version\", \"updated_at\", \"updated_by\") ON \"kernel\".\"master_data_domain\" FROM \"themis_kernel\";");
        migrationBuilder.Sql("REVOKE INSERT ON \"kernel\".\"sod_conflict\" FROM \"themis_kernel\";");

        migrationBuilder.DropIndex(
            name: "ix_audit_event_command_time",
            schema: "kernel",
            table: "audit_event");

        migrationBuilder.DropIndex(
            name: "ix_audit_event_entity_time",
            schema: "kernel",
            table: "audit_event");

        migrationBuilder.DropIndex(
            name: "ix_audit_event_user_time",
            schema: "kernel",
            table: "audit_event");

        migrationBuilder.CreateIndex(
            name: "IX_audit_event_user_id",
            schema: "kernel",
            table: "audit_event",
            column: "user_id");

        migrationBuilder.CreateIndex(
            name: "ix_audit_event_entity",
            schema: "kernel",
            table: "audit_event",
            columns: EntityColumns);
    }
}
