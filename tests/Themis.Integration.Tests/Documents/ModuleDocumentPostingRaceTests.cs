using Npgsql;
using Themis.Integration.Tests.MasterData;
using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Documents;

namespace Themis.Integration.Tests.Documents;

/// <summary>
/// The locks of a post of a module's document (milestone 3 step 6, release 6-1; S6-5, R-LED-08, D-91): two posts from one source, two posts of one party
/// role, a post against a change of the role's status in both orders, and the company row that a post takes a second time behind a command that waits for it.
/// No pair needs a retry.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class ModuleDocumentPostingRaceTests : PurchaseDocumentTestBase, IClassFixture<ModuleDocumentsDatabase>
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private GoodsReceiptTestData _goods = null!;

    public ModuleDocumentPostingRaceTests(ModuleDocumentsDatabase db)
        : base(db)
    {
    }

    private protected override async Task SetupAsync()
    {
        _goods = new GoodsReceiptTestData(Host, Ct);
        await _goods.SetupAsync();
    }

    [Theory]
    [InlineData("60", "40", 200, null, "Received 4: Closed 0 4")]
    [InlineData("60", "41", 422, "over_received", "PartlyReceived 3: Open 40 3")]
    public async Task R_LED_08_S6_5_two_receipts_of_one_purchase_line_posted_at_the_same_time_count_each_other(string first, string second, int status, string? code, string state)
    {
        Doc purchase = await _goods.PurchaseAsync(Data.Role, [new(Data.Item, "100", "10")]);
        Doc held = await _goods.ReceiptAsync(purchase.Id, new ReceiptLineBody(purchase.Lines[0], first));
        Doc waiting = await _goods.ReceiptAsync(purchase.Id, new ReceiptLineBody(purchase.Lines[0], second));

        (CommandReply one, CommandReply other) = await HeldAfterAsync(nameof(IModuleDocuments.LockSourceAsync), () => _goods.PostAsync(held), () => _goods.PostAsync(waiting), "The lock of the source");

        Assert.True(one.Status == 200, one.Body);
        Assert.Equal((status, code), (other.Status, other.Code));
        Assert.Equal(state, await _goods.StateAsync(purchase.Id));
        Assert.Equal(0L, Host.Retries);
        await _goods.AssertInvariantsAsync();
    }

    /// <summary>The Exclusive mode of the party role lock: what a post reads of the role's other documents after it, no other post of the role is changing.</summary>
    [Fact]
    public async Task R_LED_08_S6_5_two_posts_of_one_supplier_from_two_purchases_wait_for_each_other_at_the_party_role()
    {
        Doc[] receipts = [await DraftAsync(), await DraftAsync()];

        (CommandReply one, CommandReply other) = await HeldAfterAsync(nameof(IModuleDocuments.LockPartyRoleAsync), () => _goods.PostAsync(receipts[0]), () => _goods.PostAsync(receipts[1]), "The exclusive lock of the party role");

        Assert.Equal(("FGR-0001", "FGR-0002"), (Doc.Of(one).Number, Doc.Of(other).Number));
        Assert.Equal(0L, Host.Retries);
    }

    /// <summary>The mode is no stronger than it must be: the foreign keys of the documents and ledger rows of the role take KEY SHARE, which passes it.</summary>
    [Fact]
    public async Task R_LED_08_S6_5_a_new_document_of_the_supplier_does_not_wait_for_a_post_that_holds_the_party_role()
    {
        Doc receipt = await DraftAsync();
        LifecycleTestData.Gate gate = HoldFirst(nameof(IModuleDocuments.LockPartyRoleAsync));

        Task<CommandReply> posting = _goods.PostAsync(receipt);
        await ReachedAsync(gate, posting);
        await _goods.PurchaseAsync(Data.Role, [new(Data.Item, "1", "10")]).WaitAsync(Wait, Ct);
        Assert.False(posting.IsCompleted);
        gate.Release();

        Assert.True((await posting).Status == 200, (await posting).Body);
        Assert.Equal(0L, Host.Retries);
    }

    [Fact]
    public async Task R_LED_08_S6_5_a_change_of_the_party_roles_status_waits_for_the_post_that_read_it()
    {
        Doc receipt = await DraftAsync();
        LifecycleTestData.Gate gate = HoldFirst(nameof(IModuleDocuments.LockPartyRoleAsync));

        Task<CommandReply> posting = _goods.PostAsync(receipt);
        await ReachedAsync(gate, posting);
        // Raw: PARTY_ROLE.DEACTIVATE refuses while the supplier has an open document, as this receipt and its purchase are.
        Task<object?> deactivating = _goods.RawAsync("UPDATE kernel.party_role SET status = 'Inactive' WHERE id = @id", ("id", Data.Role));
        await Host.WaitForLockWaiterAsync(Ct);
        Assert.False(deactivating.IsCompleted);
        gate.Release();

        Assert.True((await posting).Status == 200, (await posting).Body);
        await deactivating;
        Assert.Equal(0L, Host.Retries);
    }

    [Fact]
    public async Task RR_67_S6_6_a_post_that_waited_for_a_change_of_the_party_roles_status_decides_on_what_it_left()
    {
        Doc receipt = await DraftAsync();
        NpgsqlConnection connection = await PostgresFixture.OpenAsync(Host.SuperuserConnectionString, Ct);
        await using HeldStatus change = new(connection, await connection.BeginTransactionAsync(Ct));
        // Raw, for the reason of the test above.
        await using (NpgsqlCommand deactivate = new($"UPDATE kernel.party_role SET status = 'Inactive' WHERE id = '{Data.Role}'", connection))
        {
            await deactivate.ExecuteNonQueryAsync(Ct);
        }

        Task<CommandReply> posting = _goods.PostAsync(receipt);
        await Host.WaitForLockWaiterAsync(posting, "The party role lock of a post", Ct);
        await change.CommitAsync(Ct);

        Assert.Equal((422, "party_role_not_active"), ((await posting).Status, (await posting).Code));
        Assert.Equal(0L, Host.Retries);
    }

    /// <summary>
    /// The post locks the company for its own document and the posting service locks it again (class 1b). PostgreSQL lets a transaction that holds a row FOR SHARE take it
    /// again past a queued FOR UPDATE, so the queue makes no deadlock. This records that behaviour; no condition of the kernel's own is behind it.
    /// </summary>
    [Fact]
    public async Task R_LED_08_S6_5_a_post_takes_its_company_again_while_COMPANY_DEACTIVATE_waits_for_it()
    {
        Doc receipt = await DraftAsync();

        (CommandReply posted, CommandReply deactivated) = await HeldAfterAsync(nameof(IModuleDocuments.LockCompanyAsync), () => _goods.PostAsync(receipt),
            () => new LifecycleTestData(Host, Ct).CompanyCommandAsync(LifecycleTestData.Se01, "deactivate", 1, ModuleDocumentTestData.NewKey()), "The company row lock of a post");

        Assert.True(posted.Status == 200, posted.Body);
        Assert.Equal((422, "R-DOC-01"), (deactivated.Status, deactivated.RuleId));
        Assert.Equal(0L, Host.Retries);
    }

    /// <summary>A Draft receipt of a purchase of its own.</summary>
    private async Task<Doc> DraftAsync()
    {
        Doc purchase = await _goods.PurchaseAsync(Data.Role, [new(Data.Item, "10", "10")]);
        return await _goods.ReceiptAsync(purchase.Id, new ReceiptLineBody(purchase.Lines[0], "10"));
    }

    /// <summary>The first command stops after the call with its locks, the second is seen to wait for one of them, and then both end.</summary>
    private async Task<(CommandReply First, CommandReply Second)> HeldAfterAsync(string call, Func<Task<CommandReply>> first, Func<Task<CommandReply>> second, string missingLock)
    {
        LifecycleTestData.Gate gate = HoldFirst(call);
        Task<CommandReply> holding = first();
        await ReachedAsync(gate, holding);
        Task<CommandReply> waiting = second();
        try
        {
            await Host.WaitForLockWaiterAsync(waiting, missingLock, Ct);
        }
        finally
        {
            gate.Release();
        }

        return (await holding, await waiting);
    }

    /// <summary>Only the first command that makes the call stops.</summary>
    private LifecycleTestData.Gate HoldFirst(string call)
    {
        LifecycleTestData.Gate gate = new();
        int calls = 0;
        Hold.After = (name, cancellationToken) => name == call && Interlocked.Increment(ref calls) == 1 ? gate.HoldAsync(cancellationToken) : Task.CompletedTask;
        return gate;
    }

    private static async Task ReachedAsync(LifecycleTestData.Gate gate, Task<CommandReply> running)
    {
        await Task.WhenAny(gate.Paused, running).WaitAsync(Wait, Ct);
        Assert.True(gate.Paused.IsCompleted, running.IsCompleted ? (await running).Body : "The command did not reach the pause.");
    }
}
