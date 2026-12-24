using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;
using Themis.Integration.Tests.Posting;
using Themis.Kernel.Documents;
using Themis.Kernel.Organisation;

namespace Themis.Integration.Tests.Documents;

/// <summary>
/// The MANUAL_JOURNAL number series (milestone 2 step 11; P11-3, P11-14, D-75): NUMBER_SERIES.CREATE makes one for a fiscal year of the
/// company from a prefix template, once per year and with a prefix no other series of the type has; NUMBER_SERIES.UPDATE treats it as a
/// JOURNAL_ENTRY series; FISCAL_YEAR.CREATE copies the type's latest one and gives a first year none.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class ManualJournalSeriesTests : IAsyncLifetime
{
    private const string Template = "MJ{fiscal_year}-";

    private static readonly Guid Se01 = Milestone1OrganisationFixture.CompanyId;
    private static readonly Guid Fixture = Milestone1NumberSeriesFixture.ManualJournalSeriesId;

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;
    private ManualJournalTestData _data = null!;

    public ManualJournalSeriesTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _db.TruncateAsync(Ct);
        _host = await PipelineTestHost.StartAsync(_db);
        _data = new ManualJournalTestData(_db, _host, Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        await _db.TruncateAsync(CancellationToken.None);
    }

    [Fact]
    public async Task P11_3_R_DOC_07_R_AUD_01_NUMBER_SERIES_CREATE_makes_a_gapless_series_of_one_fiscal_year_whose_prefix_is_the_expanded_template()
    {
        (Guid company, Guid year) = await CompanyAsync();

        CommandReply created = await _data.CreateSeriesAsync(company, year, "create");

        Assert.True(created.Status == 200, created.Body);
        Assert.Equal(("MANUAL_JOURNAL", "PerFiscalYear", year, "MJ2025-", Template, 6, 1L, true, 1L),
            (created.Json!["documentType"]!.GetValue<string>(), created.Json["seriesScope"]!.ToString(), created.Json["fiscalYearId"]!.GetValue<Guid>(), created.Json["prefix"]!.GetValue<string>(), created.Json["prefixTemplate"]!.GetValue<string>(),
             created.Json["padding"]!.GetValue<int>(), created.Json["nextNumber"]!.GetValue<long>(), created.Json["gapless"]!.GetValue<bool>(), created.Json["version"]!.GetValue<long>()));
        Guid id = created.Json["id"]!.GetValue<Guid>();
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.audit_event WHERE command_name = 'NUMBER_SERIES.CREATE' AND entity_type = 'NumberSeries' AND entity_id = @id", Ct, ("id", id)));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE command_name = 'NUMBER_SERIES.CREATE' AND event_type = 'NUMBER_SERIES_CREATED' AND aggregate_id = @id", Ct, ("id", id)));
    }

    [Theory]
    [InlineData("continuous", "number_series_scope_not_allowed")]
    [InlineData("no-year", "fiscal_year_unknown")]
    [InlineData("unknown-year", "fiscal_year_unknown")]
    [InlineData("other-year", "fiscal_year_unknown")]
    [InlineData("prefix", "number_series_field_fixed")]
    [InlineData("no-template", "prefix_template_required")]
    [InlineData("bad-template", "prefix_template_invalid")]
    [InlineData("start", "start_number_out_of_range")]
    [InlineData("no-padding", "padding_required")]
    [InlineData("long", "number_format_too_long")]
    [InlineData("longer", "prefix_too_long")]
    public async Task P11_3_D_75_NUMBER_SERIES_CREATE_refuses_a_manual_journal_series_of_another_shape_with_400_and_stores_nothing(string which, string code)
    {
        (Guid company, Guid year) = await CompanyAsync();
        object body = which switch
        {
            "continuous" => new { companyId = company, documentType = "MANUAL_JOURNAL", seriesScope = "Continuous", prefix = "MJ-", padding = 6, startNumber = 1 },
            "no-year" => Body(company, null),
            "unknown-year" => Body(company, Guid.NewGuid()),
            "other-year" => Body(company, Milestone1OrganisationFixture.FiscalYearId),
            "prefix" => new { companyId = company, documentType = "MANUAL_JOURNAL", seriesScope = "PerFiscalYear", fiscalYearId = year, prefix = "MJ-", prefixTemplate = Template, padding = 6, startNumber = 1 },
            "no-template" => Body(company, year, template: null),
            "bad-template" => Body(company, year, template: "MJ-"),
            "start" => new { companyId = company, documentType = "MANUAL_JOURNAL", seriesScope = "PerFiscalYear", fiscalYearId = year, prefixTemplate = Template, padding = 6, startNumber = 2 },
            "no-padding" => Body(company, year, padding: null),
            "long" => Body(company, year, template: new string('M', 17) + "{fiscal_year}-"),
            _ => Body(company, year, template: new string('M', 38) + "{fiscal_year}-"),
        };

        CommandReply reply = await _host.PostAsync(ManualJournalTestData.NumberSeries, body, "mjs-shape-" + which, cancellationToken: Ct);

        Assert.True(reply.Status == 400, reply.Body);
        Assert.Contains(code, reply.Json!["errors"]!.AsArray().Select(error => error!["code"]!.GetValue<string>()));
        Assert.Equal(0L, await CountAsync(company));
    }

    [Fact]
    public async Task P11_3_a_Continuous_series_of_another_type_takes_no_fiscal_year_and_no_template()
    {
        CommandReply year = await _host.PostAsync(ManualJournalTestData.NumberSeries, new { companyId = Se01, documentType = "INVENTORY_ADJUSTMENT", prefix = "X-", padding = 6, fiscalYearId = Milestone1OrganisationFixture.FiscalYearId, seriesScope = "Continuous", startNumber = 1 }, "mjs-cont-year", cancellationToken: Ct);
        CommandReply template = await _host.PostAsync(ManualJournalTestData.NumberSeries, new { companyId = Se01, documentType = "INVENTORY_ADJUSTMENT", padding = 6, prefixTemplate = "X{fiscal_year}-", seriesScope = "Continuous", startNumber = 1 }, "mjs-cont-template", cancellationToken: Ct);
        CommandReply scope = await _host.PostAsync(ManualJournalTestData.NumberSeries, new { companyId = Se01, documentType = "STOCK_STATUS_CHANGE", padding = 6, prefixTemplate = "X{fiscal_year}-", seriesScope = "PerFiscalYear", fiscalYearId = Milestone1OrganisationFixture.FiscalYearId, startNumber = 1 }, "mjs-cont-scope", cancellationToken: Ct);

        Assert.Equal([(400, "number_series_field_fixed"), (400, "prefix_template_not_allowed"), (400, "number_series_scope_not_allowed")], new[] { year, template, scope }.Select(reply => (reply.Status, reply.Code!)));
    }

    [Fact]
    public async Task P11_3_R_MD_05_R_DOC_01_one_series_per_fiscal_year_and_one_prefix_per_type_in_the_company()
    {
        (Guid company, Guid year2025) = await CompanyAsync();
        Guid year2026 = await YearAsync(company, "2026");
        Assert.Equal(200, (await _data.CreateSeriesAsync(company, year2025, "first")).Status);
        // The year's prefix as an earlier template left it on the 2025 series, which then gave a number.
        await _db.CleanupAsync($"UPDATE kernel.number_series SET prefix = 'MJ2026-', next_number = 2 WHERE company_id = '{company}' AND document_type = 'MANUAL_JOURNAL'", Ct);

        CommandReply again = await _data.CreateSeriesAsync(company, year2025, "again", "OTHER{fiscal_year}-");
        CommandReply taken = await _data.CreateSeriesAsync(company, year2026, "taken");
        // Another type's prefix is no obstacle: document numbers are unique per type (ux_document_company_type_number).
        CommandReply shared = await _data.CreateSeriesAsync(company, year2026, "shared", "JE{fiscal_year}-");

        Assert.Equal((422, "R-MD-05", "number_series_exists"), (again.Status, again.RuleId, again.Code));
        Assert.Equal((422, "R-DOC-01", "number_series_prefix_taken"), (taken.Status, taken.RuleId, taken.Code));
        Assert.True(shared.Status == 200, shared.Body);
        Assert.Equal(2L, await CountAsync(company));
    }

    [Fact]
    public async Task P11_3_P6_19_R_DOC_01_NUMBER_SERIES_UPDATE_re_expands_the_template_until_the_series_gave_a_number_and_then_keeps_prefix_and_padding()
    {
        CommandReply updated = await UpdateAsync(Fixture, "V{fiscal_year}-", 4, 1, "unused");
        Assert.True(updated.Status == 200, updated.Body);
        Assert.Equal(("V2026-", 4), (updated.Json!["prefix"]!.GetValue<string>(), updated.Json["padding"]!.GetValue<int>()));
        (Guid debit, Guid credit) = await _data.AccountsAsync();
        Guid id = await _data.PostedAsync("update", ManualJournalTestData.Pair(debit, credit));
        Assert.Equal("V2026-0001", await _host.ScalarAsync("SELECT document_number FROM kernel.document WHERE id = @id", Ct, ("id", id)));

        CommandReply padding = await UpdateAsync(Fixture, "V{fiscal_year}-", 6, 2, "used-padding");
        CommandReply template = await UpdateAsync(Fixture, "W{fiscal_year}-", 4, 2, "used-template");

        Assert.Equal((422, "R-DOC-01", "number_series_format_fixed"), (padding.Status, padding.RuleId, padding.Code));
        Assert.True(template.Status == 200, template.Body);
        Assert.Equal(("V2026-", "W{fiscal_year}-"), (template.Json!["prefix"]!.GetValue<string>(), template.Json["prefixTemplate"]!.GetValue<string>()));
        await _data.AssertInvariantsAsync();
    }

    [Fact]
    public async Task P11_3_P6_5_FISCAL_YEAR_CREATE_copies_the_types_latest_series_leaves_a_year_without_one_and_a_template_changes_only_on_the_latest()
    {
        (Guid company, Guid year2025) = await CompanyAsync();
        // P11-3: a first year gets its JOURNAL_ENTRY series only.
        Assert.Equal(0L, await CountAsync(company));
        Guid year2026 = await YearAsync(company, "2026");
        CommandReply first = await _data.CreateSeriesAsync(company, year2025, "copy", "MA{fiscal_year}/");
        Assert.True(first.Status == 200, first.Body);

        Guid year2027 = await YearAsync(company, "2027");

        Assert.Equal("MA2027/|MA{fiscal_year}/|6|1|t", await _host.ScalarAsync("SELECT concat_ws('|', prefix, prefix_template, padding, next_number, gapless) FROM kernel.number_series WHERE fiscal_year_id = @year AND document_type = 'MANUAL_JOURNAL'", Ct, ("year", year2027)));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.number_series WHERE fiscal_year_id = @year AND document_type = 'MANUAL_JOURNAL'", Ct, ("year", year2026)));
        CommandReply older = await UpdateAsync(first.Json!["id"]!.GetValue<Guid>(), "MB{fiscal_year}/", 6, 1, "older");
        Guid latest = (Guid)(await _host.ScalarAsync("SELECT id FROM kernel.number_series WHERE fiscal_year_id = @year AND document_type = 'MANUAL_JOURNAL'", Ct, ("year", year2027)))!;
        CommandReply newer = await UpdateAsync(latest, "MB{fiscal_year}/", 6, 1, "newer");
        Assert.Equal((400, "prefix_template_not_allowed"), (older.Status, older.Code));
        Assert.True(newer.Status == 200, newer.Body);
    }

    [Fact]
    public async Task P11_14_P6_21_R_DOC_01_FISCAL_YEAR_CREATE_is_refused_when_the_copied_manual_journal_prefix_is_taken_and_names_the_type()
    {
        await _db.CleanupAsync($"UPDATE kernel.number_series SET prefix = 'MJ2027-', next_number = 2 WHERE id = '{Fixture}'", Ct);

        CommandReply taken = await _host.PostAsync(FiscalYearTestData.Years, new { companyId = Se01, code = "2027" }, "mjs-taken", cancellationToken: Ct);

        FiscalYearTestData.AssertRejected(taken, "R-DOC-01", "number_series_prefix_taken");
        Assert.Contains("The MANUAL_JOURNAL template MJ{fiscal_year}- with year code 2027 gives prefix MJ2027-", taken.Body, StringComparison.Ordinal);
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.fiscal_year WHERE company_id = @id", Ct, ("id", Se01)));
        await _db.CleanupAsync($"UPDATE kernel.number_series SET next_number = 1 WHERE id = '{Fixture}'", Ct);
    }

    private static object Body(Guid company, Guid? year, string? template = Template, int? padding = 6) =>
        new { companyId = company, documentType = "MANUAL_JOURNAL", seriesScope = "PerFiscalYear", fiscalYearId = year, prefixTemplate = template, padding, startNumber = 1 };

    /// <summary>A company with its first fiscal year, 2025, and no manual journal series.</summary>
    private async Task<(Guid Company, Guid Year)> CompanyAsync()
    {
        Guid company = await FiscalYearTestData.CreateCompanyAsync(_host, "MJSER", "556100-1101", Ct);
        CommandReply year = await _host.PostAsync(FiscalYearTestData.Years, new { companyId = company, code = "2025", startDate = "2025-01-01", months = 12, journalEntryPrefixTemplate = "JE{fiscal_year}-", journalEntryPadding = 6 }, "mjs-2025", cancellationToken: Ct);
        Assert.True(year.Status == 200, year.Body);
        return (company, year.Json!["id"]!.GetValue<Guid>());
    }

    private async Task<Guid> YearAsync(Guid company, string code)
    {
        CommandReply year = await _host.PostAsync(FiscalYearTestData.Years, new { companyId = company, code }, "mjs-" + code, cancellationToken: Ct);
        Assert.True(year.Status == 200, year.Body);
        return year.Json!["id"]!.GetValue<Guid>();
    }

    private Task<CommandReply> UpdateAsync(Guid series, string template, int padding, long version, string key) =>
        _host.PostAsync($"{ManualJournalTestData.NumberSeries}/{series}/update", new { prefixTemplate = template, padding }, "mjs-update-" + key, ifMatch: $"\"{version}\"", cancellationToken: Ct);

    private async Task<long> CountAsync(Guid company) =>
        (long)(await _host.ScalarAsync("SELECT count(*) FROM kernel.number_series WHERE company_id = @company AND document_type = 'MANUAL_JOURNAL'", Ct, ("company", company)))!;
}
