using Npgsql;
using Themis.Kernel.Persistence.Privileges;
using Themis.Modules.Purchasing.Contracts;
using Themis.Modules.Purchasing.Infrastructure;

namespace Themis.Integration.Tests;

/// <summary>
/// The catalogue test of the brief (Grant hygiene, I-14): every table privilege held by anyone but the owner, PUBLIC and a role
/// nobody declared included (RT-15), in any schema of the database must be declared in <see cref="KernelPrivilegeMatrix"/> (or, for the test-only
/// fixture table, in <see cref="FixtureSchema"/>, and for the Purchasing module in its PurchasingPrivileges), and every declared privilege must exist. A new ledger table can
/// therefore never silently receive UPDATE.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class PrivilegeMatrixTests
{
    private readonly PostgresFixture _db;

    public PrivilegeMatrixTests(PostgresFixture db)
    {
        _db = db;
    }

    [Fact]
    public async Task I_14_actual_privileges_equal_the_declared_matrix()
    {
        HashSet<string> actual = await ActualPrivilegesAsync();
        HashSet<string> declared = KernelPrivilegeMatrix.Declared.Concat(KernelPrivilegeMatrix.InvariantCheck).Concat(PurchasingPrivileges.MutableTables.Select(table => TableGrant.Mutable(PurchasingContracts.SchemaName, table, PurchasingContracts.RoleName))).Concat(FixtureSchema.Declared).SelectMany(Flatten).ToHashSet(StringComparer.Ordinal);

        IEnumerable<string> undeclared = actual.Except(declared, StringComparer.Ordinal).Order(StringComparer.Ordinal);
        IEnumerable<string> missing = declared.Except(actual, StringComparer.Ordinal).Order(StringComparer.Ordinal);

        Assert.True(!undeclared.Any() && !missing.Any(),
            $"Privileges in the database but not declared:{Environment.NewLine}{string.Join(Environment.NewLine, undeclared)}" +
            $"{Environment.NewLine}Declared but missing in the database:{Environment.NewLine}{string.Join(Environment.NewLine, missing)}");
    }

    [Fact]
    public void The_declared_matrix_covers_the_tables_and_views_of_the_nine_migrations_and_the_kernel_role_never_deletes_a_document_or_changes_a_ledger_entry_or_a_setting_value()
    {
        Assert.Equal(
            ["account", "address", "attachment", "attachment_content", "audit_event", "chart_of_accounts", "company", "contact", "currency", "document", "document_line", "document_link", "document_transition", "document_type", "document_type_status", "exchange_rate", "fiscal_period", "fiscal_year", "idempotency_record", "installation", "invariant_finding", "invariant_run", "inventory_adjustment", "inventory_entry", "item", "item_company", "item_cost_state", "item_posting_group", "item_unit", "journal_entry", "journal_line", "lot", "manual_journal", "master_data_domain", "number_series", "outbox_event", "party", "party_role", "payment_terms", "permission", "personal_data_value", "posting_profile_rule", "role", "role_assignment", "role_permission", "setting_definition", "setting_value", "site", "sod_conflict", "stock_balance", "stock_by_lot", "stock_by_warehouse", "stock_status_change", "unit_of_measure", "user_account", "warehouse"],
            KernelPrivilegeMatrix.Declared.Select(grant => grant.Table).Order(StringComparer.Ordinal));
        // Step 10 (D-54) and milestone 2 step 12 (D-76): the two reporting views are the entries for themis_reporting, SELECT only; everything else belongs to the kernel role.
        Assert.All(KernelPrivilegeMatrix.Declared.Where(grant => grant.Schema == "kernel"), grant => Assert.Equal("themis_kernel", grant.Role));
        TableGrant[] reporting = [.. KernelPrivilegeMatrix.Declared.Where(grant => grant.Schema == "reporting")];
        Assert.Equal([("stock_by_lot", "themis_reporting"), ("stock_by_warehouse", "themis_reporting")], reporting.Select(grant => (grant.Table, grant.Role)).Order());
        Assert.All(reporting, grant => Assert.Equal([TablePrivilege.Select], grant.Privileges.Order()));
        // D-76, R-MD-03: a lot is created, changed and blocked, and never deleted.
        Assert.Equal([TablePrivilege.Select, TablePrivilege.Insert, TablePrivilege.Update], Assert.Single(KernelPrivilegeMatrix.Declared, grant => grant.Table == "lot").Privileges.Order());
        // R-ATT-01 (D-89): an attachment is inserted and bound, its bytes are inserted, and neither is deleted.
        TableGrant attachment = Assert.Single(KernelPrivilegeMatrix.Declared, grant => grant.Table == "attachment");
        Assert.Equal([TablePrivilege.Select, TablePrivilege.Insert, TablePrivilege.Update], attachment.Privileges.Order());
        Assert.Equal(["owner_id", "bound_at", "bound_by"], attachment.UpdateColumns);
        Assert.Equal([TablePrivilege.Select, TablePrivilege.Insert], Assert.Single(KernelPrivilegeMatrix.Declared, grant => grant.Table == "attachment_content").Privileges.Order());
        // I-14 and R-DOC-06: the document tables are never deleted from; the registry is read-only for the kernel role (D-40).
        Assert.All(KernelPrivilegeMatrix.Declared.Where(grant => KernelPrivilegeMatrix.DocumentTables.Contains(grant.Table)), grant => Assert.DoesNotContain(TablePrivilege.Delete, grant.Privileges));
        Assert.All(KernelPrivilegeMatrix.Declared.Where(grant => grant.Table is "document_type" or "document_type_status" or "document_transition"), grant => Assert.Equal([TablePrivilege.Select], grant.Privileges.Order()));
        // I-11, R-LED-01, R-LED-06: the ledger tables are insert-only for the kernel role; the caches are updated in place (Specification, Caches).
        Assert.All(KernelPrivilegeMatrix.Declared.Where(grant => grant.Table is "journal_entry" or "journal_line" or "inventory_entry"), grant => Assert.Equal([TablePrivilege.Select, TablePrivilege.Insert], grant.Privileges.Order()));
        Assert.All(KernelPrivilegeMatrix.Declared.Where(grant => grant.Table is "item_cost_state" or "stock_balance"), grant => Assert.DoesNotContain(TablePrivilege.Delete, grant.Privileges));
        // R-SET-01, D-58: the settings catalogue is read-only for the kernel role; values are insert-only, no UPDATE or DELETE for any role.
        Assert.Equal([TablePrivilege.Select], Assert.Single(KernelPrivilegeMatrix.Declared, grant => grant.Table == "setting_definition").Privileges.Order());
        Assert.Equal([TablePrivilege.Select, TablePrivilege.Insert], Assert.Single(KernelPrivilegeMatrix.Declared, grant => grant.Table == "setting_value").Privileges.Order());
        // Milestone 2 step 13 (P13-6, D-78): beside the idempotency records only role_permission is deleted from, by ROLE.SET_PERMISSIONS.
        Assert.Equal(["idempotency_record", "role_permission"], KernelPrivilegeMatrix.Declared.Where(grant => grant.Privileges.Contains(TablePrivilege.Delete)).Select(grant => grant.Table).Order(StringComparer.Ordinal));
        // Release 13-2 (P13-9, P13-11, D-78): conflict pairs are only added; of a master data domain only the owner role changes.
        Assert.Equal([TablePrivilege.Select, TablePrivilege.Insert], Assert.Single(KernelPrivilegeMatrix.Declared, grant => grant.Table == "sod_conflict").Privileges.Order());
        TableGrant domain = Assert.Single(KernelPrivilegeMatrix.Declared, grant => grant.Table == "master_data_domain");
        Assert.Equal([TablePrivilege.Select, TablePrivilege.Insert, TablePrivilege.Update], domain.Privileges.Order());
        Assert.Equal(["owner_role_id", "updated_at", "updated_by", "version"], domain.UpdateColumns!.Order(StringComparer.Ordinal));
        // P8-4, D-73: the personal data values are never deleted by the kernel role, which updates only the value and erased_at, for erasure.
        TableGrant personalData = Assert.Single(KernelPrivilegeMatrix.Declared, grant => grant.Table == "personal_data_value");
        Assert.Equal([TablePrivilege.Select, TablePrivilege.Insert, TablePrivilege.Update], personalData.Privileges.Order());
        Assert.Equal(["erased_at", "value"], personalData.UpdateColumns!.Order(StringComparer.Ordinal));
        // P14-5, D-80: the kernel role reads the results of the invariant check and writes none.
        Assert.All(KernelPrivilegeMatrix.Declared.Where(grant => grant.Table is "invariant_run" or "invariant_finding"), grant => Assert.Equal([TablePrivilege.Select], grant.Privileges.Order()));
    }

    [Fact]
    public void I_14_D_80_RR_88_P14_3_the_invariant_check_role_reads_the_14_tables_and_the_view_of_the_queries_and_inserts_into_its_two_result_tables_only()
    {
        Assert.All(KernelPrivilegeMatrix.InvariantCheck, grant => Assert.Equal("themis_invariant", grant.Role));
        Assert.All(KernelPrivilegeMatrix.InvariantCheck, grant => Assert.Null(grant.UpdateColumns));
        Assert.Equal(
            [
                "kernel.account Select", "kernel.company Select", "kernel.document Select", "kernel.document_line Select", "kernel.document_link Select", "kernel.document_type Select",
                "kernel.fiscal_period Select", "kernel.invariant_finding Select,Insert", "kernel.invariant_run Select,Insert", "kernel.inventory_entry Select",
                "kernel.item Select", "kernel.item_cost_state Select", "kernel.journal_entry Select", "kernel.journal_line Select", "kernel.number_series Select",
                "kernel.stock_balance Select", "reporting.stock_by_warehouse Select",
            ],
            KernelPrivilegeMatrix.InvariantCheck.Select(grant => $"{grant.Schema}.{grant.Table} {string.Join(',', grant.Privileges.Order())}").Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task D_79_P13a_4_no_Themis_role_bypasses_row_level_security_and_only_the_kernel_the_migrator_and_since_D_80_the_invariant_check_role_have_policies()
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.SuperuserConnectionString, TestContext.Current.CancellationToken);
        // The six Themis roles and the test-only fixture role: none is a superuser or has BYPASSRLS, so FORCE binds the owner too.
        await using (NpgsqlCommand roles = new("SELECT rolname || ' super=' || rolsuper || ' bypassrls=' || rolbypassrls FROM pg_roles WHERE rolname IN ('themis_app', 'themis_kernel', 'themis_reporting', 'themis_migrator', 'themis_fixture', 'themis_invariant', 'themis_purchasing') ORDER BY 1", connection))
        {
            List<string> rows = [];
            await using NpgsqlDataReader reader = await roles.ExecuteReaderAsync(TestContext.Current.CancellationToken);
            while (await reader.ReadAsync(TestContext.Current.CancellationToken))
            {
                rows.Add(reader.GetString(0));
            }

            Assert.Equal(["themis_app super=false bypassrls=false", "themis_fixture super=false bypassrls=false", "themis_invariant super=false bypassrls=false", "themis_kernel super=false bypassrls=false", "themis_migrator super=false bypassrls=false", "themis_purchasing super=false bypassrls=false", "themis_reporting super=false bypassrls=false"], rows);
        }

        // Every policy in the database names themis_kernel, themis_migrator, for the invariant check (P14-4) themis_invariant or, on a module's own tables (P31-3, D-90), themis_purchasing and the fixture's themis_fixture, never PUBLIC, themis_app or themis_reporting (P13a-4).
        await using NpgsqlCommand policies = new("SELECT DISTINCT roles::text FROM pg_policies ORDER BY 1", connection);
        List<string> holders = [];
        await using (NpgsqlDataReader reader = await policies.ExecuteReaderAsync(TestContext.Current.CancellationToken))
        {
            while (await reader.ReadAsync(TestContext.Current.CancellationToken))
            {
                holders.Add(reader.GetString(0));
            }
        }

        Assert.Equal(["{themis_fixture}", "{themis_invariant}", "{themis_kernel}", "{themis_migrator}", "{themis_purchasing}"], holders);
    }

    [Fact]
    public async Task R_DB_01_login_role_holds_no_table_privilege_anywhere()
    {
        HashSet<string> actual = await ActualPrivilegesAsync();

        Assert.DoesNotContain(actual, privilege => privilege.StartsWith("themis_app ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task R_DB_01_I_14_no_Themis_role_and_not_PUBLIC_may_execute_a_large_object_function()
    {
        // Large objects live in pg_largeobject, which no table grant covers. 'public' is the pseudo-role of has_function_privilege.
        const string sql =
            """
            SELECT p.oid::regprocedure::text AS signature, coalesce(string_agg(r.name, ',' ORDER BY r.name) FILTER (WHERE has_function_privilege(r.name, p.oid, 'EXECUTE')), '') AS holders
            FROM pg_proc p
                     CROSS JOIN unnest(ARRAY['public', 'themis_app', 'themis_invariant', 'themis_kernel', 'themis_migrator', 'themis_purchasing', 'themis_reporting']) AS r (name)
            WHERE p.pronamespace = 'pg_catalog'::regnamespace AND p.proname ~ '^(lo_.*|loread|lowrite)$'
            GROUP BY p.oid
            """;
        List<(string Signature, string Holders)> functions = [];
        await using (NpgsqlConnection superuser = await PostgresFixture.OpenAsync(_db.SuperuserConnectionString, TestContext.Current.CancellationToken))
        await using (NpgsqlCommand command = new(sql, superuser))
        await using (NpgsqlDataReader reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken))
        {
            while (await reader.ReadAsync(TestContext.Current.CancellationToken))
            {
                functions.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        // The catalogue was really read: both spellings are there.
        Assert.Contains(functions, function => function.Signature.StartsWith("lo_from_bytea(", StringComparison.Ordinal));
        Assert.Contains(functions, function => function.Signature.StartsWith("lowrite(", StringComparison.Ordinal));
        Assert.DoesNotContain(functions, function => function.Holders.Length > 0);
    }

    [Theory]
    [InlineData("themis_app", null)]
    [InlineData("themis_app", "themis_kernel")]
    [InlineData("themis_app", "themis_purchasing")]
    [InlineData("themis_migrator", null)]
    [InlineData("themis_reporting", null)]
    [InlineData("themis_invariant", null)]
    public async Task R_DB_01_I_14_a_Themis_role_that_tries_to_store_a_large_object_is_refused(string login, string? role)
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.ConnectionStringFor(login), TestContext.Current.CancellationToken);
        if (role is not null)
        {
            await using NpgsqlCommand assume = new($"SET ROLE {role}", connection);
            await assume.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        await using NpgsqlCommand store = new("SELECT lo_from_bytea(0, 'planted'::bytea)", connection);
        PostgresException refused = await Assert.ThrowsAsync<PostgresException>(() => store.ExecuteScalarAsync(TestContext.Current.CancellationToken));

        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, refused.SqlState);
    }

    /// <summary>One line per role, table and privilege; column-level UPDATE as "UPDATE(column)".</summary>
    private static IEnumerable<string> Flatten(TableGrant grant)
    {
        foreach (TablePrivilege privilege in grant.Privileges.Order())
        {
            if (privilege == TablePrivilege.Update && grant.UpdateColumns is { Count: > 0 } columns)
            {
                foreach (string column in columns)
                {
                    yield return $"{grant.Role} {grant.Schema}.{grant.Table} UPDATE({column})";
                }
            }
            else
            {
                yield return $"{grant.Role} {grant.Schema}.{grant.Table} {privilege.ToString().ToUpperInvariant()}";
            }
        }
    }

    [Fact]
    public async Task I_14_RT_15_a_grant_to_PUBLIC_and_to_a_role_nobody_declared_is_seen_on_tables_columns_and_views()
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.SuperuserConnectionString, Ct);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(Ct);
        HashSet<string> before = await RowsAsync(connection, ActualPrivilegesSql);
        await ExecuteAsync(connection,
            """
            CREATE ROLE themis_rt15 NOLOGIN;
            GRANT DELETE ON kernel.document TO PUBLIC;
            GRANT SELECT ON kernel.personal_data_value TO themis_rt15;
            GRANT UPDATE (changes) ON kernel.audit_event TO PUBLIC;
            GRANT SELECT ON reporting.stock_by_lot TO PUBLIC;
            """);

        HashSet<string> after = await RowsAsync(connection, ActualPrivilegesSql);

        Assert.Equal(
            ["PUBLIC kernel.audit_event UPDATE(changes)", "PUBLIC kernel.document DELETE", "PUBLIC reporting.stock_by_lot SELECT", "themis_rt15 kernel.personal_data_value SELECT"],
            after.Except(before, StringComparer.Ordinal).Order(StringComparer.Ordinal));
        await transaction.RollbackAsync(Ct);
    }

    [Fact]
    public async Task I_14_RT_15_the_bootstrap_leaves_the_database_and_its_schemas_to_the_roles_it_names_and_nothing_to_PUBLIC()
    {
        // Every grantee but the owner, from db/bootstrap/01-roles.sql: only the four login roles connect, PUBLIC cannot connect or create
        // temporary tables, and nobody but the owner creates in a schema. PUBLIC keeps USAGE on schema public, which holds no Themis object.
        // themis_fixture and schema fixture come from the test-only fixture-bootstrap.sql.
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.SuperuserConnectionString, Ct);

        Assert.Equal(
            ["themis_app CONNECT", "themis_invariant CONNECT", "themis_migrator CONNECT", "themis_reporting CONNECT"],
            (await RowsAsync(connection,
                """
                SELECT CASE WHEN a.grantee = 0 THEN 'PUBLIC' ELSE pg_get_userbyid(a.grantee) END || ' ' || a.privilege_type
                FROM pg_database d CROSS JOIN LATERAL aclexplode(coalesce(d.datacl, acldefault('d', d.datdba))) a
                WHERE d.datname = current_database() AND a.grantee <> d.datdba
                """)).Order(StringComparer.Ordinal));
        Assert.Equal(
            ["PUBLIC public USAGE", "themis_fixture fixture USAGE", "themis_fixture kernel USAGE", "themis_invariant kernel USAGE", "themis_invariant reporting USAGE", "themis_kernel kernel USAGE", "themis_purchasing kernel USAGE", "themis_purchasing purchasing USAGE", "themis_reporting reporting USAGE"],
            (await RowsAsync(connection,
                """
                SELECT CASE WHEN a.grantee = 0 THEN 'PUBLIC' ELSE pg_get_userbyid(a.grantee) END || ' ' || n.nspname || ' ' || a.privilege_type
                FROM pg_namespace n CROSS JOIN LATERAL aclexplode(coalesce(n.nspacl, acldefault('n', n.nspowner))) a
                WHERE n.nspname !~ '^pg_' AND n.nspname <> 'information_schema' AND a.grantee <> n.nspowner
                """)).Order(StringComparer.Ordinal));
        // The owner is the exception above, so who owns is asserted: themis_migrator owns the schemas and everything in them.
        Assert.Equal(["themis_migrator"], await RowsAsync(connection,
            """
            SELECT pg_get_userbyid(nspowner) FROM pg_namespace WHERE nspname IN ('kernel', 'purchasing', 'reporting', 'fixture')
            UNION SELECT pg_get_userbyid(c.relowner) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname IN ('kernel', 'purchasing', 'reporting', 'fixture')
            UNION SELECT pg_get_userbyid(p.proowner) FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname IN ('kernel', 'purchasing', 'reporting', 'fixture')
            """));
    }

    /// <summary>The EXECUTE grants of the two row-level security functions of step 13a (D-79), the only ones besides the owner's; themis_fixture's comes from the fixture's test SQL (P31-3).</summary>
    private static readonly string[] RowLevelSecurityExecute = ["themis_fixture kernel.company_visible", "themis_fixture kernel.company_writable", "themis_kernel kernel.company_visible", "themis_kernel kernel.company_writable", "themis_purchasing kernel.company_visible", "themis_purchasing kernel.company_writable"];

    [Fact]
    public async Task I_14_RT_15_nobody_but_the_owner_executes_a_function_of_the_migrations_and_RT_23_neither_would_PUBLIC_a_function_without_its_own_REVOKE()
    {
        const string executable =
            """
            SELECT CASE WHEN a.grantee = 0 THEN 'PUBLIC' ELSE pg_get_userbyid(a.grantee) END || ' ' || n.nspname || '.' || p.proname
            FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace CROSS JOIN LATERAL aclexplode(coalesce(p.proacl, acldefault('f', p.proowner))) a
            WHERE n.nspname IN ('kernel', 'purchasing', 'reporting') AND a.grantee <> p.proowner
            """;
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.ConnectionStringFor("themis_migrator"), Ct);
        Assert.NotEmpty(await RowsAsync(connection, "SELECT p.proname::text FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = 'kernel'"));
        // D-79, P13a-2 (planner ruling on the stop point, 2026-12-26): the two row-level security functions are the one exception,
        // executable by themis_kernel (and their owner), since milestone 3 step 5 by themis_purchasing, whose tables have the policies too (S5-5), and in the test database by the fixture module (P31-3); every other function of the migrations stays executable by nobody else.
        Assert.Equal(RowLevelSecurityExecute, (await RowsAsync(connection, executable)).Order(StringComparer.Ordinal));

        // RT-23, D-77: the bootstrap's one default privilege names no schema (defaclnamespace 0) and leaves PUBLIC out, so a function that a
        // migration forgets to REVOKE is closed all the same, in both schemas.
        Assert.Equal(["themis_migrator 0 f {themis_migrator=X/themis_migrator}"], await RowsAsync(connection,
            "SELECT pg_get_userbyid(defaclrole) || ' ' || defaclnamespace::text || ' ' || defaclobjtype::text || ' ' || defaclacl::text FROM pg_default_acl"));
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(Ct);
        await ExecuteAsync(connection, "CREATE FUNCTION kernel.rt23_probe() RETURNS integer LANGUAGE sql AS 'SELECT 1'");
        await ExecuteAsync(connection, "CREATE FUNCTION reporting.rt23_probe() RETURNS integer LANGUAGE sql AS 'SELECT 1'");
        Assert.Equal(["kernel.rt23_probe", "reporting.rt23_probe"], (await RowsAsync(connection,
            "SELECT n.nspname || '.' || p.proname FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE p.proname = 'rt23_probe'")).Order(StringComparer.Ordinal));
        Assert.Equal(RowLevelSecurityExecute, (await RowsAsync(connection, executable)).Order(StringComparer.Ordinal));
        await transaction.RollbackAsync(Ct);
    }

    /// <summary>
    /// Every privilege on a table, view or sequence outside the system schemas that is not its owner's, from the catalogue itself:
    /// information_schema leaves out what it does not know, such as MAINTAIN. A column privilege shows with its column.
    /// </summary>
    private const string ActualPrivilegesSql =
        """
        SELECT CASE WHEN a.grantee = 0 THEN 'PUBLIC' ELSE pg_get_userbyid(a.grantee) END || ' ' || n.nspname || '.' || c.relname || ' ' || a.privilege_type
        FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace CROSS JOIN LATERAL aclexplode(c.relacl) a
        WHERE n.nspname !~ '^pg_' AND n.nspname <> 'information_schema' AND a.grantee <> c.relowner
        UNION
        SELECT CASE WHEN a.grantee = 0 THEN 'PUBLIC' ELSE pg_get_userbyid(a.grantee) END || ' ' || n.nspname || '.' || c.relname || ' ' || a.privilege_type || '(' || t.attname || ')'
        FROM pg_attribute t JOIN pg_class c ON c.oid = t.attrelid JOIN pg_namespace n ON n.oid = c.relnamespace CROSS JOIN LATERAL aclexplode(t.attacl) a
        WHERE n.nspname !~ '^pg_' AND n.nspname <> 'information_schema' AND a.grantee <> c.relowner
        """;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<HashSet<string>> ActualPrivilegesAsync()
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.SuperuserConnectionString, Ct);
        return await RowsAsync(connection, ActualPrivilegesSql);
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using NpgsqlCommand command = new(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task<HashSet<string>> RowsAsync(NpgsqlConnection connection, string sql)
    {
        await using NpgsqlCommand command = new(sql, connection);
        HashSet<string> result = new(StringComparer.Ordinal);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            result.Add(reader.GetString(0));
        }

        return result;
    }
}
