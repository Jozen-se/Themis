using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.MasterData;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Organisation;
using Themis.Kernel.Persistence.UnitOfWork;
using Themis.Kernel.Primitives;

namespace Themis.Integration.Tests.MasterData;

/// <summary>
/// The exchange rate lookup (milestone 3 step 2, P32-5; R-MON-03, D-81, D-82, D-86), called as the service it is on a unit of work
/// of its own. No command and no document calls it yet, so these tests say what the service answers and nothing about a document.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class ExchangeRateLookupTests : IAsyncLifetime
{
    private const string Key = "document.exchange_rate_max_age_days";
    private static readonly Guid Company = Milestone1OrganisationFixture.CompanyId;
    private static readonly CurrencyCode Eur = CurrencyCode.From("EUR");
    private static readonly CurrencyCode Sek = CurrencyCode.From("SEK");

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;
    private int _sequence;

    public ExchangeRateLookupTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _db.TruncateAsync(Ct);
        _host = await PipelineTestHost.StartAsync(_db);
    }

    public async ValueTask DisposeAsync()
    {
        await _db.TruncateAsync(CancellationToken.None);
        await _host.DisposeAsync();
    }

    private async Task RateAsync(string date, string rate, string type = "Daily", string from = "EUR", string to = "SEK")
    {
        CommandReply reply = await _host.PostAsync("/v1/kernel/exchange-rates", new { fromCurrency = from, toCurrency = to, rateDate = date, rate, rateType = type }, $"erl-rate-{++_sequence}", cancellationToken: Ct);
        Assert.True(reply.Status == 200, reply.Body);
    }

    private async Task MaxAgeAsync(string level, int days)
    {
        CommandReply reply = await _host.PostAsync("/v1/kernel/settings/set", new { key = Key, level, companyId = level == "Company" ? Company : (Guid?)null, value = days.ToString(System.Globalization.CultureInfo.InvariantCulture) }, $"erl-set-{++_sequence}", ifMatch: "\"0\"", cancellationToken: Ct);
        Assert.True(reply.Status == 200, reply.Body);
    }

    private async Task<Result<ExchangeRateUse>> FindAsync(string date, CurrencyCode? from = null)
    {
        await using AsyncServiceScope scope = _host.Services.CreateAsyncScope();
        await using NpgsqlDataSource dataSource = NpgsqlDataSource.Create(_db.ConnectionStringFor("themis_app"));
        await using NpgsqlUnitOfWork unitOfWork = await NpgsqlUnitOfWork.BeginAsync(dataSource, Ct, installationContext: true);
        // In the context of the one company (D-79), as the first caller will run: the posting of the goods receipt.
        await unitOfWork.NarrowAsync(RequestScope.ForCompany(Company), Ct);
        Result<ExchangeRateUse> result = await scope.ServiceProvider.GetRequiredService<IExchangeRateLookup>().FindAsync(unitOfWork, Company, from ?? Eur, BusinessDate.Parse(date), Ct);
        // RR-62: found or refused, the connection comes back as themis_app.
        Assert.Equal("themis_app", await RoleProbeRoutes.CurrentUserAsync(unitOfWork, Ct));
        return result;
    }

    private static void AssertRate(Result<ExchangeRateUse> result, string rate, string date, bool isOlder)
    {
        Assert.True(result.IsSuccess);
        Assert.Equal((rate, date, isOlder), (result.Value.Rate.ToString(), result.Value.RateDate.ToString(), result.Value.IsOlder));
    }

    private static void AssertMissing(Result<ExchangeRateUse> result)
    {
        Error error = Assert.Single(result.Errors);
        Assert.Equal(("R-MON-03", "exchange_rate_missing", ErrorKind.RuleViolation), (error.RuleId, error.Code, error.Kind));
    }

    [Fact]
    public async Task R_MON_03_P32_5_the_companys_own_currency_is_rate_1_on_the_date_asked_for_without_any_stored_rate() =>
        AssertRate(await FindAsync("2026-06-15", Sek), "1", "2026-06-15", isOlder: false);

    [Fact]
    public async Task R_MON_03_P32_5_the_Daily_rate_of_the_date_itself_is_used_exactly_also_when_an_older_one_is_allowed()
    {
        await RateAsync("2026-06-14", "11.1");
        await RateAsync("2026-06-15", "11.2345678901");
        await RateAsync("2026-06-16", "11.3");

        AssertRate(await FindAsync("2026-06-15"), "11.2345678901", "2026-06-15", isOlder: false);
        await MaxAgeAsync("Installation", 7);
        AssertRate(await FindAsync("2026-06-15"), "11.2345678901", "2026-06-15", isOlder: false);
    }

    [Fact]
    public async Task R_MON_03_D_82_by_default_a_rate_of_the_day_before_or_the_day_after_is_not_used()
    {
        await RateAsync("2026-06-14", "11.1");
        await RateAsync("2026-06-16", "11.3");

        AssertMissing(await FindAsync("2026-06-15"));
    }

    [Theory]
    [InlineData("Installation")]
    [InlineData("Company")]
    public async Task R_MON_03_D_82_the_latest_earlier_rate_is_used_up_to_the_settings_days_and_marked_older_and_not_one_day_more(string level)
    {
        await MaxAgeAsync(level, 3);
        await RateAsync("2026-06-10", "11.0");
        await RateAsync("2026-06-12", "11.2");

        AssertRate(await FindAsync("2026-06-13"), "11.2", "2026-06-12", isOlder: true);
        AssertRate(await FindAsync("2026-06-15"), "11.2", "2026-06-12", isOlder: true);
        AssertMissing(await FindAsync("2026-06-16"));
    }

    [Fact]
    public async Task R_MON_03_D_82_the_companys_value_wins_over_the_installations_in_both_directions()
    {
        await RateAsync("2026-06-12", "11.2");
        await MaxAgeAsync("Installation", 7);
        AssertRate(await FindAsync("2026-06-15"), "11.2", "2026-06-12", isOlder: true);

        await MaxAgeAsync("Company", 2);
        AssertMissing(await FindAsync("2026-06-15"));
        AssertRate(await FindAsync("2026-06-14"), "11.2", "2026-06-12", isOlder: true);
    }

    [Fact]
    public async Task R_MON_03_P32_5_a_Manual_rate_and_the_inverse_pair_are_never_used()
    {
        await MaxAgeAsync("Installation", 7);
        await RateAsync("2026-06-15", "99", "Manual");
        await RateAsync("2026-06-15", "0.09", from: "SEK", to: "EUR");

        AssertMissing(await FindAsync("2026-06-15"));

        // An older Daily rate is taken before the Manual one of the day.
        await RateAsync("2026-06-14", "11.1");
        AssertRate(await FindAsync("2026-06-15"), "11.1", "2026-06-14", isOlder: true);
    }

    [Fact]
    public async Task R_MON_03_P32_5_no_rate_through_a_third_currency_is_made()
    {
        await _db.ExecuteAsMigratorAsync("INSERT INTO kernel.currency (id, code, name, minor_units, created_at, created_by, updated_at, updated_by) SELECT gen_random_uuid(), 'NOK', 'Norwegian krone', 2, created_at, created_by, updated_at, updated_by FROM kernel.currency WHERE code = 'SEK'", Ct);
        try
        {
            await RateAsync("2026-06-15", "0.085", from: "NOK", to: "EUR");
            await RateAsync("2026-06-15", "11.2");

            AssertMissing(await FindAsync("2026-06-15", CurrencyCode.From("NOK")));
        }
        finally
        {
            await _db.CleanupAsync("DELETE FROM kernel.exchange_rate; DELETE FROM kernel.currency WHERE code = 'NOK'", CancellationToken.None);
        }
    }
}
