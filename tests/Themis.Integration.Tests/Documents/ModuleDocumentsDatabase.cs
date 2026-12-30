using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Themis.FixtureModule.Contracts;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Documents;
using Themis.Kernel.Organisation;
using Themis.Kernel.Persistence.Seeding;
using Themis.Kernel.Primitives;

namespace Themis.Integration.Tests.Documents;

/// <summary>
/// A database of its own for a test class (P31-8): the seeded one, with the fixture module's schema, the permissions of its order and receipt
/// commands, and its document types written by the migrator's seeder. The shared database holds none of the last two.
/// </summary>
public sealed class ModuleDocumentsDatabase : IAsyncLifetime
{
    private static readonly DocumentStatusCode Draft = DocumentStatus.Draft;

    /// <summary>A type with the two transitions only a posting may make (R-LED-05, D-74); the fixture's receipt has the first of them only.</summary>
    internal static readonly DocumentTypeDefinition PostingProbe = new("PROBE_POSTING", NumberAssignment.OnPost, Gapless: false, PostsInventory: false, PostsGeneralLedger: false, PartyRole: null, [Draft, DocumentStatus.Posted, DocumentStatus.Reversed],
    [
        new(DocumentTypes.CreateVerb, null, Draft, "PROBE_POSTING_CREATED"),
        new(DocumentTypes.PostVerb, Draft, DocumentStatus.Posted, "PROBE_POSTING_POSTED"),
        new(DocumentTypes.ReverseVerb, DocumentStatus.Posted, DocumentStatus.Reversed, "PROBE_POSTING_REVERSED"),
    ]);

    internal static readonly ModuleDocumentTypes[] ModuleTypes = [new(FixtureDocumentTypes.All), new([PostingProbe])];

    private readonly PostgresFixture _server;
    private readonly SeededDatabase _db;

    public ModuleDocumentsDatabase(PostgresFixture server)
    {
        _server = server;
        _db = new SeededDatabase(server);
    }

    public string SuperuserConnectionString => _db.SuperuserConnectionString;

    public string ConnectionStringFor(string role) => _db.ConnectionStringFor(role);

