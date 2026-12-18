using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Organisation;

/// <summary>A posting date at which I-06 does not hold for the company: the cumulative INVENTORY balance against the cumulative entry cost.</summary>
internal sealed record InventoryReconciliationFailure(Guid CompanyId, BusinessDate PostingDate, decimal LedgerBalance, decimal InventoryCost, decimal Difference);

/// <summary>
/// The bounded I-06 check of FISCAL_PERIOD.CLOSE (milestone 2 step 6, P6-9): db/invariants/I-06.sql with the same semantics,
/// bounded by company and by posting_date &lt;= the period's end, over the whole history of the company up to that date. At
/// every distinct posting date of the company on either side, the cumulative balance of the journal lines posted under the
/// INVENTORY role up to and including the date must equal the cumulative cost of the inventory entries up to and including the
/// date (I-06, R-INV-06, R-ACC-01). Bounding the inputs by date leaves every cumulative sum up to the end unchanged, so the rows
/// returned are exactly the rows of I-06.sql for the company with a posting date up to the end. Runs as themis_kernel on the
/// command's unit of work, under the company row lock (class 1b) that CLOSE holds through the scan (P6-1).
/// </summary>
internal static class FiscalPeriodReconciliation
{
    /// <summary>The bounded form of I-06.sql: parameters @company (uuid) and @end (date); violating rows in posting date order.</summary>
    public const string BoundedI06Sql =
        """
        WITH per_date AS (SELECT e.company_id, e.posting_date, l.amount AS ledger_amount, 0::numeric AS cost
                          FROM kernel.journal_line l
                                   JOIN kernel.journal_entry e ON e.id = l.journal_entry_id
                          WHERE l.account_role = 'INVENTORY' AND e.company_id = @company AND e.posting_date <= @end
                          UNION ALL
                          SELECT company_id, posting_date, 0, cost_amount
                          FROM kernel.inventory_entry
                          WHERE company_id = @company AND posting_date <= @end),
             totals AS (SELECT company_id, posting_date, sum(ledger_amount) AS ledger_amount, sum(cost) AS cost
                        FROM per_date
                        GROUP BY company_id, posting_date),
             cumulative AS (SELECT company_id,
                                   posting_date,
                                   sum(ledger_amount) OVER (PARTITION BY company_id ORDER BY posting_date) AS ledger_balance,
                                   sum(cost) OVER (PARTITION BY company_id ORDER BY posting_date) AS inventory_cost
                            FROM totals)
        SELECT company_id, posting_date, ledger_balance, inventory_cost, ledger_balance - inventory_cost AS difference
        FROM cumulative
        WHERE ledger_balance <> inventory_cost
        ORDER BY company_id, posting_date
        """;

    /// <summary>I-06 (P6-9): the first posting date up to <paramref name="end"/> at which the company does not reconcile, or null when it does at every date.</summary>
    public static async Task<InventoryReconciliationFailure?> FirstI06FailureAsync(IUnitOfWork unitOfWork, Guid companyId, BusinessDate end, CancellationToken cancellationToken)
    {
        IReadOnlyList<InventoryReconciliationFailure> rows = await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            BoundedI06Sql + "\nLIMIT 1",
            new Dictionary<string, object?> { ["company"] = companyId, ["end"] = end.Value },
            reader => new InventoryReconciliationFailure(
                reader.GetGuid(0),
                new BusinessDate(reader.GetFieldValue<DateOnly>(1)),
                reader.GetDecimal(2),
                reader.GetDecimal(3),
                reader.GetDecimal(4)),
            cancellationToken);
        return rows.Count == 0 ? null : rows[0];
    }
}
