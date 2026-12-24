using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Messaging;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Organisation;

/// <summary>The registrations of FISCAL_YEAR.CREATE and FISCAL_YEAR.READ (milestone 2 step 6, Build item 4).</summary>
internal static class FiscalYearCommandServices
{
    public static IServiceCollection AddFiscalYearCommands(this IServiceCollection services)
    {
        services.AddScoped<ICommandHandler<CreateFiscalYear, FiscalYearView>, CreateFiscalYearHandler>();
        services.AddSingleton<ICommandValidator<CreateFiscalYear>, CreateFiscalYearValidator>();
        services.AddScoped<IQueryHandler<GetFiscalYear, FiscalYearView>, GetFiscalYearHandler>();
        services.AddScoped<IQueryHandler<ListFiscalYears, IReadOnlyList<FiscalYearView>>, ListFiscalYearsHandler>();
        services.AddSingleton<IScopeResolver<GetFiscalYear>, FiscalYearScopeResolver>();
        // RR-45, R-MD-05: a duplicate code that passes the handler's check in a race meets the unique index and is the rule's rejection, not a 500.
        services.AddSingleton(new UniqueConstraintRule("ux_fiscal_year_company_code", FiscalYears.RuleUnique, FiscalYears.CodeExists, "The fiscal year code already exists in the company."));
        return services;
    }
}

/// <summary>The codes, names and audit fields of FISCAL_YEAR.CREATE and the fiscal year reads (milestone 2 step 6; P6-5, P6-11).</summary>
internal static class FiscalYears
{
    public const string YearType = "FISCAL_YEAR";
    public const string PeriodType = "FISCAL_PERIOD";
    public const string SeriesType = "NUMBER_SERIES";
    public const string YearEntity = "FiscalYear";
    public const string PeriodEntity = "FiscalPeriod";
    public const string SeriesEntity = "NumberSeries";

    public const string RuleUnique = "R-MD-05";
    public const string RuleGuard = "R-DOC-01";
    public const string RuleSeriesMissing = "R-DOC-08";

    // 400 (RR-51 before the transaction, or found inside it and stored as the key's result).
    public const string CompanyRequired = "company_required";
    public const string CodeRequired = "code_required";
    public const string LengthInvalid = "fiscal_year_length_invalid";
    public const string TemplateInvalid = "prefix_template_invalid";
    public const string PaddingOutOfRange = "padding_out_of_range";
    public const string PrefixTooLong = "prefix_too_long";
    public const string FormatTooLong = "number_format_too_long";
    public const string ArgumentNotAllowed = "fiscal_year_argument_not_allowed";
    public const string CompanyUnknown = "company_unknown";

    // 422.
    public const string CodeExists = "fiscal_year_code_exists";
    public const string EndNotAligned = "fiscal_year_end_not_aligned";
    public const string SeriesMissing = "number_series_missing";
    public const string PrefixTaken = "number_series_prefix_taken";

    // 404.
    public const string NotFound = "fiscal_year_not_found";

    public static Dictionary<string, string> Field(string name) => new(StringComparer.Ordinal) { ["field"] = name };

    /// <summary>R-AUD-01: every field of a created fiscal year from nothing to its value.</summary>
    public static IReadOnlyDictionary<string, FieldChange> Created(FiscalYearView year) => Created(new Dictionary<string, string?>(StringComparer.Ordinal)
    {
        ["companyId"] = year.CompanyId.ToString(),
        ["code"] = year.Code.Value,
        ["startDate"] = year.StartDate.ToString(),
        ["endDate"] = year.EndDate.ToString(),
        ["status"] = year.Status.ToString(),
        ["version"] = year.Version.ToString(CultureInfo.InvariantCulture),
    });

    /// <summary>R-AUD-01: every field of a created fiscal period from nothing to its value.</summary>
    public static IReadOnlyDictionary<string, FieldChange> Created(FiscalPeriodView period) => Created(new Dictionary<string, string?>(StringComparer.Ordinal)
    {
        ["fiscalYearId"] = period.FiscalYearId.ToString(),
        ["companyId"] = period.CompanyId.ToString(),
        ["periodNumber"] = period.PeriodNumber.ToString(CultureInfo.InvariantCulture),
        ["startDate"] = period.StartDate.ToString(),
        ["endDate"] = period.EndDate.ToString(),
        ["status"] = period.Status.ToString(),
        ["version"] = period.Version.ToString(CultureInfo.InvariantCulture),
    });

