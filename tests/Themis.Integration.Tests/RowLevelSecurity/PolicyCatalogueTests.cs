using Npgsql;
using Themis.Integration.Tests.Documents;
using Themis.Integration.Tests.Invariants;
using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;
using Themis.Integration.Tests.Posting;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Organisation;

namespace Themis.Integration.Tests.RowLevelSecurity;

/// <summary>
/// The row-level security policies, generated from the database catalogue (milestone 2 step 13a, P13a-2, P13a-8, D-79). The
/// database holds rows of SE01 in all 24 tables with a company, written through the HTTP pipeline or, where no command gives a row a company yet, planted, plus a row with no company
/// in each table whose company column admits one. As themis_kernel in the context of another company, A, every statement
/// kind is run against one SE01 row and one null-company row, each addressed by the ctid a superuser read, and the outcome
/// is compared with what P13a-2 states. A statement kind the kernel role is not granted is reported as not granted (the
/// privilege matrix holds those).
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class PolicyCatalogueTests : IAsyncLifetime
{
    /// <summary>P13a-2: the 20 tables with a company_id column of step 13a, since milestone 2 step 14 invariant_finding (P14-5) since milestone 3 step 3 party_role (D-88) and since step 4 the two attachment tables (D-89).</summary>
    private static readonly string[] GuardedTables =
    [
        "attachment", "attachment_content", "document", "document_line", "document_link", "fiscal_period", "fiscal_year", "invariant_finding", "inventory_adjustment", "inventory_entry", "item_company", "item_cost_state",
        "journal_entry", "journal_line", "manual_journal", "number_series", "outbox_event", "party_role", "posting_profile_rule", "role_assignment", "setting_value",
        "site", "stock_balance", "stock_status_change", "warehouse",
    ];

    /// <summary>P13a-2: readable in every context that is set.</summary>
    private static readonly string[] ReadOpenTables = ["role_assignment", "site", "warehouse"];

    /// <summary>P31-3: every module table with a company_id column that has the row-level security form, with its module's role, in name order.</summary>
    private static readonly (string Table, string Role)[] ModuleTables = [("fixture.guarded_counter", "themis_fixture"), ("fixture.order_line_receipt", "themis_fixture"), ("fixture.receipt_claim", "themis_fixture"), ("purchasing.purchase_order", "themis_purchasing"), ("purchasing.purchase_order_line", "themis_purchasing")];

    /// <summary>
    /// P31-3: the one module table with a company_id column and no policy. fixture.counter stands in for a module table in the
    /// tests of the pipeline and the module boundary since milestone 1, and no product database holds it.
    /// </summary>
    private const string ExemptTable = "fixture.counter";

    /// <summary>P14-4 (D-80): the tables the invariant queries read, each with a read policy of its own for themis_invariant.</summary>
    private static readonly string[] InvariantReadTables =
    [
        "document", "document_line", "document_link", "fiscal_period", "inventory_entry", "item_cost_state", "journal_entry", "journal_line", "number_series", "stock_balance",
    ];

    private const string RowLevelSecurity = "rls";
    private static readonly Guid Se01 = Milestone1OrganisationFixture.CompanyId;

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;

    public PolicyCatalogueTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _db.TruncateAsync(Ct);
        _host = await PipelineTestHost.StartAsync(_db);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        await _db.TruncateAsync(CancellationToken.None);
    }

    /// <summary>
    /// Every schema that is not PostgreSQL's own (D-79: every table with a company_id column), the schemas of the modules and the
    /// test-only one of the fixture module included, so that a module table with a company and no policy fails these tests. The one
    /// exemption is a table, <see cref="ExemptTable"/>, and the test names it where it expects it.
    /// </summary>
    private static string ProductSchemas(string column) =>
        $"{column} NOT IN ('pg_catalog', 'information_schema') AND {column} NOT LIKE 'pg\\_toast%' AND {column} NOT LIKE 'pg\\_temp\\_%'";

    [Fact]
    public async Task P13a_2_D_79_every_table_with_a_company_has_forced_row_level_security_and_exactly_the_five_policies_on_the_two_functions()
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.SuperuserConnectionString, Ct);
        List<string> companyTables = await ListAsync(connection,
            $"""
            SELECT c.table_schema || '.' || c.table_name FROM information_schema.columns c
            JOIN information_schema.tables t ON t.table_schema = c.table_schema AND t.table_name = c.table_name AND t.table_type = 'BASE TABLE'
            WHERE {ProductSchemas("c.table_schema")} AND c.column_name = 'company_id' ORDER BY 1
            """);
        string[] moduleTables = [.. ModuleTables.Select(module => module.Table)];
        // In the order of the schemas: fixture, kernel, purchasing.
        string[] guarded = [.. moduleTables.Where(table => table.StartsWith("fixture.", StringComparison.Ordinal)), .. GuardedTables.Select(table => $"kernel.{table}"), .. moduleTables.Where(table => !table.StartsWith("fixture.", StringComparison.Ordinal))];
        Assert.Equal(guarded.Prepend(ExemptTable), companyTables);

        // Every relation of any kind (table, partition, view, materialized view, foreign table) in any of these schemas with a column
        // named like a company is one of the kernel's 25 tables, a listed module table or the exempt one, each with exactly company_id, or one of the two reporting views, which run with
        // their owner's rights and so read through the allow-all policy (the BI role sees every company, a known limit): a company
        // kept under another column name, a module table, or a third view that shows a company fails here (P13a-12).
        string[] reportingViews = ["reporting.stock_by_lot", "reporting.stock_by_warehouse"];
        Assert.Equal(
            guarded.Prepend(ExemptTable).Select(table => $"{table}.company_id r")
                .Concat(reportingViews.SelectMany(view => new[] { $"{view}.company_code v", $"{view}.company_id v" })),
            await ListAsync(connection,
            $"""
            SELECT n.nspname || '.' || c.relname || '.' || a.attname || ' ' || c.relkind::text
            FROM pg_attribute a JOIN pg_class c ON c.oid = a.attrelid JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE {ProductSchemas("n.nspname")} AND a.attnum > 0 AND NOT a.attisdropped AND a.attname ILIKE '%compan%' AND c.relkind IN ('r', 'p', 'v', 'm', 'f')
            ORDER BY 1
            """));

        // Row-level security on exactly these tables, forced so the owner is bound too; no other table in these schemas has it or a policy.
        Assert.Equal(guarded.Select(table => $"{table} enabled forced"), await ListAsync(connection,
            $"""
            SELECT n.nspname || '.' || c.relname || CASE WHEN c.relrowsecurity THEN ' enabled' ELSE ' disabled' END || CASE WHEN c.relforcerowsecurity THEN ' forced' ELSE ' not forced' END
            FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE {ProductSchemas("n.nspname")} AND (c.relrowsecurity OR c.relforcerowsecurity) ORDER BY 1
            """));

        List<string> expected = [];
        foreach ((string table, string role) in ModuleTables)
        {
            // P31-3: the form of RowLevelSecuritySql, on the module's own role and no other.
            string policy = $"{table} rls_{role["themis_".Length..]}";
            expected.Add($"{policy}_delete PERMISSIVE {{{role}}} DELETE using kernel.company_writable(company_id) check -");
            expected.Add($"{policy}_insert PERMISSIVE {{{role}}} INSERT using - check kernel.company_writable(company_id)");
            expected.Add($"{policy}_select PERMISSIVE {{{role}}} SELECT using kernel.company_visible(company_id) check -");
            expected.Add($"{policy}_update PERMISSIVE {{{role}}} UPDATE using kernel.company_writable(company_id) check kernel.company_writable(company_id)");
            expected.Add($"{table} rls_migrator_all PERMISSIVE {{themis_migrator}} ALL using true check true");
        }

        foreach (string table in GuardedTables)
        {
            // In the order of the policy names: the invariant check's own come first.
            if (table == "invariant_finding")
            {
                expected.Add($"kernel.{table} rls_invariant_insert PERMISSIVE {{themis_invariant}} INSERT using - check true");
            }

            if (table == "invariant_finding" || InvariantReadTables.Contains(table))
            {
                expected.Add($"kernel.{table} rls_invariant_select PERMISSIVE {{themis_invariant}} SELECT using true check -");
            }

            string select = ReadOpenTables.Contains(table) ? "kernel.company_visible(NULL::uuid)" : "kernel.company_visible(company_id)";
            string insert = table == "outbox_event"
                ? "(kernel.company_writable(company_id) OR ((company_id IS NULL) AND kernel.company_visible(company_id)))"
                : "kernel.company_writable(company_id)";
            expected.Add($"kernel.{table} rls_kernel_delete PERMISSIVE {{themis_kernel}} DELETE using kernel.company_writable(company_id) check -");
            expected.Add($"kernel.{table} rls_kernel_insert PERMISSIVE {{themis_kernel}} INSERT using - check {insert}");
            expected.Add($"kernel.{table} rls_kernel_select PERMISSIVE {{themis_kernel}} SELECT using {select} check -");
            expected.Add($"kernel.{table} rls_kernel_update PERMISSIVE {{themis_kernel}} UPDATE using kernel.company_writable(company_id) check kernel.company_writable(company_id)");
            expected.Add($"kernel.{table} rls_migrator_all PERMISSIVE {{themis_migrator}} ALL using true check true");
        }

        Assert.Equal(expected.Order(StringComparer.Ordinal), (await ListAsync(connection,
            $"""
            SELECT schemaname || '.' || tablename || ' ' || policyname || ' ' || permissive || ' ' || roles::text || ' ' || cmd || ' using ' || coalesce(qual, '-') || ' check ' || coalesce(with_check, '-')
            FROM pg_policies WHERE {ProductSchemas("schemaname")} ORDER BY schemaname, tablename, policyname
            """)).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task P13a_2_P13a_8_D_79_as_themis_kernel_in_company_A_every_statement_kind_on_a_row_of_SE01_and_on_a_null_company_row_does_what_P13a_2_states()
    {
        Guid companyA = await DataAsync();
        List<string> expected = [];
        List<string> actual = [];

        await using NpgsqlConnection superuser = await PostgresFixture.OpenAsync(_db.SuperuserConnectionString, Ct);
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.ConnectionStringFor("themis_app"), Ct);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(Ct);
        await ExecuteAsync(connection, TestCompanyContext.CompanySql(companyA) + "; SET LOCAL ROLE themis_kernel");

        foreach (string table in GuardedTables)
        {
            Privileges granted = await PrivilegesAsync(superuser, table);
            bool readOpen = ReadOpenTables.Contains(table);
            bool nullable = await NullableAsync(superuser, table);

            string se01 = await CtidAsync(superuser, table, $"company_id = '{Se01}'");
            Probe(expected, actual, table, "SELECT SE01 row", granted.Select, readOpen ? "1 row" : "0 rows",
                await RunAsync(connection, $"SELECT * FROM kernel.{table} WHERE ctid = '{se01}'"));
            Probe(expected, actual, table, "UPDATE SE01 row", granted.UpdateColumn is not null, "0 rows",
                await RunAsync(connection, $"UPDATE kernel.{table} SET {granted.UpdateColumn ?? "company_id"} = {granted.UpdateColumn ?? "company_id"} WHERE ctid = '{se01}'"));
            Probe(expected, actual, table, "DELETE SE01 row", granted.Delete, "0 rows",
                await RunAsync(connection, $"DELETE FROM kernel.{table} WHERE ctid = '{se01}'"));
            Probe(expected, actual, table, "INSERT for SE01", granted.Insert, RowLevelSecurity,
                await RunAsync(connection, $"INSERT INTO kernel.{table} (company_id) VALUES ('{Se01}')"));
            // The policy lets a row of the context's own company through; the row then fails on a NOT NULL column it lacks.
            Probe(expected, actual, table, "INSERT for A", granted.Insert, "23502",
                await RunAsync(connection, $"INSERT INTO kernel.{table} (company_id) VALUES ('{companyA}')"));

            if (!nullable)
            {
                continue;
            }

            string none = await CtidAsync(superuser, table, "company_id IS NULL");
            Probe(expected, actual, table, "SELECT null row", granted.Select, "1 row",
                await RunAsync(connection, $"SELECT * FROM kernel.{table} WHERE ctid = '{none}'"));
            Probe(expected, actual, table, "UPDATE null row", granted.UpdateColumn is not null, "0 rows",
                await RunAsync(connection, $"UPDATE kernel.{table} SET {granted.UpdateColumn ?? "company_id"} = {granted.UpdateColumn ?? "company_id"} WHERE ctid = '{none}'"));
            Probe(expected, actual, table, "DELETE null row", granted.Delete, "0 rows",
                await RunAsync(connection, $"DELETE FROM kernel.{table} WHERE ctid = '{none}'"));
            // P13a-2: an outbox event with no company may be inserted in any context that is set (it then fails on NOT NULL).
            Probe(expected, actual, table, "INSERT null company", granted.Insert, table == "outbox_event" ? "23502" : RowLevelSecurity,
                await RunAsync(connection, $"INSERT INTO kernel.{table} (company_id) VALUES (NULL)"));
        }

        await transaction.RollbackAsync(Ct);
        Assert.Equal(expected, actual);
        // The data really reached every case: six nullable tables, and every kind but DELETE was granted on at least one table.
        // themis_kernel holds DELETE on none of the 24 tables today (the privilege matrix holds that), so the DELETE policy guards
        // a grant that does not exist yet; the catalogue test proves it is there.
        Assert.Equal(6, actual.Count(line => line.Contains("SELECT null row", StringComparison.Ordinal)));
        Assert.All(actual.Where(line => line.Contains(" DELETE ", StringComparison.Ordinal)), line => Assert.EndsWith("not granted", line, StringComparison.Ordinal));
        foreach (string kind in new[] { "SELECT SE01 row", "UPDATE SE01 row", "INSERT for SE01", "SELECT null row", "UPDATE null row" })
        {
            Assert.Contains(actual, line => line.Contains(kind, StringComparison.Ordinal) && !line.EndsWith("not granted", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task P13a_2_D_79_a_planted_equals_operator_for_uuid_or_text_uuid_type_or_current_setting_ahead_on_the_search_path_does_not_change_what_the_policies_let_through()
    {
        Guid companyA = await DataAsync();
        await using NpgsqlConnection superuser = await PostgresFixture.OpenAsync(_db.SuperuserConnectionString, Ct);
        // The plants (review of PR 127, Note 2; RR-159 (4)): an = for uuid and one for text that are always true, a type named uuid
        // that is text, and a current_setting that answers SE01, whatever the context is. Planting
        // needs a superuser or the migrator; no Themis login holds CREATE on a schema. USAGE for everyone, so the lookup finds them.
        await ExecuteAsync(superuser,
            """
            CREATE SCHEMA rls_plant_operator;
            CREATE FUNCTION rls_plant_operator.always(uuid, uuid) RETURNS boolean LANGUAGE sql IMMUTABLE RETURN true;
            CREATE OPERATOR rls_plant_operator.= (LEFTARG = uuid, RIGHTARG = uuid, FUNCTION = rls_plant_operator.always);
            CREATE SCHEMA rls_plant_type;
            CREATE DOMAIN rls_plant_type.uuid AS text;
            CREATE SCHEMA rls_plant_text;
            CREATE FUNCTION rls_plant_text.always(text, text) RETURNS boolean LANGUAGE sql IMMUTABLE RETURN true;
            CREATE OPERATOR rls_plant_text.= (LEFTARG = text, RIGHTARG = text, FUNCTION = rls_plant_text.always);
            CREATE SCHEMA rls_plant_setting;
            """ +
            $"CREATE FUNCTION rls_plant_setting.current_setting(text, boolean) RETURNS text LANGUAGE sql STABLE RETURN '{Se01}'::text; " +
            $"CREATE FUNCTION rls_plant_setting.current_setting(text) RETURNS text LANGUAGE sql STABLE RETURN '{Se01}'::text; " +
            "GRANT USAGE ON SCHEMA rls_plant_operator, rls_plant_type, rls_plant_text, rls_plant_setting TO PUBLIC;");
        try
        {
            List<string> plain = await VisibleAsync(companyA, null);
            Assert.Contains(plain, line => line.EndsWith(" read 0 SE01 rows, insert for SE01 rls", StringComparison.Ordinal));
            Assert.Equal(plain, await VisibleAsync(companyA, "rls_plant_operator, pg_catalog"));
            Assert.Equal(plain, await VisibleAsync(companyA, "rls_plant_type, pg_catalog"));
            // The two later plants are what an unqualified name finds, so equal answers mean that the policies use none.
            await ExecuteAsync(superuser, "SET search_path = rls_plant_text, pg_catalog");
            Assert.Equal(1L, await CountAsync(superuser, "SELECT count(*) WHERE 'a'::text = 'b'::text"));
            await ExecuteAsync(superuser, "SET search_path = rls_plant_setting, pg_catalog");
            Assert.Equal(1L, await CountAsync(superuser, $"SELECT count(*) WHERE current_setting('themis.no_such_setting', true) = '{Se01}' AND current_setting('themis.no_such_setting') = '{Se01}'"));
            Assert.Equal(plain, await VisibleAsync(companyA, "rls_plant_text, pg_catalog"));
            Assert.Equal(plain, await VisibleAsync(companyA, "rls_plant_setting, pg_catalog"));
        }
        finally
        {
            await ExecuteAsync(superuser, "DROP SCHEMA rls_plant_operator CASCADE; DROP SCHEMA rls_plant_type CASCADE; DROP SCHEMA rls_plant_text CASCADE; DROP SCHEMA rls_plant_setting CASCADE");
        }
    }

    /// <summary>Per guarded table that themis_kernel may read, in company A's context and on the given search_path: SE01 rows read, and an insert for SE01.</summary>
    private async Task<List<string>> VisibleAsync(Guid companyA, string? searchPath)
    {
        List<string> lines = [];
        await using NpgsqlConnection superuser = await PostgresFixture.OpenAsync(_db.SuperuserConnectionString, Ct);
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.ConnectionStringFor("themis_app"), Ct);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(Ct);
        await ExecuteAsync(connection, TestCompanyContext.CompanySql(companyA) + "; SET LOCAL ROLE themis_kernel" + (searchPath is null ? "" : $"; SET LOCAL search_path = {searchPath}"));
        foreach (string table in GuardedTables.Except(ReadOpenTables))
        {
            Privileges granted = await PrivilegesAsync(superuser, table);
            if (!granted.Select)
            {
                continue;
            }

            string read = await RunAsync(connection, $"SELECT 1 FROM kernel.{table} WHERE company_id OPERATOR(pg_catalog.=) '{Se01}'::pg_catalog.uuid");
            string insert = granted.Insert ? await RunAsync(connection, $"INSERT INTO kernel.{table} (company_id) VALUES ('{Se01}'::pg_catalog.uuid)") : "not granted";
            lines.Add($"{table} read {read.Replace("row", "SE01 row", StringComparison.Ordinal)}, insert for SE01 {insert}");
        }

        await transaction.RollbackAsync(Ct);
        return lines;
    }

    [Fact]
    public async Task P13a_8_D_79_with_no_context_every_guarded_table_shows_0_rows_and_refuses_every_insert_a_malformed_context_is_an_error_and_an_unknown_id_sees_only_null_and_read_open_rows()
    {
        await DataAsync();
        await using NpgsqlConnection superuser = await PostgresFixture.OpenAsync(_db.SuperuserConnectionString, Ct);
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.ConnectionStringFor("themis_app"), Ct);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(Ct);
        await ExecuteAsync(connection, "SET LOCAL ROLE themis_kernel");
        List<string> expected = [];
        List<string> actual = [];

        foreach (string table in GuardedTables)
        {
            Privileges granted = await PrivilegesAsync(superuser, table);
            Assert.True(await CountAsync(superuser, $"SELECT count(*) FROM kernel.{table}") > 0, $"kernel.{table} holds no row, so the test proves nothing for it.");
            Probe(expected, actual, table, "SELECT all", granted.Select, "0 rows", await RunAsync(connection, $"SELECT * FROM kernel.{table}"));
            string column = granted.UpdateColumn ?? "company_id";
            Probe(expected, actual, table, "UPDATE all", granted.UpdateColumn is not null, "0 rows", await RunAsync(connection, $"UPDATE kernel.{table} SET {column} = {column}"));
            Probe(expected, actual, table, "INSERT for SE01", granted.Insert, RowLevelSecurity, await RunAsync(connection, $"INSERT INTO kernel.{table} (company_id) VALUES ('{Se01}')"));
            if (await NullableAsync(superuser, table))
            {
                Probe(expected, actual, table, "INSERT null company", granted.Insert, RowLevelSecurity, await RunAsync(connection, $"INSERT INTO kernel.{table} (company_id) VALUES (NULL)"));
            }
        }

        // An empty value is the same as no value (fail closed); anything that is neither installation nor a uuid is an error.
        await ExecuteAsync(connection, "SELECT pg_catalog.set_config('themis.company', '', true)");
        Assert.Equal("0 rows", await RunAsync(connection, "SELECT * FROM kernel.site"));
        await ExecuteAsync(connection, "SELECT pg_catalog.set_config('themis.company', 'nonsense', true)");
        foreach (string table in GuardedTables)
        {
            // Every table, the read-open ones and their null-company rows included.
            Assert.Equal((table, "22P02"), (table, await RunAsync(connection, $"SELECT * FROM kernel.{table}")));
        }

        // A well-formed id of no company (all zeros) is not malformed: like any company context it sees the null-company rows
        // and the read-open tables, and no row of a company.
        await ExecuteAsync(connection, "SELECT pg_catalog.set_config('themis.company', '00000000-0000-0000-0000-000000000000', true)");
        foreach (string table in GuardedTables)
        {
            long all = await CountAsync(superuser, $"SELECT count(*) FROM kernel.{table}");
            long none = await CountAsync(superuser, $"SELECT count(*) FROM kernel.{table} WHERE company_id IS NULL");
            string seen = await RunAsync(connection, $"SELECT * FROM kernel.{table}");
            long expectedRows = ReadOpenTables.Contains(table) ? all : none;
            Assert.Equal((table, expectedRows == 1 ? "1 row" : $"{expectedRows} rows"), (table, seen));
        }

        await transaction.RollbackAsync(Ct);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task P13a_2_D_79_in_its_own_company_context_the_kernel_cannot_move_a_row_to_another_company_or_to_no_company()
    {
        Guid companyA = await DataAsync();
        await using NpgsqlConnection superuser = await PostgresFixture.OpenAsync(_db.SuperuserConnectionString, Ct);
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.ConnectionStringFor("themis_app"), Ct);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(Ct);
        await ExecuteAsync(connection, TestCompanyContext.CompanySql(Se01) + "; SET LOCAL ROLE themis_kernel");
        List<string> expected = [];
        List<string> actual = [];

        foreach (string table in GuardedTables)
        {
            bool granted = await FlagAsync(superuser, $"SELECT has_column_privilege('themis_kernel', 'kernel.{table}', 'company_id', 'UPDATE')");
            string own = await CtidAsync(superuser, table, $"company_id = '{Se01}'");
            // The row is the context's own and writable; the new row fails the UPDATE policy's WITH CHECK before any constraint.
            Probe(expected, actual, table, "UPDATE own row to A", granted, RowLevelSecurity, await RunAsync(connection, $"UPDATE kernel.{table} SET company_id = '{companyA}' WHERE ctid = '{own}'"));
            Probe(expected, actual, table, "UPDATE own row to null", granted, RowLevelSecurity, await RunAsync(connection, $"UPDATE kernel.{table} SET company_id = NULL WHERE ctid = '{own}'"));
        }

        await transaction.RollbackAsync(Ct);
        Assert.Equal(expected, actual);
        Assert.Contains(actual, line => line.EndsWith("to A: rls", StringComparison.Ordinal));
    }

    [Fact]
    public async Task P13a_12_D_79_a_row_lock_on_a_read_open_row_of_another_company_or_on_a_null_company_row_returns_0_rows()
    {
        // The finding of the design note: FOR SHARE and FOR UPDATE need the UPDATE policy, which another company's row and a
        // null-company row fail, so the locking read sees nothing although the plain read sees the row. No merged statement
        // takes such a lock (docs/development.md); one that needs it is a stop point.
        Guid companyA = await DataAsync();
        await using NpgsqlConnection superuser = await PostgresFixture.OpenAsync(_db.SuperuserConnectionString, Ct);
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.ConnectionStringFor("themis_app"), Ct);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(Ct);
        await ExecuteAsync(connection, TestCompanyContext.CompanySql(companyA) + "; SET LOCAL ROLE themis_kernel");
        List<string> expected = [];
        List<string> actual = [];

        foreach (string table in GuardedTables)
        {
            Privileges granted = await PrivilegesAsync(superuser, table);
            List<(string Row, string Ctid)> rows = [];
            if (ReadOpenTables.Contains(table))
            {
                rows.Add(("SE01 row", await CtidAsync(superuser, table, $"company_id = '{Se01}'")));
            }

            if (await NullableAsync(superuser, table))
            {
                rows.Add(("null row", await CtidAsync(superuser, table, "company_id IS NULL")));
            }

            foreach ((string row, string ctid) in rows)
            {
                Probe(expected, actual, table, $"SELECT {row}", granted.Select, "1 row", await RunAsync(connection, $"SELECT * FROM kernel.{table} WHERE ctid = '{ctid}'"));
                foreach (string mode in new[] { "FOR SHARE", "FOR UPDATE" })
                {
                    Probe(expected, actual, table, $"SELECT {row} {mode}", granted.UpdateColumn is not null, "0 rows", await RunAsync(connection, $"SELECT * FROM kernel.{table} WHERE ctid = '{ctid}' {mode}"));
                }
            }
        }

        await transaction.RollbackAsync(Ct);
        Assert.Equal(expected, actual);
        Assert.Contains(actual, line => line.Contains("SE01 row FOR UPDATE: 0 rows", StringComparison.Ordinal));
        Assert.Contains(actual, line => line.Contains("null row FOR UPDATE: 0 rows", StringComparison.Ordinal));
    }

    // ---- data ----------------------------------------------------------------------------------------------------------

    /// <summary>
    /// SE01 rows in all 25 tables through the pipeline (an adjustment and a stock status change posted, a manual journal drafted, a supplier;
    /// the fixture holds the organisation, number series, rules and assignments, the truncate the company settings), a null-company
    /// setting and outbox event planted as the owner beside the fixture's PARTY series, an attachment with its content of SE01 and one of no company planted, since no command gives one a company yet
    /// (D-89), a link between two lines planted, since no kernel command creates one (D-90), and company A. Returns A.
    /// </summary>
    private async Task<Guid> DataAsync()
    {
        StatusChangeTestData changes = new(_db, _host, Ct);
        (Guid item, _) = await changes.StockedItemAsync("RLS-CAT");
        await changes.PostedAsync("rls-cat", StatusChangeTestData.Move(1, item, "2"));
        ManualJournalTestData journals = new(_db, _host, Ct);
        (Guid debit, Guid credit) = await journals.AccountsAsync();
        await journals.DraftAsync("rls-cat", ManualJournalTestData.Pair(debit, credit));
        await PartyRoleBodies.SupplierAsync(_host, "Rls Catalogue", Ct);
        Guid companyA = await AccountTestData.CreateCompanyAsync(_host, "RLSA", "556000-0013", chart: null, Ct);

        await _db.ExecuteAsMigratorAsync(
            "INSERT INTO kernel.setting_value (id, definition_key, level, company_id, kind, value, version, recorded_at, recorded_by, command_id) " +
            $"VALUES (gen_random_uuid(), 'idempotency.retention_days', 'Installation', NULL, 'Set', '30', 1, now(), '{WellKnownUsers.System.Value}', gen_random_uuid()); " +
            "INSERT INTO kernel.outbox_event SELECT (jsonb_populate_record(NULL::kernel.outbox_event, to_jsonb(o) || jsonb_build_object('id', gen_random_uuid(), 'company_id', NULL))).* " +
            $"FROM kernel.outbox_event o WHERE o.company_id = '{Se01}' LIMIT 1", Ct);
        await AttachmentTestData.PlantAsync(_db, Se01, Ct);
        await AttachmentTestData.PlantAsync(_db, null, Ct);
        await _db.ExecuteAsMigratorAsync(
            "INSERT INTO kernel.document_link (id, company_id, from_line_id, to_line_id, link_type, quantity_base, created_at, created_by, updated_at, updated_by) " +
            $"SELECT gen_random_uuid(), '{Se01}', min(id::text)::uuid, max(id::text)::uuid, 'Fulfils', 1, now(), '{WellKnownUsers.System.Value}', now(), '{WellKnownUsers.System.Value}' FROM kernel.document_line WHERE company_id = '{Se01}'", Ct);
        await InvariantRunData.PlantAsync(_db, TimeProvider.System.GetUtcNow(), Ct, ("I-01", Se01), ("I-02", null));

        await using NpgsqlConnection superuser = await PostgresFixture.OpenAsync(_db.SuperuserConnectionString, Ct);
        foreach (string table in GuardedTables)
        {
            Assert.True(await CountAsync(superuser, $"SELECT count(*) FROM kernel.{table} WHERE company_id = '{Se01}'") > 0, $"kernel.{table} holds no SE01 row.");
            if (await NullableAsync(superuser, table))
            {
                Assert.True(await CountAsync(superuser, $"SELECT count(*) FROM kernel.{table} WHERE company_id IS NULL") > 0, $"kernel.{table} holds no null-company row.");
            }
        }

        return companyA;
    }

    // ---- helpers -------------------------------------------------------------------------------------------------------

    private sealed record Privileges(bool Select, string? UpdateColumn, bool Delete, bool Insert);

    private static void Probe(List<string> expected, List<string> actual, string table, string statement, bool granted, string outcome, string observed)
    {
        expected.Add($"{table} {statement}: {(granted ? outcome : "not granted")}");
        actual.Add($"{table} {statement}: {(observed == "42501 privilege" ? "not granted" : observed)}");
    }

    /// <summary>The statement's outcome inside a savepoint: "N row(s)", "rls" for the row-level security refusal, "42501 privilege" for a missing grant, or the SQLSTATE.</summary>
    private static async Task<string> RunAsync(NpgsqlConnection connection, string sql)
    {
        await ExecuteAsync(connection, "SAVEPOINT probe");
        try
        {
            await using NpgsqlCommand command = new(sql, connection);
            int rows = 0;
            if (sql.StartsWith("SELECT", StringComparison.Ordinal))
            {
                await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(Ct);
                while (await reader.ReadAsync(Ct))
                {
                    rows++;
                }
            }
            else
            {
                rows = await command.ExecuteNonQueryAsync(Ct);
            }

            await ExecuteAsync(connection, "RELEASE SAVEPOINT probe");
            return rows == 1 ? "1 row" : $"{rows} rows";
        }
        catch (PostgresException exception)
        {
            await ExecuteAsync(connection, "ROLLBACK TO SAVEPOINT probe");
            return exception.SqlState switch
            {
                PostgresErrorCodes.InsufficientPrivilege when exception.MessageText.StartsWith("new row violates row-level security policy for table", StringComparison.Ordinal) => RowLevelSecurity,
                PostgresErrorCodes.InsufficientPrivilege when exception.MessageText.StartsWith("permission denied", StringComparison.Ordinal) => "42501 privilege",
                _ => exception.SqlState,
            };
        }
    }

    private static async Task<Privileges> PrivilegesAsync(NpgsqlConnection superuser, string table)
    {
        string name = $"kernel.{table}";
        List<string> updatable = await ListAsync(superuser,
            $"SELECT column_name FROM information_schema.columns WHERE table_schema = 'kernel' AND table_name = '{table}' AND has_column_privilege('themis_kernel', '{name}', column_name, 'UPDATE') ORDER BY ordinal_position");
        return new Privileges(
            await FlagAsync(superuser, $"SELECT has_table_privilege('themis_kernel', '{name}', 'SELECT')"),
            updatable.Count == 0 ? null : updatable[0],
            await FlagAsync(superuser, $"SELECT has_table_privilege('themis_kernel', '{name}', 'DELETE')"),
            await FlagAsync(superuser, $"SELECT has_column_privilege('themis_kernel', '{name}', 'company_id', 'INSERT')"));
    }

    private static async Task<bool> NullableAsync(NpgsqlConnection superuser, string table) =>
        await FlagAsync(superuser, $"SELECT is_nullable = 'YES' FROM information_schema.columns WHERE table_schema = 'kernel' AND table_name = '{table}' AND column_name = 'company_id'");

    private static async Task<string> CtidAsync(NpgsqlConnection superuser, string table, string condition)
    {
        await using NpgsqlCommand command = new($"SELECT ctid::text FROM kernel.{table} WHERE {condition} LIMIT 1", superuser);
        return (string)(await command.ExecuteScalarAsync(Ct) ?? throw new InvalidOperationException($"kernel.{table} has no row where {condition}."));
    }

    private static async Task<bool> FlagAsync(NpgsqlConnection connection, string sql)
    {
        await using NpgsqlCommand command = new(sql, connection);
        return (bool)(await command.ExecuteScalarAsync(Ct))!;
    }

    private static async Task<long> CountAsync(NpgsqlConnection connection, string sql)
    {
        await using NpgsqlCommand command = new(sql, connection);
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }

    private static async Task<List<string>> ListAsync(NpgsqlConnection connection, string sql)
    {
        List<string> rows = [];
        await using NpgsqlCommand command = new(sql, connection);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using NpgsqlCommand command = new(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }
}
