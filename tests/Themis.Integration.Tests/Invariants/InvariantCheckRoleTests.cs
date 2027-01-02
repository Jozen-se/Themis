using Npgsql;
using Themis.Kernel.Organisation;
using Themis.Kernel.Persistence.Privileges;

namespace Themis.Integration.Tests.Invariants;

/// <summary>
/// The login role themis_invariant (milestone 2 step 14, release 14-1; D-80, RR-88, P14-3, P14-4, P14-9): it sees every row of every
/// company in what the queries read, as the owner does, and is refused everything else. The queries' columns are stated here, so that a
/// new one is a decision: what a query returns is stored and shown to who reads the run (P14-8).
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class InvariantCheckRoleTests : IAsyncLifetime
{
    private static readonly Guid Se01 = Milestone1OrganisationFixture.CompanyId;

    /// <summary>
    /// Every column of every query file, none of them personal data (P14-8). prefix and document_number carry the text of a number series
    /// prefix, which an administrator sets, not the free text of a user.
    /// </summary>
    private static readonly Dictionary<string, string> Columns = new(StringComparer.Ordinal)
    {
        ["I-01"] = "company_id, journal_entry_id, entry_number, posting_date, balance",
        ["I-02"] = "company_id, table_name, id, violation",
        ["I-03"] = "company_id, item_id, warehouse_id, lot_id, stock_status, on_hand_base, entry_quantity, violation",
        ["I-04"] = "company_id, item_id, quantity_base, inventory_value, entry_quantity, entry_value, violation",
        ["I-06"] = "company_id, posting_date, ledger_balance, inventory_cost, difference",
        ["I-08"] = "company_id, entity_id, table_name, violation",
        ["I-09"] = "company_id, series_id, document_type, prefix, number, violation, journal_entry_id, entry_number, document_id, document_number",
        ["I-15"] = "company_id, item_id, warehouse_id, reported_value, expected_value, violation",
        ["I-16"] = "company_id, entity_id, table_name, violation",
        ["I-17"] = "company_id, journal_entry_id, journal_line_id, account_id, violation",
        ["I-18"] = "company_id, entity_id, table_name, violation",
        ["I-19"] = "company_id, entity_id, table_name, violation",
        ["I-20"] = "company_id, part, source_line_id, posting_date, amount, expected, txn_amount, expected_txn",
    };

    private readonly PostgresFixture _db;

    public InvariantCheckRoleTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _db.TruncateAsync(Ct);

    public async ValueTask DisposeAsync() => await _db.TruncateAsync(CancellationToken.None);

    [Fact]
    public async Task P14_2_P14_8_every_query_file_returns_company_id_first_and_only_the_columns_listed_here_as_free_of_personal_data()
    {
        await using NpgsqlConnection connection = await InvariantQueries.OpenAsync(_db.SuperuserConnectionString, Ct);
        Dictionary<string, string> actual = new(StringComparer.Ordinal);
        foreach (string id in InvariantQueries.Covered)
        {
            await using NpgsqlCommand command = new(InvariantQueries.Sql(id), connection);
            await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(Ct);
            Assert.True(reader.GetName(0) == "company_id" && reader.GetDataTypeName(0) == "uuid", $"{id}.sql returns {reader.GetName(0)} ({reader.GetDataTypeName(0)}) first, not company_id (uuid) (P14-2).");
            actual[id] = string.Join(", ", Enumerable.Range(0, reader.FieldCount).Select(reader.GetName));
        }

        Assert.Equal(Columns.OrderBy(pair => pair.Key, StringComparer.Ordinal), actual.OrderBy(pair => pair.Key, StringComparer.Ordinal));
    }

    [Fact]
    public async Task RR_88_P14_9_every_query_as_themis_invariant_returns_the_owners_rows_on_a_database_with_violations_in_two_companies()
    {
        await PlantAsync();
        await using NpgsqlConnection owner = await PostgresFixture.OpenAsync(_db.SuperuserConnectionString, Ct);
        await using NpgsqlConnection invariant = await PostgresFixture.OpenAsync(_db.ConnectionStringFor("themis_invariant"), Ct);

        foreach (string id in InvariantQueries.Covered)
        {
            IReadOnlyList<string> expected = await InvariantQueries.RowsAsync(owner, id, Ct);
            Assert.Equal(expected, await InvariantQueries.RowsAsync(invariant, id, Ct));
            if (id == "I-02")
            {
                // The table constraints refuse every violation of I-02, also here; the reads below cover its tables.
                Assert.Empty(expected);
                continue;
            }

            foreach (Guid company in new[] { Se01, InvariantCheckData.Other.Id })
            {
                Assert.True(expected.Any(row => row.StartsWith($"company_id={company};", StringComparison.Ordinal)), $"{id} has no violation of company {company} to compare.");
            }
        }
    }

    [Fact]
    public async Task RR_88_P14_4_themis_invariant_reads_every_row_of_every_table_and_view_it_is_granted()
    {
        await PlantAsync();
        await InvariantRunData.PlantAsync(_db, TimeProvider.System.GetUtcNow(), Ct, ("I-01", Se01), ("I-01", InvariantCheckData.Other.Id), ("I-01", null));
        foreach (TableGrant grant in KernelPrivilegeMatrix.InvariantCheck)
        {
            string sql = $"SELECT coalesce(array_agg(t::text ORDER BY t::text COLLATE \"C\"), '{{}}') FROM {grant.Schema}.{grant.Table} t";
            string[] expected = (string[])(await InvariantCheckData.ScalarAsync(_db.SuperuserConnectionString, sql, Ct))!;
            Assert.True(expected.Length > 0, $"{grant.Schema}.{grant.Table} has no row to compare.");
            Assert.Equal(expected, (string[])(await InvariantCheckData.ScalarAsync(_db.ConnectionStringFor("themis_invariant"), sql, Ct))!);
        }
    }

    [Fact]
    public async Task I_14_P14_3_R_LED_06_themis_invariant_is_refused_every_write_and_every_read_outside_its_grant_on_every_table_and_view()
    {
        string[] relations = (string[])(await InvariantCheckData.ScalarAsync(_db.SuperuserConnectionString,
            """
            SELECT array_agg(c.relkind::text || ' ' || format('%I.%I', n.nspname, c.relname) || ' ' || (SELECT quote_ident(a.attname) FROM pg_attribute a WHERE a.attrelid = c.oid AND a.attnum > 0 AND NOT a.attisdropped ORDER BY a.attnum LIMIT 1) ORDER BY 1)
            FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE c.relkind IN ('r', 'p', 'v', 'm', 'f') AND n.nspname NOT LIKE 'pg\_%' AND n.nspname <> 'information_schema'
            """, Ct))!;
        HashSet<string> readable = KernelPrivilegeMatrix.InvariantCheck.Select(grant => $"{grant.Schema}.{grant.Table}").ToHashSet(StringComparer.Ordinal);
        HashSet<string> insertable = KernelPrivilegeMatrix.InvariantCheck.Where(grant => grant.Privileges.Contains(TablePrivilege.Insert)).Select(grant => $"{grant.Schema}.{grant.Table}").ToHashSet(StringComparer.Ordinal);
        Assert.Equal(["kernel.invariant_finding", "kernel.invariant_run"], insertable.Order(StringComparer.Ordinal));
        Assert.True(relations.Length > 40, $"Only {relations.Length} tables and views found.");

        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.ConnectionStringFor("themis_invariant"), Ct);
        List<string> wrong = [];
        int read = 0;
        foreach (string[] relation in relations.Select(line => line.Split(' ')))
        {
            (string kind, string name, string column) = (relation[0], relation[1], relation[2]);
            string? select = await StateAsync(connection, $"SELECT 1 FROM {name} LIMIT 1");
            read += select is null ? 1 : 0;
            Check(select, readable.Contains(name) ? null : PostgresErrorCodes.InsufficientPrivilege, $"SELECT {name}");
            if (kind != "r")
            {
                // A view that aggregates is refused as not updatable before privileges are looked at, so the catalogue is asked.
                Assert.Equal(false, await InvariantCheckData.ScalarAsync(_db.SuperuserConnectionString, $"SELECT has_table_privilege('themis_invariant', '{name}', 'INSERT, UPDATE, DELETE, TRUNCATE')", Ct));
                continue;
            }

            if (!insertable.Contains(name))
            {
                Check(await StateAsync(connection, $"INSERT INTO {name} DEFAULT VALUES"), PostgresErrorCodes.InsufficientPrivilege, $"INSERT {name}");
            }

            Check(await StateAsync(connection, $"UPDATE {name} SET {column} = NULL"), PostgresErrorCodes.InsufficientPrivilege, $"UPDATE {name}");
            Check(await StateAsync(connection, $"DELETE FROM {name}"), PostgresErrorCodes.InsufficientPrivilege, $"DELETE {name}");
            Check(await StateAsync(connection, $"TRUNCATE {name}"), PostgresErrorCodes.InsufficientPrivilege, $"TRUNCATE {name}");
        }

        Assert.Empty(wrong);
        Assert.Equal(readable.Count, read);

        void Check(string? state, string? expected, string statement)
        {
            if (state != expected)
            {
                wrong.Add($"{statement}: {state ?? "accepted"}, expected {expected ?? "accepted"}");
            }
        }
    }

    [Fact]
    public async Task I_14_P14_3_themis_invariant_executes_no_Themis_function_takes_no_other_role_creates_nothing_and_cannot_pass_row_level_security()
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.ConnectionStringFor("themis_invariant"), Ct);
        foreach (string statement in new[]
                 {
                     $"SELECT kernel.company_visible('{Se01}')", $"SELECT kernel.company_writable('{Se01}')",
                     "SET ROLE themis_kernel", "SET ROLE themis_app", "SET ROLE themis_migrator", "SET ROLE themis_reporting",
                     "CREATE TABLE kernel.planted (id int)", "CREATE TABLE reporting.planted (id int)", "CREATE TABLE public.planted (id int)",
                     "CREATE TEMP TABLE planted (id int)", "CREATE SCHEMA planted", "SET session_replication_role = replica",
                     "ALTER TABLE kernel.invariant_run DISABLE ROW LEVEL SECURITY",
                 })
        {
            Assert.True(await StateAsync(connection, statement) == PostgresErrorCodes.InsufficientPrivilege, $"{statement} was not refused with 42501.");
        }

        // No function of the schemas Themis makes is executable, whatever its name.
        Assert.Equal(0L, await InvariantCheckData.ScalarAsync(_db.SuperuserConnectionString,
            "SELECT count(*) FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname IN ('kernel', 'reporting') AND has_function_privilege('themis_invariant', p.oid, 'EXECUTE')", Ct));
        // The attributes, and no membership either way (P14-3: NOINHERIT, no superuser, no BYPASSRLS).
        Assert.Equal("login, noinherit, nosuperuser, nobypassrls, nocreaterole, nocreatedb, noreplication, 0 memberships", await InvariantCheckData.ScalarAsync(_db.SuperuserConnectionString,
            """
            SELECT concat_ws(', ', CASE WHEN rolcanlogin THEN 'login' END, CASE WHEN NOT rolinherit THEN 'noinherit' END, CASE WHEN NOT rolsuper THEN 'nosuperuser' END, CASE WHEN NOT rolbypassrls THEN 'nobypassrls' END,
                   CASE WHEN NOT rolcreaterole THEN 'nocreaterole' END, CASE WHEN NOT rolcreatedb THEN 'nocreatedb' END, CASE WHEN NOT rolreplication THEN 'noreplication' END,
                   (SELECT count(*) FROM pg_auth_members m WHERE m.member = r.oid OR (m.roleid = r.oid AND NOT (SELECT rolsuper FROM pg_roles g WHERE g.oid = m.member))) || ' memberships')
            FROM pg_roles r WHERE rolname = 'themis_invariant'
            """, Ct));
    }

    [Fact]
    public async Task P14_5_the_result_tables_refuse_a_sample_over_20_rows_or_empty_a_count_of_0_and_a_second_finding_of_an_invariant_and_company()
    {
        Guid run = await InvariantRunData.PlantAsync(_db, TimeProvider.System.GetUtcNow(), Ct, ("I-01", Se01), ("I-01", null));
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.ConnectionStringFor("themis_invariant"), Ct);
        string Finding(string invariant, string company, int count, int sample) =>
            $"INSERT INTO kernel.invariant_finding (id, run_id, invariant_id, company_id, row_count, sample) VALUES (gen_random_uuid(), '{run}', '{invariant}', {company}, {count}, (SELECT coalesce(jsonb_agg(jsonb_build_object('n', n::text)), '[]') FROM generate_series(1, {sample}) n))";

        Assert.Null(await StateAsync(connection, Finding("I-03", "NULL", 20, 20)));
        Assert.Equal("23514", await StateAsync(connection, Finding("I-04", "NULL", 21, 21)));
        Assert.Equal("23514", await StateAsync(connection, Finding("I-04", "NULL", 1, 0)));
        Assert.Equal("23514", await StateAsync(connection, Finding("I-04", "NULL", 0, 1)));
        Assert.Equal("23505", await StateAsync(connection, Finding("I-01", $"'{Se01}'", 1, 1)));
        Assert.Equal("23505", await StateAsync(connection, Finding("I-01", "NULL", 1, 1)));
    }

    private async Task PlantAsync()
    {
        await InvariantCheckData.AddOtherCompanyAsync(_db, Ct);
        PropertyCompany other = InvariantCheckData.Other;
        await InvariantCheckData.PlantEveryViolationAsync(_db, Se01, Milestone1OrganisationFixture.WarehouseId, Guid.NewGuid(), Milestone1OrganisationFixture.PeriodId(6), "PLANT-A", Ct);
        await InvariantCheckData.PlantEveryViolationAsync(_db, other.Id, other.Warehouse(0), other.Warehouse(1), other.Period(6), "PLANT-B", Ct);
    }

    /// <summary>The SQLSTATE that refused the statement, or null when it was accepted.</summary>
    private static async Task<string?> StateAsync(NpgsqlConnection connection, string sql)
    {
        await using NpgsqlCommand command = new(sql, connection);
        try
        {
            await command.ExecuteNonQueryAsync(Ct);
            return null;
        }
        catch (PostgresException exception)
        {
            return exception.SqlState;
        }
    }
}
