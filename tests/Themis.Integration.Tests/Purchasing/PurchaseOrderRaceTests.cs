using Themis.Integration.Tests.MasterData;
using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Documents;

namespace Themis.Integration.Tests.Purchasing;

/// <summary>
/// The locks of the purchase order commands (milestone 3 step 5, release 5-2; D-90, R-LED-08, RR-67), both ways round: CREATE against the change of
/// the supplier role and of the company it read, and two UPDATEs of one draft. Each test fails when the handler does not take the lock.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class PurchaseOrderRaceTests : PurchaseOrderTestBase, IClassFixture<SeededDatabase>
{
    public PurchaseOrderRaceTests(PostgresFixture server, SeededDatabase database)
        : base(server, database)
    {
    }

    [Fact]
    public async Task R_LED_08_D_90_PARTY_ROLE_BLOCK_waits_until_the_CREATE_that_read_the_role_ends()
    {
        LifecycleTestData.Gate gate = HoldAfter(nameof(IModuleDocuments.CreateAsync));
        Task<CommandReply> creating = Data.CreateAsync(Data.Body());
        await ReachedAsync(gate, creating);
        Task<CommandReply> blocking = BlockAsync();
        await Data.Host.WaitForLockWaiterAsync(blocking, "The row lock of the supplier role", Ct);
        gate.Release();

        PurchaseOrderTestData.Ok(await creating);
        PurchaseOrderTestData.Ok(await blocking);
        Assert.Equal(0L, Data.Host.Retries);
    }

    [Fact]
    public async Task RR_67_R_DOC_01_D_90_a_CREATE_that_waited_for_PARTY_ROLE_BLOCK_sees_the_role_Blocked()
    {
        LifecycleTestData.Gate gate = new();
        Data.Host.PartyDetailSeam.AfterWrites = (_, cancellationToken) => gate.HoldAsync(cancellationToken);
        Task<CommandReply> blocking = BlockAsync();
        await ReachedAsync(gate, blocking);
        Task<CommandReply> creating = Data.CreateAsync(Data.Body());
        await Data.Host.WaitForLockWaiterAsync(creating, "The row lock of the supplier role", Ct);
        gate.Release();

        PurchaseOrderTestData.Ok(await blocking);
        Assert.Equal((422, "R-DOC-01", "party_role_not_active"), ((await creating).Status, (await creating).RuleId, (await creating).Code));
        Assert.Equal(0L, Data.Host.Retries);
    }

    [Fact]
    public async Task R_LED_08_D_90_COMPANY_DEACTIVATE_waits_until_the_CREATE_that_read_the_company_ends_and_finds_its_Draft()
    {
        (Guid company, Dictionary<string, object?> body) = await SecondCompanyAsync();
        LifecycleTestData.Gate gate = HoldAfter(nameof(IModuleDocuments.LockPartyRoleAsync));
        Task<CommandReply> creating = Data.CreateAsync(body);
        await ReachedAsync(gate, creating);
        Task<CommandReply> deactivating = DeactivateAsync(company);
        await Data.Host.WaitForLockWaiterAsync(deactivating, "The row lock of the company", Ct);
        gate.Release();

        PurchaseOrderTestData.Ok(await creating);
        Assert.Equal((422, "R-DOC-01"), ((await deactivating).Status, (await deactivating).RuleId));
        Assert.Equal("Active", await Data.Lifecycle.StatusAsync("company", company));
        Assert.Equal(0L, Data.Host.Retries);
    }

    /// <summary>The order that is being created is seen only by a guard that reads after the lock its CREATE holds (S5-9).</summary>
    [Theory]
    [InlineData("PARTY_ROLE.DEACTIVATE")]
    [InlineData("ITEM_COMPANY.DEACTIVATE")]
    [InlineData("WAREHOUSE.DEACTIVATE")]
    public async Task RR_67_R_DOC_01_S5_9_D_90_a_DEACTIVATE_waits_until_the_CREATE_ends_and_finds_its_Draft(string command)
    {
        Guid warehouse = await Data.Lifecycle.WarehouseAsync($"C{Guid.NewGuid():N}"[..12].ToUpperInvariant());
        Guid row = (Guid)(await Data.ScalarAsync("SELECT id FROM kernel.item_company WHERE item_id = @item", ("item", Data.Item)))!;
        LifecycleTestData.Gate gate = HoldAfter(nameof(IModuleDocuments.CreateAsync));
        Task<CommandReply> creating = Data.CreateAsync(Data.Body(Data.Line().With("warehouseId", warehouse)));
        await ReachedAsync(gate, creating);
        Task<CommandReply> deactivating = command switch
        {
            "PARTY_ROLE.DEACTIVATE" => PartyRoleBodies.CommandAsync(Data.Host, Data.Role, "deactivate", 1, PurchaseOrderTestData.NewKey(), Ct),
            "ITEM_COMPANY.DEACTIVATE" => Data.Lifecycle.ItemCompanyAsync(row, "deactivate", 1, PurchaseOrderTestData.NewKey()),
            _ => Data.Lifecycle.WarehouseCommandAsync(warehouse, "deactivate", 1, PurchaseOrderTestData.NewKey()),
        };
        await Data.Host.WaitForLockWaiterAsync(deactivating, $"The row lock that {command} needs", Ct);
        gate.Release();

        PurchaseOrderTestData.Ok(await creating);
        Assert.Equal((422, "R-DOC-01", "open_documents"), ((await deactivating).Status, (await deactivating).RuleId, (await deactivating).Code));
        Assert.Equal(0L, Data.Host.Retries);
    }

    [Fact]
    public async Task RR_67_R_DOC_01_S5_9_D_90_a_CREATE_that_waited_for_PARTY_ROLE_DEACTIVATE_sees_the_role_Inactive()
    {
        LifecycleTestData.Gate gate = new();
        Data.Host.PartyDetailSeam.AfterWrites = (_, cancellationToken) => gate.HoldAsync(cancellationToken);
        Task<CommandReply> deactivating = PartyRoleBodies.CommandAsync(Data.Host, Data.Role, "deactivate", 1, PurchaseOrderTestData.NewKey(), Ct);
        await ReachedAsync(gate, deactivating);
        Task<CommandReply> creating = Data.CreateAsync(Data.Body());
        await Data.Host.WaitForLockWaiterAsync(creating, "The row lock of the supplier role", Ct);
        gate.Release();

        PurchaseOrderTestData.Ok(await deactivating);
        Assert.Equal((422, "R-DOC-01", "party_role_not_active"), ((await creating).Status, (await creating).RuleId, (await creating).Code));
        Assert.Equal(0L, Data.Host.Retries);
    }

    [Fact]
    public async Task RR_67_R_DOC_01_D_90_a_CREATE_that_waited_for_COMPANY_DEACTIVATE_sees_the_company_Inactive()
    {
        (Guid company, Dictionary<string, object?> body) = await SecondCompanyAsync();
        LifecycleTestData.Gate gate = new();
        Data.Host.OrganisationLifecycleSeam.AfterLocks = (_, _, _, cancellationToken) => gate.HoldAsync(cancellationToken);
        Task<CommandReply> deactivating = DeactivateAsync(company);
        await ReachedAsync(gate, deactivating);
        Task<CommandReply> creating = Data.CreateAsync(body);
        await Data.Host.WaitForLockWaiterAsync(creating, "The row lock of the company", Ct);
        gate.Release();

        PurchaseOrderTestData.Ok(await deactivating);
        Assert.Equal((422, "R-DOC-01", "company_not_active"), ((await creating).Status, (await creating).RuleId, (await creating).Code));
        Assert.Equal(0L, Data.Host.Retries);
    }

    [Fact]
    public async Task R_API_02_D_90_of_two_UPDATEs_of_one_version_the_second_waits_at_the_order_and_is_stale()
    {
        Guid id = PurchaseOrderTestData.Id(await Data.CreateAsync(Data.Body()));
        LifecycleTestData.Gate gate = HoldAfter(nameof(IModuleDocuments.LockOwnAsync));
        Task<CommandReply> first = Data.UpdateAsync(id, 1, Data.Change(Data.Line(quantity: "11")));
        await ReachedAsync(gate, first);
        Data.Hold.After = null;
        Task<CommandReply> second = Data.UpdateAsync(id, 1, Data.Change(Data.Line(quantity: "12")));
        await Data.Host.WaitForLockWaiterAsync(second, "The row lock of the order", Ct);
        gate.Release();

        Assert.Equal("11", PurchaseOrderTestData.Ok(await first)["lines"]![0]!["quantity"]!.GetValue<string>());
        Assert.Equal((412, "R-API-02", "version_stale"), ((await second).Status, (await second).RuleId, (await second).Code));
        Assert.Equal(0L, Data.Host.Retries);
    }

    private LifecycleTestData.Gate HoldAfter(string call)
    {
        LifecycleTestData.Gate gate = new();
        Data.Hold.After = (returned, cancellationToken) => returned == call ? gate.HoldAsync(cancellationToken) : Task.CompletedTask;
        return gate;
    }

    private Task<CommandReply> BlockAsync() => PartyRoleBodies.CommandAsync(Data.Host, Data.Role, "block", 1, PurchaseOrderTestData.NewKey(), Ct);

    private async Task<CommandReply> DeactivateAsync(Guid company) => await Data.Lifecycle.CompanyCommandAsync(company, "deactivate", await Data.Lifecycle.VersionAsync("company", company), PurchaseOrderTestData.NewKey());

    /// <summary>A company without any document, which COMPANY.DEACTIVATE therefore accepts, and the body of an order there without lines.</summary>
    private async Task<(Guid Company, Dictionary<string, object?> Body)> SecondCompanyAsync()
    {
        Guid company = await Data.Access.CreateUpdatableCompanyAsync("Europe/Stockholm");
        await Data.SeriesAsync(company);
        await Data.Access.AssignAsync(Data.BuyerId, Data.BuyerRole, company: company);
        (_, Guid role) = await Data.SupplierAsync(company);
        Dictionary<string, object?> body = Data.Body().With("companyId", company).With("supplierRoleId", role).With("warehouseId", null);
        body["lines"] = Array.Empty<object>();
        return (company, body);
    }

    private static async Task ReachedAsync(LifecycleTestData.Gate gate, Task<CommandReply> running)
    {
        await Task.WhenAny(gate.Paused, running).WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.True(gate.Paused.IsCompleted, running.IsCompleted ? (await running).Body : "The command did not reach the pause.");
    }
}
