using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Themis.Kernel.Persistence.Migrations;

/// <summary>
/// Retest fix release R3 (D-77, RF-17; RT-23). The three SECURITY DEFINER trigger functions get pg_temp last in their fixed
/// search_path: PostgreSQL otherwise searches it first for tables. Nothing else in them changes, neither owner nor access list.
/// ck_sod_conflict_order compares its two codes with collation "C", so the database orders a pair as the code does, ordinally, under
/// any database collation; the migration stops, changing nothing, on a pair the new form would refuse. And
/// ck_personal_data_value_erased: a row with erased_at set holds no value (D-66, D-73), a check and not a part of the immutability
/// trigger, because that trigger does not fire on INSERT. No row, grant or trigger changes. Fixed once merged (RR-39).
/// </summary>
internal sealed partial class DatabaseHardening : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("ALTER FUNCTION kernel.journal_entry_balance_check() SET search_path = pg_catalog, kernel, pg_temp;");
        migrationBuilder.Sql("ALTER FUNCTION kernel.ledger_row_immutable() SET search_path = pg_catalog, kernel, pg_temp;");
        migrationBuilder.Sql("ALTER FUNCTION kernel.personal_data_value_immutable() SET search_path = pg_catalog, kernel, pg_temp;");

        // R-SEC-02: a database that already holds a pair in the other order is reported, not repaired.
        migrationBuilder.Sql(
            """
            DO $$
            DECLARE
                v_pairs text;
            BEGIN
                SELECT string_agg(permission_a || ' / ' || permission_b, ', ' ORDER BY permission_a COLLATE "C", permission_b COLLATE "C") INTO v_pairs
                FROM kernel.sod_conflict
                WHERE NOT (permission_a COLLATE "C" < permission_b COLLATE "C");
                IF v_pairs IS NOT NULL THEN
                    RAISE EXCEPTION 'kernel.sod_conflict holds pairs that are not in ordinal order: %; swap the two codes of each before this migration orders them by collation "C" (R-SEC-02, RT-23)', v_pairs;
                END IF;
            END
            $$;
            """);

        migrationBuilder.DropCheckConstraint(
            name: "ck_sod_conflict_order",
            schema: "kernel",
            table: "sod_conflict");

        migrationBuilder.AddCheckConstraint(
            name: "ck_sod_conflict_order",
            schema: "kernel",
            table: "sod_conflict",
            sql: "permission_a COLLATE \"C\" < permission_b COLLATE \"C\"");

        migrationBuilder.AddCheckConstraint(
            name: "ck_personal_data_value_erased",
            schema: "kernel",
            table: "personal_data_value",
            sql: "erased_at IS NULL OR value IS NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropCheckConstraint(
            name: "ck_personal_data_value_erased",
            schema: "kernel",
            table: "personal_data_value");

        migrationBuilder.DropCheckConstraint(
            name: "ck_sod_conflict_order",
            schema: "kernel",
            table: "sod_conflict");

        migrationBuilder.AddCheckConstraint(
            name: "ck_sod_conflict_order",
            schema: "kernel",
            table: "sod_conflict",
            sql: "permission_a < permission_b");

        migrationBuilder.Sql("ALTER FUNCTION kernel.personal_data_value_immutable() SET search_path = pg_catalog, kernel;");
        migrationBuilder.Sql("ALTER FUNCTION kernel.ledger_row_immutable() SET search_path = pg_catalog, kernel;");
        migrationBuilder.Sql("ALTER FUNCTION kernel.journal_entry_balance_check() SET search_path = pg_catalog, kernel;");
    }
}
