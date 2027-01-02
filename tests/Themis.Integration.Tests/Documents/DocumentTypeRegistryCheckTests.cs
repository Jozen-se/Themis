using Npgsql;
using Themis.FixtureModule.Contracts;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Documents;
using Themis.Kernel.Persistence.UnitOfWork;

namespace Themis.Integration.Tests.Documents;

/// <summary>
/// The comparison of a host's document types with the registry (C-17, P31-6), run as themis_app on real databases: one the migrator wrote, one
/// that differs, one never migrated and one that does not answer. What the host does with the result is in Themis.Kernel.Tests, DocumentTypeStartupTests.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class DocumentTypeRegistryCheckTests : IClassFixture<ModuleDocumentsDatabase>
{
    private readonly PostgresFixture _server;
    private readonly ModuleDocumentsDatabase _db;

    public DocumentTypeRegistryCheckTests(PostgresFixture server, ModuleDocumentsDatabase db)
    {
        _server = server;
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task C_17_P31_6_the_registry_the_migrator_wrote_agrees_also_with_a_host_that_declares_less()
    {
        string app = _db.ConnectionStringFor("themis_app");
        Assert.True((await CompareAsync(app, ModuleDocumentsDatabase.ModuleTypes)).Agrees);
        Assert.True((await CompareAsync(app)).Agrees);
    }

    [Fact]
    public async Task C_17_P31_6_a_type_status_or_transition_the_registry_lacks_or_holds_differently_is_named()
    {
        // The shared database holds the kernel's and the purchasing types only.
        DocumentTypeRegistryResult lacking = await CompareAsync(_server.ConnectionStringFor("themis_app"), ModuleDocumentsDatabase.ModuleTypes);
        Assert.Equal((true, false), (lacking.Reached, lacking.Agrees));
        Assert.Equal(ModuleDocumentsDatabase.ModuleTypes.SelectMany(module => module.Types).Sum(type => 1 + type.Statuses.Count + type.Transitions.Count), lacking.Differences.Count);
        Assert.Contains("transition FIXTURE_RECEIPT CREATE_FROM_ORDER from no status to Draft (FIXTURE_RECEIPT_CREATED)", lacking.Differences);

        DocumentTypeDefinition order = FixtureDocumentTypes.All[0];
        DocumentTypeDefinition changed = order with
        {
            Gapless = !order.Gapless,
            Statuses = [.. order.Statuses, DocumentStatusCode.From("Closed")],
            Transitions = [.. order.Transitions, new DocumentTransition("CLOSE", FixtureDocumentTypes.Received, DocumentStatusCode.From("Closed"), "FIXTURE_ORDER_CLOSED")],
        };
        DocumentTypeRegistryResult different = await CompareAsync(_db.ConnectionStringFor("themis_app"), new ModuleDocumentTypes([changed]));
        Assert.Equal(
            ["type FIXTURE_ORDER (OnCreate, gapless true, inventory false, general ledger false, party role none, movements none)", "status FIXTURE_ORDER Closed", "transition FIXTURE_ORDER CLOSE from Received to Closed (FIXTURE_ORDER_CLOSED)"],
            different.Differences);
    }

    [Fact]
    public async Task S6_3_C_17_movement_types_the_registry_holds_differently_are_named_also_when_the_rest_of_the_type_agrees()
    {
        DocumentTypeDefinition receipt = FixtureDocumentTypes.All.Single(type => type.Code == FixtureDocumentTypes.GoodsReceipt);

        DocumentTypeRegistryResult different = await CompareAsync(_db.ConnectionStringFor("themis_app"), new ModuleDocumentTypes([receipt with { MovementTypes = [] }]));

        Assert.Equal(["type FIXTURE_GOODS_RECEIPT (OnPost, gapless false, inventory true, general ledger true, party role Supplier, movements none)"], different.Differences);
    }

    [Fact]
    public async Task C_17_P31_6_a_database_never_migrated_holds_no_registry_and_one_that_does_not_answer_is_not_reached()
    {
        string empty = await _server.CreateEmptyDatabaseAsync(Ct);
        try
        {
            DocumentTypeRegistryResult result = await CompareAsync(new NpgsqlConnectionStringBuilder(empty) { Username = "themis_app", Password = PostgresFixture.TestRolePassword }.ConnectionString);
            Assert.Equal((true, false), (result.Reached, result.Agrees));
            Assert.Contains("the registry cannot be read", Assert.Single(result.Differences), StringComparison.Ordinal);
        }
        finally
        {
            await _server.DropDatabaseAsync(empty, CancellationToken.None);
        }

        NpgsqlConnectionStringBuilder app = new(_db.ConnectionStringFor("themis_app"));
        foreach (string unreachable in new[]
        {
            new NpgsqlConnectionStringBuilder(app.ConnectionString) { Port = 1, Timeout = 5 }.ConnectionString,
            new NpgsqlConnectionStringBuilder(app.ConnectionString) { Database = "themis_no_such_database" }.ConnectionString,
            new NpgsqlConnectionStringBuilder(app.ConnectionString) { Password = "wrong", Username = "themis_no_such_role" }.ConnectionString,
        })
        {
            DocumentTypeRegistryResult result = await CompareAsync(unreachable);
            Assert.Equal((false, false), (result.Reached, result.Agrees));
            Assert.NotNull(result.Failure);
        }
    }

    private static async Task<DocumentTypeRegistryResult> CompareAsync(string connectionString, params ModuleDocumentTypes[] modules)
    {
        await using NpgsqlDataSource dataSource = NpgsqlDataSource.Create(connectionString);
        return await new DocumentTypeRegistryCheck(new DocumentTypeCatalogue(modules), new UnitOfWorkFactory(dataSource)).CompareAsync(Ct);
    }
}
