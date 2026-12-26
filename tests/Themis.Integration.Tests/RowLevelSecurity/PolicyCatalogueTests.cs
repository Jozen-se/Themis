using Npgsql;
using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;
using Themis.Integration.Tests.Posting;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Organisation;

namespace Themis.Integration.Tests.RowLevelSecurity;

/// <summary>
/// The row-level security policies, generated from the database catalogue (milestone 2 step 13a, P13a-2, P13a-8, D-79). The
/// database holds rows of SE01 in all 20 tables with a company, written through the HTTP pipeline, plus a row with no company
/// in each table whose company column admits one. As themis_kernel in the context of another company, A, every statement
/// kind is run against one SE01 row and one null-company row, each addressed by the ctid a superuser read, and the outcome
/// is compared with what P13a-2 states. A statement kind the kernel role is not granted is reported as not granted (the
/// privilege matrix holds those).
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class PolicyCatalogueTests : IAsyncLifetime
{
    /// <summary>P13a-2: the 20 tables with a company_id column.</summary>
    private static readonly string[] GuardedTables =
    [
        "document", "document_line", "fiscal_period", "fiscal_year", "inventory_adjustment", "inventory_entry", "item_company", "item_cost_state",
        "journal_entry", "journal_line", "manual_journal", "number_series", "outbox_event", "posting_profile_rule", "role_assignment", "setting_value",
        "site", "stock_balance", "stock_status_change", "warehouse",
    ];

    /// <summary>P13a-2: readable in every context that is set.</summary>
    private static readonly string[] ReadOpenTables = ["role_assignment", "site", "warehouse"];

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

    [Fact]
    public async Task P13a_2_D_79_every_table_with_a_company_has_forced_row_level_security_and_exactly_the_five_policies_on_the_two_functions()
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.SuperuserConnectionString, Ct);
        List<string> companyTables = await ListAsync(connection,
            """
            SELECT c.table_name FROM information_schema.columns c
            JOIN information_schema.tables t ON t.table_schema = c.table_schema AND t.table_name = c.table_name AND t.table_type = 'BASE TABLE'
            WHERE c.table_schema = 'kernel' AND c.column_name = 'company_id' ORDER BY 1
            """);
        Assert.Equal(GuardedTables, companyTables);

        // Row-level security on exactly these tables, forced so the owner is bound too; no other table in kernel or reporting has it or a policy.
        Assert.Equal(GuardedTables.Select(table => $"{table} enabled forced"), await ListAsync(connection,
            """
            SELECT c.relname || CASE WHEN c.relrowsecurity THEN ' enabled' ELSE ' disabled' END || CASE WHEN c.relforcerowsecurity THEN ' forced' ELSE ' not forced' END
            FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname IN ('kernel', 'reporting') AND (c.relrowsecurity OR c.relforcerowsecurity) ORDER BY 1
            """));

        List<string> expected = [];
        foreach (string table in GuardedTables)
        {
            string select = ReadOpenTables.Contains(table) ? "kernel.company_visible(NULL::uuid)" : "kernel.company_visible(company_id)";
            string insert = table == "outbox_event"
                ? "(kernel.company_writable(company_id) OR ((company_id IS NULL) AND kernel.company_visible(company_id)))"
                : "kernel.company_writable(company_id)";
            expected.Add($"{table} rls_kernel_delete PERMISSIVE {{themis_kernel}} DELETE using kernel.company_writable(company_id) check -");
            expected.Add($"{table} rls_kernel_insert PERMISSIVE {{themis_kernel}} INSERT using - check {insert}");
            expected.Add($"{table} rls_kernel_select PERMISSIVE {{themis_kernel}} SELECT using {select} check -");
            expected.Add($"{table} rls_kernel_update PERMISSIVE {{themis_kernel}} UPDATE using kernel.company_writable(company_id) check kernel.company_writable(company_id)");
            expected.Add($"{table} rls_migrator_all PERMISSIVE {{themis_migrator}} ALL using true check true");
        }

        Assert.Equal(expected, await ListAsync(connection,
            """
            SELECT tablename || ' ' || policyname || ' ' || permissive || ' ' || roles::text || ' ' || cmd || ' using ' || coalesce(qual, '-') || ' check ' || coalesce(with_check, '-')
            FROM pg_policies WHERE schemaname IN ('kernel', 'reporting') ORDER BY tablename, policyname
            """));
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
        // The data really reached every case: three nullable tables, and every kind but DELETE was granted on at least one table.
        // themis_kernel holds DELETE on none of the 20 tables today (the privilege matrix holds that), so the DELETE policy guards
        // a grant that does not exist yet; the catalogue test proves it is there.
        Assert.Equal(3, actual.Count(line => line.Contains("SELECT null row", StringComparison.Ordinal)));
        Assert.All(actual.Where(line => line.Contains(" DELETE ", StringComparison.Ordinal)), line => Assert.EndsWith("not granted", line, StringComparison.Ordinal));
        foreach (string kind in new[] { "SELECT SE01 row", "UPDATE SE01 row", "INSERT for SE01", "SELECT null row", "UPDATE null row" })
        {
            Assert.Contains(actual, line => line.Contains(kind, StringComparison.Ordinal) && !line.EndsWith("not granted", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task P13a_8_D_79_with_no_context_every_guarded_table_shows_0_rows_and_refuses_every_insert_and_a_malformed_context_is_an_error()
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

        await transaction.RollbackAsync(Ct);
        Assert.Equal(expected, actual);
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
    /// SE01 rows in all 20 tables through the pipeline (an adjustment and a stock status change posted, a manual journal drafted;
    /// the fixture holds the organisation, number series, rules and assignments, the truncate the company settings), a null-company
    /// setting and outbox event planted as the owner beside the fixture's PARTY series, and company A. Returns A.
    /// </summary>
    private async Task<Guid> DataAsync()
    {
        StatusChangeTestData changes = new(_db, _host, Ct);
        (Guid item, _) = await changes.StockedItemAsync("RLS-CAT");
        await changes.PostedAsync("rls-cat", StatusChangeTestData.Move(1, item, "2"));
        ManualJournalTestData journals = new(_db, _host, Ct);
        (Guid debit, Guid credit) = await journals.AccountsAsync();
        await journals.DraftAsync("rls-cat", ManualJournalTestData.Pair(debit, credit));
        Guid companyA = await AccountTestData.CreateCompanyAsync(_host, "RLSA", "556000-0013", chart: null, Ct);

        await _db.ExecuteAsMigratorAsync(
            "INSERT INTO kernel.setting_value (id, definition_key, level, company_id, kind, value, version, recorded_at, recorded_by, command_id) " +
            $"VALUES (gen_random_uuid(), 'idempotency.retention_days', 'Installation', NULL, 'Set', '30', 1, now(), '{WellKnownUsers.System.Value}', gen_random_uuid()); " +
            "INSERT INTO kernel.outbox_event SELECT (jsonb_populate_record(NULL::kernel.outbox_event, to_jsonb(o) || jsonb_build_object('id', gen_random_uuid(), 'company_id', NULL))).* " +
            $"FROM kernel.outbox_event o WHERE o.company_id = '{Se01}' LIMIT 1", Ct);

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
