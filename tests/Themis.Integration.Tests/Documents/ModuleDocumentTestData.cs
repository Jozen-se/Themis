using System.Text.Json.Nodes;
using Npgsql;
using Themis.FixtureModule.Contracts;
using Themis.Integration.Tests.MasterData;
using Themis.Integration.Tests.Pipeline;

namespace Themis.Integration.Tests.Documents;

/// <summary>The fixture module's orders and receipts through its commands, as a client sends them (P31-8).</summary>
internal sealed class ModuleDocumentTestData
{
    public const string Orders = "/v1/fixture/orders";
    public const string Receipts = "/v1/fixture/receipts";

    private readonly PipelineTestHost _host;
    private readonly CancellationToken _ct;

    public ModuleDocumentTestData(PipelineTestHost host, CancellationToken cancellationToken)
    {
        _host = host;
        _ct = cancellationToken;
    }

    public async Task SeriesAsync()
    {
        CommandReply series = await _host.PostAsync("/v1/kernel/number-series", new { companyId = LifecycleTestData.Se01, documentType = FixtureDocumentTypes.Order, prefix = "FO-", padding = 4, seriesScope = "Continuous", startNumber = 1 }, NewKey(), cancellationToken: _ct);
        Assert.True(series.Status == 200, series.Body);
    }

    public async Task<Guid> ItemAsync() => (await new LifecycleTestData(_host, _ct).ItemAsync($"FX-{Guid.NewGuid():N}"[..20].ToUpperInvariant())).Item;

    public static object OrderBody(Guid item, FixtureFailure failure = FixtureFailure.None, params string[] quantities) => new
    {
        companyId = LifecycleTestData.Se01,
        documentDate = LifecycleTestData.June,
        warehouseId = LifecycleTestData.DefaultWarehouse,
        lines = quantities.Select((quantity, index) => new { lineNumber = index + 1, itemId = item, quantity }).ToArray(),
        failure = failure.ToString(),
    };

    public async Task<Doc> OrderAsync(Guid item, params string[] quantities) => Doc.Of(await _host.PostAsync(Orders, OrderBody(item, FixtureFailure.None, quantities), NewKey(), cancellationToken: _ct));

    public async Task<Doc> ReleasedOrderAsync(Guid item, params string[] quantities) => Doc.Of(await OrderCommandAsync(await OrderAsync(item, quantities), "release"));

    public Task<CommandReply> OrderCommandAsync(Doc order, string verb) => _host.PostAsync($"{Orders}/{order.Id}/{verb}", new { }, NewKey(), order.IfMatch, cancellationToken: _ct);

    public Task<CommandReply> UpdateOrderAsync(Doc order, Guid item, params string[] quantities) => _host.PostAsync($"{Orders}/{order.Id}/update", OrderBody(item, FixtureFailure.None, quantities), NewKey(), order.IfMatch, cancellationToken: _ct);

    public Task<CommandReply> CreateReceiptAsync(Guid order, FixtureFailure failure, string key, params (Guid Line, string Quantity)[] lines) =>
        _host.PostAsync(Receipts, new { orderId = order, lines = lines.Select(line => new { orderLineId = line.Line, quantity = line.Quantity }).ToArray(), failure = failure.ToString() }, key, cancellationToken: _ct);

    public async Task<Doc> ReceiptAsync(Guid order, params (Guid Line, string Quantity)[] lines) => Doc.Of(await CreateReceiptAsync(order, FixtureFailure.None, NewKey(), lines));

    public Task<CommandReply> AcceptAsync(Doc receipt, FixtureFailure failure = FixtureFailure.None, string? key = null, string? correlationId = null) =>
        _host.PostAsync($"{Receipts}/{receipt.Id}/accept", new { failure = failure.ToString() }, key ?? NewKey(), receipt.IfMatch, correlationId: correlationId, cancellationToken: _ct);

    /// <summary>Status and version of a document as stored.</summary>
    public async Task<string> StateAsync(Guid id) => (string)(await _host.ScalarAsync("SELECT status || ' ' || version FROM kernel.document WHERE id = @id", _ct, ("id", id)))!;

    /// <summary>
    /// Everything a command on a fixture document may write, as text: a command that keeps nothing leaves it as it was. The idempotency
    /// records are left out, since a rejection is stored (R-API-03).
    /// </summary>
    public async Task<string> RowsAsync()
    {
        string[] tables = ["kernel.document", "kernel.document_line", "kernel.number_series", "kernel.audit_event", "kernel.outbox_event", "fixture.receipt_claim", "fixture.order_line_receipt"];
        return (string)(await _host.ScalarAsync($"SELECT concat_ws('|', {string.Join(", ", tables.Select(table => $"(SELECT string_agg(t::text, ';' ORDER BY t::text) FROM {table} t)"))})", _ct))!;
    }

    /// <summary>The outbox events of a document in the order written, by their names.</summary>
    public async Task<string> EventsAsync(Guid id) => (string)(await _host.ScalarAsync("SELECT string_agg(event_type, ' ' ORDER BY occurred_at, id) FROM kernel.outbox_event WHERE aggregate_id = @id", _ct, ("id", id)))!;

    /// <summary>Whether another transaction can lock the row now; false when a transaction holds it.</summary>
    public async Task<bool> IsFreeAsync(string table, Guid id)
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_host.SuperuserConnectionString, _ct);
        await using NpgsqlCommand command = new($"SELECT count(*) FROM (SELECT id FROM kernel.{table} WHERE id = '{id}' FOR UPDATE SKIP LOCKED) free", connection);
        return (long)(await command.ExecuteScalarAsync(_ct))! == 1;
    }

    public static string NewKey() => Guid.NewGuid().ToString("N");
}

/// <summary>An order or a receipt from a command's reply.</summary>
internal sealed record Doc(Guid Id, string? Number, string Status, long Version, IReadOnlyList<Guid> Lines)
{
    public string IfMatch => $"\"{Version}\"";

    public static Doc Of(CommandReply reply)
    {
        Assert.True(reply.Status == 200, reply.Body);
        JsonNode json = reply.Json!;
        return new Doc(json["id"]!.GetValue<Guid>(), json["documentNumber"]?.GetValue<string>(), json["status"]!.GetValue<string>(), json["version"]!.GetValue<long>(), [.. json["lines"]!.AsArray().Select(line => line!["id"]!.GetValue<Guid>())]);
    }
}
