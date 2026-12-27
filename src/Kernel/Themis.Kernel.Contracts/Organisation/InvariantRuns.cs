using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;

namespace Themis.Kernel.Contracts.Organisation;

/// <summary>
/// GET /v1/kernel/invariant-runs/latest?companyId= (INVARIANT_RUN.READ; milestone 2 step 14; D-80, P14-8): the latest run of the
/// invariant check program, by the time it finished, with the findings the caller may see and their number. Without companyId the scope
/// is the installation and every finding shows; with it the scope is that company, and its own findings and those without a company
/// show. INVARIANT_RUN.READ is therefore installation-wide wherever it is assigned, as SETTING.SET is (R-SEC-01, RR-52): a holder in any
/// company can read the findings of every company. 404 invariant_run_not_found before the first run; a company the caller has no
/// assignment in, or that does not exist, is 403 out_of_scope.
/// </summary>
[Query("INVARIANT_RUN.READ")]
[ScopeKinds(ScopeKind.Installation, ScopeKind.Company)]
public sealed record GetLatestInvariantRun(Guid? CompanyId = null) : IQuery<InvariantRunView>, IScopedRequest
{
    public RequestScope Scope => CompanyId is { } company ? RequestScope.ForCompany(company) : RequestScope.Installation;
}

/// <summary>A run of the invariant check program as it stored it (D-80). <c>findingCount</c> counts the findings shown, not those of other companies.</summary>
public sealed record InvariantRunView(
    Guid Id,
    DateTimeOffset StartedAt,
    DateTimeOffset FinishedAt,
    string RunnerVersion,
    string QueryHash,
    int FindingCount,
    IReadOnlyList<InvariantFindingView> Findings);

/// <summary>
/// The violating rows of one invariant in one company, or without a company, which counts for every company: their number, and the first
/// 20 as the query returned them, each value as text and a missing value as null.
/// </summary>
public sealed record InvariantFindingView(
    Guid Id,
    string InvariantId,
    Guid? CompanyId,
    long RowCount,
    IReadOnlyList<IReadOnlyDictionary<string, string?>> Sample);

/// <summary>The invariant run route (P14-8; Build Brief, API conventions).</summary>
public static class InvariantRunRoutes
{
    public const string Latest = "/v1/kernel/invariant-runs/latest";
}