    /// <summary>R-AUD-01: every field of a created number series from nothing to its value, with the names of the fixture's audit events.</summary>
    public static IReadOnlyDictionary<string, FieldChange> Created(NumberSeriesView series) => Created(new Dictionary<string, string?>(StringComparer.Ordinal)
    {
        ["companyId"] = series.CompanyId?.ToString(),
        ["documentType"] = series.DocumentType,
        ["scope"] = series.SeriesScope.ToString(),
        ["fiscalYearId"] = series.FiscalYearId?.ToString(),
        ["prefix"] = series.Prefix,
        ["prefixTemplate"] = series.PrefixTemplate,
        ["padding"] = series.Padding.ToString(CultureInfo.InvariantCulture),
        ["nextNumber"] = series.NextNumber.ToString(CultureInfo.InvariantCulture),
        ["gapless"] = series.Gapless ? "True" : "False",
        ["version"] = series.Version.ToString(CultureInfo.InvariantCulture),
    });

    private static Dictionary<string, FieldChange> Created(Dictionary<string, string?> fields) =>
        fields.ToDictionary(field => field.Key, field => new FieldChange(null, field.Value), StringComparer.Ordinal);
}

/// <summary>The FISCAL_YEAR_CREATED payload (P6-11): the year's row; its periods have events of their own (D-44).</summary>
internal sealed record FiscalYearCreatedPayload(Guid Id, Guid CompanyId, Code Code, BusinessDate StartDate, BusinessDate EndDate, FiscalYearStatus Status, long Version);

/// <summary>
/// FISCAL_YEAR.CREATE, the Specification's CREATE_YEAR (milestone 2 step 6 brief, Build item 4; P6-1, P6-5, P6-11, P6-13; D-52,
/// D-71). Lock class 1b first: the company row FOR UPDATE (R-LED-08, P6-1, P6-13), so a posting in flight commits before the
/// year appears and a later posting reads its period after it. Then, each in its own statement after the lock: the company's
/// fiscal_year_start_month and its latest year, the arguments the kind of year allows (400, all together), the code, the
/// alignment and the journal entry series (422, all together), whether the company had a period that is not Closed, and the
/// latest PerFiscalYear series of each document type. It inserts the year, its periods (monthly, all Open) and one series per
/// such type for the new year (and, for a first year, the JOURNAL_ENTRY series from its arguments), then, when the company had
/// no period that is not Closed, runs the D-71 completeness check over the company (R-PP-05). One audit event and one outbox
/// event per row (D-44, P6-11). No other lock is taken: the inserts take only the foreign key's KEY SHARE on the company row,
/// which this command already holds.
/// </summary>
internal sealed class CreateFiscalYearHandler : ICommandHandler<CreateFiscalYear, FiscalYearView>
{
    private const int LaterYearMonths = 12;

    private readonly IFiscalYearSeam _seam;
    private readonly IPostingProfileCompleteness _completeness;

    public CreateFiscalYearHandler(IFiscalYearSeam seam, IPostingProfileCompleteness completeness)
    {
        _seam = seam;
        _completeness = completeness;
    }

