using System.Data.Common;
using System.Globalization;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.MasterData;
using Themis.Kernel.Contracts.Messaging;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.MasterData;

/// <summary>The codes, checks and audit fields of the exchange rate commands (milestone 3 step 2, P32-3, D-86).</summary>
internal static class ExchangeRates
{
    public const string AggregateType = "EXCHANGE_RATE";
    public const string Entity = "ExchangeRate";
    public const string Duplicate = "exchange_rate_duplicate";
    public const string NotFound = "exchange_rate_not_found";
    public const string KeyFixed = "exchange_rate_key_fixed";
    public const string KeyIndex = "ux_exchange_rate_pair_date_type";
    public const int SourceMaxLength = 100;

    public static Dictionary<string, string> Field(string name) => new(StringComparer.Ordinal) { ["field"] = name };

    /// <summary>A source is stored trimmed, and an empty one as none.</summary>
    public static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>R-AUD-01: the fields that changed; a new rate records every field it has.</summary>
    public static Dictionary<string, FieldChange> Changes(ExchangeRateView? before, ExchangeRateView after)
    {
        Dictionary<string, FieldChange> changes = new(StringComparer.Ordinal);
        Add(changes, "fromCurrency", before?.FromCurrency.Value, after.FromCurrency.Value);
        Add(changes, "toCurrency", before?.ToCurrency.Value, after.ToCurrency.Value);
        Add(changes, "rateDate", before?.RateDate.ToString(), after.RateDate.ToString());
        Add(changes, "rate", before?.Rate.ToString(), after.Rate.ToString());
        Add(changes, "rateType", before?.RateType.ToString(), after.RateType.ToString());
        Add(changes, "source", before?.Source, after.Source);
        Add(changes, "version", before?.Version.ToString(CultureInfo.InvariantCulture), after.Version.ToString(CultureInfo.InvariantCulture));
        return changes;
    }

    /// <summary>The checks EXCHANGE_RATE.CREATE and UPDATE share: a rate above zero that numeric(20,10) holds exactly (P32-1), and the source.</summary>
    public static IEnumerable<Error> Attributes(decimal? rate, string? source)
    {
        if (rate is not { } value)
        {
            yield return Error.Validation("rate_required", "An exchange rate has a rate.", details: Field("rate"));
        }
        else if (value <= 0)
        {
            yield return Error.Validation("rate_not_positive", "An exchange rate is above zero.", details: Field("rate"));
        }
        else
        {
            foreach (Error error in Rate.Create(value, "rate").Errors)
            {
                yield return error;
            }
        }

        if (Text(source)?.Length > SourceMaxLength)
        {
            yield return Error.Validation("source_too_long", $"A source holds at most {SourceMaxLength} characters.", details: Field("source"));
        }
    }

    private static void Add(Dictionary<string, FieldChange> changes, string field, string? before, string? after)
    {
        if (!string.Equals(before, after, StringComparison.Ordinal))
        {
            changes[field] = new FieldChange(before, after);
        }
    }
}

/// <summary>
/// EXCHANGE_RATE.CREATE (P32-3): both currencies exist (400) and the rate is the only one of its pair, date and type (R-MD-05, 422;
/// the unique index ux_exchange_rate_pair_date_type catches a race, RR-45). One audit event and one EXCHANGE_RATE_CREATED event
/// with no company, an installation-scope aggregate (D-50).
/// </summary>
internal sealed class CreateExchangeRateHandler : ICommandHandler<CreateExchangeRate, ExchangeRateView>
{
    private readonly IItemCreateSeam _seam;

    public CreateExchangeRateHandler(IItemCreateSeam seam)
    {
        _seam = seam;
    }

