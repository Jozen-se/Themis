using System.Globalization;
using Npgsql;
using Themis.Integration.Tests.MasterData;
using Themis.Integration.Tests.Pipeline;

namespace Themis.Integration.Tests.Posting;

/// <summary>An inventory entry of a status change as stored, in the order the assertions name them.</summary>
internal sealed record StatusEntry(Guid Id, int LineNumber, Guid Item, Guid Warehouse, string StockStatus, string MovementType, decimal Quantity, decimal Cost, decimal UnitCost, string PostingDate, string DocumentDate, Guid? JournalEntryId, Guid? ReversalOf);

/// <summary>
/// What the STOCK_STATUS_CHANGE tests share (milestone 2 step 10; D-75): status changes created, posted and reversed as a client does
/// it, on stock the adjustments of <see cref="ReversalTestData"/> bring in, and what the ledger and the caches hold afterwards.
/// </summary>
internal sealed class StatusChangeTestData
{
    public const string Changes = "/v1/kernel/stock-status-changes";
    public const string Reason = "Released by quality";

    private readonly PostgresFixture _db;
    private readonly PipelineTestHost _host;
    private readonly CancellationToken _ct;

    public StatusChangeTestData(PostgresFixture db, PipelineTestHost host, CancellationToken cancellationToken)
    {
        _db = db;
        _host = host;
        _ct = cancellationToken;
        Adjustments = new ReversalTestData(db, host, cancellationToken);
    }

    public ReversalTestData Adjustments { get; }

    public LifecycleTestData MasterData => Adjustments.MasterData;

    public static string Read(Guid id, Guid? company = null) => $"/v1/kernel/companies/{company ?? LifecycleTestData.Se01}/stock-status-changes/{id}";

    public static object Move(int number, Guid item, string quantity, string from = "Available", string? to = "Blocked", Guid? warehouse = null, Guid? lot = null) =>
        new { lineNumber = number, itemId = item, quantity, warehouseId = warehouse ?? LifecycleTestData.DefaultWarehouse, stockStatus = from, toStockStatus = to, lotId = lot };

    /// <summary>A line back from Blocked to Available.</summary>
    public static object Back(int number, Guid item, string quantity) => Move(number, item, quantity, "Blocked", "Available");

    /// <summary>An item with <paramref name="quantity"/> Available in the default warehouse at 2.00 each.</summary>
    public async Task<(Guid Item, Guid Row)> StockedItemAsync(string number, string quantity = "10", Guid? warehouse = null)
    {
        (Guid item, Guid row) = await MasterData.ItemAsync(number);
        await Adjustments.PostedAsync("stock-" + number, ReversalTestData.Line(1, item, quantity, "2.00", warehouse));
        return (item, row);
    }

    public Task<CommandReply> CreateAsync(string key, object[] lines, string? postingDate = LifecycleTestData.June, string? reasonCode = "QualityHold", Guid? company = null, Guid? warehouse = null, string? subject = null) =>
        _host.PostAsync(Changes, new { companyId = company ?? LifecycleTestData.Se01, documentDate = "2026-06-14", reasonCode, warehouseId = warehouse, postingDate, lines }, "sc-draft-" + key, subject: subject ?? TestUsers.ClerkSubject, cancellationToken: _ct);

    public async Task<Guid> DraftAsync(string key, params object[] lines) => Id(await CreateAsync(key, lines));

    public static Guid Id(CommandReply reply)
    {
        Assert.True(reply.Status == 200, reply.Body);
        return reply.Json!["id"]!.GetValue<Guid>();
    }

    public Task<CommandReply> PostAsync(Guid id, string key, long version = 1, string? subject = null) =>
        _host.PostAsync($"{Changes}/{id}/post", null, "sc-post-" + key, ifMatch: IfMatch(version), subject: subject ?? TestUsers.ClerkSubject, cancellationToken: _ct);

    /// <summary>A posted status change, at version 2.</summary>
    public async Task<Guid> PostedAsync(string key, params object[] lines)
    {
        Guid id = await DraftAsync(key, lines);
        CommandReply reply = await PostAsync(id, key);
        Assert.True(reply.Status == 200, reply.Body);
        return id;
    }

    public Task<CommandReply> ReverseAsync(Guid id, string key, string? postingDate = ReversalTestData.July, string? reason = Reason, long version = 2, string? subject = null) =>
        _host.PostAsync($"{Changes}/{id}/reverse", new { postingDate, reason }, "sc-reverse-" + key, ifMatch: IfMatch(version), subject: subject ?? TestUsers.ClerkSubject, cancellationToken: _ct);

    public async Task<CommandReply> ReversedAsync(Guid id, string key)
    {
        CommandReply reply = await ReverseAsync(id, key);
        Assert.True(reply.Status == 200, reply.Body);
        return reply;
    }

