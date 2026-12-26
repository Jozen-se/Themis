using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Themis.Kernel.Persistence.Migrations;

/// <summary>
/// Milestone 2 step 13a (D-28, D-79; P13a-2, P13a-4): row-level security on company scope. Two SQL functions read the
/// transaction-local setting themis.company that the unit of work sets (installation, or a company id): company_visible and
/// company_writable, STABLE, not SECURITY DEFINER and without a SET clause so that PostgreSQL inlines them into each policy, with
/// a SQL-standard body (RETURN) that PostgreSQL parses and binds when the function is created, so that no operator, type or
/// function in it is looked up on the caller's search_path (change after review of PR 127); executable by themis_kernel and themis_migrator only. Every table with a company_id column gets row-level
/// security enabled and forced, one allow-all policy for themis_migrator (the owner, bound by FORCE: migrations, seeders,
/// views and the SECURITY DEFINER trigger functions) and one policy per statement kind for themis_kernel. SELECT uses
/// company_visible; INSERT, UPDATE and DELETE use company_writable. role_assignment, site and warehouse are readable in every
/// context that is set; an outbox event with no company may be inserted in any context that is set. No grant, row or table
/// changes otherwise. Fixed once merged (RR-39).
/// </summary>
internal sealed partial class RowLevelSecurity : Migration
{
    /// <summary>The 20 tables with a company_id column (P13a-2); the generated test holds the list to the catalogue.</summary>
    internal static readonly string[] GuardedTables =
    [
        "document", "document_line", "fiscal_period", "fiscal_year", "inventory_adjustment", "inventory_entry", "item_company",
        "item_cost_state", "journal_entry", "journal_line", "manual_journal", "number_series", "outbox_event", "posting_profile_rule",
        "role_assignment", "setting_value", "site", "stock_balance", "stock_status_change", "warehouse",
    ];

    /// <summary>Readable in every context that is set, writes guarded like the rest (D-79, Gate E3 change to GE3-2).</summary>
    internal static readonly string[] ReadOpenTables = ["role_assignment", "site", "warehouse"];

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // D-79: absent or empty is no context (false, fail closed); installation sees and writes every row; any other value must be a
        // company id, and a value that is not one raises 22P02 from the cast. The CASE fixes the order of evaluation. The cast is
        // reached for a null company too (coalesce in visible, the comparison inside coalesce in writable), also once a policy's
        // constant NULL is folded away, so a malformed value opens neither the null-company rows nor the read-open tables (P13a-2).
        migrationBuilder.Sql(
            """
            CREATE FUNCTION kernel.company_visible(p_company_id uuid) RETURNS boolean
                LANGUAGE sql STABLE PARALLEL SAFE
                RETURN CASE coalesce(pg_catalog.current_setting('themis.company', true), '')
                    WHEN '' THEN false
                    WHEN 'installation' THEN true
                    ELSE coalesce(p_company_id, pg_catalog.current_setting('themis.company', true)::uuid) = pg_catalog.current_setting('themis.company', true)::uuid
                END;
            """);
        migrationBuilder.Sql(
            """
            CREATE FUNCTION kernel.company_writable(p_company_id uuid) RETURNS boolean
                LANGUAGE sql STABLE PARALLEL SAFE
                RETURN CASE coalesce(pg_catalog.current_setting('themis.company', true), '')
                    WHEN '' THEN false
                    WHEN 'installation' THEN true
                    ELSE coalesce(p_company_id = pg_catalog.current_setting('themis.company', true)::uuid, false)
                END;
            """);
        migrationBuilder.Sql("REVOKE ALL ON FUNCTION kernel.company_visible(uuid), kernel.company_writable(uuid) FROM PUBLIC;");
        migrationBuilder.Sql("GRANT EXECUTE ON FUNCTION kernel.company_visible(uuid), kernel.company_writable(uuid) TO themis_kernel, themis_migrator;");

        foreach (string table in GuardedTables)
        {
            // company_visible(NULL) is true exactly when a context is set: the read-open tables show every row then, and none without.
            string select = Array.IndexOf(ReadOpenTables, table) >= 0 ? "kernel.company_visible(NULL::uuid)" : "kernel.company_visible(company_id)";
            string insert = table == "outbox_event"
                ? "kernel.company_writable(company_id) OR (company_id IS NULL AND kernel.company_visible(company_id))"
                : "kernel.company_writable(company_id)";
            migrationBuilder.Sql($"ALTER TABLE kernel.{table} ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql($"ALTER TABLE kernel.{table} FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql($"CREATE POLICY rls_migrator_all ON kernel.{table} AS PERMISSIVE FOR ALL TO themis_migrator USING (true) WITH CHECK (true);");
            migrationBuilder.Sql($"CREATE POLICY rls_kernel_select ON kernel.{table} AS PERMISSIVE FOR SELECT TO themis_kernel USING ({select});");
            migrationBuilder.Sql($"CREATE POLICY rls_kernel_insert ON kernel.{table} AS PERMISSIVE FOR INSERT TO themis_kernel WITH CHECK ({insert});");
            migrationBuilder.Sql($"CREATE POLICY rls_kernel_update ON kernel.{table} AS PERMISSIVE FOR UPDATE TO themis_kernel USING (kernel.company_writable(company_id)) WITH CHECK (kernel.company_writable(company_id));");
            migrationBuilder.Sql($"CREATE POLICY rls_kernel_delete ON kernel.{table} AS PERMISSIVE FOR DELETE TO themis_kernel USING (kernel.company_writable(company_id));");
        }
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        for (int i = GuardedTables.Length - 1; i >= 0; i--)
        {
            string table = GuardedTables[i];
            foreach (string policy in new[] { "rls_kernel_delete", "rls_kernel_update", "rls_kernel_insert", "rls_kernel_select", "rls_migrator_all" })
            {
                migrationBuilder.Sql($"DROP POLICY {policy} ON kernel.{table};");
            }

            migrationBuilder.Sql($"ALTER TABLE kernel.{table} NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql($"ALTER TABLE kernel.{table} DISABLE ROW LEVEL SECURITY;");
        }

        migrationBuilder.Sql("DROP FUNCTION kernel.company_writable(uuid);");
        migrationBuilder.Sql("DROP FUNCTION kernel.company_visible(uuid);");
    }
}
