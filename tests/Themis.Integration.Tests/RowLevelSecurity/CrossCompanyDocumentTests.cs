using Microsoft.Extensions.DependencyInjection;
using Themis.Integration.Tests.MasterData;
using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;
using Themis.Integration.Tests.Posting;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Identity;
using Themis.Kernel.Primitives;

namespace Themis.Integration.Tests.RowLevelSecurity;

/// <summary>
/// Through the HTTP pipeline, one test per document type (milestone 2 step 13a, P13a-8, D-79): a scope resolver that wrongly
/// answers company A, standing in for a forgotten company filter, lets a user with A's permissions discard a document of
/// SE01. The discard handler loads the document by its id alone, so before step 13a it would have found and discarded it;
/// with the context narrowed to A the database hides the row and the handler answers its own 404. The same request with
/// the resolver answering SE01 discards the document, so the 404 comes from the context and nothing else.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class CrossCompanyDocumentTests : IAsyncLifetime
{
    private readonly PostgresFixture _db;
    private readonly WrongScope _wrong = new();
    private PipelineTestHost _host = null!;
    private StatusChangeTestData _changes = null!;
    private ManualJournalTestData _journals = null!;

    public CrossCompanyDocumentTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _db.TruncateAsync(Ct);
        _host = await PipelineTestHost.StartAsync(_db, configure: services =>
        {
            // Registered after the kernel's resolvers, so these are the ones the pipeline resolves.
            services.AddSingleton<IScopeResolver<DiscardInventoryAdjustment>>(new WrongCompanyResolver<DiscardInventoryAdjustment>(_wrong));
            services.AddSingleton<IScopeResolver<DiscardStockStatusChange>>(new WrongCompanyResolver<DiscardStockStatusChange>(_wrong));
            services.AddSingleton<IScopeResolver<DiscardManualJournal>>(new WrongCompanyResolver<DiscardManualJournal>(_wrong));
        });
        _changes = new StatusChangeTestData(_db, _host, Ct);
        _journals = new ManualJournalTestData(_db, _host, Ct);
        _wrong.Company = await CompanyAAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        await _db.TruncateAsync(CancellationToken.None);
    }

    [Fact]
    public async Task P13a_8_D_79_an_inventory_adjustment_of_SE01_is_not_found_by_a_request_narrowed_to_company_A()
    {
        Guid item = await _changes.Adjustments.ItemAsync("RLS-ADJ");
        Guid document = await _changes.Adjustments.DraftAsync("rls-adj", [ReversalTestData.Line(1, item, "5", "2.00")]);

        await AssertHiddenThenDiscardedAsync("/v1/kernel/inventory-adjustments", document, "adj");
    }

    [Fact]
    public async Task P13a_8_D_79_a_stock_status_change_of_SE01_is_not_found_by_a_request_narrowed_to_company_A()
    {
        (Guid item, _) = await _changes.StockedItemAsync("RLS-SSC");
        Guid document = await _changes.DraftAsync("rls-ssc", StatusChangeTestData.Move(1, item, "2"));

        await AssertHiddenThenDiscardedAsync(StatusChangeTestData.Changes, document, "ssc");
    }

    [Fact]
    public async Task P13a_8_D_79_a_manual_journal_of_SE01_is_not_found_by_a_request_narrowed_to_company_A()
    {
        (Guid debit, Guid credit) = await _journals.AccountsAsync();
        Guid document = await _journals.DraftAsync("rls-mj", ManualJournalTestData.Pair(debit, credit));

        await AssertHiddenThenDiscardedAsync(ManualJournalTestData.Journals, document, "mj");
    }

    private async Task AssertHiddenThenDiscardedAsync(string route, Guid document, string key)
    {
        string before = await RowAsync(document);

        CommandReply hidden = await _host.PostAsync($"{route}/{document}/discard", null, $"rls-{key}-hidden", ifMatch: "\"1\"", subject: TestUsers.ClerkSubject, cancellationToken: Ct);

        Assert.True(hidden.Status == 404, hidden.Body);
        Assert.Equal(before, await RowAsync(document));

        Guid companyA = _wrong.Company!.Value;
        _wrong.Company = LifecycleTestData.Se01;
        CommandReply discarded = await _host.PostAsync($"{route}/{document}/discard", null, $"rls-{key}-own", ifMatch: "\"1\"", subject: TestUsers.ClerkSubject, cancellationToken: Ct);
        _wrong.Company = companyA;

        Assert.True(discarded.Status == 200, discarded.Body);
        Assert.Equal("Discarded", await _host.ScalarAsync("SELECT status FROM kernel.document WHERE id = @id", Ct, ("id", document)));
    }

    private async Task<string> RowAsync(Guid document) =>
        (string)(await _host.ScalarAsync("SELECT to_jsonb(d)::text FROM kernel.document d WHERE id = @id", Ct, ("id", document)))!;

    /// <summary>Company A, with the clerk's inventory preparer and journal preparer roles there, so the access check for A grants every discard.</summary>
    private async Task<Guid> CompanyAAsync()
    {
        Guid company = await AccountTestData.CreateCompanyAsync(_host, "RLSA", "556000-0013", chart: null, Ct);
        string system = WellKnownUsers.System.Value.ToString();
        foreach (Guid role in new[] { Milestone1IdentityFixture.PreparerRoleId, Milestone1IdentityFixture.JournalPreparerRoleId })
        {
            await _db.ExecuteAsMigratorAsync(
                "INSERT INTO kernel.role_assignment (id, user_id, role_id, company_id, site_id, valid_from, valid_to, assigned_by, created_at, created_by, updated_at, updated_by) " +
                $"VALUES ('{Guid.NewGuid()}', '{Milestone1IdentityFixture.ClerkId}', '{role}', '{company}', NULL, '2026-01-01', NULL, '{system}', now(), '{system}', now(), '{system}')", Ct);
        }

        return company;
    }

    private sealed class WrongScope
    {
        public Guid? Company { get; set; }
    }

    private sealed class WrongCompanyResolver<TRequest> : IScopeResolver<TRequest>
    {
        private readonly WrongScope _scope;

        public WrongCompanyResolver(WrongScope scope)
        {
            _scope = scope;
        }

        public Task<Result<RequestScope>> ResolveAsync(TRequest request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) =>
            Task.FromResult<Result<RequestScope>>(RequestScope.ForCompany(_scope.Company!.Value));
    }
}
