using Microsoft.Extensions.DependencyInjection;
using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Documents;
using Themis.Kernel.Organisation;
using Themis.Kernel.Posting;
using Themis.Kernel.Primitives;

namespace Themis.Integration.Tests.RowLevelSecurity;

/// <summary>
/// The query side of <see cref="CrossCompanyDocumentTests"/> (second retest, F2-1; D-79): the dispatcher narrows a query to the company
/// its scope resolver answered, as it does a command. The resolver here wrongly answers company A for a record of SE01, and the caller holds
/// the permission in both. Each of the three handlers reads its record by the id alone, so only the database's context hides it. The same
/// request with the resolver answering SE01 finds the record, so the 404 comes from the context and nothing else. A warehouse would prove
/// nothing: its table is readable in every company's context (D-79).
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class CrossCompanyQueryTests : IAsyncLifetime
{
    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;
    private Guid _companyA;
    private Guid _answer;

    public CrossCompanyQueryTests(PostgresFixture db)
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
            services.AddSingleton<IScopeResolver<GetFiscalYear>>(new AnsweringResolver<GetFiscalYear>(() => _answer));
            services.AddSingleton<IScopeResolver<GetNumberSeries>>(new AnsweringResolver<GetNumberSeries>(() => _answer));
            services.AddSingleton<IScopeResolver<GetPostingProfileRule>>(new AnsweringResolver<GetPostingProfileRule>(() => _answer));
        });
        // The organisation administrator, who sends the requests below, gets the same role in company A.
        _companyA = await AccountTestData.CreateCompanyAsync(_host, "RLSQ", "556000-0013", chart: null, Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        await _db.TruncateAsync(CancellationToken.None);
    }

    [Fact]
    public Task D_79_a_fiscal_year_of_SE01_is_not_found_by_a_query_narrowed_to_company_A() =>
        AssertHiddenThenFoundAsync("/v1/kernel/fiscal-years", Milestone1OrganisationFixture.FiscalYearId, "fiscal_year_not_found");

    [Fact]
    public Task D_79_a_number_series_of_SE01_is_not_found_by_a_query_narrowed_to_company_A() =>
        AssertHiddenThenFoundAsync("/v1/kernel/number-series", Milestone1NumberSeriesFixture.JournalEntrySeriesId, "number_series_not_found");

    [Fact]
    public Task D_79_a_posting_profile_rule_of_SE01_is_not_found_by_a_query_narrowed_to_company_A() =>
        AssertHiddenThenFoundAsync("/v1/kernel/posting-profile-rules", Milestone1GeneralLedgerFixture.InventoryRuleId, "posting_rule_not_found");

    private async Task AssertHiddenThenFoundAsync(string route, Guid id, string notFound)
    {
        _answer = _companyA;
        CommandReply hidden = await _host.GetAsync($"{route}/{id}", cancellationToken: Ct);
        Assert.True((hidden.Status, hidden.Code) == (404, notFound), hidden.Body);

        _answer = Milestone1OrganisationFixture.CompanyId;
        CommandReply found = await _host.GetAsync($"{route}/{id}", cancellationToken: Ct);
        Assert.True(found.Status == 200, found.Body);
        Assert.Equal(id, found.Json!["id"]!.GetValue<Guid>());
    }

    private sealed class AnsweringResolver<TRequest>(Func<Guid> company) : IScopeResolver<TRequest>
    {
        public Task<Result<RequestScope>> ResolveAsync(TRequest request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) =>
            Task.FromResult<Result<RequestScope>>(RequestScope.ForCompany(company()));
    }
}
