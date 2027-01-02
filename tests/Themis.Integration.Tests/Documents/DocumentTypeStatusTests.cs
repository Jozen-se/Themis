using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Themis.FixtureModule.Contracts;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Documents;
using Themis.Kernel.Organisation;
using Themis.Kernel.Persistence;
using Themis.Kernel.Persistence.Seeding;
using Themis.Kernel.Persistence.UnitOfWork;
using Themis.Kernel.Primitives;

namespace Themis.Integration.Tests.Documents;

/// <summary>
/// Milestone 3 step 1, release 1-2 (P31-5, P31-7, P31-9; C-17): a document's statuses belong to its type. The fixture module's two types,
/// declared as a process module declares its own, are written by the migrator's seeder to a database of this class; the database then refuses a
/// status the document's type does not have, on a document and on both ends of a transition, the state machine engine creates a document from
/// no status, NUMBER_SERIES.CREATE knows a module's type, and the migration leaves every row of an existing database as it was.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class DocumentTypeStatusTests : IClassFixture<SeededDatabase>, IAsyncLifetime
{
    private const string ForeignKeyViolation = "23503";
    private const string RestrictViolation = "23001";
    private const string UniqueViolation = "23505";
    private const string Series = "/v1/kernel/number-series";

    private static readonly Guid Company = Milestone1OrganisationFixture.CompanyId;
    private static readonly string System = WellKnownUsers.System.Value.ToString();
    private static readonly DocumentTypeCatalogue Combined = new([new ModuleDocumentTypes(FixtureDocumentTypes.All)]);

    private readonly PostgresFixture _server;
    private readonly SeededDatabase _db;

    public DocumentTypeStatusTests(PostgresFixture server, SeededDatabase db)
    {
        _server = server;
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Audit => $"now(), '{System}', now(), '{System}'";

    public async ValueTask InitializeAsync() => await SeedAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task D_40_R_AUD_01_P31_5_the_seeder_writes_a_modules_types_statuses_and_transitions_with_one_audit_event_each_and_a_second_run_changes_nothing()
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.SuperuserConnectionString, Ct);
        const string rows = "FROM kernel.audit_event WHERE command_name = 'SYSTEM.SEED_CATALOGUE' AND changes->'documentType'->>'after' LIKE 'FIXTURE\\_%'";

        foreach (DocumentTypeDefinition type in Combined.All)
        {
            Assert.Equal(type.Statuses.Select(status => status.Value).Order(StringComparer.Ordinal), await ListAsync(connection, "SELECT status FROM kernel.document_type_status WHERE document_type = @type ORDER BY status COLLATE \"C\"", ("type", type.Code)));
            Assert.Equal(
                type.Transitions.Select(t => $"{t.Command} {t.From?.Value ?? "-"} {t.To.Value} {t.EventName}").Order(StringComparer.Ordinal),
                (await ListAsync(connection, "SELECT command || ' ' || coalesce(from_status, '-') || ' ' || to_status || ' ' || event_name FROM kernel.document_transition WHERE document_type = @type", ("type", type.Code))).Order(StringComparer.Ordinal));
        }

        Assert.Equal((long)FixtureDocumentTypes.All.Sum(type => type.Statuses.Count), await ScalarAsync(connection, $"SELECT count(DISTINCT entity_id) {rows} AND entity_type = 'DocumentTypeStatus'"));
        Assert.Equal((long)FixtureDocumentTypes.All.Sum(type => type.Transitions.Count), await ScalarAsync(connection, $"SELECT count(DISTINCT entity_id) {rows} AND entity_type = 'DocumentTransition'"));

        object? events = await ScalarAsync(connection, "SELECT count(*) FROM kernel.audit_event");
        Assert.Equal(0, await SeedAsync());
        Assert.Equal(events, await ScalarAsync(connection, "SELECT count(*) FROM kernel.audit_event"));
    }

    [Fact]
    public async Task R_DOC_01_P31_5_the_database_refuses_a_document_in_a_status_its_type_does_not_have_on_insert_and_on_update_and_accepts_every_status_it_has()
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.SuperuserConnectionString, Ct);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(Ct);
        string[] every = [.. Combined.All.SelectMany(type => type.Statuses).Select(status => status.Value).Distinct(), "NoSuchStatus"];

        foreach (DocumentTypeDefinition type in Combined.All)
        {
            foreach (string status in every)
            {
                bool declared = type.Statuses.Any(s => s.Value == status);
                Assert.Equal((type.Code, status, declared ? null : "fk_document_type_status"), (type.Code, status, await RefusedByAsync(connection, ForeignKeyViolation, InsertDocument(Guid.NewGuid(), type.Code, status))));
            }
        }

        Guid order = Guid.NewGuid();
        await ExecuteAsync(connection, InsertDocument(order, FixtureDocumentTypes.Order, "Draft"));
        Assert.Null(await RefusedByAsync(connection, ForeignKeyViolation, $"UPDATE kernel.document SET status = 'Released' WHERE id = '{order}'"));
        Assert.Equal("fk_document_type_status", await RefusedByAsync(connection, ForeignKeyViolation, $"UPDATE kernel.document SET status = 'Posted' WHERE id = '{order}'"));
        // A status in use cannot leave the registry; PostgreSQL 18 and later name an ON DELETE RESTRICT refusal 23001, earlier versions 23503.
        Assert.Equal("fk_document_type_status", await RefusedByAsync(connection, ForeignKeyViolation, $"DELETE FROM kernel.document_transition WHERE document_type = '{FixtureDocumentTypes.Order}'; UPDATE kernel.document SET status = 'Received' WHERE id = '{order}'; DELETE FROM kernel.document_type_status WHERE document_type = '{FixtureDocumentTypes.Order}' AND status = 'Received'", RestrictViolation));
        await transaction.RollbackAsync(Ct);
    }

    [Fact]
    public async Task S6_3_D_91_the_database_refuses_an_unknown_movement_type_and_any_for_a_type_that_posts_no_inventory()
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.SuperuserConnectionString, Ct);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(Ct);
        Assert.Equal(
            ["FIXTURE_GOODS_RECEIPT {Receipt}", "INVENTORY_ADJUSTMENT {AdjustmentIn,AdjustmentOut}", "STOCK_STATUS_CHANGE {StatusOut,StatusIn}"],
            await ListAsync(connection, "SELECT code || ' ' || movement_types::text FROM kernel.document_type WHERE cardinality(movement_types) > 0 ORDER BY code"));

        const string check = "23514";
        string Set(string type, string movements) => $"UPDATE kernel.document_type SET movement_types = '{movements}' WHERE code = '{type}'";
        Assert.Equal("ck_document_type_movement_types", await RefusedByAsync(connection, check, Set(FixtureDocumentTypes.GoodsReceipt, "{NoSuchMovement}")));
        Assert.Equal("ck_document_type_movement_types", await RefusedByAsync(connection, check, Set(FixtureDocumentTypes.Order, "{Receipt}")));
        Assert.Null(await RefusedByAsync(connection, check, Set(FixtureDocumentTypes.GoodsReceipt, "{}")));
        await transaction.RollbackAsync(Ct);
    }

    [Fact]
    public async Task R_DOC_01_P31_5_the_database_refuses_a_transition_with_either_end_in_a_status_of_another_type_and_a_second_creation_with_the_same_verb()
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.SuperuserConnectionString, Ct);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(Ct);

        Assert.Equal("fk_document_transition_from_status", await RefusedByAsync(connection, ForeignKeyViolation, InsertTransition(FixtureDocumentTypes.Order, "PROBE", "'Posted'", "Draft")));
        Assert.Equal("fk_document_transition_to_status", await RefusedByAsync(connection, ForeignKeyViolation, InsertTransition(FixtureDocumentTypes.Order, "PROBE", "'Draft'", "Posted")));
        Assert.Equal("fk_document_transition_to_status", await RefusedByAsync(connection, ForeignKeyViolation, InsertTransition(DocumentTypes.InventoryAdjustment, "PROBE", "'Draft'", "Released")));
        Assert.Null(await RefusedByAsync(connection, ForeignKeyViolation, InsertTransition(FixtureDocumentTypes.Order, "PROBE", "'Received'", "Cancelled")));

        // One target per type, verb and from-status, with no status counting as one value; the same verb from another status is another row.
        Assert.Equal("ux_document_transition_type_command_from", await RefusedByAsync(connection, UniqueViolation, InsertTransition(FixtureDocumentTypes.Receipt, FixtureDocumentTypes.CreateFromOrderVerb, "NULL", "Posted")));
        Assert.Equal("ux_document_transition_type_command_from", await RefusedByAsync(connection, UniqueViolation, InsertTransition(FixtureDocumentTypes.Order, FixtureDocumentTypes.CancelVerb, "'Released'", "Draft")));
        Assert.Null(await RefusedByAsync(connection, UniqueViolation, InsertTransition(FixtureDocumentTypes.Order, FixtureDocumentTypes.CancelVerb, "'PartlyReceived'", "Cancelled")));
        await transaction.RollbackAsync(Ct);
    }

    [Fact]
    public async Task R_DOC_01_P31_5_the_state_machine_creates_from_no_status_with_the_types_own_verb_and_allows_one_verb_from_two_statuses()
    {
        await using NpgsqlDataSource dataSource = NpgsqlDataSource.Create(_db.ConnectionStringFor("themis_app"));
        await using NpgsqlUnitOfWork unitOfWork = await NpgsqlUnitOfWork.BeginAsync(dataSource, Ct, installationContext: true);
        DocumentStateMachine machine = new();
        async Task<string> Resolve(string type, DocumentStatusCode? from, string verb)
        {
            Result<DocumentTransition> result = await machine.ResolveAsync(unitOfWork, type, from, verb, Ct);
            return result.IsSuccess ? $"{result.Value.To} {result.Value.EventName}" : $"{result.Errors[0].RuleId} {result.Errors[0].Code}";
        }

        const string refused = "R-DOC-01 transition_not_allowed";
        Assert.Equal("Draft FIXTURE_RECEIPT_CREATED", await Resolve(FixtureDocumentTypes.Receipt, null, FixtureDocumentTypes.CreateFromOrderVerb));
        Assert.Equal(refused, await Resolve(FixtureDocumentTypes.Receipt, null, DocumentTypes.CreateVerb));
        Assert.Equal(refused, await Resolve(FixtureDocumentTypes.Receipt, FixtureDocumentTypes.Draft, FixtureDocumentTypes.CreateFromOrderVerb));
        Assert.Equal(refused, await Resolve(FixtureDocumentTypes.Order, null, DocumentTypes.UpdateVerb));
        Assert.Equal("Cancelled FIXTURE_ORDER_CANCELLED", await Resolve(FixtureDocumentTypes.Order, FixtureDocumentTypes.Draft, FixtureDocumentTypes.CancelVerb));
        Assert.Equal("Cancelled FIXTURE_ORDER_CANCELLED", await Resolve(FixtureDocumentTypes.Order, FixtureDocumentTypes.Released, FixtureDocumentTypes.CancelVerb));
        Assert.Equal(refused, await Resolve(FixtureDocumentTypes.Order, FixtureDocumentTypes.Received, FixtureDocumentTypes.CancelVerb));
        // P31-7: the kernel's own types keep the CREATE they are registered with.
        foreach (string type in new[] { DocumentTypes.InventoryAdjustment, DocumentTypes.StockStatusChange, DocumentTypes.ManualJournal })
        {
            Assert.Equal($"Draft {type}_CREATED", await Resolve(type, DocumentStatus.Draft, DocumentTypes.CreateVerb));
            Assert.Equal(refused, await Resolve(type, null, DocumentTypes.CreateVerb));
        }
    }

    [Fact]
    public async Task C_17_P31_5_NUMBER_SERIES_CREATE_accepts_a_modules_document_type_where_the_host_declares_it_and_refuses_it_where_it_does_not()
    {
        string database = new NpgsqlConnectionStringBuilder(_db.SuperuserConnectionString).Database!;
        object Body(string type) => new { companyId = Company, documentType = type, prefix = "FX-", padding = 6, seriesScope = "Continuous", startNumber = 1 };

        // The registry holds the type; a host without the module does not know it.
        await using (PipelineTestHost without = await PipelineTestHost.StartAsync(_server, database))
        {
            CommandReply unknown = await without.PostAsync(Series, Body(FixtureDocumentTypes.Order), "ns-module-without", cancellationToken: Ct);
            Assert.Equal((400, "document_type_unknown"), (unknown.Status, unknown.Code));
        }

        await using PipelineTestHost host = await PipelineTestHost.StartAsync(_server, database, services => services.AddSingleton(new ModuleDocumentTypes(FixtureDocumentTypes.All)));
        CommandReply created = await host.PostAsync(Series, Body(FixtureDocumentTypes.Order), "ns-module", cancellationToken: Ct);
        CommandReply noSuchType = await host.PostAsync(Series, Body("NO_SUCH_TYPE"), "ns-module-unknown", cancellationToken: Ct);

        Assert.True(created.Status == 200, created.Body);
        Assert.Equal((FixtureDocumentTypes.Order, false), (created.Json!["documentType"]!.GetValue<string>(), created.Json["gapless"]!.GetValue<bool>()));
        Assert.Equal(1L, await host.ScalarAsync("SELECT count(*) FROM kernel.number_series WHERE document_type = 'FIXTURE_ORDER'", Ct));
        Assert.Equal((400, "document_type_unknown"), (noSuchType.Status, noSuchType.Code));
    }

    [Fact]
    public async Task P31_9_R_AUD_01_the_migration_adds_the_statuses_of_the_existing_types_with_an_audit_event_each_and_changes_no_existing_row()
    {
        string existing = await _server.CreateEmptyDatabaseAsync(Ct);
        try
        {
            string migrator = new NpgsqlConnectionStringBuilder(existing) { Username = "themis_migrator", Password = PostgresFixture.TestRolePassword }.ConnectionString;
            await using KernelDbContext context = KernelDbContextFactory.ForMigrations(migrator);
            string[] migrations = [.. context.GetService<IMigrationsAssembly>().Migrations.Keys];
            int index = Array.FindIndex(migrations, id => id.EndsWith("_DocumentTypeStatuses", StringComparison.Ordinal));
            await context.GetService<IMigrator>().MigrateAsync(migrations[index - 1], Ct);

            // The registry as the merged migrator left it, and a document of every type in every status.
            await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(existing, Ct);
            string[] documentTypes = [.. DocumentTypes.All.Where(type => !type.IsNumberingOnly).Select(type => type.Code)];
            await using (NpgsqlTransaction transaction = await connection.BeginTransactionAsync(Ct))
            {
                // The seam of PostgresFixture.CleanupAsync: the documents need no company, only their own checks.
                await ExecuteAsync(connection, "SET LOCAL session_replication_role = replica");
                foreach (DocumentTypeDefinition type in DocumentTypes.All.Where(type => !type.IsNumberingOnly))
                {
                    await ExecuteAsync(connection, $"INSERT INTO kernel.document_type (id, code, number_assigned, gapless, posts_inventory, posts_general_ledger, created_at, created_by, updated_at, updated_by) VALUES (gen_random_uuid(), '{type.Code}', '{type.NumberAssigned}', {type.Gapless}, {type.PostsInventory}, {type.PostsGeneralLedger}, {Audit})");
                    foreach (DocumentTransition transition in type.Transitions)
                    {
                        await ExecuteAsync(connection, InsertTransition(type.Code, transition.Command, $"'{transition.From}'", transition.To.Value, transition.EventName));
                    }

                    foreach (DocumentStatus status in Enum.GetValues<DocumentStatus>())
                    {
                        await ExecuteAsync(connection, InsertDocument(Guid.NewGuid(), type.Code, status.ToString()));
                    }
                }

                await transaction.CommitAsync(Ct);
            }

            string[] tables = ["document", "document_type", "document_transition", "audit_event"];
            Dictionary<string, List<string>> before = [];
            foreach (string table in tables)
            {
                before[table] = await ListAsync(connection, $"SELECT to_jsonb(t)::text || t.xmin::text FROM kernel.{table} t ORDER BY id");
            }

            Assert.Equal(12, before["document"].Count);
            await context.GetService<IMigrator>().MigrateAsync(migrations[index], Ct);

            // xmin as well: no row was even rewritten with the same values.
            Assert.Equal(before["document"], await ListAsync(connection, "SELECT to_jsonb(t)::text || t.xmin::text FROM kernel.document t ORDER BY id"));
            Assert.Equal(before["document_type"], await ListAsync(connection, "SELECT to_jsonb(t)::text || t.xmin::text FROM kernel.document_type t ORDER BY id"));
            Assert.Equal(before["document_transition"], await ListAsync(connection, "SELECT to_jsonb(t)::text || t.xmin::text FROM kernel.document_transition t ORDER BY id"));
            Assert.Equal(
                documentTypes.SelectMany(type => Enum.GetNames<DocumentStatus>().Select(status => $"{type} {status}")).Order(StringComparer.Ordinal),
                (await ListAsync(connection, "SELECT document_type || ' ' || status FROM kernel.document_type_status")).Order(StringComparer.Ordinal));
            Assert.Equal((long)before["audit_event"].Count + 12, await ScalarAsync(connection, "SELECT count(*) FROM kernel.audit_event"));
            Assert.Equal(12L, await ScalarAsync(connection, "SELECT count(*) FROM kernel.audit_event e JOIN kernel.document_type_status s ON s.id = e.entity_id AND e.changes->'status'->>'after' = s.status AND e.changes->'documentType'->>'after' = s.document_type WHERE e.command_name = 'SYSTEM.MIGRATE' AND e.entity_type = 'DocumentTypeStatus'"));

            // The seeder then finds the kernel's statuses in place; of these only the numbering-only types and what else is missing are written. It adds the
            // types of the modules, whose statuses are the three of the purchase order since milestone 3 release 5-3.
            Assert.Equal(0, await Themis.Migrator.Program.RunAsync(["--connection", migrator], PostgresFixture.MigratorEnvironment));
            Assert.Equal(12L, await ScalarAsync(connection, "SELECT count(*) FROM kernel.document_type_status WHERE document_type <> 'PURCHASE_ORDER'"));
            Assert.Equal(["Cancelled False", "Draft True", "Released True"], await ListAsync(connection, "SELECT status || CASE WHEN open THEN ' True' ELSE ' False' END FROM kernel.document_type_status WHERE document_type = 'PURCHASE_ORDER' ORDER BY status"));
            Assert.Equal(0L, await ScalarAsync(connection, "SELECT count(*) FROM kernel.audit_event WHERE command_name = 'SYSTEM.SEED_CATALOGUE' AND entity_type IN ('DocumentTypeStatus', 'DocumentTransition') AND coalesce(changes->'documentType'->>'after', '') <> 'PURCHASE_ORDER'"));
        }
        finally
        {
            await _server.DropDatabaseAsync(existing, CancellationToken.None);
        }
    }

    /// <summary>Writes the combined catalogue as Themis.Migrator does; returns the number of rows written or aligned.</summary>
    private async Task<int> SeedAsync()
    {
        Result<int> seeded = await DocumentTypeSeeder.ApplyCatalogueAsync(_db.ConnectionStringFor("themis_migrator"), Combined.All, TimeProvider.System.GetUtcNow(), WellKnownUsers.System, Ct);
        Assert.True(seeded.IsSuccess, string.Join(" ", seeded.Errors.Select(error => error.Message)));
        return seeded.Value;
    }

    /// <summary>A document in a status, with the reversal columns ck_document_reversal asks of a Reversed one.</summary>
    private static string InsertDocument(Guid id, string type, string status)
    {
        string reversal = status == "Reversed" ? $"now(), '{System}', '2026-06-16', 'probe'" : "NULL, NULL, NULL, NULL";
        return "INSERT INTO kernel.document (id, company_id, document_type, status, draft_reference, document_date, posting_date, currency, reversed_at, reversed_by, reversal_posting_date, reason, created_at, created_by, updated_at, updated_by) " +
            $"VALUES ('{id}', '{Company}', '{type}', '{status}', '{id}', '2026-06-15', '2026-06-15', 'SEK', {reversal}, {Audit})";
    }

    private static string InsertTransition(string type, string verb, string from, string to, string eventName = "PROBED") =>
        $"INSERT INTO kernel.document_transition (id, document_type, command, from_status, to_status, event_name, created_at, created_by, updated_at, updated_by) VALUES (gen_random_uuid(), '{type}', '{verb}', {from}, '{to}', '{eventName}', {Audit})";

    /// <summary>The constraint that refused the statement with this SQLSTATE, or null when it was accepted; the statement is undone either way.</summary>
    private static async Task<string?> RefusedByAsync(NpgsqlConnection connection, string sqlState, string sql, string? orSqlState = null)
    {
        await ExecuteAsync(connection, "SAVEPOINT probe");
        string? constraint = null;
        try
        {
            await ExecuteAsync(connection, sql);
        }
        catch (PostgresException refused)
        {
            Assert.Contains(refused.SqlState, new[] { sqlState, orSqlState ?? sqlState });
            constraint = refused.ConstraintName;
        }

        await ExecuteAsync(connection, "ROLLBACK TO SAVEPOINT probe");
        return constraint;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using NpgsqlCommand command = new(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task<object?> ScalarAsync(NpgsqlConnection connection, string sql)
    {
        await using NpgsqlCommand command = new(sql, connection);
        return await command.ExecuteScalarAsync(Ct);
    }

    private static async Task<List<string>> ListAsync(NpgsqlConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        await using NpgsqlCommand command = new(sql, connection);
        foreach ((string name, object value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        List<string> rows = [];
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }
}
