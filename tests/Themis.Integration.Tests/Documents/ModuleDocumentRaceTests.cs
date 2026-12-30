using Npgsql;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Documents;
using Gate = Themis.Integration.Tests.MasterData.LifecycleTestData.Gate;

namespace Themis.Integration.Tests.Documents;

/// <summary>
/// The locks of a command that receives against an order through the document contract (R-LED-08, classes 1 and 1a; P31-6, P31-8): which rows
/// it holds after each call, in which order it asks for them, and what two commands on one order do to each other. Each command that is to
/// wait is seen waiting on a lock.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class ModuleDocumentRaceTests : IClassFixture<ModuleDocumentsDatabase>, IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private readonly ModuleDocumentsDatabase _db;
    private readonly DocumentCallHold _hold = new();
    private PipelineTestHost _host = null!;
    private ModuleDocumentTestData _data = null!;

    public ModuleDocumentRaceTests(ModuleDocumentsDatabase db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _db.ResetAsync(Ct);
        _host = await _db.StartHostAsync(_hold);
        _data = new ModuleDocumentTestData(_host, Ct);
        await _data.SeriesAsync();
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task R_LED_08_P31_8_a_receipt_locks_itself_then_the_order_then_the_claimed_lines_and_no_other_line()
    {
        (Doc order, Doc receipt, Guid low, Guid high, Guid unclaimed) = await ReceiptOfTwoLinesAsync();
        async Task<(bool Receipt, bool Order, bool Low, bool High, bool Unclaimed)> Free() =>
            (await _data.IsFreeAsync("document", receipt.Id), await _data.IsFreeAsync("document", order.Id), await _data.IsFreeAsync("document_line", low), await _data.IsFreeAsync("document_line", high), await _data.IsFreeAsync("document_line", unclaimed));
        Gate own = new(), source = new();
        _hold.After = (call, ct) => call switch
        {
            nameof(IModuleDocuments.TransitionAsync) => own.HoldAsync(ct),
            nameof(IModuleDocuments.LockSourceAsync) => source.HoldAsync(ct),
            _ => Task.CompletedTask,
        };
        Task<CommandReply> accepting = _data.AcceptAsync(receipt);

        await own.Paused.WaitAsync(Wait, Ct);
        Assert.Equal((false, true, true, true, true), await Free());
        own.Release();
        await source.Paused.WaitAsync(Wait, Ct);
        Assert.Equal((false, false, false, false, true), await Free());
        source.Release();
        Assert.Equal(200, (await accepting.WaitAsync(Wait, Ct)).Status);
    }

    [Fact]
    public async Task R_LED_08_P31_8_a_receipt_waiting_for_the_order_holds_no_line_and_one_waiting_for_the_lower_line_does_not_hold_the_higher()
    {
        (Doc order, Doc receipt, Guid low, Guid high, _) = await ReceiptOfTwoLinesAsync();

        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.SuperuserConnectionString, Ct);
        async Task<Task<CommandReply>> WaitingFor(string table, Guid id, Doc waiting)
        {
            await using NpgsqlCommand hold = new($"BEGIN; SELECT id FROM kernel.{table} WHERE id = '{id}' FOR UPDATE", connection);
            await hold.ExecuteNonQueryAsync(Ct);
            Task<CommandReply> accepting = _data.AcceptAsync(waiting);
            await _host.WaitForLockWaiterAsync(Ct);
            return accepting;
        }

        async Task Release()
        {
            await using NpgsqlCommand commit = new("COMMIT", connection);
            await commit.ExecuteNonQueryAsync(Ct);
        }

        Doc second = await _data.ReceiptAsync(order.Id, (high, "1"), (low, "1"));
        Task<CommandReply> first = await WaitingFor("document", order.Id, receipt);
        Assert.Equal((false, true, true), (await _data.IsFreeAsync("document", receipt.Id), await _data.IsFreeAsync("document_line", low), await _data.IsFreeAsync("document_line", high)));
        await Release();
        Assert.Equal(200, (await first.WaitAsync(Wait, Ct)).Status);

        // The claims and the line numbers both put the higher line first; the lock is asked for in id order all the same.
        Task<CommandReply> other = await WaitingFor("document_line", low, second);
        Assert.Equal((false, true), (await _data.IsFreeAsync("document", order.Id), await _data.IsFreeAsync("document_line", high)));
        await Release();
        Assert.Equal(200, (await other.WaitAsync(Wait, Ct)).Status);
        Assert.Equal(0L, _host.Retries);
    }

    [Fact]
    public async Task R_LED_08_P31_8_two_receipts_of_one_order_run_one_after_the_other_and_the_second_sees_what_the_first_received()
    {
        Doc order = await _data.ReleasedOrderAsync(await _data.ItemAsync(), "10");
        Doc first = await _data.ReceiptAsync(order.Id, (order.Lines[0], "4"));
        Doc second = await _data.ReceiptAsync(order.Id, (order.Lines[0], "6"));

        (CommandReply one, CommandReply two) = await RaceAsync(nameof(IModuleDocuments.LockSourceAsync), () => _data.AcceptAsync(first), () => _data.AcceptAsync(second));

        Assert.Equal((200, 200), (one.Status, two.Status));
        Assert.Equal("Received 4", await _data.StateAsync(order.Id));
        Assert.Equal(10m, await _host.ScalarAsync("SELECT received FROM fixture.order_line_receipt WHERE order_line_id = @id", Ct, ("id", order.Lines[0])));
        Assert.Equal("FIXTURE_ORDER_CREATED FIXTURE_ORDER_RELEASED FIXTURE_ORDER_PARTLY_RECEIVED FIXTURE_ORDER_RECEIVED", await _data.EventsAsync(order.Id));
        Assert.Equal(0L, _host.Retries);
    }

    [Fact]
    public async Task R_LED_08_P31_8_a_receipt_before_the_orders_cancel_keeps_its_effect_and_the_cancel_is_stale()
    {
        Doc order = await _data.ReleasedOrderAsync(await _data.ItemAsync(), "10");
        Doc receipt = await _data.ReceiptAsync(order.Id, (order.Lines[0], "4"));

        (CommandReply accepted, CommandReply cancelled) = await RaceAsync(nameof(IModuleDocuments.LockSourceAsync), () => _data.AcceptAsync(receipt), () => _data.OrderCommandAsync(order, "cancel"));

        Assert.Equal((200, 412, "version_stale"), (accepted.Status, cancelled.Status, cancelled.Code));
        Assert.Equal(("Accepted 2", "PartlyReceived 3"), (await _data.StateAsync(receipt.Id), await _data.StateAsync(order.Id)));
        Assert.Equal(0L, _host.Retries);
    }

    [Fact]
    public async Task R_DOC_01_P31_8_a_receipt_after_the_orders_cancel_is_refused_and_keeps_nothing()
    {
        Doc order = await _data.ReleasedOrderAsync(await _data.ItemAsync(), "10");
        Doc receipt = await _data.ReceiptAsync(order.Id, (order.Lines[0], "4"));

        (CommandReply cancelled, CommandReply accepted) = await RaceAsync(nameof(IModuleDocuments.TransitionAsync), () => _data.OrderCommandAsync(order, "cancel"), () => _data.AcceptAsync(receipt));

        Assert.Equal((200, 422, "R-DOC-01", "transition_not_allowed"), (cancelled.Status, accepted.Status, accepted.RuleId, accepted.Code));
        Assert.Equal(("Draft 1", "Cancelled 3"), (await _data.StateAsync(receipt.Id), await _data.StateAsync(order.Id)));
        Assert.Equal(0L, await _host.CountAsync("fixture.order_line_receipt", Ct));
        Assert.Equal("FIXTURE_RECEIPT_CREATED", await _data.EventsAsync(receipt.Id));
        Assert.Equal(0L, _host.Retries);
    }

    /// <summary>
    /// A Released order of three lines and a Draft receipt that claims two of them, the one with the higher id first. That one has the lower line
    /// number, so a lock in number order, which PostgreSQL takes from the index without an ORDER BY, is not a lock in id order.
    /// </summary>
    private async Task<(Doc Order, Doc Receipt, Guid Low, Guid High, Guid Unclaimed)> ReceiptOfTwoLinesAsync()
    {
        Doc order = await _data.ReleasedOrderNumberedAgainstIdsAsync(await _data.ItemAsync());
        (Guid high, Guid low) = (order.Lines[0], order.Lines[1]);
        return (order, await _data.ReceiptAsync(order.Id, (high, "1"), (low, "1")), low, high, order.Lines[2]);
    }

    /// <summary>Holds the first command after the named call of the contract, starts the second, sees it wait on a lock, and lets both finish.</summary>
    private async Task<(CommandReply First, CommandReply Second)> RaceAsync(string holdAfter, Func<Task<CommandReply>> first, Func<Task<CommandReply>> second)
    {
        Gate gate = new();
        int calls = 0;
        _hold.After = (call, ct) => call == holdAfter && Interlocked.Increment(ref calls) == 1 ? gate.HoldAsync(ct) : Task.CompletedTask;
        Task<CommandReply> held = first();
        await gate.Paused.WaitAsync(Wait, Ct);
        Task<CommandReply> waiting = second();
        await _host.WaitForLockWaiterAsync(Ct);
        Assert.False(held.IsCompleted);
        Assert.False(waiting.IsCompleted);
        gate.Release();
        return (await held.WaitAsync(Wait, Ct), await waiting.WaitAsync(Wait, Ct));
    }
}
