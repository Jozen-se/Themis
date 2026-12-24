using System.Data.Common;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Organisation;

/// <summary>A company's latest fiscal year, as FISCAL_YEAR.CREATE reads it after the company row lock (P6-5).</summary>
internal sealed record LatestFiscalYear(Guid Id, Code Code, BusinessDate StartDate, BusinessDate EndDate);

/// <summary>A type's latest PerFiscalYear series in the company, the one the next year copies (P6-5; Specification, CREATE_YEAR).</summary>
internal sealed record LatestYearSeries(Guid Id, string DocumentType, string PrefixTemplate, int Padding, bool Gapless, bool TypeRequiresGapless);

/// <summary>
/// Raw SQL on the command's unit of work as themis_kernel (R-DB-01) for FISCAL_YEAR.CREATE and the fiscal year reads (milestone
/// 2 step 6; P6-1, P6-5): the company row lock (class 1b, FOR UPDATE), the reads that rely on it, each in its own statement
/// after it, and the inserts of the year, its periods and its series. Nothing here deletes or updates a row (R-MD-03).
/// </summary>
internal static class FiscalYearStore
{
    private const string YearColumns = "y.id, y.company_id, y.code, y.start_date, y.end_date, y.status, y.version";
    private const string PeriodColumns = "p.id, p.fiscal_year_id, p.company_id, p.period_number, p.start_date, p.end_date, p.status, p.version";