    public async Task<Result<FiscalYearView>> HandleAsync(CreateFiscalYear command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;
        Guid companyId = command.CompanyId;
        Code code = command.Code!.Value;

        // Lock class 1b (R-LED-08, P6-1, P6-13): the company row FOR UPDATE, the first statement; nothing read before it is reused.
        if (!await FiscalYearStore.LockCompanyForUpdateAsync(unitOfWork, companyId, cancellationToken))
        {
            return Error.Validation(FiscalYears.CompanyUnknown, $"Company {companyId} does not exist.", details: FiscalYears.Field("companyId"));
        }

        await _seam.AfterCompanyLockAsync(companyId, cancellationToken);

        // P6-5: fiscal_year_start_month and the latest year, each in a statement after the lock, so a COMPANY.UPDATE or another
        // FISCAL_YEAR.CREATE that committed while this command waited is seen (R-MD-06).
        int startMonth = await FiscalYearStore.StartMonthAsync(unitOfWork, companyId, cancellationToken);
        LatestFiscalYear? latest = await FiscalYearStore.LatestYearAsync(unitOfWork, companyId, cancellationToken);
        IReadOnlyList<LatestYearSeries> latestSeries = latest is null ? [] : await FiscalYearStore.LatestYearSeriesAsync(unitOfWork, companyId, cancellationToken);

        // 400s that depend on stored state, all together, stored as the key's result (Build Brief, Errors).
        List<Error> invalid = latest is null ? FirstYearArguments(command, code) : LaterYearArguments(command);
        if (invalid.Count == 0 && latest is not null)
        {
            // P6-5: a later year's series take their prefix from the copied template; an expanded prefix over 40 characters is a 400.
            invalid.AddRange(latestSeries.Where(series => NumberSeriesPrefix.Expand(series.PrefixTemplate, code.Value).Length > NumberSeriesPrefix.MaxPrefixLength)
                .Select(series => Error.Validation(FiscalYears.PrefixTooLong, $"The {series.DocumentType} template {series.PrefixTemplate} expands to a prefix of more than {NumberSeriesPrefix.MaxPrefixLength} characters for year code {code}.", details: FiscalYears.Field("code"))));

            // P6-17: every copied series' format fits the number columns, its template expanded with the new year's code.
            if (invalid.Count == 0)
            {
                invalid.AddRange(latestSeries.Where(series => !NumberSeriesPrefix.Fits(NumberSeriesPrefix.Expand(series.PrefixTemplate, code.Value), series.Padding))
                    .Select(series => FormatTooLong($"The {series.DocumentType} template {series.PrefixTemplate} with year code {code} and padding {series.Padding}", "code")));
            }
        }

        if (invalid.Count > 0)
        {
            return Result<FiscalYearView>.Failure(invalid);
        }

        BusinessDate start = latest is null ? command.StartDate!.Value : latest.EndDate.AddDays(1);
        int months = latest is null ? command.Months!.Value : LaterYearMonths;
        BusinessDate end = FiscalCalendar.YearEnd(start, months);

        // D-77: a computed date obeys the range of a given one. The start is at most the day after the last one allowed, so no arithmetic here leaves the calendar.
        List<Error> outOfRange = [.. BusinessDateRange.Check(("endDate", end))];
        if (outOfRange.Count > 0)
        {
            return Result<FiscalYearView>.Failure(outOfRange);
        }

        // 422s, all together.
        List<Error> errors = [];
        bool codeExists = await FiscalYearStore.CodeExistsAsync(unitOfWork, companyId, code, cancellationToken);
        if (codeExists)
        {
            // R-MD-05: the code is unique per company (ux_fiscal_year_company_code catches what passes this read).
            errors.Add(Error.Rule(FiscalYears.RuleUnique, FiscalYears.CodeExists, $"Company {companyId} already has fiscal year {code}.", FiscalYears.Field("code")));
        }

        if (latest is null && end.AddDays(1).Value.Month != startMonth)
        {
            // R-DOC-01 (P6-5, CREATE_YEAR guard): a first year ends on the last day before a month equal to fiscal_year_start_month.
            errors.Add(Error.Rule(FiscalYears.RuleGuard, FiscalYears.EndNotAligned, $"A first fiscal year from {start} of {months} months ends on {end}; it must end on the last day before a month {startMonth}, the company's fiscal_year_start_month.", FiscalYears.Field("months")));
        }

        bool firstYearSeries = latest is null && command.JournalEntryPrefixTemplate is not null && command.JournalEntryPadding is not null;
        if (latest is null ? !firstYearSeries : !latestSeries.Any(series => string.Equals(series.DocumentType, DocumentTypes.JournalEntry, StringComparison.Ordinal)))
        {
            // R-DOC-08, D-52: posting in the new year never meets a missing journal entry series; a first year takes its template and padding.
            errors.Add(Error.Rule(FiscalYears.RuleSeriesMissing, FiscalYears.SeriesMissing,
                latest is null
                    ? $"A company's first fiscal year needs the {DocumentTypes.JournalEntry} prefix template and padding, since it has no earlier series to copy (D-52)."
                    : $"Company {companyId} has no {DocumentTypes.JournalEntry} series to copy into the new fiscal year (D-52).",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["documentType"] = DocumentTypes.JournalEntry }));
        }

