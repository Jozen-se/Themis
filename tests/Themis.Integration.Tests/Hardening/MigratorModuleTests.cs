using Npgsql;
using Themis.Kernel.Contracts.Identity;
using Themis.Modules.Purchasing.Contracts;

namespace Themis.Integration.Tests.Hardening;

/// <summary>
/// The migrator's steps for a process module (milestone 3 step 5, release 5-2; S5-5, S5-17, D-90): the module's migrations after the kernel's in a
/// history of their own, exit code 11 with what is missing or what PostgreSQL refused, and exit code 12 for a permission list that breaks a rule.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class MigratorModuleTests : IAsyncLifetime
{
    private const string Rerun = "Run db/bootstrap/01-roles.sql on this database again, then Themis.Migrator.";

    private readonly PostgresFixture _db;
    private string _database = string.Empty;

    public MigratorModuleTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Migrator => new NpgsqlConnectionStringBuilder(_database) { Username = "themis_migrator", Password = PostgresFixture.TestRolePassword }.ConnectionString;

    public async ValueTask InitializeAsync() => _database = await _db.CreateEmptyDatabaseAsync(Ct);

    public async ValueTask DisposeAsync() => await _db.DropDatabaseAsync(_database, CancellationToken.None);

    [Fact]
    public async Task S5_5_D_90_an_installation_without_the_module_s_schema_gets_exit_code_11_which_names_it_and_runs_through_after_the_bootstrap_script()
    {
        await ExecuteAsync("DROP SCHEMA purchasing");
        (int exitCode, string error) = await RunAsync();
        Assert.Equal((11, $"Module Purchasing: schema purchasing missing. {Rerun}"), (exitCode, error.Trim()));

        // What the message asks for: the script once more, on the same database; the kernel's migrations of the first run stay.
        await ExecuteAsync(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "db", "bootstrap", "01-roles.sql"), Ct));
        // The script sets no password of a test role, and the roles belong to the server, so the connection string still holds.
        (exitCode, error) = await RunAsync();
        Assert.True(exitCode == 0, error);
        Assert.Equal("20270101143153_PurchaseOrder", await ScalarAsync("SELECT string_agg(\"MigrationId\", ',') FROM purchasing.__ef_migrations_history"));
        Assert.Equal(0L, await ScalarAsync("SELECT count(*) FROM kernel.__ef_migrations_history WHERE \"MigrationId\" LIKE '%\\_PurchaseOrder'"));
        Assert.Equal(0, (await RunAsync()).ExitCode);
    }

    /// <summary>A role belongs to the whole server, so the test does not drop it: the step itself runs for a module whose role was never made.</summary>
    [Fact]
    public async Task S5_5_D_90_the_step_of_a_module_names_a_missing_role_and_both_when_both_are_missing()
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(Migrator, Ct);
        foreach ((string schema, string role, string missing) in new[] { ("purchasing", "themis_absent", "role themis_absent"), ("absent", "themis_absent", "schema absent and role themis_absent") })
        {
            Themis.Migrator.Program.ModuleMigrations module = new("Absent", schema, role, (_, _) => throw new InvalidOperationException("No migration is read."), (_, _) => throw new InvalidOperationException("No migration is applied."));
            (bool applied, string error) = await CapturedAsync(() => Themis.Migrator.Program.ApplyModuleAsync(connection, Migrator, module));
            Assert.Equal((false, $"Module Absent: {missing} missing. {Rerun}"), (applied, error.Trim()));
        }
    }

    [Fact]
    public async Task S5_5_RR_48_a_module_migration_PostgreSQL_refuses_gives_exit_code_11_with_the_SQLSTATE_applies_nothing_and_can_be_run_again()
    {
        await ExecuteAsync("CREATE TABLE purchasing.purchase_order_line (id uuid); ALTER TABLE purchasing.purchase_order_line OWNER TO themis_migrator");
        (int exitCode, string error) = await RunAsync();
        Assert.Equal(11, exitCode);
        Assert.Contains("Module Purchasing: PostgreSQL error 42P07", error, StringComparison.Ordinal);
        Assert.Equal(true, await ScalarAsync("SELECT to_regclass('purchasing.purchase_order') IS NULL"));
        Assert.Equal(0L, await ScalarAsync("SELECT count(*) FROM purchasing.__ef_migrations_history"));

        await ExecuteAsync("DROP TABLE purchasing.purchase_order_line");
        (exitCode, error) = await RunAsync();
        Assert.True(exitCode == 0, error);
        Assert.Equal(1L, await ScalarAsync("SELECT count(*) FROM purchasing.__ef_migrations_history"));
    }

    [Fact]
    public async Task S5_17_D_90_a_permission_list_that_breaks_a_rule_gives_exit_code_12_before_the_database_is_touched()
    {
        ModulePermissions twice = new([new PermissionDefinition("ITEM.READ", PermissionRiskLevel.Normal)], []);
        (int exitCode, string error) = await CapturedAsync(() => Themis.Migrator.Program.RunAsync(["--connection", Migrator], PostgresFixture.MigratorEnvironment, modulePermissions: [twice]));
        Assert.Equal((12, "The permission catalogue is refused: ITEM.READ is declared 2 times."), (exitCode, error.Trim()));
        Assert.Equal(0L, await ScalarAsync("SELECT count(*) FROM pg_tables WHERE schemaname IN ('kernel', 'purchasing')"));
    }

    [Fact]
    public async Task S5_17_D_90_the_migrator_writes_the_permissions_of_the_modules_beside_the_kernel_s()
    {
        Assert.Equal(0, (await RunAsync()).ExitCode);
        Assert.Equal("PURCHASE_ORDER.CANCEL, PURCHASE_ORDER.CREATE, PURCHASE_ORDER.READ, PURCHASE_ORDER.RELEASE, PURCHASE_ORDER.REOPEN, PURCHASE_ORDER.UPDATE", await ScalarAsync("SELECT string_agg(code, ', ' ORDER BY code) FROM kernel.permission WHERE code LIKE 'PURCHASE_ORDER.%'"));
        Assert.Equal(0L, await ScalarAsync($"SELECT count(*) FROM kernel.role_permission WHERE permission_code = '{PurchasingPermissions.PurchaseOrderCreate}'"));
    }

    /// <summary>An installation of release 5-2 has the order in Draft and Cancelled only; the next run adds what release 5-3 declares, with an audit event each, and touches no row that was there.</summary>
    [Fact]
    public async Task D_90_S5_9_an_installed_registry_of_release_5_2_gains_Released_its_transitions_and_permissions_and_a_second_run_writes_nothing()
    {
        Assert.Equal(0, (await RunAsync()).ExitCode);
        string current = (string)(await ScalarAsync(Registry))!;
        await ExecuteAsync(
            """
            DELETE FROM kernel.document_transition WHERE document_type = 'PURCHASE_ORDER' AND (command IN ('RELEASE', 'REOPEN') OR from_status = 'Released');
            DELETE FROM kernel.document_type_status WHERE document_type = 'PURCHASE_ORDER' AND status = 'Released';
            DELETE FROM kernel.permission WHERE code IN ('PURCHASE_ORDER.RELEASE', 'PURCHASE_ORDER.REOPEN');
            """);
        Assert.Equal("Cancelled false, Draft true; CANCEL Draft, CREATE -, UPDATE Draft; CANCEL, CREATE, READ, UPDATE", await ScalarAsync(Registry));
        string rows = (string)(await ScalarAsync(Rows))!;
        long audits = (long)(await ScalarAsync("SELECT count(*) FROM kernel.audit_event"))!;

        Assert.Equal(0, (await RunAsync()).ExitCode);
        Assert.Equal(current, await ScalarAsync(Registry));
        Assert.Equal("Cancelled false, Draft true, Released true; CANCEL Draft, CANCEL Released, CREATE -, RELEASE Draft, REOPEN Released, UPDATE Draft; CANCEL, CREATE, READ, RELEASE, REOPEN, UPDATE", current);
        Assert.All(rows.Split('|'), row => Assert.Contains(row, (string)ScalarAsync(Rows).GetAwaiter().GetResult()!, StringComparison.Ordinal));
        // One status, three transitions, two permissions.
        Assert.Equal(audits + 6, await ScalarAsync("SELECT count(*) FROM kernel.audit_event"));

        Assert.Equal(0, (await RunAsync()).ExitCode);
        Assert.Equal(audits + 6, await ScalarAsync("SELECT count(*) FROM kernel.audit_event"));
    }

    private const string Registry =
        "SELECT (SELECT string_agg(status || ' ' || open, ', ' ORDER BY status) FROM kernel.document_type_status WHERE document_type = 'PURCHASE_ORDER') || '; ' || " +
        "(SELECT string_agg(command || ' ' || coalesce(from_status, '-'), ', ' ORDER BY command, from_status) FROM kernel.document_transition WHERE document_type = 'PURCHASE_ORDER') || '; ' || " +
        "(SELECT string_agg(split_part(code, '.', 2), ', ' ORDER BY code) FROM kernel.permission WHERE code LIKE 'PURCHASE_ORDER.%')";

    private const string Rows = "SELECT string_agg(row, '|' ORDER BY row) FROM (SELECT to_jsonb(s)::text || s.xmin AS row FROM kernel.document_type_status s UNION ALL SELECT to_jsonb(t)::text || t.xmin FROM kernel.document_transition t) r";

    private Task<(int ExitCode, string Error)> RunAsync() => CapturedAsync(() => Themis.Migrator.Program.RunAsync(["--connection", Migrator], PostgresFixture.MigratorEnvironment));

    /// <summary>What the migrator writes to the error stream; the classes of this collection run one at a time.</summary>
    private static async Task<(T Result, string Error)> CapturedAsync<T>(Func<Task<T>> run)
    {
        TextWriter original = Console.Error;
        await using StringWriter captured = new();
        try
        {
            Console.SetError(captured);
            return (await run(), captured.ToString());
        }
        finally
        {
            Console.SetError(original);
        }
    }

    private async Task ExecuteAsync(string sql)
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_database, Ct);
        await using NpgsqlCommand command = new(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private async Task<object?> ScalarAsync(string sql)
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_database, Ct);
        await using NpgsqlCommand command = new(sql, connection);
        return await command.ExecuteScalarAsync(Ct);
    }
}
