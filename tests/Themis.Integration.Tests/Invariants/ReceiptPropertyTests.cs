using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using CsCheck;
using Themis.Integration.Tests.Documents;
using Themis.Integration.Tests.MasterData;
using Themis.Integration.Tests.Pipeline;

namespace Themis.Integration.Tests.Invariants;

/// <summary>
/// Random goods receipts of the fixture module and their reversals among random adjustments and reversals of adjustments of the same items (milestone 3 step 6, releases 6-1 and 6-2; D-91,
/// D-27). After every posting and reversal the ledger is what <see cref="CostModel"/> expects, every invariant query holds, I-20 among them, no stock or value is below 0, the accrual is
/// minus the net amounts of all receipts that are not reversed, calculated here from quantity, price, price unit and discount, and the purchase line is open for exactly what is left of it. The real goods receipt is no step of <see cref="InvariantPropertyTests"/> before release 6-4, and the
/// fixture's document types may not enter its databases, so this runs on a database of its own, one sequence after another with new items each, in SE01.
/// It runs one sequence for every forty of THEMIS_PROPERTY_SEQUENCES, and 20 at least. THEMIS_PROPERTY_SEED reproduces a run from its first sequence; nothing is shrunk.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Invariant")]
public sealed class ReceiptPropertyTests : PurchaseDocumentTestBase, IClassFixture<ModuleDocumentsDatabase>
{
    private const int Least = 20;
    private const int OneIn = 40;

    private static readonly PropertyCompany Company = PropertyCompany.All[0];

    private static readonly Gen<Step> StepGen = Gen.Select(
        Gen.Frequency((5, Gen.Const(Kind.Receipt)), (2, Gen.Const(Kind.AdjustIn)), (3, Gen.Const(Kind.AdjustOut)), (1, Gen.Const(Kind.ReverseAdjustment)), (4, Gen.Const(Kind.ReverseReceipt))),
        Gen.Int[1, 4000],
        Gen.OneOf(Gen.Const("0"), Gen.Const("0.0001"), Gen.Const("0.005"), Gen.Const("0.333333"), Gen.Const("1"), Gen.Const("7.77"), Gen.Const("10"), Gen.Const("1234.5"), Gen.Const("99999.99")),
        Gen.OneOf(Gen.Const("1"), Gen.Const("3"), Gen.Const("100"), Gen.Const("1000")),
        Gen.OneOf(Gen.Const("0"), Gen.Const("12.5"), Gen.Const("33.3333"), Gen.Const("100")),
        Gen.Int[0, 99],
        Gen.Bool,
        (kind, quantity, price, per, discount, draw, second) => new Step(kind, quantity, price, per, discount, draw, second));

    private readonly ConcurrentDictionary<string, long> _counts = new(StringComparer.Ordinal);
    private GoodsReceiptTestData _goods = null!;
    private LifecycleTestData _stock = null!;
    private CostModel _model = null!;
    private decimal _accrued;

    public ReceiptPropertyTests(ModuleDocumentsDatabase db)
        : base(db)
    {
    }

    private enum Kind
    {
        Receipt,
        AdjustIn,
        AdjustOut,
        ReverseAdjustment,
        ReverseReceipt,
    }

    /// <summary><paramref name="Quantity"/> is in the last decimal of the item's unit; <paramref name="Draw"/> is 0 to 99 and picks the line of a purchase, its unit and its share.</summary>
    private sealed record Step(Kind Kind, int Quantity, string Price, string Per, string Discount, int Draw, bool SecondItem);

    /// <summary>A line of a purchase that is not received in full.</summary>
    private sealed record OpenLine(Doc Purchase, Guid Line, Guid Item, decimal Ordered, decimal Open, decimal Factor, decimal Smallest, Step Terms);

    /// <summary>A Posted receipt of one purchase line, in that line's unit.</summary>
    private sealed record Received(Doc Document, OpenLine Line, decimal Quantity, decimal Net);

    private protected override async Task SetupAsync()
    {
        _goods = new GoodsReceiptTestData(Host, Ct);
        await _goods.SetupAsync();
        await _goods.RawAsync(FourEyesTestSettings.OffSql(LifecycleTestData.Se01));
        await _goods.RawAsync("UPDATE kernel.company SET rounding_mode = @mode WHERE id = @id", ("mode", Company.RoundingMode), ("id", Company.Id));
        _stock = new LifecycleTestData(Host, Ct);
        _model = new CostModel(Host.SuperuserConnectionString, _counts);
    }

