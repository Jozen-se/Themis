using System.Runtime.InteropServices;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;

namespace Themis.Kernel.Contracts.Documents;

/// <summary>
/// NUMBER_SERIES.CREATE (milestone 2 step 6 brief, Build item 2; P6-6, P6-13): a company series of a document type that is not
/// numbering-only (400 number_series_type_not_allowed, the owner's answer of 2026-12-18): JOURNAL_ENTRY series come only from
/// FISCAL_YEAR.CREATE and the PARTY series is installation-level. A MANUAL_JOURNAL series is PerFiscalYear and a series of any
/// other type Continuous (400 number_series_scope_not_allowed otherwise; D-75, step 11). A PerFiscalYear request names a fiscal
/// year of the company (400 fiscal_year_unknown) and a prefix template (400 prefix_template_required, prefix_template_invalid) and
/// no prefix (400 number_series_field_fixed), and starts at 1; its prefix is the template expanded with that year's code, and one
/// that another series of the type already has is a 422 under R-DOC-01 (number_series_prefix_taken). A Continuous request names
/// neither (400 number_series_field_fixed, prefix_template_not_allowed). There is one series per company, document type and fiscal
/// year (422 under R-MD-05, number_series_exists, also when the unique index finds it in a race), with a prefix of
/// at most 40 characters, a padding of 0 to 18 (P6-22) that the request always carries (400 padding_required when absent,
/// P6-15, extended to CREATE by the owner 2026-12-18), a prefix plus the wider of the padding and 19 digits of at most 40 characters
/// (number_format_too_long, P6-17) and a start number of at least 1 and below 10^18 (P6-18), 400 otherwise (owner 2026-12-18). The gapless flag is copied
/// from the document type. Company scope and Sensitive. Takes the company row FOR UPDATE (class 1b).
/// </summary>
[CommandRules("R-MD-05", "R-DOC-01", "R-DOC-07", "R-LED-08", "RR-45", "D-75")]
[CommandAudits("NumberSeries")]
[CommandEvents("NUMBER_SERIES_CREATED")]
[CommandErrors("start_number_required", "series_scope_required", "company_required", "document_type_required", "document_type_unknown", "number_series_type_not_allowed", "number_series_scope_not_allowed", "padding_required", "prefix_too_long", "padding_out_of_range", "number_format_too_long", "start_number_out_of_range", "number_series_field_fixed", "prefix_template_required", "prefix_template_invalid", "prefix_template_not_allowed", "company_unknown", "fiscal_year_unknown", "number_series_exists", "number_series_prefix_taken")]
[Command("NUMBER_SERIES.CREATE")]
[ScopeKinds(ScopeKind.Company)]
public sealed record CreateNumberSeries(
    Guid CompanyId,
    string DocumentType,
    // Specification, "Formats, for every command that sets one": an absent prefix means none, so it is optional under R-API-05. The
    // attributes stand for "= null", which C# refuses before a parameter without a default; the OpenAPI description reads them.
    [Optional, DefaultParameterValue(null)] string? Prefix,
    int? Padding,
    [property: RequiredMember] long? StartNumber = null,
    [property: RequiredMember] NumberSeriesScope? SeriesScope = null,
    Guid? FiscalYearId = null,
    string? PrefixTemplate = null) : ICommand<NumberSeriesView>, IScopedRequest
{
    public RequestScope Scope => RequestScope.ForCompany(CompanyId);
}

