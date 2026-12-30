using Npgsql;
using Themis.Integration.Tests.Pipeline;

namespace Themis.Integration.Tests.MasterData;

/// <summary>
/// EXCHANGE_RATE.CREATE, UPDATE and the reads end to end (milestone 3 step 2, P32-1, P32-3, D-86): one rate per pair, date and type
/// (R-MD-05, 422 also under a race, RR-45), exact and above zero (R-MON-01), its key fixed from creation, UPDATE with before and after
/// in the audit event (R-AUD-01), and the list in pages.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class ExchangeRateCommandTests : IAsyncLifetime
{
    private const string Rates = "/v1/kernel/exchange-rates";

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;

    public ExchangeRateCommandTests(PostgresFixture db)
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
        _host.ItemCreateSeam.AfterDuplicateCheck = null;
        await _db.TruncateAsync(CancellationToken.None);
        await _host.DisposeAsync();
    }

    private Task<CommandReply> CreateAsync(string key, string date = "2026-06-15", string rate = "11.25", string type = "Daily", string from = "EUR", string to = "SEK", string? source = null) =>
        _host.PostAsync(Rates, new { fromCurrency = from, toCurrency = to, rateDate = date, rate, rateType = type, source }, key, cancellationToken: Ct);

    private async Task<Guid> CreatedAsync(string key, string date = "2026-06-15", string rate = "11.25", string type = "Daily", string from = "EUR", string to = "SEK", string? source = null)
    {
        CommandReply reply = await CreateAsync(key, date, rate, type, from, to, source);
        Assert.True(reply.Status == 200, reply.Body);
        return reply.Json!["id"]!.GetValue<Guid>();
    }

    private static string[] Codes(CommandReply reply) => [.. reply.Json!["errors"]!.AsArray().Select(error => error!["code"]!.GetValue<string>())];

    [Fact]
    public async Task P32_1_P32_3_R_MON_01_R_AUD_01_CREATE_stores_the_rate_exactly_and_returns_it_as_a_string_with_one_audit_and_one_outbox_event()
    {
        CommandReply created = await CreateAsync("er-create", rate: "11.2345678901", source: "  Central bank  ");

        Assert.True(created.Status == 200, created.Body);
        Guid id = created.Json!["id"]!.GetValue<Guid>();
        Assert.Equal("\"1\"", created.ETag);
        Assert.Contains("\"rate\":\"11.2345678901\"", created.Body, StringComparison.Ordinal);
        Assert.Equal("Central bank", created.Json["source"]!.GetValue<string>());
        CommandReply byId = await _host.GetAsync($"{Rates}/{id}", cancellationToken: Ct);
        CommandReply missing = await _host.GetAsync($"{Rates}/{Guid.NewGuid()}", cancellationToken: Ct);
        Assert.Equal((200, created.Body), (byId.Status, byId.Body));
        Assert.Equal((404, "exchange_rate_not_found"), (missing.Status, missing.Code));
        Assert.Equal("EUR|SEK|2026-06-15|11.2345678901|Daily|Central bank", await _host.ScalarAsync("SELECT concat_ws('|', from_currency, to_currency, rate_date, rate, rate_type, source) FROM kernel.exchange_rate", Ct));
        Assert.Equal("EUR|SEK|2026-06-15|11.2345678901|Daily|Central bank|1", await _host.ScalarAsync(
            "SELECT concat_ws('|', changes->'fromCurrency'->>'after', changes->'toCurrency'->>'after', changes->'rateDate'->>'after', changes->'rate'->>'after', changes->'rateType'->>'after', changes->'source'->>'after', changes->'version'->>'after') FROM kernel.audit_event WHERE command_name = 'EXCHANGE_RATE.CREATE' AND entity_type = 'ExchangeRate' AND entity_id = @id", Ct, ("id", id)));
        Assert.Equal("EXCHANGE_RATE|11.2345678901|true", await _host.ScalarAsync(
            "SELECT concat_ws('|', aggregate_type, payload->>'rate', (company_id IS NULL)::text) FROM kernel.outbox_event WHERE event_type = 'EXCHANGE_RATE_CREATED' AND aggregate_id = @id", Ct, ("id", id)));
        Assert.Equal(1L, await _host.CountAsync("kernel.outbox_event", Ct));
    }

    [Theory]
    [InlineData("0", "rate_not_positive")]
    [InlineData("-1", "rate_not_positive")]
    [InlineData("10000000000", "value_out_of_range")]
    [InlineData("0.00000000001", "value_out_of_range")]
    [InlineData("1.00000000005", "value_out_of_range")]
    public async Task P32_1_R_MON_01_a_rate_that_is_not_above_zero_or_does_not_fit_is_400_on_CREATE_and_UPDATE_and_never_rounded(string rate, string code)
    {
        Guid id = await CreatedAsync("er-shape");

        CommandReply create = await CreateAsync("er-shape-create", "2026-06-16", rate);
        CommandReply update = await _host.PostAsync($"{Rates}/{id}/update", new { rate }, "er-shape-update", ifMatch: "\"1\"", cancellationToken: Ct);

        Assert.All([create, update], reply =>
        {
            Assert.Equal((400, code), (reply.Status, reply.Code));
            Assert.Equal("rate", reply.Json!["errors"]![0]!["details"]!["field"]!.GetValue<string>());
        });
        Assert.Equal("11.2500000000|1", await _host.ScalarAsync("SELECT string_agg(concat_ws('|', rate, version), ',') FROM kernel.exchange_rate", Ct));
    }

    [Fact]
    public async Task P32_3_equal_currencies_unknown_currencies_and_a_source_over_100_characters_are_400()
    {
        CommandReply equal = await CreateAsync("er-equal", from: "SEK", to: "SEK");
        CommandReply fromUnknown = await CreateAsync("er-from", from: "XXA");
        CommandReply toUnknown = await CreateAsync("er-to", to: "XXA");
        CommandReply source = await CreateAsync("er-source", source: new string('S', 101));
        CommandReply edge = await CreateAsync("er-source-edge", source: new string('S', 100));

        Assert.Equal((400, "currencies_equal"), (equal.Status, equal.Code));
        Assert.Equal((400, "from_currency_unknown"), (fromUnknown.Status, fromUnknown.Code));
        Assert.Equal((400, "to_currency_unknown"), (toUnknown.Status, toUnknown.Code));
        Assert.Equal((400, "source_too_long"), (source.Status, source.Code));
        Assert.True(edge.Status == 200, edge.Body);
        Assert.Equal(1L, await _host.CountAsync("kernel.exchange_rate", Ct));
    }

    [Fact]
    public async Task R_MD_05_RR_45_P32_3_the_pair_date_and_type_are_unique_also_for_the_loser_of_a_race_and_each_of_them_makes_another_rate()
    {
        await CreatedAsync("er-dup-1");
        CommandReply duplicate = await CreateAsync("er-dup-2", rate: "12");
        Assert.Equal((422, "R-MD-05", "exchange_rate_duplicate"), (duplicate.Status, duplicate.RuleId, duplicate.Code));

        // Another type, another date (here in the future, D-86) and the pair the other way round are other rates.
        await CreatedAsync("er-other-type", type: "Manual");
        await CreatedAsync("er-other-date", "2999-12-31");
        await CreatedAsync("er-other-pair", rate: "0.0888888889", from: "SEK", to: "EUR");

        TaskCompletionSource paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int holds = 0;
        _host.ItemCreateSeam.AfterDuplicateCheck = async (value, cancellationToken) =>
        {
            if (value.Value == "EUR-SEK" && Interlocked.Exchange(ref holds, 1) == 0)
            {
                paused.TrySetResult();
                await release.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            }
        };

        Task<CommandReply> loser = CreateAsync("er-race-loser", "2026-07-01", "10");
        await paused.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        CommandReply winner = await CreateAsync("er-race-winner", "2026-07-01", "11");
        release.SetResult();
        CommandReply lost = await loser;

        Assert.True(winner.Status == 200, winner.Body);
        Assert.Equal((422, "R-MD-05", "exchange_rate_duplicate"), (lost.Status, lost.RuleId, lost.Code));
        Assert.Contains(_host.Logs.Lines, line => line.Message.Contains("ux_exchange_rate_pair_date_type", StringComparison.Ordinal) && line.Message.Contains("23505", StringComparison.Ordinal));
        Assert.Equal("11.0000000000", await _host.ScalarAsync("SELECT string_agg(rate::text, ',') FROM kernel.exchange_rate WHERE rate_date = '2026-07-01'", Ct));
    }

    [Fact]
    public async Task P32_3_R_API_02_R_AUD_01_UPDATE_changes_rate_and_source_on_the_current_version_and_refuses_the_pair_the_date_and_the_type()
    {
        Guid id = await CreatedAsync("er-update-create", source: "Bank");
        string path = $"{Rates}/{id}/update";

        CommandReply key = await _host.PostAsync(path, new { rate = "12", fromCurrency = "EUR", toCurrency = "SEK", rateDate = "2026-06-15", rateType = "Daily" }, "er-update-key", ifMatch: "\"1\"", cancellationToken: Ct);
        CommandReply noVersion = await _host.PostAsync(path, new { rate = "12" }, "er-update-none", cancellationToken: Ct);
        // The source is left out, so it is cleared.
        CommandReply changed = await _host.PostAsync(path, new { rate = "12.5" }, "er-update", ifMatch: "\"1\"", cancellationToken: Ct);
        CommandReply stale = await _host.PostAsync(path, new { rate = "13" }, "er-update-stale", ifMatch: "\"1\"", cancellationToken: Ct);
        CommandReply unknown = await _host.PostAsync($"{Rates}/{Guid.NewGuid()}/update", new { rate = "13" }, "er-update-unknown", ifMatch: "\"1\"", cancellationToken: Ct);

        Assert.Equal(400, key.Status);
        Assert.Equal(Enumerable.Repeat("exchange_rate_key_fixed", 4), Codes(key));
        Assert.Equal(["fromCurrency", "toCurrency", "rateDate", "rateType"], key.Json!["errors"]!.AsArray().Select(error => error!["details"]!["field"]!.GetValue<string>()));
        Assert.Equal(428, noVersion.Status);
        Assert.True(changed.Status == 200, changed.Body);
        Assert.Equal("\"2\"", changed.ETag);
        Assert.Equal((412, "version_stale"), (stale.Status, stale.Code));
        Assert.Equal((404, "exchange_rate_not_found"), (unknown.Status, unknown.Code));
        Assert.Equal("""{"rate": {"after": "12.5", "before": "11.25"}, "source": {"after": null, "before": "Bank"}, "version": {"after": "2", "before": "1"}}""",
            await _host.ScalarAsync("SELECT changes::text FROM kernel.audit_event WHERE command_name = 'EXCHANGE_RATE.UPDATE'", Ct));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE event_type = 'EXCHANGE_RATE_UPDATED' AND company_id IS NULL", Ct));
    }

    [Fact]
    public async Task P32_3_the_list_is_paged_in_order_of_entry_and_narrowed_by_pair_type_and_an_inclusive_date_range()
    {
        List<Guid> daily = [];
        foreach (int day in new[] { 5, 3, 4, 1, 2 })
        {
            daily.Add(await CreatedAsync($"er-list-{day}", $"2026-06-0{day}"));
        }

        Guid manual = await CreatedAsync("er-list-manual", "2026-06-03", type: "Manual");
        Guid inverse = await CreatedAsync("er-list-inverse", "2026-06-03", "0.09", from: "SEK", to: "EUR");

        CommandReply first = await _host.GetAsync($"{Rates}?limit=3", cancellationToken: Ct);
        CommandReply second = await _host.GetAsync($"{Rates}?limit=3&after={first.Json!["next"]!.GetValue<Guid>()}", cancellationToken: Ct);
        CommandReply third = await _host.GetAsync($"{Rates}?limit=3&after={second.Json!["next"]!.GetValue<Guid>()}", cancellationToken: Ct);
        Guid[] all = [.. daily, manual, inverse];
        Assert.Equal(all, new[] { first, second, third }.SelectMany(Ids));
        Assert.Equal(3, Ids(first).Length);
        Assert.Null(third.Json!["next"]);

        async Task<Guid[]> FilteredAsync(string filter) => Ids(await _host.GetAsync($"{Rates}?{filter}", cancellationToken: Ct));
        Assert.Equal([inverse], await FilteredAsync("fromCurrency=SEK"));
        Assert.Equal([inverse], await FilteredAsync("toCurrency=EUR"));
        Assert.Equal([manual], await FilteredAsync("rateType=Manual"));
        Assert.Equal([daily[1], daily[2], daily[4]], await FilteredAsync("fromCurrency=EUR&rateType=Daily&dateFrom=2026-06-02&dateTo=2026-06-04"));
        Assert.Equal(all, await FilteredAsync("limit=200"));

        foreach (int limit in new[] { 0, 201 })
        {
            CommandReply refused = await _host.GetAsync($"{Rates}?limit={limit}", cancellationToken: Ct);
            Assert.Equal((400, "limit_out_of_range"), (refused.Status, refused.Code));
        }

        static Guid[] Ids(CommandReply reply) => [.. reply.Json!["items"]!.AsArray().Select(item => item!["id"]!.GetValue<Guid>())];
    }

    [Fact]
    public async Task R_SEC_01_P32_7_a_user_without_the_permissions_is_refused_and_nothing_is_stored()
    {
        CommandReply create = await _host.PostAsync(Rates, new { fromCurrency = "EUR", toCurrency = "SEK", rateDate = "2026-06-15", rate = "11", rateType = "Daily" }, "er-denied", subject: TestUsers.ClerkSubject, cancellationToken: Ct);
        CommandReply read = await _host.GetAsync(Rates, subject: TestUsers.ClerkSubject, cancellationToken: Ct);

        Assert.All([create, read], reply => Assert.Equal((403, "R-SEC-01"), (reply.Status, reply.RuleId)));
        Assert.Equal(0L, await _host.CountAsync("kernel.exchange_rate", Ct));
    }

    [Theory]
    [InlineData("rate = 0", "23514", "ck_exchange_rate_rate_positive")]
    [InlineData("rate = 'NaN'", "23514", "ck_exchange_rate_rate_positive")]
    [InlineData("rate_date = 'infinity'", "23514", "ck_exchange_rate_rate_date_finite")]
    [InlineData("rate_type = 'Weekly'", "23514", "ck_exchange_rate_rate_type")]
    [InlineData("to_currency = 'EUR'", "23514", "ck_exchange_rate_currencies_differ")]
    [InlineData("from_currency = 'XXA'", "23503", "fk_exchange_rate_from_currency")]
    [InlineData("to_currency = 'XXA'", "23503", "fk_exchange_rate_to_currency")]
    public async Task P32_6_the_table_refuses_what_the_commands_refuse(string change, string state, string constraint)
    {
        await CreatedAsync("er-table");

        PostgresException error = await Assert.ThrowsAsync<PostgresException>(() => _db.ExecuteAsMigratorAsync($"UPDATE kernel.exchange_rate SET {change}", Ct));

        Assert.Equal((state, constraint), (error.SqlState, error.ConstraintName));
    }
}
