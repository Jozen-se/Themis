using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Contracts.Organisation;

/// <summary>
/// FISCAL_YEAR.CREATE, the Specification's CREATE_YEAR (milestone 2 step 6 brief, Build item 4; P6-1, P6-5, P6-11, P6-13):
/// only appends. The company's first year takes its start date (the first day of a month), its number of months (1 to 18)
/// and the JOURNAL_ENTRY prefix template and padding, and must end on the last day before a month equal to
/// fiscal_year_start_month; a later year starts the day after the company's latest year, runs 12 months and takes none of
/// those four (400, fiscal_year_argument_not_allowed). The code is unique per company (422 under R-MD-05,
/// fiscal_year_code_exists). Creates the periods, all Open, and for each document type with a PerFiscalYear series in the
/// company a series for the new year copied from that type's latest series (prefix from the template, same template,
/// padding and gapless flag, next_number 1). When the company had no period that is not Closed, the D-71 completeness check
/// runs after the inserts (R-PP-05). Every series format, the first year's and each copied one, fits the number columns: the
/// expanded prefix plus the wider of the padding and 19 digits is at most 40 characters (400 number_format_too_long, P6-17), and a
/// first year's padding is 0 to 18 (400 padding_out_of_range, P6-22). The new prefix of each copied series differs
/// from every existing prefix of its document type in the company (P11-14; 422 under R-DOC-01, number_series_prefix_taken, P6-21, owner 2026-12-18).
/// Company scope and Sensitive. Takes the company row FOR UPDATE (class 1b) first, and reads fiscal_year_start_month and the
/// latest year in statements after it.
/// </summary>
[CommandRules("R-DOC-01", "R-DOC-08", "R-MD-05", "R-MD-06", "R-PP-05", "R-LED-08", "D-52", "D-71")]
[CommandAudits("FiscalYear", "FiscalPeriod", "NumberSeries")]
[CommandEvents("FISCAL_YEAR_CREATED", "FISCAL_PERIOD_CREATED", "NUMBER_SERIES_CREATED")]
[CommandErrors("date_out_of_range", "company_required", "code_required", "fiscal_year_length_invalid", "prefix_template_invalid", "padding_out_of_range", "prefix_too_long", "number_format_too_long", "fiscal_year_argument_not_allowed", "company_unknown", "fiscal_year_code_exists", "fiscal_year_end_not_aligned", "number_series_missing", "number_series_prefix_taken", "posting_profile_incomplete")]
[Command("FISCAL_YEAR.CREATE")]
[ScopeKinds(ScopeKind.Company)]
public sealed record CreateFiscalYear(
    Guid CompanyId,
    Code? Code,
    BusinessDate? StartDate = null,
    int? Months = null,
    string? JournalEntryPrefixTemplate = null,
    int? JournalEntryPadding = null) : ICommand<FiscalYearView>, IScopedRequest
{
    public RequestScope Scope => RequestScope.ForCompany(CompanyId);
}

/// <summary>
/// FISCAL_PERIOD.SOFT_CLOSE (step 6 brief, Build item 5; P6-1, P6-13): Open to SoftClosed on the current version. Rejected under
/// R-PP-05 (posting_profile_incomplete) when VALIDATE_POSTING_PROFILE reports a gap; no order guard, so any Open period may be
/// soft-closed (P6-10). A wrong state is 422 under R-DOC-01. Locks its period row by its versioned update (class 1: status and
/// version only, never a key column), then the company row FOR UPDATE (class 1b). Company scope and Sensitive.
/// </summary>
[CommandRules("R-DOC-01", "R-PP-05", "R-API-02", "R-LED-04", "R-LED-08", "D-71")]
[CommandAudits("FiscalPeriod")]
[CommandEvents("FISCAL_PERIOD_SOFT_CLOSED")]
[CommandErrors("fiscal_period_not_found", "version_stale", "transition_not_allowed", "posting_profile_incomplete")]
[Command("FISCAL_PERIOD.SOFT_CLOSE")]
[ScopeKinds(ScopeKind.Company)]
public sealed record SoftCloseFiscalPeriod(Guid Id, long ExpectedVersion) : ICommand<FiscalPeriodView>, IVersionedCommand;

/// <summary>
/// FISCAL_PERIOD.REOPEN (step 6 brief, Build item 5; P6-10, P6-12): SoftClosed to Open on the current version, with a reason of at
/// most 500 characters (400, reason_required and reason_too_long) kept in the audit event's changes and in the event. No R-PP-05
/// check: it only leaves SoftClosed, and Closed periods are final in v1 (R-PER-01). Locks as SOFT_CLOSE. Company scope and
/// Sensitive; its conflict pair with MANUAL_JOURNAL.POST is in effect since step 11 added that permission (P6-12, P11-2).
/// </summary>
[CommandRules("R-DOC-01", "R-API-02", "R-PER-01", "R-LED-08", "R-SEC-02")]
[CommandAudits("FiscalPeriod")]
[CommandEvents("FISCAL_PERIOD_REOPENED")]
[CommandErrors("reason_required", "reason_too_long", "fiscal_period_not_found", "version_stale", "transition_not_allowed")]
[Command("FISCAL_PERIOD.REOPEN")]
[ScopeKinds(ScopeKind.Company)]
public sealed record ReopenFiscalPeriod(Guid Id, string? Reason, long ExpectedVersion) : ICommand<FiscalPeriodView>, IVersionedCommand;

