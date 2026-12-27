using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Settings;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Organisation;

/// <summary>GET the latest invariant check run (INVARIANT_RUN.READ; milestone 2 step 14; D-80, P14-8).</summary>
internal sealed class GetLatestInvariantRunHandler : IQueryHandler<GetLatestInvariantRun, InvariantRunView>
{
    private const string NotFound = "invariant_run_not_found";

    public async Task<Result<InvariantRunView>> HandleAsync(GetLatestInvariantRun query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        if (query.CompanyId is { } company && await OrganisationStore.FindCompanyAsync(context.UnitOfWork, company, cancellationToken) is null)
        {
            return Error.NotFound(OrganisationErrors.CompanyNotFound, $"Company {company} does not exist.");
        }

        InvariantRunView? run = await InvariantRunStore.LatestAsync(context.UnitOfWork, query.CompanyId, cancellationToken);
        return run is null ? Error.NotFound(NotFound, "The invariant check has not run yet.") : run;
    }
}

/// <summary>
/// The guard of FISCAL_PERIOD.CLOSE on the latest invariant check run (R-DOC-01, D-80, P14-7): refused while that run has a finding of
/// the company or one without a company, and otherwise while it finished longer ago than fiscal_period.invariant_check_max_age_hours
/// allows. Before the first run nothing is refused. At most one of the two codes is given, the finding first.
/// </summary>
internal static class InvariantCheckGuard
{
    public const string Failed = "invariant_check_failed";
    public const string Stale = "invariant_check_stale";

    public static async Task<Error?> CheckAsync(IUnitOfWork unitOfWork, ISettingsReader settings, FiscalPeriodView period, DateTimeOffset now, CancellationToken cancellationToken)
    {
        InvariantRunView? run = await InvariantRunStore.LatestAsync(unitOfWork, period.CompanyId, cancellationToken);
        if (run is null)
        {
            return null;
        }

        string finished = run.FinishedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        Dictionary<string, string> details = new(StringComparer.Ordinal) { ["runId"] = run.Id.ToString(), ["finishedAt"] = finished };
        if (run.Findings.Count > 0)
        {
            string invariants = string.Join(",", run.Findings.Select(finding => finding.InvariantId).Distinct(StringComparer.Ordinal));
            details["invariants"] = invariants;
            return Error.Rule(OrganisationErrors.RuleGuard, Failed,
                $"Fiscal period {period.PeriodNumber} ending {period.EndDate} cannot be closed: the latest invariant check run, finished {finished}, found violations of {invariants} that count for the company (D-80).",
                details);
        }

        // The age is measured against the clock the pipeline gives the command; the run's time is the database's (P14-7).
        int hours = await settings.GetIntegerAsync(unitOfWork, SettingKeys.InvariantCheckMaxAgeHours, SettingTarget.Installation, cancellationToken);
        if (hours == 0 || now - run.FinishedAt <= TimeSpan.FromHours(hours))
        {
            return null;
        }

        details["maxAgeHours"] = hours.ToString(CultureInfo.InvariantCulture);
        return Error.Rule(OrganisationErrors.RuleGuard, Stale,
            $"Fiscal period {period.PeriodNumber} ending {period.EndDate} cannot be closed: the latest invariant check run finished {finished}, longer ago than the {hours} hours that {SettingKeys.InvariantCheckMaxAgeHours} allows (D-80).",
            details);
    }
}

/// <summary>Raw SQL on the unit of work as themis_kernel (R-DB-01), which may only read what the invariant check program stored (P14-5).</summary>
internal static class InvariantRunStore
{
    /// <summary>
    /// The run that finished last, with every finding, or for a company with its own findings and those without a company; read in one
    /// statement. Row-level security applies the same limit in a company's context (D-79).
    /// </summary>
    public static async Task<InvariantRunView?> LatestAsync(IUnitOfWork unitOfWork, Guid? companyId, CancellationToken cancellationToken)
    {
        Dictionary<string, object?> parameters = [];
        string scope = string.Empty;
        if (companyId is { } company)
        {
            parameters["company"] = company;
            scope = "AND (f.company_id = @company OR f.company_id IS NULL)";
        }

        IReadOnlyList<(InvariantRunView Run, InvariantFindingView? Finding)> rows = await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            $"""
            SELECT r.id, r.started_at, r.finished_at, r.runner_version, r.query_hash, f.id, f.invariant_id, f.company_id, f.row_count, f.sample
            FROM (SELECT * FROM kernel.invariant_run ORDER BY finished_at DESC, id DESC LIMIT 1) r
                     LEFT JOIN kernel.invariant_finding f ON f.run_id = r.id {scope}
            ORDER BY f.invariant_id COLLATE "C", f.company_id NULLS FIRST
            """,
            parameters, Read, cancellationToken);
        if (rows.Count == 0)
        {
            return null;
        }

        InvariantFindingView[] findings = [.. rows.Select(row => row.Finding).OfType<InvariantFindingView>()];
        return rows[0].Run with { FindingCount = findings.Length, Findings = findings };
    }

    private static (InvariantRunView Run, InvariantFindingView? Finding) Read(DbDataReader reader)
    {
        InvariantRunView run = new(reader.GetGuid(0), reader.GetFieldValue<DateTimeOffset>(1), reader.GetFieldValue<DateTimeOffset>(2), reader.GetString(3), reader.GetString(4), 0, []);
        InvariantFindingView? finding = reader.IsDBNull(5)
            ? null
            : new(reader.GetGuid(5), reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetGuid(7), reader.GetInt64(8), JsonSerializer.Deserialize<IReadOnlyList<IReadOnlyDictionary<string, string?>>>(reader.GetString(9))!);
        return (run, finding);
    }
}
