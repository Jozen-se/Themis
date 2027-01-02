using Npgsql;
using Themis.Integration.Tests.MasterData;
using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Posting;

namespace Themis.Integration.Tests.Documents;

/// <summary>
/// The locks of a post and of a reversal of a module's document (milestone 3 step 6, releases 6-1 and 6-2; S6-5, R-LED-08, D-91): two posts from one source, two posts of one party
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
    [InlineData("60", "40", 200, null, "Received 4: Open 0 4")]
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

    /// <summary>Two reversals, or a reversal and a post, of receipts of one purchase line: the second reads the links after the first has committed (S6-7).</summary>
    [Theory]
    [InlineData("reverse", "reverse", "Released 6: Open 100 6")]
    [InlineData("reverse", "post", "PartlyReceived 6: Open 40 6")]
    [InlineData("post", "reverse", "PartlyReceived 6: Open 40 6")]
    public async Task R_LED_08_S6_7_a_reversal_and_another_change_of_the_same_purchase_line_at_the_same_time_count_each_other(string first, string second, string state)
    {
        Doc purchase = await _goods.PurchaseAsync(Data.Role, [new(Data.Item, "100", "10")]);
        Doc thirty = await PostedAsync(purchase, "30");
        Doc twenty = await PostedAsync(purchase, "20");
        Doc draft = await _goods.ReceiptAsync(purchase.Id, new ReceiptLineBody(purchase.Lines[0], "40"));

        // The post brings 40 beside the 20 that stay; two reversals leave nothing.
        Task<CommandReply> Run(string what, Doc reversed) => what == "post" ? _goods.PostAsync(draft) : _goods.ReverseAsync(reversed);
        (CommandReply one, CommandReply other) = await HeldAfterAsync(nameof(IModuleDocuments.LockSourceAsync), () => Run(first, thirty), () => Run(second, first == "post" ? thirty : twenty), "The lock of the source");

        Assert.True((one.Status, other.Status) == (200, 200), one.Body + other.Body);
        Assert.Equal(state, await _goods.StateAsync(purchase.Id));
        Assert.Equal(0L, Host.Retries);
        await _goods.AssertInvariantsAsync();
    }

    [Fact]
    public async Task R_LED_01_R_API_02_two_reversals_of_one_receipt_at_the_same_time_write_one()
    {
        Doc receipt = await PostedAsync(await _goods.PurchaseAsync(Data.Role, [new(Data.Item, "10", "10")]), "10");

        (CommandReply one, CommandReply other) = await HeldAfterAsync(nameof(IModuleDocuments.LockOwnAsync), () => _goods.ReverseAsync(receipt), () => _goods.ReverseAsync(receipt), "The lock of the own document");

        Assert.True(one.Status == 200, one.Body);
        Assert.Equal((412, "version_stale"), (other.Status, other.Code));
        Assert.Equal(0L, Host.Retries);
        await _goods.AssertInvariantsAsync();
    }

    /// <summary>S6-5: a reversal locks no party role, so it does not wait for a post that holds it against other posts (its rows' foreign key passes that lock).</summary>
    [Fact]
    public async Task R_LED_08_S6_5_a_reversal_does_not_wait_for_a_post_of_the_same_supplier_from_another_purchase()
    {
        Doc receipt = await PostedAsync(await _goods.PurchaseAsync(Data.Role, [new(Data.Item, "10", "10")]), "10");
        Doc draft = await DraftAsync();
        LifecycleTestData.Gate gate = HoldFirst(nameof(IModuleDocuments.LockPartyRoleAsync));

        Task<CommandReply> posting = _goods.PostAsync(draft);
        await ReachedAsync(gate, posting);
        Doc.Of(await _goods.ReverseAsync(receipt).WaitAsync(Wait, Ct));
        Assert.False(posting.IsCompleted);
        gate.Release();

        Assert.True((await posting).Status == 200, (await posting).Body);
        Assert.Equal(0L, Host.Retries);
    }

    /// <summary>The company row orders them (R-MD-02, D-71): the change of the rule sees the difference line of the reversal it waited for.</summary>
    [Theory]
    [InlineData("END")]
    [InlineData("UPDATE")]
    public async Task R_MD_02_D_71_D_91_a_change_of_the_difference_rule_waits_for_a_reversal_and_counts_its_line(string change)
    {
        (Doc receipt, Guid rule, _) = await WithDifferenceAsync();

        (CommandReply reversed, CommandReply changed) = await HeldAfterAsync(nameof(IModuleDocuments.LockCompanyAsync), () => _goods.ReverseAsync(receipt), () => ChangeAsync(change, rule, GoodsReceiptTestData.ReversalDate), "The company row lock of a reversal");

        Assert.True(reversed.Status == 200, reversed.Body);
        Assert.Equal((422, "R-MD-02", "posting_rule_used_after_date"), (changed.Status, changed.RuleId, changed.Code));
        // From the day after, the rule is free: its one line is the reversal's.
        CommandReply later = await ChangeAsync(change, rule, "2026-06-21");
        Assert.True(later.Status == 200, later.Body);
        Assert.Equal(0L, Host.Retries);
    }

    [Fact]
    public async Task R_PP_02_D_71_D_91_a_reversal_that_waited_for_the_end_of_the_difference_rule_finds_no_rule()
    {
        (Doc receipt, Guid rule, _) = await WithDifferenceAsync();
        NpgsqlConnection connection = await PostgresFixture.OpenAsync(Host.SuperuserConnectionString, Ct);
        await using HeldStatus end = new(connection, await connection.BeginTransactionAsync(Ct));
        // Raw, with the locks of POSTING_PROFILE_RULE.END: the company row and the rule.
        await using (NpgsqlCommand ending = new($"SELECT 1 FROM kernel.company WHERE id = '{LifecycleTestData.Se01}' FOR UPDATE; UPDATE kernel.posting_profile_rule SET valid_to = '2026-06-01' WHERE id = '{rule}'", connection))
        {
            await ending.ExecuteNonQueryAsync(Ct);
        }

        Task<CommandReply> reversing = _goods.ReverseAsync(receipt);
        await Host.WaitForLockWaiterAsync(reversing, "The company row lock of a reversal", Ct);
        await end.CommitAsync(Ct);

        Assert.Equal((422, "R-PP-02", "posting_rule_missing"), ((await reversing).Status, (await reversing).RuleId, (await reversing).Code));
        Assert.Equal(0L, Host.Retries);
    }

    /// <summary>C-21, P5-18: a more specific rule may not take over a difference line that the general rule resolved.</summary>
    [Fact]
    public async Task R_MD_02_C_21_D_91_a_rule_that_would_beat_the_one_of_a_difference_line_is_refused_from_its_date()
    {
        (Doc receipt, Guid rule, string group) = await WithDifferenceAsync();
        // Raw: the rule becomes the general one, without a group. Its class's database holds another for TRADE_GOODS, which no line here uses.
        await _goods.RawAsync("UPDATE kernel.posting_profile_rule SET item_posting_group = NULL WHERE id = @id", ("id", rule));
        Doc.Of(await _goods.ReverseAsync(receipt));
        Guid account = await _goods.AccountAsync("4997");

        CommandReply refused = await CreateAsync(GoodsReceiptTestData.ReversalDate);
        Assert.Equal((422, "R-MD-02", "posting_rule_used_after_date"), (refused.Status, refused.RuleId, refused.Code));
        CommandReply later = await CreateAsync("2026-06-21");
        Assert.True(later.Status == 200, later.Body);

        Task<CommandReply> CreateAsync(string from) => Host.PostAsync("/v1/kernel/posting-profile-rules",
            new { companyId = LifecycleTestData.Se01, accountRole = "RECEIPT_REVERSAL_DIFFERENCE", accountId = account, validFrom = from, itemPostingGroup = group }, ModuleDocumentTestData.NewKey(), cancellationToken: Ct);
    }

    private Task<CommandReply> ChangeAsync(string change, Guid rule, string date) => change == "END"
        ? Host.PostAsync($"/v1/kernel/posting-profile-rules/{rule}/end", new { validTo = date }, ModuleDocumentTestData.NewKey(), "\"1\"", cancellationToken: Ct)
        : Host.PostAsync($"/v1/kernel/posting-profile-rules/{rule}/update", new { accountId = Milestone1GeneralLedgerFixture.AdjustmentAccountId, effectiveFrom = date }, ModuleDocumentTestData.NewKey(), "\"1\"", cancellationToken: Ct);

    /// <summary>A receipt whose reversal has a difference, with a difference rule of a group of its own.</summary>
    private async Task<(Doc Receipt, Guid Rule, string Group)> WithDifferenceAsync()
    {
        LifecycleTestData lifecycle = new(Host, Ct);
        string group = await lifecycle.GroupAsync(ModuleDocumentTestData.NewKey());
        await lifecycle.StockedRulesAsync(LifecycleTestData.Se01, group, ModuleDocumentTestData.NewKey());
        object? accrual = await _goods.RawAsync("SELECT id FROM kernel.account WHERE account_number = @number", ("number", GoodsReceiptTestData.AccrualAccount));
        object? difference = await _goods.RawAsync("SELECT id FROM kernel.account WHERE account_number = @number", ("number", GoodsReceiptTestData.DifferenceAccount));
        await _goods.RuleAsync(AccountRoles.GoodsReceivedNotInvoiced, (Guid)accrual!, group);
        Guid rule = await _goods.RuleAsync(AccountRoles.ReceiptReversalDifference, (Guid)difference!, group);
        Guid item = (await lifecycle.ItemAsync($"RD-{Guid.NewGuid():N}"[..20].ToUpperInvariant(), group)).Item;
        await _goods.RawAsync(FourEyesTestSettings.OffSql(LifecycleTestData.Se01));
        await AdjustAsync("10", "8");
        Doc receipt = await PostedAsync(await _goods.PurchaseAsync(Data.Role, [new(item, "10", "10")]), "10");
        await AdjustAsync("-10", null);
        return (receipt, rule, group);

        async Task AdjustAsync(string quantity, string? cost)
        {
            CommandReply reply = await lifecycle.PostAsync(await lifecycle.DraftAsync(item, LifecycleTestData.DefaultWarehouse, ModuleDocumentTestData.NewKey(), quantity, cost), ModuleDocumentTestData.NewKey());
            Assert.True(reply.Status == 200, reply.Body);
        }
    }

    private async Task<Doc> PostedAsync(Doc purchase, string quantity) => Doc.Of(await _goods.PostAsync(await _goods.ReceiptAsync(purchase.Id, new ReceiptLineBody(purchase.Lines[0], quantity))));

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
