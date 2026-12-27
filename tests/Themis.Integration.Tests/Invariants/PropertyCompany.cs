using System.Globalization;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Organisation;

namespace Themis.Integration.Tests.Invariants;

/// <summary>
/// The companies of the property-based runs (MC-4, merge controls task), test data in the runs' own template database only
/// (docs/development/test-seams.md): the fixture company SE01 in HalfEven, a company whose currency has no decimals, and one
/// in HalfAwayFromZero. The two others are copies of SE01's own rows under their own ids: party, company on the same chart,
/// site, two warehouses, fiscal year 2026 with period 1 Closed, number series, posting profile rules and role assignments.
/// </summary>
internal sealed record PropertyCompany(int Index, string Code, string Currency, string RoundingMode)
{
    /// <summary>A test currency without decimals; the product seeds SEK and EUR only, both with two.</summary>
    public const string CurrencyWithoutDecimals = "JPY";

    /// <summary>The second warehouse of SE01, which the fixture does not have.</summary>
    private static readonly Guid Se01SecondWarehouse = Guid.Parse("00000000-0000-7000-8000-00000000b002");

    /// <summary>
    /// The second poster of the sequences (RR-149): the fixture's organisation administrator, who gets every role the clerk has here, because the fixture has
    /// one user who may post and four-eyes posting needs another one who did not make the document.
    /// </summary>
    public const string SecondPosterSubject = TestUsers.OrganisationAdministratorSubject;

    private static readonly string System = WellKnownUsers.System.Value.ToString();
    private static readonly string Audit = $"now(), '{System}', now(), '{System}'";

    public static IReadOnlyList<PropertyCompany> All { get; } =
    [
        new(0, Milestone1OrganisationFixture.CompanyCode, "SEK", "HalfEven"),
        new(1, "PROP-JPY", CurrencyWithoutDecimals, "HalfEven"),
        new(2, "PROP-AWAY", "SEK", "HalfAwayFromZero"),
    ];

    /// <summary>The currency's minor units, stated here and not read from the database, so that <see cref="CostModel"/> can check the row against it.</summary>
    public int CurrencyDecimals => Currency == CurrencyWithoutDecimals ? 0 : 2;

    public Guid Id => Index == 0 ? Milestone1OrganisationFixture.CompanyId : RowId(1);

    /// <summary>Warehouse 0 is the site's default, which R-DOC-01 lets nobody block or deactivate; warehouse 1 is not.</summary>
    public Guid Warehouse(int index) => (Index, index) switch
    {
        (0, 0) => Milestone1OrganisationFixture.WarehouseId,
        (0, _) => Se01SecondWarehouse,
        _ => RowId(10 + index),
    };

    public Guid Period(int number) => Index == 0 ? Milestone1OrganisationFixture.PeriodId(number) : RowId(100 + number);

    private Guid RowId(int row) => Guid.Parse($"00000000-0000-7000-8000-0000000c{Index}{row.ToString("000", CultureInfo.InvariantCulture)}");

    /// <summary>What the template needs beyond the milestone 1 fixture: the test currency, SE01's second warehouse and mode, and the two other companies.</summary>
    public static string TemplateSql() =>
        $"""
        INSERT INTO kernel.currency (id, code, name, minor_units, created_at, created_by, updated_at, updated_by) VALUES (gen_random_uuid(), '{CurrencyWithoutDecimals}', 'Property fixture currency without decimals', 0, {Audit});
        INSERT INTO kernel.warehouse (id, site_id, company_id, code, name, is_default, status, created_at, created_by, updated_at, updated_by)
        VALUES ('{Se01SecondWarehouse}', '{Milestone1OrganisationFixture.SiteId}', '{Milestone1OrganisationFixture.CompanyId}', 'PROP-W2', 'Property fixture warehouse 2', false, 'Active', {Audit});
        -- RR-74 (milestone 2 step 3): switched before SE01's first posting, which R-MD-06 still allows.
        UPDATE kernel.company SET rounding_mode = '{All[0].RoundingMode}' WHERE id = '{Milestone1OrganisationFixture.CompanyId}';
        {string.Join("\n", All.Skip(1).Select(company => company.CopySql()))}
        INSERT INTO kernel.role_assignment (id, user_id, role_id, company_id, valid_from, valid_to, assigned_by, created_at, created_by, updated_at, updated_by)
        SELECT gen_random_uuid(), '{TestUsers.OrganisationAdministrator}', role_id, company_id, valid_from, valid_to, assigned_by, {Audit} FROM kernel.role_assignment WHERE user_id = '{TestUsers.Clerk}';
        -- R-SEC-03: one user prepares and posts in most sequences; a FourEyesOn step switches the settings on.
        {string.Join("\n", All.Select(company => FourEyesTestSettings.OffSql(company.Id)))}
        """;

