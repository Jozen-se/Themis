using System.Data.Common;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Documents;

/// <summary>A number series as the commands read it: the view, and for a PerFiscalYear series its fiscal year's code (for the expanded template).</summary>
internal sealed record StoredNumberSeries(NumberSeriesView View, string? FiscalYearCode);

/// <summary>
/// Raw SQL on the command's unit of work as themis_kernel (R-DB-01) for the number series commands and reads of milestone 2
/// step 6 (P6-2, P6-6): the company row lock (class 1b, FOR UPDATE, P6-13), the duplicate pre-check, the insert, the versioned
/// update of a series row (class Last, P6-2), the format change and the reads. Nothing here deletes a row, and nothing here takes
/// a number: that stays with <see cref="NumberSeriesService"/> (R-DOC-07).
/// </summary>
internal static class NumberSeriesStore
{
    private const string Columns = "s.id, s.company_id, s.document_type, s.scope, s.fiscal_year_id, s.prefix, s.prefix_template, s.padding, s.next_number, s.gapless, s.version, y.code";

    private const string From = "kernel.number_series s LEFT JOIN kernel.fiscal_year y ON y.id = s.fiscal_year_id";

    /// <summary>
    /// Lock class 1b (R-LED-08, P6-1, P6-13): the company row FOR UPDATE, never FOR NO KEY UPDATE, so a company number series
    /// change runs alone per company: postings in flight (FOR SHARE until commit) have committed, later ones wait, and every
    /// read that relies on the lock runs in a statement after it. False when the company does not exist.
    /// </summary>
    public static async Task<bool> LockCompanyForUpdateAsync(IUnitOfWork unitOfWork, Guid companyId, CancellationToken cancellationToken)
    {
        IReadOnlyList<Guid> rows = await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            "SELECT id FROM kernel.company WHERE id = @id FOR UPDATE",
            new Dictionary<string, object?> { ["id"] = companyId },
            reader => reader.GetGuid(0),
            cancellationToken);
        return rows.Count == 1;
    }

    /// <summary>R-MD-05 (P6-6, P11-3): whether the company already has a series of the document type and, for a PerFiscalYear one, the fiscal year; read after the company row lock.</summary>
    public static async Task<bool> ExistsAsync(IUnitOfWork unitOfWork, Guid companyId, string documentType, Guid? fiscalYearId, CancellationToken cancellationToken) =>
        await unitOfWork.ScalarAsync(DatabaseRole.Kernel,
            "SELECT EXISTS (SELECT 1 FROM kernel.number_series WHERE company_id = @company AND document_type = @type AND fiscal_year_id IS NOT DISTINCT FROM @year::uuid)",
            new Dictionary<string, object?> { ["company"] = companyId, ["type"] = documentType, ["year"] = fiscalYearId },
            cancellationToken) is true;

    /// <summary>P11-3: the code of a fiscal year of the company, whatever the state of its periods; null when the company has no such year.</summary>
    public static async Task<string?> FiscalYearCodeAsync(IUnitOfWork unitOfWork, Guid companyId, Guid fiscalYearId, CancellationToken cancellationToken) =>
        await unitOfWork.ScalarAsync(DatabaseRole.Kernel,
            "SELECT code FROM kernel.fiscal_year WHERE id = @id AND company_id = @company",
            new Dictionary<string, object?> { ["id"] = fiscalYearId, ["company"] = companyId },
            cancellationToken) as string;

    public static async Task<StoredNumberSeries?> FindAsync(IUnitOfWork unitOfWork, Guid id, CancellationToken cancellationToken)
    {
        IReadOnlyList<StoredNumberSeries> rows = await unitOfWork.QueryAsync(DatabaseRole.Kernel, $"SELECT {Columns} FROM {From} WHERE s.id = @id",
            new Dictionary<string, object?> { ["id"] = id }, Read, cancellationToken);
        return rows.Count == 0 ? null : rows[0];
    }

    /// <summary>The company's series, by document type, fiscal year start (Continuous first) and id, at most <paramref name="limit"/> rows.</summary>
    public static async Task<IReadOnlyList<NumberSeriesView>> ListAsync(IUnitOfWork unitOfWork, Guid companyId, int limit, CancellationToken cancellationToken) =>
        [.. (await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            $"SELECT {Columns} FROM {From} WHERE s.company_id = @company ORDER BY s.document_type, y.start_date NULLS FIRST, s.id LIMIT @limit",
            new Dictionary<string, object?> { ["company"] = companyId, ["limit"] = limit }, Read, cancellationToken)).Select(row => row.View)];

    /// <summary>The installation-level series (an empty company), by document type and id, at most <paramref name="limit"/> rows.</summary>
    public static async Task<IReadOnlyList<NumberSeriesView>> ListInstallationAsync(IUnitOfWork unitOfWork, int limit, CancellationToken cancellationToken) =>
        [.. (await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            $"SELECT {Columns} FROM {From} WHERE s.company_id IS NULL ORDER BY s.document_type, s.id LIMIT @limit",
            new Dictionary<string, object?> { ["limit"] = limit }, Read, cancellationToken)).Select(row => row.View)];

    /// <summary>
    /// P6-6: the id of the type's latest PerFiscalYear series of the company, the one whose fiscal year starts last, which the next
    /// FISCAL_YEAR.CREATE copies; null when the type has none. Read after the company row lock, so no fiscal year is created meanwhile.
    /// </summary>
    public static async Task<Guid?> LatestPerFiscalYearAsync(IUnitOfWork unitOfWork, Guid companyId, string documentType, CancellationToken cancellationToken) =>
        await unitOfWork.ScalarAsync(DatabaseRole.Kernel,
            """
            SELECT s.id FROM kernel.number_series s JOIN kernel.fiscal_year y ON y.id = s.fiscal_year_id
            WHERE s.company_id = @company AND s.document_type = @type AND s.scope = 'PerFiscalYear'
            ORDER BY y.start_date DESC, s.id DESC
            LIMIT 1
            """,
            new Dictionary<string, object?> { ["company"] = companyId, ["type"] = documentType },
            cancellationToken) is Guid id ? id : null;

    /// <summary>P6-21: whether another series of the company and type, other than <paramref name="except"/> (none for a new series), already has the prefix.</summary>
    public static async Task<bool> PrefixTakenAsync(IUnitOfWork unitOfWork, Guid companyId, string documentType, string? prefix, Guid? except, CancellationToken cancellationToken) =>
        await unitOfWork.ScalarAsync(DatabaseRole.Kernel,
            """
            SELECT EXISTS (SELECT 1 FROM kernel.number_series
                           WHERE company_id = @company AND document_type = @type AND prefix = @prefix AND id IS DISTINCT FROM @except::uuid)
            """,
            new Dictionary<string, object?> { ["company"] = companyId, ["type"] = documentType, ["prefix"] = prefix, ["except"] = except },
            cancellationToken) is true;

    /// <summary>The insert of a new company series (P6-6, P11-3), with the gapless flag and type_requires_gapless from the registry.</summary>
    public static Task InsertAsync(IUnitOfWork unitOfWork, NumberSeriesView series, bool typeRequiresGapless, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            """
            INSERT INTO kernel.number_series (id, company_id, document_type, scope, fiscal_year_id, prefix, prefix_template, padding, next_number, gapless, type_requires_gapless, created_at, created_by, updated_at, updated_by, version)
            VALUES (@id, @company, @type, @scope, @year, @prefix, @template, @padding, @next, @gapless, @requires, @now, @by, @now, @by, @version)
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
                ["requires"] = typeRequiresGapless,
                ["now"] = now,
                ["by"] = by.Value,
                ["version"] = series.Version,
            },
            cancellationToken);

    /// <summary>
    /// The versioned update of a series row (R-API-02): a plain UPDATE of the version, never SELECT ... FOR UPDATE. For a company
    /// series it is lock class Last (R-LED-08, P6-2), taken after the company row FOR UPDATE, never class 1; for an installation-level
    /// series it is the only lock. 0 rows means the version is stale.
    /// </summary>
    public static Task<int> LockVersionAsync(IUnitOfWork unitOfWork, Guid id, long expectedVersion, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            "UPDATE kernel.number_series SET version = version + 1, updated_at = @now, updated_by = @by WHERE id = @id AND version = @expected",
            new Dictionary<string, object?> { ["id"] = id, ["expected"] = expectedVersion, ["now"] = now, ["by"] = by.Value },
            cancellationToken);

    /// <summary>The new format of a series whose row the versioned update locked: prefix, padding and prefix template.</summary>
    public static async Task SetFormatAsync(IUnitOfWork unitOfWork, Guid id, string? prefix, int padding, string? prefixTemplate, CancellationToken cancellationToken)
    {
        int rows = await unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            "UPDATE kernel.number_series SET prefix = @prefix, padding = @padding, prefix_template = @template WHERE id = @id",
            new Dictionary<string, object?> { ["id"] = id, ["prefix"] = prefix, ["padding"] = padding, ["template"] = prefixTemplate },
            cancellationToken);
        if (rows != 1)
        {
            throw new InvalidOperationException($"Number series {id} disappeared under its own row lock; series are never deleted.");
        }
    }

    private static StoredNumberSeries Read(DbDataReader reader) => new(
        new NumberSeriesView(
            reader.GetGuid(0),
            reader.IsDBNull(1) ? null : reader.GetGuid(1),
            reader.GetString(2),
            Enum.Parse<NumberSeriesScope>(reader.GetString(3)),
            reader.IsDBNull(4) ? null : reader.GetGuid(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.GetInt32(7),
            reader.GetInt64(8),
            reader.GetBoolean(9),
            reader.GetInt64(10)),
        reader.IsDBNull(11) ? null : reader.GetString(11));
}
