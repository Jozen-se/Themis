using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Contracts.Organisation;

/// <summary>
/// CHART_OF_ACCOUNTS.CREATE (milestone 2 step 3 brief, item 1): the header of a chart, installation-level, so
/// companies can share it (Specification, ChartOfAccounts). The code is unique per installation (R-MD-05) and never
/// changes (R-MD-06). Installation scope (D-47, RR-52).
/// </summary>
[CommandRules("R-MD-05", "RR-45", "RR-52")]
[CommandAudits("ChartOfAccounts")]
[CommandEvents("CHART_OF_ACCOUNTS_CREATED")]
[CommandErrors("code_required", "name_required", "name_too_long", "template_too_long", "chart_of_accounts_code_duplicate")]
[Command("CHART_OF_ACCOUNTS.CREATE")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record CreateChartOfAccounts(Code Code, string Name, string? Template = null) : ICommand<ChartOfAccountsView>, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>
/// CHART_OF_ACCOUNTS.UPDATE (step 3 brief, item 1): name and template on the current version (R-API-02). A code in
/// the body that differs from the stored one is rejected under R-MD-06; an equal one is ignored.
/// </summary>
[CommandRules("R-API-02", "R-MD-06")]
[CommandAudits("ChartOfAccounts")]
[CommandEvents("CHART_OF_ACCOUNTS_UPDATED")]
[CommandErrors("name_required", "name_too_long", "template_too_long", "chart_of_accounts_not_found", "version_stale", "chart_of_accounts_code_fixed")]
[Command("CHART_OF_ACCOUNTS.UPDATE")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record UpdateChartOfAccounts(Guid Id, string Name, long ExpectedVersion, string? Template = null, Code? Code = null) : ICommand<ChartOfAccountsView>, IVersionedCommand;

/// <summary>A chart of accounts header as the API returns it; the ETag is the version (R-API-02).</summary>
public sealed record ChartOfAccountsView(Guid Id, Code Code, string Name, string? Template, long Version) : IVersionedResult;

/// <summary>
/// COMPANY.CREATE (step 3 brief, item 3; D-64, D-65): every attribute of the Specification's Company except
/// payment_tolerance (Phase 2). The rounding mode defaults to the company.rounding_mode setting definition when
/// left out; the VAT rounding level is required while D-10 is open. The command also creates the company's own
/// party from the legal name, organisation number, VAT number and country, numbered from the installation-level
/// PARTY series (D-64). Installation scope (D-47, RR-52).
/// Since milestone 2 step 8c (D-73, P8-8, P8-10, P8-15): the command takes the party duplicate check lock first (Lock order,
/// class 0), runs the R-MD-05 checks and then the R-MD-01 duplicate check on every active key, with the same override as
/// PARTY.CREATE (overrideDuplicate, overrideReason; PARTY.OVERRIDE_DUPLICATE checked at installation scope only on a match).
/// With partyId and partyVersion it links an existing party in place of creating one: an Organisation, Active, not
/// anonymised, whose country and normalised organisation number equal the command's (otherwise 422 under R-DOC-01,
/// party_not_linkable, with the reason in the details), and not another company's own party (R-MD-05,
/// party_already_company_party). The party's name, organisation number as written and VAT number then follow the command by
/// a versioned update (412 when partyVersion is stale) with PARTY_UPDATED; no party number is taken, and the check leaves the
/// linked party out.
/// </summary>
[CommandRules("D-64", "D-65", "D-73", "R-MD-01", "R-MD-05", "R-DOC-01", "R-DOC-08", "R-SEC-01", "R-LED-08", "RR-45")]
[CommandAudits("Party", "Company")]
[CommandEvents("PARTY_CREATED", "PARTY_UPDATED", "COMPANY_CREATED")]
[CommandErrors("number_already_issued", "fiscal_year_start_month_required", "code_required", "legal_name_required", "legal_name_too_long", "organisation_number_required", "organisation_number_too_long", "organisation_number_invalid", "vat_number_too_long", "time_zone_required", "time_zone_invalid", "country_code_required", "base_currency_required", "fiscal_year_start_month_out_of_range", "chart_of_accounts_required", "tax_rounding_level_required", "reason_required", "reason_too_long", "override_reason_without_override", "party_version_required", "party_version_without_party", "base_currency_unknown", "chart_of_accounts_unknown", "party_not_found", "version_stale", "party_not_linkable", "company_code_duplicate", "organisation_number_duplicate", "party_already_company_party", "duplicate_party", "override_not_permitted", "number_series_missing")]
[Command("COMPANY.CREATE")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record CreateCompany(
    Code Code,
    string LegalName,
    string OrganisationNumber,
    CountryCode CountryCode,
    CurrencyCode BaseCurrency,
    string TimeZone,
    [property: RequiredMember] int? FiscalYearStartMonth,
    Guid ChartOfAccountsId,
    TaxRoundingLevel? TaxRoundingLevel,
    string? VatNumber = null,
    RoundingMode? RoundingMode = null,
    Guid? PartyId = null,
    long? PartyVersion = null,
    bool OverrideDuplicate = false,
    string? OverrideReason = null) : ICommand<CompanyInfo>, IScopedRequest, IDuplicateOverrideRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>
/// COMPANY.UPDATE (step 3 brief, item 4; D-65, R-MD-06): the whole set of changeable attributes on the current
/// version (R-API-02). An attribute R-MD-06 has fixed is rejected with 422 and a code naming it; the code never
/// changes (a differing code in the body is rejected under R-MD-06, an equal one ignored). The company's own party
/// follows the legal name, organisation number, VAT number and country (D-64). The status changes only through
/// COMPANY.DEACTIVATE and COMPANY.REACTIVATE (milestone 2 step 7a); an Inactive company is refused (R-DOC-01,
/// transition_not_allowed, Specification, Changing master data).
/// Since milestone 2 step 8c (D-73, P8-8, P8-9, P8-15): a change of the legal name, organisation number, VAT number or country
/// takes the party duplicate check lock first (Lock order, class 0) and runs the R-MD-01 check on the party keys whose value
/// changes, leaving out the company's own party, with the same override as PARTY.UPDATE.
/// Since milestone 2 step 13, release 13-4 (R-SEC-02, D-78): a change of the time zone takes the access control lock (Lock order,
/// class 0b) and is refused with segregation_of_duties_conflict when, with the new zone, a user who has an assignment in the
/// company that has not ended would hold a conflict pair, also one they hold already for another reason.
/// </summary>
[CommandRules("D-64", "D-65", "D-70", "D-73", "D-78", "R-API-02", "R-MD-01", "R-MD-05", "R-MD-06", "RR-130", "R-DOC-01", "R-SEC-01", "R-SEC-02", "R-LED-08")]
[CommandAudits("Company", "Party")]
[CommandEvents("COMPANY_UPDATED", "PARTY_UPDATED")]
[CommandErrors("fiscal_year_start_month_required", "legal_name_required", "legal_name_too_long", "organisation_number_required", "organisation_number_too_long", "organisation_number_invalid", "vat_number_too_long", "time_zone_required", "time_zone_invalid", "country_code_required", "base_currency_required", "fiscal_year_start_month_out_of_range", "chart_of_accounts_required", "tax_rounding_level_required", "rounding_mode_required", "company_not_found", "version_stale", "base_currency_unknown", "chart_of_accounts_unknown", "organisation_number_duplicate", "company_code_fixed", "company_base_currency_fixed", "company_time_zone_fixed", "company_country_code_fixed", "company_organisation_number_fixed", "company_rounding_mode_fixed", "company_chart_of_accounts_fixed", "company_fiscal_year_start_month_fixed", "transition_not_allowed", "reason_required", "reason_too_long", "override_reason_without_override", "duplicate_party", "override_not_permitted", "segregation_of_duties_conflict")]
[Command("COMPANY.UPDATE")]
[ScopeKinds(ScopeKind.Company)]
public sealed record UpdateCompany(
    Guid Id,
    string LegalName,
    string OrganisationNumber,
    CountryCode CountryCode,
    CurrencyCode BaseCurrency,
    string TimeZone,
    [property: RequiredMember] int? FiscalYearStartMonth,
    Guid ChartOfAccountsId,
    RoundingMode? RoundingMode,
    TaxRoundingLevel? TaxRoundingLevel,
    long ExpectedVersion,
    string? VatNumber = null,
    Code? Code = null,
    bool OverrideDuplicate = false,
    string? OverrideReason = null) : ICommand<CompanyInfo>, IVersionedCommand, IDuplicateOverrideRequest;

/// <summary>
/// SITE.CREATE (step 3 brief, item 6): a site of the company in the body, which is the command's scope (R-SEC-01).
/// The code is unique per company (R-MD-05) and never changes (R-MD-06); the time zone is optional and must be an
/// IANA name (empty means the company's). A site has no status. addressId is optional and names an address of the company's own
/// party (400, address_unknown, address_other_party) that is not anonymised (R-DOC-01, address_anonymised); any purpose and
/// any validity will do (milestone 3 step 3, D-88).
/// </summary>
[CommandRules("D-88", "R-DOC-01", "R-LED-08", "R-MD-05", "R-SEC-01")]
[CommandAudits("Site")]
[CommandEvents("SITE_CREATED")]
[CommandErrors("company_required", "code_required", "name_required", "name_too_long", "time_zone_invalid", "company_unknown", "site_code_duplicate", "address_unknown", "address_other_party", "address_anonymised")]
[Command("SITE.CREATE")]
[ScopeKinds(ScopeKind.Company)]
public sealed record CreateSite(Guid CompanyId, Code Code, string Name, string? TimeZone = null, Guid? AddressId = null) : ICommand<SiteInfo>, IScopedRequest
{
    public RequestScope Scope => RequestScope.ForCompany(CompanyId);
}

/// <summary>
/// SITE.UPDATE (step 3 brief, item 6): name, time zone and address on the current version; the code never changes (R-MD-06). A full
/// replace: a request without addressId clears the site's address (milestone 3 step 3, D-88), which has the checks of SITE.CREATE.
/// </summary>
[CommandRules("D-88", "R-API-02", "R-DOC-01", "R-LED-08", "R-MD-06")]
[CommandAudits("Site")]
[CommandEvents("SITE_UPDATED")]
[CommandErrors("name_required", "name_too_long", "time_zone_invalid", "site_not_found", "version_stale", "site_code_fixed", "address_unknown", "address_other_party", "address_anonymised")]
[Command("SITE.UPDATE")]
[ScopeKinds(ScopeKind.Company)]
public sealed record UpdateSite(Guid Id, string Name, long ExpectedVersion, string? TimeZone = null, Code? Code = null, Guid? AddressId = null) : ICommand<SiteInfo>, IVersionedCommand;

/// <summary>
/// WAREHOUSE.CREATE (step 3 brief, item 7): a warehouse of the site in the body, in the company the body names. The
/// scope is built from the loaded site row (its company and its id), never from the company id in the body; a site
/// that does not exist or belongs to another company than the body names declares the body's company and is a 400
/// (<c>site_unknown</c>, <c>site_other_company</c>) stored as the key's result, never a foreign-key 500 (the RR-102
/// pattern of the settings). The code is unique per company (R-MD-05) and never changes (R-MD-06); status Active at
/// create. Making it the default moves the site's default (Specification, Organisation commands).
/// </summary>
[CommandRules("R-MD-05", "R-SEC-01", "R-DOC-01", "RR-133")]
[CommandAudits("Warehouse")]
[CommandEvents("WAREHOUSE_CREATED", "WAREHOUSE_UPDATED")]
[CommandErrors("is_default_required", "company_required", "site_required", "code_required", "name_required", "name_too_long", "site_unknown", "site_other_company", "warehouse_code_duplicate", "warehouse_default_taken")]
[Command("WAREHOUSE.CREATE")]
[ScopeKinds(ScopeKind.Company, ScopeKind.Site)]
public sealed record CreateWarehouse(Guid CompanyId, Guid SiteId, Code Code, string Name, [property: RequiredMember] bool? IsDefault = null) : ICommand<WarehouseView>;

/// <summary>
/// WAREHOUSE.UPDATE (step 3 brief, item 7): name and default flag on the current version; the site and the code
/// never change (R-MD-06). Setting the default moves it from the site's previous default, which gets its own version,
/// audit event and WAREHOUSE_UPDATED event; clearing it leaves the site without one. The status changes only through
/// WAREHOUSE.BLOCK, UNBLOCK, DEACTIVATE and REACTIVATE (milestone 2 step 7a); an Inactive warehouse is refused (R-DOC-01,
/// transition_not_allowed, Specification, Changing master data).
/// </summary>
[CommandRules("R-API-02", "R-MD-06", "R-DOC-01")]
[CommandAudits("Warehouse")]
[CommandEvents("WAREHOUSE_UPDATED")]
[CommandErrors("is_default_required", "name_required", "name_too_long", "warehouse_not_found", "version_stale", "warehouse_code_fixed", "warehouse_not_active", "warehouse_default_taken", "transition_not_allowed")]
[Command("WAREHOUSE.UPDATE")]
[ScopeKinds(ScopeKind.Site)]
public sealed record UpdateWarehouse(Guid Id, string Name, [property: RequiredMember] bool? IsDefault, long ExpectedVersion, Code? Code = null) : ICommand<WarehouseView>, IVersionedCommand;

/// <summary>
/// WAREHOUSE.BLOCK (milestone 2 step 7a; P7-6, P7-8): Active to Blocked on the current version, with a reason of at most
/// 500 characters kept in the audit event's changes and the WAREHOUSE_BLOCKED payload (D-69). The versioned update of the
/// warehouse row comes first, then the company row FOR UPDATE, so a posting in flight finishes first and a later one sees
/// the block (RR-67). A site's default warehouse is refused (R-DOC-01, warehouse_is_default): the default is cleared or
/// moved first. Item default warehouses are advisory and stay as they are. Scoped to the company and the warehouse's site.
/// </summary>
[CommandRules("R-API-02", "R-DOC-01", "D-69", "RR-67", "R-SEC-01")]
[CommandAudits("Warehouse")]
[CommandEvents("WAREHOUSE_BLOCKED")]
[CommandErrors("reason_required", "reason_too_long", "warehouse_not_found", "version_stale", "transition_not_allowed", "warehouse_is_default")]
[Command("WAREHOUSE.BLOCK")]
[ScopeKinds(ScopeKind.Site)]
public sealed record BlockWarehouse(Guid Id, string? Reason, long ExpectedVersion) : ICommand<WarehouseView>, IVersionedCommand;

/// <summary>WAREHOUSE.UNBLOCK (milestone 2 step 7a, P7-6): Blocked to Active on the current version; no guard and no company row lock.</summary>
[CommandRules("R-API-02", "R-DOC-01", "R-SEC-01")]
[CommandAudits("Warehouse")]
[CommandEvents("WAREHOUSE_UNBLOCKED")]
[CommandErrors("warehouse_not_found", "version_stale", "transition_not_allowed")]
[Command("WAREHOUSE.UNBLOCK")]
[ScopeKinds(ScopeKind.Site)]
public sealed record UnblockWarehouse(Guid Id, long ExpectedVersion) : ICommand<WarehouseView>, IVersionedCommand;

/// <summary>
/// WAREHOUSE.DEACTIVATE (milestone 2 step 7a; P7-5, P7-6): Active or Blocked to Inactive on the current version. The
/// versioned update first, then the company row FOR UPDATE, then the guards, each under R-DOC-01 and read after the lock:
/// not the site's default (warehouse_is_default), no stock on hand or reserved in the warehouse in any status and lot
/// (stock_on_hand), and no document in an open status with the warehouse on its header or a line (open_documents; S5-9, D-90); each
/// names at most 10 rows. Every failing guard is reported.
/// </summary>
[CommandRules("R-API-02", "R-DOC-01", "RR-67", "R-SEC-01")]
[CommandAudits("Warehouse")]
[CommandEvents("WAREHOUSE_DEACTIVATED")]
[CommandErrors("warehouse_not_found", "version_stale", "transition_not_allowed", "warehouse_is_default", "stock_on_hand", "open_documents")]
[Command("WAREHOUSE.DEACTIVATE")]
[ScopeKinds(ScopeKind.Site)]
public sealed record DeactivateWarehouse(Guid Id, long ExpectedVersion) : ICommand<WarehouseView>, IVersionedCommand;

/// <summary>WAREHOUSE.REACTIVATE (milestone 2 step 7a, P7-6): Inactive to Active on the current version; no guard and no company row lock.</summary>
[CommandRules("R-API-02", "R-DOC-01", "R-SEC-01")]
[CommandAudits("Warehouse")]
[CommandEvents("WAREHOUSE_REACTIVATED")]
[CommandErrors("warehouse_not_found", "version_stale", "transition_not_allowed")]
[Command("WAREHOUSE.REACTIVATE")]
[ScopeKinds(ScopeKind.Site)]
public sealed record ReactivateWarehouse(Guid Id, long ExpectedVersion) : ICommand<WarehouseView>, IVersionedCommand;

/// <summary>
/// COMPANY.DEACTIVATE (milestone 2 step 7a; P7-5, P7-7): Active to Inactive on the current version. The versioned update of
/// the company row waits behind a posting's FOR SHARE, then the guards run, each under R-DOC-01 and read after it: no stock
/// on hand or reserved in the company in any status and lot (stock_on_hand), and no document of the
/// company in an open status (open_documents; S5-9, D-90); each names at most 10 rows. The only effect is the status: the company's posting profile
/// rules, fiscal years, periods, number series, items, warehouses and role assignments stay as they are (R-MD-03). While
/// the company is Inactive, postings and document creation are refused (company_not_active); configuration commands stay
/// allowed, and every posting profile change still runs the R-PP-05 check.
/// </summary>
[CommandRules("R-API-02", "R-DOC-01", "R-MD-03", "R-SEC-01")]
[CommandAudits("Company")]
[CommandEvents("COMPANY_DEACTIVATED")]
[CommandErrors("company_not_found", "version_stale", "transition_not_allowed", "stock_on_hand", "open_documents")]
[Command("COMPANY.DEACTIVATE")]
[ScopeKinds(ScopeKind.Company)]
public sealed record DeactivateCompany(Guid Id, long ExpectedVersion) : ICommand<CompanyInfo>, IVersionedCommand;

/// <summary>
/// COMPANY.REACTIVATE (milestone 2 step 7a, P7-7): Inactive to Active on the current version, with no guard: nothing ended
/// when the company was deactivated, so reactivation restores it exactly.
/// </summary>
[CommandRules("R-API-02", "R-DOC-01", "R-SEC-01")]
[CommandAudits("Company")]
[CommandEvents("COMPANY_REACTIVATED")]
[CommandErrors("company_not_found", "version_stale", "transition_not_allowed")]
[Command("COMPANY.REACTIVATE")]
[ScopeKinds(ScopeKind.Company)]
public sealed record ReactivateCompany(Guid Id, long ExpectedVersion) : ICommand<CompanyInfo>, IVersionedCommand;

/// <summary>A warehouse as the commands and queries return it: its site and company, code, name, default flag, status and version (R-API-02).</summary>
public sealed record WarehouseView(Guid Id, Guid SiteId, Guid CompanyId, Code Code, string Name, bool IsDefault, MasterDataStatus Status, long Version) : IVersionedResult;

/// <summary>GET /v1/kernel/charts-of-accounts/{id} (CHART_OF_ACCOUNTS.READ, D-47): installation scope (RR-52).</summary>
[Query("CHART_OF_ACCOUNTS.READ")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record GetChartOfAccounts(Guid Id) : IQuery<ChartOfAccountsView>, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>GET /v1/kernel/charts-of-accounts (CHART_OF_ACCOUNTS.READ): every chart, ordered by code, at most <see cref="OrganisationRoutes.ListLimit"/> rows.</summary>
[Query("CHART_OF_ACCOUNTS.READ")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record ListChartsOfAccounts : IQuery<IReadOnlyList<ChartOfAccountsView>>, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>GET /v1/kernel/companies/{companyId}/sites/{id} (SITE.READ, D-47): the scope is the company in the route, checked before anything is loaded.</summary>
[Query("SITE.READ")]
[ScopeKinds(ScopeKind.Company)]
public sealed record GetSite(Guid CompanyId, Guid Id) : IQuery<SiteInfo>, IScopedRequest
{
    public RequestScope Scope => RequestScope.ForCompany(CompanyId);
}

/// <summary>GET /v1/kernel/companies/{companyId}/sites (SITE.READ): the company's sites, ordered by code, at most <see cref="OrganisationRoutes.ListLimit"/> rows.</summary>
[Query("SITE.READ")]
[ScopeKinds(ScopeKind.Company)]
public sealed record ListSites(Guid CompanyId) : IQuery<IReadOnlyList<SiteInfo>>, IScopedRequest
{
    public RequestScope Scope => RequestScope.ForCompany(CompanyId);
}

/// <summary>
/// GET /v1/kernel/companies/{companyId}/warehouses/{id} (WAREHOUSE.READ, D-47): the scope is the warehouse's site,
/// read from the row, so a site-limited assignment reads the warehouses of its site; a warehouse outside the
/// company is 404.
/// </summary>
[Query("WAREHOUSE.READ")]
[ScopeKinds(ScopeKind.Site)]
public sealed record GetWarehouse(Guid CompanyId, Guid Id) : IQuery<WarehouseView>;

/// <summary>
/// GET /v1/kernel/companies/{companyId}/warehouses?siteId= (WAREHOUSE.READ): the company's warehouses, or one
/// site's when siteId is given, ordered by code, at most <see cref="OrganisationRoutes.ListLimit"/> rows. With a
/// site the scope is that site, so a site-limited assignment lists its own site's warehouses and nothing else
/// (R-SEC-01: without a site it never satisfies the company-scoped list).
/// </summary>
[Query("WAREHOUSE.READ")]
[ScopeKinds(ScopeKind.Company, ScopeKind.Site)]
public sealed record ListWarehouses(Guid CompanyId, Guid? SiteId = null) : IQuery<IReadOnlyList<WarehouseView>>, IScopedRequest
{
    public RequestScope Scope => SiteId is { } site && site != Guid.Empty ? RequestScope.ForSite(CompanyId, site) : RequestScope.ForCompany(CompanyId);
}
