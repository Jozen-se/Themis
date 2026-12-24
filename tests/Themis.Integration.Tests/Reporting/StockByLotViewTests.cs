using Npgsql;
using Themis.Integration.Tests.MasterData;
using Themis.Integration.Tests.Pipeline;
using Themis.Integration.Tests.Posting;
using static Themis.Integration.Tests.Posting.ReversalTestData;

namespace Themis.Integration.Tests.Reporting;

/// <summary>
/// The reporting view <c>reporting.stock_by_lot</c> (milestone 2 step 12, P12-13; D-76): one row per company, item, warehouse, lot and stock
/// status with stock, stock without a lot with an empty one, no row for stock of 0, equal to the balances and to the quantities of
/// <c>reporting.stock_by_warehouse</c>; themis_reporting reads it and nothing behind it (I-14); the columns and types equal a declared list.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class StockByLotViewTests : IAsyncLifetime
{
    private const string View = "reporting.stock_by_lot";

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;
    private ReversalTestData _data = null!;
    private LotTestData _lots = null!;

    public StockByLotViewTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _db.TruncateAsync(Ct);
        _host = await PipelineTestHost.StartAsync(_db);
        _data = new ReversalTestData(_db, _host, Ct);
        _lots = new LotTestData(_host, Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        await _db.TruncateAsync(CancellationToken.None);
    }

    [Fact]
    public async Task P12_13_D_76_a_row_per_lot_and_stock_status_stock_without_a_lot_has_an_empty_one_and_stock_of_0_has_no_row()
    {
        Guid tracked = await _lots.ItemAsync("VIEW-LOT");
        Guid first = await _lots.LotAsync(tracked, "L-1");
        Guid second = await _lots.LotAsync(tracked, "L-2");
        Guid plain = await _lots.ItemAsync("VIEW-PLAIN", lotTracking: "None");
        await _data.PostedAsync("view-in", Line(1, tracked, "10", "2.00", lot: first), Line(2, tracked, "3", "2.00", stockStatus: "Blocked", lot: first), Line(3, tracked, "5", "2.00", lot: second), Line(4, plain, "7", "1.00"));
        Assert.Equal(200, (await _lots.TransitionAsync(second, "block", 1, "view")).Status);

        Assert.Equal(
            [
                "SE01|VIEW-LOT|Lot test item|MAIN|L-1|Released|Available|H87|10",
                "SE01|VIEW-LOT|Lot test item|MAIN|L-1|Released|Blocked|H87|3",
                "SE01|VIEW-LOT|Lot test item|MAIN|L-2|Blocked|Available|H87|5",
                "SE01|VIEW-PLAIN|Lot test item|MAIN|-|-|Available|H87|7",
            ],
            await RowsAsync());

        await _data.PostedAsync("view-out", Line(1, tracked, "-5", lot: second), Line(2, plain, "-7"));
        Assert.Equal(2, (await RowsAsync()).Count);
        Assert.Equal(4L, await _host.ScalarAsync("SELECT count(*) FROM kernel.stock_balance", Ct));
        // The same stock as the warehouse view shows, which sums the lots.
        Assert.Equal(0L, await _host.ScalarAsync($"SELECT count(*) FROM reporting.stock_by_warehouse w WHERE w.on_hand_total <> (SELECT sum(l.on_hand) FROM {View} l WHERE l.company_id = w.company_id AND l.item_id = w.item_id AND l.warehouse_id = w.warehouse_id)", Ct));
        Assert.Equal(13m, await _host.ScalarAsync("SELECT sum(on_hand_total) FROM reporting.stock_by_warehouse", Ct));
        await _data.AssertInvariantsAsync();
    }

    [Fact]
    public async Task I_14_D_76_the_reporting_role_reads_the_view_and_neither_the_lots_nor_the_balances_and_the_columns_equal_the_declared_list()
    {
        await using NpgsqlConnection reporting = await PostgresFixture.OpenAsync(_db.ConnectionStringFor("themis_reporting"), Ct);
        await using (NpgsqlCommand read = new($"SELECT count(*) FROM {View}", reporting))
        {
            Assert.Equal(0L, await read.ExecuteScalarAsync(Ct));
        }

        foreach (string refused in new[] { "SELECT count(*) FROM kernel.lot", "SELECT count(*) FROM kernel.stock_balance", $"DELETE FROM {View}" })
        {
            await using NpgsqlCommand command = new(refused, reporting);
            PostgresException error = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync(Ct));
            Assert.Contains(error.SqlState, (string[])["42501", "55000"]);
        }

        Assert.Equal(
            "company_id uuid,company_code character varying,item_id uuid,item_number character varying,item_description character varying,warehouse_id uuid,warehouse_code character varying,"
            + "lot_id uuid,lot_number character varying,lot_status character varying,stock_status character varying,unit_code character varying,on_hand numeric",
            await _host.ScalarAsync("SELECT string_agg(column_name || ' ' || data_type, ',' ORDER BY ordinal_position) FROM information_schema.columns WHERE table_schema = 'reporting' AND table_name = 'stock_by_lot'", Ct));
        Assert.Contains("D-76", (string)(await _host.ScalarAsync($"SELECT obj_description('{View}'::regclass, 'pg_class')", Ct))!, StringComparison.Ordinal);
    }

    private async Task<IReadOnlyList<string>> RowsAsync()
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.SuperuserConnectionString, Ct);
        await using NpgsqlCommand command = new($"SELECT concat_ws('|', company_code, item_number, item_description, warehouse_code, coalesce(lot_number, '-'), coalesce(lot_status, '-'), stock_status, unit_code, trim_scale(on_hand)) FROM {View} ORDER BY item_number, lot_number, stock_status", connection);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(Ct);
        List<string> rows = [];
        while (await reader.ReadAsync(Ct))
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }
}