/// <summary>
/// FISCAL_PERIOD.CLOSE (step 6 brief, Build item 5; P6-1, P6-9, P6-13): SoftClosed to Closed on the current version, final in v1
/// (R-PER-01). Under the company row lock: every earlier period of the company, in any year, is Closed (R-DOC-01,
/// fiscal_period_earlier_not_closed); I-06 holds for the company at every posting date up to the period's end (R-DOC-01,
/// reconciliation_failed, naming the invariant and the first failing date); I-07 is a named step that checks nothing until
/// receivables exist (Phase 2); once an invariant check run exists (D-80), the latest one has no finding for the company and none
/// without a company (R-DOC-01, invariant_check_failed, naming the invariants) and is not older than
/// fiscal_period.invariant_check_max_age_hours (R-DOC-01, invariant_check_stale); a run that finished more than five
/// minutes after the command's time is disregarded, and when every run is, CLOSE is refused with invariant_check_stale whatever the setting says. Locks as SOFT_CLOSE and holds the company row through its I-06 scan. Company scope and Sensitive.
/// </summary>
[CommandRules("R-DOC-01", "R-PER-01", "R-API-02", "R-LED-08", "I-06", "I-07")]
[CommandAudits("FiscalPeriod")]
[CommandEvents("FISCAL_PERIOD_CLOSED")]
[CommandErrors("fiscal_period_not_found", "version_stale", "transition_not_allowed", "fiscal_period_earlier_not_closed", "reconciliation_failed", "invariant_check_failed", "invariant_check_stale")]
[Command("FISCAL_PERIOD.CLOSE")]
[ScopeKinds(ScopeKind.Company)]
public sealed record CloseFiscalPeriod(Guid Id, long ExpectedVersion) : ICommand<FiscalPeriodView>, IVersionedCommand;

/// <summary>A fiscal period as the commands and FISCAL_YEAR.READ return it; the version is the ETag of the period commands (R-API-02).</summary>
public sealed record FiscalPeriodView(
    Guid Id,
    Guid FiscalYearId,
    Guid CompanyId,
    int PeriodNumber,
    BusinessDate StartDate,
    BusinessDate EndDate,
    FiscalPeriodStatus Status,
    long Version) : IVersionedResult;

/// <summary>A fiscal year with its periods in period number order (Specification, FiscalYear); the version is the year's ETag.</summary>
public sealed record FiscalYearView(
    Guid Id,
    Guid CompanyId,
    Code Code,
    BusinessDate StartDate,
    BusinessDate EndDate,
    FiscalYearStatus Status,
    long Version,
    IReadOnlyList<FiscalPeriodView> Periods) : IVersionedResult;

/// <summary>GET /v1/kernel/fiscal-years/{id} (FISCAL_YEAR.READ): a year with its periods; the scope is its company, resolved after load; a missing year is 404.</summary>
[Query("FISCAL_YEAR.READ")]
[ScopeKinds(ScopeKind.Company)]
public sealed record GetFiscalYear(Guid Id) : IQuery<FiscalYearView>;

/// <summary>GET /v1/kernel/companies/{companyId}/fiscal-years (FISCAL_YEAR.READ): the company's years with their periods, ordered by start date, at most the step 3 list limit.</summary>
[Query("FISCAL_YEAR.READ")]
[ScopeKinds(ScopeKind.Company)]
public sealed record ListFiscalYears(Guid CompanyId) : IQuery<IReadOnlyList<FiscalYearView>>, IScopedRequest
{
    public RequestScope Scope => RequestScope.ForCompany(CompanyId);
}

/// <summary>The fiscal year and period routes (step 6 brief, Build items 4 and 5; Build Brief, API conventions).</summary>
public static class FiscalYearRoutes
{
    public const string Years = "/v1/kernel/fiscal-years";
    public const string Year = "/v1/kernel/fiscal-years/{id}";
    public const string CompanyYears = "/v1/kernel/companies/{companyId}/fiscal-years";
    public const string PeriodSoftClose = "/v1/kernel/fiscal-periods/{id}/soft-close";
    public const string PeriodReopen = "/v1/kernel/fiscal-periods/{id}/reopen";
    public const string PeriodClose = "/v1/kernel/fiscal-periods/{id}/close";

    /// <summary>The command routes the composition root maps through the kernel pipeline.</summary>
    public static IReadOnlyList<ICommandRoute> Commands { get; } =
    [
        new CommandRoute<CreateFiscalYear, FiscalYearView>(Years),
        new CommandRoute<SoftCloseFiscalPeriod, FiscalPeriodView>(PeriodSoftClose),
        new CommandRoute<ReopenFiscalPeriod, FiscalPeriodView>(PeriodReopen),
        new CommandRoute<CloseFiscalPeriod, FiscalPeriodView>(PeriodClose),
    ];
}
