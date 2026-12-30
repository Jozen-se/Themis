using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Themis.Integration.Tests.MasterData;
using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.MasterData;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Documents;

namespace Themis.Integration.Tests.Hardening;

/// <summary>
/// The defects RT-01 to RT-07 of the retest of 2026-12-24, each as the request that showed it (retest fix release R1; D-77):
/// what the walk over every command in <see cref="CommandInputTests"/> cannot show, namely what stays stored, the malformed
/// texts, the numbers a series gives a second time, a setting cleared twice, and decimals beyond 28 digits. RT-05 is proven
/// in StockByWarehouseViewTests.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class RetestFixTests : IAsyncLifetime
{
    private const string June = "2026-06-15";
    private const string Adjustments = "/v1/kernel/inventory-adjustments";
    private const string Changes = "/v1/kernel/stock-status-changes";
    private const string Items = "/v1/kernel/items";
    private const string ZeroId = "00000000-0000-0000-0000-000000000000";
    private const string MaxLines = "document.max_lines";

    private static readonly Guid Company = LifecycleTestData.Se01;
    private static readonly Guid Warehouse = LifecycleTestData.DefaultWarehouse;

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;
    private LifecycleTestData _data = null!;

    public RetestFixTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _db.TruncateAsync(Ct);
        _host = await PipelineTestHost.StartAsync(_db);
        _data = new LifecycleTestData(_host, Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _db.TruncateAsync(CancellationToken.None);
        await _host.DisposeAsync();
    }

    // ---- RT-01: dates ------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("inventory-adjustments")]
    [InlineData("stock-status-changes")]
    [InlineData("manual-journals")]
    public async Task RT_01_R_API_05_D_77_an_UPDATE_without_a_document_date_or_with_an_empty_body_is_refused_and_the_draft_keeps_its_date_and_lines(string route)
    {
        (Guid item, _) = await _data.ItemAsync("RT01-UPD");
        object[] lines = route == "manual-journals"
            ? [new { lineNumber = 1, accountId = Themis.Kernel.Posting.Milestone1GeneralLedgerFixture.AdjustmentAccountId, amount = "1" }]
            : [new { lineNumber = 1, itemId = item, quantity = "1", stockStatus = "Available", toStockStatus = "Blocked" }];
        CommandReply draft = await _host.PostAsync($"/v1/kernel/{route}", new { companyId = Company, documentDate = June, description = "RT-01", warehouseId = Warehouse, lines }, "rt01-create", cancellationToken: Ct);
        Assert.True(draft.Status == 200, draft.Body);
        Guid id = draft.Json!["id"]!.GetValue<Guid>();

        CommandReply noDate = await _host.PostAsync($"/v1/kernel/{route}/{id}/update", new { description = "RT-01", warehouseId = Warehouse, lines }, "rt01-nodate", ifMatch: "\"1\"", cancellationToken: Ct);
        CommandReply empty = await _host.PostAsync($"/v1/kernel/{route}/{id}/update", "{}", "rt01-empty", ifMatch: "\"1\"", cancellationToken: Ct);

        Assert.All([noDate, empty], reply => Assert.Equal(400, reply.Status));
        Assert.All([noDate, empty], reply => Assert.Contains("document_date_required", reply.Json!["errors"]!.AsArray().Select(error => error!["code"]!.GetValue<string>())));
        Assert.Equal("2026-06-15 v1 Open", await _host.ScalarAsync("SELECT d.document_date::text || ' v' || d.version || ' ' || (SELECT string_agg(line_status, ',') FROM kernel.document_line WHERE document_id = d.id) FROM kernel.document d WHERE id = @id", Ct, ("id", id)));
    }

    [Fact]
    public async Task RT_01_R_LED_01_D_77_the_database_refuses_an_infinite_date_on_a_document_an_inventory_entry_and_a_journal_entry()
    {
        (Guid item, _) = await _data.ItemAsync("RT01-DB");
        await _data.StockAsync(item, Warehouse, "rt01-db");

        foreach ((string table, string column, string constraint) in new[]
        {
            ("document", "document_date", "ck_document_dates_finite"), ("document", "posting_date", "ck_document_dates_finite"), ("document", "reversal_posting_date", "ck_document_dates_finite"),
            ("inventory_entry", "document_date", "ck_inventory_entry_dates_finite"), ("inventory_entry", "posting_date", "ck_inventory_entry_dates_finite"),
            ("journal_entry", "document_date", "ck_journal_entry_dates_finite"), ("journal_entry", "posting_date", "ck_journal_entry_dates_finite"),
        })
        {
            foreach (string infinity in new[] { "infinity", "-infinity" })
            {
                // A copy of a stored row with another id, which only the date makes invalid; the checks run before the unique indexes and the triggers at commit.
                PostgresException refused = await Assert.ThrowsAsync<PostgresException>(() => _db.ExecuteAsMigratorAsync(
                    $"INSERT INTO kernel.{table} SELECT (jsonb_populate_record(t, jsonb_build_object('id', gen_random_uuid(), '{column}', '{infinity}'))).* FROM kernel.{table} t LIMIT 1", Ct));
                Assert.Equal((PostgresErrorCodes.CheckViolation, constraint), (refused.SqlState, refused.ConstraintName));
            }
        }
    }

    [Theory]
    [InlineData("9999-01-01", 12, "startDate")]
    [InlineData("2999-07-01", 12, "endDate")]
    public async Task RT_02_R_API_05_D_77_a_first_fiscal_year_that_starts_or_ends_after_2999_is_400_date_out_of_range_and_not_a_500(string startDate, int months, string field)
    {
        Guid company = await AccountTestData.CreateCompanyAsync(_host, "SE02", "556000-0002", Kernel.Organisation.Milestone1OrganisationFixture.ChartOfAccountsId, Ct);

        CommandReply reply = await _host.PostAsync(FiscalYearTestData.Years, new { companyId = company, code = "LAST", startDate, months, journalEntryPrefixTemplate = "JE{fiscal_year}-", journalEntryPadding = 6 }, "rt02-year", cancellationToken: Ct);

        Assert.Equal((400, "date_out_of_range", field), (reply.Status, reply.Code, reply.Json!["errors"]![0]!["details"]!["field"]!.GetValue<string>()));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.fiscal_year WHERE company_id = @company", Ct, ("company", company)));
    }

    // ---- RT-02: malformed input --------------------------------------------------------------------------------------

    [Theory]
    [InlineData("a null line of an adjustment", Adjustments, """{"companyId":"COMPANY","documentDate":"2026-06-15","warehouseId":"WAREHOUSE","lines":[null]}""")]
    [InlineData("a null line of a status change", Changes, """{"companyId":"COMPANY","documentDate":"2026-06-15","warehouseId":"WAREHOUSE","lines":[null]}""")]
    [InlineData("a null line of a journal", "/v1/kernel/manual-journals", """{"companyId":"COMPANY","documentDate":"2026-06-15","description":"x","lines":[null]}""")]
    [InlineData("NUL in a name", "/v1/kernel/item-posting-groups", """{"code":"RT02","name":"a\u0000b"}""")]
    [InlineData("NUL in a code", "/v1/kernel/item-posting-groups", """{"code":"RT\u00002","name":"ab"}""")]
    [InlineData("NUL in a reference", Adjustments, """{"companyId":"COMPANY","documentDate":"2026-06-15","warehouseId":"WAREHOUSE","externalReference":"ref\u0000x","lines":[]}""")]
    [InlineData("NUL in a heat number", "/v1/kernel/lots", """{"itemId":"COMPANY","lotNumber":"L1","heatNumber":"H\u00001"}""")]
    [InlineData("NUL in a supplier lot number", "/v1/kernel/lots", """{"itemId":"COMPANY","lotNumber":"L1","supplierLotNumber":"S\u00001"}""")]
    [InlineData("NUL in a lot's updated heat number", "/v1/kernel/lots/COMPANY/update", """{"heatNumber":"H\u00001"}""")]
    [InlineData("NUL in the reason of a lot's block", "/v1/kernel/lots/COMPANY/block", """{"reason":"R\u0000"}""")]
    [InlineData("NUL in the reason of a lot's release", "/v1/kernel/lots/COMPANY/release", """{"reason":"R\u0000"}""")]
    [InlineData("a lone surrogate in a value", "/v1/kernel/item-posting-groups", """{"code":"RT02","name":"a\uD800b"}""")]
    [InlineData("a lone surrogate in an unknown member's value", "/v1/kernel/item-posting-groups", """{"code":"RT02","name":"ab","note":"\uD800"}""")]
    [InlineData("a lone surrogate in a member name", "/v1/kernel/item-posting-groups", """{"code":"RT02","name":"ab","\uD800":"x"}""")]
    [InlineData("a member given twice", "/v1/kernel/warehouses/WAREHOUSE/update", """{"name":"a","name":"b","isDefault":true}""")]
    [InlineData("a member given twice in another letter case", "/v1/kernel/warehouses/WAREHOUSE/update", """{"name":"a","Name":"b","isDefault":true}""")]
    [InlineData("a member of a line given twice", Adjustments, """{"companyId":"COMPANY","documentDate":"2026-06-15","lines":[{"lineNumber":1,"lineNumber":2}]}""")]
    public async Task RT_02_R_API_03_D_77_malformed_input_is_400_request_body_invalid_and_never_500(string what, string route, string body)
    {
        CommandReply reply = await _host.PostAsync(Fill(route), Fill(body), "rt02-body", ifMatch: "\"1\"", cancellationToken: Ct);

        Assert.True((reply.Status, reply.Code, reply.RuleId) == (400, "request_body_invalid", null), $"{what}: {reply.Status} {reply.Body}");
        Assert.Equal(0L, await _host.CountAsync("kernel.idempotency_record", Ct));

        static string Fill(string text) => text.Replace("COMPANY", Company.ToString(), StringComparison.Ordinal).Replace("WAREHOUSE", Warehouse.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RT_02_R_API_03_D_77_a_NUL_in_the_query_string_of_a_read_is_400_request_invalid()
    {
        // In the path the web server refuses it before the application.
        CommandReply query = await _host.GetAsync($"/v1/kernel/settings/{MaxLines}?companyId=%00", cancellationToken: Ct);

        Assert.Equal((400, "request_invalid"), (query.Status, query.Code));
    }

    [Fact]
    public async Task RT_02_R_API_03_D_77_every_enum_member_of_every_query_takes_exactly_one_defined_name_and_any_other_text_is_400_request_invalid()
    {
        (Type Query, string Member, string Url)[] members =
        [
            (typeof(ListLots), nameof(ListLots.Status), $"{LotRoutes.Lots}?itemId={Guid.NewGuid()}&status="),
            (typeof(ListParties), nameof(ListParties.Status), $"{PartyRoutes.Parties}?status="),
            (typeof(ListParties), nameof(ListParties.PartyType), $"{PartyRoutes.Parties}?partyType="),
            (typeof(ListExchangeRates), nameof(ListExchangeRates.RateType), $"{ExchangeRateRoutes.All}?rateType="),
        ];
        // The list is held to the query types, so a new query with an enum member fails here until it is added.
        IEnumerable<(Type, string)> found = typeof(ListLots).Assembly.GetTypes()
            .Where(type => type.GetInterfaces().Any(face => face.IsGenericType && face.GetGenericTypeDefinition() == typeof(IQuery<>)))
            .SelectMany(type => type.GetProperties().Where(member => (Nullable.GetUnderlyingType(member.PropertyType) ?? member.PropertyType).IsEnum).Select(member => (type, member.Name)));
        Assert.Equal(found.OrderBy(entry => entry.ToString(), StringComparer.Ordinal), members.Select(entry => (entry.Query, entry.Member)).OrderBy(entry => entry.ToString(), StringComparer.Ordinal));

        List<string> problems = [];
        foreach ((Type query, string member, string url) in members)
        {
            Type type = Nullable.GetUnderlyingType(query.GetProperty(member)!.PropertyType)!;
            foreach (string text in CommandInputTests.TextsThatAreNoName(type))
            {
                CommandReply refused = await _host.GetAsync(url + Uri.EscapeDataString(text), cancellationToken: Ct);
                if ((refused.Status, refused.Code) != (400, "request_invalid"))
                {
                    problems.Add($"{url}{text}: {refused.Status} {refused.Code}");
                }
                else if (CommandInputTests.NamesFieldAndValues(refused, System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(member), type) is { } problem)
                {
                    problems.Add($"{url}{text}: {problem}");
                }
            }

            CommandReply taken = await _host.GetAsync(url + Enum.GetNames(type)[0], cancellationToken: Ct);
            // The item of the lot list does not exist: 404, after the name was read.
            if (taken.Status is not (200 or 404))
            {
                problems.Add($"{url}{Enum.GetNames(type)[0]}: {taken.Status}");
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public async Task RT_02_D_47_D_77_the_all_zero_company_id_on_every_read_under_a_company_is_404_as_an_unknown_id()
    {
        string[] routes = [.. _host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains("GET") == true)
            .Select(endpoint => endpoint.RoutePattern.RawText!)
            .Where(route => route.StartsWith("/v1/kernel/companies/", StringComparison.Ordinal))];
        // Twelve on the audited main; the manual journal read and the company itself came with or stood beside them.
        Assert.True(routes.Length >= 12, $"Only {routes.Length} reads under a company found.");

        List<string> problems = [];
        foreach (string route in routes)
        {
            // The company's own read names it {id}.
            string path = (route.Contains("{companyId}", StringComparison.Ordinal) ? route : route.Replace("{id}", ZeroId, StringComparison.Ordinal))
                .Replace("{companyId}", ZeroId, StringComparison.Ordinal).Replace("{id}", Guid.NewGuid().ToString(), StringComparison.Ordinal).Replace("{itemNumber}", "X", StringComparison.Ordinal);
            CommandReply reply = await _host.GetAsync(path + (route.EndsWith("/validation", StringComparison.Ordinal) ? "?from=2026-01-01&to=2026-12-31" : string.Empty), cancellationToken: Ct);
            // The warehouse's read finds its scope through the warehouse, so an unknown company answers warehouse_not_found there.
            if (reply.Status != 404 || reply.Code is not ("company_not_found" or "warehouse_not_found"))
            {
                problems.Add($"{route}: {reply.Status} {reply.Code}");
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    // ---- RT-03: a number given twice ---------------------------------------------------------------------------------

    [Fact]
    public async Task RT_03_R_DOC_01_RR_45_D_77_a_document_number_that_a_changed_series_gives_again_is_422_number_already_issued_and_the_counter_stays()
    {
        Guid series = Milestone1NumberSeriesFixture.InventoryAdjustmentSeriesId;
        (Guid item, _) = await _data.ItemAsync("RT03-DOC");
        await ReformatAsync(series, 1, "IA-1");
        CommandReply first = await _data.PostAsync(await _data.DraftAsync(item, Warehouse, "rt03-first"), "rt03-first-post");
        Assert.Equal("IA-11", first.Json!["documentNumber"]!.GetValue<string>());
        await ReformatAsync(series, 2, "IA-");
        // In place of nine postings: the counter reaches 11, whose number under the new prefix is IA-11 again.
        await _db.ExecuteAsMigratorAsync($"UPDATE kernel.number_series SET next_number = 11 WHERE id = '{series}'", Ct);
        Guid draft = await _data.DraftAsync(item, Warehouse, "rt03-second");

        CommandReply second = await _data.PostAsync(draft, "rt03-second-post");
        CommandReply again = await _data.PostAsync(draft, "rt03-second-post-again");

        Assert.All([second, again], reply => AssertAlreadyIssued(reply));
        Assert.Equal(11L, await _host.ScalarAsync("SELECT next_number FROM kernel.number_series WHERE id = @id", Ct, ("id", series)));
        Assert.Equal("Draft v1", await _host.ScalarAsync("SELECT status || ' v' || version FROM kernel.document WHERE id = @id", Ct, ("id", draft)));
        // The way out the message names: another format, and the same draft posts.
        await ReformatAsync(series, 3, "IB-");
        Assert.Equal(200, (await _data.PostAsync(draft, "rt03-after")).Status);
    }

    [Fact]
    public async Task RT_03_R_DOC_01_R_DOC_07_RR_45_D_77_a_journal_entry_number_given_again_is_422_number_already_issued_and_POST_and_REVERSE_write_nothing()
    {
        Guid series = Milestone1NumberSeriesFixture.JournalEntrySeriesId;
        (Guid item, _) = await _data.ItemAsync("RT03-JE");
        Guid posted = await _data.DraftAsync(item, Warehouse, "rt03-je-first");
        Assert.Equal(200, (await _data.PostAsync(posted, "rt03-je-first-post")).Status);
        Guid draft = await _data.DraftAsync(item, Warehouse, "rt03-je-second");
        await _db.ExecuteAsMigratorAsync($"UPDATE kernel.number_series SET next_number = 1 WHERE id = '{series}'", Ct);
        string before = await LedgerAsync();

        CommandReply post = await _data.PostAsync(draft, "rt03-je-second-post");
        CommandReply reverse = await _host.PostAsync($"{Adjustments}/{posted}/reverse", new { postingDate = June, reason = "RT-03" }, "rt03-je-reverse", ifMatch: "\"2\"", cancellationToken: Ct);

        Assert.All([post, reverse], reply => AssertAlreadyIssued(reply));
        Assert.Equal(before, await LedgerAsync());
        Assert.Equal(1L, await _host.ScalarAsync("SELECT next_number FROM kernel.number_series WHERE id = @id", Ct, ("id", series)));
    }

    [Fact]
    public async Task RT_03_R_DOC_01_RR_45_D_64_D_77_a_party_number_given_again_is_422_number_already_issued_and_the_counter_stays()
    {
        CommandReply first = await _host.PostAsync(PartyBodies.Parties, PartyBodies.Create(TestPersonalData.Name("Retest Party A")), "rt03-party-a", cancellationToken: Ct);
        Assert.True(first.Status == 200, first.Body);
        await _db.ExecuteAsMigratorAsync("UPDATE kernel.number_series SET next_number = next_number - 1 WHERE company_id IS NULL AND document_type = 'PARTY'", Ct);
        object? counter = await _host.ScalarAsync("SELECT next_number FROM kernel.number_series WHERE company_id IS NULL AND document_type = 'PARTY'", Ct);

        CommandReply second = await _host.PostAsync(PartyBodies.Parties, PartyBodies.Create(TestPersonalData.Name("Retest Party B")), "rt03-party-b", cancellationToken: Ct);

        AssertAlreadyIssued(second);
        Assert.Equal(counter, await _host.ScalarAsync("SELECT next_number FROM kernel.number_series WHERE company_id IS NULL AND document_type = 'PARTY'", Ct));
    }

    // ---- RT-04: a setting cleared twice ------------------------------------------------------------------------------

    [Fact]
    public async Task RT_04_D_63_D_77_SETTING_CLEAR_of_a_slot_already_cleared_is_400_setting_value_absent_and_writes_nothing()
    {
        CommandReply set = await _host.PostAsync("/v1/kernel/settings/set", new { key = MaxLines, level = "Company", companyId = Company, value = "50" }, "rt04-set", ifMatch: "\"0\"", cancellationToken: Ct);
        CommandReply clear = await _host.PostAsync("/v1/kernel/settings/clear", new { key = MaxLines, level = "Company", companyId = Company }, "rt04-clear", ifMatch: set.ETag, cancellationToken: Ct);
        Assert.True(clear.Status == 200, clear.Body);
        string before = await SettingRowsAsync();

        CommandReply again = await _host.PostAsync("/v1/kernel/settings/clear", new { key = MaxLines, level = "Company", companyId = Company }, "rt04-again", ifMatch: clear.ETag, cancellationToken: Ct);

        Assert.Equal((400, "setting_value_absent", null), (again.Status, again.Code, again.RuleId));
        Assert.Equal(before, await SettingRowsAsync());
        // The slot still takes a value at its version.
        CommandReply reset = await _host.PostAsync("/v1/kernel/settings/set", new { key = MaxLines, level = "Company", companyId = Company, value = "60" }, "rt04-reset", ifMatch: clear.ETag, cancellationToken: Ct);
        Assert.True(reset.Status == 200, reset.Body);

        async Task<string> SettingRowsAsync() => (string)(await _host.ScalarAsync("SELECT (SELECT count(*) FROM kernel.setting_value) || ' ' || (SELECT count(*) FROM kernel.audit_event) || ' ' || (SELECT count(*) FROM kernel.outbox_event)", Ct))!;
    }

    // ---- RT-06: silent defaults --------------------------------------------------------------------------------------

    [Fact]
    public async Task RT_06_R_API_05_D_77_a_WAREHOUSE_UPDATE_without_isDefault_is_refused_and_the_site_keeps_its_default_warehouse()
    {
        CommandReply reply = await _host.PostAsync(OrganisationBodies.WarehouseUpdate(Warehouse), new { name = "Renamed" }, "rt06-default", ifMatch: "\"1\"", cancellationToken: Ct);

        Assert.Equal((400, "is_default_required"), (reply.Status, reply.Code));
        Assert.Equal("true v1", await _host.ScalarAsync("SELECT is_default::text || ' v' || version FROM kernel.warehouse WHERE id = @id", Ct, ("id", Warehouse)));
    }

    // ---- RT-07: decimals ---------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("quantity", "\"1.00000000000000000000000000001\"")]
    [InlineData("enteredUnitCost", "\"2.00000000000000000000000000001\"")]
    [InlineData("quantity", "1.00000000000000000000000000001")]
    [InlineData("quantity", "\"1e1\"")]
    [InlineData("quantity", "1e1")]
    [InlineData("quantity", "1E+1")]
    [InlineData("quantity", "0.10e2")]
    public async Task RT_07_D_37_R_MON_01_D_77_a_decimal_with_more_than_28_significant_digits_or_an_exponent_is_400_and_never_rounded(string member, string value)
    {
        (Guid item, _) = await _data.ItemAsync("RT07");
        JsonObject line = new() { ["lineNumber"] = 1, ["itemId"] = item.ToString(), ["quantity"] = "1", ["stockStatus"] = "Available", ["enteredUnitCost"] = "1" };
        line.Remove(member);
        string body = $$"""{"companyId":"{{Company}}","documentDate":"{{June}}","warehouseId":"{{Warehouse}}","lines":[{{line.ToJsonString()[..^1]}},"{{member}}":{{value}}}]}""";

        CommandReply reply = await _host.PostAsync(Adjustments, body, "rt07", cancellationToken: Ct);

        Assert.True((reply.Status, reply.Code) == (400, "request_body_invalid"), reply.Body);
        Assert.Equal(0L, await _host.CountAsync("kernel.document", Ct));
    }

    // ---- helpers -----------------------------------------------------------------------------------------------------

    private static void AssertAlreadyIssued(CommandReply reply)
    {
        Assert.True((reply.Status, reply.RuleId, reply.Code) == (422, "R-DOC-01", "number_already_issued"), $"{reply.Status} {reply.Body}");
        Assert.Contains("Change the prefix or the padding", reply.Json!["detail"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    private async Task ReformatAsync(Guid series, long version, string prefix)
    {
        CommandReply reply = await _host.PostAsync($"/v1/kernel/number-series/{series}/update", new { prefix, padding = 0 }, $"rt03-format-{version}", ifMatch: string.Create(CultureInfo.InvariantCulture, $"\"{version}\""), cancellationToken: Ct);
        Assert.True(reply.Status == 200, reply.Body);
    }

    private async Task<string> LedgerAsync() =>
        (string)(await _host.ScalarAsync("SELECT (SELECT count(*) FROM kernel.inventory_entry) || ' ' || (SELECT count(*) FROM kernel.journal_entry) || ' ' || (SELECT string_agg(id::text || status || version, ',' ORDER BY id) FROM kernel.document)", Ct))!;
}
