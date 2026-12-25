using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Themis.Kernel.Persistence.Migrations;

/// <summary>
/// Milestone 2 step 13, release 13-1 (D-78; Specification, User, Role, RoleAssignment, MasterDataDomain, Installation status):
/// user_account.anonymised_at with its check, role.is_system, the table master_data_domain, the assignment check with two equal
/// dates allowed (an empty period, so an assignment that has not started can be ended), the guard that the database holds at most
/// one installation, and the grants: themis_kernel may SELECT and INSERT master data domains and DELETE rows of
/// role_permission, which ROLE.SET_PERMISSIONS needs. The migration stops, changing nothing, on a database with two
/// installations. No row changes. Fixed once merged (RR-39).
/// </summary>
internal sealed partial class UsersRolesAndInstallation : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropCheckConstraint(
            name: "ck_role_assignment_validity",
            schema: "kernel",
            table: "role_assignment");

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "anonymised_at",
            schema: "kernel",
            table: "user_account",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "is_system",
            schema: "kernel",
            table: "role",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.CreateTable(
            name: "master_data_domain",
            schema: "kernel",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                code = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                owner_role_id = table.Column<Guid>(type: "uuid", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_by = table.Column<Guid>(type: "uuid", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_by = table.Column<Guid>(type: "uuid", nullable: false),
                version = table.Column<long>(type: "bigint", nullable: false, defaultValue: 1L),
                extension = table.Column<string>(type: "jsonb", nullable: false, defaultValueSql: "'{}'::jsonb")
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_master_data_domain", x => x.id);
                table.CheckConstraint("ck_master_data_domain_code", "code IN ('ORGANISATION', 'CHART_OF_ACCOUNTS', 'PARTY', 'ITEM', 'POSTING_PROFILE')");
                table.ForeignKey(
                    name: "fk_master_data_domain_owner_role",
                    column: x => x.owner_role_id,
                    principalSchema: "kernel",
                    principalTable: "role",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.AddCheckConstraint(
            name: "ck_user_account_anonymised",
            schema: "kernel",
            table: "user_account",
            sql: "anonymised_at IS NULL OR (status = 'Disabled' AND email IS NULL)");

        migrationBuilder.AddCheckConstraint(
            name: "ck_role_assignment_validity",
            schema: "kernel",
            table: "role_assignment",
            sql: "valid_to IS NULL OR valid_to >= valid_from");

        migrationBuilder.CreateIndex(
            name: "ix_master_data_domain_owner_role",
            schema: "kernel",
            table: "master_data_domain",
            column: "owner_role_id");

        migrationBuilder.CreateIndex(
            name: "ux_master_data_domain_code",
            schema: "kernel",
            table: "master_data_domain",
            column: "code",
            unique: true);

        // D-78: a second installation is reported, not repaired; then the index over a constant admits one row.
        migrationBuilder.Sql(
            """
            DO $$
            BEGIN
                IF (SELECT count(*) FROM kernel.installation) > 1 THEN
                    RAISE EXCEPTION 'kernel.installation holds more than one row; a database holds one installation (D-78)';
                END IF;
            END
            $$;
            """);
        migrationBuilder.Sql("CREATE UNIQUE INDEX ux_installation_single ON kernel.installation ((true));");

        migrationBuilder.Sql("GRANT SELECT, INSERT ON \"kernel\".\"master_data_domain\" TO \"themis_kernel\";");
        migrationBuilder.Sql("GRANT DELETE ON \"kernel\".\"role_permission\" TO \"themis_kernel\";");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("REVOKE DELETE ON \"kernel\".\"role_permission\" FROM \"themis_kernel\";");
        migrationBuilder.Sql("DROP INDEX kernel.ux_installation_single;");

        migrationBuilder.DropTable(
            name: "master_data_domain",
            schema: "kernel");

        migrationBuilder.DropCheckConstraint(
            name: "ck_user_account_anonymised",
            schema: "kernel",
            table: "user_account");

        migrationBuilder.DropCheckConstraint(
            name: "ck_role_assignment_validity",
            schema: "kernel",
            table: "role_assignment");

        migrationBuilder.DropColumn(
            name: "anonymised_at",
            schema: "kernel",
            table: "user_account");

        migrationBuilder.DropColumn(
            name: "is_system",
            schema: "kernel",
            table: "role");

        migrationBuilder.AddCheckConstraint(
            name: "ck_role_assignment_validity",
            schema: "kernel",
            table: "role_assignment",
            sql: "valid_to IS NULL OR valid_to > valid_from");
    }
}
