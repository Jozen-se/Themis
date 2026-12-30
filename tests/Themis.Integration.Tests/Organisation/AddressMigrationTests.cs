using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Themis.Kernel.Persistence;

namespace Themis.Integration.Tests.Organisation;

/// <summary>
/// The migration of milestone 3 step 3, release 3-1 (D-88) on a database of the release before it, with a party and a site: it rewrites
/// neither, and a site address, which no command could store before it, stops it instead of being kept without its address.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class AddressMigrationTests
{
    private const string Audit = "now(), gen_random_uuid(), now(), gen_random_uuid()";
    private const string Rows = "SELECT (to_jsonb(p) - 'duplicate_key_postal')::text || p.xmin::text FROM kernel.party p UNION ALL SELECT to_jsonb(s)::text || s.xmin::text FROM kernel.site s ORDER BY 1";

    private readonly PostgresFixture _db;

    public AddressMigrationTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task D_88_the_migration_leaves_every_party_and_site_as_it_was_with_an_empty_postal_key()
    {
        await OnTheReleaseBeforeAsync(async (connection, migrateAsync) =>
        {
            await PlantAsync(connection, "NULL");
            List<string> before = await ListAsync(connection, Rows);
            Assert.Equal(2, before.Count);

            await migrateAsync();

            // xmin as well: no row was even rewritten with the same values.
            Assert.Equal(before, await ListAsync(connection, Rows));
            Assert.Equal(["0"], await ListAsync(connection, "SELECT count(duplicate_key_postal)::text FROM kernel.party"));
            Assert.Equal(["true"], await ListAsync(connection, "SELECT convalidated::text FROM pg_constraint WHERE conname = 'fk_site_address'"));
        });
    }

    [Fact]
    public async Task D_88_a_site_address_that_came_from_outside_the_commands_stops_the_migration_and_nothing_of_it_stays()
    {
        await OnTheReleaseBeforeAsync(async (connection, migrateAsync) =>
        {
            await PlantAsync(connection, "gen_random_uuid()");

            PostgresException error = await Assert.ThrowsAsync<PostgresException>(migrateAsync);

            Assert.Equal(("23503", "fk_site_address"), (error.SqlState, error.ConstraintName));
            Assert.Equal(["true"], await ListAsync(connection, "SELECT (to_regclass('kernel.address') IS NULL AND to_regclass('kernel.contact') IS NULL)::text"));
        });
    }

    /// <summary>Runs the test on an empty database migrated to the migration before this one, with a way to apply this one as the migrator.</summary>
    private async Task OnTheReleaseBeforeAsync(Func<NpgsqlConnection, Func<Task>, Task> test)
    {
        string database = await _db.CreateEmptyDatabaseAsync(Ct);
        try
        {
            string migrator = new NpgsqlConnectionStringBuilder(database) { Username = "themis_migrator", Password = PostgresFixture.TestRolePassword }.ConnectionString;
            await using KernelDbContext context = KernelDbContextFactory.ForMigrations(migrator);
            string[] migrations = [.. context.GetService<IMigrationsAssembly>().Migrations.Keys];
            int index = Array.FindIndex(migrations, id => id.EndsWith("_AddressAndContact", StringComparison.Ordinal));
            await context.GetService<IMigrator>().MigrateAsync(migrations[index - 1], Ct);
            await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(database, Ct);
            await test(connection, () => context.GetService<IMigrator>().MigrateAsync(migrations[index], Ct));
        }
        finally
        {
            await _db.DropDatabaseAsync(database, CancellationToken.None);
        }
    }

    /// <summary>A party, and a site of a company that is not there: the rows' own constraints are what the migration meets.</summary>
    private static async Task PlantAsync(NpgsqlConnection connection, string siteAddress)
    {
        await using NpgsqlCommand command = new(
            $"""
            BEGIN;
            SET LOCAL session_replication_role = replica;
            INSERT INTO kernel.party (id, party_number, party_type, name, country_code, is_sole_trader, status, created_at, created_by, updated_at, updated_by)
            VALUES (gen_random_uuid(), 'P-000001', 'Organisation', '{TestPersonalData.Name("Migrated")}', 'SE', false, 'Active', {Audit});
            INSERT INTO kernel.site (id, company_id, code, name, address_id, created_at, created_by, updated_at, updated_by)
            VALUES (gen_random_uuid(), gen_random_uuid(), 'MAIN', 'Main', {siteAddress}, {Audit});
            COMMIT;
            """, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task<List<string>> ListAsync(NpgsqlConnection connection, string sql)
    {
        await using NpgsqlCommand command = new(sql, connection);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(Ct);
        List<string> rows = [];
        while (await reader.ReadAsync(Ct))
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }
}