    public async Task<Result<ExchangeRateView>> HandleAsync(CreateExchangeRate command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;
        if (!await ExchangeRateStore.CurrencyExistsAsync(unitOfWork, command.FromCurrency, cancellationToken))
        {
            return Error.Validation("from_currency_unknown", $"Currency {command.FromCurrency} is not a currency.", details: ExchangeRates.Field("fromCurrency"));
        }

        if (!await ExchangeRateStore.CurrencyExistsAsync(unitOfWork, command.ToCurrency, cancellationToken))
        {
            return Error.Validation("to_currency_unknown", $"Currency {command.ToCurrency} is not a currency.", details: ExchangeRates.Field("toCurrency"));
        }

        ExchangeRateView rate = new(EntityId.New(), command.FromCurrency, command.ToCurrency, command.RateDate!.Value, Rate.From(command.Rate!.Value), command.RateType!.Value, ExchangeRates.Text(command.Source), Version: 1);

        // R-MD-05: two creates racing past this check meet ux_exchange_rate_pair_date_type (RR-45).
        if (await ExchangeRateStore.ExistsAsync(unitOfWork, rate, cancellationToken))
        {
            return Error.Rule("R-MD-05", ExchangeRates.Duplicate, $"A {rate.RateType} rate from {rate.FromCurrency} to {rate.ToCurrency} on {rate.RateDate} already exists.");
        }

        await _seam.AfterDuplicateCheckAsync(Code.From($"{rate.FromCurrency}-{rate.ToCurrency}"), cancellationToken);

        await ExchangeRateStore.InsertAsync(unitOfWork, rate, context.Now, context.Principal.UserId, cancellationToken);
        context.Audit.Record(ExchangeRates.Entity, rate.Id, ExchangeRates.Changes(null, rate));
        context.Outbox.Publish(EventNames.Generated(ExchangeRates.AggregateType, "CREATE"), EventNames.DefaultSchemaVersion, ExchangeRates.AggregateType, rate.Id, companyId: null, rate);
        return rate;
    }
}

/// <summary>EXCHANGE_RATE.UPDATE (P32-3): the rate and the source by the versioned update of the row (R-API-02, lock class 1), with before and after in the audit event.</summary>
internal sealed class UpdateExchangeRateHandler : ICommandHandler<UpdateExchangeRate, ExchangeRateView>
{
    public async Task<Result<ExchangeRateView>> HandleAsync(UpdateExchangeRate command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;
        ExchangeRateView? before = await ExchangeRateStore.FindAsync(unitOfWork, command.Id, cancellationToken);
        if (before is null)
        {
            return Error.NotFound(ExchangeRates.NotFound, $"Exchange rate {command.Id} does not exist.");
        }

        if (before.Version != command.ExpectedVersion)
        {
            return Error.PreconditionFailed("version_stale", $"Exchange rate {command.Id} is at version {before.Version}, not {command.ExpectedVersion}.");
        }

        ExchangeRateView after = before with { Rate = Rate.From(command.Rate!.Value), Source = ExchangeRates.Text(command.Source), Version = before.Version + 1 };
        if (await ExchangeRateStore.UpdateAsync(unitOfWork, after, command.ExpectedVersion, context.Now, context.Principal.UserId, cancellationToken) != 1)
        {
            return Error.PreconditionFailed("version_stale", $"Exchange rate {command.Id} changed since version {command.ExpectedVersion} was read.");
        }

        context.Audit.Record(ExchangeRates.Entity, after.Id, ExchangeRates.Changes(before, after));
        context.Outbox.Publish(EventNames.Generated(ExchangeRates.AggregateType, "UPDATE"), EventNames.DefaultSchemaVersion, ExchangeRates.AggregateType, after.Id, companyId: null, after);
        return after;
    }
}

/// <summary>Shape checks before the transaction (RR-51, R-API-05, D-77).</summary>
internal sealed class CreateExchangeRateValidator : ICommandValidator<CreateExchangeRate>
{
    public IEnumerable<Error> Validate(CreateExchangeRate command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.FromCurrency.Value is null)
        {
            yield return Error.Validation("from_currency_required", "An exchange rate has a currency it converts from.", details: ExchangeRates.Field("fromCurrency"));
        }

        if (command.ToCurrency.Value is null)
        {
            yield return Error.Validation("to_currency_required", "An exchange rate has a currency it converts to.", details: ExchangeRates.Field("toCurrency"));
        }
        else if (command.FromCurrency == command.ToCurrency)
        {
            yield return Error.Validation("currencies_equal", "The two currencies of an exchange rate differ.", details: ExchangeRates.Field("toCurrency"));
        }

        if (command.RateDate is null)
        {
            yield return Error.Validation("rate_date_required", "An exchange rate has a date.", details: ExchangeRates.Field("rateDate"));
        }

        foreach (Error error in BusinessDateRange.Check(("rateDate", command.RateDate)))
        {
            yield return error;
        }

        if (command.RateType is null)
        {
            yield return Error.Validation("rate_type_required", "The rate type (Daily or Manual) is required.", details: ExchangeRates.Field("rateType"));
        }

        foreach (Error error in ExchangeRates.Attributes(command.Rate, command.Source))
        {
            yield return error;
        }
    }
}