        // P6-21, extended to every copied type in milestone 2 step 11 (P11-14, D-75): the new year's prefix of each series differs from
        // every existing series' prefix of the same type of the company, or two years would give the same numbers
        // (ux_journal_entry_company_number, ux_document_company_type_number). Every prefix ends with a non-digit, so equal prefixes are
        // the only way two years' numbers meet. Read under the company row lock (class 1b). A duplicate code is answered by R-MD-05
        // alone: its expanded prefix is that year's own, so P6-21 would only restate it.
        IEnumerable<(string DocumentType, string Template)> templates = codeExists ? [] : latest is null
            ? command.JournalEntryPrefixTemplate is { } first ? [(DocumentTypes.JournalEntry, first)] : []
            : latestSeries.Select(series => (series.DocumentType, series.PrefixTemplate));
        foreach ((string documentType, string template) in templates)
        {
            string prefix = NumberSeriesPrefix.Expand(template, code.Value);
            if (await FiscalYearStore.PrefixTakenAsync(unitOfWork, companyId, documentType, prefix, cancellationToken))
            {
                errors.Add(Error.Rule(FiscalYears.RuleGuard, FiscalYears.PrefixTaken,
                    $"The {documentType} template {template} with year code {code} gives prefix {prefix}, which another {documentType} series of company {companyId} already has; two fiscal years would give the same numbers.",
                    FiscalYears.Field("code")));
            }
        }

        if (errors.Count > 0)
        {
            return Result<FiscalYearView>.Failure(errors);
        }

        // D-71 (P6-5): whether the company had a period that is not Closed, read before the inserts.
        bool hadPeriodNotClosed = await FiscalYearStore.HasPeriodNotClosedAsync(unitOfWork, companyId, cancellationToken);

        Guid yearId = EntityId.New();
        IReadOnlyList<FiscalPeriodView> periods = [.. FiscalCalendar.MonthlyPeriods(start, months, _ => EntityId.New(), _ => FiscalPeriodStatus.Open)
            .Select(period => new FiscalPeriodView(period.Id, yearId, companyId, period.PeriodNumber, period.StartDate, period.EndDate, period.Status, Version: 1))];
        FiscalYearView year = new(yearId, companyId, code, start, end, FiscalYearStatus.Open, Version: 1, periods);

        // The new year's series: a copy of each type's latest PerFiscalYear series, or for a first year the JOURNAL_ENTRY series from the arguments.
        List<(NumberSeriesView Series, bool TypeRequiresGapless)> series = latest is null
            ? [(Series(companyId, DocumentTypes.JournalEntry, yearId, code, command.JournalEntryPrefixTemplate!, command.JournalEntryPadding!.Value, gapless: true), DocumentTypes.Get(DocumentTypes.JournalEntry).Gapless)]
            : [.. latestSeries.Select(source => (Series(companyId, source.DocumentType, yearId, code, source.PrefixTemplate, source.Padding, source.Gapless), source.TypeRequiresGapless))];

        await FiscalYearStore.InsertYearAsync(unitOfWork, year, context.Now, context.Principal.UserId, cancellationToken);
        await FiscalYearStore.InsertPeriodsAsync(unitOfWork, periods, context.Now, context.Principal.UserId, cancellationToken);
        foreach ((NumberSeriesView created, bool typeRequiresGapless) in series)
        {
            await FiscalYearStore.InsertSeriesAsync(unitOfWork, created, typeRequiresGapless, context.Now, context.Principal.UserId, cancellationToken);
        }

        if (!hadPeriodNotClosed)
        {
            // R-PP-05 (D-71, P6-5): the company had no period that is not Closed, so the profile was never checked against a horizon;
            // with the new periods in place the whole company is checked, under the company row lock, and a gap rejects the year.
            IReadOnlyList<PostingProfileGap> gaps = await _completeness.FindGapsAsync(unitOfWork, companyId, null, cancellationToken);
            if (gaps.Count > 0)
            {
                return PostingProfileIncomplete.For(gaps, $"Creating fiscal year {code}");
            }
        }

        // R-AUD-01, D-44, P6-11: one audit event and one outbox event per created row.
        context.Audit.Record(FiscalYears.YearEntity, year.Id, FiscalYears.Created(year));
        context.Outbox.Publish(EventNames.Generated(FiscalYears.YearType, "CREATE"), EventNames.DefaultSchemaVersion, FiscalYears.YearType, year.Id, companyId,
            new FiscalYearCreatedPayload(year.Id, companyId, code, start, end, year.Status, year.Version));
        foreach (FiscalPeriodView period in periods)
        {
            context.Audit.Record(FiscalYears.PeriodEntity, period.Id, FiscalYears.Created(period));
            context.Outbox.Publish(EventNames.Generated(FiscalYears.PeriodType, "CREATE"), EventNames.DefaultSchemaVersion, FiscalYears.PeriodType, period.Id, companyId, period);
        }

