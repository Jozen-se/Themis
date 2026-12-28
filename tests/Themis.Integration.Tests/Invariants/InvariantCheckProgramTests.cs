using System.Text.Json;
using Npgsql;
using Themis.Kernel.Organisation;

namespace Themis.Integration.Tests.Invariants;

/// <summary>
/// Themis.InvariantCheck end to end (milestone 2 step 14, release 14-1; D-80, RR-88, P14-6, P14-10): exit code 0 and a stored run
/// without findings, 1 and one finding per invariant and company, 2 and nothing stored whatever stopped it, all queries on one
/// snapshot, whatever the installation's status, and no audit or outbox event.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class InvariantCheckProgramTests : IAsyncLifetime
{
    private const long SnapshotLock = 1401;

    private static readonly string Last = Path.GetFileNameWithoutExtension(QueryFolder.Last);
    private static readonly Guid Se01 = Milestone1OrganisationFixture.CompanyId;

    private readonly PostgresFixture _db;

    public InvariantCheckProgramTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Connection => _db.ConnectionStringFor("themis_invariant");

    public async ValueTask InitializeAsync() => await _db.TruncateAsync(Ct);

    public async ValueTask DisposeAsync() => await _db.TruncateAsync(CancellationToken.None);

    // ---- exit codes 0 and 1 -------------------------------------------------------------------------------------------

    [Fact]
    public async Task D_80_P14_6_the_built_program_exits_0_on_a_clean_database_and_records_a_run_without_findings_and_no_audit_or_outbox_event()
    {
        long audit = await CountAsync("kernel.audit_event");
        InvariantCheckResult result = await InvariantCheckData.RunProcessAsync(Connection, Ct);

        Assert.True(result.ExitCode == Themis.InvariantCheck.Program.Clean, result.Error);
        Assert.Empty(result.Error);
        Assert.Contains($"{InvariantQueries.Covered.Count} queries, 0 findings.", result.Output, StringComparison.Ordinal);
        Assert.Equal((1L, 0L), await StoredAsync());
        Assert.Equal(true, await ScalarAsync("SELECT started_at <= finished_at AND finished_at <= now() AND runner_version <> '' AND query_hash ~ '^[0-9a-f]{64}$' FROM kernel.invariant_run"));
        // R-AUD-01, D-80: the stored run is the record.
        Assert.Equal((audit, 0L), (await CountAsync("kernel.audit_event"), await CountAsync("kernel.outbox_event")));
    }

    [Fact]
    public async Task D_80_P14_6_the_built_program_exits_1_on_a_violation_planted_in_one_of_two_companies_and_records_a_finding_for_that_company_only()
    {
        await InvariantCheckData.AddOtherCompanyAsync(_db, Ct);
        await InvariantCheckData.PlantGapsAsync(_db, InvariantCheckData.Other.Id, Ct);

        InvariantCheckResult result = await InvariantCheckData.RunProcessAsync(Connection, Ct);

        Assert.True(result.ExitCode == Themis.InvariantCheck.Program.Findings, result.Error);
        Assert.Contains($"I-09: 25 violating rows, company {InvariantCheckData.Other.Id}", result.Output, StringComparison.Ordinal);
        Assert.Equal((1L, 1L), await StoredAsync());
        Assert.Equal($"I-09 {InvariantCheckData.Other.Id} 25 20", await ScalarAsync("SELECT concat_ws(' ', invariant_id, company_id, row_count, jsonb_array_length(sample)) FROM kernel.invariant_finding f JOIN kernel.invariant_run r ON r.id = f.run_id"));

        // P14-5: the sample is the first rows with every value as text, null as null.
        JsonElement first = JsonDocument.Parse((string)(await ScalarAsync("SELECT sample::text FROM kernel.invariant_finding"))!).RootElement[0];
        Assert.Equal((InvariantCheckData.Other.Id.ToString(), "1", "number missing (gap)"), (first.GetProperty("company_id").GetString(), first.GetProperty("number").GetString(), first.GetProperty("violation").GetString()));
        Assert.Equal(JsonValueKind.Null, first.GetProperty("journal_entry_id").ValueKind);
    }

    [Fact]
    public async Task P14_2_P14_5_violations_in_two_companies_are_a_finding_each_and_a_row_without_a_company_or_of_a_company_that_does_not_exist_is_stored_too()
    {
        await InvariantCheckData.AddOtherCompanyAsync(_db, Ct);
        await InvariantCheckData.PlantGapsAsync(_db, Se01, Ct);
        await InvariantCheckData.PlantGapsAsync(_db, InvariantCheckData.Other.Id, Ct);
        Guid missing = Guid.NewGuid();
        using QueryFolder folder = new QueryFolder().With(QueryFolder.Last, $"SELECT * FROM (VALUES (NULL::uuid, 'a'), ('{missing}'::uuid, 'b'), (NULL::uuid, 'c')) v (company_id, violation)");

        InvariantCheckResult result = await InvariantCheckData.RunAsync(Connection, Ct, folder.FullPath);

        Assert.True(result.ExitCode == Themis.InvariantCheck.Program.Findings, result.Error);
        string[] expected = [$"I-09 {Se01} 25", $"I-09 {InvariantCheckData.Other.Id} 25", $"{Last} none 2", $"{Last} {missing} 1"];
        Assert.Equal(expected.Order(StringComparer.Ordinal), ((string[])(await ScalarAsync("SELECT array_agg(concat_ws(' ', invariant_id, coalesce(company_id::text, 'none'), row_count)) FROM kernel.invariant_finding"))!).Order(StringComparer.Ordinal));
        Assert.Contains($"{Last}: 2 violating rows, no company", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task P14_6_a_suspended_installation_is_checked_all_the_same()
    {
        await _db.CleanupAsync("UPDATE kernel.installation SET status = 'Suspended'", Ct);
        try
        {
            Assert.Equal(Themis.InvariantCheck.Program.Clean, (await InvariantCheckData.RunAsync(Connection, Ct)).ExitCode);
            Assert.Equal((1L, 0L), await StoredAsync());
        }
        finally
        {
            await _db.CleanupAsync("UPDATE kernel.installation SET status = 'Active'", CancellationToken.None);
        }
    }

    [Fact]
    public async Task P14_5_the_stored_query_hash_changes_with_the_content_of_a_query_file()
    {
        using QueryFolder folder = new QueryFolder();
        Assert.Equal(0, (await InvariantCheckData.RunAsync(Connection, Ct)).ExitCode);
        Assert.Equal(0, (await InvariantCheckData.RunAsync(Connection, Ct, folder.FullPath)).ExitCode);
        Assert.Equal(1L, await ScalarAsync("SELECT count(DISTINCT query_hash) FROM kernel.invariant_run"));

        folder.With("I-17.sql", await File.ReadAllTextAsync(InvariantQueries.PathOf("I-17"), Ct) + "\n");
        Assert.Equal(0, (await InvariantCheckData.RunAsync(Connection, Ct, folder.FullPath)).ExitCode);
        Assert.Equal(2L, await ScalarAsync("SELECT count(DISTINCT query_hash) FROM kernel.invariant_run"));
    }

    // ---- one snapshot -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task P14_6_every_query_reads_one_snapshot_a_violation_committed_after_the_run_started_in_a_table_a_later_query_reads_is_not_reported()
    {
        // The first query waits for a lock this test holds, so the run is inside its transaction while the violation is committed.
        using QueryFolder folder = new QueryFolder().With(QueryFolder.First, $"SELECT NULL::uuid AS company_id WHERE pg_advisory_xact_lock({SnapshotLock})::text IS NULL");
        await using NpgsqlConnection holder = await PostgresFixture.OpenAsync(_db.SuperuserConnectionString, Ct);
        await ExecuteAsync(holder, $"SELECT pg_advisory_lock({SnapshotLock})");
        Task<InvariantCheckResult> run = InvariantCheckData.RunAsync(Connection, Ct, folder.FullPath);
        await WaitAsync(run, $"locktype = 'advisory' AND objid = {SnapshotLock}");

        await InvariantCheckData.PlantGapsAsync(_db, Se01, Ct);
        Assert.False(run.IsCompleted);
        await ExecuteAsync(holder, $"SELECT pg_advisory_unlock({SnapshotLock})");
        InvariantCheckResult result = await run;

        Assert.True(result.ExitCode == Themis.InvariantCheck.Program.Clean, result.Error);
        // The next run, which starts after the violation, reports it.
        Assert.Equal(Themis.InvariantCheck.Program.Findings, (await InvariantCheckData.RunAsync(Connection, Ct)).ExitCode);
        Assert.Equal((2L, 1L), await StoredAsync());
    }

    [Fact]
    public async Task P14_6_P14_7_a_second_run_while_one_is_reading_or_storing_exits_2_and_stores_nothing_so_it_cannot_hide_a_finding()
    {
        await InvariantCheckData.PlantGapsAsync(_db, Se01, Ct);
        using QueryFolder folder = new QueryFolder().With(QueryFolder.First, $"SELECT NULL::uuid AS company_id WHERE pg_advisory_xact_lock({SnapshotLock})::text IS NULL");
        await using NpgsqlConnection holder = await PostgresFixture.OpenAsync(_db.SuperuserConnectionString, Ct);
        await ExecuteAsync(holder, $"SELECT pg_advisory_lock({SnapshotLock})");
        Task<InvariantCheckResult> first = InvariantCheckData.RunAsync(Connection, Ct, folder.FullPath);
        await WaitAsync(first, $"locktype = 'advisory' AND objid = {SnapshotLock}");
        AssertRefused(await InvariantCheckData.RunAsync(Connection, Ct));

        // Now the first run reads on and is held where it stores its result, in its second transaction.
        await using NpgsqlConnection owner = await PostgresFixture.OpenAsync(_db.SuperuserConnectionString, Ct);
        await using (NpgsqlTransaction transaction = await owner.BeginTransactionAsync(Ct))
        {
            await ExecuteAsync(owner, "LOCK TABLE kernel.invariant_run IN EXCLUSIVE MODE");
            await ExecuteAsync(holder, $"SELECT pg_advisory_unlock({SnapshotLock})");
            await WaitAsync(first, "relation = 'kernel.invariant_run'::regclass");
            AssertRefused(await InvariantCheckData.RunAsync(Connection, Ct));
            await transaction.RollbackAsync(Ct);
        }

        Assert.Equal(Themis.InvariantCheck.Program.Findings, (await first).ExitCode);
        Assert.Equal((1L, 1L), await StoredAsync());
        // The lock ends with the run.
        Assert.Equal(Themis.InvariantCheck.Program.Findings, (await InvariantCheckData.RunAsync(Connection, Ct)).ExitCode);
        Assert.Equal((2L, 2L), await StoredAsync());

        static void AssertRefused(InvariantCheckResult second)
        {
            Assert.Equal(Themis.InvariantCheck.Program.CouldNotRun, second.ExitCode);
            Assert.Contains("no result is recorded. Another run is in progress in this database.", second.Error, StringComparison.Ordinal);
        }
    }

    // ---- the result is stored, the answer is not heard or cannot be written ---------------------------------------------

    [Fact]
    public async Task P14_6_output_that_cannot_be_written_after_the_result_is_stored_does_not_change_the_exit_code()
    {
        InvariantCheckResult clean = await InvariantCheckData.RunAsync(Connection, Ct, outputFails: true);
        await InvariantCheckData.PlantGapsAsync(_db, Se01, Ct);
        InvariantCheckResult findings = await InvariantCheckData.RunAsync(Connection, Ct, outputFails: true);

        Assert.Equal((Themis.InvariantCheck.Program.Clean, Themis.InvariantCheck.Program.Findings), (clean.ExitCode, findings.ExitCode));
        Assert.All(new[] { clean, findings }, result => Assert.Contains("The run is stored, but the output could not be written. No space left on device", result.Error, StringComparison.Ordinal));
        Assert.Equal((2L, 1L), await StoredAsync());
    }

    [Fact]
    public async Task P14_6_a_COMMIT_of_the_result_that_the_database_does_not_answer_exits_2_and_says_that_the_result_may_be_stored_or_not()
    {
        await InvariantCheckData.PlantGapsAsync(_db, Se01, Ct);
        InvariantCheckResult result;
        await using (LostCommitProxy proxy = new(Connection))
        {
            result = await InvariantCheckData.RunAsync(proxy.ConnectionString, Ct);
            Assert.True(proxy.Withheld, result.Error);
        }

        Assert.Equal(Themis.InvariantCheck.Program.CouldNotRun, result.ExitCode);
        Assert.Contains("it is not known whether the result is recorded", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("no result is recorded", result.Error, StringComparison.Ordinal);
        Assert.Contains($"I-09: 25 violating rows, company {Se01}", result.Error, StringComparison.Ordinal);
        // Here it was: the server committed.
        Assert.Equal((1L, 1L), await StoredAsync());
    }

    [Fact]
    public async Task P14_6_the_program_releases_its_lock_itself_and_does_not_leave_that_to_the_end_of_the_session()
    {
        // The relay keeps the program's session on the server open after the program has gone, so only an explicit unlock removes the lock.
        await using HeldSessionProxy proxy = new(Connection);

        InvariantCheckResult result = await InvariantCheckData.RunAsync(proxy.ConnectionString, Ct);

        Assert.True(result.ExitCode == Themis.InvariantCheck.Program.Clean, result.Error);
        await proxy.ClientGone;
        Assert.Equal(1L, await ScalarAsync($"SELECT count(*) FROM pg_stat_activity WHERE application_name = '{proxy.SessionName}'"));
        Assert.Equal(0L, await ScalarAsync($"SELECT count(*) FROM pg_locks l JOIN pg_stat_activity a ON a.pid = l.pid WHERE l.locktype = 'advisory' AND a.application_name = '{proxy.SessionName}'"));
    }

    // ---- exit code 2: nothing recorded ----------------------------------------------------------------------------------

    [Theory]
    [InlineData("syntax", QueryFolder.Last, "SELECT company_id FROM", QueryFolder.Last + " failed. PostgreSQL error 42601")]
    [InlineData("table outside the grant", QueryFolder.Last, "SELECT id AS company_id FROM kernel.user_account", QueryFolder.Last + " failed. PostgreSQL error 42501")]
    [InlineData("a write", QueryFolder.Last, "INSERT INTO kernel.invariant_run (id, started_at, finished_at, runner_version, query_hash) SELECT gen_random_uuid(), now(), now(), 'x', repeat('0', 64) RETURNING id AS company_id", "PostgreSQL error 25006")]
    [InlineData("first column", QueryFolder.Last, "SELECT 'x' AS violation, NULL::uuid AS company_id", QueryFolder.Last + " does not return company_id (uuid) as its first column")]
    [InlineData("first column type", QueryFolder.Last, "SELECT 'x' AS company_id", QueryFolder.Last + " does not return company_id (uuid) as its first column")]
    [InlineData("statement timeout", QueryFolder.Last, "SELECT NULL::uuid AS company_id FROM pg_sleep(20)", QueryFolder.Last + " failed. PostgreSQL error 57014")]
    [InlineData("file name", "extra.sql", "SELECT NULL::uuid AS company_id", "extra.sql is not named after an invariant")]
    public async Task P14_6_P14_10_a_query_folder_that_cannot_be_run_exits_2_records_nothing_and_says_why(string fault, string file, string sql, string reason)
    {
        await InvariantCheckData.PlantGapsAsync(_db, Se01, Ct);
        using QueryFolder folder = new QueryFolder().With(file, sql);

        InvariantCheckResult result = await InvariantCheckData.RunAsync(Connection, Ct, folder.FullPath, timeoutSeconds: "3");

        Assert.True(result.ExitCode == Themis.InvariantCheck.Program.CouldNotRun, $"{fault}: {result.Output}");
        Assert.Contains(reason, result.Error, StringComparison.Ordinal);
        Assert.Contains("no result is recorded", result.Error, StringComparison.Ordinal);
        Assert.Empty(result.Output);
        // What an earlier query had found is in the log and nowhere else; a wrong file name stops the run before any query.
        Assert.Equal(file == QueryFolder.Last, result.Error.Contains($"I-09: 25 violating rows, company {Se01}", StringComparison.Ordinal));
        Assert.Equal((0L, 0L), await StoredAsync());
    }

    [Fact]
    public async Task P14_6_P14_10_an_unreachable_database_no_connection_string_a_wrong_role_a_wrong_timeout_and_an_empty_or_missing_folder_exit_2_and_record_nothing()
    {
        using QueryFolder empty = new(empty: true);
        (string Expected, InvariantCheckResult Result)[] runs =
        [
            ("could not run", await InvariantCheckData.RunAsync("Host=127.0.0.1;Port=1;Database=themis;Username=themis_invariant;Password=x", Ct)),
            ("No connection string: set the environment variable ConnectionStrings__InvariantCheck", await InvariantCheckData.RunAsync(null, Ct)),
            ("Connected as 'themis_migrator'; the invariant check runs only as 'themis_invariant'", await InvariantCheckData.RunAsync(_db.ConnectionStringFor("themis_migrator"), Ct)),
            ("InvariantCheck__StatementTimeoutSeconds is '0'", await InvariantCheckData.RunAsync(Connection, Ct, timeoutSeconds: "0")),
            ("InvariantCheck__StatementTimeoutSeconds is '86401'", await InvariantCheckData.RunAsync(Connection, Ct, timeoutSeconds: "86401")),
            ("InvariantCheck__StatementTimeoutSeconds is 'ten'", await InvariantCheckData.RunAsync(Connection, Ct, timeoutSeconds: "ten")),
            ("No query file in", await InvariantCheckData.RunAsync(Connection, Ct, empty.FullPath)),
            ("could not run", await InvariantCheckData.RunAsync(Connection, Ct, Path.Combine(empty.FullPath, "missing"))),
        ];

        Assert.All(runs, run =>
        {
            Assert.Equal(Themis.InvariantCheck.Program.CouldNotRun, run.Result.ExitCode);
            Assert.Contains(run.Expected, run.Result.Error, StringComparison.Ordinal);
        });
        Assert.Equal((0L, 0L), await StoredAsync());
    }

    [Fact]
    public async Task P14_6_a_result_that_cannot_be_stored_exits_2_leaves_no_run_behind_and_the_log_names_what_was_found()
    {
        await InvariantCheckData.PlantGapsAsync(_db, Se01, Ct);
        await _db.ExecuteAsMigratorAsync("REVOKE INSERT ON kernel.invariant_finding FROM themis_invariant", Ct);
        try
        {
            InvariantCheckResult result = await InvariantCheckData.RunAsync(Connection, Ct);

            Assert.Equal(Themis.InvariantCheck.Program.CouldNotRun, result.ExitCode);
            Assert.Contains("PostgreSQL error 42501", result.Error, StringComparison.Ordinal);
            Assert.Contains($"I-09: 25 violating rows, company {Se01}", result.Error, StringComparison.Ordinal);
            // The run row went in first and was rolled back with the finding.
            Assert.Equal((0L, 0L), await StoredAsync());
        }
        finally
        {
            await _db.ExecuteAsMigratorAsync("GRANT INSERT ON kernel.invariant_finding TO themis_invariant", CancellationToken.None);
        }
    }

    // ---- helpers ------------------------------------------------------------------------------------------------------

    private async Task<(long Runs, long Findings)> StoredAsync() => (await CountAsync("kernel.invariant_run"), await CountAsync("kernel.invariant_finding"));

    private async Task<long> CountAsync(string table) => (long)(await ScalarAsync($"SELECT count(*) FROM {table}"))!;

    private Task<object?> ScalarAsync(string sql) => InvariantCheckData.ScalarAsync(_db.SuperuserConnectionString, sql, Ct);

    /// <summary>Returns once a session waits for the lock, or once the run has ended.</summary>
    private async Task WaitAsync(Task run, string condition)
    {
        while (!run.IsCompleted && (long)(await ScalarAsync($"SELECT count(*) FROM pg_locks WHERE {condition} AND NOT granted AND database = (SELECT oid FROM pg_database WHERE datname = current_database())"))! == 0)
        {
            await Task.Delay(20, Ct);
        }
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using NpgsqlCommand command = new(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }
}