    [Fact]
    public async Task D_91_E_14_I_20_random_receipts_and_reversals_among_adjustments_keep_stock_value_accrual_and_open_quantity_exact()
    {
        string? configured = Environment.GetEnvironmentVariable("THEMIS_PROPERTY_SEED");
        string seed = string.IsNullOrWhiteSpace(configured) ? new PCG((uint)Random.Shared.Next(), (ulong)Random.Shared.NextInt64()).ToString() : configured.Trim();
        int sequences = int.TryParse(Environment.GetEnvironmentVariable("THEMIS_PROPERTY_SEQUENCES"), NumberStyles.None, CultureInfo.InvariantCulture, out int all) ? Math.Max(Least, all / OneIn) : Least;
        TestContext.Current.TestOutputHelper?.WriteLine($"THEMIS_PROPERTY_SEED={seed}, {sequences} sequences");
        PCG random = PCG.Parse(seed);
        for (int number = 1; number <= sequences; number++)
        {
            List<Step> steps = StepGen.List[6, 14].Generate(random, null, out Size _);
            StringBuilder log = new();
            try
            {
                await RunAsync(steps, log);
                await EndWithDifferenceAsync(steps[0], dearer: number % 2 == 0);
            }
            catch (Exception failure) when (failure is not OperationCanceledException)
            {
                throw new InvalidOperationException($"Sequence {number} of THEMIS_PROPERTY_SEED={seed} failed after:{Environment.NewLine}{log}", failure);
            }
        }

        TestContext.Current.TestOutputHelper?.WriteLine(string.Join(", ", _counts.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key}={pair.Value}")));
        // Not vacuous: 20 sequences of 6 to 14 steps, a third of them receipts and a quarter reversals of one, do many more than these.
        Assert.All(["Receipt 200", "AdjustIn 200", "AdjustOut 200", "ReverseReceipt 200", CostModel.WithoutDifference, CostModel.WithDifference, CostModel.WithDebitDifference], outcome => Assert.True(_counts.GetValueOrDefault(outcome) >= 5, $"{outcome}: {_counts.GetValueOrDefault(outcome)}"));
    }

    private async Task RunAsync(IReadOnlyList<Step> steps, StringBuilder log)
    {
        // One item in pieces with a pack of 12 and one in kilograms, whose quantities have three decimals.
        Guid pieces = await ItemAsync("H87");
        await _stock.ItemUnitAsync(pieces, "PK", ModuleDocumentTestData.NewKey(), "12", "Purchase");
        Guid kilograms = await ItemAsync("KGM");
        List<OpenLine> open = [];
        List<Guid> adjustments = [];
        List<Received> receipts = [];
        foreach (Step step in steps)
        {
            log.AppendLine(step.ToString());
            (Guid item, decimal smallest) = step.SecondItem ? (kilograms, 0.001m) : (pieces, 1m);
            switch (step.Kind)
            {
                case Kind.Receipt:
                    await ReceiveAsync(step, item, smallest, open, receipts);
                    break;
                case Kind.ReverseReceipt:
                    if (receipts.Count > 0)
                    {
                        Received receipt = receipts[step.Draw % receipts.Count];
                        if (step.Quantity % 3 != 0)
                        {
                            // Two times in three everything else that is Available is sold first, so that the receipt is often the last stock and the average decides what it takes.
                            await SellOthersAsync(receipt, adjustments);
                        }

                        await ReverseAsync(receipt, open, receipts);
                    }

                    break;
                case Kind.AdjustIn:
                case Kind.AdjustOut:
                    bool inbound = step.Kind == Kind.AdjustIn;
                    await AdjustAsync(step.Kind, item, (inbound ? step.Quantity : -1 - (step.Quantity / 4)) * smallest, inbound ? step.Price : null, adjustments);
                    break;
                default:
                    if (adjustments.Count > 0)
                    {
                        Guid reversed = adjustments[step.Draw % adjustments.Count];
                        if (await PostedAsync(step.Kind, reversed, reversal: true, () => Host.PostAsync($"{LifecycleTestData.Adjustments}/{reversed}/reverse", new { postingDate = "2026-06-20", reason = "Property run" }, ModuleDocumentTestData.NewKey(), "\"2\"", TestUsers.ClerkSubject, cancellationToken: Ct), "stock_insufficient", mayLackAccounts: true))
                        {
                            adjustments.Remove(reversed);
                        }
                    }

                    break;
            }
        }
    }

    /// <summary>
    /// What the steps reach too seldom to rely on: an item with other stock of a random quantity, all of it sold after a receipt at a price above or below every other, so that the reversal has a
    /// difference on the credit or the debit side. It is checked like every other step.
    /// </summary>
    private async Task EndWithDifferenceAsync(Step draw, bool dearer)
    {
        Guid item = await ItemAsync("H87");
        List<Received> receipts = [];
        List<Guid> adjustments = [];
        await AdjustAsync(Kind.AdjustIn, item, draw.Quantity, "7.77", adjustments);
        Step receipt = draw with { Kind = Kind.Receipt, Price = dearer ? "200000" : "0.5", Per = "1", Discount = "0", Draw = 6, SecondItem = true };
        await ReceiveAsync(receipt, item, 1m, [], receipts);
        await SellOthersAsync(receipts[0], adjustments);
        await ReverseAsync(receipts[0], [], receipts);
    }

    private async Task AdjustAsync(Kind kind, Guid item, decimal quantity, string? cost, List<Guid> adjustments)
    {
        Guid draft = await _stock.DraftAsync(item, LifecycleTestData.DefaultWarehouse, ModuleDocumentTestData.NewKey(), Text(quantity), cost);
        if (await PostedAsync(kind, draft, reversal: false, () => _stock.PostAsync(draft, ModuleDocumentTestData.NewKey()), "stock_insufficient"))
        {
            adjustments.Add(draft);
        }
    }

    private async Task SellOthersAsync(Received receipt, List<Guid> adjustments)
    {
        decimal others = (decimal)(await _goods.RawAsync(
            "SELECT coalesce((SELECT sum(on_hand_base) FROM kernel.stock_balance WHERE item_id = l.item_id AND stock_status = 'Available'), 0) - CASE WHEN l.stock_status = 'Available' THEN l.quantity_base ELSE 0 END FROM kernel.document_line l WHERE l.id = @id",
            ("id", receipt.Document.Lines[0])))!;
        if (others > 0)
        {
            await AdjustAsync(Kind.AdjustOut, receipt.Line.Item, -others, null, adjustments);
        }
    }

    /// <summary>A receipt of a new purchase with two lines at the step's price, or of a line an earlier one left open, also of more than is open.</summary>
    private async Task ReceiveAsync(Step step, Guid item, decimal smallest, List<OpenLine> open, List<Received> receipts)
    {
        if (open.Count == 0 || step.Draw < 60)
        {
            bool pack = !step.SecondItem && step.Draw % 2 == 0;
            decimal[] ordered = [step.Quantity * smallest, (step.Draw + 1) * smallest];
            Doc purchase = await _goods.PurchaseAsync(Data.Role, [.. ordered.Select((quantity, index) => new PurchaseLineBody(item, Text(quantity), index == 0 ? step.Price : "3.33", pack && index == 0 ? "PK" : null, step.Per, step.Discount))]);
            open.AddRange(ordered.Select((quantity, index) => new OpenLine(purchase, purchase.Lines[index], item, quantity, quantity, pack && index == 0 ? 12m : 1m, smallest, index == 0 ? step : step with { Price = "3.33" })));
        }

        OpenLine line = open[step.Draw % open.Count];
        // From one smallest unit to a little more than is open, and each time in six exactly the rest.
        decimal received = step.Draw % 6 == 0 ? line.Open : Math.Max(line.Smallest, decimal.Round(line.Open * step.Draw / 90m, line.Smallest == 1m ? 0 : 3));
        Doc receipt = await _goods.ReceiptAsync(line.Purchase.Id, new ReceiptLineBody(line.Line, Text(received), step.Draw % 5 == 0 ? "Blocked" : "Available"));
        decimal net = Net(line, received);
        bool posted = await PostedAsync(step.Kind, receipt.Id, reversal: false, () => _goods.PostAsync(receipt, step.Draw % 2 == 0 ? "2026-05-20" : "2026-06-15"), "over_received", received <= line.Open, () => _accrued += net);
        decimal left = posted ? line.Open - received : line.Open;
        Assert.Equal(Text(left * line.Factor), await _goods.RawAsync("SELECT trim_scale(open_quantity_base)::text FROM kernel.document_line WHERE id = @id", ("id", line.Line)));
        open.Remove(line);
        if (left > 0)
        {
            open.Add(line with { Open = left });
        }

        if (posted)
        {
            receipts.Add(new Received(receipt with { Version = 2 }, line, received, net));
        }
    }

    /// <summary>
    /// The reversal of a receipt by the mirror rule (D-91). It is refused when its stock is not there, or when the model finds that a line that cost 0 would take the last stock with a value;
    /// accepted, it clears exactly what the receipt accrued and opens its purchase line again.
    /// </summary>
    private async Task ReverseAsync(Received receipt, List<OpenLine> open, List<Received> receipts)
    {
        bool stocked = await _goods.RawAsync(
            "SELECT coalesce(sum(b.on_hand_base), 0) >= l.quantity_base FROM kernel.document_line l LEFT JOIN kernel.stock_balance b ON (b.item_id, b.warehouse_id, b.stock_status) = (l.item_id, l.warehouse_id, l.stock_status) WHERE l.id = @id GROUP BY l.id",
            ("id", receipt.Document.Lines[0])) is true;
        bool lacks = stocked && _model.LacksAccounts(Company.Id, [(receipt.Document.Lines[0], receipt.Line.Item, receipt.Quantity * receipt.Line.Factor)]);
        bool reversed = await PostedAsync(Kind.ReverseReceipt, receipt.Document.Id, reversal: true, () => _goods.ReverseAsync(receipt.Document, "2026-06-25"), stocked ? "reversal_without_original_accounts" : "stock_insufficient", stocked && !lacks, () => _accrued -= receipt.Net);
        if (!reversed)
        {
            return;
        }

        receipts.Remove(receipt);
        OpenLine before = open.FirstOrDefault(line => line.Line == receipt.Line.Line) ?? receipt.Line with { Open = 0m };
        open.Remove(before);
        open.Add(before with { Open = before.Open + receipt.Quantity });
        Assert.Equal(Text((before.Open + receipt.Quantity) * before.Factor), await _goods.RawAsync("SELECT trim_scale(open_quantity_base)::text FROM kernel.document_line WHERE id = @id", ("id", before.Line)));
        Assert.Equal(true, await _goods.RawAsync("SELECT bool_and(quantity_base >= 0 AND inventory_value >= 0) FROM kernel.item_cost_state"));
    }

    /// <summary>Posts, and compares what it wrote; true when it was accepted. The only refusal is the one named, and a receipt's is known in advance. The reversal of an
    /// adjustment that cost 0 and wrote no journal lines may also be refused, when the stock has a cost by then (R-PP-03).</summary>
    private async Task<bool> PostedAsync(Kind kind, Guid document, bool reversal, Func<Task<CommandReply>> post, string refusal, bool? accepted = null, Action? onPosted = null, bool mayLackAccounts = false)
    {
        CommandReply reply = await post();
        _counts.AddOrUpdate($"{kind} {reply.Status}", 1, (_, count) => count + 1);
        bool posted = reply.Status == 200;
        bool lacksAccounts = mayLackAccounts && reply.Code == "reversal_without_original_accounts"
            && await _goods.RawAsync("SELECT sum(cost_amount) = 0 FROM kernel.document_line WHERE document_id = @id", ("id", document)) is true;
        Assert.True((posted || (reply.Status == 422 && (reply.Code == refusal || lacksAccounts))) && (accepted is null || accepted == posted), reply.Body);
        if (posted)
        {
            onPosted?.Invoke();
            Assert.Null(await _model.AfterAsync(document, Company, reversal, Ct));
        }

        Assert.Equal(Text(-_accrued), await _goods.RawAsync("SELECT trim_scale(coalesce(sum(amount), 0))::text FROM kernel.journal_line WHERE account_role = 'GOODS_RECEIVED_NOT_INVOICED'"));
        await _goods.AssertInvariantsAsync();
        return posted;
    }

    /// <summary>The line net amount to two decimals, half away from zero as the fixture rounds it, from the exact product.</summary>
    private static decimal Net(OpenLine line, decimal quantity)
    {
        CostModel.Fraction exact = Of(quantity) * Of(decimal.Parse(line.Terms.Price, CultureInfo.InvariantCulture)) * Of(100m - decimal.Parse(line.Terms.Discount, CultureInfo.InvariantCulture)) / (Of(decimal.Parse(line.Terms.Per, CultureInfo.InvariantCulture)) * Of(100m));
        return exact.Round(2, awayFromZero: true);

        static CostModel.Fraction Of(decimal value) => CostModel.Fraction.Of(value);
    }

    private async Task<Guid> ItemAsync(string baseUnit)
    {
        string number = $"RP-{Guid.NewGuid():N}"[..20].ToUpperInvariant();
        CommandReply reply = await Host.PostAsync("/v1/kernel/items", new { companyId = LifecycleTestData.Se01, itemNumber = number, description = "Receipt property item", itemType = "Stocked", baseUnit, lotTracking = "None", itemPostingGroup = "TRADE_GOODS", taxClass = "Standard", costingMethod = "MovingAverage", salesAllowed = true, purchaseAllowed = true },
            ModuleDocumentTestData.NewKey(), subject: TestUsers.ClerkSubject, cancellationToken: Ct);
        Assert.True(reply.Status == 200, reply.Body);
        return reply.Json!["id"]!.GetValue<Guid>();
    }

    private static string Text(decimal value) => value == 0 ? "0" : (value / 1.0000000000000000000000000000m).ToString(CultureInfo.InvariantCulture);
}