        foreach ((NumberSeriesView created, _) in series)
        {
            context.Audit.Record(FiscalYears.SeriesEntity, created.Id, FiscalYears.Created(created));
            context.Outbox.Publish(EventNames.Generated(FiscalYears.SeriesType, "CREATE"), EventNames.DefaultSchemaVersion, FiscalYears.SeriesType, created.Id, companyId, created);
        }

        return year;
    }

    /// <summary>A PerFiscalYear series of the new year: the prefix from the template with the year's code, next_number 1 (Specification, CREATE_YEAR).</summary>
    private static NumberSeriesView Series(Guid companyId, string documentType, Guid yearId, Code code, string template, int padding, bool gapless) =>
        new(EntityId.New(), companyId, documentType, NumberSeriesScope.PerFiscalYear, yearId, NumberSeriesPrefix.Expand(template, code.Value), template, padding, NextNumber: 1, gapless, Version: 1);

    /// <summary>P6-17: the expanded prefix plus the wider of the padding and 19 digits holds at most 40 characters.</summary>
    private static Error FormatTooLong(string format, string field) =>
        Error.Validation(FiscalYears.FormatTooLong, $"{format} gives numbers that can exceed the {NumberSeriesPrefix.MaxNumberLength} characters a number column holds: the prefix plus the wider of the padding and {NumberSeriesPrefix.MaxCounterDigits} digits.", details: FiscalYears.Field(field));

    /// <summary>
    /// P6-5: a first year's arguments, checked here rather than in the validator, because only after the lock is it known that the year
    /// is a first year (a later year answers fiscal_year_argument_not_allowed for any of them, whatever its value). The start date is
    /// the first day of a month and the number of months is 1 to 18; a missing one is answered like a wrong one, 400
    /// fiscal_year_length_invalid, naming the field. A template given contains {fiscal_year} exactly once (prefix_template_invalid) and
    /// expands with the code to at most 40 characters (prefix_too_long); a padding given is 0 to 18 (padding_out_of_range, P6-22). A missing
    /// template or padding is R-DOC-08's 422 (D-52), checked with the rule errors. All 400s together.
    /// </summary>
    private static List<Error> FirstYearArguments(CreateFiscalYear command, Code code)
    {
        List<Error> errors = [];
        if (command.StartDate is not { } start)
        {
            errors.Add(Error.Validation(FiscalYears.LengthInvalid, "A company's first fiscal year needs its start date, the first day of a month.", details: FiscalYears.Field("startDate")));
        }
        else if (start.Value.Day != 1)
        {
            errors.Add(Error.Validation(FiscalYears.LengthInvalid, $"A fiscal year starts on the first day of a month, not {start}.", details: FiscalYears.Field("startDate")));
        }

        if (command.Months is not { } months)
        {
            errors.Add(Error.Validation(FiscalYears.LengthInvalid, $"A company's first fiscal year needs its number of months, {FiscalCalendar.MinMonths} to {FiscalCalendar.MaxMonths}.", details: FiscalYears.Field("months")));
        }
        else if (months < FiscalCalendar.MinMonths || months > FiscalCalendar.MaxMonths)
        {
            errors.Add(Error.Validation(FiscalYears.LengthInvalid, $"A first fiscal year runs {FiscalCalendar.MinMonths} to {FiscalCalendar.MaxMonths} months, not {months}.", details: FiscalYears.Field("months")));
        }

        if (command.JournalEntryPrefixTemplate is { } template)
        {
            if (!NumberSeriesPrefix.IsValidTemplate(template))
            {
                errors.Add(Error.Validation(FiscalYears.TemplateInvalid, $"A prefix template contains {NumberSeriesPrefix.FiscalYearToken} exactly once and ends with a character that is not a digit.", details: FiscalYears.Field("journalEntryPrefixTemplate")));
            }
            else if (NumberSeriesPrefix.Expand(template, code.Value).Length > NumberSeriesPrefix.MaxPrefixLength)
            {
                errors.Add(Error.Validation(FiscalYears.PrefixTooLong, $"The template expands to a prefix of more than {NumberSeriesPrefix.MaxPrefixLength} characters for year code {code}.", details: FiscalYears.Field("journalEntryPrefixTemplate")));
            }
            else if (command.JournalEntryPadding is { } jePadding and >= 0 and <= NumberFormat.MaxPadding
                && !NumberSeriesPrefix.Fits(NumberSeriesPrefix.Expand(template, code.Value), jePadding))
            {
                // P6-17: the journal entry format fits the number columns.
                errors.Add(FormatTooLong($"The template {template} with year code {code} and padding {jePadding}", "journalEntryPrefixTemplate"));
            }
        }

        if (command.JournalEntryPadding is { } padding && (padding < 0 || padding > NumberFormat.MaxPadding))
        {
            errors.Add(Error.Validation(FiscalYears.PaddingOutOfRange, $"The padding is 0 to {NumberFormat.MaxPadding}.", details: FiscalYears.Field("journalEntryPadding")));
        }

        return errors;
    }

    /// <summary>P6-5: a later year starts the day after the latest year and runs 12 months, so it takes none of the first year's four arguments.</summary>
    private static List<Error> LaterYearArguments(CreateFiscalYear command)
    {
        List<string> named = [];
        Add(command.StartDate is not null, "startDate");
        Add(command.Months is not null, "months");
        Add(command.JournalEntryPrefixTemplate is not null, "journalEntryPrefixTemplate");
        Add(command.JournalEntryPadding is not null, "journalEntryPadding");
        return named.Count == 0
            ? []
            : [Error.Validation(FiscalYears.ArgumentNotAllowed, $"A later fiscal year starts the day after the company's latest year, runs {LaterYearMonths} months and copies its series; the request carries {string.Join(", ", named)} (P6-5).", details: FiscalYears.Field(string.Join(",", named)))];

        void Add(bool present, string name)
        {
            if (present)
            {
                named.Add(name);
            }
        }
    }
}

