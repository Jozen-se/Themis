using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Themis.Kernel.Persistence;

namespace Themis.Integration.Tests.MasterData;

/// <summary>
/// The migration of milestone 3 step 2, release 2-2 (P32-12, P32-13, D-86) on a database of the release before it, with ItemCompany rows: it
/// rewrites no row, and a default purchase unit, which no command could store before it (default_unit_not_supported), stops it instead of
/// being kept without its item unit.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class ItemUnitMigrationTests
{
    private const string Audit = "now(), gen_random_uuid(), now(), gen_random_uuid()";
    private const string RowsWithoutNewColumns = "SELECT (to_jsonb(t) - '{reorder_point,reorder_quantity,safety_stock,lead_time_days}'::text[])::text || t.xmin::text FROM kernel.item_company t ORDER BY id";

    private readonly PostgresFixture _db;

    public ItemUnitMigrationTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task P32_12_P32_13_the_migration_leaves_every_item_company_row_as_it_was_with_the_new_columns_empty()
    {
        await OnTheReleaseBeforeAsync(async (connection, migrateAsync) =>
        {
            await PlantRowAsync(connection, "NULL");
            await PlantRowAsync(connection, "NULL");
            List<string> before = await ListAsync(connection, RowsWithoutNewColumns);
            Assert.Equal(2, before.Count);

            await migrateAsync();

            // xmin as well: no row was even rewritten with the same values.
            Assert.Equal(before, await ListAsync(connection, RowsWithoutNewColumns));
            Assert.Equal(["0"], await ListAsync(connection, "SELECT sum(num_nonnulls(default_purchase_unit, reorder_point, reorder_quantity, safety_stock, lead_time_days))::text FROM kernel.item_company"));
            Assert.Equal(["true"], await ListAsync(connection, "SELECT convalidated::text FROM pg_constraint WHERE conname = 'fk_item_company_default_purchase_unit'"));
        });
    }

    [Fact]
    public async Task P32_13_a_default_purchase_unit_that_came_from_outside_the_commands_stops_the_migration_and_nothing_of_it_stays()
    {
        await OnTheReleaseBeforeAsync(async (connection, migrateAsync) =>
        {
            await PlantRowAsync(connection, "'BOX'");

            PostgresException error = await Assert.ThrowsAsync<PostgresException>(migrateAsync);

            Assert.Equal(("23503", "fk_item_company_default_purchase_unit"), (error.SqlState, error.ConstraintName));
            Assert.Equal(["true"], await ListAsync(connection, "SELECT (to_regclass('kernel.item_unit') IS NULL)::text"));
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
            int index = Array.FindIndex(migrations, id => id.EndsWith("_ItemUnitAndReplenishment", StringComparison.Ordinal));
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
    private static async Task PlantRowAsync(NpgsqlConnection connection, string defaultPurchaseUnit)
    {
        await using NpgsqlCommand command = new(
            $"""
            BEGIN;
            SET LOCAL session_replication_role = replica;
            WITH item AS (
                INSERT INTO kernel.item (id, item_number, description, item_type, base_unit, lot_tracking, created_at, created_by, updated_at, updated_by)
                VALUES (gen_random_uuid(), 'M-' || upper(substr(gen_random_uuid()::text, 1, 8)), 'Migration test item', 'Stocked', 'H87', 'None', {Audit}) RETURNING id)
            INSERT INTO kernel.item_company (id, item_id, company_id, status, item_posting_group, tax_class, costing_method, sales_allowed, purchase_allowed, default_purchase_unit, created_at, created_by, updated_at, updated_by)
            SELECT gen_random_uuid(), item.id, gen_random_uuid(), 'Active', 'TRADE_GOODS', 'Standard', 'MovingAverage', true, true, {defaultPurchaseUnit}, {Audit} FROM item;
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
