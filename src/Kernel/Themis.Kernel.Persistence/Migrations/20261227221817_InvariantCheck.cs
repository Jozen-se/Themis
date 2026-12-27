using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Themis.Kernel.Persistence.Migrations;

/// <summary>
/// Milestone 2 step 14, release 14-1 (D-80, RR-88; P14-3 to P14-5): the two result tables of the invariant check program,
/// invariant_run and invariant_finding, the second guarded by row-level security as every table with a company (D-79); and what the
/// login role themis_invariant may read and write, with its read policy on the nine guarded tables it reads. The role comes from
/// db/bootstrap/01-roles.sql, which an existing database runs again before this migration. No row changes. Fixed once merged (RR-39).
/// </summary>
internal sealed partial class InvariantCheck : Migration
{
    private static readonly string[] FindingColumns = ["run_id", "invariant_id", "company_id"];
    private static readonly string[] FinishedColumns = ["finished_at", "id"];

    /// <summary>The nine tables with a company the queries read; row-level security is forced on them (D-79).</summary>
    private static readonly string[] GuardedReadTables =
    [
        "document", "document_line", "fiscal_period", "inventory_entry", "item_cost_state", "journal_entry", "journal_line", "number_series", "stock_balance",
    ];

    /// <summary>Every table the queries read: the nine above and four without a company column.</summary>
    private static readonly string[] ReadTables = [.. GuardedReadTables, "account", "company", "document_type", "item"];

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "invariant_run",
            schema: "kernel",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                finished_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                runner_version = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                query_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_invariant_run", x => x.id);
                table.CheckConstraint("ck_invariant_run_query_hash", "query_hash ~ '^[0-9a-f]{64}$'");
                table.CheckConstraint("ck_invariant_run_times", "finished_at >= started_at");
            });

        migrationBuilder.CreateTable(
            name: "invariant_finding",
            schema: "kernel",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                run_id = table.Column<Guid>(type: "uuid", nullable: false),
                invariant_id = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                company_id = table.Column<Guid>(type: "uuid", nullable: true),
                row_count = table.Column<long>(type: "bigint", nullable: false),
                sample = table.Column<string>(type: "jsonb", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_invariant_finding", x => x.id);
                table.CheckConstraint("ck_invariant_finding_invariant_id", "invariant_id ~ '^I-[0-9]{2}$'");
                table.CheckConstraint("ck_invariant_finding_row_count", "row_count > 0");
                table.CheckConstraint("ck_invariant_finding_sample", "CASE WHEN jsonb_typeof(sample) = 'array' THEN jsonb_array_length(sample) BETWEEN 1 AND 20 ELSE false END");
                table.ForeignKey(
                    name: "fk_invariant_finding_run",
                    column: x => x.run_id,
                    principalSchema: "kernel",
                    principalTable: "invariant_run",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "ux_invariant_finding_run_invariant_company",
            schema: "kernel",
            table: "invariant_finding",
            columns: FindingColumns,
            unique: true)
            .Annotation("Npgsql:NullsDistinct", false);

        migrationBuilder.CreateIndex(
            name: "ix_invariant_run_finished_at",
            schema: "kernel",
            table: "invariant_run",
            columns: FinishedColumns);

        // P14-3: what themis_invariant may do, and nothing else: USAGE on two schemas, SELECT on what the queries of db/invariants read,
        // SELECT and INSERT on its two result tables. No EXECUTE: its policies call no function.
        migrationBuilder.Sql("GRANT USAGE ON SCHEMA kernel TO themis_invariant;");
        migrationBuilder.Sql("GRANT USAGE ON SCHEMA reporting TO themis_invariant;");
        foreach (string table in ReadTables)
        {
            migrationBuilder.Sql($"GRANT SELECT ON \"kernel\".\"{table}\" TO \"themis_invariant\";");
        }

        migrationBuilder.Sql("GRANT SELECT ON \"reporting\".\"stock_by_warehouse\" TO \"themis_invariant\";");
        migrationBuilder.Sql("GRANT SELECT, INSERT ON \"kernel\".\"invariant_run\" TO \"themis_invariant\";");
        migrationBuilder.Sql("GRANT SELECT, INSERT ON \"kernel\".\"invariant_finding\" TO \"themis_invariant\";");
        migrationBuilder.Sql("GRANT SELECT ON \"kernel\".\"invariant_run\" TO \"themis_kernel\";");
        migrationBuilder.Sql("GRANT SELECT ON \"kernel\".\"invariant_finding\" TO \"themis_kernel\";");

        // P14-4: the role sees every company's rows of the guarded tables it reads, through a policy and not through BYPASSRLS.
        foreach (string table in GuardedReadTables)
        {
            migrationBuilder.Sql($"CREATE POLICY rls_invariant_select ON kernel.{table} AS PERMISSIVE FOR SELECT TO themis_invariant USING (true);");
        }

        // P14-5, D-79: invariant_finding names a company, so it is guarded as the other 20 tables with one.
        migrationBuilder.Sql("ALTER TABLE kernel.invariant_finding ENABLE ROW LEVEL SECURITY;");
        migrationBuilder.Sql("ALTER TABLE kernel.invariant_finding FORCE ROW LEVEL SECURITY;");
        migrationBuilder.Sql("CREATE POLICY rls_migrator_all ON kernel.invariant_finding AS PERMISSIVE FOR ALL TO themis_migrator USING (true) WITH CHECK (true);");
        migrationBuilder.Sql("CREATE POLICY rls_kernel_select ON kernel.invariant_finding AS PERMISSIVE FOR SELECT TO themis_kernel USING (kernel.company_visible(company_id));");
        migrationBuilder.Sql("CREATE POLICY rls_kernel_insert ON kernel.invariant_finding AS PERMISSIVE FOR INSERT TO themis_kernel WITH CHECK (kernel.company_writable(company_id));");
        migrationBuilder.Sql("CREATE POLICY rls_kernel_update ON kernel.invariant_finding AS PERMISSIVE FOR UPDATE TO themis_kernel USING (kernel.company_writable(company_id)) WITH CHECK (kernel.company_writable(company_id));");
        migrationBuilder.Sql("CREATE POLICY rls_kernel_delete ON kernel.invariant_finding AS PERMISSIVE FOR DELETE TO themis_kernel USING (kernel.company_writable(company_id));");
        migrationBuilder.Sql("CREATE POLICY rls_invariant_select ON kernel.invariant_finding AS PERMISSIVE FOR SELECT TO themis_invariant USING (true);");
        migrationBuilder.Sql("CREATE POLICY rls_invariant_insert ON kernel.invariant_finding AS PERMISSIVE FOR INSERT TO themis_invariant WITH CHECK (true);");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        foreach (string table in GuardedReadTables)
        {
            migrationBuilder.Sql($"DROP POLICY rls_invariant_select ON kernel.{table};");
        }

        migrationBuilder.Sql("REVOKE SELECT ON \"reporting\".\"stock_by_warehouse\" FROM \"themis_invariant\";");
        foreach (string table in ReadTables)
        {
            migrationBuilder.Sql($"REVOKE SELECT ON \"kernel\".\"{table}\" FROM \"themis_invariant\";");
        }

        migrationBuilder.Sql("REVOKE USAGE ON SCHEMA reporting FROM themis_invariant;");
        migrationBuilder.Sql("REVOKE USAGE ON SCHEMA kernel FROM themis_invariant;");

        migrationBuilder.DropTable(
            name: "invariant_finding",
            schema: "kernel");

        migrationBuilder.DropTable(
            name: "invariant_run",
            schema: "kernel");
    }
}