    /// <summary>The rows of this company, copied from SE01's.</summary>
    public string CopySql()
    {
        Guid source = Milestone1OrganisationFixture.CompanyId;
        Guid party = RowId(2);
        Guid site = RowId(3);
        Guid year = RowId(4);
        string name = TestPersonalData.Name($"Property company {Code}");
        string number = TestPersonalData.OrganisationNumber($"555555-600{Index}");
        return $"""
            INSERT INTO kernel.party (id, party_number, party_type, name, organisation_number, country_code, language, status, created_at, created_by, updated_at, updated_by)
            SELECT '{party}', '{Code}', party_type, '{name}', '{number}', country_code, language, status, {Audit} FROM kernel.party WHERE id = '{Milestone1OrganisationFixture.CompanyPartyId}';
            INSERT INTO kernel.company (id, code, party_id, legal_name, organisation_number, organisation_number_normalised, country_code, base_currency, time_zone, fiscal_year_start_month, chart_of_accounts_id, rounding_mode, tax_rounding_level, status, created_at, created_by, updated_at, updated_by)
            SELECT '{Id}', '{Code}', '{party}', '{name}', '{number}', '{DuplicateKeys.Normalise(number)}', country_code, '{Currency}', time_zone, fiscal_year_start_month, chart_of_accounts_id, '{RoundingMode}', tax_rounding_level, status, {Audit} FROM kernel.company WHERE id = '{source}';
            INSERT INTO kernel.site (id, company_id, code, name, created_at, created_by, updated_at, updated_by) VALUES ('{site}', '{Id}', 'MAIN', 'Property fixture site', {Audit});
            INSERT INTO kernel.warehouse (id, site_id, company_id, code, name, is_default, status, created_at, created_by, updated_at, updated_by)
            VALUES ('{Warehouse(0)}', '{site}', '{Id}', 'MAIN', 'Property fixture warehouse 1', true, 'Active', {Audit}), ('{Warehouse(1)}', '{site}', '{Id}', 'PROP-W2', 'Property fixture warehouse 2', false, 'Active', {Audit});
            INSERT INTO kernel.fiscal_year (id, company_id, code, start_date, end_date, status, created_at, created_by, updated_at, updated_by)
            SELECT '{year}', '{Id}', code, start_date, end_date, status, {Audit} FROM kernel.fiscal_year WHERE id = '{Milestone1OrganisationFixture.FiscalYearId}';
            INSERT INTO kernel.fiscal_period (id, fiscal_year_id, company_id, period_number, start_date, end_date, status, created_at, created_by, updated_at, updated_by)
            SELECT ('00000000-0000-7000-8000-0000000c{Index}1' || to_char(period_number, 'FM00'))::uuid, '{year}', '{Id}', period_number, start_date, end_date, status, {Audit} FROM kernel.fiscal_period WHERE company_id = '{source}';
            INSERT INTO kernel.number_series (id, company_id, document_type, scope, fiscal_year_id, prefix, prefix_template, padding, next_number, gapless, type_requires_gapless, created_at, created_by, updated_at, updated_by)
            SELECT gen_random_uuid(), '{Id}', document_type, scope, CASE WHEN fiscal_year_id IS NOT NULL THEN '{year}'::uuid END, prefix, prefix_template, padding, 1, gapless, type_requires_gapless, {Audit} FROM kernel.number_series WHERE company_id = '{source}';
            INSERT INTO kernel.posting_profile_rule (id, company_id, account_role, item_posting_group, reason_code, account_id, chart_id, valid_from, valid_to, created_at, created_by, updated_at, updated_by)
            SELECT gen_random_uuid(), '{Id}', account_role, item_posting_group, reason_code, account_id, chart_id, valid_from, valid_to, {Audit} FROM kernel.posting_profile_rule WHERE company_id = '{source}';
            INSERT INTO kernel.role_assignment (id, user_id, role_id, company_id, valid_from, valid_to, assigned_by, created_at, created_by, updated_at, updated_by)
            SELECT gen_random_uuid(), user_id, role_id, '{Id}', valid_from, valid_to, assigned_by, {Audit} FROM kernel.role_assignment WHERE company_id = '{source}';
            """;
    }
}
