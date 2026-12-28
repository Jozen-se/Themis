using System.Data;
using System.Globalization;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace Themis.InvariantCheck;

/// <summary>The violating rows of one invariant in one company or without one: their number, and the first <see cref="SampleSize"/> with every value as text.</summary>
internal sealed record Finding(string InvariantId, Guid? CompanyId)
{
    /// <summary>The rows kept per finding (P14-5; ck_invariant_finding_sample).</summary>
    public const int SampleSize = 20;

    public long RowCount { get; set; }

    public List<Dictionary<string, string?>> Sample { get; } = [];
}

/// <summary>
/// One run on one connection as themis_invariant, without SET ROLE (D-80, the exception to R-DB-01): the role check, the queries on one
/// snapshot, and the result in a transaction of its own (P14-6). Themis writes no audit event for it: the stored run is the record
/// (R-AUD-01, D-80).
/// </summary>
internal sealed class InvariantRunner
{
    public const string RequiredRole = "themis_invariant";
    private const string CompanyColumn = "company_id";

    /// <summary>The advisory lock of a run, in the two-integer key space of the kernel's fixed locks; 1410 is this program's class.</summary>
    private const string RunLock = "1410, 1";

    private readonly NpgsqlConnection _connection;
    private readonly int _statementTimeoutSeconds;

    public InvariantRunner(NpgsqlConnection connection, int statementTimeoutSeconds)
    {
        _connection = connection;
        _statementTimeoutSeconds = statementTimeoutSeconds;
    }

    /// <summary>Another role would see other rows (row-level security, D-79) or could write more; it is refused before anything is read.</summary>
    public async Task RequireRoleAsync(CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = new("SELECT current_user", _connection);
        string? role = (string?)await command.ExecuteScalarAsync(cancellationToken);
        if (!string.Equals(role, RequiredRole, StringComparison.Ordinal))
        {
            throw new InvariantCheckException($"Connected as '{role}'; the invariant check runs only as '{RequiredRole}'.");
        }
    }

    /// <summary>
    /// One run at a time in a database: the session holds a lock until the result is stored. Without it a slow run on an older snapshot could
    /// finish after a faster one and hide what that one found, since FISCAL_PERIOD.CLOSE reads the run that finished last (P14-7).
    /// </summary>
    public async Task RequireOnlyRunAsync(CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = new($"SELECT pg_try_advisory_lock({RunLock})", _connection);
        if (await command.ExecuteScalarAsync(cancellationToken) is not true)
        {
            throw new InvariantCheckException("Another run is in progress in this database.");
        }
    }

