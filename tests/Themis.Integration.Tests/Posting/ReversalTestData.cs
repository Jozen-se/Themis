using System.Globalization;
using Npgsql;
using Themis.Integration.Tests.Invariants;
using Themis.Integration.Tests.MasterData;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Organisation;

namespace Themis.Integration.Tests.Posting;

/// <summary>An inventory entry as stored, with the number of its document line.</summary>
internal sealed record StoredEntry(Guid Id, int LineNumber, Guid Item, Guid Warehouse, string StockStatus, string MovementType, decimal Quantity, decimal Cost, decimal UnitCost, string PostingDate, string DocumentDate, Guid? JournalEntryId, Guid? ReversalOf);

/// <summary>A journal line as stored, with the number of the document line behind it.</summary>
internal sealed record StoredJournal(int LineNumber, Guid AccountId, string Role, Guid RuleId, decimal Amount, decimal TxnAmount, int DocumentLine);

/// <summary>
/// What the REVERSE tests share (milestone 2 step 9; D-56, D-74): adjustments with several lines, REVERSE through the command, and
/// what the ledger holds for a document. Every document is created, posted and reversed as a client does it.
/// </summary>
internal sealed class ReversalTestData
{
    public const string July = "2026-07-15";
    public const string Reason = "Counted the wrong bin";

    private readonly PostgresFixture _db;
    private readonly PipelineTestHost _host;
    private readonly CancellationToken _ct;

    public ReversalTestData(PostgresFixture db, PipelineTestHost host, CancellationToken cancellationToken)
    {
        _db = db;
        _host = host;
        _ct = cancellationToken;
        MasterData = new LifecycleTestData(host, cancellationToken);
    }

    public LifecycleTestData MasterData { get; }

    public async Task<Guid> ItemAsync(string number, string group = "TRADE_GOODS") => (await MasterData.ItemAsync(number, group)).Item;

    public static object Line(int number, Guid item, string quantity, string? cost = null, Guid? warehouse = null, string stockStatus = "Available", Guid? lot = null) =>
        new { lineNumber = number, itemId = item, quantity, warehouseId = warehouse ?? LifecycleTestData.DefaultWarehouse, stockStatus, enteredUnitCost = cost, lotId = lot };

    public async Task<Guid> DraftAsync(string key, object[] lines, string postingDate = LifecycleTestData.June)
    {
        CommandReply reply = await _host.PostAsync(LifecycleTestData.Adjustments, new { companyId = LifecycleTestData.Se01, documentDate = LifecycleTestData.June, reasonCode = "CountDifference", warehouseId = LifecycleTestData.DefaultWarehouse, postingDate, lines }, "draft-" + key, subject: TestUsers.ClerkSubject, cancellationToken: _ct);
        Assert.True(reply.Status == 200, reply.Body);
        return reply.Json!["id"]!.GetValue<Guid>();
    }

    /// <summary>A posted adjustment, at version 2.</summary>
    public async Task<Guid> PostedAsync(string key, params object[] lines) => await PostedOnAsync(key, LifecycleTestData.June, lines);

    public async Task<Guid> PostedOnAsync(string key, string postingDate, params object[] lines)
    {
        Guid id = await DraftAsync(key, lines, postingDate);
        CommandReply reply = await MasterData.PostAsync(id, "post-" + key);
        Assert.True(reply.Status == 200, reply.Body);
        return id;
    }

    public Task<CommandReply> ReverseAsync(Guid id, string key, string? postingDate = July, string? reason = Reason, long version = 2, string? subject = null) =>
        _host.PostAsync($"{LifecycleTestData.Adjustments}/{id}/reverse", new { postingDate, reason }, "reverse-" + key, ifMatch: $"\"{version.ToString(CultureInfo.InvariantCulture)}\"", subject: subject ?? TestUsers.ClerkSubject, cancellationToken: _ct);

    public async Task<CommandReply> ReversedAsync(Guid id, string key, string postingDate = July)
    {
        CommandReply reply = await ReverseAsync(id, key, postingDate);
        Assert.True(reply.Status == 200, reply.Body);
        Assert.Equal("Reversed", reply.Json!["status"]!.GetValue<string>());
        return reply;
    }

