using System.Text.Json.Nodes;
using Themis.Integration.Tests.MasterData;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Documents;
using Themis.Kernel.Organisation;

namespace Themis.Integration.Tests.Documents;

/// <summary>
/// NUMBER_SERIES.CREATE, UPDATE and READ and INSTALLATION_NUMBER_SERIES.UPDATE and READ end to end through the pipeline
/// (milestone 2 step 6 brief, Build item 2 and Tests; P6-2, P6-6, P6-11): a company series of a type other than
/// JOURNAL_ENTRY is Continuous and one per company and type (R-MD-05), its gapless flag comes from the document type
/// (R-DOC-07); a gapless series' format is fixed once it gave a number (R-DOC-01); a template only on the type's latest
/// PerFiscalYear series; fixed fields are a 400; the version is the ETag (R-API-02) and taking a number leaves it alone (P6-2);
/// one audit event and one outbox row per changed row (R-AUD-01). The race tests are in <see cref="NumberSeriesRaceTests"/>.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class NumberSeriesCommandTests : IAsyncLifetime
{
    private const string Series = "/v1/kernel/number-series";
    private const string InstallationSeries = "/v1/kernel/installation-number-series";
    private const string June = "2026-06-15";

    private static readonly Guid Se01 = Milestone1OrganisationFixture.CompanyId;
    private static readonly Guid IaSeries = Milestone1NumberSeriesFixture.InventoryAdjustmentSeriesId;
    private static readonly Guid JeSeries = Milestone1NumberSeriesFixture.JournalEntrySeriesId;
    private static readonly Guid PartySeries = Guid.Parse("00000000-0000-7000-8000-000000000a02");

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;
    private int _items;

    public NumberSeriesCommandTests(PostgresFixture db)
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
        await NumberSeriesTestData.RestoreAsync(_db, CancellationToken.None);
    }

    // ---- CREATE ------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task P6_6_R_DOC_07_R_AUD_01_R_LED_08_CREATE_makes_a_Continuous_series_with_the_registry_gapless_flag_starting_at_the_start_number_with_one_audit_event_and_NUMBER_SERIES_CREATED()
    {
        await NumberSeriesTestData.RemoveInventoryAdjustmentSeriesAsync(_db, Ct);

        CommandReply created = await _host.PostAsync(Series, new { companyId = Se01, documentType = "INVENTORY_ADJUSTMENT", prefix = "ADJ-", padding = 4, startNumber = 500 }, "ns-create", cancellationToken: Ct);

        Assert.True(created.Status == 200, created.Body);
        Assert.Equal("\"1\"", created.ETag);
        Guid id = created.Json!["id"]!.GetValue<Guid>();
        Assert.Equal((Se01, "INVENTORY_ADJUSTMENT", "Continuous", "ADJ-", 4, 500L, false, 1L),
            (created.Json["companyId"]!.GetValue<Guid>(), created.Json["documentType"]!.GetValue<string>(), created.Json["seriesScope"]!.ToString(), created.Json["prefix"]!.GetValue<string>(),
             created.Json["padding"]!.GetValue<int>(), created.Json["nextNumber"]!.GetValue<long>(), created.Json["gapless"]!.GetValue<bool>(), created.Json["version"]!.GetValue<long>()));
        Assert.Null(created.Json["fiscalYearId"]?.GetValue<Guid>());
        Assert.Null(created.Json["prefixTemplate"]?.GetValue<string>());
        // R-DOC-07: the registry's flag for the type, in both columns the foreign key to the registry compares.
        Assert.Equal(false, await _host.ScalarAsync("SELECT type_requires_gapless FROM kernel.number_series WHERE id = @id", Ct, ("id", id)));
        Assert.Equal(500L, await _host.ScalarAsync("SELECT next_number FROM kernel.number_series WHERE id = @id", Ct, ("id", id)));

        // R-AUD-01 (P6-11): one audit event and one NUMBER_SERIES_CREATED for the one new row, in the series' company (D-50).
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.audit_event WHERE command_name = 'NUMBER_SERIES.CREATE' AND entity_type = 'NumberSeries' AND entity_id = @id", Ct, ("id", id)));
        Assert.Equal("ADJ-", await _host.ScalarAsync("SELECT changes->'prefix'->>'after' FROM kernel.audit_event WHERE command_name = 'NUMBER_SERIES.CREATE'", Ct));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE event_type = 'NUMBER_SERIES_CREATED'", Ct));
        Assert.Equal(("NUMBER_SERIES", id, Se01), ((string)(await _host.ScalarAsync("SELECT aggregate_type FROM kernel.outbox_event WHERE event_type = 'NUMBER_SERIES_CREATED'", Ct))!,
            (Guid)(await _host.ScalarAsync("SELECT aggregate_id FROM kernel.outbox_event WHERE event_type = 'NUMBER_SERIES_CREATED'", Ct))!,
            (Guid)(await _host.ScalarAsync("SELECT company_id FROM kernel.outbox_event WHERE event_type = 'NUMBER_SERIES_CREATED'", Ct))!));

        // The posting finds the new series: its first document number is ADJ-0500.
        CommandReply posted = await PostAdjustmentAsync("create");
        Assert.True(posted.Status == 200, posted.Body);
        Assert.Equal("ADJ-0500", posted.Json!["documentNumber"]!.GetValue<string>());
    }

    [Fact]
    public async Task R_MD_05_P6_6_R_API_01_a_second_company_series_for_the_same_document_type_is_422_number_series_exists_and_a_repeated_key_replays_its_result()
    {
        object body = new { companyId = Se01, documentType = "INVENTORY_ADJUSTMENT", prefix = "SECOND-", padding = 6 };

        CommandReply duplicate = await _host.PostAsync(Series, body, "ns-dup", cancellationToken: Ct);
        CommandReply replay = await _host.PostAsync(Series, body, "ns-dup", cancellationToken: Ct);

        Assert.Equal(422, duplicate.Status);
        Assert.Equal("application/problem+json", duplicate.MediaType);
        Assert.Equal(("R-MD-05", "number_series_exists"), (duplicate.RuleId, duplicate.Code));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.number_series WHERE company_id = @company AND document_type = 'INVENTORY_ADJUSTMENT'", Ct, ("company", Se01)));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE event_type = 'NUMBER_SERIES_CREATED'", Ct));
        // R-API-01, R-API-03: the rejection is the key's result, replayed without running the command again.
        Assert.Equal(422, replay.Status);
        Assert.True(replay.Replayed);
        Assert.Equal("number_series_exists", replay.Code);
    }

    [Fact]
    public async Task R_API_01_P6_6_a_repeated_idempotency_key_replays_the_created_series_and_creates_nothing_more()
    {
        await NumberSeriesTestData.RemoveInventoryAdjustmentSeriesAsync(_db, Ct);
        object body = new { companyId = Se01, documentType = "INVENTORY_ADJUSTMENT", prefix = "IA2-", padding = 6 };

        CommandReply first = await _host.PostAsync(Series, body, "ns-replay", cancellationToken: Ct);
        CommandReply again = await _host.PostAsync(Series, body, "ns-replay", cancellationToken: Ct);

        Assert.True(first.Status == 200, first.Body);
        Assert.Equal(200, again.Status);
        Assert.True(again.Replayed);
        Assert.Equal(first.Body, again.Body);
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.number_series WHERE company_id = @company AND document_type = 'INVENTORY_ADJUSTMENT'", Ct, ("company", Se01)));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE event_type = 'NUMBER_SERIES_CREATED'", Ct));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.audit_event WHERE command_name = 'NUMBER_SERIES.CREATE'", Ct));
    }

    [Fact]
    public async Task R_API_03_P6_6_CREATE_refuses_the_numbering_only_types_JOURNAL_ENTRY_and_PARTY_a_PerFiscalYear_series_of_another_type_an_unknown_type_a_start_number_below_1_a_long_prefix_and_a_wide_padding_with_400_all_together()
    {
        await NumberSeriesTestData.RemoveInventoryAdjustmentSeriesAsync(_db, Ct);

        CommandReply journal = await _host.PostAsync(Series, new { companyId = Se01, documentType = "JOURNAL_ENTRY", prefix = "JE-", padding = 6 }, "ns-bad-je", cancellationToken: Ct);
        CommandReply perYear = await _host.PostAsync(Series, new { companyId = Se01, documentType = "INVENTORY_ADJUSTMENT", prefix = "IA-", padding = 6, seriesScope = "PerFiscalYear" }, "ns-bad-scope", cancellationToken: Ct);
        CommandReply unknown = await _host.PostAsync(Series, new { companyId = Se01, documentType = "NO_SUCH_TYPE", prefix = "X-", padding = 6 }, "ns-bad-type", cancellationToken: Ct);
        // The owner's answer of 2026-12-18 (a): every numbering-only type is refused, PARTY as well as JOURNAL_ENTRY.
        CommandReply party = await _host.PostAsync(Series, new { companyId = Se01, documentType = "PARTY", prefix = "CP-", padding = 6 }, "ns-bad-party", cancellationToken: Ct);
        CommandReply start = await _host.PostAsync(Series, new { companyId = Se01, documentType = "INVENTORY_ADJUSTMENT", prefix = "IA-", padding = 6, startNumber = 0 }, "ns-bad-start", cancellationToken: Ct);
        CommandReply all = await _host.PostAsync(Series, new { companyId = Se01, documentType = "INVENTORY_ADJUSTMENT", prefix = new string('P', 41), padding = 21, startNumber = -5 }, "ns-bad-all", cancellationToken: Ct);
        CommandReply edge = await _host.PostAsync(Series, new { companyId = Se01, documentType = "INVENTORY_ADJUSTMENT", prefix = new string('P', 40), padding = 20, startNumber = 1 }, "ns-edge", cancellationToken: Ct);

        AssertInvalid(journal, "number_series_type_not_allowed");
        AssertInvalid(party, "number_series_type_not_allowed");
        AssertInvalid(perYear, "number_series_scope_not_allowed");
        AssertInvalid(unknown, "document_type_unknown");
        AssertInvalid(start, "start_number_out_of_range");
        Assert.Equal(400, all.Status);
        Assert.Equal(["padding_out_of_range", "prefix_too_long", "start_number_out_of_range"], Codes(all).Order(StringComparer.Ordinal).ToArray());
        // Invalid input is checked before the transaction and not stored (RR-51).
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.idempotency_record WHERE key LIKE 'ns-bad-%'", Ct));
        // Exactly 40 characters and a padding of 20 are accepted.
        Assert.True(edge.Status == 200, edge.Body);
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.number_series WHERE company_id = @company AND document_type = 'INVENTORY_ADJUSTMENT'", Ct, ("company", Se01)));
    }

    // ---- UPDATE ------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task R_API_02_R_API_03_P6_6_UPDATE_carries_the_whole_format_an_absent_padding_is_400_padding_required_and_an_absent_prefix_means_no_prefix()
    {
        // The owner's answer of 2026-12-18 (b): as COMPANY.UPDATE, the command restates the whole format.
        CommandReply noPadding = await _host.PostAsync(UpdateRoute(IaSeries), new { prefix = "ADJ-" }, "ns-no-padding", ifMatch: "\"1\"", cancellationToken: Ct);
        CommandReply noPrefix = await _host.PostAsync(UpdateRoute(IaSeries), new { padding = 8 }, "ns-no-prefix", ifMatch: "\"1\"", cancellationToken: Ct);

        AssertInvalid(noPadding, "padding_required");
        Assert.True(noPrefix.Status == 200, noPrefix.Body);
        Assert.Null(noPrefix.Json!["prefix"]?.GetValue<string>());
        Assert.Equal((8, 2L), (noPrefix.Json["padding"]!.GetValue<int>(), noPrefix.Json["version"]!.GetValue<long>()));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.number_series WHERE id = @id AND prefix IS NULL AND padding = 8", Ct, ("id", IaSeries)));
    }

    [Fact]
    public async Task P6_2_R_API_02_UPDATE_with_a_version_read_before_a_posting_took_a_number_succeeds_because_taking_a_number_leaves_the_version_alone()
    {
        CommandReply read = await _host.GetAsync($"{Series}/{IaSeries}", cancellationToken: Ct);
        Assert.Equal(200, read.Status);
        Assert.Equal("\"1\"", read.ETag);

        CommandReply posted = await PostAdjustmentAsync("p62");
        Assert.True(posted.Status == 200, posted.Body);
        Assert.Equal("IA-000001", posted.Json!["documentNumber"]!.GetValue<string>());
        Assert.Equal(2L, await _host.ScalarAsync("SELECT next_number FROM kernel.number_series WHERE id = @id", Ct, ("id", IaSeries)));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT version FROM kernel.number_series WHERE id = @id", Ct, ("id", IaSeries)));

        CommandReply updated = await _host.PostAsync(UpdateRoute(IaSeries), new { prefix = "ADJ-", padding = 4 }, "ns-p62", ifMatch: read.ETag, cancellationToken: Ct);

        Assert.True(updated.Status == 200, updated.Body);
        Assert.Equal("\"2\"", updated.ETag);
        Assert.Equal(("ADJ-", 4, 2L, 2L), (updated.Json!["prefix"]!.GetValue<string>(), updated.Json["padding"]!.GetValue<int>(), updated.Json["nextNumber"]!.GetValue<long>(), updated.Json["version"]!.GetValue<long>()));
        // INVENTORY_ADJUSTMENT is not gapless, so its format may change after it gave numbers (P6-6); the next number uses it.
        CommandReply next = await PostAdjustmentAsync("p62-next");
        Assert.True(next.Status == 200, next.Body);
        Assert.Equal("ADJ-0002", next.Json!["documentNumber"]!.GetValue<string>());
        Assert.Equal(2L, await _host.ScalarAsync("SELECT version FROM kernel.number_series WHERE id = @id", Ct, ("id", IaSeries)));
    }

    [Fact]
    public async Task R_DOC_01_P6_6_a_gapless_series_prefix_and_padding_are_fixed_once_next_number_is_above_1_with_422_number_series_format_fixed()
    {
        // Before the first number the JOURNAL_ENTRY series may change its format.
        CommandReply early = await _host.PostAsync(UpdateRoute(JeSeries), new { prefix = "VER2026-", padding = 5 }, "ns-je-early", ifMatch: "\"1\"", cancellationToken: Ct);
        Assert.True(early.Status == 200, early.Body);

        CommandReply posted = await PostAdjustmentAsync("gapless");
        Assert.True(posted.Status == 200, posted.Body);
        Assert.Equal("VER2026-00001", await _host.ScalarAsync("SELECT entry_number FROM kernel.journal_entry", Ct));
        Assert.Equal(2L, await _host.ScalarAsync("SELECT next_number FROM kernel.number_series WHERE id = @id", Ct, ("id", JeSeries)));

        CommandReply prefix = await _host.PostAsync(UpdateRoute(JeSeries), new { prefix = "JE2026-", padding = 5 }, "ns-je-prefix", ifMatch: "\"2\"", cancellationToken: Ct);
        CommandReply padding = await _host.PostAsync(UpdateRoute(JeSeries), new { prefix = "VER2026-", padding = 6 }, "ns-je-padding", ifMatch: "\"2\"", cancellationToken: Ct);
        // The same format with a new template for the next year is not a format change of this series.
        CommandReply template = await _host.PostAsync(UpdateRoute(JeSeries), new { prefix = "VER2026-", padding = 5, prefixTemplate = "VER{fiscal_year}-" }, "ns-je-template", ifMatch: "\"2\"", cancellationToken: Ct);

        Assert.Equal(422, prefix.Status);
        Assert.Equal(("R-DOC-01", "number_series_format_fixed"), (prefix.RuleId, prefix.Code));
        Assert.Equal(422, padding.Status);
        Assert.Equal(("R-DOC-01", "number_series_format_fixed"), (padding.RuleId, padding.Code));
        Assert.True(template.Status == 200, template.Body);
        Assert.Equal(("VER2026-", 5, "VER{fiscal_year}-", 3L), (template.Json!["prefix"]!.GetValue<string>(), template.Json["padding"]!.GetValue<int>(), template.Json["prefixTemplate"]!.GetValue<string>(), template.Json["version"]!.GetValue<long>()));
        Assert.Equal("VER2026-", await _host.ScalarAsync("SELECT prefix FROM kernel.number_series WHERE id = @id", Ct, ("id", JeSeries)));
        // One NUMBER_SERIES_UPDATED per accepted update, none for the refused ones (R-AUD-01).
        Assert.Equal(2L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE event_type = 'NUMBER_SERIES_UPDATED'", Ct));
    }

    [Fact]
    public async Task P6_6_R_AUD_01_R_LED_08_a_template_is_accepted_only_on_the_types_latest_PerFiscalYear_series_and_must_hold_fiscal_year_once_and_expand_within_40_characters()
    {
        Guid series2027 = await NumberSeriesTestData.AddJournalEntryYearAsync(_db, "2027", Ct);

        CommandReply older = await _host.PostAsync(UpdateRoute(JeSeries), new { prefix = "JE2026-", padding = 6, prefixTemplate = "J{fiscal_year}/" }, "ns-t-older", ifMatch: "\"1\"", cancellationToken: Ct);
        CommandReply continuous = await _host.PostAsync(UpdateRoute(IaSeries), new { prefix = "IA-", padding = 6, prefixTemplate = "IA{fiscal_year}-" }, "ns-t-continuous", ifMatch: "\"1\"", cancellationToken: Ct);
        CommandReply missing = await _host.PostAsync(UpdateRoute(series2027), new { prefix = "JE2027-", padding = 6, prefixTemplate = "JE-" }, "ns-t-missing", ifMatch: "\"1\"", cancellationToken: Ct);
        CommandReply twice = await _host.PostAsync(UpdateRoute(series2027), new { prefix = "JE2027-", padding = 6, prefixTemplate = "{fiscal_year}{fiscal_year}" }, "ns-t-twice", ifMatch: "\"1\"", cancellationToken: Ct);
        CommandReply tooLong = await _host.PostAsync(UpdateRoute(series2027), new { prefix = "JE2027-", padding = 6, prefixTemplate = new string('J', 37) + "{fiscal_year}" }, "ns-t-long", ifMatch: "\"1\"", cancellationToken: Ct);
        CommandReply exact = await _host.PostAsync(UpdateRoute(series2027), new { prefix = "JE2027-", padding = 6, prefixTemplate = new string('J', 36) + "{fiscal_year}" }, "ns-t-exact", ifMatch: "\"1\"", cancellationToken: Ct);

        AssertInvalid(older, "prefix_template_not_allowed");
        AssertInvalid(continuous, "prefix_template_not_allowed");
        AssertInvalid(missing, "prefix_template_invalid");
        AssertInvalid(twice, "prefix_template_invalid");
        // Assumption stated in the pull request: the expanded prefix is checked with the series' own fiscal year code (2027).
        AssertInvalid(tooLong, "prefix_too_long");
        Assert.True(exact.Status == 200, exact.Body);
        Assert.Equal(new string('J', 36) + "{fiscal_year}", await _host.ScalarAsync("SELECT prefix_template FROM kernel.number_series WHERE id = @id", Ct, ("id", series2027)));
        Assert.Equal("JE{fiscal_year}-", await _host.ScalarAsync("SELECT prefix_template FROM kernel.number_series WHERE id = @id", Ct, ("id", JeSeries)));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT version FROM kernel.number_series WHERE id = @id", Ct, ("id", JeSeries)));
        // R-AUD-01 (P6-11): the audit event names the changed field only, before and after.
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.audit_event WHERE command_name = 'NUMBER_SERIES.UPDATE' AND entity_id = @id", Ct, ("id", series2027)));
        Assert.Equal("JE{fiscal_year}-", await _host.ScalarAsync("SELECT changes->'prefixTemplate'->>'before' FROM kernel.audit_event WHERE command_name = 'NUMBER_SERIES.UPDATE'", Ct));
        Assert.Equal(false, await _host.ScalarAsync("SELECT changes ? 'prefix' FROM kernel.audit_event WHERE command_name = 'NUMBER_SERIES.UPDATE'", Ct));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE event_type = 'NUMBER_SERIES_UPDATED' AND aggregate_id = @id", Ct, ("id", series2027)));
    }

    [Fact]
    public async Task P6_6_R_API_02_a_request_carrying_a_fixed_field_is_400_number_series_field_fixed_even_with_the_current_value_and_nothing_is_stored()
    {
        CommandReply company = await _host.PostAsync(UpdateRoute(IaSeries), new { prefix = "IA-", padding = 6, documentType = "INVENTORY_ADJUSTMENT", gapless = false, nextNumber = 1 }, "ns-fixed", ifMatch: "\"1\"", cancellationToken: Ct);
        CommandReply scope = await _host.PostAsync(UpdateRoute(IaSeries), new { prefix = "IA-", padding = 6, seriesScope = "Continuous" }, "ns-fixed-scope", ifMatch: "\"1\"", cancellationToken: Ct);
        CommandReply installation = await _host.PostAsync(InstallationUpdateRoute(PartySeries), new { prefix = "P-", padding = 6, nextNumber = 100 }, "ns-fixed-party", ifMatch: "\"1\"", cancellationToken: Ct);

        AssertInvalid(company, "number_series_field_fixed");
        Assert.Contains("documentType", company.Json!["errors"]![0]!["details"]!["field"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("nextNumber", company.Json["errors"]![0]!["details"]!["field"]!.GetValue<string>(), StringComparison.Ordinal);
        AssertInvalid(scope, "number_series_field_fixed");
        AssertInvalid(installation, "number_series_field_fixed");
        Assert.Equal(1L, await _host.ScalarAsync("SELECT version FROM kernel.number_series WHERE id = @id", Ct, ("id", IaSeries)));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE event_type = 'NUMBER_SERIES_UPDATED'", Ct));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.idempotency_record WHERE key LIKE 'ns-fixed%'", Ct));
    }

    [Fact]
    public async Task R_API_02_P6_6_a_stale_If_Match_is_412_version_stale_and_a_series_of_the_other_level_or_none_is_404()
    {
        CommandReply first = await _host.PostAsync(UpdateRoute(IaSeries), new { prefix = "A-", padding = 3 }, "ns-412-first", ifMatch: "\"1\"", cancellationToken: Ct);
        CommandReply stale = await _host.PostAsync(UpdateRoute(IaSeries), new { prefix = "B-", padding = 3 }, "ns-412-stale", ifMatch: "\"1\"", cancellationToken: Ct);
        CommandReply staleParty = await _host.PostAsync(InstallationUpdateRoute(PartySeries), new { prefix = "PP-", padding = 6 }, "ns-412-party", ifMatch: "\"7\"", cancellationToken: Ct);
        CommandReply partyAsCompany = await _host.PostAsync(UpdateRoute(PartySeries), new { prefix = "PP-", padding = 6 }, "ns-404-party", ifMatch: "\"1\"", cancellationToken: Ct);
        CommandReply companyAsInstallation = await _host.PostAsync(InstallationUpdateRoute(IaSeries), new { prefix = "IA-", padding = 6 }, "ns-404-ia", ifMatch: "\"2\"", cancellationToken: Ct);
        CommandReply none = await _host.PostAsync(UpdateRoute(Guid.NewGuid()), new { prefix = "X-", padding = 6 }, "ns-404-none", ifMatch: "\"1\"", cancellationToken: Ct);
        CommandReply readParty = await _host.GetAsync($"{Series}/{PartySeries}", cancellationToken: Ct);
        CommandReply readIaAsInstallation = await _host.GetAsync($"{InstallationSeries}/{IaSeries}", cancellationToken: Ct);

        Assert.True(first.Status == 200, first.Body);
        Assert.Equal(412, stale.Status);
        Assert.Equal("version_stale", stale.Code);
        Assert.Equal(412, staleParty.Status);
        Assert.Equal("version_stale", staleParty.Code);
        Assert.All(new[] { partyAsCompany, companyAsInstallation, none, readParty, readIaAsInstallation }, reply =>
        {
            Assert.Equal(404, reply.Status);
            Assert.Equal("number_series_not_found", reply.Code);
        });
        Assert.Equal("A-", await _host.ScalarAsync("SELECT prefix FROM kernel.number_series WHERE id = @id", Ct, ("id", IaSeries)));
        Assert.Equal(2L, await _host.ScalarAsync("SELECT version FROM kernel.number_series WHERE id = @id", Ct, ("id", IaSeries)));
        Assert.Equal("P-", await _host.ScalarAsync("SELECT prefix FROM kernel.number_series WHERE id = @id", Ct, ("id", PartySeries)));
    }

    // ---- INSTALLATION_NUMBER_SERIES ----------------------------------------------------------------------------------

    [Fact]
    public async Task P6_6_R_API_02_R_DOC_01_the_PARTY_series_is_read_through_INSTALLATION_NUMBER_SERIES_READ_for_its_version_and_its_format_changes_at_any_time()
    {
        CommandReply list = await _host.GetAsync(InstallationSeries, cancellationToken: Ct);
        CommandReply read = await _host.GetAsync($"{InstallationSeries}/{PartySeries}", cancellationToken: Ct);

        Assert.Equal(200, list.Status);
        JsonNode party = Assert.Single(list.Json!.AsArray())!;
        Assert.Equal((PartySeries, "PARTY", false), (party["id"]!.GetValue<Guid>(), party["documentType"]!.GetValue<string>(), party["gapless"]!.GetValue<bool>()));
        Assert.Null(party["companyId"]?.GetValue<Guid>());
        Assert.Equal(200, read.Status);
        Assert.Equal("\"1\"", read.ETag);
        // The fixture party took P-000001, so the series has given a number; it is not gapless, so its format may still change.
        Assert.Equal(2L, read.Json!["nextNumber"]!.GetValue<long>());

        CommandReply updated = await _host.PostAsync(InstallationUpdateRoute(PartySeries), new { prefix = "PTY", padding = 8 }, "ns-party", ifMatch: read.ETag, cancellationToken: Ct);
        CommandReply template = await _host.PostAsync(InstallationUpdateRoute(PartySeries), new { prefix = "PTY", padding = 8, prefixTemplate = "P{fiscal_year}" }, "ns-party-template", ifMatch: "\"2\"", cancellationToken: Ct);

        Assert.True(updated.Status == 200, updated.Body);
        Assert.Equal("\"2\"", updated.ETag);
        Assert.Equal(("PTY", 8, 2L), (updated.Json!["prefix"]!.GetValue<string>(), updated.Json["padding"]!.GetValue<int>(), updated.Json["nextNumber"]!.GetValue<long>()));
        AssertInvalid(template, "prefix_template_not_allowed");
        // R-AUD-01, D-50: one audit event and one NUMBER_SERIES_UPDATED with no company for the installation-level row.
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.audit_event WHERE command_name = 'INSTALLATION_NUMBER_SERIES.UPDATE' AND entity_type = 'NumberSeries' AND entity_id = @id", Ct, ("id", PartySeries)));
        Assert.Equal("P-", await _host.ScalarAsync("SELECT changes->'prefix'->>'before' FROM kernel.audit_event WHERE command_name = 'INSTALLATION_NUMBER_SERIES.UPDATE'", Ct));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE event_type = 'NUMBER_SERIES_UPDATED' AND aggregate_id = @id AND company_id IS NULL", Ct, ("id", PartySeries)));
    }

    // ---- READ and scope ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task R_API_02_P6_6_NUMBER_SERIES_READ_lists_the_company_series_by_type_and_fiscal_year_and_reads_one_with_its_version_as_ETag()
    {
        Guid series2027 = await NumberSeriesTestData.AddJournalEntryYearAsync(_db, "2027", Ct);

        CommandReply list = await _host.GetAsync($"/v1/kernel/companies/{Se01}/number-series", cancellationToken: Ct);
        CommandReply one = await _host.GetAsync($"{Series}/{JeSeries}", cancellationToken: Ct);

        Assert.Equal(200, list.Status);
        Assert.Equal(new[] { IaSeries, JeSeries, series2027 }, list.Json!.AsArray().Select(series => series!["id"]!.GetValue<Guid>()).ToArray());
        Assert.Equal(200, one.Status);
        Assert.Equal("\"1\"", one.ETag);
        Assert.Equal(("JOURNAL_ENTRY", "PerFiscalYear", Milestone1OrganisationFixture.FiscalYearId, "JE2026-", "JE{fiscal_year}-", true),
            (one.Json!["documentType"]!.GetValue<string>(), one.Json["seriesScope"]!.ToString(), one.Json["fiscalYearId"]!.GetValue<Guid>(), one.Json["prefix"]!.GetValue<string>(), one.Json["prefixTemplate"]!.GetValue<string>(), one.Json["gapless"]!.GetValue<bool>()));
    }

    [Fact]
    public async Task R_SEC_01_P6_6_scopes_follow_the_type_level_marker_a_company_series_is_scoped_to_its_company_and_the_installation_series_to_the_installation()
    {
        await using MasterDataTestData data = await MasterDataTestData.CreateAsync(_db, Ct);
        Guid otherSeries = Guid.NewGuid();
        await _db.CleanupAsync(NumberSeriesTestData.ContinuousSeriesSql(otherSeries, data.OtherCompany, "INVENTORY_ADJUSTMENT", "SE02-"), Ct);
        try
        {
            // The organisation administrator holds the permissions in SE01 only: another company's series is out of scope.
            CommandReply otherRead = await _host.GetAsync($"{Series}/{otherSeries}", cancellationToken: Ct);
            CommandReply otherUpdate = await _host.PostAsync(UpdateRoute(otherSeries), new { prefix = "X-", padding = 6 }, "ns-sec-other-update", ifMatch: "\"1\"", cancellationToken: Ct);
            CommandReply otherList = await _host.GetAsync($"/v1/kernel/companies/{data.OtherCompany}/number-series", cancellationToken: Ct);
            CommandReply otherCreate = await _host.PostAsync(Series, new { companyId = data.OtherCompany, documentType = "INVENTORY_ADJUSTMENT", prefix = "X-", padding = 6 }, "ns-sec-other-create", cancellationToken: Ct);
            // The clerk holds none of the number series permissions anywhere.
            CommandReply clerkRead = await _host.GetAsync($"{Series}/{IaSeries}", subject: TestUsers.ClerkSubject, cancellationToken: Ct);
            CommandReply clerkUpdate = await _host.PostAsync(UpdateRoute(IaSeries), new { prefix = "X-", padding = 6 }, "ns-sec-clerk-update", ifMatch: "\"1\"", subject: TestUsers.ClerkSubject, cancellationToken: Ct);
            CommandReply clerkInstallation = await _host.GetAsync($"{InstallationSeries}/{PartySeries}", subject: TestUsers.ClerkSubject, cancellationToken: Ct);
            CommandReply clerkInstallationUpdate = await _host.PostAsync(InstallationUpdateRoute(PartySeries), new { prefix = "X-", padding = 6 }, "ns-sec-clerk-party", ifMatch: "\"1\"", subject: TestUsers.ClerkSubject, cancellationToken: Ct);
            // A company-wide assignment in any company covers the installation scope (D-70).
            CommandReply ownInstallation = await _host.GetAsync($"{InstallationSeries}/{PartySeries}", cancellationToken: Ct);
            CommandReply ownCompany = await _host.GetAsync($"{Series}/{IaSeries}", cancellationToken: Ct);

            Assert.All(new[] { otherRead, otherUpdate, otherList, otherCreate, clerkRead, clerkUpdate, clerkInstallation, clerkInstallationUpdate }, reply => Assert.Equal(403, reply.Status));
            Assert.Equal(200, ownInstallation.Status);
            Assert.Equal(200, ownCompany.Status);
            Assert.Equal("SE02-", await _host.ScalarAsync("SELECT prefix FROM kernel.number_series WHERE id = @id", Ct, ("id", otherSeries)));
            Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.number_series WHERE company_id = @company AND prefix = 'X-'", Ct, ("company", data.OtherCompany)));
        }
        finally
        {
            await _db.CleanupAsync($"DELETE FROM kernel.number_series WHERE id = '{otherSeries}'", CancellationToken.None);
        }
    }

    // ---- helpers -----------------------------------------------------------------------------------------------------

    private static string UpdateRoute(Guid id) => $"{Series}/{id}/update";

    private static string InstallationUpdateRoute(Guid id) => $"{InstallationSeries}/{id}/update";

    private static IEnumerable<string> Codes(CommandReply reply) => reply.Json!["errors"]!.AsArray().Select(error => error!["code"]!.GetValue<string>());

    private static void AssertInvalid(CommandReply reply, string code)
    {
        Assert.True(reply.Status == 400, reply.Body);
        Assert.Equal("application/problem+json", reply.MediaType);
        Assert.Null(reply.RuleId);
        Assert.Contains(code, Codes(reply));
    }

    /// <summary>A Stocked TRADE_GOODS item, a draft adjustment of ten units on 15 June 2026 and its POST, all as the clerk.</summary>
    private async Task<CommandReply> PostAdjustmentAsync(string key)
    {
        string number = $"NS-{key}-{Interlocked.Increment(ref _items)}".ToUpperInvariant();
        return await NumberSeriesTestData.PostAdjustmentAsync(_host, number, key, Ct);
    }
}

