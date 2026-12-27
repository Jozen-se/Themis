using System.Globalization;
using Npgsql;
using Themis.Integration.Tests.Invariants;
using Themis.Integration.Tests.Pipeline;

namespace Themis.Integration.Tests.Posting;

/// <summary>
/// Costing through the commands with amounts worked out by hand (retest fix release R2, D-77): the company's rounding mode on what comes in
/// and on what goes out, a currency without decimals, the average on an exact half of its tenth decimal (RT-08; R-MON-02, RR-74, R-INV-05), one
/// item in two companies (RT-10), an item in kilograms (RT-11) and the last entry the cache rows name (RT-13). The companies are those of the
/// random runs (<see cref="PropertyCompany"/>), in a database of this class alone.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class CostRoundingTests : IClassFixture<CostRoundingTests.CompaniesDatabase>, IAsyncLifetime
{
    private const string Adjustments = "/v1/kernel/inventory-adjustments";
    private const string StatusChanges = "/v1/kernel/stock-status-changes";
    private const int HalfEven = 0;
    private const int WithoutDecimals = 1;
    private const int HalfAway = 2;

    private readonly PostgresFixture _server;
    private readonly CompaniesDatabase _companies;
    private PipelineTestHost _host = null!;

    public CostRoundingTests(PostgresFixture server, CompaniesDatabase companies)
    {
        _server = server;
        _companies = companies;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() =>
        _host = await PipelineTestHost.StartAsync(_server, new NpgsqlConnectionStringBuilder(_companies.ConnectionString).Database);

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Theory]
    [InlineData(HalfEven, "1", "2.125", "2.12")]
    [InlineData(HalfAway, "1", "2.125", "2.13")]
    [InlineData(HalfEven, "1", "2.135", "2.14")]
    [InlineData(HalfAway, "1", "2.135", "2.14")]
    [InlineData(WithoutDecimals, "5", "0.5", "2")]
    [InlineData(WithoutDecimals, "7", "0.5", "4")]
    [InlineData(WithoutDecimals, "3", "1.4", "4")]
    public async Task R_MON_02_RR_74_what_comes_in_costs_an_exact_half_in_the_companys_mode_and_its_currencys_decimals(int company, string quantity, string unitCost, string cost)
    {
        Guid item = await ItemAsync($"IN-{company}-{quantity}-{unitCost}", company);

        Guid document = await PostedAsync(company, Line(item, quantity, unitCost));

        await AssertCostsAsync(document, reversal: false, Number(cost));
        Assert.Equal((Number(quantity), Number(cost)), await StockAsync(company, item));
    }

    [Theory]
    [InlineData(HalfEven, "6", "1.005", "1.00")]
    [InlineData(HalfAway, "6", "1.005", "1.01")]
    [InlineData(HalfEven, "2", "2.015", "2.02")]
    [InlineData(HalfAway, "2", "2.015", "2.02")]
    [InlineData(WithoutDecimals, "4", "2.5", "2")]
    [InlineData(WithoutDecimals, "4", "3.5", "4")]
    public async Task R_MON_02_RR_74_R_INV_05_what_goes_out_costs_an_exact_half_in_the_companys_mode_and_its_currencys_decimals(int company, string stocked, string average, string cost)
    {
        Guid item = await ItemAsync($"OUT-{company}-{stocked}-{average}", company);
        await PostedAsync(company, Line(item, stocked, average));
        (decimal quantity, decimal value) = await StockAsync(company, item);
        // The stock is worth a whole amount, so the average is the exact half itself.
        Assert.Equal(Number(stocked) * Number(average), value);

        Guid document = await PostedAsync(company, Line(item, "-1"));

        await AssertCostsAsync(document, reversal: false, -Number(cost));
        Assert.Equal((quantity - 1, value - Number(cost)), await StockAsync(company, item));
        await AssertCostsAsync(await ReversedAsync(document), reversal: true, Number(cost));
    }

    [Theory]
    [InlineData(HalfEven)]
    [InlineData(HalfAway)]
    public async Task R_INV_05_the_average_and_the_unit_cost_round_an_exact_half_of_the_tenth_decimal_away_from_zero_whatever_the_companys_mode(int company)
    {
        Guid item = await ItemAsync($"AVERAGE-{company}", company);

        // 0.01 over 200,000,000 pieces is exactly 0.00000000005; to the even digit it would be 0.
        await PostedAsync(company, Line(item, "1", "0.01"), Line(item, "199999999", "0"));
        Assert.Equal(0.0000000001m, await ScalarAsync("SELECT average_cost FROM kernel.item_cost_state WHERE item_id = @item", ("item", item)));

        Guid issue = await PostedAsync(company, Line(item, "-200000000"));
        await AssertCostsAsync(issue, reversal: false, -0.01m);
        Assert.Equal(0.0000000001m, await ScalarAsync("SELECT e.unit_cost FROM kernel.inventory_entry e JOIN kernel.document_line l ON l.id = e.source_line_id WHERE l.document_id = @document", ("document", issue)));
    }

    /// <summary>
    /// The one place where the product's average is one last decimal off the exact value (RR-149): 5,000,000,000,000,000.00 over 0.011 kg is
    /// 454,545,454,545,454,545.45454545454..., which 29 significant digits round to an exact half of the tenth decimal. The random runs allow
    /// this and nothing else (<see cref="CostModel.Accepts"/>).
    /// </summary>
    [Fact]
    public async Task R_INV_05_RR_149_an_average_beyond_the_digits_of_the_decimal_type_is_one_last_decimal_off_where_its_last_digit_makes_a_half()
    {
        Guid item = await ItemAsync("LONG-AVERAGE", HalfEven, baseUnit: "KGM");

        await PostedAsync(HalfEven, Line(item, "0.011", "454545454545454545.4545454545"));

        Assert.Equal((0.011m, 5_000_000_000_000_000m), await StockAsync(HalfEven, item));
        decimal stored = (decimal)(await ScalarAsync("SELECT average_cost FROM kernel.item_cost_state WHERE item_id = @item", ("item", item)))!;
        Assert.Equal(454545454545454545.4545454546m, stored);
        CostModel.Fraction exact = CostModel.Fraction.Of(5_000_000_000_000_000m) / CostModel.Fraction.Of(0.011m);
        Assert.Equal(454545454545454545.4545454545m, exact.Round(10, awayFromZero: true));
        Assert.True(CostModel.Accepts(stored, exact, out bool lastDecimal) && lastDecimal);
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task R_INV_05_R_INV_09_an_item_stocked_in_two_companies_is_costed_in_each_on_that_companys_stock_alone()
    {
        Guid item = await ItemAsync("SHARED", HalfEven);
        await AddToCompanyAsync(item, HalfAway);
        await PostedAsync(HalfEven, Line(item, "10", "1.00"));
        await PostedAsync(HalfAway, Line(item, "6", "3.00"));
        Assert.Equal((10m, 10m), await StockAsync(HalfEven, item));
        Assert.Equal((6m, 18m), await StockAsync(HalfAway, item));

        Guid first = await PostedAsync(HalfEven, Line(item, "-4"));
        Assert.Equal((6m, 18m), await StockAsync(HalfAway, item));
        Guid second = await PostedAsync(HalfAway, Line(item, "-1"));
        await AssertCostsAsync(first, reversal: false, -4m);
        await AssertCostsAsync(second, reversal: false, -3m);
        await AssertCostsAsync(await ReversedAsync(first), reversal: true, 4m);

        Assert.Equal((10m, 10m), await StockAsync(HalfEven, item));
        Assert.Equal((5m, 15m), await StockAsync(HalfAway, item));
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task R_INV_02_R_INV_05_D_74_an_adjustment_in_fractions_of_a_kilogram_is_posted_and_reversed()
    {
        Guid item = await ItemAsync("NAILS", HalfEven, baseUnit: "KGM");

        // 1.25 kg at 8.00 are 10.00; 0.375 kg of them are 3.00.
        Guid inbound = await PostedAsync(HalfEven, Line(item, "1.25", "8.00"));
        Guid outbound = await PostedAsync(HalfEven, Line(item, "-0.375"));
        await AssertCostsAsync(inbound, reversal: false, 10m);
        await AssertCostsAsync(outbound, reversal: false, -3m);
        Assert.Equal((0.875m, 7m), await StockAsync(HalfEven, item));

        await AssertCostsAsync(await ReversedAsync(outbound), reversal: true, 3m);
        Assert.Equal((1.25m, 10m), await StockAsync(HalfEven, item));
        await AssertCostsAsync(await ReversedAsync(inbound), reversal: true, -10m);
        Assert.Equal((0m, 0m), await StockAsync(HalfEven, item));
        await AssertInvariantsAsync();
    }

    /// <summary>
    /// RT-13 (Specification, Caches): <c>last_inventory_entry_id</c> of a cache row is the last entry of its key. No invariant states it, so
    /// this test does. The entry ids do not sort in the order of recording, so the last entry is told by its line.
    /// </summary>
    [Fact]
    public async Task R_INV_09_each_cost_state_and_balance_row_names_the_last_entry_of_its_key_after_a_document_of_several_lines_and_after_its_reversal()
    {
        Guid bolt = await ItemAsync("LAST-BOLT", HalfEven);
        Guid nut = await ItemAsync("LAST-NUT", HalfEven);
        Guid document = await PostedAsync(HalfEven, Line(bolt, "5", "1.00"), Line(nut, "7", "1.00"), Line(bolt, "3", "1.00", status: "Blocked"), Line(bolt, "-2"), Line(nut, "1", "1.00"));

        Assert.Equal(4, await LastLineAsync("item_cost_state", bolt));
        Assert.Equal(5, await LastLineAsync("item_cost_state", nut));
        Assert.Equal(4, await LastLineAsync("stock_balance", bolt, "Available"));
        Assert.Equal(3, await LastLineAsync("stock_balance", bolt, "Blocked"));
        Assert.Equal(5, await LastLineAsync("stock_balance", nut, "Available"));

        // A status change writes entries of both statuses and leaves the cost state alone, with the last entry it had (R-INV-08).
        CommandReply move = await _host.PostAsync(StatusChanges, new { companyId = Company(HalfEven).Id, documentDate = "2026-06-15", reasonCode = "QualityHold", warehouseId = Company(HalfEven).Warehouse(0), postingDate = "2026-06-15", lines = new[] { new { lineNumber = 1, itemId = nut, quantity = "2", stockStatus = "Available", toStockStatus = "Blocked" } } }, Key(), cancellationToken: Ct);
        Assert.True(move.Status == 200, move.Body);
        CommandReply moved = await _host.PostAsync($"{StatusChanges}/{Id(move)}/post", null, Key(), ifMatch: "\"1\"", cancellationToken: Ct);
        Assert.True(moved.Status == 200, moved.Body);
        Assert.Equal(5, await LastLineAsync("item_cost_state", nut));
        Assert.Equal(1, await LastLineAsync("stock_balance", nut, "Available"));
        Assert.Equal(1, await LastLineAsync("stock_balance", nut, "Blocked"));

        // D-74: the reversal takes back line 4 first, then lines 1, 2, 3 and 5; the last bolt entry is then that of line 3, in Blocked.
        CommandReply reversedMove = await _host.PostAsync($"{StatusChanges}/{Id(move)}/reverse", new { postingDate = "2026-06-16", reason = "Counted wrong" }, Key(), ifMatch: "\"2\"", cancellationToken: Ct);
        Assert.True(reversedMove.Status == 200, reversedMove.Body);
        await ReversedAsync(document);
        Assert.Equal(3, await LastLineAsync("item_cost_state", bolt));
        Assert.Equal(5, await LastLineAsync("item_cost_state", nut));
        Assert.Equal(1, await LastLineAsync("stock_balance", bolt, "Available"));
        Assert.Equal(3, await LastLineAsync("stock_balance", bolt, "Blocked"));
        await AssertInvariantsAsync();
    }

    /// <summary>
    /// RT-10: an item another company has set up is no item of this one. A draft cannot name it, and fk_document_line_item_company keeps such a
    /// line out, so the item's row is taken from the company with the foreign keys off once the draft stands: before POST, or at the seam, where
    /// only the posting service's own read after the company row lock sees it.
    /// </summary>
    [Theory]
    [InlineData(Adjustments, false)]
    [InlineData(Adjustments, true)]
    [InlineData(StatusChanges, false)]
    [InlineData(StatusChanges, true)]
    public async Task R_DOC_01_D_43_an_item_set_up_only_in_other_companies_is_refused_on_a_draft_and_at_POST_and_nothing_is_written(string route, bool afterTheHandlersRead)
    {
        Guid item = await ItemAsync($"ELSEWHERE-{route.Length}-{afterTheHandlersRead}", HalfEven);
        CommandReply unknown = await DraftOneLineAsync(route, HalfAway, item);
        Assert.Equal((400, "line_item_unknown"), (unknown.Status, unknown.Code));

        await AddToCompanyAsync(item, HalfAway);
        CommandReply draft = await DraftOneLineAsync(route, HalfAway, item);
        Assert.True(draft.Status == 200, draft.Body);
        string before = await WrittenAsync(HalfAway, item);
        bool taken = false;
        async Task TakeAsync(CancellationToken cancellationToken)
        {
            await MoveItemCompanyAsync(item, HalfAway, WithoutDecimals, cancellationToken);
            taken = true;
        }

        try
        {
            if (afterTheHandlersRead)
            {
                _host.PostingLockSeam.BeforeCompanyLock = (_, _, ct) => TakeAsync(ct);
            }
            else
            {
                await TakeAsync(Ct);
            }

            CommandReply refused = await _host.PostAsync($"{route}/{Id(draft)}/post", null, Key(), ifMatch: "\"1\"", cancellationToken: Ct);

            Assert.True(refused.Status == 422, refused.Body);
            Assert.Equal(("R-DOC-01", "item_not_stocked", "1"), (refused.RuleId, refused.Code, refused.Json!["errors"]![0]!["details"]!["lineNumber"]!.GetValue<string>()));
            Assert.Equal(before, await WrittenAsync(HalfAway, item));
            Assert.Equal("Draft|1", await ScalarAsync("SELECT status || '|' || version FROM kernel.document WHERE id = @id", ("id", Id(draft))));
        }
        finally
        {
            // The row was gone from the company when POST read it; back where it belongs, the database is whole for the other tests, also
            // when this one fails.
            _host.PostingLockSeam.BeforeCompanyLock = null;
            if (taken)
            {
                await MoveItemCompanyAsync(item, WithoutDecimals, HalfAway, CancellationToken.None);
            }
        }
    }

    // ---- helpers ---------------------------------------------------------------------------------------------------

    private static PropertyCompany Company(int index) => PropertyCompany.All[index];

    private static decimal Number(string text) => decimal.Parse(text, CultureInfo.InvariantCulture);

    private static string Key() => $"cost-{Guid.NewGuid():N}";

    private static Guid Id(CommandReply reply) => reply.Json!["id"]!.GetValue<Guid>();

    private static (Guid Item, string Quantity, string? UnitCost, string Status) Line(Guid item, string quantity, string? unitCost = null, string status = "Available") => (item, quantity, unitCost, status);

    private async Task<Guid> ItemAsync(string name, int company, string baseUnit = "H87")
    {
        // An item number has no decimal point.
        string number = name.Replace('.', '_');
        CommandReply reply = await _host.PostAsync("/v1/kernel/items", new { companyId = Company(company).Id, itemNumber = number, description = "Costing test item", itemType = "Stocked", baseUnit, lotTracking = "None", itemPostingGroup = "TRADE_GOODS", taxClass = "Standard", costingMethod = "MovingAverage", salesAllowed = true, purchaseAllowed = true }, Key(), cancellationToken: Ct);
        Assert.True(reply.Status == 200, reply.Body);
        return Id(reply);
    }

    private async Task AddToCompanyAsync(Guid item, int company)
    {
        CommandReply reply = await _host.PostAsync("/v1/kernel/item-companies", new { companyId = Company(company).Id, itemId = item, itemPostingGroup = "TRADE_GOODS", taxClass = "Standard", costingMethod = "MovingAverage", salesAllowed = true, purchaseAllowed = true }, Key(), cancellationToken: Ct);
        Assert.True(reply.Status == 200, reply.Body);
    }

    private async Task<Guid> PostedAsync(int company, params (Guid Item, string Quantity, string? UnitCost, string Status)[] lines)
    {
        CommandReply draft = await _host.PostAsync(Adjustments, new
        {
            companyId = Company(company).Id,
            documentDate = "2026-06-15",
            reasonCode = "CountDifference",
            warehouseId = Company(company).Warehouse(0),
            postingDate = "2026-06-15",
            lines = lines.Select((line, index) => new { lineNumber = index + 1, itemId = line.Item, quantity = line.Quantity, stockStatus = line.Status, enteredUnitCost = line.UnitCost }).ToArray(),
        }, Key(), cancellationToken: Ct);
        Assert.True(draft.Status == 200, draft.Body);
        CommandReply posted = await _host.PostAsync($"{Adjustments}/{Id(draft)}/post", null, Key(), ifMatch: "\"1\"", cancellationToken: Ct);
        Assert.True(posted.Status == 200, posted.Body);
        return Id(draft);
    }

    private Task<CommandReply> DraftOneLineAsync(string route, int company, Guid item) =>
        _host.PostAsync(route, new
        {
            companyId = Company(company).Id,
            documentDate = "2026-06-15",
            reasonCode = route == Adjustments ? "CountDifference" : "QualityHold",
            warehouseId = Company(company).Warehouse(0),
            postingDate = "2026-06-15",
            lines = new object[] { route == Adjustments ? new { lineNumber = 1, itemId = item, quantity = "2", stockStatus = "Available", enteredUnitCost = "1.00" } : new { lineNumber = 1, itemId = item, quantity = "2", stockStatus = "Available", toStockStatus = "Blocked" } },
        }, Key(), cancellationToken: Ct);

    /// <summary>What a posting would write in the company: its ledger rows and number series, and the cache rows of the item.</summary>
    private async Task<string> WrittenAsync(int company, Guid item) => (string)(await ScalarAsync("""
        SELECT concat_ws('|',
            (SELECT count(*) FROM kernel.inventory_entry WHERE company_id = @company),
            (SELECT count(*) FROM kernel.journal_entry WHERE company_id = @company),
            (SELECT count(*) FROM kernel.journal_line WHERE company_id = @company),
            (SELECT count(*) FROM kernel.item_cost_state WHERE item_id = @item),
            (SELECT count(*) FROM kernel.stock_balance WHERE item_id = @item),
            (SELECT string_agg(next_number::text, ',' ORDER BY id) FROM kernel.number_series WHERE company_id = @company))
        """, ("company", Company(company).Id), ("item", item)))!;

    /// <summary>Gives the item's row in one company to another company. No command does this and the foreign keys forbid it, so they are off in this session.</summary>
    private async Task MoveItemCompanyAsync(Guid item, int from, int to, CancellationToken cancellationToken)
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_companies.ConnectionString, cancellationToken);
        await using NpgsqlCommand command = new($"SET session_replication_role = replica; UPDATE kernel.item_company SET company_id = '{Company(to).Id}' WHERE item_id = '{item}' AND company_id = '{Company(from).Id}'; RESET session_replication_role", connection);
        Assert.Equal(1, await command.ExecuteNonQueryAsync(cancellationToken));
    }

    private async Task<Guid> ReversedAsync(Guid document)
    {
        CommandReply reply = await _host.PostAsync($"{Adjustments}/{document}/reverse", new { postingDate = "2026-06-16", reason = "Counted wrong" }, Key(), ifMatch: "\"2\"", cancellationToken: Ct);
        Assert.True(reply.Status == 200, reply.Body);
        return document;
    }

    /// <summary>The entries of the document's posting or reversal cost what is expected, by line, and so do the INVENTORY lines of its journal entry; the other lines cost the opposite.</summary>
    private async Task AssertCostsAsync(Guid document, bool reversal, params decimal[] expected)
    {
        Assert.Equal(expected, (decimal[])(await ScalarAsync("SELECT array_agg(e.cost_amount ORDER BY l.line_number) FROM kernel.inventory_entry e JOIN kernel.document_line l ON l.id = e.source_line_id WHERE l.document_id = @document AND (e.reversal_of_entry_id IS NOT NULL) = @reversal", ("document", document), ("reversal", reversal)))!);
        foreach ((string role, int sign) in ((string, int)[])[("j.account_role = 'INVENTORY'", 1), ("j.account_role <> 'INVENTORY'", -1)])
        {
            Assert.Equal(expected.Select(cost => cost * sign), (decimal[])(await ScalarAsync($"SELECT array_agg(j.amount ORDER BY l.line_number) FROM kernel.journal_line j JOIN kernel.journal_entry e ON e.id = j.journal_entry_id JOIN kernel.document_line l ON l.id = j.source_line_id WHERE e.source_document_id = @document AND (e.reversal_of_entry_id IS NOT NULL) = @reversal AND {role}", ("document", document), ("reversal", reversal)))!);
        }
    }

    private async Task<(decimal Quantity, decimal Value)> StockAsync(int company, Guid item)
    {
        decimal[] row = (decimal[])(await ScalarAsync("SELECT ARRAY[quantity_base, inventory_value] FROM kernel.item_cost_state WHERE company_id = @company AND item_id = @item", ("company", Company(company).Id), ("item", item)))!;
        return (row[0], row[1]);
    }

    /// <summary>The number of the document line whose entry the cache row names.</summary>
    private async Task<int> LastLineAsync(string table, Guid item, string? status = null) =>
        (int)(await ScalarAsync($"SELECT l.line_number FROM kernel.{table} c JOIN kernel.inventory_entry e ON e.id = c.last_inventory_entry_id JOIN kernel.document_line l ON l.id = e.source_line_id WHERE c.item_id = @item{(status is null ? string.Empty : " AND c.stock_status = @status")}", ("item", item), ("status", status)))!;

    private Task<object?> ScalarAsync(string sql, params (string Name, object? Value)[] parameters) => _host.ScalarAsync(sql, Ct, parameters);

    private async Task AssertInvariantsAsync()
    {
        IReadOnlyList<InvariantViolation> violations = await InvariantQueries.ViolationsAsync(_companies.ConnectionString, Ct);
        Assert.True(violations.Count == 0, InvariantQueries.Describe(violations));
    }

    /// <summary>A seeded database of this class alone with the companies of <see cref="PropertyCompany"/>.</summary>
    public sealed class CompaniesDatabase : IAsyncLifetime
    {
        private readonly SeededDatabase _database;

        public CompaniesDatabase(PostgresFixture server)
        {
            _database = new SeededDatabase(server);
        }

        public string ConnectionString => _database.SuperuserConnectionString;

        public async ValueTask InitializeAsync()
        {
            await _database.InitializeAsync();
            await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_database.ConnectionStringFor("themis_migrator"), Ct);
            await using NpgsqlCommand command = new(PropertyCompany.TemplateSql(), connection);
            await command.ExecuteNonQueryAsync(Ct);
        }

        public ValueTask DisposeAsync() => _database.DisposeAsync();
    }
}
