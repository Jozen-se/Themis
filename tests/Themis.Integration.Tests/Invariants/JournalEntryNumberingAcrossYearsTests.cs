using Npgsql;
using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Documents;
using Themis.Kernel.Organisation;
using Themis.Kernel.Posting;

namespace Themis.Integration.Tests.Invariants;

/// <summary>
/// I-09 across fiscal years (milestone 2 step 6 brief, Tests; P6-2, P6-5, P6-6; R-DOC-04, R-DOC-07, R-DOC-08): journal entry
/// numbers stay gapless per fiscal year while FISCAL_YEAR.CREATE adds SE01's year 2027 with its own JOURNAL_ENTRY series,
/// NUMBER_SERIES.UPDATE changes that series' prefix and prefix_template before its first number, and postings land in both
/// years, interleaved. Everything goes through the commands; db/invariants/I-09.sql then returns no row.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class JournalEntryNumberingAcrossYearsTests : IAsyncLifetime
{
    private const string Series = "/v1/kernel/number-series";

    private static readonly Guid Se01 = Milestone1OrganisationFixture.CompanyId;
    private static readonly Guid JeSeries2026 = Milestone1NumberSeriesFixture.JournalEntrySeriesId;

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;

    public JournalEntryNumberingAcrossYearsTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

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

    [Fact]
    public async Task I_09_R_DOC_07_P6_2_P6_5_P6_6_journal_entry_numbers_stay_gapless_per_fiscal_year_across_FISCAL_YEAR_CREATE_a_prefix_template_change_and_postings_in_both_years()
    {
        Guid item = await FiscalYearTestData.CreateItemAsync(_host, "I09-ITEM", Milestone1GeneralLedgerFixture.TradeGoods, Ct);

        // A posting in 2026 before the new year exists.
        Assert.Equal("JE2026-000001", await PostAsync(item, "2026-03-10", "i09-a"));

        // FISCAL_YEAR.CREATE appends 2027 (P6-5) and copies the JOURNAL_ENTRY series with its template, starting at 1.
        CommandReply year = await _host.PostAsync(FiscalYearTestData.Years, new { companyId = Se01, code = "2027" }, "i09-year", cancellationToken: Ct);
        Assert.True(year.Status == 200, year.Body);
        Guid year2027 = year.Json!["id"]!.GetValue<Guid>();
        Guid jeSeries2027 = (Guid)(await _host.ScalarAsync("SELECT id FROM kernel.number_series WHERE company_id = @company AND document_type = 'JOURNAL_ENTRY' AND fiscal_year_id = @year", Ct, ("company", Se01), ("year", year2027)))!;
        Assert.Equal(("JE2027-", "JE{fiscal_year}-", 1L), await FormatAsync(jeSeries2027));

        // A posting in 2026 after the new year exists still takes the 2026 series.
        Assert.Equal("JE2026-000002", await PostAsync(item, "2026-11-20", "i09-b"));

        // NUMBER_SERIES.UPDATE of the 2027 series before its first number: a new prefix_template (P6-6, the type's latest PerFiscalYear
        // series), from which its own prefix is re-expanded (D3, owner 2026-12-18); the 2026 series, which already gave numbers, keeps its own.
        CommandReply update = await _host.PostAsync($"{Series}/{jeSeries2027}/update", new { padding = 6, prefixTemplate = "J{fiscal_year}/" }, "i09-update", ifMatch: "\"1\"", cancellationToken: Ct);
        Assert.True(update.Status == 200, update.Body);
        Assert.Equal(("J2027/", "J{fiscal_year}/", 2L), await FormatAsync(jeSeries2027));
        Assert.Equal(("JE2026-", "JE{fiscal_year}-", 1L), await FormatAsync(JeSeries2026));

        // Postings interleaved across the two years; each year counts on its own from 1.
        Assert.Equal("J2027/000001", await PostAsync(item, "2027-01-15", "i09-c"));
        Assert.Equal("JE2026-000003", await PostAsync(item, "2026-12-31", "i09-d"));
        Assert.Equal("J2027/000002", await PostAsync(item, "2027-06-01", "i09-e"));
        Assert.Equal("J2027/000003", await PostAsync(item, "2027-12-31", "i09-f"));

        // P6-2: taking numbers moved the counters and left the versions alone (the 2027 series is at 2 from its one update).
        Assert.Equal((4L, 1L), await CounterAsync(JeSeries2026));
        Assert.Equal((4L, 2L), await CounterAsync(jeSeries2027));
        Assert.Equal(year2027, await _host.ScalarAsync("SELECT p.fiscal_year_id FROM kernel.journal_entry e JOIN kernel.fiscal_period p ON p.id = e.fiscal_period_id WHERE e.entry_number = 'J2027/000001'", Ct));

        // I-09: every gapless series' numbers 1 to next_number - 1 exist exactly once among its year's entries, and every entry is counted.
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.ConnectionStringFor("themis_migrator"), Ct);
        Assert.Empty(await InvariantQueries.RowsAsync(connection, "I-09", Ct));
    }

    private async Task<string> PostAsync(Guid item, string postingDate, string key)
    {
        Guid draft = await FiscalYearTestData.DraftAsync(_host, item, postingDate, key, Ct);
        CommandReply posted = await FiscalYearTestData.PostAdjustmentAsync(_host, draft, key, Ct);
        Assert.True(posted.Status == 200, posted.Body);
        return (string)(await _host.ScalarAsync("SELECT entry_number FROM kernel.journal_entry WHERE source_document_id = @id", Ct, ("id", draft)))!;
    }

    private async Task<(string Prefix, string Template, long Version)> FormatAsync(Guid series) =>
        ((string)(await _host.ScalarAsync("SELECT prefix FROM kernel.number_series WHERE id = @id", Ct, ("id", series)))!,
            (string)(await _host.ScalarAsync("SELECT prefix_template FROM kernel.number_series WHERE id = @id", Ct, ("id", series)))!,
            (long)(await _host.ScalarAsync("SELECT version FROM kernel.number_series WHERE id = @id", Ct, ("id", series)))!);

    private async Task<(long NextNumber, long Version)> CounterAsync(Guid series) =>
        ((long)(await _host.ScalarAsync("SELECT next_number FROM kernel.number_series WHERE id = @id", Ct, ("id", series)))!,
            (long)(await _host.ScalarAsync("SELECT version FROM kernel.number_series WHERE id = @id", Ct, ("id", series)))!);
}