    public async ValueTask InitializeAsync()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await _db.InitializeAsync();
        await ExecuteAsync(SuperuserConnectionString, await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "fixture-bootstrap.sql"), ct), ct);
        await ExecuteAsync(ConnectionStringFor("themis_migrator"), FixtureSchema.CreateSql + FixtureSchema.DocumentPermissionSql, ct);
        Result<int> seeded = await DocumentTypeSeeder.ApplyCatalogueAsync(ConnectionStringFor("themis_migrator"), new DocumentTypeCatalogue(ModuleTypes).All, TimeProvider.System.GetUtcNow(), WellKnownUsers.System, ct);
        Assert.True(seeded.IsSuccess, string.Join(" ", seeded.Errors.Select(error => error.Message)));
    }

    public ValueTask DisposeAsync() => _db.DisposeAsync();

    /// <summary>A host on this database that declares the types, with the contract behind <paramref name="hold"/> and what else the test registers.</summary>
    internal Task<PipelineTestHost> StartHostAsync(DocumentCallHold hold, Action<IServiceCollection>? configure = null) =>
        PipelineTestHost.StartAsync(_server, new NpgsqlConnectionStringBuilder(SuperuserConnectionString).Database, services =>
        {
            foreach (ModuleDocumentTypes types in ModuleTypes)
            {
                services.AddSingleton(types);
            }

            services.AddSingleton<ModuleDocuments>();
            services.AddSingleton<IModuleDocuments>(provider => new HoldingModuleDocuments(provider.GetRequiredService<ModuleDocuments>(), hold));
            configure?.Invoke(services);
        });

    /// <summary>Every document, extension row, event and number taken goes, and the company is Active again, so that a test counts only its own.</summary>
    internal Task ResetAsync(CancellationToken cancellationToken) => ExecuteAsync(SuperuserConnectionString,
        $"""
        BEGIN;
        SET LOCAL session_replication_role = replica;
        TRUNCATE kernel.idempotency_record, kernel.outbox_event, kernel.journal_line, kernel.journal_entry, kernel.inventory_entry, kernel.stock_balance, kernel.item_cost_state, kernel.document_line, kernel.inventory_adjustment, kernel.stock_status_change, kernel.manual_journal, kernel.document, fixture.receipt_claim, fixture.order_line_receipt;
        DELETE FROM kernel.audit_event WHERE command_name NOT LIKE 'SYSTEM.%';
        DELETE FROM kernel.number_series WHERE document_type = '{FixtureDocumentTypes.Order}';
        UPDATE kernel.company SET status = 'Active', version = 1 WHERE id = '{Milestone1OrganisationFixture.CompanyId}';
        COMMIT;
        """, cancellationToken);

    internal static async Task ExecuteAsync(string connectionString, string sql, CancellationToken cancellationToken)
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(connectionString, cancellationToken);
        await using NpgsqlCommand command = new(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

/// <summary>
/// The document contract's test seam (docs/development/test-seams.md): runs after a call of the contract returned, inside the command's
/// transaction, so a test can hold the command with exactly the locks taken so far.
/// </summary>
internal sealed class DocumentCallHold
{
    /// <summary>Called with the name of the contract's method that returned.</summary>
    public Func<string, CancellationToken, Task>? After { get; set; }

    public Task AfterAsync(string call, CancellationToken cancellationToken) => After?.Invoke(call, cancellationToken) ?? Task.CompletedTask;
}

/// <summary>The kernel's own implementation with <see cref="DocumentCallHold"/> after each call that writes or locks.</summary>
internal sealed class HoldingModuleDocuments : IModuleDocuments
{
    private readonly ModuleDocuments _inner;
    private readonly DocumentCallHold _hold;

    public HoldingModuleDocuments(ModuleDocuments inner, DocumentCallHold hold)
    {
        _inner = inner;
        _hold = hold;
    }

    public Task<Result<ModuleDocument>> CreateAsync(ICommandContext context, string documentType, string verb, ModuleDocumentHeader header, IReadOnlyList<ModuleDocumentLineInput> lines, IReadOnlyDictionary<string, FieldChange>? extensionChanges, CancellationToken cancellationToken) =>
        HeldAsync(nameof(CreateAsync), _inner.CreateAsync(context, documentType, verb, header, lines, extensionChanges, cancellationToken), cancellationToken);

    public Task<Result<ModuleDocument>> ReplaceDraftAsync(ICommandContext context, string documentType, Guid id, long expectedVersion, ModuleDocumentHeader header, IReadOnlyList<ModuleDocumentLineInput> lines, IReadOnlyDictionary<string, FieldChange>? extensionChanges, CancellationToken cancellationToken) =>
        HeldAsync(nameof(ReplaceDraftAsync), _inner.ReplaceDraftAsync(context, documentType, id, expectedVersion, header, lines, extensionChanges, cancellationToken), cancellationToken);

    public Task<Result<ModuleDocument>> TransitionAsync(ICommandContext context, string documentType, Guid id, string verb, long expectedVersion, IReadOnlyDictionary<string, FieldChange>? extensionChanges, CancellationToken cancellationToken) =>
        HeldAsync(nameof(TransitionAsync), _inner.TransitionAsync(context, documentType, id, verb, expectedVersion, extensionChanges, cancellationToken), cancellationToken);

    public Task<Result<ModuleDocument>> LockSourceAsync(ICommandContext context, string documentType, Guid id, IReadOnlyCollection<Guid> lineIds, CancellationToken cancellationToken) =>
        HeldAsync(nameof(LockSourceAsync), _inner.LockSourceAsync(context, documentType, id, lineIds, cancellationToken), cancellationToken);

    public Task<Result<ModuleDocument>> SystemTransitionAsync(ICommandContext context, Guid id, string verb, IReadOnlyDictionary<string, FieldChange>? extensionChanges, CancellationToken cancellationToken) =>
        HeldAsync(nameof(SystemTransitionAsync), _inner.SystemTransitionAsync(context, id, verb, extensionChanges, cancellationToken), cancellationToken);

    public Task<ModuleDocument?> FindAsync(IUnitOfWork unitOfWork, string documentType, Guid id, CancellationToken cancellationToken) =>
        _inner.FindAsync(unitOfWork, documentType, id, cancellationToken);

    private async Task<Result<ModuleDocument>> HeldAsync(string call, Task<Result<ModuleDocument>> running, CancellationToken cancellationToken)
    {
        Result<ModuleDocument> result = await running;
        await _hold.AfterAsync(call, cancellationToken);
        return result;
    }
}
