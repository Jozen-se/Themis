using Themis.Integration.Tests.MasterData;
using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;
using static Themis.Integration.Tests.MasterData.LifecycleTestData;
using static Themis.Integration.Tests.Posting.StatusChangeTestData;

namespace Themis.Integration.Tests.Posting;

/// <summary>
/// The races of STOCK_STATUS_CHANGE (milestone 2 step 10; P10-6, R-LED-08, D-75): it takes the lock classes of an adjustment, so another
/// posting of the item waits on the cost state row and a lifecycle command on the company row. Each test holds one side at an
/// existing seam (docs/development/test-seams.md), proves that the other waits on a lock where the design makes it wait, releases it
/// and checks both outcomes, every invariant and that no command was retried (D-41).
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class StockStatusChangeRaceTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;
    private StatusChangeTestData _data = null!;

    public StockStatusChangeRaceTests(PostgresFixture db)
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
        _host.PostingLockSeam.AfterCompanyLock = null;
        _host.ItemCompanyLifecycleSeam.AfterLocks = null;
        _host.OrganisationLifecycleSeam.AfterLocks = null;
        _host.PostingFailures.AfterLedgerWrites = null;
        await _host.DisposeAsync();
        await _db.TruncateAsync(CancellationToken.None);
    }

    // ---- the cost state and balance rows ---------------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R_LED_08_P10_6_two_status_changes_on_the_same_keys_in_opposite_line_order_and_direction_both_post_without_a_deadlock(bool outFirst)
    {
        (Guid bolt, _) = await _data.StockedItemAsync("RACE-BOLT");
        (Guid nut, _) = await _data.StockedItemAsync("RACE-NUT");
        await _data.PostedAsync("both-open", Move(1, bolt, "5"), Move(2, nut, "5"));
        Guid outward = await _data.DraftAsync("both-out", Move(1, bolt, "2"), Move(2, nut, "2"));
        Guid backward = await _data.DraftAsync("both-back", Back(1, nut, "3"), Back(2, bolt, "3"));

        (CommandReply first, CommandReply second) = await RaceAsync(
            HoldAfterWrites,
            () => _data.PostAsync(outFirst ? outward : backward, "both-1"),
            () => _data.PostAsync(outFirst ? backward : outward, "both-2"));

        Assert.True(first.Status == 200, first.Body);
        Assert.True(second.Status == 200, second.Body);
        Assert.Equal(((6m, 4m), (6m, 4m)), (await _data.OnHandAsync(bolt), await _data.OnHandAsync(nut)));
        await AssertCleanAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R_LED_08_R_INV_03_a_status_change_and_an_adjustment_that_want_the_same_stock_run_one_after_the_other_and_the_second_is_refused(bool statusFirst)
    {
        (Guid item, _) = await _data.StockedItemAsync("RACE-ADJ");
        Guid change = await _data.DraftAsync("adj", Move(1, item, "10"));
        Guid use = await _data.Adjustments.DraftAsync("race-adj-use", [ReversalTestData.Line(1, item, "-10")]);
        Task<CommandReply> Change() => _data.PostAsync(change, "adj");
        Task<CommandReply> Use() => _data.MasterData.PostAsync(use, "race-adj-post");

        (CommandReply won, CommandReply lost) = await RaceAsync(HoldAfterWrites, statusFirst ? Change : Use, statusFirst ? Use : Change);

        Assert.True(won.Status == 200, won.Body);
        Assert.Equal((422, "R-INV-03", "stock_insufficient"), (lost.Status, lost.RuleId, lost.Code));
        Assert.Equal(statusFirst ? (0m, 10m) : (0m, 0m), await _data.OnHandAsync(item));
        await AssertCleanAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R_LED_08_R_INV_03_a_status_change_and_the_reversal_of_the_adjustment_that_brought_the_stock_run_one_after_the_other_and_the_second_is_refused(bool statusFirst)
    {
        (Guid item, _) = await _data.MasterData.ItemAsync("RACE-REV");
        Guid adjustment = await _data.Adjustments.PostedAsync("race-rev", ReversalTestData.Line(1, item, "10", "2.00"));
        Guid change = await _data.DraftAsync("rev", Move(1, item, "10"));
        Task<CommandReply> Change() => _data.PostAsync(change, "rev");
        Task<CommandReply> Reverse() => _data.Adjustments.ReverseAsync(adjustment, "race-rev");

        (CommandReply won, CommandReply lost) = await RaceAsync(HoldAfterWrites, statusFirst ? Change : Reverse, statusFirst ? Reverse : Change);

        Assert.True(won.Status == 200, won.Body);
        Assert.Equal((422, "R-INV-03", "stock_insufficient"), (lost.Status, lost.RuleId, lost.Code));
        Assert.Equal(statusFirst ? (0m, 10m) : (0m, 0m), await _data.OnHandAsync(item));
        await AssertCleanAsync();
    }

    // ---- the document row ------------------------------------------------------------------------------------------

    /// <summary>
    /// The state machine reads the committed status before lock class 1 (as for the adjustment), so neither side can wait for the other:
    /// while POST is held the document is a Draft to REVERSE, and while REVERSE is held it is Posted to a second POST. Both are refused at once.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R_DOC_01_R_LED_08_POST_and_REVERSE_of_the_same_status_change_while_the_other_is_held_the_second_is_refused_at_once_and_nothing_is_written_twice(bool postFirst)
    {
        (Guid item, _) = await _data.StockedItemAsync("RACE-DOC");
        Guid id = postFirst ? await _data.DraftAsync("doc", Move(1, item, "4")) : await _data.PostedAsync("doc", Move(1, item, "4"));
        Gate gate = HoldAfterWrites();

        Task<CommandReply> held = postFirst ? _data.PostAsync(id, "doc-held") : _data.ReverseAsync(id, "doc-held");
        await gate.Paused.WaitAsync(Wait, Ct);
        CommandReply refused = await (postFirst ? _data.ReverseAsync(id, "doc-second", version: 1) : _data.PostAsync(id, "doc-second", version: 2)).WaitAsync(Wait, Ct);
        Assert.False(held.IsCompleted);
        gate.Release();
        CommandReply won = await held.WaitAsync(Wait, Ct);

        Assert.True(won.Status == 200, won.Body);
        Assert.Equal((422, "R-DOC-01", "transition_not_allowed"), (refused.Status, refused.RuleId, refused.Code));
        Assert.Equal(postFirst ? 2 : 4, (await _data.EntriesAsync(id)).Count);
        await AssertCleanAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R_LED_08_R_API_02_a_second_POST_or_REVERSE_of_the_same_status_change_waits_on_its_row_and_is_then_412(bool post)
    {
        (Guid item, _) = await _data.StockedItemAsync("RACE-TWICE");
        Guid id = post ? await _data.DraftAsync("twice", Move(1, item, "4")) : await _data.PostedAsync("twice", Move(1, item, "4"));
        Task<CommandReply> Run(string key) => post ? _data.PostAsync(id, key) : _data.ReverseAsync(id, key);

        (CommandReply won, CommandReply lost) = await RaceAsync(HoldAfterWrites, () => Run("twice-1"), () => Run("twice-2"));

        Assert.True(won.Status == 200, won.Body);
        Assert.Equal((412, "version_stale"), (lost.Status, lost.Code));
        Assert.Equal(post ? 2 : 4, (await _data.EntriesAsync(id)).Count);
        await AssertCleanAsync();
    }

    // ---- the company row -------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("item", true)]
    [InlineData("item", false)]
    [InlineData("warehouse", true)]
    [InlineData("warehouse", false)]
    public async Task RR_67_P7_1_P10_4_POST_against_ITEM_COMPANY_BLOCK_or_WAREHOUSE_BLOCK_posts_before_the_block_or_is_refused_after_it(string what, bool postFirst)
    {
        Guid warehouse = await _data.MasterData.WarehouseAsync("W2");
        (Guid item, Guid row) = await _data.StockedItemAsync("RACE-BLOCK", warehouse: warehouse);
        Guid id = await _data.DraftAsync("block", Move(1, item, "4", warehouse: warehouse));
        Task<CommandReply> Post() => _data.PostAsync(id, "block");
        Task<CommandReply> Block() => what == "item" ? _data.MasterData.ItemCompanyAsync(row, "block", 1, "race-block", "Quality hold") : _data.MasterData.WarehouseCommandAsync(warehouse, "block", 1, "race-block", "Stocktake");

        (CommandReply first, CommandReply second) = await RaceAsync(postFirst ? HoldAfterCompanyLock : HoldLifecycle, postFirst ? Post : Block, postFirst ? Block : Post);

        Assert.True(first.Status == 200, first.Body);
        if (postFirst)
        {
            Assert.True(second.Status == 200, second.Body);
            Assert.Equal(2, (await _data.EntriesAsync(id)).Count);
        }
        else
        {
            await _data.AssertRefusedAsync(second, id, "R-DOC-01", what == "item" ? "item_not_active" : "warehouse_not_active", line: 1);
        }

        await AssertCleanAsync();
    }

    /// <summary>
    /// COMPANY.DEACTIVATE is refused with stock or a Draft in the company, so when it comes first the draft is created while it is
    /// held, after its guards ran, as in the adjustment's race test, and names an item without stock: the company status decides first.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task P7_7_P10_4_R_DOC_01_POST_against_COMPANY_DEACTIVATE_the_deactivation_sees_the_stock_or_the_posting_is_refused_with_company_not_active(bool postFirst)
    {
        Guid item;
        Guid id;
        CommandReply first;
        CommandReply second;
        if (postFirst)
        {
            (item, _) = await _data.StockedItemAsync("RACE-COMPANY");
            id = await _data.DraftAsync("company", Move(1, item, "4"));
            (first, second) = await RaceAsync(HoldAfterCompanyLock, () => _data.PostAsync(id, "company"), () => _data.MasterData.CompanyCommandAsync(Se01, "deactivate", 1, "race-company"));
            Assert.Equal((422, "R-DOC-01", "stock_on_hand"), (second.Status, second.RuleId, second.Code));
            Assert.Equal((6m, 4m), await _data.OnHandAsync(item));
        }
        else
        {
            (item, _) = await _data.MasterData.ItemAsync("RACE-COMPANY");
            id = Guid.Empty;
            (first, second) = await RaceAsync(HoldLifecycle, () => _data.MasterData.CompanyCommandAsync(Se01, "deactivate", 1, "race-company"), async () =>
            {
                id = await _data.DraftAsync("company", Move(1, item, "4"));
                return await _data.PostAsync(id, "company");
            });
            await _data.AssertRefusedAsync(second, id, "R-DOC-01", "company_not_active");
        }

        Assert.True(first.Status == 200, first.Body);
        await AssertCleanAsync();
    }

    /// <summary>
    /// A posted status change can be reversed after its stock has left, so a deactivation can come first; the stock the reversal needs is
    /// then gone too, and the status of the warehouse or the company decides before it. A reversal that comes first has stock to move
    /// back, which refuses the deactivation: the stock never leaves its warehouse (R-INV-08).
    /// </summary>
    [Theory]
    [InlineData("warehouse", true)]
    [InlineData("warehouse", false)]
    [InlineData("company", true)]
    [InlineData("company", false)]
    public async Task RR_149_R_LED_08_P7_2_P7_7_REVERSE_of_a_status_change_against_WAREHOUSE_or_COMPANY_DEACTIVATE_the_second_waits_and_is_refused(string what, bool reversalFirst)
    {
        Guid warehouse = await _data.MasterData.WarehouseAsync("W2");
        (Guid item, _) = await _data.StockedItemAsync("RACE-ORG", warehouse: warehouse);
        Guid id = await _data.PostedAsync("org", Move(1, item, "10", warehouse: warehouse));
        if (!reversalFirst)
        {
            await _data.Adjustments.PostedAsync("org-out", ReversalTestData.Line(1, item, "-10", warehouse: warehouse, stockStatus: "Blocked"));
        }

        Task<CommandReply> Reverse() => _data.ReverseAsync(id, "org");
        Task<CommandReply> Deactivate() => what == "company" ? _data.MasterData.CompanyCommandAsync(Se01, "deactivate", 1, "org-deactivate") : _data.MasterData.WarehouseCommandAsync(warehouse, "deactivate", 1, "org-deactivate");

        (CommandReply first, CommandReply second) = await RaceAsync(reversalFirst ? HoldAfterCompanyLock : HoldLifecycle, reversalFirst ? Reverse : Deactivate, reversalFirst ? Deactivate : Reverse);

        Assert.True(first.Status == 200, first.Body);
        if (reversalFirst)
        {
            Assert.Equal((422, "R-DOC-01", "stock_on_hand"), (second.Status, second.RuleId, second.Code));
        }
        else if (what == "company")
        {
            await _data.AssertRefusedAsync(second, id, "R-DOC-01", "company_not_active");
        }
        else
        {
            await _data.AssertRefusedAsync(second, id, "R-DOC-01", "warehouse_not_active", line: 1);
        }

        await AssertCleanAsync();
    }

    // ---- P10-13 ----------------------------------------------------------------------------------------------------

    /// <summary>
    /// CREATE inserts a document that references its company, and that foreign key takes the company row FOR KEY SHARE, which a
    /// deactivation's FOR UPDATE waits for and holds off. A draft that comes first is therefore seen by the deactivation's guard, which
    /// refuses. A draft that comes second commits after the deactivation, because its own checks are plain reads (P10-3), and POST refuses it.
    /// </summary>
    [Theory]
    [InlineData("item", true)]
    [InlineData("item", false)]
    [InlineData("warehouse", true)]
    [InlineData("warehouse", false)]
    public async Task P10_13_P7_5_R_DOC_01_a_draft_against_the_deactivation_of_its_item_or_warehouse_holds_it_off_or_is_refused_on_POST(string what, bool draftFirst)
    {
        Guid warehouse = await _data.MasterData.WarehouseAsync("W2");
        (Guid item, Guid row) = await _data.MasterData.ItemAsync("RACE-DRAFT");
        Task<CommandReply> Create() => _data.CreateAsync("draft", [Move(1, item, "4", warehouse: warehouse)]);
        Task<CommandReply> Deactivate() => what == "item" ? _data.MasterData.ItemCompanyAsync(row, "deactivate", 1, "race-draft") : _data.MasterData.WarehouseCommandAsync(warehouse, "deactivate", 1, "race-draft");

        if (!draftFirst)
        {
            (CommandReply deactivated, CommandReply late) = await RaceAsync(HoldLifecycle, Deactivate, Create);
            Assert.True(deactivated.Status == 200, deactivated.Body);
            Guid id = Id(late);
            await _data.AssertRefusedAsync(await _data.PostAsync(id, "draft"), id, "R-DOC-01", what == "item" ? "item_not_active" : "warehouse_not_active", line: 1);
            await AssertCleanAsync();
            return;
        }

        // CREATE has no seam: it has written its document row and is held at its first line by a table lock that readers pass.
        await using HeldStatus held = await LifecycleTestData.HoldAsync(_db, "LOCK TABLE kernel.document_line IN EXCLUSIVE MODE", Ct);
        Task<CommandReply> creating = Create();
        await _host.WaitForLockWaiterAsync(Ct);
        Task<CommandReply> deactivating = Deactivate();
        await WaitForLockWaitersAsync(2);
        Assert.False(creating.IsCompleted);
        Assert.False(deactivating.IsCompleted);
        await held.CommitAsync(Ct);

        Assert.Equal(200, (await creating.WaitAsync(Wait, Ct)).Status);
        CommandReply refused = await deactivating.WaitAsync(Wait, Ct);
        Assert.Equal((422, "R-DOC-01", "open_documents"), (refused.Status, refused.RuleId, refused.Code));
        await AssertCleanAsync();
    }

    // ---- helpers ---------------------------------------------------------------------------------------------------

    /// <summary>Runs the first command into the seam <paramref name="hold"/> sets, starts the second, proves that it waits on a lock, and lets both finish.</summary>
    private async Task<(CommandReply First, CommandReply Second)> RaceAsync(Func<Gate> hold, Func<Task<CommandReply>> first, Func<Task<CommandReply>> second)
    {
        Gate gate = hold();
        Task<CommandReply> held = first();
        await gate.Paused.WaitAsync(Wait, Ct);
        Task<CommandReply> waiting = second();
        await _host.WaitForLockWaiterAsync(Ct);
        Assert.False(held.IsCompleted);
        Assert.False(waiting.IsCompleted);

        gate.Release();
        return (await held.WaitAsync(Wait, Ct), await waiting.WaitAsync(Wait, Ct));
    }

    private async Task WaitForLockWaitersAsync(long count)
    {
        for (int attempt = 0; attempt < 600; attempt++)
        {
            if ((long)(await _host.ScalarAsync("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'", Ct))! >= count)
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(25), Ct);
        }

        Assert.Fail($"Fewer than {count} backends waited on a lock within 15 seconds.");
    }

    private Gate HoldAfterWrites()
    {
        Gate gate = new();
        _host.PostingFailures.AfterLedgerWrites = (_, _, ct) => gate.HoldAsync(ct);
        return gate;
    }

    private Gate HoldAfterCompanyLock()
    {
        Gate gate = new();
        _host.PostingLockSeam.AfterCompanyLock = (_, _, ct) => gate.HoldAsync(ct);
        return gate;
    }

    private Gate HoldLifecycle()
    {
        Gate gate = new();
        _host.ItemCompanyLifecycleSeam.AfterLocks = (_, _, ct) => gate.HoldAsync(ct);
        _host.OrganisationLifecycleSeam.AfterLocks = (_, _, _, ct) => gate.HoldAsync(ct);
        return gate;
    }

    private async Task AssertCleanAsync()
    {
        await _data.AssertInvariantsAsync();
        Assert.Equal(0L, _host.Retries);
    }
}
