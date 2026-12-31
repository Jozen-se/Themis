using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Themis.Kernel.Persistence;

namespace Themis.Integration.Tests.Organisation;

/// <summary>
/// The migration of milestone 3 step 3, release 3-2 (P33-7, P33-9, D-88) on a database of the release before it, with ItemCompany rows: it
/// rewrites no row and leaves the new column empty.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class PartyRoleMigrationTests
{
    private const string Audit = "now(), gen_random_uuid(), now(), gen_random_uuid()";
    private const string RowsWithoutNewColumn = "SELECT (to_jsonb(t) - 'preferred_supplier_role_id')::text || t.xmin::text FROM kernel.item_company t ORDER BY id";

    private readonly PostgresFixture _db;

    public PartyRoleMigrationTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task P33_9_D_88_the_migration_leaves_every_item_company_row_as_it_was_with_an_empty_preferred_supplier()
    {
        await OnTheReleaseBeforeAsync(async (connection, migrateAsync) =>
        {
            await PlantRowAsync(connection);
            await PlantRowAsync(connection);
            List<string> before = await ListAsync(connection, RowsWithoutNewColumn);
            Assert.Equal(2, before.Count);

            await migrateAsync();

            // xmin as well: no row was even rewritten with the same values.
            Assert.Equal(before, await ListAsync(connection, RowsWithoutNewColumn));
            Assert.Equal(["0"], await ListAsync(connection, "SELECT count(preferred_supplier_role_id)::text FROM kernel.item_company"));
            Assert.Equal(["true"], await ListAsync(connection, "SELECT convalidated::text FROM pg_constraint WHERE conname = 'fk_item_company_preferred_supplier'"));
            Assert.Equal(["true"], await ListAsync(connection, "SELECT (relrowsecurity AND relforcerowsecurity)::text FROM pg_class WHERE oid = 'kernel.party_role'::regclass"));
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
            int index = Array.FindIndex(migrations, id => id.EndsWith("_PartyRole", StringComparison.Ordinal));
            await context.GetService<IMigrator>().MigrateAsync(migrations[index - 1], Ct);
            await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(database, Ct);
            await test(connection, () => context.GetService<IMigrator>().MigrateAsync(migrations[index], Ct));
        }
        finally
        {
            await _db.DropDatabaseAsync(database, CancellationToken.None);
        }
    }

    /// <summary>An item with a row in a company that is not there: the row's own constraints are what the migration meets.</summary>
    private static async Task PlantRowAsync(NpgsqlConnection connection)
    {
        await using NpgsqlCommand command = new(
            $"""
            BEGIN;
            SET LOCAL session_replication_role = replica;
            WITH item AS (
                INSERT INTO kernel.item (id, item_number, description, item_type, base_unit, lot_tracking, created_at, created_by, updated_at, updated_by)
                VALUES (gen_random_uuid(), 'M-' || upper(substr(gen_random_uuid()::text, 1, 8)), 'Migration test item', 'Stocked', 'H87', 'None', {Audit}) RETURNING id)
            INSERT INTO kernel.item_company (id, item_id, company_id, status, item_posting_group, tax_class, costing_method, sales_allowed, purchase_allowed, created_at, created_by, updated_at, updated_by)
            SELECT gen_random_uuid(), item.id, gen_random_uuid(), 'Active', 'TRADE_GOODS', 'Standard', 'MovingAverage', true, true, {Audit} FROM item;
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
