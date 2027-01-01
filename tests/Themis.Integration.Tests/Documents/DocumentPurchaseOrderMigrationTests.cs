using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Documents;
using Themis.Kernel.Persistence;
using Themis.Kernel.Persistence.Seeding;
using Themis.Kernel.Persistence.UnitOfWork;
using Themis.Kernel.Primitives;

namespace Themis.Integration.Tests.Documents;

/// <summary>
/// The migration of milestone 3 step 5, release 5-1 (S5-3, S5-9, D-90) on a database of the release before it, and the open flag the migration, the seeder and
/// the registry check agree on.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class DocumentPurchaseOrderMigrationTests : IClassFixture<ModuleDocumentsDatabase>
{
    private const string Audit = "now(), gen_random_uuid(), now(), gen_random_uuid()";
    private const string Documents = "SELECT (to_jsonb(t) - ARRAY['party_role_id', 'exchange_rate', 'bill_to_snapshot', 'ship_to_snapshot', 'party_address_snapshot'])::text || t.xmin::text FROM kernel.document t ORDER BY id";
    private const string Lines = "SELECT (to_jsonb(t) - ARRAY['unit_price', 'price_unit_qty', 'discount_pct', 'line_net_amount', 'open_quantity_base'])::text || t.xmin::text FROM kernel.document_line t ORDER BY id";

    private readonly PostgresFixture _server;
    private readonly ModuleDocumentsDatabase _db;

    public DocumentPurchaseOrderMigrationTests(PostgresFixture server, ModuleDocumentsDatabase db)
    {
        _server = server;
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task S5_3_S5_9_the_migration_leaves_every_document_and_line_as_it_was_and_opens_the_Draft_of_the_kernel_s_types_with_an_audit_event_each()
    {
        string database = await _server.CreateEmptyDatabaseAsync(Ct);
        try
        {
            string migrator = new NpgsqlConnectionStringBuilder(database) { Username = "themis_migrator", Password = PostgresFixture.TestRolePassword }.ConnectionString;
            await using KernelDbContext context = KernelDbContextFactory.ForMigrations(migrator);
            string[] migrations = [.. context.GetService<IMigrationsAssembly>().Migrations.Keys];
            int index = Array.FindIndex(migrations, id => id.EndsWith("_DocumentContractPurchaseOrder", StringComparison.Ordinal));
            await context.GetService<IMigrator>().MigrateAsync(migrations[index - 1], Ct);
            await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(database, Ct);
            await PlantAsync(connection);
            List<string> documents = await ListAsync(connection, Documents);
            List<string> lines = await ListAsync(connection, Lines);
            List<string> eventsBefore = await ListAsync(connection, "SELECT id::text FROM kernel.audit_event");
            Assert.Equal((2, 2), (documents.Count, lines.Count));

            await context.GetService<IMigrator>().MigrateAsync(migrations[index], Ct);

            // xmin as well: no row was even rewritten with the same values, so the lock lasts only as long as the checks take.
            Assert.Equal(documents, await ListAsync(connection, Documents));
            Assert.Equal(lines, await ListAsync(connection, Lines));
            Assert.Equal(["0 0 0"], await ListAsync(connection, "SELECT concat_ws(' ', count(unit_price), count(price_unit_qty), count(discount_pct)) FROM kernel.document_line"));
            Assert.Equal(["true"], await ListAsync(connection, "SELECT bool_and(convalidated)::text FROM pg_constraint WHERE conrelid IN ('kernel.document'::regclass, 'kernel.document_line'::regclass)"));
            Assert.Empty(await ListAsync(connection, "SELECT conname FROM pg_constraint WHERE conname = 'fk_document_line_unit'"));

            // S5-9: only the Draft of the three kernel types, each with its audit event; a module's type gets its flags from the seeder.
            Assert.Equal(["INVENTORY_ADJUSTMENT Draft 2", "MANUAL_JOURNAL Draft 2", "STOCK_STATUS_CHANGE Draft 2"], await ListAsync(connection, "SELECT document_type || ' ' || status || ' ' || version FROM kernel.document_type_status WHERE open ORDER BY document_type"));
            Assert.Equal(["{\"open\": {\"after\": \"True\", \"before\": \"False\"}}"], await ListAsync(connection, $"SELECT DISTINCT changes::text FROM kernel.audit_event WHERE entity_type = 'DocumentTypeStatus' AND NOT id::text = ANY('{{{string.Join(',', eventsBefore)}}}')"));
            Assert.Equal([(eventsBefore.Count + 3).ToString(System.Globalization.CultureInfo.InvariantCulture)], await ListAsync(connection, "SELECT count(*)::text FROM kernel.audit_event"));
        }
        finally
        {
            await _server.DropDatabaseAsync(database, CancellationToken.None);
        }
    }

    [Fact]
    public async Task S5_9_C_17_D_40_the_seeder_writes_the_open_statuses_of_a_module_s_type_and_aligns_a_changed_flag_which_the_registry_check_names()
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.SuperuserConnectionString, Ct);
        const string open = "SELECT status FROM kernel.document_type_status WHERE document_type = 'PROBE_PURCHASE' AND open ORDER BY status";
        Assert.Equal(["Draft", "Released"], await ListAsync(connection, open));
        DocumentTypeDefinition changed = ModuleDocumentsDatabase.PurchaseProbe with { OpenStatuses = [DocumentStatus.Draft] };

        await using NpgsqlDataSource app = NpgsqlDataSource.Create(_db.ConnectionStringFor("themis_app"));
        DocumentTypeRegistryResult result = await new DocumentTypeRegistryCheck(new DocumentTypeCatalogue([new ModuleDocumentTypes([changed])]), new UnitOfWorkFactory(app)).CompareAsync(Ct);
        Assert.Equal(["status PROBE_PURCHASE Released"], result.Differences);

        Assert.Equal(1, await SeedAsync(changed));
        Assert.Equal(["Draft"], await ListAsync(connection, open));
        Assert.Equal(["{\"open\": {\"after\": \"False\", \"before\": \"True\"}}"], await ListAsync(connection, "SELECT changes::text FROM kernel.audit_event WHERE entity_type = 'DocumentTypeStatus' ORDER BY occurred_at DESC, id DESC LIMIT 1"));
        Assert.Equal(1, await SeedAsync(ModuleDocumentsDatabase.PurchaseProbe));
        Assert.Equal(0, await SeedAsync(ModuleDocumentsDatabase.PurchaseProbe));
    }

    private async Task<int> SeedAsync(DocumentTypeDefinition type)
    {
        Result<int> seeded = await DocumentTypeSeeder.ApplyCatalogueAsync(_db.ConnectionStringFor("themis_migrator"), new DocumentTypeCatalogue([new ModuleDocumentTypes([type])]).All, TimeProvider.System.GetUtcNow(), Themis.Kernel.Contracts.Security.WellKnownUsers.System, Ct);
        return seeded.IsSuccess ? seeded.Value : throw new InvalidOperationException(seeded.Errors[0].Message);
    }

    /// <summary>A Draft with a line of each kind, in a company that is not there: the rows' own constraints are what the migration meets. The statuses are the registry of the release before, with a module's type.</summary>
    private static async Task PlantAsync(NpgsqlConnection connection)
    {
        await using NpgsqlCommand command = new(
            $"""
            BEGIN;
            SET LOCAL session_replication_role = replica;
            INSERT INTO kernel.document_type_status (id, document_type, status, created_at, created_by, updated_at, updated_by)
            SELECT gen_random_uuid(), type, status, {Audit} FROM (VALUES ('INVENTORY_ADJUSTMENT'), ('STOCK_STATUS_CHANGE'), ('MANUAL_JOURNAL'), ('PROBE_MODULE')) t (type), (VALUES ('Draft'), ('Posted')) s (status);
            INSERT INTO kernel.document (id, company_id, document_type, status, draft_reference, document_date, currency, created_at, created_by, updated_at, updated_by)
            SELECT gen_random_uuid(), gen_random_uuid(), type, 'Draft', gen_random_uuid()::text, '2026-06-15', 'SEK', {Audit} FROM (VALUES ('INVENTORY_ADJUSTMENT'), ('MANUAL_JOURNAL')) t (type);
            INSERT INTO kernel.document_line (id, company_id, document_id, line_number, line_type, line_status, item_id, description, quantity, unit_code, quantity_base, warehouse_id, stock_status, created_at, created_by, updated_at, updated_by)
            SELECT gen_random_uuid(), company_id, id, 1, 'Item', 'Open', gen_random_uuid(), 'Migration test item', 10, 'H87', 10, gen_random_uuid(), 'Available', {Audit} FROM kernel.document WHERE document_type = 'INVENTORY_ADJUSTMENT';
            INSERT INTO kernel.document_line (id, company_id, document_id, line_number, line_type, line_status, account_id, amount, description, created_at, created_by, updated_at, updated_by)
            SELECT gen_random_uuid(), company_id, id, 1, 'Account', 'Open', gen_random_uuid(), 10, 'Migration test line', {Audit} FROM kernel.document WHERE document_type = 'MANUAL_JOURNAL';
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