    /// <summary>Gives the lock back at once; the server does it by itself some time after a session has ended.</summary>
    public async Task ReleaseAsync(CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = new($"SELECT pg_advisory_unlock({RunLock})", _connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Runs every query in one read-only REPEATABLE READ transaction, so all read one snapshot, and adds to <paramref name="findings"/> as
    /// it goes, so that a run that stops can still say what it had found. Returns the database's time at the start of the transaction.
    /// </summary>
    public async Task<DateTimeOffset> CheckAsync(QuerySet queries, List<Finding> findings, CancellationToken cancellationToken)
    {
        await using NpgsqlTransaction transaction = await _connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        string timeout = _statementTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
        await using (NpgsqlCommand settings = new($"SET TRANSACTION READ ONLY; SET LOCAL statement_timeout = '{timeout}s'; SET LOCAL datestyle = 'ISO, YMD'", _connection, transaction))
        {
            await settings.ExecuteNonQueryAsync(cancellationToken);
        }

        await using NpgsqlCommand start = new("SELECT transaction_timestamp()", _connection, transaction);
        await using NpgsqlDataReader clock = await start.ExecuteReaderAsync(cancellationToken);
        await clock.ReadAsync(cancellationToken);
        DateTimeOffset startedAt = await clock.GetFieldValueAsync<DateTimeOffset>(0, cancellationToken);
        await clock.CloseAsync();

        foreach (QueryFile file in queries.Files)
        {
            try
            {
                await RunAsync(file, transaction, findings, cancellationToken);
            }
            catch (NpgsqlException exception)
            {
                throw new InvariantCheckException($"{file.InvariantId}.sql failed. {InvariantCheckException.Describe(exception)}", exception);
            }
        }

        await transaction.CommitAsync(cancellationToken);
        return startedAt;
    }

    private async Task RunAsync(QueryFile file, NpgsqlTransaction transaction, List<Finding> findings, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = new(file.Sql, _connection, transaction)
        {
            // PostgreSQL's own text of every value, so a number is stored exactly as it is and never passes through another type (R-MON-01).
            AllResultTypesAreUnknown = true,
            // The server ends a slow statement itself; the client waits a little longer, for a server that no longer answers.
            CommandTimeout = _statementTimeoutSeconds + 30,
        };
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        if (reader.FieldCount == 0 || reader.GetName(0) != CompanyColumn || reader.GetDataTypeName(0) != "uuid")
        {
            throw new InvariantCheckException($"{file.InvariantId}.sql does not return {CompanyColumn} (uuid) as its first column (P14-2).");
        }

        Dictionary<ValueTuple<Guid?>, Finding> byCompany = [];
        while (await reader.ReadAsync(cancellationToken))
        {
            Guid? company = reader.IsDBNull(0) ? null : Guid.Parse(reader.GetString(0));
            if (!byCompany.TryGetValue(new(company), out Finding? finding))
            {
                finding = new Finding(file.InvariantId, company);
                byCompany.Add(new(company), finding);
                findings.Add(finding);
            }

            finding.RowCount++;
            if (finding.Sample.Count < Finding.SampleSize)
            {
                Dictionary<string, string?> row = new(StringComparer.Ordinal);
                for (int column = 0; column < reader.FieldCount; column++)
                {
                    row[reader.GetName(column)] = reader.IsDBNull(column) ? null : reader.GetString(column);
                }

                finding.Sample.Add(row);
            }
        }
    }

    /// <summary>Inserts the run and its findings in one transaction; the time it finished is the database's clock at the insert.</summary>
    public async Task<Guid> StoreAsync(DateTimeOffset startedAt, string version, string queryHash, List<Finding> findings, CancellationToken cancellationToken)
    {
        Guid run = Guid.CreateVersion7();
        await using NpgsqlTransaction transaction = await _connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await using (NpgsqlCommand insert = new("INSERT INTO kernel.invariant_run (id, started_at, finished_at, runner_version, query_hash) VALUES (@id, @started, clock_timestamp(), @version, @hash)", _connection, transaction))
        {
            insert.Parameters.AddWithValue("id", run);
            insert.Parameters.AddWithValue("started", startedAt);
            insert.Parameters.AddWithValue("version", version);
            insert.Parameters.AddWithValue("hash", queryHash);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (Finding finding in findings)
        {
            await using NpgsqlCommand insert = new("INSERT INTO kernel.invariant_finding (id, run_id, invariant_id, company_id, row_count, sample) VALUES (@id, @run, @invariant, @company, @rows, @sample)", _connection, transaction);
            insert.Parameters.AddWithValue("id", Guid.CreateVersion7());
            insert.Parameters.AddWithValue("run", run);
            insert.Parameters.AddWithValue("invariant", finding.InvariantId);
            insert.Parameters.Add(new NpgsqlParameter("company", NpgsqlDbType.Uuid) { Value = finding.CompanyId is { } company ? company : DBNull.Value });
            insert.Parameters.AddWithValue("rows", finding.RowCount);
            insert.Parameters.Add(new NpgsqlParameter("sample", NpgsqlDbType.Jsonb) { Value = JsonSerializer.Serialize(finding.Sample) });
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        try
        {
            await transaction.CommitAsync(cancellationToken);
        }
#pragma warning disable CA1031 // Whatever interrupts the COMMIT leaves the same question open.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            throw new InvariantCheckException($"The database did not confirm the COMMIT of run {run}. {InvariantCheckException.Describe(exception)}", exception) { ResultMayBeStored = true };
        }

        return run;
    }
}