    /// <summary>The rejection of a REVERSE: its rule and code, and nothing written, the document still Posted at version 2.</summary>
    public async Task AssertRefusedAsync(CommandReply reply, Guid id, string ruleId, string code, int? line = null)
    {
        Assert.True(reply.Status == 422, reply.Body);
        Assert.Equal((ruleId, code), (reply.RuleId, reply.Code));
        if (line is { } number)
        {
            Assert.Equal(number.ToString(CultureInfo.InvariantCulture), reply.Json!["errors"]![0]!["details"]!["lineNumber"]!.GetValue<string>());
            Assert.Contains($"Line {number}", reply.Body, StringComparison.Ordinal);
        }

        await AssertNotReversedAsync(id);
    }

    public async Task AssertNotReversedAsync(Guid id)
    {
        Assert.Equal("Posted|2", await _host.ScalarAsync("SELECT status || '|' || version FROM kernel.document WHERE id = @id AND reason IS NULL AND reversed_at IS NULL AND reversed_by IS NULL AND reversal_posting_date IS NULL", _ct, ("id", id)));
        Assert.DoesNotContain(await EntriesAsync(id), entry => entry.ReversalOf is not null);
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.journal_entry WHERE source_document_id = @id AND reversal_of_entry_id IS NOT NULL", _ct, ("id", id)));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.audit_event WHERE entity_id = @id AND command_name = 'INVENTORY_ADJUSTMENT.REVERSE'", _ct, ("id", id)));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE aggregate_id = @id AND event_type = 'INVENTORY_ADJUSTMENT_REVERSED'", _ct, ("id", id)));
        await AssertInvariantsAsync();
    }

    /// <summary>Every invariant query of db/invariants over everything posted so far (I-01 to I-09 and I-15 as they apply).</summary>
    public async Task AssertInvariantsAsync()
    {
        IReadOnlyList<InvariantViolation> violations = await InvariantQueries.ViolationsAsync(_db.ConnectionStringFor("themis_migrator"), _ct);
        Assert.True(violations.Count == 0, InvariantQueries.Describe(violations));
    }

    /// <summary>The document's inventory entries, the originals first, each group in line number order.</summary>
    public Task<IReadOnlyList<StoredEntry>> EntriesAsync(Guid document) => QueryAsync(
        """
        SELECT e.id, l.line_number, e.item_id, e.warehouse_id, e.stock_status, e.movement_type, e.quantity_base, e.cost_amount, e.unit_cost, e.posting_date::text, e.document_date::text, e.journal_entry_id, e.reversal_of_entry_id
        FROM kernel.inventory_entry e JOIN kernel.document_line l ON l.id = e.source_line_id
        WHERE l.document_id = @id ORDER BY e.reversal_of_entry_id IS NOT NULL, l.line_number
        """,
        document,
        reader => new StoredEntry(reader.GetGuid(0), reader.GetInt32(1), reader.GetGuid(2), reader.GetGuid(3), reader.GetString(4), reader.GetString(5), reader.GetDecimal(6), reader.GetDecimal(7), reader.GetDecimal(8), reader.GetString(9), reader.GetString(10), reader.IsDBNull(11) ? null : reader.GetGuid(11), reader.IsDBNull(12) ? null : reader.GetGuid(12)));

    /// <summary>The lines of the document's original journal entry, or of its reversing one, in line order.</summary>
    public Task<IReadOnlyList<StoredJournal>> JournalAsync(Guid document, bool reversing) => QueryAsync(
        $"""
        SELECT j.line_number, j.account_id, j.account_role, j.posting_rule_id, j.amount, j.txn_amount, l.line_number
        FROM kernel.journal_line j JOIN kernel.journal_entry e ON e.id = j.journal_entry_id JOIN kernel.document_line l ON l.id = j.source_line_id
        WHERE e.source_document_id = @id AND e.reversal_of_entry_id IS {(reversing ? "NOT NULL" : "NULL")} ORDER BY j.line_number
        """,
        document,
        reader => new StoredJournal(reader.GetInt32(0), reader.GetGuid(1), reader.GetString(2), reader.GetGuid(3), reader.GetDecimal(4), reader.GetDecimal(5), reader.GetInt32(6)));

    public async Task<(decimal Quantity, decimal Value, decimal? Average)> CostStateAsync(Guid item) =>
        Assert.Single(await QueryAsync("SELECT quantity_base, inventory_value, average_cost FROM kernel.item_cost_state WHERE item_id = @id", item, reader => (reader.GetDecimal(0), reader.GetDecimal(1), reader.IsDBNull(2) ? (decimal?)null : reader.GetDecimal(2))));

    public async Task<decimal> OnHandAsync(Guid item, Guid? warehouse = null) =>
        (decimal)(await _host.ScalarAsync("SELECT on_hand_base FROM kernel.stock_balance WHERE item_id = @item AND warehouse_id = @warehouse AND stock_status = 'Available'", _ct, ("item", item), ("warehouse", warehouse ?? LifecycleTestData.DefaultWarehouse)))!;

    public async Task<long> NextJournalNumberAsync() =>
        (long)(await _host.ScalarAsync("SELECT next_number FROM kernel.number_series WHERE id = @id", _ct, ("id", Milestone1NumberSeriesFixtureId)))!;

    /// <summary>A period command on a period of the fixture's fiscal year 2026 (soft-close or close).</summary>
    public Task<CommandReply> PeriodAsync(int period, string verb, long version) =>
        _host.PostAsync($"/v1/kernel/fiscal-periods/{Milestone1OrganisationFixture.PeriodId(period)}/{verb}", null, $"period-{period}-{verb}", ifMatch: $"\"{version}\"", cancellationToken: _ct);

    public async Task ClosePeriodAsync(int period)
    {
        CommandReply soft = await PeriodAsync(period, "soft-close", 1);
        Assert.True(soft.Status == 200, soft.Body);
        CommandReply closed = await PeriodAsync(period, "close", 2);
        Assert.True(closed.Status == 200, closed.Body);
    }

    /// <summary>
    /// An item in a new group whose CountDifference adjustments post to <paramref name="account"/> by a rule of their own, beside a
    /// rule for any reason: ending the first leaves no gap (D-71). Returns the item, the CountDifference rule and the group.
    /// </summary>
    public async Task<(Guid Item, Guid Rule, string Group)> ItemWithOwnAccountAsync(string key, Guid account)
    {
        string group = await MasterData.GroupAsync(key);
        await MasterData.StockedRulesAsync(LifecycleTestData.Se01, group, key);
        Guid rule = await RuleAsync(account, "2026-01-01", group, "CountDifference", key + "-own");
        return (await ItemAsync("ITEM-" + key.ToUpperInvariant(), group), rule, group);
    }

    public async Task<Guid> RuleAsync(Guid account, string validFrom, string group, string reasonCode, string key)
    {
        CommandReply reply = await CreateRuleAsync(account, validFrom, group, reasonCode, key);
        Assert.True(reply.Status == 200, reply.Body);
        return reply.Json!["id"]!.GetValue<Guid>();
    }

    public Task<CommandReply> CreateRuleAsync(Guid account, string validFrom, string group, string reasonCode, string key) =>
        _host.PostAsync("/v1/kernel/posting-profile-rules", new { companyId = LifecycleTestData.Se01, accountRole = AccountRoles.InventoryAdjustment, accountId = account, validFrom, itemPostingGroup = group, reasonCode }, "rule-" + key, cancellationToken: _ct);

    public Task<CommandReply> EndRuleAsync(Guid rule, string validTo, string key) =>
        _host.PostAsync($"/v1/kernel/posting-profile-rules/{rule}/end", new { validTo }, "end-" + key, ifMatch: "\"1\"", cancellationToken: _ct);

    private static Guid Milestone1NumberSeriesFixtureId => Themis.Kernel.Documents.Milestone1NumberSeriesFixture.JournalEntrySeriesId;

    private async Task<IReadOnlyList<T>> QueryAsync<T>(string sql, Guid id, Func<NpgsqlDataReader, T> read)
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.SuperuserConnectionString, _ct);
        await using NpgsqlCommand command = new(sql, connection);
        command.Parameters.AddWithValue("id", id);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(_ct);
        List<T> rows = [];
        while (await reader.ReadAsync(_ct))
        {
            rows.Add(read(reader));
        }

        return rows;
    }
}
