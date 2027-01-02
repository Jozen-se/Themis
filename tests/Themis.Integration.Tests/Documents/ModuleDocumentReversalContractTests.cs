using Microsoft.Extensions.DependencyInjection;
using Themis.FixtureModule.Contracts;
using Themis.Integration.Tests.MasterData;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Primitives;

namespace Themis.Integration.Tests.Documents;

/// <summary>
/// What a handler that reverses a module's document must get right (milestone 3 step 6, release 6-2; D-91, S6-3, S6-5): the document, its company and its source held before the call and
/// nothing locked after it, a type that declares Receipt, a verb that leads to Reversed, and a reason. Each is a defect that throws and keeps nothing.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class ModuleDocumentReversalContractTests : PurchaseDocumentTestBase, IClassFixture<ModuleDocumentsDatabase>
{
    private const string Goods = FixtureDocumentTypes.GoodsReceipt;
    private const string Purchase = FixtureDocumentTypes.Purchase;
    private const string OutOfOrder = "R-LED-08: a command locks its own existing document";

    private GoodsReceiptTestData _goods = null!;
    private Doc _purchase = null!;
    private Doc _receipt = null!;

    public ModuleDocumentReversalContractTests(ModuleDocumentsDatabase db)
        : base(db)
    {
    }

    /// <summary>The reversal as it should be asked for: the whole receipt, and the purchase's line open again.</summary>
    private ModuleDocumentReversal Right => new(Goods, _receipt.Id, 2, DocumentTypes.ReverseVerb, BusinessDate.Parse(GoodsReceiptTestData.ReversalDate), "  Wrong delivery ", "Probe",
        new ModuleSourceChange(_purchase.Id, [new ModuleDocumentLineDerived(_purchase.Lines[0], OpenQuantityBase: 10m)], FixtureDocumentTypes.ReceiveNoneVerb));

    private protected override async Task SetupAsync()
    {
        _goods = new GoodsReceiptTestData(Host, Ct);
        await _goods.SetupAsync();
        _purchase = await _goods.PurchaseAsync(Data.Role, [new(Data.Item, "10", "10")]);
        _receipt = Doc.Of(await _goods.PostAsync(await _goods.ReceiptAsync(_purchase.Id, new ReceiptLineBody(_purchase.Lines[0], "10"))));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R_LED_08_S6_5_a_reversal_follows_the_document_the_source_and_the_company_and_needs_no_source_that_it_does_not_change(bool withSource)
    {
        ModuleDocument reversed = await Data.SucceedAsync(async (documents, context) =>
        {
            await LockAsync(documents, context, withSource ? null : "source");
            return await documents.ReverseAsync(context, withSource ? Right : Right with { Source = null }, Ct);
        });

        Assert.Equal((DocumentStatusCode.From("Reversed"), "FGR-0001", 3L, "Wrong delivery", BusinessDate.Parse(LifecycleTestData.June), BusinessDate.Parse(GoodsReceiptTestData.ReversalDate)),
            (reversed.Status, reversed.DocumentNumber, reversed.Version, reversed.Reason, reversed.PostingDate!.Value, reversed.ReversalPostingDate!.Value));
        Assert.NotNull(reversed.ReversedAt);
        Assert.Equal((100m, 10m, 100m), (reversed.Lines[0].LineNetAmount, reversed.Lines[0].UnitCost, reversed.Lines[0].CostAmount));
        Assert.Equal(withSource ? "Released 4: Open 10 4" : "Received 3: Open 0 3", await _goods.StateAsync(_purchase.Id));
        await _goods.AssertInvariantsAsync();
    }

    [Theory]
    [InlineData("own", "when it holds the document and its company")]
    [InlineData("company", "when it holds the document and its company")]
    [InlineData("source", "is not the source this transaction locked and accepted")]
    public async Task R_LED_08_S6_5_a_reversal_without_one_of_its_locks_is_a_defect(string missing, string message) => await Data.AssertDefectAsync(message, async (documents, context) =>
    {
        await LockAsync(documents, context, missing);
        await documents.ReverseAsync(context, Right, Ct);
    });

    public static TheoryData<string> Later => [.. AfterTheReversal.Keys];

    private static Dictionary<string, Func<ModuleDocumentReversalContractTests, IModuleDocuments, ICommandContext, Task>> AfterTheReversal { get; } = new(StringComparer.Ordinal)
    {
        ["the own document"] = (t, documents, context) => documents.LockOwnAsync(context, Goods, t._receipt.Id, 3, Ct),
        ["a source"] = (t, documents, context) => documents.LockSourceAsync(context, Purchase, t._purchase.Id, [], Ct),
        ["the company"] = (_, documents, context) => documents.LockCompanyAsync(context, LifecycleTestData.Se01, Ct),
        ["the party role"] = (t, documents, context) => documents.LockPartyRoleAsync(context, Goods, t.Data.Role, Ct),
        ["item units"] = (_, documents, context) => documents.LockItemUnitsAsync(context, [], Ct),
        ["a second reversal"] = (t, documents, context) => documents.ReverseAsync(context, t.Right with { ExpectedVersion = 3 }, Ct),
        ["a created document"] = (t, documents, context) => documents.CreateAsync(context, Purchase, "CREATE", t.Data.OfSupplier, [t.Data.Line()], null, Ct),
    };

    [Theory]
    [MemberData(nameof(Later))]
    public async Task R_LED_08_S6_5_nothing_is_locked_created_or_reversed_after_a_reversal(string later) =>
        await Data.AssertDefectAsync(later == "a created document" ? "R-LED-08" : OutOfOrder, async (documents, context) =>
        {
            await LockAsync(documents, context);
            Succeeded(await documents.ReverseAsync(context, Right, Ct));
            await AfterTheReversal[later](this, documents, context);
        });

    public static TheoryData<string> Wrong => [.. WrongReversals.Keys];

    private static Dictionary<string, (string Message, Func<ModuleDocumentReversalContractTests, ModuleDocumentReversal> Reversal)> WrongReversals { get; } = new(StringComparer.Ordinal)
    {
        ["a type that declares no movement type"] = ("declares no movement type", t => t.Right with { DocumentType = Purchase, Id = t._purchase.Id }),
        ["no reason"] = ("needs a reason of 1 to 500 characters", t => t.Right with { Reason = "  " }),
        ["a reason of 501 characters"] = ("needs a reason of 1 to 500 characters", t => t.Right with { Reason = new string('x', 501) }),
        ["a user's verb on the source"] = ("is not a system verb", t => t.Right with { Source = t.Right.Source! with { SystemVerb = FixtureDocumentTypes.CancelVerb } }),
        ["a price on the source"] = ("and no price field", t => t.Right with { Source = t.Right.Source! with { Lines = [new(t._purchase.Lines[0], UnitPrice: UnitPrice.Parse("1"))] } }),
    };

    [Theory]
    [MemberData(nameof(Wrong))]
    public async Task S6_3_D_91_a_reversal_that_asks_for_what_it_may_not_is_a_defect(string reversal) => await Data.AssertDefectAsync(WrongReversals[reversal].Message, async (documents, context) =>
    {
        await LockAsync(documents, context);
        await documents.ReverseAsync(context, WrongReversals[reversal].Reversal(this), Ct);
    });

    [Fact]
    public async Task R_DOC_01_D_91_a_verb_that_does_not_lead_to_Reversed_is_a_defect_of_a_reversal()
    {
        Doc purchase = await _goods.PurchaseAsync(Data.Role, [new(Data.Item, "1", "10")]);
        Doc draft = await _goods.ReceiptAsync(purchase.Id, new ReceiptLineBody(purchase.Lines[0], "1"));

        await Data.AssertDefectAsync("leads to Posted, not to Reversed", async (documents, context) =>
        {
            Succeeded(await documents.LockOwnAsync(context, Goods, draft.Id, 1, Ct));
            Succeeded(await documents.LockCompanyAsync(context, LifecycleTestData.Se01, Ct));
            await documents.ReverseAsync(context, Right with { Id = draft.Id, ExpectedVersion = 1, Verb = DocumentTypes.PostVerb, Source = null }, Ct);
        });
    }

    /// <summary>Broken rows that no command writes: the reversal stops instead of undoing something else (R-LED-01, P9-12).</summary>
    [Theory]
    [InlineData("UPDATE kernel.journal_line SET account_role = 'GOODS_RECEIVED_NOT_INVOICED'", "was not posted as a receipt")]
    [InlineData("UPDATE kernel.journal_line SET txn_currency = 'EUR'", "does not match exactly two original journal lines of its cost")]
    public async Task R_LED_01_D_91_a_receipt_whose_journal_lines_are_not_those_of_a_receipt_in_the_companys_currency_is_not_reversed(string change, string message)
    {
        await _goods.RawAsync($"BEGIN; SET LOCAL session_replication_role = replica; {change}; COMMIT;");

        await Data.AssertDefectAsync(message, async (documents, context) =>
        {
            await LockAsync(documents, context);
            await documents.ReverseAsync(context, Right, Ct);
        });
    }

    /// <summary>The module cannot reach the posting service; a direct call of it with the receipt's id follows the mirror rule too, since the registry decides (D-91).</summary>
    [Fact]
    public async Task D_91_the_type_of_the_document_and_not_the_caller_makes_the_posting_service_follow_the_mirror_rule()
    {
        CommandReply reply = await Data.RunAsync(async (_, context) =>
        {
            Result<PostingOutcome> outcome = await Host.Services.GetRequiredService<IPostingService>().PostAsync(new ReversalPosting(_receipt.Id, LifecycleTestData.Se01, BusinessDate.Parse(GoodsReceiptTestData.ReversalDate), false, "Probe"), context, Ct);
            Assert.Equal([(MovementType.Receipt, -100m)], Succeeded(outcome).Lines.Select(line => (line.MovementType, line.CostAmount)));
            return [Error.Rule("R-DOC-01", "probe", "Keeps nothing.")];
        });

        Assert.True(reply.Code == "probe", $"{reply.Body} {Data.Thrown}");
    }

    /// <summary>The locks of a reversal in their order, without the one named.</summary>
    private async Task LockAsync(IModuleDocuments documents, ICommandContext context, string? without = null)
    {
        if (without != "own")
        {
            Succeeded(await documents.LockOwnAsync(context, Goods, _receipt.Id, 2, Ct));
        }

        if (without != "source")
        {
            Succeeded(await documents.LockSourceAsync(context, Purchase, _purchase.Id, _purchase.Lines, Ct, anyLineStatus: true));
        }

        if (without != "company")
        {
            Succeeded(await documents.LockCompanyAsync(context, LifecycleTestData.Se01, Ct));
        }
    }
}