/// <summary>P32-3: the pair, the date and the type are fixed from creation, so a request carrying one is invalid input (400, exchange_rate_key_fixed).</summary>
internal sealed class UpdateExchangeRateValidator : ICommandValidator<UpdateExchangeRate>
{
    public IEnumerable<Error> Validate(UpdateExchangeRate command)
    {
        ArgumentNullException.ThrowIfNull(command);
        foreach ((string field, bool given) in new[] { ("fromCurrency", command.FromCurrency is not null), ("toCurrency", command.ToCurrency is not null), ("rateDate", command.RateDate is not null), ("rateType", command.RateType is not null) })
        {
            if (given)
            {
                yield return Error.Validation(ExchangeRates.KeyFixed, $"The currencies, date and type of an exchange rate never change; EXCHANGE_RATE.UPDATE takes no {field}.", details: ExchangeRates.Field(field));
            }
        }

        foreach (Error error in ExchangeRates.Attributes(command.Rate, command.Source))
        {
            yield return error;
        }
    }
}

/// <summary>GET one rate (EXCHANGE_RATE.READ): 404 when it does not exist.</summary>
internal sealed class GetExchangeRateHandler : IQueryHandler<GetExchangeRate, ExchangeRateView>
{
    public async Task<Result<ExchangeRateView>> HandleAsync(GetExchangeRate query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        ExchangeRateView? rate = await ExchangeRateStore.FindAsync(context.UnitOfWork, query.Id, cancellationToken);
        return rate is null ? Error.NotFound(ExchangeRates.NotFound, $"Exchange rate {query.Id} does not exist.") : rate;
    }
}

/// <summary>GET a page of rates (EXCHANGE_RATE.READ), ordered by id, narrowed by the filters given.</summary>
internal sealed class ListExchangeRatesHandler : IQueryHandler<ListExchangeRates, ExchangeRatePage>
{
    public async Task<Result<ExchangeRatePage>> HandleAsync(ListExchangeRates query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        int limit = query.Limit ?? ExchangeRatePaging.DefaultLimit;
        if (limit is < 1 or > ExchangeRatePaging.MaxLimit)
        {
            return Error.Validation("limit_out_of_range", $"A page holds 1 to {ExchangeRatePaging.MaxLimit} rows.", details: ExchangeRates.Field("limit"));
        }

        // One row more than the page tells whether another page follows.
        IReadOnlyList<ExchangeRateView> rows = await ExchangeRateStore.ListAsync(context.UnitOfWork, query, limit + 1, cancellationToken);
        ExchangeRateView[] items = [.. rows.Take(limit)];
        return new ExchangeRatePage(items, rows.Count > limit ? items[^1].Id : null);
    }
}

/// <summary>Raw SQL on the command's unit of work as themis_kernel (R-DB-01) for the rate commands, queries and lookup. Nothing here deletes a row (R-MD-03).</summary>
internal static class ExchangeRateStore
{
    private const string Columns = "id, from_currency, to_currency, rate_date, rate, rate_type, source, version";

    public static async Task<bool> CurrencyExistsAsync(IUnitOfWork unitOfWork, CurrencyCode currency, CancellationToken cancellationToken) =>
        await unitOfWork.ScalarAsync(DatabaseRole.Kernel, "SELECT count(*) FROM kernel.currency WHERE code = @code", new Dictionary<string, object?> { ["code"] = currency.Value }, cancellationToken) is long count && count > 0;

    public static async Task<bool> ExistsAsync(IUnitOfWork unitOfWork, ExchangeRateView rate, CancellationToken cancellationToken) =>
        await unitOfWork.ScalarAsync(DatabaseRole.Kernel,
            "SELECT count(*) FROM kernel.exchange_rate WHERE from_currency = @from AND to_currency = @to AND rate_type = @type AND rate_date = @date",
            new Dictionary<string, object?> { ["from"] = rate.FromCurrency.Value, ["to"] = rate.ToCurrency.Value, ["type"] = rate.RateType.ToString(), ["date"] = rate.RateDate.Value }, cancellationToken) is long count && count > 0;

    public static async Task<ExchangeRateView?> FindAsync(IUnitOfWork unitOfWork, Guid id, CancellationToken cancellationToken)
    {
        IReadOnlyList<ExchangeRateView> rows = await unitOfWork.QueryAsync(DatabaseRole.Kernel, $"SELECT {Columns} FROM kernel.exchange_rate WHERE id = @id",
            new Dictionary<string, object?> { ["id"] = id }, Read, cancellationToken);
        return rows.Count == 0 ? null : rows[0];
    }