/// <summary>
/// NUMBER_SERIES.UPDATE (step 6 brief, Build item 2; P6-2, P6-6, P6-13): the format of a company series on its current version
/// (R-API-02). The command carries the whole format, as COMPANY.UPDATE does (owner, 2026-12-18): an absent padding is a 400
/// (padding_required).
/// A Continuous series takes a prefix (absent means none) and no template (400 prefix_template_not_allowed); a gapless one keeps its
/// prefix and padding once next_number is above 1 (422 under R-DOC-01, number_series_format_fixed), other series may change them
/// at any time.
/// A PerFiscalYear series (P6-19, owner 2026-12-18) takes its prefix only from its template: the request carries the template (400
/// prefix_template_required when absent) and no prefix (400 number_series_field_fixed). While next_number is 1 its prefix is the
/// template expanded with its own fiscal year code; once a number is taken its prefix and padding stay (422 under R-DOC-01,
/// number_series_format_fixed) and the template applies to later years only. A re-expanded prefix equal to the prefix of another
/// series of the same type of the company is a 422 under R-DOC-01 (number_series_prefix_taken, P6-21, owner 2026-12-18). A new template is accepted only on the type's latest
/// PerFiscalYear series, which the next FISCAL_YEAR.CREATE copies (400 prefix_template_not_allowed otherwise). A template contains
/// {fiscal_year} exactly once and ends with a character that is not a digit (400 prefix_template_invalid).
/// Every format fits the number columns: the expanded prefix plus the wider of the padding and 19 digits is at most 40 characters
/// (400 number_format_too_long, P6-17); a padding is 0 to 18 (400 padding_out_of_range, P6-22); a prefix over 40 characters is a 400 (prefix_too_long). The document type, scope, gapless
/// flag and next_number never change by command (400, number_series_field_fixed). Takes the company row FOR UPDATE (class 1b),
/// then locks its own row by its versioned update in class Last (P6-2), never class 1. The scope is the series' company; an
/// installation-level series is not found here (INSTALLATION_NUMBER_SERIES.UPDATE).
/// </summary>
[CommandRules("R-API-02", "R-DOC-01", "R-DOC-07", "R-LED-08")]
[CommandAudits("NumberSeries")]
[CommandEvents("NUMBER_SERIES_UPDATED")]
[CommandErrors("number_series_field_fixed", "padding_required", "prefix_too_long", "padding_out_of_range", "number_format_too_long", "prefix_template_invalid", "number_series_not_found", "version_stale", "prefix_template_required", "prefix_template_not_allowed", "number_series_format_fixed", "number_series_prefix_taken")]
[Command("NUMBER_SERIES.UPDATE")]
[ScopeKinds(ScopeKind.Company)]
public sealed record UpdateNumberSeries(
    Guid Id,
    long ExpectedVersion,
    // Specification, "Formats, for every command that sets one": an absent prefix means none, so it is optional under R-API-05. The
    // attributes stand for "= null", which C# refuses before a parameter without a default; the OpenAPI description reads them.
    [Optional, DefaultParameterValue(null)] string? Prefix,
    int? Padding,
    string? PrefixTemplate = null,
    string? DocumentType = null,
    NumberSeriesScope? SeriesScope = null,
    bool? Gapless = null,
    long? NextNumber = null) : ICommand<NumberSeriesView>, IVersionedCommand;

