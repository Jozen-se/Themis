using Microsoft.Extensions.DependencyInjection;
using Themis.FixtureModule.Contracts;
using Themis.Integration.Tests.MasterData;
using Themis.Integration.Tests.Pipeline;
using Themis.Integration.Tests.RowLevelSecurity;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Primitives;

namespace Themis.Integration.Tests.Documents;

/// <summary>
/// What a handler that posts a module's document must get right (milestone 3 step 6, release 6-1; D-91, S6-3, S6-5): the locks before the post and none after it, a
/// declared movement type, prices and amounts on the document's own lines, and a source it holds. Each is a defect that throws and keeps nothing. The same for a
/// caller of the posting service.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class ModuleDocumentPostingContractTests : PurchaseDocumentTestBase, IClassFixture<ModuleDocumentsDatabase>
{
    private const string Goods = FixtureDocumentTypes.GoodsReceipt;
    private const string Purchase = FixtureDocumentTypes.Purchase;
    private const string OutOfOrder = "R-LED-08: a command locks its own existing document";

    private GoodsReceiptTestData _goods = null!;
    private Doc _purchase = null!;
    private Doc _receipt = null!;

    public ModuleDocumentPostingContractTests(ModuleDocumentsDatabase db)
        : base(db)
    {
    }

    private static BusinessDate June => BusinessDate.Parse(LifecycleTestData.June);

    /// <summary>The post as it should be asked for: 10 pieces for 100, and the purchase's line closed.</summary>
    private ModuleDocumentPosting Right => new(Goods, _receipt.Id, 1, DocumentTypes.PostVerb, June, "Probe", [new ModuleDocumentLineDerived(_receipt.Lines[0], 100m)],
        new ModuleSourceChange(_purchase.Id, [new ModuleDocumentLineDerived(_purchase.Lines[0], OpenQuantityBase: 0m, LineStatus: LineStatus.Closed)], FixtureDocumentTypes.ReceiveAllVerb), null);

    private protected override async Task SetupAsync()
    {
        _goods = new GoodsReceiptTestData(Host, Ct);
        await _goods.SetupAsync();
        _purchase = await _goods.PurchaseAsync(Data.Role, [new(Data.Item, "10", "10")]);
        _receipt = await _goods.ReceiptAsync(_purchase.Id, new ReceiptLineBody(_purchase.Lines[0], "10"));
    }

    [Theory]
    [InlineData(PartyRoleLock.Shared)]
    [InlineData(PartyRoleLock.Exclusive)]
    public async Task R_LED_08_S6_5_a_post_follows_the_document_the_source_the_company_and_the_party_role_in_either_mode(PartyRoleLock mode)
    {
        ModuleDocument posted = await Data.SucceedAsync(async (documents, context) =>
        {
            await LockAsync(documents, context, mode: mode);
            return await documents.PostAsync(context, Right, Ct);
        });

        Assert.Equal((DocumentStatusCode.From("Posted"), "FGR-0001", 2L), (posted.Status, posted.DocumentNumber, posted.Version));
        Assert.Equal((100m, 10m, 100m), (posted.Lines[0].LineNetAmount, posted.Lines[0].UnitCost, posted.Lines[0].CostAmount));
        Assert.NotNull(posted.PostedAt);
        Assert.Equal("Received 3: Closed 0 3", await _goods.StateAsync(_purchase.Id));
        await _goods.AssertInvariantsAsync();
    }

    [Theory]
    [InlineData("own", "when it holds the document, its company and its party role")]
    [InlineData("company and role", "when it holds the document, its company and its party role")]
    [InlineData("role", "when it holds the document, its company and its party role")]
    [InlineData("source", "is not the source this transaction locked and accepted")]
    public async Task R_LED_08_S6_5_a_post_without_one_of_its_locks_is_a_defect(string missing, string message) => await Data.AssertDefectAsync(message, async (documents, context) =>
    {
        await LockAsync(documents, context, missing);
        await documents.PostAsync(context, Right, Ct);
    });

    public static TheoryData<string> Later => [.. AfterThePost.Keys];

    private static Dictionary<string, Func<ModuleDocumentPostingContractTests, IModuleDocuments, ICommandContext, Task>> AfterThePost { get; } = new(StringComparer.Ordinal)
    {
        ["the own document"] = (t, documents, context) => documents.LockOwnAsync(context, Goods, t._receipt.Id, 2, Ct),
        ["a source"] = (t, documents, context) => documents.LockSourceAsync(context, Purchase, t._purchase.Id, [], Ct),
        ["the company"] = (_, documents, context) => documents.LockCompanyAsync(context, LifecycleTestData.Se01, Ct),
        ["the party role"] = (t, documents, context) => documents.LockPartyRoleAsync(context, Goods, t.Data.Role, Ct),
        ["item units"] = (_, documents, context) => documents.LockItemUnitsAsync(context, [], Ct),
        ["a second post"] = (t, documents, context) => documents.PostAsync(context, t.Right with { ExpectedVersion = 2 }, Ct),
        ["a created document"] = (t, documents, context) => documents.CreateAsync(context, Purchase, "CREATE", t.Data.OfSupplier, [t.Data.Line()], null, Ct),
    };

    [Theory]
    [MemberData(nameof(Later))]
    public async Task R_LED_08_S6_5_nothing_is_locked_created_or_posted_after_a_post(string later) =>
        await Data.AssertDefectAsync(later == "a created document" ? "R-LED-08" : OutOfOrder, async (documents, context) =>
        {
            await LockAsync(documents, context);
            Succeeded(await documents.PostAsync(context, Right, Ct));
            await AfterThePost[later](this, documents, context);
        });

    [Fact]
    public async Task R_LED_08_S6_5_a_command_that_created_a_document_posts_none() => await Data.AssertDefectAsync(OutOfOrder, async (documents, context) =>
    {
        await LockAsync(documents, context);
        Succeeded(await documents.CreateAsync(context, Goods, FixtureDocumentTypes.CreateFromOrderVerb, Data.OfSupplier, [Data.Line()], null, Ct));
        await documents.PostAsync(context, Right, Ct);
    });

    public static TheoryData<string> Wrong => [.. WrongPostings.Keys];

    private static Dictionary<string, (string Message, Func<ModuleDocumentPostingContractTests, ModuleDocumentPosting> Posting)> WrongPostings { get; } = new(StringComparer.Ordinal)
    {
        ["a type that declares no movement type"] = ("declares no movement type", t => t.Right with { DocumentType = Purchase, Id = t._purchase.Id, ExpectedVersion = 2 }),
        ["a verb that does not post"] = ("leads to Draft, not to Posted", t => t.Right with { Verb = DocumentTypes.UpdateVerb }),
        ["no net amount"] = ("a post needs a line net amount", t => t.Right with { Lines = [] }),
        ["a negative net amount"] = ("a post needs a line net amount", t => t.Right with { Lines = [new(t._receipt.Lines[0], -1m)] }),
        ["a net amount finer than the currency"] = ("a post needs a line net amount", t => t.Right with { Lines = [new(t._receipt.Lines[0], 10.005m)] }),
        ["a line status on its own line"] = ("a post sets the price fields and no line status", t => t.Right with { Lines = [new(t._receipt.Lines[0], 100m, LineStatus: LineStatus.Closed)] }),
        ["a line of another document"] = ("is not a line of", t => t.Right with { Lines = [new(t._purchase.Lines[0], 100m)] }),
        ["a discount above 100"] = ("a discount is 0 to 100", t => t.Right with { Lines = [new(t._receipt.Lines[0], 100m, DiscountPct: Percent.Parse("101"))] }),
        ["a price on the source"] = ("and no price field", t => t.Right with { Source = t.Right.Source! with { Lines = [new(t._purchase.Lines[0], UnitPrice: UnitPrice.Parse("1"))] } }),
        ["a cancelled line of the source"] = ("another change a status Open or Closed", t => t.Right with { Source = t.Right.Source! with { Lines = [new(t._purchase.Lines[0], LineStatus: LineStatus.Cancelled)] } }),
        ["a user's verb on the source"] = ("is not a system verb", t => t.Right with { Source = t.Right.Source! with { SystemVerb = FixtureDocumentTypes.CancelVerb } }),
    };

    [Theory]
    [MemberData(nameof(Wrong))]
    public async Task S6_3_D_91_a_post_that_asks_for_what_it_may_not_is_a_defect(string posting) => await Data.AssertDefectAsync(WrongPostings[posting].Message, async (documents, context) =>
    {
        await LockAsync(documents, context);
        await documents.PostAsync(context, WrongPostings[posting].Posting(this), Ct);
    });

    [Fact]
    public async Task S6_3_a_system_verb_that_leaves_the_status_of_the_source_is_a_defect()
    {
        // Any module type may be the source. FIXTURE_ORDER has a system verb from PartlyReceived to itself, which the old contract allows; a post refuses it, because it would write an event without a change.
        Doc order = await Data.Orders.OrderAsync(Data.Item, "10");
        await _goods.RawAsync("UPDATE kernel.document SET status = 'PartlyReceived' WHERE id = @id", ("id", order.Id));

        await Data.AssertDefectAsync("a post moves its source to another status", async (documents, context) =>
        {
            Succeeded(await documents.LockOwnAsync(context, Goods, _receipt.Id, 1, Ct));
            Succeeded(await documents.LockSourceAsync(context, FixtureDocumentTypes.Order, order.Id, [], Ct));
            Succeeded(await documents.LockCompanyAsync(context, LifecycleTestData.Se01, Ct));
            Succeeded(await documents.LockPartyRoleAsync(context, Goods, Data.Role, Ct));
            await documents.PostAsync(context, Right with { Source = new ModuleSourceChange(order.Id, [], FixtureDocumentTypes.ReceivePartVerb) }, Ct);
        });
    }

    [Fact]
    public async Task D_79_S6_3_a_source_of_another_company_is_hidden_from_a_command_of_one_company_and_a_defect_in_the_installation_context()
    {
        Guid second = await Data.SecondCompanyAsync();
        // Raw: no command moves a document to another company.
        await _goods.RawAsync(
            """
            BEGIN;
            SET LOCAL session_replication_role = replica;
            UPDATE kernel.document SET company_id = @company WHERE id = @id;
            UPDATE kernel.document_line SET company_id = @company WHERE document_id = @id;
            COMMIT;
            """, ("company", second), ("id", _purchase.Id));

        Assert.Equal("400 source_document_unknown", await Data.RefusalAsync((documents, context) => documents.LockSourceAsync(context, Purchase, _purchase.Id, _purchase.Lines, Ct)));

        await Data.AssertDefectAsync("a post changes a source of its own company only", async (documents, context) =>
        {
            await context.UnitOfWork.ScalarAsync(DatabaseRole.Kernel, TestCompanyContext.InstallationSql, null, Ct);
            await LockAsync(documents, context);
            await documents.PostAsync(context, Right, Ct);
        });
    }

    [Fact]
    public async Task S5_7_S6_3_a_classified_field_in_the_changes_of_the_source_is_a_defect()
    {
        ModuleDocument source = await Data.DraftAsync(Data.Line());

        await Data.AssertDefectAsync("holds personal data and cannot be in the outbox event", async (documents, context) =>
        {
            Succeeded(await documents.LockOwnAsync(context, Goods, _receipt.Id, 1, Ct));
            Succeeded(await documents.LockSourceAsync(context, Type, source.Id, [], Ct));
            Succeeded(await documents.LockCompanyAsync(context, LifecycleTestData.Se01, Ct));
            Succeeded(await documents.LockPartyRoleAsync(context, Goods, Data.Role, Ct));
            await documents.PostAsync(context, Right with { Source = new ModuleSourceChange(source.Id, [], Changes: new Dictionary<string, FieldChange> { ["incotermPlace"] = new(null, "Uppsala") }) }, Ct);
        });
    }

    [Fact]
    public async Task S6_3_a_claimed_source_line_of_any_status_is_accepted_only_when_the_command_asks_for_it()
    {
        await Data.SucceedAsync(async (documents, context) =>
        {
            await LockAsync(documents, context);
            return await documents.PostAsync(context, Right, Ct);
        });

        Assert.Equal("400 source_line_unknown", await Data.RefusalAsync((documents, context) => documents.LockSourceAsync(context, Purchase, _purchase.Id, _purchase.Lines, Ct)));
        ModuleDocument source = await Data.SucceedAsync((documents, context) => documents.LockSourceAsync(context, Purchase, _purchase.Id, _purchase.Lines, Ct, anyLineStatus: true));
        Assert.Equal(LineStatus.Closed, source.Lines[0].LineStatus);
    }

    [Fact]
    public async Task S6_5_StatusesAsync_answers_the_documents_of_the_type_it_is_asked_for()
    {
        await using IKernelUnitOfWork unitOfWork = await Data.OpenAsync();

        IReadOnlyDictionary<Guid, DocumentStatusCode> statuses = await Data.Documents.StatusesAsync(unitOfWork, Purchase, [_purchase.Id, _receipt.Id, Guid.NewGuid()], Ct);

        Assert.Equal([new KeyValuePair<Guid, DocumentStatusCode>(_purchase.Id, FixtureDocumentTypes.Released)], statuses);
    }

    public static TheoryData<string> WrongMovements => ["an undeclared type of movement", "a receipt by a type that declares none", "a receipt beside an adjustment", "a receipt of nothing", "a receipt at a negative cost"];

    /// <summary>S6-3, S6-15: the posting service checks its caller against the registry before it takes a lock; no module can call it, and the document contract builds the movements itself.</summary>
    [Theory]
    [MemberData(nameof(WrongMovements))]
    public async Task S6_3_D_91_the_posting_service_refuses_a_movement_the_type_does_not_declare_and_a_receipt_line_that_cannot_be(string wrong)
    {
        IPostingService posting = Host.Services.GetRequiredService<IPostingService>();
        ReceiptMovement receipt = new(_receipt.Lines[0], 1, Data.Item, LifecycleTestData.DefaultWarehouse, StockStatus.Available, UnitCode.From("H87"), 10m, 10m, 100m, null);
        PostingMovement adjustment = new(_receipt.Lines[0], 2, Data.Item, LifecycleTestData.DefaultWarehouse, StockStatus.Available, UnitCode.From("H87"), 10m, MovementType.AdjustmentIn, 1m, new PostingRole(AccountRoles.Inventory), new PostingRole(AccountRoles.InventoryAdjustment, ReasonCode.Other));
        (string type, IReadOnlyList<StockMovement> movements, string message) = wrong switch
        {
            "an undeclared type of movement" => (Goods, (IReadOnlyList<StockMovement>)[adjustment], "does not declare the movement type AdjustmentIn"),
            "a receipt by a type that declares none" => (DocumentTypes.InventoryAdjustment, [receipt], "does not declare the movement type Receipt"),
            "a receipt beside an adjustment" => (Goods, [receipt, adjustment], "A posting of receipt lines holds nothing else"),
            "a receipt of nothing" => (Goods, [receipt with { QuantityBase = 0m }], "a quantity above 0"),
            _ => (Goods, [receipt with { CostAmount = -1m }], "a cost of 0 or more"),
        };

        CommandReply reply = await Data.RunAsync(async (_, context) =>
        {
            ArgumentException refused = await Assert.ThrowsAsync<ArgumentException>(() => posting.PostAsync(
                new NewPosting(_receipt.Id, LifecycleTestData.Se01, CurrencyCode.From("SEK"), June, June, false, type, "Probe", movements, Data.Role), context, Ct));
            Assert.Contains(message, refused.Message, StringComparison.Ordinal);
            return [Error.Rule("R-DOC-01", "probe", "Keeps nothing.")];
        });

        Assert.True(reply.Code == "probe", $"{reply.Body} {Data.Thrown}");
        Assert.Equal(0L, await Host.CountAsync("kernel.inventory_entry", Ct));
    }

    [Fact]
    public async Task S6_7_a_receipt_has_no_reversal_before_the_mirror_rule_is_built()
    {
        Doc.Of(await _goods.PostAsync(_receipt));

        await Data.AssertDefectAsync("The reversal of a FIXTURE_GOODS_RECEIPT document is not built", async (_, context) =>
            await Host.Services.GetRequiredService<IPostingService>().PostAsync(new ReversalPosting(_receipt.Id, LifecycleTestData.Se01, June, false, "Probe"), context, Ct));
    }

    /// <summary>The locks of a post in their order, without the one named.</summary>
    private async Task LockAsync(IModuleDocuments documents, ICommandContext context, string? without = null, PartyRoleLock mode = PartyRoleLock.Exclusive)
    {
        if (without != "own")
        {
            Succeeded(await documents.LockOwnAsync(context, Goods, _receipt.Id, 1, Ct));
        }

        if (without != "source")
        {
            Succeeded(await documents.LockSourceAsync(context, Purchase, _purchase.Id, _purchase.Lines, Ct));
        }

        if (without != "company and role")
        {
            Succeeded(await documents.LockCompanyAsync(context, LifecycleTestData.Se01, Ct));
            if (without != "role")
            {
                Succeeded(await documents.LockPartyRoleAsync(context, Goods, Data.Role, Ct, mode));
            }
        }
    }
}