/// <summary>
/// The test data of the number series tests (milestone 2 step 6): a posting through the pipeline, the removal and restoration of
/// SE01's fixture INVENTORY_ADJUSTMENT series (so a CREATE has a type to create), a second fiscal year with its JOURNAL_ENTRY
/// series (FISCAL_YEAR.CREATE is built in another branch of the step), all through the cleanup seam (D-60).
/// PostgresFixture.TruncateAsync removes every other series and fiscal year of SE01.
/// </summary>
internal static class NumberSeriesTestData
{
    private const string June = "2026-06-15";

    private static string Audit
    {
        get
        {
            string system = WellKnownUsers.System.Value.ToString();
            return $"now(), '{system}', now(), '{system}'";
        }
    }

    /// <summary>SE01 without its fixture INVENTORY_ADJUSTMENT series, until <see cref="RestoreAsync"/>.</summary>
    public static Task RemoveInventoryAdjustmentSeriesAsync(PostgresFixture db, CancellationToken cancellationToken) =>
        db.CleanupAsync($"DELETE FROM kernel.number_series WHERE id = '{Milestone1NumberSeriesFixture.InventoryAdjustmentSeriesId}'", cancellationToken);

    /// <summary>The shared cleanup, then SE01's fixture INVENTORY_ADJUSTMENT series as seeded when a test removed it.</summary>
    public static async Task RestoreAsync(PostgresFixture db, CancellationToken cancellationToken)
    {
        await db.TruncateAsync(cancellationToken);
        await db.CleanupAsync(
            ContinuousSeriesSql(Milestone1NumberSeriesFixture.InventoryAdjustmentSeriesId, Milestone1OrganisationFixture.CompanyId, "INVENTORY_ADJUSTMENT", Milestone1NumberSeriesFixture.InventoryAdjustmentPrefix)
            + $" ON CONFLICT (id) DO NOTHING", cancellationToken);
    }

