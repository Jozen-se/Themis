using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Contracts.MasterData;

/// <summary>Phase 0 Specification, ExchangeRate: documents take a Daily rate only (R-MON-03); a Manual one is recorded and never looked up.</summary>
public enum ExchangeRateType
{
    Daily,
    Manual,
}

/// <summary>
/// EXCHANGE_RATE.CREATE (milestone 3 step 2, P32-3, D-86): 1 from_currency = rate x to_currency on a date. Both currencies exist
/// and differ, the rate is above zero and unique for its pair, date and type (R-MD-05, 422 also under a race, RR-45). The date
/// may lie in the future and any pair is accepted. Installation scope and Normal.
/// </summary>
[CommandRules("D-86", "R-MD-05", "RR-45", "R-MON-01")]
[CommandAudits("ExchangeRate")]
[CommandEvents("EXCHANGE_RATE_CREATED")]
[CommandErrors("from_currency_required", "to_currency_required", "currencies_equal", "rate_date_required", "date_out_of_range", "rate_required", "rate_not_positive", "value_out_of_range", "rate_type_required", "source_too_long", "from_currency_unknown", "to_currency_unknown", "exchange_rate_duplicate")]
[Command("EXCHANGE_RATE.CREATE")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record CreateExchangeRate(
    CurrencyCode FromCurrency,
    CurrencyCode ToCurrency,
    [property: RequiredMember] BusinessDate? RateDate,
    [property: RequiredMember] decimal? Rate,
    [property: RequiredMember] ExchangeRateType? RateType,
    string? Source = null) : ICommand<ExchangeRateView>, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>
/// EXCHANGE_RATE.UPDATE (P32-3, D-86): the rate and the source on the current version (R-API-02); a source left out is cleared.
/// The pair, the date and the type are fixed from creation: a request carrying one is invalid input (400,
/// exchange_rate_key_fixed). Nothing guards a rate that a document has used: the document keeps the rate it stored (R-MON-03).
/// </summary>
[CommandRules("D-86", "R-API-02", "R-MON-01")]
[CommandAudits("ExchangeRate")]
[CommandEvents("EXCHANGE_RATE_UPDATED")]
[CommandErrors("exchange_rate_key_fixed", "rate_required", "rate_not_positive", "value_out_of_range", "source_too_long", "exchange_rate_not_found", "version_stale")]
[Command("EXCHANGE_RATE.UPDATE")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record UpdateExchangeRate(
    Guid Id,
    [property: RequiredMember] decimal? Rate,
    long ExpectedVersion,
    string? Source = null,
    CurrencyCode? FromCurrency = null,
    CurrencyCode? ToCurrency = null,
    BusinessDate? RateDate = null,
    ExchangeRateType? RateType = null) : ICommand<ExchangeRateView>, IVersionedCommand, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>An exchange rate as the commands and queries return it (Specification, ExchangeRate).</summary>
public sealed record ExchangeRateView(
    Guid Id,
    CurrencyCode FromCurrency,
    CurrencyCode ToCurrency,
    BusinessDate RateDate,
    Rate Rate,
    ExchangeRateType RateType,
    string? Source,
    long Version) : IVersionedResult;

/// <summary>One page of exchange rates; <see cref="Next"/> is the value of after for the page that follows, null on the last one.</summary>
public sealed record ExchangeRatePage(IReadOnlyList<ExchangeRateView> Items, Guid? Next);

/// <summary>GET /v1/kernel/exchange-rates/{id} (EXCHANGE_RATE.READ): installation scope; a missing rate is 404.</summary>
[Query("EXCHANGE_RATE.READ")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record GetExchangeRate(Guid Id) : IQuery<ExchangeRateView>, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>
/// GET /v1/kernel/exchange-rates (EXCHANGE_RATE.READ): in pages ordered by id, which is the order of entry, as the user list;
/// each filter that is given narrows it, both dates inclusive.
/// </summary>
[Query("EXCHANGE_RATE.READ")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record ListExchangeRates(
    CurrencyCode? FromCurrency = null,
    CurrencyCode? ToCurrency = null,
    ExchangeRateType? RateType = null,
    BusinessDate? DateFrom = null,
    BusinessDate? DateTo = null,
    Guid? After = null,
    int? Limit = null) : IQuery<ExchangeRatePage>, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>The page sizes of the exchange rate list, those of the user list.</summary>
public static class ExchangeRatePaging
{
    public const int DefaultLimit = 100;
    public const int MaxLimit = 200;
}

/// <summary>The exchange rate routes (P32-8; Build Brief, API conventions).</summary>
public static class ExchangeRateRoutes
{
    public const string All = "/v1/kernel/exchange-rates";
    public const string One = "/v1/kernel/exchange-rates/{id}";
    public const string Update = "/v1/kernel/exchange-rates/{id}/update";

    /// <summary>The command routes the composition root maps through the kernel pipeline.</summary>
    public static IReadOnlyList<ICommandRoute> Commands { get; } =
    [
        new CommandRoute<CreateExchangeRate, ExchangeRateView>(All),
        new CommandRoute<UpdateExchangeRate, ExchangeRateView>(Update),
    ];
}

/// <summary>The rate a document uses: the rate, the date it is of, and whether that date is before the one asked for (R-MON-03).</summary>
internal sealed record ExchangeRateUse(Rate Rate, BusinessDate RateDate, bool IsOlder);

/// <summary>
/// The one rule for the exchange rate of a document (R-MON-03, D-81, D-82, D-86; purchasing part 1, section 8; P32-5), implemented in
/// Themis.Kernel.MasterData on the caller's unit of work. Internal on purpose: a module cannot call it, because a module never
/// passes a rate (P32-5). Nothing calls it yet; the first caller is the posting of the goods receipt, milestone 3 step 7.
/// </summary>
internal interface IExchangeRateLookup
{
    /// <summary>
    /// The rate from the currency to the company's base currency on the date: 1 when they are the same; else the Daily rate of
    /// that date; else the latest earlier Daily rate no more days old than document.exchange_rate_max_age_days, the value in force
    /// now at the company, then the installation; else 422 exchange_rate_missing. Never a Manual rate, an inverse or a rate
    /// through a third currency. It writes nothing: the caller records an older rate in its audit event.
    /// </summary>
    Task<Result<ExchangeRateUse>> FindAsync(IUnitOfWork unitOfWork, Guid companyId, CurrencyCode fromCurrency, BusinessDate rateDate, CancellationToken cancellationToken);
}
