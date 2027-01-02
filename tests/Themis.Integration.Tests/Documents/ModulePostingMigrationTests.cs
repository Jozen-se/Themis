using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Themis.Kernel.Persistence;

namespace Themis.Integration.Tests.Documents;

/// <summary>The migration of milestone 3 step 6, release 6-1 (S6-3, S6-14, D-91; C-10, C-20) on a database of the release before it, down again and up once more.</summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class ModulePostingMigrationTests
{
    private const string Audit = "now(), gen_random_uuid(), now(), gen_random_uuid()";
    private const string Ledger = "SELECT (to_jsonb(t) - 'party_role_id')::text || t.xmin::text FROM kernel.inventory_entry t UNION ALL SELECT (to_jsonb(t) - 'party_role_id')::text || t.xmin::text FROM kernel.journal_line t ORDER BY 1";
    private const string Rules = "SELECT to_jsonb(t)::text FROM kernel.posting_profile_rule t ORDER BY id";
    private const string Types = "SELECT concat_ws(' ', code, array_to_string(movement_types, '+'), version) FROM kernel.document_type WHERE number_assigned <> 'NumberingOnly' ORDER BY code";

    private readonly PostgresFixture _server;

    public ModulePostingMigrationTests(PostgresFixture server)
    {
        _server = server;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task S6_3_D_91_D_60_R_AUD_01_the_migration_declares_the_movement_types_of_the_two_stock_types_with_an_audit_event_each_and_changes_no_ledger_row()
    {
        string database = await _server.CreateEmptyDatabaseAsync(Ct);
        try
        {
            string migrator = new NpgsqlConnectionStringBuilder(database) { Username = "themis_migrator", Password = PostgresFixture.TestRolePassword }.ConnectionString;
            await using KernelDbContext context = KernelDbContextFactory.ForMigrations(migrator);
            string[] migrations = [.. context.GetService<IMigrationsAssembly>().Migrations.Keys];
            int index = Array.FindIndex(migrations, id => id.EndsWith("_ModulePosting", StringComparison.Ordinal));
            await context.GetService<IMigrator>().MigrateAsync(migrations[index - 1], Ct);
            await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(database, Ct);
            await PlantAsync(connection);
            List<string> ledger = await ListAsync(connection, Ledger);
            List<string> rules = await ListAsync(connection, Rules);
            Assert.Equal((2, 2), (ledger.Count, rules.Count));

            await context.GetService<IMigrator>().MigrateAsync(migrations[index], Ct);

            // D-60: xmin as well, so no ledger row was even rewritten with the same values; every row has no party role.
            Assert.Equal(ledger, await ListAsync(connection, Ledger));
            Assert.Equal(["0 0"], await ListAsync(connection, "SELECT concat_ws(' ', (SELECT count(party_role_id) FROM kernel.inventory_entry), (SELECT count(party_role_id) FROM kernel.journal_line))"));
            Assert.Equal(["true"], await ListAsync(connection, "SELECT bool_and(convalidated)::text FROM pg_constraint WHERE conrelid IN ('kernel.inventory_entry'::regclass, 'kernel.journal_line'::regclass, 'kernel.posting_profile_rule'::regclass, 'kernel.document_type'::regclass)"));
            // The stored expression of the two merged roles gives what it gave (R-PP-04).
            Assert.Equal(rules, await ListAsync(connection, Rules));

            // D-51: two rows change, each with its event; the manual journal posts no stock and a later type gets its list from the seeder.
            Assert.Equal(["INVENTORY_ADJUSTMENT AdjustmentIn+AdjustmentOut 2", "MANUAL_JOURNAL  1", "STOCK_STATUS_CHANGE StatusOut+StatusIn 2"], await ListAsync(connection, Types));
            Assert.Equal(["INVENTORY_ADJUSTMENT: to AdjustmentIn, AdjustmentOut", "STOCK_STATUS_CHANGE: to StatusOut, StatusIn"], await ListAsync(connection,
                "SELECT t.code || ':' || (e.changes->'movementTypes'->>'before') || ' to ' || (e.changes->'movementTypes'->>'after') FROM kernel.audit_event e JOIN kernel.document_type t ON t.id = e.entity_id WHERE e.command_name = 'SYSTEM.MIGRATE' AND e.entity_type = 'DocumentType' AND e.changes ? 'movementTypes' ORDER BY 1"));

            // Down leaves the release before it, and the same script runs on it again.
            await context.GetService<IMigrator>().MigrateAsync(migrations[index - 1], Ct);
            Assert.Equal(ledger, await ListAsync(connection, Ledger));
            Assert.Equal(rules, await ListAsync(connection, Rules));
            Assert.Empty(await ListAsync(connection, "SELECT table_name || '.' || column_name FROM information_schema.columns WHERE table_schema = 'kernel' AND (column_name = 'movement_types' OR (column_name = 'party_role_id' AND table_name IN ('inventory_entry', 'journal_line')))"));
            await context.GetService<IMigrator>().MigrateAsync(migrations[index], Ct);
            Assert.Equal(rules, await ListAsync(connection, Rules));
        }
        finally
        {
            await _server.DropDatabaseAsync(database, CancellationToken.None);
        }
    }

    /// <summary>The kernel's posting types as the release before left them, a rule of a control role and of one that is none, and a ledger row of each table without the rows they name.</summary>
    private static async Task PlantAsync(NpgsqlConnection connection)
    {
        await using NpgsqlCommand command = new(
            $"""
            BEGIN;
            SET LOCAL session_replication_role = replica;
            INSERT INTO kernel.document_type (id, code, number_assigned, gapless, posts_inventory, posts_general_ledger, created_at, created_by, updated_at, updated_by)
            SELECT gen_random_uuid(), code, 'OnCreate', false, stock, true, {Audit} FROM (VALUES ('INVENTORY_ADJUSTMENT', true), ('STOCK_STATUS_CHANGE', true), ('MANUAL_JOURNAL', false)) t (code, stock);
            INSERT INTO kernel.account (id, chart_id, account_number, name, account_type, is_control, status, created_at, created_by, updated_at, updated_by)
            SELECT gen_random_uuid(), gen_random_uuid(), number, 'Migration test account', 'Asset', control, 'Active', {Audit} FROM (VALUES ('1400', true), ('4000', false)) t (number, control);
            INSERT INTO kernel.posting_profile_rule (id, company_id, account_role, account_id, chart_id, valid_from, created_at, created_by, updated_at, updated_by)
            SELECT gen_random_uuid(), gen_random_uuid(), CASE WHEN is_control THEN 'INVENTORY' ELSE 'COGS' END, id, chart_id, '2026-01-01', {Audit} FROM kernel.account;
            INSERT INTO kernel.inventory_entry (id, company_id, item_id, warehouse_id, stock_status, movement_type, quantity_base, cost_amount, unit_cost, posting_date, document_date, source_line_id, journal_entry_id, command_id, recorded_at, recorded_by)
            VALUES (gen_random_uuid(), gen_random_uuid(), gen_random_uuid(), gen_random_uuid(), 'Available', 'AdjustmentIn', 1, 4, 4, '2026-06-15', '2026-06-15', gen_random_uuid(), gen_random_uuid(), gen_random_uuid(), now(), gen_random_uuid());
            INSERT INTO kernel.journal_line (id, journal_entry_id, company_id, line_number, account_id, amount, txn_currency, txn_amount)
            VALUES (gen_random_uuid(), gen_random_uuid(), gen_random_uuid(), 1, gen_random_uuid(), 4, 'SEK', 4);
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
