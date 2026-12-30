using Themis.Kernel.Contracts.MasterData;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Settings;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.MasterData;

/// <summary>The rate lookup of <see cref="IExchangeRateLookup"/> (R-MON-03, P32-5): reads only, takes no lock, and hands the connection back as themis_app (RR-62).</summary>
internal sealed class ExchangeRateLookup : IExchangeRateLookup
{
    public const string Missing = "exchange_rate_missing";

    private readonly IOrganisationReader _organisation;
    private readonly ISettingsReader _settings;

    public ExchangeRateLookup(IOrganisationReader organisation, ISettingsReader settings)
    {
        _organisation = organisation;
        _settings = settings;
    }

    public Task<Result<ExchangeRateUse>> FindAsync(IUnitOfWork unitOfWork, Guid companyId, CurrencyCode fromCurrency, BusinessDate rateDate, CancellationToken cancellationToken) =>
        FindCoreAsync(unitOfWork, companyId, fromCurrency, rateDate, cancellationToken).ThenResetRoleAsync(unitOfWork, cancellationToken);

    private async Task<Result<ExchangeRateUse>> FindCoreAsync(IUnitOfWork unitOfWork, Guid companyId, CurrencyCode fromCurrency, BusinessDate rateDate, CancellationToken cancellationToken)
    {
        CompanyInfo company = await _organisation.GetCompanyAsync(unitOfWork, companyId, cancellationToken)
            ?? throw new InvalidOperationException($"Company {companyId} does not exist; the caller holds its row.");
        if (fromCurrency == company.BaseCurrency)
        {
            return new ExchangeRateUse(Rate.One, rateDate, IsOlder: false);
        }

        int maxAgeDays = await _settings.GetIntegerAsync(unitOfWork, SettingKeys.DocumentExchangeRateMaxAgeDays, SettingTarget.ForCompany(companyId), cancellationToken);
        ExchangeRateView? found = await ExchangeRateStore.LatestDailyAsync(unitOfWork, fromCurrency, company.BaseCurrency, rateDate.AddDays(-maxAgeDays), rateDate, cancellationToken);
        return found is null
            ? Error.Rule("R-MON-03", Missing, $"No Daily exchange rate from {fromCurrency} to {company.BaseCurrency} on {rateDate} or up to {maxAgeDays} days before it.")
            : new ExchangeRateUse(found.Rate, found.RateDate, IsOlder: found.RateDate < rateDate);
    }
}