    /// <summary>
    /// Lock class 1b (R-LED-08, P6-1, P6-13): the company row FOR UPDATE, never FOR NO KEY UPDATE, as the first statement of
    /// FISCAL_YEAR.CREATE. Postings of the company in flight, which hold the row FOR SHARE until commit, finish first; later ones
    /// wait and then read their period in a statement after their own lock, so they see the new year or none of it. False when
    /// the company does not exist.
    /// </summary>
    public static async Task<bool> LockCompanyForUpdateAsync(IUnitOfWork unitOfWork, Guid companyId, CancellationToken cancellationToken)
    {
        IReadOnlyList<Guid> rows = await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            "SELECT id FROM kernel.company WHERE id = @id FOR UPDATE",
            Id(companyId),
            reader => reader.GetGuid(0),
            cancellationToken);
        return rows.Count == 1;
    }

    /// <summary>The company's fiscal_year_start_month, read in a statement after the company row lock (P6-5, R-MD-06).</summary>
    public static async Task<int> StartMonthAsync(IUnitOfWork unitOfWork, Guid companyId, CancellationToken cancellationToken) =>
        Convert.ToInt32(await unitOfWork.ScalarAsync(DatabaseRole.Kernel, "SELECT fiscal_year_start_month FROM kernel.company WHERE id = @id", Id(companyId), cancellationToken), System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The company's latest fiscal year (the latest end date), or null for a company without one; read after the company row lock (P6-5).</summary>
    public static async Task<LatestFiscalYear?> LatestYearAsync(IUnitOfWork unitOfWork, Guid companyId, CancellationToken cancellationToken)
    {
        IReadOnlyList<LatestFiscalYear> rows = await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            "SELECT id, code, start_date, end_date FROM kernel.fiscal_year WHERE company_id = @id ORDER BY end_date DESC, id LIMIT 1",
            Id(companyId),
            reader => new LatestFiscalYear(reader.GetGuid(0), Code.From(reader.GetString(1)), Date(reader, 2), Date(reader, 3)),
            cancellationToken);
        return rows.Count == 0 ? null : rows[0];
    }

    /// <summary>R-MD-05: whether the company already has a fiscal year with the code (the unique index ux_fiscal_year_company_code is the backstop).</summary>
    public static async Task<bool> CodeExistsAsync(IUnitOfWork unitOfWork, Guid companyId, Code code, CancellationToken cancellationToken) =>
        await unitOfWork.ScalarAsync(DatabaseRole.Kernel, "SELECT EXISTS (SELECT 1 FROM kernel.fiscal_year WHERE company_id = @id AND code = @code)",
            new Dictionary<string, object?> { ["id"] = companyId, ["code"] = code.Value }, cancellationToken) is true;

    /// <summary>D-71 (P6-5): whether the company has a fiscal period that is not Closed; read before the inserts, after the company row lock.</summary>
    public static async Task<bool> HasPeriodNotClosedAsync(IUnitOfWork unitOfWork, Guid companyId, CancellationToken cancellationToken) =>
        await unitOfWork.ScalarAsync(DatabaseRole.Kernel, "SELECT EXISTS (SELECT 1 FROM kernel.fiscal_period WHERE company_id = @id AND status <> 'Closed')", Id(companyId), cancellationToken) is true;

    /// <summary>
    /// For every document type with a PerFiscalYear series in the company, that type's latest series: the one whose fiscal year
    /// starts latest (Specification, CREATE_YEAR). Read after the company row lock; the company NUMBER_SERIES commands take the
    /// same lock, so no template changes under it (P6-1).
    /// </summary>
    public static Task<IReadOnlyList<LatestYearSeries>> LatestYearSeriesAsync(IUnitOfWork unitOfWork, Guid companyId, CancellationToken cancellationToken) =>
        unitOfWork.QueryAsync(DatabaseRole.Kernel,
            """
            SELECT DISTINCT ON (s.document_type) s.id, s.document_type, s.prefix_template, s.padding, s.gapless, s.type_requires_gapless
            FROM kernel.number_series s JOIN kernel.fiscal_year y ON y.id = s.fiscal_year_id AND y.company_id = s.company_id
            WHERE s.company_id = @id AND s.scope = 'PerFiscalYear'
            ORDER BY s.document_type, y.start_date DESC, s.id
            """,
            Id(companyId),
            reader => new LatestYearSeries(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3), reader.GetBoolean(4), reader.GetBoolean(5)),
            cancellationToken);

    /// <summary>P6-21, P11-14: whether a series of the document type of the company already has the prefix.</summary>
    public static async Task<bool> PrefixTakenAsync(IUnitOfWork unitOfWork, Guid companyId, string documentType, string prefix, CancellationToken cancellationToken) =>
        await unitOfWork.ScalarAsync(DatabaseRole.Kernel,
            """
            SELECT EXISTS (SELECT 1 FROM kernel.number_series WHERE company_id = @company AND document_type = @type AND prefix = @prefix)
            """,
            new Dictionary<string, object?> { ["company"] = companyId, ["type"] = documentType, ["prefix"] = prefix },
            cancellationToken) is true;

    public static Task InsertYearAsync(IUnitOfWork unitOfWork, FiscalYearView year, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            """
            INSERT INTO kernel.fiscal_year (id, company_id, code, start_date, end_date, status, created_at, created_by, updated_at, updated_by, version)
            VALUES (@id, @company, @code, @start, @end, @status, @now, @by, @now, @by, @version)
            """,
            new Dictionary<string, object?>
            {
                ["id"] = year.Id,
                ["company"] = year.CompanyId,
                ["code"] = year.Code.Value,
                ["start"] = year.StartDate.Value,
                ["end"] = year.EndDate.Value,
                ["status"] = year.Status.ToString(),
                ["now"] = now,
                ["by"] = by.Value,
                ["version"] = year.Version,
            },
            cancellationToken);

    /// <summary>The periods of the year in one statement; the exclusion constraint ex_fiscal_period_no_overlap is the backstop (RR-44).</summary>
    public static Task InsertPeriodsAsync(IUnitOfWork unitOfWork, IReadOnlyList<FiscalPeriodView> periods, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            """
            INSERT INTO kernel.fiscal_period (id, fiscal_year_id, company_id, period_number, start_date, end_date, status, created_at, created_by, updated_at, updated_by, version)
            SELECT p.id, p.fiscal_year_id, p.company_id, p.period_number, p.start_date, p.end_date, p.status, @now, @by, @now, @by, p.version
            FROM unnest(@ids, @years, @companies, @numbers, @starts, @ends, @statuses, @versions) AS p(id, fiscal_year_id, company_id, period_number, start_date, end_date, status, version)
            """,
            new Dictionary<string, object?>
            {
                ["ids"] = periods.Select(period => period.Id).ToArray(),
                ["years"] = periods.Select(period => period.FiscalYearId).ToArray(),
                ["companies"] = periods.Select(period => period.CompanyId).ToArray(),
                ["numbers"] = periods.Select(period => period.PeriodNumber).ToArray(),
                ["starts"] = periods.Select(period => period.StartDate.Value).ToArray(),
                ["ends"] = periods.Select(period => period.EndDate.Value).ToArray(),
                ["statuses"] = periods.Select(period => period.Status.ToString()).ToArray(),
                ["versions"] = periods.Select(period => period.Version).ToArray(),
                ["now"] = now,
                ["by"] = by.Value,
            },
            cancellationToken);

    /// <summary>A PerFiscalYear series of the new year; type_requires_gapless is the document type's flag (fk_number_series_type_gapless).</summary>
    public static Task InsertSeriesAsync(IUnitOfWork unitOfWork, NumberSeriesView series, bool typeRequiresGapless, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            """
            INSERT INTO kernel.number_series (id, company_id, document_type, scope, fiscal_year_id, prefix, prefix_template, padding, next_number, gapless, type_requires_gapless, created_at, created_by, updated_at, updated_by, version)
            VALUES (@id, @company, @type, @scope, @year, @prefix, @template, @padding, @next, @gapless, @typeGapless, @now, @by, @now, @by, @version)
            """,
            new Dictionary<string, object?>
            {
                ["id"] = series.Id,
                ["company"] = series.CompanyId,
                ["type"] = series.DocumentType,
                ["scope"] = series.SeriesScope.ToString(),
                ["year"] = series.FiscalYearId,
                ["prefix"] = series.Prefix,
                ["template"] = series.PrefixTemplate,
                ["padding"] = series.Padding,
                ["next"] = series.NextNumber,
                ["gapless"] = series.Gapless,
                ["typeGapless"] = typeRequiresGapless,
                ["now"] = now,
                ["by"] = by.Value,
                ["version"] = series.Version,
            },
            cancellationToken);

    /// <summary>The year with its periods in period number order, or null when it does not exist.</summary>
    public static async Task<FiscalYearView?> FindAsync(IUnitOfWork unitOfWork, Guid id, CancellationToken cancellationToken)
    {
        IReadOnlyList<FiscalYearView> years = await unitOfWork.QueryAsync(DatabaseRole.Kernel, $"SELECT {YearColumns} FROM kernel.fiscal_year y WHERE y.id = @id", Id(id), ReadYear, cancellationToken);
        return years.Count == 0 ? null : (await WithPeriodsAsync(unitOfWork, years, cancellationToken))[0];
    }

    /// <summary>The company's years with their periods, ordered by start date, at most <paramref name="limit"/> years.</summary>
    public static async Task<IReadOnlyList<FiscalYearView>> ListAsync(IUnitOfWork unitOfWork, Guid companyId, int limit, CancellationToken cancellationToken)
    {
        IReadOnlyList<FiscalYearView> years = await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            $"SELECT {YearColumns} FROM kernel.fiscal_year y WHERE y.company_id = @id ORDER BY y.start_date, y.id LIMIT @limit",
            new Dictionary<string, object?> { ["id"] = companyId, ["limit"] = limit },
            ReadYear,
            cancellationToken);
        return await WithPeriodsAsync(unitOfWork, years, cancellationToken);
    }

    private static async Task<IReadOnlyList<FiscalYearView>> WithPeriodsAsync(IUnitOfWork unitOfWork, IReadOnlyList<FiscalYearView> years, CancellationToken cancellationToken)
    {
        if (years.Count == 0)
        {
            return years;
        }

        IReadOnlyList<FiscalPeriodView> periods = await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            $"SELECT {PeriodColumns} FROM kernel.fiscal_period p WHERE p.fiscal_year_id = ANY(@ids) ORDER BY p.fiscal_year_id, p.period_number",
            new Dictionary<string, object?> { ["ids"] = years.Select(year => year.Id).ToArray() },
            ReadPeriod,
            cancellationToken);
        ILookup<Guid, FiscalPeriodView> byYear = periods.ToLookup(period => period.FiscalYearId);
        return [.. years.Select(year => year with { Periods = [.. byYear[year.Id]] })];
    }

    private static FiscalYearView ReadYear(DbDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetGuid(1),
        Code.From(reader.GetString(2)),
        Date(reader, 3),
        Date(reader, 4),
        Enum.Parse<FiscalYearStatus>(reader.GetString(5)),
        reader.GetInt64(6),
        []);

    private static FiscalPeriodView ReadPeriod(DbDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetGuid(1),
        reader.GetGuid(2),
        reader.GetInt32(3),
        Date(reader, 4),
        Date(reader, 5),
        Enum.Parse<FiscalPeriodStatus>(reader.GetString(6)),
        reader.GetInt64(7));

    private static BusinessDate Date(DbDataReader reader, int ordinal) => new(reader.GetFieldValue<DateOnly>(ordinal));

    private static Dictionary<string, object?> Id(Guid id) => new(StringComparer.Ordinal) { ["id"] = id };
}