    /// <summary>An insert of a Continuous, non-gapless series of the company with padding 6 and next number 1.</summary>
    public static string ContinuousSeriesSql(Guid id, Guid companyId, string documentType, string prefix) =>
        $"""
        INSERT INTO kernel.number_series (id, company_id, document_type, scope, fiscal_year_id, prefix, prefix_template, padding, next_number, gapless, type_requires_gapless, created_at, created_by, updated_at, updated_by)
        VALUES ('{id}', '{companyId}', '{documentType}', 'Continuous', NULL, '{prefix}', NULL, {Milestone1NumberSeriesFixture.Padding}, 1, false, false, {Audit})
        """;

    /// <summary>A fiscal year of SE01 after the fixture's, with its JOURNAL_ENTRY series as FISCAL_YEAR.CREATE would copy it; returns the series id.</summary>
    public static async Task<Guid> AddJournalEntryYearAsync(PostgresFixture db, string code, CancellationToken cancellationToken)
    {
        Guid year = Guid.NewGuid();
        Guid series = Guid.NewGuid();
        Guid company = Milestone1OrganisationFixture.CompanyId;
        await db.CleanupAsync(
            $"""
            INSERT INTO kernel.fiscal_year (id, company_id, code, start_date, end_date, status, created_at, created_by, updated_at, updated_by)
            VALUES ('{year}', '{company}', '{code}', '{code}-01-01', '{code}-12-31', 'Open', {Audit});
            INSERT INTO kernel.number_series (id, company_id, document_type, scope, fiscal_year_id, prefix, prefix_template, padding, next_number, gapless, type_requires_gapless, created_at, created_by, updated_at, updated_by)
            VALUES ('{series}', '{company}', 'JOURNAL_ENTRY', 'PerFiscalYear', '{year}', 'JE{code}-', 'JE{"{fiscal_year}"}-', 6, 1, true, true, {Audit});
            """, cancellationToken);
        return series;
    }