/// <summary>
/// INSTALLATION_NUMBER_SERIES.UPDATE (step 6 brief, Build item 2; P6-6): the prefix and the padding of an installation-level
/// series, today the PARTY series, on its current version (R-API-02). It carries the whole format (P6-15, owner 2026-12-18): an
/// absent prefix means none, an absent padding is a 400 (padding_required), and the format fits the number column (P6-17). The
/// PARTY series is not gapless, so its format may change at any time. Locks only its own row by its versioned update. The fixed fields and the prefix limit are those of
/// NUMBER_SERIES.UPDATE; a template is never accepted (prefix_template_not_allowed). Installation scope and Sensitive.
/// </summary>
[CommandRules("R-API-02", "R-DOC-01")]
[CommandAudits("NumberSeries")]
[CommandEvents("NUMBER_SERIES_UPDATED")]
[CommandErrors("number_series_field_fixed", "padding_required", "prefix_too_long", "padding_out_of_range", "number_format_too_long", "prefix_template_not_allowed", "number_series_not_found", "version_stale", "number_series_format_fixed")]
[Command("INSTALLATION_NUMBER_SERIES.UPDATE")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record UpdateInstallationNumberSeries(
    Guid Id,
    long ExpectedVersion,
    // Specification, "Formats, for every command that sets one": an absent prefix means none, so it is optional under R-API-05. The
    // attributes stand for "= null", which C# refuses before a parameter without a default; the OpenAPI description reads them.
    [Optional, DefaultParameterValue(null)] string? Prefix,
    int? Padding,
    string? PrefixTemplate = null,
    string? DocumentType = null,
    NumberSeriesScope? SeriesScope = null,
    bool? Gapless = null,
    long? NextNumber = null) : ICommand<NumberSeriesView>, IVersionedCommand, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>A number series as the commands and reads return it (Specification, NumberSeries); the version is the ETag (R-API-02) and does not move when a number is taken (P6-2).</summary>
public sealed record NumberSeriesView(
    Guid Id,
    Guid? CompanyId,
    string DocumentType,
    NumberSeriesScope SeriesScope,
    Guid? FiscalYearId,
    string? Prefix,
    string? PrefixTemplate,
    int Padding,
    long NextNumber,
    bool Gapless,
    long Version) : IVersionedResult;

/// <summary>GET /v1/kernel/number-series/{id} (NUMBER_SERIES.READ): a company series; the scope is its company, resolved after load; a missing or installation-level series is 404.</summary>
[Query("NUMBER_SERIES.READ")]
[ScopeKinds(ScopeKind.Company)]
public sealed record GetNumberSeries(Guid Id) : IQuery<NumberSeriesView>;

/// <summary>GET /v1/kernel/companies/{companyId}/number-series (NUMBER_SERIES.READ): the company's series, ordered by document type, fiscal year start and id, at most the step 3 list limit.</summary>
[Query("NUMBER_SERIES.READ")]
[ScopeKinds(ScopeKind.Company)]
public sealed record ListNumberSeries(Guid CompanyId) : IQuery<IReadOnlyList<NumberSeriesView>>, IScopedRequest
{
    public RequestScope Scope => RequestScope.ForCompany(CompanyId);
}

/// <summary>GET /v1/kernel/installation-number-series/{id} (INSTALLATION_NUMBER_SERIES.READ): an installation-level series, read for its version before an update (F-5); a company series is 404 here.</summary>
[Query("INSTALLATION_NUMBER_SERIES.READ")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record GetInstallationNumberSeries(Guid Id) : IQuery<NumberSeriesView>, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>GET /v1/kernel/installation-number-series (INSTALLATION_NUMBER_SERIES.READ): every installation-level series, ordered by document type.</summary>
[Query("INSTALLATION_NUMBER_SERIES.READ")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record ListInstallationNumberSeries : IQuery<IReadOnlyList<NumberSeriesView>>, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>The number series routes (step 6 brief, Build item 2; Build Brief, API conventions).</summary>
public static class NumberSeriesRoutes
{
    public const string Series = "/v1/kernel/number-series";
    public const string SeriesItem = "/v1/kernel/number-series/{id}";
    public const string SeriesUpdate = "/v1/kernel/number-series/{id}/update";
    public const string CompanySeries = "/v1/kernel/companies/{companyId}/number-series";
    public const string InstallationSeries = "/v1/kernel/installation-number-series";
    public const string InstallationSeriesItem = "/v1/kernel/installation-number-series/{id}";
    public const string InstallationSeriesUpdate = "/v1/kernel/installation-number-series/{id}/update";

    /// <summary>The command routes the composition root maps through the kernel pipeline.</summary>
    public static IReadOnlyList<ICommandRoute> Commands { get; } =
    [
        new CommandRoute<CreateNumberSeries, NumberSeriesView>(Series),
        new CommandRoute<UpdateNumberSeries, NumberSeriesView>(SeriesUpdate),
        new CommandRoute<UpdateInstallationNumberSeries, NumberSeriesView>(InstallationSeriesUpdate),
    ];
}
