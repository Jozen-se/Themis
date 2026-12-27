using Microsoft.Extensions.Logging;
using Themis.Integration.Tests.Pipeline;
using static Themis.Integration.Tests.Posting.StatusChangeTestData;

namespace Themis.Integration.Tests.Posting;

/// <summary>
/// The two throws of the status change path that no command can reach (RR-149; P10-3, P10-8): the validators refuse a line without a
/// to status, so only a write straight into the database makes one. The tests write it, and the commands answer 500 and write nothing.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class StockStatusChangeStoredLineTests : IAsyncLifetime
{
    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;
    private StatusChangeTestData _data = null!;

    public StockStatusChangeStoredLineTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _db.TruncateAsync(Ct);
        _host = await PipelineTestHost.StartAsync(_db);
        _data = new StatusChangeTestData(_db, _host, Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        await _db.TruncateAsync(CancellationToken.None);
    }

    [Fact]
    public async Task RR_149_P10_3_POST_of_a_status_change_whose_stored_line_names_no_to_status_answers_500_and_writes_nothing()
    {
        (Guid item, _) = await _data.StockedItemAsync("STORED-POST");
        Guid id = await _data.DraftAsync("stored-post", Move(1, item, "4"));
        await ClearToStatusAsync(id, line: 1);

        CommandReply reply = await _data.PostAsync(id, "stored-post");

        Assert.Equal(500, reply.Status);
        AssertThrew("Line 1 of a stock status change names no to status (P10-3).");
        await _data.AssertUntouchedAsync(id);
        Assert.Equal((10m, 0m), await _data.OnHandAsync(item));
        Assert.Equal(1L, await _data.NextNumberAsync("STOCK_STATUS_CHANGE"));
    }

    [Fact]
    public async Task RR_149_P10_8_REVERSE_of_a_status_change_of_which_one_stored_line_names_no_to_status_answers_500_and_writes_nothing()
    {
        (Guid item, _) = await _data.StockedItemAsync("STORED-REVERSE");
        Guid id = await _data.PostedAsync("stored-reverse", Move(1, item, "4"), Move(2, item, "3"));
        await ClearToStatusAsync(id, line: 2);

        CommandReply reply = await _data.ReverseAsync(id, "stored-reverse");

        Assert.Equal(500, reply.Status);
        AssertThrew("it mixes status moves with costed lines");
        await _data.AssertUntouchedAsync(id);
        Assert.Equal((3m, 7m), await _data.OnHandAsync(item));
    }

    private async Task ClearToStatusAsync(Guid document, int line) =>
        Assert.Equal(1L, await _host.ScalarAsync("WITH cleared AS (UPDATE kernel.document_line SET to_stock_status = NULL WHERE document_id = @id AND line_number = @line RETURNING 1) SELECT count(*) FROM cleared", Ct, ("id", document), ("line", line)));

    private void AssertThrew(string message) =>
        Assert.Contains(_host.Logs.Lines, line => line.Level == LogLevel.Error && line.Category.EndsWith("CommandDispatcher", StringComparison.Ordinal) && line.Message.Contains(message, StringComparison.Ordinal));
}
