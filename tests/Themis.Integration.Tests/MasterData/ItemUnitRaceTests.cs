using Themis.Integration.Tests.Pipeline;
using static Themis.Integration.Tests.MasterData.LifecycleTestData;

namespace Themis.Integration.Tests.MasterData;

/// <summary>
/// The races of milestone 3 step 2 (P32-11, P32-13, D-86, R-LED-08), each in both orders: ITEM_UNIT.CREATE and an ITEM_COMPANY command that
/// sets a quantity hold the item row FOR SHARE against an ITEM.UPDATE of the base unit (R-MD-06), and an ITEM_COMPANY command that names a
/// default purchase unit holds the item unit row FOR SHARE against an ITEM_UNIT.UPDATE that removes its purpose (R-DOC-01). Each test holds
/// one transaction open through a seam (docs/development/test-seams.md) and checks that the other waits, not only the outcome. The
/// factor guard (R-UOM-01) has no race test: no command makes a line use a unit before milestone 3 step 5.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class ItemUnitRaceTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;
    private LifecycleTestData _data = null!;

    public ItemUnitRaceTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _db.TruncateAsync(Ct);
        _host = await PipelineTestHost.StartAsync(_db);
        _data = new LifecycleTestData(_host, Ct);
    }

    public async ValueTask DisposeAsync()
    {
        _host.ItemUnitSeam.AfterLocks = null;
        _host.ItemUpdateSeam.AfterLocks = null;
        _host.ItemCompanyLifecycleSeam.AfterLocks = null;
        await _host.DisposeAsync();
    }

    [Fact]
    public async Task R_MD_06_P32_11_ITEM_UNIT_CREATE_holds_the_item_and_an_ITEM_UPDATE_of_the_base_unit_waits_and_is_refused()
    {
        (Guid item, _) = await _data.ItemAsync("RACE-IU-A");

        (CommandReply unit, CommandReply update) = await RaceAsync(
            hold => _host.ItemUnitSeam.AfterLocks = (_, ct) => hold(ct),
            () => _data.CreateItemUnitAsync(item, "BOX", "iu-a-create"),
            () => _data.UpdateItemAsync(item, 1, "iu-a-update", baseUnit: "KGM"));

        Assert.True(unit.Status == 200, unit.Body);
        Assert.Equal((422, "R-MD-06", "base_unit_fixed"), (update.Status, update.RuleId, update.Code));
        Assert.Equal("H87", await BaseUnitAsync(item));
    }

    [Fact]
    public async Task R_MD_06_P32_11_an_ITEM_UPDATE_of_the_base_unit_holds_the_item_and_ITEM_UNIT_CREATE_of_the_new_base_unit_waits_and_is_refused()
    {
        (Guid item, _) = await _data.ItemAsync("RACE-IU-B");

        (CommandReply update, CommandReply unit) = await RaceAsync(
            hold => _host.ItemUpdateSeam.AfterLocks = (_, ct) => hold(ct),
            () => _data.UpdateItemAsync(item, 1, "iu-b-update", baseUnit: "KGM"),
            () => _data.CreateItemUnitAsync(item, "KGM", "iu-b-create", "0.012"));

        Assert.True(update.Status == 200, update.Body);
        // The base unit read before the lock was still H87 and would have let the unit through.
        Assert.Equal((400, "unit_code_is_base_unit"), (unit.Status, unit.Code));
        Assert.Equal(0L, await _host.CountAsync("kernel.item_unit", Ct));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R_MD_06_P32_12_an_ITEM_COMPANY_command_that_sets_a_quantity_holds_the_item_and_an_ITEM_UPDATE_of_the_base_unit_waits_and_is_refused(bool create)
    {
        (Guid item, Func<string, Task<CommandReply>> setQuantity) = await QuantitySetterAsync("RACE-Q-A", create);

        (CommandReply quantity, CommandReply update) = await RaceAsync(
            hold => _host.ItemCompanyLifecycleSeam.AfterLocks = (_, _, ct) => hold(ct),
            () => setQuantity("5"),
            () => _data.UpdateItemAsync(item, 1, "q-a-update", baseUnit: "KGM"));

        Assert.True(quantity.Status == 200, quantity.Body);
        Assert.Equal((422, "R-MD-06", "base_unit_fixed"), (update.Status, update.RuleId, update.Code));
        Assert.Equal("H87", await BaseUnitAsync(item));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R_INV_02_R_MD_06_P32_12_an_ITEM_UPDATE_of_the_base_unit_holds_the_item_and_a_quantity_waits_and_is_checked_in_the_new_unit(bool create)
    {
        // The other way round: KGM takes three decimals and H87 none, so a quantity of 1.5 is right only in the unit that is gone.
        (Guid item, Func<string, Task<CommandReply>> setQuantity) = await QuantitySetterAsync("RACE-Q-B", create);
        Assert.Equal(200, (await _data.UpdateItemAsync(item, 1, "q-b-kgm", baseUnit: "KGM")).Status);

        (CommandReply update, CommandReply quantity) = await RaceAsync(
            hold => _host.ItemUpdateSeam.AfterLocks = (_, ct) => hold(ct),
            () => _data.UpdateItemAsync(item, 2, "q-b-update", baseUnit: "H87"),
            () => setQuantity("1.5"));

        Assert.True(update.Status == 200, update.Body);
        Assert.Equal((422, "R-INV-02", "quantity_precision"), (quantity.Status, quantity.RuleId, quantity.Code));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.item_company WHERE reorder_point IS NOT NULL", Ct));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R_DOC_01_P32_13_an_ITEM_COMPANY_command_that_names_the_unit_holds_it_and_the_removal_of_its_purpose_waits_and_is_refused(bool create)
    {
        (Guid unit, Func<Task<CommandReply>> nameDefault) = await DefaultSetterAsync("RACE-D-A", create);

        (CommandReply named, CommandReply removal) = await RaceAsync(
            hold => _host.ItemCompanyLifecycleSeam.AfterLocks = (_, _, ct) => hold(ct),
            nameDefault,
            () => _data.UpdateItemUnitAsync(unit, 1, "d-a-remove", "100", "Sales"));

        Assert.True(named.Status == 200, named.Body);
        Assert.Equal((422, "R-DOC-01", "item_unit_purpose_in_use"), (removal.Status, removal.RuleId, removal.Code));
        await AssertNoDefaultWithoutPurposeAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task P32_13_the_removal_of_the_purpose_holds_the_unit_and_an_ITEM_COMPANY_command_that_names_it_waits_and_is_refused(bool create)
    {
        (Guid unit, Func<Task<CommandReply>> nameDefault) = await DefaultSetterAsync("RACE-D-B", create);

        (CommandReply removal, CommandReply named) = await RaceAsync(
            hold => _host.ItemUnitSeam.AfterLocks = (_, ct) => hold(ct),
            () => _data.UpdateItemUnitAsync(unit, 1, "d-b-remove", "100", "Sales"),
            nameDefault);

        Assert.True(removal.Status == 200, removal.Body);
        Assert.Equal((400, "default_purchase_unit_invalid"), (named.Status, named.Code));
        await AssertNoDefaultWithoutPurposeAsync();
    }

    [Fact]
    public async Task R_MD_05_RR_45_P32_9_the_loser_of_two_creates_of_one_unit_racing_past_the_check_is_422()
    {
        (Guid item, _) = await _data.ItemAsync("RACE-DUP");
        Gate gate = new();
        int holds = 0;
        _host.ItemUnitSeam.AfterLocks = (_, ct) => Interlocked.Exchange(ref holds, 1) == 0 ? gate.HoldAsync(ct) : Task.CompletedTask;

        // Both hold the item row FOR SHARE beside each other; the unique key decides.
        Task<CommandReply> loser = _data.CreateItemUnitAsync(item, "BOX", "dup-loser", "50");
        await gate.Paused.WaitAsync(Wait, Ct);
        CommandReply winner = await _data.CreateItemUnitAsync(item, "BOX", "dup-winner", "100").WaitAsync(Wait, Ct);
        gate.Release();
        CommandReply lost = await loser.WaitAsync(Wait, Ct);

        Assert.True(winner.Status == 200, winner.Body);
        Assert.Equal((422, "R-MD-05", "item_unit_duplicate"), (lost.Status, lost.RuleId, lost.Code));
        Assert.Contains(_host.Logs.Lines, line => line.Message.Contains("ak_item_unit_item_unit_code", StringComparison.Ordinal) && line.Message.Contains("23505", StringComparison.Ordinal));
        Assert.Equal(100m, await _host.ScalarAsync("SELECT factor_to_base FROM kernel.item_unit", Ct));
    }

    /// <summary>Holds the first command at its seam, starts the second, checks that it waits on a lock, and lets both end; no command is retried.</summary>
    private async Task<(CommandReply First, CommandReply Second)> RaceAsync(Action<Func<CancellationToken, Task>> hold, Func<Task<CommandReply>> first, Func<Task<CommandReply>> second)
    {
        Gate gate = new();
        hold(gate.HoldAsync);
        Task<CommandReply> holder = first();
        await gate.Paused.WaitAsync(Wait, Ct);
        Task<CommandReply> waiter = second();
        await _host.WaitForLockWaiterAsync(Ct);
        Assert.False(waiter.IsCompleted);

        gate.Release();
        CommandReply held = await holder.WaitAsync(Wait, Ct);
        CommandReply waited = await waiter.WaitAsync(Wait, Ct);
        Assert.Equal(0L, _host.Retries);
        return (held, waited);
    }

    /// <summary>An item and the command that sets its reorder point: ITEM_COMPANY.CREATE in a second company, or ITEM_COMPANY.UPDATE of its first row.</summary>
    private async Task<(Guid Item, Func<string, Task<CommandReply>> Set)> QuantitySetterAsync(string number, bool create)
    {
        Guid se02 = create ? await _data.SecondCompanyAsync() : Se01;
        (Guid item, Guid row) = await _data.ItemAsync(number);
        return (item, quantity => create
            ? _data.CreateItemCompanyAsync(item, se02, "set-quantity", reorderPoint: quantity)
            : _data.UpdateItemCompanyAsync(row, 1, "set-quantity", reorderPoint: quantity));
    }

    /// <summary>An item unit for Sales and Purchase and the command that names it as the default purchase unit, by CREATE or by UPDATE.</summary>
    private async Task<(Guid Unit, Func<Task<CommandReply>> Name)> DefaultSetterAsync(string number, bool create)
    {
        Guid se02 = create ? await _data.SecondCompanyAsync() : Se01;
        (Guid item, Guid row) = await _data.ItemAsync(number);
        Guid unit = await _data.ItemUnitAsync(item, "BOX", "default-box", "100", "Sales", "Purchase");
        return (unit, () => create
            ? _data.CreateItemCompanyAsync(item, se02, "name-default", defaultPurchaseUnit: "BOX")
            : _data.UpdateItemCompanyAsync(row, 1, "name-default", defaultPurchaseUnit: "BOX"));
    }

    private async Task<string> BaseUnitAsync(Guid item) => (string)(await _host.ScalarAsync("SELECT base_unit FROM kernel.item WHERE id = @id", Ct, ("id", item)))!;

    private async Task AssertNoDefaultWithoutPurposeAsync() =>
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.item_company c JOIN kernel.item_unit u ON u.item_id = c.item_id AND u.unit_code = c.default_purchase_unit WHERE NOT u.for_purchase", Ct));
}
