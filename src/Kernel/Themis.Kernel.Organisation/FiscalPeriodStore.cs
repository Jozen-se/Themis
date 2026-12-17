using System.Data.Common;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Organisation;

/// <summary>A fiscal period of the company that is not Closed and starts before the period CLOSE is asked for (P6-9).</summary>
internal sealed record EarlierOpenPeriod(Guid Id, Guid FiscalYearId, int PeriodNumber, BusinessDate StartDate, FiscalPeriodStatus Status);

/// <summary>
/// Raw SQL on the command's unit of work as themis_kernel (R-DB-01) for the fiscal period commands of milestone 2 step 6 (P6-1,
/// P6-9, P6-13): the period read, the versioned update of the period row (lock class 1: version, updated_at and updated_by only,
/// never a key column and never SELECT ... FOR UPDATE), the company row FOR UPDATE (lock class 1b), the status read after the
/// locks, the earlier-periods read of CLOSE and the status change. Nothing here deletes a row.
/// </summary>
internal static class FiscalPeriodStore
{
    private const string Columns = "id, fiscal_year_id, company_id, period_number, start_date, end_date, status, version";

    public static async Task<FiscalPeriodView?> FindAsync(IUnitOfWork unitOfWork, Guid id, CancellationToken cancellationToken)
    {
        IReadOnlyList<FiscalPeriodView> rows = await unitOfWork.QueryAsync(DatabaseRole.Kernel, $"SELECT {Columns} FROM kernel.fiscal_period WHERE id = @id",
            new Dictionary<string, object?> { ["id"] = id }, Read, cancellationToken);
        return rows.Count == 0 ? null : rows[0];
    }

    /// <summary>
    /// Lock class 1 (R-LED-08, P6-1): the versioned update of the period row, a plain UPDATE of version, updated_at and updated_by,
    /// never SELECT ... FOR UPDATE and never a key column, so a posting's foreign key check on fiscal_period_id (FOR KEY SHARE)
    /// passes it; 0 rows means the version is stale (R-API-02).
    /// </summary>
    public static Task<int> LockVersionAsync(IUnitOfWork unitOfWork, Guid id, long expectedVersion, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            "UPDATE kernel.fiscal_period SET version = version + 1, updated_at = @now, updated_by = @by WHERE id = @id AND version = @expected",
            new Dictionary<string, object?> { ["id"] = id, ["expected"] = expectedVersion, ["now"] = now, ["by"] = by.Value },
            cancellationToken);

    /// <summary>
    /// Lock class 1b (R-LED-08, P6-1, P6-13): the company row FOR UPDATE, never FOR NO KEY UPDATE, taken after the period row, so
    /// postings of the company in flight (which hold the row FOR SHARE until they commit) have committed and later ones wait. False
    /// when the company has no row.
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

    /// <summary>The company's periods that start before <paramref name="start"/>, in any year, and are not Closed, earliest first (P6-9).</summary>
    public static Task<IReadOnlyList<EarlierOpenPeriod>> EarlierNotClosedAsync(IUnitOfWork unitOfWork, Guid companyId, BusinessDate start, CancellationToken cancellationToken) =>
        unitOfWork.QueryAsync(DatabaseRole.Kernel,
            """
            SELECT id, fiscal_year_id, period_number, start_date, status FROM kernel.fiscal_period
            WHERE company_id = @company AND start_date < @start AND status <> 'Closed'
            ORDER BY start_date
            """,
            new Dictionary<string, object?> { ["company"] = companyId, ["start"] = start.Value },
            reader => new EarlierOpenPeriod(reader.GetGuid(0), reader.GetGuid(1), reader.GetInt32(2), new BusinessDate(reader.GetFieldValue<DateOnly>(3)), Enum.Parse<FiscalPeriodStatus>(reader.GetString(4))),
            cancellationToken);

    /// <summary>The status change on the row the versioned update locked (class 1); status is not a key column.</summary>
    public static async Task SetStatusAsync(IUnitOfWork unitOfWork, Guid id, FiscalPeriodStatus status, CancellationToken cancellationToken)
    {
        if (await unitOfWork.ExecuteAsync(DatabaseRole.Kernel, "UPDATE kernel.fiscal_period SET status = @status WHERE id = @id",
                new Dictionary<string, object?> { ["id"] = id, ["status"] = status.ToString() }, cancellationToken) != 1)
        {
            throw new InvalidOperationException($"Fiscal period {id} disappeared under its own row lock; periods are never deleted.");
        }
    }

    private static FiscalPeriodView Read(DbDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetGuid(1),
        reader.GetGuid(2),
        reader.GetInt32(3),
        new BusinessDate(reader.GetFieldValue<DateOnly>(4)),
        new BusinessDate(reader.GetFieldValue<DateOnly>(5)),
        Enum.Parse<FiscalPeriodStatus>(reader.GetString(6)),
        reader.GetInt64(7));
}
