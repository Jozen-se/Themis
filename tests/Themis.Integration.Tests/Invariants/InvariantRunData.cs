using Npgsql;

namespace Themis.Integration.Tests.Invariants;

/// <summary>
/// Results of the invariant check planted without the program (milestone 2 step 14, release 14-1): one run that finished at the time
/// given with its findings, committed, written as the owner of the tables. <see cref="PostgresFixture.TruncateAsync"/> removes them.
/// </summary>
internal static class InvariantRunData
{
    public const string Hash = "0000000000000000000000000000000000000000000000000000000000000000";

    public static Task<Guid> PlantAsync(PostgresFixture db, DateTimeOffset finishedAt, CancellationToken cancellationToken, params (string Invariant, Guid? Company)[] findings) =>
        PlantAsync(db.ConnectionStringFor("themis_migrator"), finishedAt, cancellationToken, findings);

    public static async Task<Guid> PlantAsync(string migratorConnectionString, DateTimeOffset finishedAt, CancellationToken cancellationToken, params (string Invariant, Guid? Company)[] findings)
    {
        Guid run = Guid.NewGuid();
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(migratorConnectionString, cancellationToken);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (NpgsqlCommand insert = new("INSERT INTO kernel.invariant_run (id, started_at, finished_at, runner_version, query_hash) VALUES (@id, @finished, @finished, 'planted', @hash)", connection, transaction))
        {
            insert.Parameters.AddWithValue("id", run);
            insert.Parameters.AddWithValue("finished", finishedAt.ToUniversalTime());
            insert.Parameters.AddWithValue("hash", Hash);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach ((string invariant, Guid? company) in findings)
        {
            await using NpgsqlCommand insert = new("INSERT INTO kernel.invariant_finding (id, run_id, invariant_id, company_id, row_count, sample) VALUES (gen_random_uuid(), @run, @invariant, @company, 21, '[{\"violation\": \"planted\", \"number\": null}]')", connection, transaction);
            insert.Parameters.AddWithValue("run", run);
            insert.Parameters.AddWithValue("invariant", invariant);
            insert.Parameters.Add(new NpgsqlParameter("company", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = company is { } id ? id : DBNull.Value });
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return run;
    }
}
