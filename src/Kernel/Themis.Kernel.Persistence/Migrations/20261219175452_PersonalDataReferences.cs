using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Themis.Kernel.Persistence.Migrations;

/// <summary>
/// Milestone 2 step 8a, personal data by reference (step 8 brief, Build item 1; D-66, D-73, P8-4, P8-6). Creates
/// kernel.personal_data_value with its index on entity type and entity id, its grants (themis_kernel: SELECT, INSERT and
/// UPDATE of value and erased_at only; no role holds DELETE, I-14) and a trigger in the step 2b conventions: a BEFORE UPDATE
/// OR DELETE row trigger and a BEFORE TRUNCATE statement trigger that allow value to change only to null and erased_at only
/// from null and refuse any change to the other columns, DELETE and TRUNCATE, also for the table's owner, raising SQLSTATE
/// 23514 with constraint name ct_personal_data_value_immutable, so the pipeline never retries it (D-41) nor maps it (RR-45);
/// the function is SECURITY DEFINER, owned by themis_migrator with a fixed search_path, and no role holds EXECUTE on it. On
/// kernel.party it adds is_sole_trader (NOT NULL DEFAULT false, false on a Person by ck_party_sole_trader) and the three
/// nullable duplicate key columns with a plain index each, and drops duplicate_key and ix_party_duplicate_key, approved by
/// the owner with the step 8 brief (P8-6). No backfill and no change to existing rows: development and test databases are
/// recreated when step 8a lands (D-66), which Themis.Migrator enforces (P8-17), so a party row from before has null keys.
/// Every statement is literal text, fixed once merged (RR-39).
/// </summary>
internal sealed partial class PersonalDataReferences : Migration
{
    private static readonly string[] EntityTypeEntityIdColumns = ["entity_type", "entity_id"];

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "personal_data_value",
            schema: "kernel",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                entity_type = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                entity_id = table.Column<Guid>(type: "uuid", nullable: false),
                field = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                value = table.Column<string>(type: "text", nullable: true),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                erased_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_personal_data_value", x => x.id);
            });

        migrationBuilder.CreateIndex(
            name: "ix_personal_data_value_entity",
            schema: "kernel",
            table: "personal_data_value",
            columns: EntityTypeEntityIdColumns);

        // I-14: the statements GrantSql renders for the KernelPrivilegeMatrix entry, as literal text (RR-39).
        migrationBuilder.Sql("GRANT SELECT, INSERT ON \"kernel\".\"personal_data_value\" TO \"themis_kernel\";");
        migrationBuilder.Sql("GRANT UPDATE (\"value\", \"erased_at\") ON \"kernel\".\"personal_data_value\" TO \"themis_kernel\";");

        // P8-4: erasure is the only change (value to null, erased_at from null); everything else is refused, also for the owner.
        migrationBuilder.Sql(
            """
            CREATE FUNCTION kernel.personal_data_value_immutable() RETURNS trigger
            LANGUAGE plpgsql
            SECURITY DEFINER
            SET search_path = pg_catalog, kernel
            AS $$
            BEGIN
                IF TG_OP = 'UPDATE'
                    AND NEW.id = OLD.id
                    AND NEW.entity_type = OLD.entity_type
                    AND NEW.entity_id = OLD.entity_id
                    AND NEW.field = OLD.field
                    AND NEW.created_at = OLD.created_at
                    AND (NEW.value IS NOT DISTINCT FROM OLD.value OR NEW.value IS NULL)
                    AND (NEW.erased_at IS NOT DISTINCT FROM OLD.erased_at OR OLD.erased_at IS NULL) THEN
                    RETURN NEW;
                END IF;

                RAISE EXCEPTION 'kernel.personal_data_value allows only erasure, value to null and erased_at once: % refused (D-73, P8-4)', TG_OP
                    USING ERRCODE = '23514', CONSTRAINT = 'ct_personal_data_value_immutable', TABLE = TG_TABLE_NAME, SCHEMA = TG_TABLE_SCHEMA;
                RETURN NULL;
            END
            $$;
            """);
        migrationBuilder.Sql("ALTER FUNCTION kernel.personal_data_value_immutable() OWNER TO themis_migrator;");
        migrationBuilder.Sql("CREATE TRIGGER tr_personal_data_value_immutable BEFORE UPDATE OR DELETE ON kernel.personal_data_value FOR EACH ROW EXECUTE FUNCTION kernel.personal_data_value_immutable();");
        migrationBuilder.Sql("CREATE TRIGGER tr_personal_data_value_no_truncate BEFORE TRUNCATE ON kernel.personal_data_value FOR EACH STATEMENT EXECUTE FUNCTION kernel.personal_data_value_immutable();");
        // As in step 2b: creating a trigger needs EXECUTE on its function, firing it does not, so the privilege is revoked last.
        migrationBuilder.Sql("REVOKE ALL ON FUNCTION kernel.personal_data_value_immutable() FROM PUBLIC;");
        migrationBuilder.Sql("REVOKE ALL ON FUNCTION kernel.personal_data_value_immutable() FROM themis_migrator;");

        // P8-6: three key columns replace duplicate_key (approved by the owner with the step 8 brief); no backfill.
        migrationBuilder.DropIndex(
            name: "ix_party_duplicate_key",
            schema: "kernel",
            table: "party");

        migrationBuilder.DropColumn(
            name: "duplicate_key",
            schema: "kernel",
            table: "party");

        migrationBuilder.AddColumn<string>(
            name: "duplicate_key_name",
            schema: "kernel",
            table: "party",
            type: "character varying(260)",
            maxLength: 260,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "duplicate_key_organisation",
            schema: "kernel",
            table: "party",
            type: "character varying(260)",
            maxLength: 260,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "duplicate_key_vat",
            schema: "kernel",
            table: "party",
            type: "character varying(260)",
            maxLength: 260,
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "is_sole_trader",
            schema: "kernel",
            table: "party",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.CreateIndex(
            name: "ix_party_duplicate_key_name",
            schema: "kernel",
            table: "party",
            column: "duplicate_key_name");

        migrationBuilder.CreateIndex(
            name: "ix_party_duplicate_key_organisation",
            schema: "kernel",
            table: "party",
            column: "duplicate_key_organisation");

        migrationBuilder.CreateIndex(
            name: "ix_party_duplicate_key_vat",
            schema: "kernel",
            table: "party",
            column: "duplicate_key_vat");

        // D-73: is_sole_trader marks an Organisation party only.
        migrationBuilder.AddCheckConstraint(
            name: "ck_party_sole_trader",
            schema: "kernel",
            table: "party",
            sql: "party_type = 'Organisation' OR NOT is_sole_trader");
    }

    /// <inheritdoc />
    /// <remarks>The dropped duplicate_key comes back empty; its values are not recomputed.</remarks>
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropCheckConstraint(
            name: "ck_party_sole_trader",
            schema: "kernel",
            table: "party");

        migrationBuilder.DropIndex(
            name: "ix_party_duplicate_key_name",
            schema: "kernel",
            table: "party");

        migrationBuilder.DropIndex(
            name: "ix_party_duplicate_key_organisation",
            schema: "kernel",
            table: "party");

        migrationBuilder.DropIndex(
            name: "ix_party_duplicate_key_vat",
            schema: "kernel",
            table: "party");

        migrationBuilder.DropColumn(
            name: "duplicate_key_name",
            schema: "kernel",
            table: "party");

        migrationBuilder.DropColumn(
            name: "duplicate_key_organisation",
            schema: "kernel",
            table: "party");

        migrationBuilder.DropColumn(
            name: "duplicate_key_vat",
            schema: "kernel",
            table: "party");

        migrationBuilder.DropColumn(
            name: "is_sole_trader",
            schema: "kernel",
            table: "party");

        migrationBuilder.AddColumn<string>(
            name: "duplicate_key",
            schema: "kernel",
            table: "party",
            type: "character varying(400)",
            maxLength: 400,
            nullable: false,
            defaultValue: "");

        migrationBuilder.CreateIndex(
            name: "ix_party_duplicate_key",
            schema: "kernel",
            table: "party",
            column: "duplicate_key");

        migrationBuilder.Sql("DROP TRIGGER IF EXISTS tr_personal_data_value_no_truncate ON kernel.personal_data_value;");
        migrationBuilder.Sql("DROP TRIGGER IF EXISTS tr_personal_data_value_immutable ON kernel.personal_data_value;");
        migrationBuilder.Sql("DROP FUNCTION IF EXISTS kernel.personal_data_value_immutable();");
        migrationBuilder.DropTable(
            name: "personal_data_value",
            schema: "kernel");
    }
}
