using Themis.Integration.Tests.MasterData;
using Themis.Integration.Tests.Pipeline;
using static Themis.Integration.Tests.MasterData.LifecycleTestData;

namespace Themis.Integration.Tests.Documents;

/// <summary>
/// The races on one unbound attachment (milestone 3 step 4; R-ATT-01, D-89): two lot commands name it, the first holds its row at the bind
/// seam (docs/development/test-seams.md), and the second waits for it there and is refused, or binds it when the first one fails.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class AttachmentRaceTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;
    private AttachmentTestData _attachments = null!;
    private LotTestData _lots = null!;

    public AttachmentRaceTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _db.TruncateAsync(Ct);
        _host = await PipelineTestHost.StartAsync(_db);
        _attachments = new AttachmentTestData(_host, Ct);
        _lots = new LotTestData(_host, Ct);
    }

    public async ValueTask DisposeAsync()
    {
        _host.AttachmentBindSeam.AfterBind = null;
        await _host.DisposeAsync();
        await _db.TruncateAsync(CancellationToken.None);
    }

    [Fact]
    public async Task R_ATT_01_D_89_of_two_LOT_CREATE_that_name_one_attachment_the_second_waits_for_the_first_and_is_422_and_leaves_no_lot()
    {
        Guid item = await _lots.ItemAsync("RACE-AT1");
        Guid attachment = await _attachments.AttachmentAsync("race-1");

        (CommandReply first, CommandReply second) = await RaceAsync(
            () => _attachments.CreateLotAsync(item, "L-1", attachment, "race-1a"), () => _attachments.CreateLotAsync(item, "L-2", attachment, "race-1b"));

        await AssertFirstHasItAsync(attachment, first, second);
        Assert.Equal(1L, await _host.CountAsync("kernel.lot", Ct));
    }

    [Fact]
    public async Task R_ATT_01_D_89_a_LOT_UPDATE_waits_for_a_LOT_CREATE_that_has_bound_its_attachment_and_is_422_and_changes_nothing()
    {
        Guid item = await _lots.ItemAsync("RACE-AT2");
        Guid attachment = await _attachments.AttachmentAsync("race-2");
        Guid lot = await _lots.LotAsync(item, "L-1");

        (CommandReply first, CommandReply second) = await RaceAsync(
            () => _attachments.CreateLotAsync(item, "L-2", attachment, "race-2a"), () => _attachments.UpdateLotAsync(lot, 1, attachment, "race-2b"));

        await AssertFirstHasItAsync(attachment, first, second);
        Assert.Equal("1|", await _host.ScalarAsync("SELECT version || '|' || coalesce(certificate_attachment_id::text, '') FROM kernel.lot WHERE id = @id", Ct, ("id", lot)));
    }

    [Fact]
    public async Task R_ATT_01_D_89_a_LOT_CREATE_waits_for_a_LOT_UPDATE_that_has_bound_its_attachment_and_is_422_and_leaves_no_lot()
    {
        Guid item = await _lots.ItemAsync("RACE-AT3");
        Guid attachment = await _attachments.AttachmentAsync("race-3");
        Guid lot = await _lots.LotAsync(item, "L-1");

        (CommandReply first, CommandReply second) = await RaceAsync(
            () => _attachments.UpdateLotAsync(lot, 1, attachment, "race-3a"), () => _attachments.CreateLotAsync(item, "L-2", attachment, "race-3b"));

        await AssertFirstHasItAsync(attachment, first, second);
        Assert.Equal(1L, await _host.CountAsync("kernel.lot", Ct));
    }

    [Fact]
    public async Task R_ATT_01_D_89_when_the_first_command_fails_after_its_bind_the_waiting_one_binds_the_attachment()
    {
        Guid item = await _lots.ItemAsync("RACE-AT4");
        Guid attachment = await _attachments.AttachmentAsync("race-4");

        (CommandReply first, CommandReply second) = await RaceAsync(
            () => _attachments.CreateLotAsync(item, "L-1", attachment, "race-4a"), () => _attachments.CreateLotAsync(item, "L-2", attachment, "race-4b"), failFirst: true);

        Assert.Equal((500, 200), (first.Status, second.Status));
        Assert.Equal(second.Json!["id"]!.GetValue<Guid>(), await OwnerAsync(attachment));
        Assert.Equal((1L, 1L), (await _host.CountAsync("kernel.lot", Ct), await BoundEventsAsync(attachment)));
    }

    /// <summary>Holds the first command right after its bind, proves that the second waits on a lock, and lets the first go on.</summary>
    private async Task<(CommandReply First, CommandReply Second)> RaceAsync(Func<Task<CommandReply>> first, Func<Task<CommandReply>> second, bool failFirst = false)
    {
        Gate gate = new();
        _host.AttachmentBindSeam.AfterBind = async (_, _, ct) =>
        {
            _host.AttachmentBindSeam.AfterBind = null;
            await gate.HoldAsync(ct);
            if (failFirst)
            {
                throw new InvalidOperationException("The test fails the command after its bind.");
            }
        };
        Task<CommandReply> holder = first();
        await gate.Paused.WaitAsync(Wait, Ct);
        Task<CommandReply> waiter = second();
        await _host.WaitForLockWaiterAsync(waiter, "the attachment row of the bind", Ct);
        Assert.False(holder.IsCompleted);
        gate.Release();
        return (await holder.WaitAsync(Wait, Ct), await waiter.WaitAsync(Wait, Ct));
    }

    private async Task AssertFirstHasItAsync(Guid attachment, CommandReply first, CommandReply second)
    {
        Assert.True(first.Status == 200, first.Body);
        Assert.Equal((422, "R-ATT-01", "certificate_attachment_bound"), (second.Status, second.RuleId, second.Code));
        Assert.Equal(first.Json!["id"]!.GetValue<Guid>(), await OwnerAsync(attachment));
        Assert.Equal((1L, 0L), (await BoundEventsAsync(attachment), _host.Retries));
    }

    private async Task<Guid> OwnerAsync(Guid attachment) => (Guid)(await _host.ScalarAsync("SELECT owner_id FROM kernel.attachment WHERE id = @id", Ct, ("id", attachment)))!;

    private async Task<long> BoundEventsAsync(Guid attachment) => (long)(await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE event_type = 'ATTACHMENT_BOUND' AND aggregate_id = @id", Ct, ("id", attachment)))!;
}