    /// <summary>A rejection by its rule and code, naming the line when one is given, with the document as it was and nothing written for the command.</summary>
    public async Task AssertRefusedAsync(CommandReply reply, Guid id, string ruleId, string code, int? line = null)
    {
        Assert.True(reply.Status == 422, reply.Body);
        Assert.Equal((ruleId, code), (reply.RuleId, reply.Code));
        if (line is { } number)
        {
            Assert.Equal(number.ToString(CultureInfo.InvariantCulture), reply.Json!["errors"]![0]!["details"]!["lineNumber"]!.GetValue<string>());
        }

        await AssertUntouchedAsync(id);
    }

    /// <summary>The document is a Draft at version 1 without entries, or Posted at version 2 without a reversal, and no number was taken for a Draft.</summary>
    public async Task AssertUntouchedAsync(Guid id)
    {
        string state = (string)(await _host.ScalarAsync("SELECT concat_ws('|', status, version, document_number IS NOT NULL, reason, reversed_at) FROM kernel.document WHERE id = @id", _ct, ("id", id)))!;
        IReadOnlyList<StatusEntry> entries = await EntriesAsync(id);
        Assert.True(state is "Draft|1|f" or "Posted|2|t", state);
        Assert.Equal(state.StartsWith("Draft", StringComparison.Ordinal), entries.Count == 0);
        Assert.DoesNotContain(entries, entry => entry.ReversalOf is not null);
        string command = entries.Count == 0 ? "POST" : "REVERSE";
        Assert.Equal(0L, await _host.ScalarAsync($"SELECT count(*) FROM kernel.audit_event WHERE entity_id = @id AND command_name = 'STOCK_STATUS_CHANGE.{command}'", _ct, ("id", id)));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE aggregate_id = @id AND event_type = @type", _ct, ("id", id), ("type", entries.Count == 0 ? "STOCK_STATUS_CHANGED" : "STOCK_STATUS_CHANGE_REVERSED")));
    }

    public Task AssertInvariantsAsync() => Adjustments.AssertInvariantsAsync();

    /// <summary>The document's entries: the originals first, each group by line number and the entry that takes stock out before the one that brings it in.</summary>
    public async Task<IReadOnlyList<StatusEntry>> EntriesAsync(Guid document)
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.SuperuserConnectionString, _ct);
        await using NpgsqlCommand command = new(
            """
            SELECT e.id, l.line_number, e.item_id, e.warehouse_id, e.stock_status, e.movement_type, e.quantity_base, e.cost_amount, e.unit_cost, e.posting_date::text, e.document_date::text, e.journal_entry_id, e.reversal_of_entry_id
            FROM kernel.inventory_entry e JOIN kernel.document_line l ON l.id = e.source_line_id
            WHERE l.document_id = @id ORDER BY e.reversal_of_entry_id IS NOT NULL, l.line_number, e.quantity_base
            """, connection);
        command.Parameters.AddWithValue("id", document);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(_ct);
        List<StatusEntry> rows = [];
        while (await reader.ReadAsync(_ct))
        {
            rows.Add(new StatusEntry(reader.GetGuid(0), reader.GetInt32(1), reader.GetGuid(2), reader.GetGuid(3), reader.GetString(4), reader.GetString(5), reader.GetDecimal(6), reader.GetDecimal(7), reader.GetDecimal(8), reader.GetString(9), reader.GetString(10), reader.IsDBNull(11) ? null : reader.GetGuid(11), reader.IsDBNull(12) ? null : reader.GetGuid(12)));
        }

        return rows;
    }

    /// <summary>What the item has on hand per status in the default warehouse, 0 where no balance row exists.</summary>
    public async Task<(decimal Available, decimal Blocked)> OnHandAsync(Guid item) => (await OnHandAsync(item, "Available"), await OnHandAsync(item, "Blocked"));

    private async Task<decimal> OnHandAsync(Guid item, string status) =>
        (decimal)(await _host.ScalarAsync("SELECT coalesce(sum(on_hand_base), 0) FROM kernel.stock_balance WHERE item_id = @item AND warehouse_id = @warehouse AND stock_status = @status", _ct, ("item", item), ("warehouse", LifecycleTestData.DefaultWarehouse), ("status", status)))!;

    /// <summary>The item's whole cost state row as text, so that any column a status change would touch shows (P10-7).</summary>
    public async Task<string> CostStateRowAsync(Guid item) => (string)(await _host.ScalarAsync("SELECT c::text FROM kernel.item_cost_state c WHERE item_id = @item", _ct, ("item", item)))!;

    public async Task<long> NextNumberAsync(string documentType) =>
        (long)(await _host.ScalarAsync("SELECT next_number FROM kernel.number_series WHERE company_id = @company AND document_type = @type", _ct, ("company", LifecycleTestData.Se01), ("type", documentType)))!;

    private static string IfMatch(long version) => $"\"{version.ToString(CultureInfo.InvariantCulture)}\"";
}