/// <summary>
/// Shape checks of FISCAL_YEAR.CREATE before the transaction (RR-51): never stored. A company and a code. The four first-year
/// arguments are checked in the handler, once it knows whether the year is a first year: given for a later year, any of them is
/// fiscal_year_argument_not_allowed whatever its value (Specification, Fiscal year and period commands; P6-5).
/// </summary>
internal sealed class CreateFiscalYearValidator : ICommandValidator<CreateFiscalYear>
{
    public IEnumerable<Error> Validate(CreateFiscalYear command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.CompanyId == Guid.Empty)
        {
            yield return Error.Validation(FiscalYears.CompanyRequired, "A fiscal year is created in a company.", details: FiscalYears.Field("companyId"));
        }

        if (command.Code is not { Value: not null })
        {
            yield return Error.Validation(FiscalYears.CodeRequired, "A fiscal year has a code.", details: FiscalYears.Field("code"));
        }

        foreach (Error error in BusinessDateRange.Check(("startDate", command.StartDate)))
        {
            yield return error;
        }
    }
}

/// <summary>The scope of GET one fiscal year: the year's company, resolved after load (Build Brief, Authorisation); a missing year is 404.</summary>
internal sealed class FiscalYearScopeResolver : IScopeResolver<GetFiscalYear>
{
    public async Task<Result<RequestScope>> ResolveAsync(GetFiscalYear request, IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        FiscalYearView? year = await FiscalYearStore.FindAsync(unitOfWork, request.Id, cancellationToken);
        return year is null ? Error.NotFound(FiscalYears.NotFound, $"Fiscal year {request.Id} does not exist.") : RequestScope.ForCompany(year.CompanyId);
    }
}

/// <summary>GET one fiscal year with its periods (FISCAL_YEAR.READ): 404 when it does not exist.</summary>
internal sealed class GetFiscalYearHandler : IQueryHandler<GetFiscalYear, FiscalYearView>
{
    public async Task<Result<FiscalYearView>> HandleAsync(GetFiscalYear query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        FiscalYearView? year = await FiscalYearStore.FindAsync(context.UnitOfWork, query.Id, cancellationToken);
        return year is null ? Error.NotFound(FiscalYears.NotFound, $"Fiscal year {query.Id} does not exist.") : year;
    }
}

/// <summary>GET a company's fiscal years with their periods (FISCAL_YEAR.READ), ordered by start date, at most OrganisationRoutes.ListLimit years.</summary>
internal sealed class ListFiscalYearsHandler : IQueryHandler<ListFiscalYears, IReadOnlyList<FiscalYearView>>
{
    public async Task<Result<IReadOnlyList<FiscalYearView>>> HandleAsync(ListFiscalYears query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        return Result<IReadOnlyList<FiscalYearView>>.Success(await FiscalYearStore.ListAsync(context.UnitOfWork, query.CompanyId, OrganisationRoutes.ListLimit, cancellationToken));
    }
}
