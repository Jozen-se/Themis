using System.Text.Json.Nodes;
using Themis.Integration.Tests.Documents;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Documents;
using Themis.Kernel.Organisation;
using Themis.Kernel.Posting;

namespace Themis.Integration.Tests.Organisation;

/// <summary>
/// FISCAL_YEAR.CREATE and FISCAL_YEAR.READ end to end (milestone 2 step 6 brief, Tests; P6-5, P6-11; D-52, D-71, R-MD-06): first
/// and later years with their periods, the 400s and 422s of the arguments, the journal entry series of a first year and the copy
/// of every PerFiscalYear series into a later one, the D-71 check when the company had no period that is not Closed, the fixed
/// fiscal_year_start_month, the reads, and permissions, idempotency, audit and outbox (R-SEC-01, R-API-01, R-AUD-01). SE01 has
/// year 2026 (period 1 Closed, the rest Open) with code 2026, so its next year is 2027; a company with no year is created with
/// COMPANY.CREATE through the pipeline.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class FiscalYearCommandTests : IAsyncLifetime
{
    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;

    public FiscalYearCommandTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Guid Se01 => FiscalYearTestData.Se01;

    private static string System => WellKnownUsers.System.Value.ToString();

    public async ValueTask InitializeAsync()
    {
        await _db.TruncateAsync(Ct);
        _host = await PipelineTestHost.StartAsync(_db);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        await _db.TruncateAsync(CancellationToken.None);
    }

    // ---- P6-5: first and later years -------------------------------------------------------------------------------

    [Fact]
    public async Task P6_5_R_DOC_01_a_first_year_of_1_12_and_18_months_ends_before_the_start_month_with_monthly_Open_periods_and_its_JOURNAL_ENTRY_series()
    {
        Guid one = await FiscalYearTestData.CreateCompanyAsync(_host, "FY01", "556100-0001", Ct);
        Guid twelve = await FiscalYearTestData.CreateCompanyAsync(_host, "FY12", "556100-0012", Ct);
        Guid eighteen = await FiscalYearTestData.CreateCompanyAsync(_host, "FY18", "556100-0018", Ct);

        CommandReply oneMonth = await FirstYearAsync(one, "2026", "2026-12-01", 1, "JE{fiscal_year}-", 6, "fy-one");
        CommandReply twelveMonths = await FirstYearAsync(twelve, "2027", "2027-01-01", 12, "VER{fiscal_year}/", 4, "fy-twelve");
        CommandReply eighteenMonths = await FirstYearAsync(eighteen, "2026-27", "2026-07-01", 18, "JE{fiscal_year}-", 0, "fy-eighteen");

        AssertYear(oneMonth, one, "2026", "2026-12-01", "2026-12-31", 1);
        AssertYear(twelveMonths, twelve, "2027", "2027-01-01", "2027-12-31", 12);
        AssertYear(eighteenMonths, eighteen, "2026-27", "2026-07-01", "2027-12-31", 18);
        Assert.Equal("\"1\"", twelveMonths.ETag);
        JsonArray periods = twelveMonths.Json!["periods"]!.AsArray();
        Assert.Equal(("2027-02-01", "2027-02-28"), (periods[1]!["startDate"]!.GetValue<string>(), periods[1]!["endDate"]!.GetValue<string>()));
        Assert.All(periods, period => Assert.Equal(("Open", 1L), (period!["status"]!.GetValue<string>(), period["version"]!.GetValue<long>())));

        // D-52: the first year's JOURNAL_ENTRY series from its arguments, gapless, PerFiscalYear, next_number 1.
        Assert.Equal("VER2027/|VER{fiscal_year}/|4|1|True|PerFiscalYear", await SeriesAsync(twelve, DocumentTypes.JournalEntry, twelveMonths.Json["id"]!.GetValue<Guid>()));
        Assert.Equal("JE2026-27-|JE{fiscal_year}-|0|1|True|PerFiscalYear", await SeriesAsync(eighteen, DocumentTypes.JournalEntry, eighteenMonths.Json!["id"]!.GetValue<Guid>()));
    }

    [Fact]
    public async Task P6_5_R_DOC_01_a_first_year_whose_end_does_not_fall_before_fiscal_year_start_month_is_422_fiscal_year_end_not_aligned_and_nothing_is_stored()
    {
        Guid company = await FiscalYearTestData.CreateCompanyAsync(_host, "FYMIS", "556100-0101", Ct);

        // fiscal_year_start_month is 1: a year from 2027-01-01 of 11 months ends 2027-11-30, before December, not January.
        CommandReply eleven = await FirstYearAsync(company, "2027", "2027-01-01", 11, "JE{fiscal_year}-", 6, "fy-mis-11");
        CommandReply fromMarch = await FirstYearAsync(company, "2027", "2027-03-01", 12, "JE{fiscal_year}-", 6, "fy-mis-march");

        FiscalYearTestData.AssertRejected(eleven, "R-DOC-01", "fiscal_year_end_not_aligned");
        FiscalYearTestData.AssertRejected(fromMarch, "R-DOC-01", "fiscal_year_end_not_aligned");
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.fiscal_year WHERE company_id = @id", Ct, ("id", company)));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.number_series WHERE company_id = @id", Ct, ("id", company)));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE event_type LIKE 'FISCAL_%'", Ct));
    }

    [Fact]
    public async Task R_API_03_P6_5_a_start_not_on_the_first_of_a_month_months_outside_1_to_18_or_missing_are_400_fiscal_year_length_invalid_and_an_expanded_prefix_over_40_characters_is_400_prefix_too_long()
    {
        Guid company = await FiscalYearTestData.CreateCompanyAsync(_host, "FYLEN", "556100-0201", Ct);

        CommandReply midMonth = await FirstYearAsync(company, "2027", "2027-01-15", 12, "JE{fiscal_year}-", 6, "fy-len-mid");
        CommandReply zero = await FirstYearAsync(company, "2027", "2027-01-01", 0, "JE{fiscal_year}-", 6, "fy-len-0");
        CommandReply nineteen = await FirstYearAsync(company, "2027", "2027-01-01", 19, "JE{fiscal_year}-", 6, "fy-len-19");
        CommandReply noStart = await CreateAsync(new { companyId = company, code = "2027", months = 12, journalEntryPrefixTemplate = "JE{fiscal_year}-", journalEntryPadding = 6 }, "fy-len-no-start");
        CommandReply noMonths = await CreateAsync(new { companyId = company, code = "2027", startDate = "2027-01-01", journalEntryPrefixTemplate = "JE{fiscal_year}-", journalEntryPadding = 6 }, "fy-len-no-months");
        CommandReply tooLong = await FirstYearAsync(company, "2027", "2027-01-01", 12, new string('J', 36) + "{fiscal_year}-", 6, "fy-len-prefix");

        FiscalYearTestData.AssertInvalid(midMonth, "fiscal_year_length_invalid", "startDate");
        FiscalYearTestData.AssertInvalid(zero, "fiscal_year_length_invalid", "months");
        FiscalYearTestData.AssertInvalid(nineteen, "fiscal_year_length_invalid", "months");
        FiscalYearTestData.AssertInvalid(noStart, "fiscal_year_length_invalid", "startDate");
        FiscalYearTestData.AssertInvalid(noMonths, "fiscal_year_length_invalid", "months");
        FiscalYearTestData.AssertInvalid(tooLong, "prefix_too_long", "journalEntryPrefixTemplate");

        // A later year's copied template that expands past 40 characters with the new code is the same 400.
        await _db.ExecuteAsMigratorAsync($"UPDATE kernel.number_series SET prefix_template = '{new string('J', 36)}{{fiscal_year}}-' WHERE id = '{Milestone1NumberSeriesFixture.JournalEntrySeriesId}'", Ct);
        CommandReply laterTooLong = await CreateAsync(new { companyId = Se01, code = "2027" }, "fy-len-later-prefix");
        FiscalYearTestData.AssertInvalid(laterTooLong, "prefix_too_long", "code");
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.fiscal_year WHERE company_id = @id", Ct, ("id", Se01)));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.fiscal_year WHERE company_id = @id", Ct, ("id", company)));
    }

    [Fact]
    public async Task R_API_03_P6_17_P6_19_P6_22_a_first_year_template_and_every_copied_series_must_fit_the_number_column_at_the_boundary_and_a_template_ends_with_a_non_digit()
    {
        Guid company = await FiscalYearTestData.CreateCompanyAsync(_host, "FYFIT", "556100-0202", Ct);

        // P6-17: the expanded prefix plus max(padding, 19) holds at most 40 characters. With code 2027, 16 Js and
        // "2027-" make 21 characters (fits); 17 Js make 22 (one over). P6-22: a padding is 0 to 18, so 19 is refused.
        CommandReply over = await FirstYearAsync(company, "2027", "2027-01-01", 12, new string('J', 17) + "{fiscal_year}-", 6, "fy-fit-over");
        CommandReply paddingOver = await FirstYearAsync(company, "2027", "2027-01-01", 12, new string('J', 16) + "{fiscal_year}-", 19, "fy-fit-padding");
        // P6-19: a template ends with a literal character that is not a digit.
        CommandReply digitEnd = await FirstYearAsync(company, "2027", "2027-01-01", 12, "JE{fiscal_year}-1", 6, "fy-fit-digit");
        CommandReply tokenEnd = await FirstYearAsync(company, "2027", "2027-01-01", 12, "JE{fiscal_year}", 6, "fy-fit-token");
        CommandReply fits = await FirstYearAsync(company, "2027", "2027-01-01", 12, new string('J', 16) + "{fiscal_year}-", 18, "fy-fit-exact");

        FiscalYearTestData.AssertInvalid(over, "number_format_too_long", "journalEntryPrefixTemplate");
        FiscalYearTestData.AssertInvalid(paddingOver, "padding_out_of_range", "journalEntryPadding");
        FiscalYearTestData.AssertInvalid(digitEnd, "prefix_template_invalid", "journalEntryPrefixTemplate");
        FiscalYearTestData.AssertInvalid(tokenEnd, "prefix_template_invalid", "journalEntryPrefixTemplate");
        Assert.True(fits.Status == 200, fits.Body);

        // A copied series whose template expands with a longer year code: SE01's JOURNAL_ENTRY template fits with code 2026 (21 characters)
        // and 2027, but not with the five-character code 20271 (22 characters).
        CommandReply template = await _host.PostAsync($"/v1/kernel/number-series/{Milestone1NumberSeriesFixture.JournalEntrySeriesId}/update", new { padding = 6, prefixTemplate = new string('J', 16) + "{fiscal_year}-" }, "fy-fit-template", ifMatch: "\"1\"", cancellationToken: Ct);
        Assert.True(template.Status == 200, template.Body);
        CommandReply longerCode = await CreateAsync(new { companyId = Se01, code = "20271" }, "fy-fit-copy-over");
        CommandReply sameLength = await CreateAsync(new { companyId = Se01, code = "2027" }, "fy-fit-copy-exact");

        FiscalYearTestData.AssertInvalid(longerCode, "number_format_too_long", "code");
        Assert.True(sameLength.Status == 200, sameLength.Body);
        Assert.Equal(new string('J', 16) + "2027-", await _host.ScalarAsync("SELECT prefix FROM kernel.number_series WHERE company_id = @company AND document_type = 'JOURNAL_ENTRY' AND fiscal_year_id = @year", Ct, ("company", Se01), ("year", sameLength.Json!["id"]!.GetValue<Guid>())));
    }

    [Fact]
    public async Task R_DOC_01_P6_21_a_new_year_whose_JOURNAL_ENTRY_prefix_equals_an_existing_one_after_a_template_change_is_422_number_series_prefix_taken_and_a_different_prefix_is_accepted()
    {
        // P6-21, the reviewer's first case: year codes that are prefixes of one another. SE01's 2026 series takes the
        // template JE{fiscal_year}1- (prefix JE20261-) and gives a number; then its template becomes JE{fiscal_year}- for later years.
        Guid series2026 = Milestone1NumberSeriesFixture.JournalEntrySeriesId;
        CommandReply nested = await _host.PostAsync($"/v1/kernel/number-series/{series2026}/update", new { prefixTemplate = "JE{fiscal_year}1-", padding = 6 }, "fy-e1-nested", ifMatch: "\"1\"", cancellationToken: Ct);
        Assert.True(nested.Status == 200, nested.Body);
        CommandReply posted = await NumberSeriesTestData.PostAdjustmentAsync(_host, "E1-ITEM", "fy-e1-post", Ct);
        Assert.True(posted.Status == 200, posted.Body);
        CommandReply plain = await _host.PostAsync($"/v1/kernel/number-series/{series2026}/update", new { prefixTemplate = "JE{fiscal_year}-", padding = 6 }, "fy-e1-plain", ifMatch: "\"2\"", cancellationToken: Ct);
        Assert.True(plain.Status == 200, plain.Body);

        CommandReply collides = await CreateAsync(new { companyId = Se01, code = "20261" }, "fy-e1-20261");
        CommandReply differs = await CreateAsync(new { companyId = Se01, code = "2027" }, "fy-e1-2027");

        FiscalYearTestData.AssertRejected(collides, "R-DOC-01", "number_series_prefix_taken");
        Assert.True(differs.Status == 200, differs.Body);
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.number_series WHERE company_id = @id AND prefix = 'JE20261-'", Ct, ("id", Se01)));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.number_series WHERE company_id = @id AND prefix = 'JE2027-'", Ct, ("id", Se01)));

        // The reviewer's second case, with no nesting: year FY26 with JE{fiscal_year}- gives JEFY26-; after a number is taken the
        // template becomes JEFY{fiscal_year}-, and a year coded 26 would give JEFY26- again.
        Guid company = await FiscalYearTestData.CreateCompanyAsync(_host, "FYE1", "556100-0301", Ct);
        CommandReply first = await FirstYearAsync(company, "FY26", "2026-01-01", 12, "JE{fiscal_year}-", 6, "fy-e1-fy26");
        Assert.True(first.Status == 200, first.Body);
        object? seriesId = await _host.ScalarAsync("SELECT id FROM kernel.number_series WHERE company_id = @id AND document_type = 'JOURNAL_ENTRY'", Ct, ("id", company));
        // A number taken in FY26 (the counter as a posting leaves it; taking a number does not change the version, P6-2).
        await _db.CleanupAsync($"UPDATE kernel.number_series SET next_number = 2 WHERE id = '{seriesId}'", Ct);
        CommandReply changed = await _host.PostAsync($"/v1/kernel/number-series/{seriesId}/update", new { prefixTemplate = "JEFY{fiscal_year}-", padding = 6 }, "fy-e1-jefy", ifMatch: "\"1\"", cancellationToken: Ct);
        Assert.True(changed.Status == 200, changed.Body);
        Assert.Equal("JEFY26-", changed.Json!["prefix"]!.GetValue<string>());

        CommandReply collides26 = await CreateAsync(new { companyId = company, code = "26" }, "fy-e1-26");
        CommandReply differs27 = await CreateAsync(new { companyId = company, code = "27" }, "fy-e1-27");

        FiscalYearTestData.AssertRejected(collides26, "R-DOC-01", "number_series_prefix_taken");
        Assert.True(differs27.Status == 200, differs27.Body);
        Assert.Equal(2L, await _host.ScalarAsync("SELECT count(*) FROM kernel.fiscal_year WHERE company_id = @id", Ct, ("id", company)));
    }

    [Fact]
    public async Task R_API_03_P6_5_a_later_year_runs_12_months_from_the_day_after_the_latest_year_and_given_a_start_date_months_template_or_padding_well_formed_or_not_is_400_fiscal_year_argument_not_allowed()
    {
        CommandReply startDate = await CreateAsync(new { companyId = Se01, code = "2027", startDate = "2027-01-01" }, "fy-later-start");
        CommandReply months = await CreateAsync(new { companyId = Se01, code = "2027", months = 12 }, "fy-later-months");
        CommandReply template = await CreateAsync(new { companyId = Se01, code = "2027", journalEntryPrefixTemplate = "JE{fiscal_year}-" }, "fy-later-template");
        CommandReply padding = await CreateAsync(new { companyId = Se01, code = "2027", journalEntryPadding = 6 }, "fy-later-padding");
        FiscalYearTestData.AssertInvalid(startDate, "fiscal_year_argument_not_allowed", "startDate");
        FiscalYearTestData.AssertInvalid(months, "fiscal_year_argument_not_allowed", "months");
        FiscalYearTestData.AssertInvalid(template, "fiscal_year_argument_not_allowed", "journalEntryPrefixTemplate");
        FiscalYearTestData.AssertInvalid(padding, "fiscal_year_argument_not_allowed", "journalEntryPadding");

        // Specification, Fiscal year and period commands: for a later year any of the four is fiscal_year_argument_not_allowed, whatever its
        // value; malformed values do not answer their shape code instead.
        CommandReply malformed = await CreateAsync(new { companyId = Se01, code = "2027", startDate = "2027-01-15", months = 19, journalEntryPrefixTemplate = "JE-", journalEntryPadding = 21 }, "fy-later-malformed");
        FiscalYearTestData.AssertInvalid(malformed, "fiscal_year_argument_not_allowed", "startDate,months,journalEntryPrefixTemplate,journalEntryPadding");
        Assert.DoesNotContain("fiscal_year_length_invalid", malformed.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("prefix_template_invalid", malformed.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("padding_out_of_range", malformed.Body, StringComparison.Ordinal);

        CommandReply y2027 = await CreateAsync(new { companyId = Se01, code = "2027" }, "fy-later-2027");
        CommandReply y2028 = await CreateAsync(new { companyId = Se01, code = "2028" }, "fy-later-2028");

        AssertYear(y2027, Se01, "2027", "2027-01-01", "2027-12-31", 12);
        AssertYear(y2028, Se01, "2028", "2028-01-01", "2028-12-31", 12);
        Assert.Equal(("2028-02-01", "2028-02-29"), (y2028.Json!["periods"]![1]!["startDate"]!.GetValue<string>(), y2028.Json["periods"]![1]!["endDate"]!.GetValue<string>()));
    }

    [Fact]
    public async Task P6_5_a_later_year_after_one_that_does_not_end_in_December_starts_the_day_after_it_and_its_last_period_ends_with_February_in_a_leap_year_too()
    {
        const string number = "556100-0303";
        Guid company = await FiscalYearTestData.CreateCompanyAsync(_host, "FYMAR", number, Ct);
        CommandReply march = await _host.PostAsync(OrganisationBodies.CompanyUpdate(company), FiscalYearTestData.CompanyUpdate("FYMAR", number, fiscalYearStartMonth: 3), "fy-mar-month", ifMatch: "\"1\"", cancellationToken: Ct);
        Assert.True(march.Status == 200, march.Body);

        CommandReply first = await FirstYearAsync(company, "2026-27", "2026-03-01", 12, "JE{fiscal_year}-", 6, "fy-mar-1");
        CommandReply leap = await CreateAsync(new { companyId = company, code = "2027-28" }, "fy-mar-2");
        CommandReply third = await CreateAsync(new { companyId = company, code = "2028-29" }, "fy-mar-3");

        AssertYear(first, company, "2026-27", "2026-03-01", "2027-02-28", 12);
        AssertYear(leap, company, "2027-28", "2027-03-01", "2028-02-29", 12);
        AssertYear(third, company, "2028-29", "2028-03-01", "2029-02-28", 12);
        Assert.Equal("2028-02-01", leap.Json!["periods"]![11]!["startDate"]!.GetValue<string>());
        Assert.Equal(("2027-12-01", "2027-12-31"), (leap.Json["periods"]![9]!["startDate"]!.GetValue<string>(), leap.Json["periods"]![9]!["endDate"]!.GetValue<string>()));
    }

    [Fact]
    public async Task R_MD_05_a_duplicate_fiscal_year_code_in_the_company_is_422_fiscal_year_code_exists_and_the_same_code_in_another_company_is_accepted()
    {
        CommandReply duplicate = await CreateAsync(new { companyId = Se01, code = "2026" }, "fy-dup");
        Guid other = await FiscalYearTestData.CreateCompanyAsync(_host, "FYDUP", "556100-0301", Ct);
        CommandReply otherCompany = await FirstYearAsync(other, "2026", "2026-01-01", 12, "JE{fiscal_year}-", 6, "fy-dup-other");

        FiscalYearTestData.AssertRejected(duplicate, "R-MD-05", "fiscal_year_code_exists");
        // The duplicate code is the one cause: P6-21's prefix check does not restate it (its prefix is the existing year's own).
        Assert.Single(duplicate.Json!["errors"]!.AsArray());
        Assert.True(otherCompany.Status == 200, otherCompany.Body);
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.fiscal_year WHERE company_id = @id", Ct, ("id", Se01)));
    }

    // ---- R-DOC-08 and D-52: the journal entry series ----------------------------------------------------------------

    [Fact]
    public async Task R_DOC_08_D_52_a_first_year_without_the_JOURNAL_ENTRY_template_or_padding_is_422_number_series_missing_naming_the_type_and_a_template_without_the_token_exactly_once_is_400()
    {
        Guid company = await FiscalYearTestData.CreateCompanyAsync(_host, "FYJE", "556100-0401", Ct);

        CommandReply neither = await CreateAsync(new { companyId = company, code = "2027", startDate = "2027-01-01", months = 12 }, "fy-je-neither");
        CommandReply noPadding = await CreateAsync(new { companyId = company, code = "2027", startDate = "2027-01-01", months = 12, journalEntryPrefixTemplate = "JE{fiscal_year}-" }, "fy-je-no-padding");
        CommandReply noTemplate = await CreateAsync(new { companyId = company, code = "2027", startDate = "2027-01-01", months = 12, journalEntryPadding = 6 }, "fy-je-no-template");
        CommandReply noToken = await FirstYearAsync(company, "2027", "2027-01-01", 12, "JE-", 6, "fy-je-no-token");
        CommandReply twoTokens = await FirstYearAsync(company, "2027", "2027-01-01", 12, "JE{fiscal_year}{fiscal_year}-", 6, "fy-je-two-tokens");
        CommandReply padding = await FirstYearAsync(company, "2027", "2027-01-01", 12, "JE{fiscal_year}-", 21, "fy-je-padding");

        foreach (CommandReply missing in new[] { neither, noPadding, noTemplate })
        {
            FiscalYearTestData.AssertRejected(missing, "R-DOC-08", "number_series_missing");
            Assert.Equal(DocumentTypes.JournalEntry, missing.Json!["errors"]![0]!["details"]!["documentType"]!.GetValue<string>());
        }

        FiscalYearTestData.AssertInvalid(noToken, "prefix_template_invalid", "journalEntryPrefixTemplate");
        FiscalYearTestData.AssertInvalid(twoTokens, "prefix_template_invalid", "journalEntryPrefixTemplate");
        FiscalYearTestData.AssertInvalid(padding, "padding_out_of_range", "journalEntryPadding");
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.fiscal_year WHERE company_id = @id", Ct, ("id", company)));
    }

    [Fact]
    public async Task R_DOC_08_D_52_I_09_a_posting_in_the_new_year_finds_its_journal_entry_series_and_numbers_JE2027_000001()
    {
        CommandReply y2027 = await CreateAsync(new { companyId = Se01, code = "2027" }, "fy-post-2027");
        Assert.True(y2027.Status == 200, y2027.Body);
        Guid item = await FiscalYearTestData.CreateItemAsync(_host, "FY-POST", Milestone1GeneralLedgerFixture.TradeGoods, Ct);

        CommandReply posted2027 = await FiscalYearTestData.PostAdjustmentAsync(_host, await FiscalYearTestData.DraftAsync(_host, item, "2027-02-15", "fy-post-a", Ct), "fy-post-a", Ct);
        CommandReply posted2026 = await FiscalYearTestData.PostAdjustmentAsync(_host, await FiscalYearTestData.DraftAsync(_host, item, "2026-06-15", "fy-post-b", Ct), "fy-post-b", Ct);

        Assert.True(posted2027.Status == 200, posted2027.Body);
        Assert.True(posted2026.Status == 200, posted2026.Body);
        Guid period2 = y2027.Json!["periods"]![1]!["id"]!.GetValue<Guid>();
        Assert.Equal("JE2027-000001", await _host.ScalarAsync("SELECT entry_number FROM kernel.journal_entry WHERE fiscal_period_id = @period", Ct, ("period", period2)));
        Assert.Equal("JE2026-000001", await _host.ScalarAsync("SELECT entry_number FROM kernel.journal_entry WHERE fiscal_period_id = @period", Ct, ("period", Milestone1OrganisationFixture.PeriodId(6))));
    }

    // ---- Series copy (P6-5) --------------------------------------------------------------------------------------------

    [Fact]
    public async Task P6_5_D_52_every_PerFiscalYear_types_latest_series_is_copied_with_its_template_padding_and_gapless_flag_and_next_number_1_and_JE_fiscal_year_gives_JE2027()
    {
        // A PerFiscalYear series of a second type, written past the commands (P6-6 allows none until Gate D2) to prove the copy is per type.
        Guid iaYearSeries = Guid.NewGuid();
        await _db.ExecuteAsMigratorAsync(
            "INSERT INTO kernel.number_series (id, company_id, document_type, scope, fiscal_year_id, prefix, prefix_template, padding, next_number, gapless, type_requires_gapless, created_at, created_by, updated_at, updated_by, version) " +
            $"VALUES ('{iaYearSeries}', '{Se01}', 'INVENTORY_ADJUSTMENT', 'PerFiscalYear', '{Milestone1OrganisationFixture.FiscalYearId}', 'IA2026/', 'IA{{fiscal_year}}/', 4, 9, false, false, now(), '{System}', now(), '{System}', 1); " +
            $"UPDATE kernel.number_series SET next_number = 7 WHERE id = '{Milestone1NumberSeriesFixture.JournalEntrySeriesId}'", Ct);

        CommandReply y2027 = await CreateAsync(new { companyId = Se01, code = "2027" }, "fy-copy-2027");
        Assert.True(y2027.Status == 200, y2027.Body);
        Guid year2027 = y2027.Json!["id"]!.GetValue<Guid>();
        Assert.Equal("JE2027-|JE{fiscal_year}-|6|1|True|PerFiscalYear", await SeriesAsync(Se01, DocumentTypes.JournalEntry, year2027));
        Assert.Equal("IA2027/|IA{fiscal_year}/|4|1|False|PerFiscalYear", await SeriesAsync(Se01, DocumentTypes.InventoryAdjustment, year2027));
        // The fixture's MANUAL_JOURNAL series is copied the same way (milestone 2 step 11, P11-3).
        Assert.Equal("MJ2027-|MJ{fiscal_year}-|6|1|True|PerFiscalYear", await SeriesAsync(Se01, DocumentTypes.ManualJournal, year2027));
        Assert.Equal(3L, await _host.ScalarAsync("SELECT count(*) FROM kernel.number_series WHERE fiscal_year_id = @year", Ct, ("year", year2027)));

        // The next year copies the latest series (2027's), not the earliest.
        await _db.ExecuteAsMigratorAsync($"UPDATE kernel.number_series SET prefix_template = 'J{{fiscal_year}}-', padding = 8 WHERE fiscal_year_id = '{year2027}' AND document_type = 'JOURNAL_ENTRY'", Ct);
        CommandReply y2028 = await CreateAsync(new { companyId = Se01, code = "2028" }, "fy-copy-2028");
        Assert.True(y2028.Status == 200, y2028.Body);
        Guid year2028 = y2028.Json!["id"]!.GetValue<Guid>();
        Assert.Equal("J2028-|J{fiscal_year}-|8|1|True|PerFiscalYear", await SeriesAsync(Se01, DocumentTypes.JournalEntry, year2028));
        Assert.Equal("IA2028/|IA{fiscal_year}/|4|1|False|PerFiscalYear", await SeriesAsync(Se01, DocumentTypes.InventoryAdjustment, year2028));
        // The Continuous INVENTORY_ADJUSTMENT series is not copied, nor the STOCK_STATUS_CHANGE series (milestone 2 step 10).
        Assert.Equal(2L, await _host.ScalarAsync("SELECT count(*) FROM kernel.number_series WHERE company_id = @id AND scope = 'Continuous'", Ct, ("id", Se01)));
    }

    // ---- R-PP-05 and D-71 ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task R_PP_05_D_71_with_no_period_that_is_not_Closed_a_gap_rejects_the_year_with_posting_profile_incomplete_and_nothing_is_stored()
    {
        string group = await FiscalYearTestData.CreateGroupAsync(_host, "FYGAP", Ct);
        await FiscalYearTestData.CloseAllSe01PeriodsAsync(_db, Ct);
        // With every period Closed the horizon is empty, so ITEM.CREATE accepts a group no rule covers.
        await FiscalYearTestData.CreateItemAsync(_host, "FY-GAP", group, Ct);

        CommandReply rejected = await CreateAsync(new { companyId = Se01, code = "2027" }, "fy-gap");

        FiscalYearTestData.AssertRejected(rejected, PostingProfileIncomplete.RuleId, PostingProfileIncomplete.Code);
        Assert.Contains(group, rejected.Body, StringComparison.Ordinal);
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.fiscal_year WHERE company_id = @id", Ct, ("id", Se01)));
        Assert.Equal(12L, await _host.ScalarAsync("SELECT count(*) FROM kernel.fiscal_period WHERE company_id = @id", Ct, ("id", Se01)));
        Assert.Equal(4L, await _host.ScalarAsync("SELECT count(*) FROM kernel.number_series WHERE company_id = @id", Ct, ("id", Se01)));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE event_type LIKE 'FISCAL_%' OR event_type = 'NUMBER_SERIES_CREATED'", Ct));
    }

    [Fact]
    public async Task R_PP_05_D_71_with_no_period_that_is_not_Closed_and_a_complete_profile_the_year_is_created()
    {
        await FiscalYearTestData.CloseAllSe01PeriodsAsync(_db, Ct);
        await FiscalYearTestData.CreateItemAsync(_host, "FY-COMPLETE", Milestone1GeneralLedgerFixture.TradeGoods, Ct);

        CommandReply created = await CreateAsync(new { companyId = Se01, code = "2027" }, "fy-complete");

        Assert.True(created.Status == 200, created.Body);
    }

    [Fact]
    public async Task R_PP_05_D_71_with_an_Open_period_the_completeness_check_does_not_run_and_a_gap_planted_past_the_commands_does_not_reject_the_year()
    {
        string group = await FiscalYearTestData.CreateGroupAsync(_host, "FYOPEN", Ct);
        await FiscalYearTestData.CloseAllSe01PeriodsAsync(_db, Ct);
        await FiscalYearTestData.CreateItemAsync(_host, "FY-OPEN", group, Ct);
        // Period 12 open again, past the commands: the gap stays, but the company now has a period that is not Closed.
        await _db.ExecuteAsMigratorAsync($"UPDATE kernel.fiscal_period SET status = 'Open' WHERE id = '{Milestone1OrganisationFixture.PeriodId(12)}'", Ct);

        CommandReply created = await CreateAsync(new { companyId = Se01, code = "2027" }, "fy-open");

        Assert.True(created.Status == 200, created.Body);
        Assert.NotEmpty(await FiscalYearTestData.GapsAsync(_host, Ct));
    }

    // ---- R-MD-06 -------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task R_MD_06_fiscal_year_start_month_changes_until_the_first_year_which_follows_it_and_is_then_422_company_fiscal_year_start_month_fixed()
    {
        Guid company = await FiscalYearTestData.CreateCompanyAsync(_host, "FYMD6", "556100-0501", Ct);

        CommandReply toJuly = await _host.PostAsync(OrganisationBodies.CompanyUpdate(company), FiscalYearTestData.CompanyUpdate("FYMD6", "556100-0501", 7), "md06-july", ifMatch: "\"1\"", cancellationToken: Ct);
        Assert.True(toJuly.Status == 200, toJuly.Body);
        // Aligned with July: from 2026-07-01 for 12 months; a calendar year is now misaligned.
        CommandReply calendar = await FirstYearAsync(company, "2027", "2027-01-01", 12, "JE{fiscal_year}-", 6, "md06-calendar");
        CommandReply broken = await FirstYearAsync(company, "2026-27", "2026-07-01", 12, "JE{fiscal_year}-", 6, "md06-broken");
        CommandReply backToJanuary = await _host.PostAsync(OrganisationBodies.CompanyUpdate(company), FiscalYearTestData.CompanyUpdate("FYMD6", "556100-0501", 1), "md06-january", ifMatch: "\"2\"", cancellationToken: Ct);

        FiscalYearTestData.AssertRejected(calendar, "R-DOC-01", "fiscal_year_end_not_aligned");
        Assert.True(broken.Status == 200, broken.Body);
        FiscalYearTestData.AssertRejected(backToJanuary, "R-MD-06", "company_fiscal_year_start_month_fixed");
        Assert.Equal(7, await _host.ScalarAsync("SELECT fiscal_year_start_month FROM kernel.company WHERE id = @id", Ct, ("id", company)));
    }

    // ---- FISCAL_YEAR.READ -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task R_SEC_01_P6_5_FISCAL_YEAR_READ_GET_by_id_returns_the_year_with_its_periods_the_company_list_is_ordered_by_start_date_and_a_missing_year_is_404()
    {
        CommandReply y2027 = await CreateAsync(new { companyId = Se01, code = "2027" }, "fy-read-2027");
        Guid id = y2027.Json!["id"]!.GetValue<Guid>();

        CommandReply one = await _host.GetAsync($"{FiscalYearTestData.Years}/{id}", cancellationToken: Ct);
        CommandReply list = await _host.GetAsync($"/v1/kernel/companies/{Se01}/fiscal-years", cancellationToken: Ct);
        CommandReply missing = await _host.GetAsync($"{FiscalYearTestData.Years}/{Guid.NewGuid()}", cancellationToken: Ct);

        Assert.True(one.Status == 200, one.Body);
        Assert.Equal(y2027.Json.ToJsonString(), one.Json!.ToJsonString());
        Assert.Equal("\"1\"", one.ETag);
        Assert.True(list.Status == 200, list.Body);
        JsonArray years = list.Json!.AsArray();
        Assert.Equal(["2026", "2027"], years.Select(year => year!["code"]!.GetValue<string>()));
        Assert.Equal(["Closed", "Open"], years[0]!["periods"]!.AsArray().Take(2).Select(period => period!["status"]!.GetValue<string>()));
        Assert.All(years, year => Assert.Equal(12, year!["periods"]!.AsArray().Count));
        Assert.Equal(404, missing.Status);
        Assert.Equal("fiscal_year_not_found", missing.Code);
    }

    // ---- R-SEC-01, R-API-01, R-AUD-01 ------------------------------------------------------------------------------------

    [Fact]
    public async Task R_SEC_01_FISCAL_YEAR_CREATE_and_READ_need_the_permission_in_the_years_company_the_clerk_and_an_administrator_without_the_company_are_403()
    {
        // A company the fixture administrator holds no assignment in.
        CommandReply company = await _host.PostAsync(OrganisationBodies.Companies, OrganisationBodies.Company("FYSEC", legalName: TestPersonalData.Name("Company FYSEC"), organisationNumber: TestPersonalData.OrganisationNumber("556100-0601"), vatNumber: null), "fy-sec-company", cancellationToken: Ct);
        Assert.True(company.Status == 200, company.Body);
        Guid other = company.Json!["id"]!.GetValue<Guid>();
        CommandReply y2027 = await CreateAsync(new { companyId = Se01, code = "2027" }, "fy-sec-2027");
        Guid se01Year = y2027.Json!["id"]!.GetValue<Guid>();
        await FiscalYearTestData.InsertYearAsync(_db, other, Ct);
        Guid otherYear = (Guid)(await _host.ScalarAsync("SELECT id FROM kernel.fiscal_year WHERE company_id = @id", Ct, ("id", other)))!;

        CommandReply clerkCreate = await _host.PostAsync(FiscalYearTestData.Years, new { companyId = Se01, code = "2028" }, "fy-sec-clerk", subject: TestUsers.ClerkSubject, cancellationToken: Ct);
        CommandReply clerkRead = await _host.GetAsync($"{FiscalYearTestData.Years}/{se01Year}", subject: TestUsers.ClerkSubject, cancellationToken: Ct);
        CommandReply clerkList = await _host.GetAsync($"/v1/kernel/companies/{Se01}/fiscal-years", subject: TestUsers.ClerkSubject, cancellationToken: Ct);
        CommandReply outCreate = await CreateAsync(new { companyId = other, code = "2028" }, "fy-sec-out");
        CommandReply outRead = await _host.GetAsync($"{FiscalYearTestData.Years}/{otherYear}", cancellationToken: Ct);
        CommandReply outList = await _host.GetAsync($"/v1/kernel/companies/{other}/fiscal-years", cancellationToken: Ct);

        foreach (CommandReply missing in new[] { clerkCreate, clerkRead, clerkList })
        {
            Assert.Equal((403, "R-SEC-01", "permission_missing"), (missing.Status, missing.RuleId, missing.Code));
        }

        foreach (CommandReply outside in new[] { outCreate, outRead, outList })
        {
            Assert.Equal((403, "R-SEC-01", "out_of_scope"), (outside.Status, outside.RuleId, outside.Code));
        }

        Assert.Equal(2L, await _host.ScalarAsync("SELECT count(*) FROM kernel.fiscal_year WHERE company_id = @id", Ct, ("id", Se01)));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.fiscal_year WHERE company_id = @id", Ct, ("id", other)));
    }

    [Fact]
    public async Task R_API_01_R_AUD_01_P6_11_a_replay_creates_nothing_twice_and_each_created_row_has_one_audit_event_and_one_outbox_row_FISCAL_YEAR_CREATED_FISCAL_PERIOD_CREATED_and_NUMBER_SERIES_CREATED()
    {
        object body = new { companyId = Se01, code = "2027" };
        CommandReply created = await CreateAsync(body, "fy-aud");
        CommandReply replay = await CreateAsync(body, "fy-aud");

        Assert.True(created.Status == 200, created.Body);
        Assert.True(replay.Replayed);
        Assert.Equal(created.Body, replay.Body);
        Guid year = created.Json!["id"]!.GetValue<Guid>();
        Guid journalSeries = (Guid)(await _host.ScalarAsync("SELECT id FROM kernel.number_series WHERE fiscal_year_id = @year AND document_type = 'MANUAL_JOURNAL'", Ct, ("year", year)))!;
        Guid series = (Guid)(await _host.ScalarAsync("SELECT id FROM kernel.number_series WHERE fiscal_year_id = @year AND document_type = 'JOURNAL_ENTRY'", Ct, ("year", year)))!;
        Assert.Equal(2L, await _host.ScalarAsync("SELECT count(*) FROM kernel.fiscal_year WHERE company_id = @id", Ct, ("id", Se01)));

        Assert.Equal(1L, await OutboxCountAsync("FISCAL_YEAR_CREATED", year));
        Assert.Equal(1L, await AuditCountAsync("FiscalYear", year));
        Assert.Equal(1L, await OutboxCountAsync("NUMBER_SERIES_CREATED", series));
        Assert.Equal(1L, await AuditCountAsync("NumberSeries", series));
        Assert.Equal(1L, await OutboxCountAsync("NUMBER_SERIES_CREATED", journalSeries));
        Assert.Equal(1L, await AuditCountAsync("NumberSeries", journalSeries));
        foreach (JsonNode? period in created.Json["periods"]!.AsArray())
        {
            Guid periodId = period!["id"]!.GetValue<Guid>();
            Assert.Equal(1L, await OutboxCountAsync("FISCAL_PERIOD_CREATED", periodId));
            Assert.Equal(1L, await AuditCountAsync("FiscalPeriod", periodId));
        }

        // Exactly 15 rows changed (the year, 12 periods and the JOURNAL_ENTRY and MANUAL_JOURNAL series), so 15 events and 15 audit events, each with the year's company.
        Assert.Equal(15L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE command_name = 'FISCAL_YEAR.CREATE' AND company_id = @id", Ct, ("id", Se01)));
        Assert.Equal(15L, await _host.ScalarAsync("SELECT count(*) FROM kernel.audit_event WHERE command_name = 'FISCAL_YEAR.CREATE'", Ct));
        Assert.Equal("2027", (string?)await _host.ScalarAsync("SELECT changes->'code'->>'after' FROM kernel.audit_event WHERE entity_id = @id", Ct, ("id", year)));
        Assert.Equal("JE2027-", (string?)await _host.ScalarAsync("SELECT payload->>'prefix' FROM kernel.outbox_event WHERE aggregate_id = @id", Ct, ("id", series)));
    }

    // ---- helpers -----------------------------------------------------------------------------------------------------------

    private Task<CommandReply> CreateAsync(object body, string key) => _host.PostAsync(FiscalYearTestData.Years, body, key, cancellationToken: Ct);

    private Task<CommandReply> FirstYearAsync(Guid company, string code, string startDate, int months, string template, int padding, string key) =>
        CreateAsync(new { companyId = company, code, startDate, months, journalEntryPrefixTemplate = template, journalEntryPadding = padding }, key);

    private static void AssertYear(CommandReply reply, Guid company, string code, string start, string end, int periods)
    {
        Assert.True(reply.Status == 200, reply.Body);
        JsonNode year = reply.Json!;
        Assert.Equal((company, code, start, end, "Open", 1L), (year["companyId"]!.GetValue<Guid>(), year["code"]!.GetValue<string>(), year["startDate"]!.GetValue<string>(), year["endDate"]!.GetValue<string>(), year["status"]!.GetValue<string>(), year["version"]!.GetValue<long>()));
        JsonArray list = year["periods"]!.AsArray();
        Assert.Equal(Enumerable.Range(1, periods), list.Select(period => period!["periodNumber"]!.GetValue<int>()));
        Assert.Equal(start, list[0]!["startDate"]!.GetValue<string>());
        Assert.Equal(end, list[^1]!["endDate"]!.GetValue<string>());
        Assert.All(list, period => Assert.Equal("Open", period!["status"]!.GetValue<string>()));
    }

    /// <summary>prefix|template|padding|next_number|gapless|scope of the company's series of the type and year.</summary>
    private async Task<string?> SeriesAsync(Guid company, string documentType, Guid year) =>
        (string?)await _host.ScalarAsync(
            "SELECT concat_ws('|', prefix, prefix_template, padding, next_number, CASE WHEN gapless THEN 'True' ELSE 'False' END, scope) FROM kernel.number_series WHERE company_id = @company AND document_type = @type AND fiscal_year_id = @year",
            Ct, ("company", company), ("type", documentType), ("year", year));

    private async Task<long> OutboxCountAsync(string eventType, Guid aggregate) =>
        (long)(await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE event_type = @type AND aggregate_id = @id", Ct, ("type", eventType), ("id", aggregate)))!;

    private async Task<long> AuditCountAsync(string entity, Guid id) =>
        (long)(await _host.ScalarAsync("SELECT count(*) FROM kernel.audit_event WHERE command_name = 'FISCAL_YEAR.CREATE' AND entity_type = @entity AND entity_id = @id", Ct, ("entity", entity), ("id", id)))!;
}