    /// <summary>R-MON-03: the latest Daily rate of the pair from the earliest date to the latest, both inclusive; read through the unique index.</summary>
    public static async Task<ExchangeRateView?> LatestDailyAsync(IUnitOfWork unitOfWork, CurrencyCode from, CurrencyCode to, BusinessDate earliest, BusinessDate latest, CancellationToken cancellationToken)
    {
        IReadOnlyList<ExchangeRateView> rows = await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            $"SELECT {Columns} FROM kernel.exchange_rate WHERE from_currency = @from AND to_currency = @to AND rate_type = 'Daily' AND rate_date BETWEEN @earliest AND @latest ORDER BY rate_date DESC LIMIT 1",
            new Dictionary<string, object?> { ["from"] = from.Value, ["to"] = to.Value, ["earliest"] = earliest.Value, ["latest"] = latest.Value }, Read, cancellationToken);
        return rows.Count == 0 ? null : rows[0];
    }

    public static Task<IReadOnlyList<ExchangeRateView>> ListAsync(IUnitOfWork unitOfWork, ListExchangeRates query, int limit, CancellationToken cancellationToken)
    {
        // A filter that is not given is left out, so no parameter is without a type.
        List<string> conditions = [];
        Dictionary<string, object?> parameters = new() { ["limit"] = limit };
        void Filter(string condition, string name, object? value)
        {
            if (value is not null)
            {
                conditions.Add(condition);
                parameters[name] = value;
            }
        }

        Filter("from_currency = @from", "from", query.FromCurrency?.Value);
        Filter("to_currency = @to", "to", query.ToCurrency?.Value);
        Filter("rate_type = @type", "type", query.RateType?.ToString());
        Filter("rate_date >= @dateFrom", "dateFrom", query.DateFrom?.Value);
        Filter("rate_date <= @dateTo", "dateTo", query.DateTo?.Value);
        Filter("id > @after", "after", query.After);
        string where = conditions.Count == 0 ? string.Empty : $"WHERE {string.Join(" AND ", conditions)} ";
        return unitOfWork.QueryAsync(DatabaseRole.Kernel, $"SELECT {Columns} FROM kernel.exchange_rate {where}ORDER BY id LIMIT @limit", parameters, Read, cancellationToken);
    }

    public static Task InsertAsync(IUnitOfWork unitOfWork, ExchangeRateView rate, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            "INSERT INTO kernel.exchange_rate (id, from_currency, to_currency, rate_date, rate, rate_type, source, created_at, created_by, updated_at, updated_by, version) VALUES (@id, @from, @to, @date, @rate, @type, @source::text, @now, @by, @now, @by, @version)",
            new Dictionary<string, object?> { ["id"] = rate.Id, ["from"] = rate.FromCurrency.Value, ["to"] = rate.ToCurrency.Value, ["date"] = rate.RateDate.Value, ["rate"] = rate.Rate.Value, ["type"] = rate.RateType.ToString(), ["source"] = rate.Source, ["now"] = now, ["by"] = by.Value, ["version"] = rate.Version },
            cancellationToken);

    /// <summary>Lock class 1 (R-LED-08): the versioned update of rate and source; 0 rows means the version is stale (R-API-02).</summary>
    public static Task<int> UpdateAsync(IUnitOfWork unitOfWork, ExchangeRateView rate, long expectedVersion, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            "UPDATE kernel.exchange_rate SET rate = @rate, source = @source::text, updated_at = @now, updated_by = @by, version = @version WHERE id = @id AND version = @expected",
            new Dictionary<string, object?> { ["id"] = rate.Id, ["rate"] = rate.Rate.Value, ["source"] = rate.Source, ["now"] = now, ["by"] = by.Value, ["version"] = rate.Version, ["expected"] = expectedVersion },
            cancellationToken);

    private static ExchangeRateView Read(DbDataReader reader) =>
        new(reader.GetGuid(0), CurrencyCode.From(reader.GetString(1)), CurrencyCode.From(reader.GetString(2)), new BusinessDate(reader.GetFieldValue<DateOnly>(3)), Rate.From(reader.GetDecimal(4)),
            Enum.Parse<ExchangeRateType>(reader.GetString(5)), reader.IsDBNull(6) ? null : reader.GetString(6), reader.GetInt64(7));
}