    /// <summary>A Stocked TRADE_GOODS item, a draft adjustment of ten units on 15 June 2026 in SE01's warehouse, and its POST, all as the clerk.</summary>
    public static async Task<CommandReply> PostAdjustmentAsync(PipelineTestHost host, string itemNumber, string key, CancellationToken cancellationToken)
    {
        Guid draft = await DraftAdjustmentAsync(host, itemNumber, key, cancellationToken);
        return await PostDraftAsync(host, draft, key, cancellationToken);
    }

    public static async Task<Guid> DraftAdjustmentAsync(PipelineTestHost host, string itemNumber, string key, CancellationToken cancellationToken)
    {
        Guid company = Milestone1OrganisationFixture.CompanyId;
        Guid warehouse = Milestone1OrganisationFixture.WarehouseId;
        CommandReply item = await host.PostAsync("/v1/kernel/items", new { companyId = company, itemNumber, description = "Number series test item", itemType = "Stocked", baseUnit = "H87", lotTracking = "None", itemPostingGroup = "TRADE_GOODS", taxClass = "Standard", costingMethod = "MovingAverage" }, "ns-item-" + key, subject: TestUsers.ClerkSubject, cancellationToken: cancellationToken);
        Assert.True(item.Status == 200, item.Body);
        Guid itemId = item.Json!["id"]!.GetValue<Guid>();
        CommandReply draft = await host.PostAsync("/v1/kernel/inventory-adjustments", new { companyId = company, documentDate = June, reasonCode = "CountDifference", warehouseId = warehouse, postingDate = June, lines = new[] { new { lineNumber = 1, itemId, quantity = "10", warehouseId = warehouse, stockStatus = "Available", enteredUnitCost = "1.00" } } }, "ns-draft-" + key, subject: TestUsers.ClerkSubject, cancellationToken: cancellationToken);
        Assert.True(draft.Status == 200, draft.Body);
        return draft.Json!["id"]!.GetValue<Guid>();
    }

    public static Task<CommandReply> PostDraftAsync(PipelineTestHost host, Guid draft, string key, CancellationToken cancellationToken) =>
        host.PostAsync($"/v1/kernel/inventory-adjustments/{draft}/post", null, "ns-post-" + key, ifMatch: "\"1\"", subject: TestUsers.ClerkSubject, cancellationToken: cancellationToken);
}
