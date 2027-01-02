using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CsCheck;
using Npgsql;
using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.MasterData;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Settings;
using Themis.Kernel.Posting;

namespace Themis.Integration.Tests.Invariants;

/// <summary>
/// Property-based runs through the real pipeline over HTTP (step 11 brief; D-27): random sequences of ITEM.CREATE and
/// INVENTORY_ADJUSTMENT CREATE, UPDATE, DISCARD, POST and, since milestone 2 step 9, REVERSE with random items, signed quantities, entered costs present
/// or absent, stock statuses, reason codes (Scrap included), posting dates across the Open periods and the Closed
/// period 1, two warehouses, and since milestone 2 step 10 (D-75) STOCK_STATUS_CHANGE CREATE, POST and REVERSE between the two
/// stock statuses, and since milestone 2 step 11 (D-75) MANUAL_JOURNAL CREATE, POST and REVERSE over four accounts, the clerk and the preparer, and since milestone 2 step 12 (D-76) LOT CREATE, BLOCK_LOT and RELEASE_LOT
/// with lot-tracked items beside the others and lines with a lot, interleaved with relay passes. A rejected command is a valid
/// outcome; an unhandled failure (500) is not. After every command every invariant query of db/invariants returns no
/// rows (I-01, I-02, I-03, I-04, I-06, I-08, I-09, I-15, I-16, I-17, I-18, I-19, I-20). Since MC-5 (merge controls task) the sequences also block, unblock,
/// deactivate and reactivate item company rows and warehouses and soft-close, reopen and close periods; every 422 carries a code its
/// command declares; every reversal takes back exactly the quantities its document moved; and a status change leaves the stock value of every item
/// unchanged (<see cref="StockWatch"/>). Since MC-4 costs and quantities are also drawn from a weighted set of edge values, and a
/// sequence runs in one of the companies of <see cref="PropertyCompany"/>. Since the retest fix release R2 (D-77) one sequence in five stocks an
/// item in a second company and runs some of its later steps there (RT-10), some items are in kilograms with fractional quantities (RT-11), every
/// posting and reversal is compared with a cost model that shares no code with the product (<see cref="CostModel"/>, RT-09), and after every
/// command no amount has more decimals than its currency (RR-74, RT-08). Since the hardening release H-2 (RR-149) the run states in advance every
/// refusal it can know (InvariantPropertyTests.Refusals.cs) and the reply must be that one, one sequence in four has four-eyes posting on (R-SEC-03), the stale
/// version is not always the next one, and fixed sequences prove for every seed what the random ones reach by chance. Each sequence starts from a fresh database cloned from a
/// migrated and seeded template. A failing run shrinks to the smallest failing sequence and
/// prints its seed and commands; THEMIS_PROPERTY_SEED reproduces it. The concurrent variant runs two sequences on the
/// same items at once: the invariants hold afterwards and no command retried after a deadlock (40P01), which R-LED-08
/// forbids; on failure it logs the seed and both command lists and does not shrink. THEMIS_PROPERTY_SEQUENCES sets
/// the number of sequences (200 by default; ci.yml passes 2,000 when a pull request changes a path that its sequences step
/// lists, and the long run workflow passes more). A failing sequence is also printed in the stored form
/// that <see cref="KnownFailureReplayTests"/> replays (MC-3).
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Invariant")]
public sealed partial class InvariantPropertyTests : IAsyncLifetime
{
    private const string Items = "/v1/kernel/items";
    private const string LotsRoute = "/v1/kernel/lots";
    private const string Adjustments = "/v1/kernel/inventory-adjustments";
    private const string StatusChanges = "/v1/kernel/stock-status-changes";
    private const string ManualJournals = "/v1/kernel/manual-journals";
    private const string ItemCompanies = "/v1/kernel/item-companies";
    private const string Warehouses = "/v1/kernel/warehouses";
    private const string Periods = "/v1/kernel/fiscal-periods";
    private const int DefaultSequences = 200;

    private static readonly int[] AllowedStatuses = [200, 400, 403, 404, 412, 422];

    private readonly PostgresFixture _db;
    private readonly ConcurrentDictionary<string, long> _outcomes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _checks = new(StringComparer.Ordinal);

    /// <summary>The outcomes and checks of the fixed sequences, apart from those above, so that no bar on the random sequences is met by a fixed one.</summary>
    private readonly ConcurrentDictionary<string, long> _fixedOutcomes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _fixedChecks = new(StringComparer.Ordinal);
    private string _template = string.Empty;

    /// <summary>The accounts of a journal line by index, in the chart all three companies share: 0 to 2 are not control accounts, 3 is (R-ACC-01).</summary>
    private Guid[] _accounts = [];

    public InvariantPropertyTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static int Sequences => Setting("THEMIS_PROPERTY_SEQUENCES", DefaultSequences);

    private static int Threads => Setting("THEMIS_PROPERTY_THREADS", 2);

    /// <summary>How many smaller sequences CsCheck may try to shrink a failing one; the shrunk sequence is the one reported.</summary>
    private static int ShrinkIterations => Setting("THEMIS_PROPERTY_SHRINK_ITERATIONS", 100);

    private static string Seed
    {
        get
        {
            string? configured = Environment.GetEnvironmentVariable("THEMIS_PROPERTY_SEED");
            return string.IsNullOrWhiteSpace(configured) ? new PCG((uint)Random.Shared.Next(), (ulong)Random.Shared.NextInt64()).ToString() : configured.Trim();
        }
    }

    public async ValueTask InitializeAsync()
    {
        _template = await _db.CreateSeededDatabaseAsync(Ct);
        string migrator = new NpgsqlConnectionStringBuilder(_template) { Username = "themis_migrator", Password = PostgresFixture.TestRolePassword }.ConnectionString;
        await ExecuteAsync(migrator, PropertyCompany.TemplateSql());

        // P11-10: the fixture has one account that is not a control account, and a journal needs more; they come from ACCOUNT.CREATE.
        await using PipelineTestHost host = await PipelineTestHost.StartAsync(_db, new NpgsqlConnectionStringBuilder(_template).Database);
        _accounts = [Milestone1GeneralLedgerFixture.AdjustmentAccountId, await AccountAsync("PROP-1"), await AccountAsync("PROP-2"), Milestone1GeneralLedgerFixture.InventoryAccountId];

        async Task<Guid> AccountAsync(string number) => (await AccountTestData.CreateAccountAsync(host, number, cancellationToken: Ct)).Id;
    }

    public async ValueTask DisposeAsync() => await _db.DropDatabaseAsync(_template, CancellationToken.None);

    // ---- the model -------------------------------------------------------------------------------------------------

    private enum Kind
    {
        CreateItem,
        Create,
        Update,
        Discard,
        Post,
        Reverse,
        StatusCreate,
        StatusPost,
        StatusReverse,
        JournalCreate,
        JournalPost,
        JournalReverse,
        LotCreate,
        LotBlock,
        LotRelease,
        ItemBlock,
        ItemUnblock,
        ItemDeactivate,
        ItemReactivate,
        WarehouseBlock,
        WarehouseUnblock,
        WarehouseDeactivate,
        WarehouseReactivate,
        PeriodSoftClose,
        PeriodReopen,
        PeriodClose,
        Relay,
        CreateItemCompany,
        FourEyesOn,
    }

    /// <summary>The command each kind sends; its declared errors are the only codes a 422 of that kind may carry.</summary>
    private static readonly Dictionary<Kind, Type> CommandOf = new()
    {
        [Kind.CreateItem] = typeof(CreateItem),
        [Kind.CreateItemCompany] = typeof(CreateItemCompany),
        [Kind.FourEyesOn] = typeof(SetSetting),
        [Kind.Create] = typeof(CreateInventoryAdjustment),
        [Kind.Update] = typeof(UpdateInventoryAdjustment),
        [Kind.Discard] = typeof(DiscardInventoryAdjustment),
        [Kind.Post] = typeof(PostInventoryAdjustment),
        [Kind.Reverse] = typeof(ReverseInventoryAdjustment),
        [Kind.StatusCreate] = typeof(CreateStockStatusChange),
        [Kind.StatusPost] = typeof(PostStockStatusChange),
        [Kind.StatusReverse] = typeof(ReverseStockStatusChange),
        [Kind.JournalCreate] = typeof(CreateManualJournal),
        [Kind.JournalPost] = typeof(PostManualJournal),
        [Kind.JournalReverse] = typeof(ReverseManualJournal),
        [Kind.LotCreate] = typeof(CreateLot),
        [Kind.LotBlock] = typeof(BlockLot),
        [Kind.LotRelease] = typeof(ReleaseLot),
        [Kind.ItemBlock] = typeof(BlockItemCompany),
        [Kind.ItemUnblock] = typeof(UnblockItemCompany),
        [Kind.ItemDeactivate] = typeof(DeactivateItemCompany),
        [Kind.ItemReactivate] = typeof(ReactivateItemCompany),
        [Kind.WarehouseBlock] = typeof(BlockWarehouse),
        [Kind.WarehouseUnblock] = typeof(UnblockWarehouse),
        [Kind.WarehouseDeactivate] = typeof(DeactivateWarehouse),
        [Kind.WarehouseReactivate] = typeof(ReactivateWarehouse),
        [Kind.PeriodSoftClose] = typeof(SoftCloseFiscalPeriod),
        [Kind.PeriodReopen] = typeof(ReopenFiscalPeriod),
        [Kind.PeriodClose] = typeof(CloseFiscalPeriod),
    };

    /// <summary>The route action of a lifecycle kind and whether it takes a reason.</summary>
    private static (string Action, bool Reason) LifecycleOf(Kind kind) => kind switch
    {
        Kind.ItemBlock or Kind.WarehouseBlock => ("block", true),
        Kind.ItemUnblock or Kind.WarehouseUnblock => ("unblock", false),
        Kind.ItemDeactivate or Kind.WarehouseDeactivate => ("deactivate", false),
        Kind.ItemReactivate or Kind.WarehouseReactivate => ("reactivate", false),
        Kind.PeriodSoftClose => ("soft-close", false),
        Kind.PeriodReopen => ("reopen", true),
        Kind.PeriodClose => ("close", false),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Not a lifecycle kind."),
    };

    private static string Fraction(int? thousandths) => thousandths is null ? string.Empty : $"(in kg and {thousandths} g)";

    /// <summary>
    /// A line as generated: the item by its index in the sequence's pool (resolved at run time to a created item, or to
    /// an unknown id when the pool is empty or the line says so), the warehouse as 0 (main), 1 (second) or none (the
    /// header's), the stock status and an optional entered unit cost; since milestone 2 step 12 the lot by its index (<see cref="RunState.LotOf"/>).
    /// <paramref name="Thousandths"/> are added to the quantity, away from zero, when the item is in kilograms, the unit with three decimals (RT-11).
    /// </summary>
    private sealed record LineSpec(int Item, bool UnknownItem, decimal Quantity, int? Warehouse, string StockStatus, decimal? EnteredUnitCost, int? Lot = null, int? Thousandths = null)
    {
        public override string ToString() =>
            $"{(UnknownItem ? "unknown-item" : $"item{Item}")} {Quantity.ToString(CultureInfo.InvariantCulture)}{Fraction(Thousandths)}{(Warehouse is null ? string.Empty : $" wh{Warehouse}")}{(StockStatus == "Available" ? string.Empty : " " + StockStatus)}{(EnteredUnitCost is null ? string.Empty : " @" + EnteredUnitCost.Value.ToString(CultureInfo.InvariantCulture))}{(Lot is null ? string.Empty : $" lot{Lot}")}";
    }

    private sealed record DraftSpec(string? ReasonCode, string? PostingDate, int? Warehouse, IReadOnlyList<LineSpec> Lines)
    {
        public override string ToString() => $"reason={ReasonCode ?? "none"} posting={PostingDate ?? "none"} wh={(Warehouse is null ? "none" : Warehouse.ToString())} lines=[{string.Join(" | ", Lines)}]";
    }

    /// <summary>A line of a stock status change as generated; <paramref name="To"/> is the other status, but for a case that repeats <paramref name="From"/> (a 400).</summary>
    private sealed record MoveSpec(int Item, decimal Quantity, int? Warehouse, string From, string To, int? Lot = null, int? Thousandths = null)
    {
        public override string ToString() => $"item{Item} {Quantity.ToString(CultureInfo.InvariantCulture)}{Fraction(Thousandths)}{(Warehouse is null ? string.Empty : $" wh{Warehouse}")} {From}->{To}{(Lot is null ? string.Empty : $" lot{Lot}")}";
    }

    private sealed record StatusSpec(string? ReasonCode, string? PostingDate, int? Warehouse, IReadOnlyList<MoveSpec> Lines)
    {
        public override string ToString() => $"reason={ReasonCode ?? "none"} posting={PostingDate ?? "none"} wh={(Warehouse is null ? "none" : Warehouse.ToString())} lines=[{string.Join(" | ", Lines)}]";
    }

    /// <summary>A line of a manual journal as generated: the account by its index and the signed amount, debit positive (D-15).</summary>
    private sealed record PostingSpec(int Account, decimal Amount)
    {
        public override string ToString() => $"account{Account} {Amount.ToString(CultureInfo.InvariantCulture)}";
    }

    private sealed record JournalSpec(string? PostingDate, IReadOnlyList<PostingSpec> Lines)
    {
        public override string ToString() => $"posting={PostingDate ?? "none"} lines=[{string.Join(" | ", Lines)}]";
    }

    /// <summary>
    /// A step; <paramref name="ReversalDate"/> is REVERSE's posting date, null for a missing one; <paramref name="Status"/> is the draft of a
    /// status change and <paramref name="Journal"/> that of a manual journal; <paramref name="Warehouse"/> and <paramref name="Period"/> are the row a lifecycle step targets (an item company row is
    /// the one of <paramref name="Item"/>); <paramref name="Company"/> is the index of the <see cref="PropertyCompany"/> the step runs in, null for SE01. <paramref name="LotTracked"/> makes the item of an ITEM.CREATE lot-tracked, and <paramref name="Lot"/> is the lot of
    /// <paramref name="Item"/> a lot step targets, by index (milestone 2 step 12); both are left out of a stored list that has none, and so is <paramref name="Kilograms"/>, which gives the item of an ITEM.CREATE the unit KGM (RT-11). <paramref name="Expect"/> is written by hand in a stored list only: the HTTP status the command must answer (MC-3);
    /// <paramref name="ExpectCosts"/> too: the signed cost of every entry the command must have written, by line (RT-17).
    /// <paramref name="StaleBy"/> is how far the version of a stale step is from the row's, null for the next one, and <paramref name="BySecond"/> sends an UPDATE or a
    /// POST as the second poster, who is neither the clerk nor the preparer (RR-149). A FourEyesOn step names its document type by its slot (<see cref="FourEyesKeys"/>).
    /// </summary>
    private sealed record Step(Kind Kind, int Item, int Slot, DraftSpec? Draft, bool StaleVersion, bool AsPreparer, string? ReversalDate = null, StatusSpec? Status = null, int? Expect = null, int? Company = null, int? Warehouse = null, int? Period = null, JournalSpec? Journal = null, bool? LotTracked = null, int? Lot = null, bool? Kilograms = null, IReadOnlyList<decimal>? ExpectCosts = null, int? StaleBy = null, bool? BySecond = null)
    {
        public bool OnStatusChange => Kind is Kind.StatusCreate or Kind.StatusPost or Kind.StatusReverse;

        public bool OnJournal => Kind is Kind.JournalCreate or Kind.JournalPost or Kind.JournalReverse;

        /// <summary>The user the step runs as; null for the clerk.</summary>
        [JsonIgnore]
        public string? Subject => AsPreparer ? TestUsers.PreparerSubject : BySecond == true ? PropertyCompany.SecondPosterSubject : null;

        private string As => AsPreparer ? " as preparer" : BySecond == true ? " as second poster" : string.Empty;

        private string Stale => !StaleVersion ? string.Empty : StaleBy is { } by ? $" stale version ({by.ToString("+0;-0", CultureInfo.InvariantCulture)})" : " stale version";

        /// <summary>The version the step sends for a row at <paramref name="current"/>: its own, or for a stale step another one, which is at least 1 and never the row's (R-API-02).</summary>
        public long VersionSent(long current) => !StaleVersion ? current : current + (StaleBy is { } by && current + by >= 1 ? by : 1);

        public override string ToString() => Kind switch
        {
            Kind.CreateItem => $"ITEM.CREATE item{Item}{(LotTracked == true ? " lot-tracked" : string.Empty)}{(Kilograms == true ? " in kilograms" : string.Empty)}{As}",
            Kind.Create => $"INVENTORY_ADJUSTMENT.CREATE slot{Slot} {Draft}",
            Kind.Update => $"INVENTORY_ADJUSTMENT.UPDATE slot{Slot}{Stale}{As} {Draft}",
            Kind.Discard => $"INVENTORY_ADJUSTMENT.DISCARD slot{Slot}{Stale}",
            Kind.Post => $"INVENTORY_ADJUSTMENT.POST slot{Slot}{Stale}{As}",
            Kind.Reverse => $"INVENTORY_ADJUSTMENT.REVERSE slot{Slot} posting={ReversalDate ?? "none"}{Stale}{As}",
            Kind.StatusCreate => $"STOCK_STATUS_CHANGE.CREATE slot{Slot} {Status}",
            Kind.StatusPost => $"STOCK_STATUS_CHANGE.POST slot{Slot}{Stale}{As}",
            Kind.StatusReverse => $"STOCK_STATUS_CHANGE.REVERSE slot{Slot} posting={ReversalDate ?? "none"}{Stale}{As}",
            Kind.JournalCreate => $"MANUAL_JOURNAL.CREATE slot{Slot} {Journal}",
            Kind.JournalPost => $"MANUAL_JOURNAL.POST slot{Slot}{Stale}{As}",
            Kind.JournalReverse => $"MANUAL_JOURNAL.REVERSE slot{Slot} posting={ReversalDate ?? "none"}{Stale}{As}",
            Kind.LotCreate or Kind.LotBlock or Kind.LotRelease => $"{CommandOf[Kind].GetCustomAttribute<CommandAttribute>()!.PermissionCode} item{Item} lot{Lot}{Stale}",
            Kind.Relay => "RELAY PASS",
            Kind.FourEyesOn => $"SETTING.SET {FourEyesKeys[Slot]} on",
            _ => $"{CommandOf[Kind].GetCustomAttribute<CommandAttribute>()!.PermissionCode} {(Period is not null ? $"period{Period}" : Warehouse is not null ? $"wh{Warehouse}" : $"item{Item}")}{Stale}",
        };
    }

    private sealed record Sequence(IReadOnlyList<Step> Steps)
    {
        /// <summary>One JSON object per command; a member the format does not know is refused, so a mistyped stored list fails.</summary>
        private static readonly JsonSerializerOptions StoredForm = new()
        {
            Converters = { new JsonStringEnumConverter() },
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            IgnoreReadOnlyProperties = true,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        };

        /// <summary>The list as a file of Invariants/known-failures holds it (MC-3): the commands themselves, not a seed, which a changed generator reads differently.</summary>
        public string ToStoredForm() => $"[\n{string.Join(",\n", Steps.Select(step => "  " + JsonSerializer.Serialize(step, StoredForm)))}\n]\n";

        public static Sequence FromStoredForm(string stored) => new(JsonSerializer.Deserialize<Step[]>(stored, StoredForm)!);

        /// <summary>The report of a failure: the readable list, then the stored form ready to paste.</summary>
        public string Report() => $"{this}{Environment.NewLine}Stored form for tests/Themis.Integration.Tests/Invariants/known-failures (MC-3):{Environment.NewLine}{ToStoredForm()}";

        public override string ToString()
        {
            StringBuilder text = new();
            text.Append(CultureInfo.InvariantCulture, $"{Steps.Count} command(s) in company {PropertyCompany.All[Steps.Count == 0 ? 0 : Steps[0].Company ?? 0].Code}:");
            for (int i = 0; i < Steps.Count; i++)
            {
                text.AppendLine().Append(CultureInfo.InvariantCulture, $"  {i + 1,3}. {Steps[i]}{(Steps[i].Company == Steps[0].Company ? string.Empty : $" in company {PropertyCompany.All[Steps[i].Company ?? 0].Code}")}");
            }

            return text.ToString();
        }
    }

    private static Gen<T> OneOf<T>(params T[] values) => Gen.Int[0, values.Length - 1].Select(index => values[index]);

    private static readonly Gen<int> ItemIndex = Gen.Int[0, 3];
    private static readonly Gen<int> SlotIndex = Gen.Int[0, 3];

    /// <summary>
    /// The edge values of an entered unit cost (MC-4), for a currency with two decimals and for one with none: cost 0, costs whose amount
    /// rounds to 0, exact halves (at quantity 1 and other odd quantities), the smallest unit of the currency and of the cost scale
    /// (numeric(28,10)), and the column limits: the largest amount of numeric(20,4), the half above it, and the largest unit cost.
    /// </summary>
    private static readonly Gen<decimal?> EdgeUnitCost = Gen.Frequency(
        (3, OneOf<decimal?>(0m)),
        (3, OneOf<decimal?>(0.001m, 0.004m, 0.0000000001m, 0.4m)),
        (4, OneOf<decimal?>(0.005m, 0.015m, 0.025m, 0.5m, 1.5m, 2.5m)),
        (2, OneOf<decimal?>(0.01m, 1m)),
        (1, OneOf<decimal?>(9999999999999999.99m, 9999999999999999m, 9999999999999999.995m, 999999999999999999.9999999999m)));

    /// <summary>The edge values of a quantity (MC-4): one piece in and out, so that an edge cost is also an edge amount, and the largest whole quantity of numeric(20,6).</summary>
    private static readonly Gen<decimal> EdgeQuantity = Gen.Frequency((5, Gen.Const(1m)), (3, Gen.Const(-1m)), (1, OneOf(99_999_999_999_999m, -99_999_999_999_999m)));

    private static readonly Gen<decimal> Quantity = Gen.Frequency(
        (3, EdgeQuantity),
        (8, Gen.Int[1, 60].Select(q => (decimal)q)),
        (3, Gen.Int[1, 60].Select(q => -(decimal)q)),
        (1, Gen.Int[100_000_000, 100_000_000].Select(q => (decimal)q)),
        (1, Gen.Int[1, 9].Select(tenths => tenths / 10m)));

    private static readonly Gen<decimal?> EnteredUnitCost = Gen.Frequency(
        (2, Gen.Const((decimal?)null)),
        (7, Gen.Int[0, 500].Select(c => (decimal?)(c / 100m))),
        (1, Gen.Int[1, 99_999].Select(c => (decimal?)(c / 10_000m))),
        (4, EdgeUnitCost));

    private static readonly Gen<string> StockStatus = Gen.Frequency((8, "Available"), (2, "Blocked"));

    private static readonly Gen<int?> LineWarehouse = Gen.Frequency((5, (int?)null), (3, 0), (2, 1));

    private static readonly Gen<bool> UnknownItem = Gen.Frequency((19, false), (1, true));

    /// <summary>An outbound line carries an entered cost in one case of ten, which R-INV-05 rejects; the other nine cost at the moving average.</summary>
    private static readonly Gen<bool> CostOnOutbound = Gen.Frequency((9, false), (1, true));

    /// <summary>One ITEM.CREATE in three makes a lot-tracked item (milestone 2 step 12, D-76).</summary>
    private static readonly Gen<bool?> LotTracked = Gen.Frequency((2, (bool?)null), (1, true));

    /// <summary>One ITEM.CREATE in three makes an item in kilograms (RT-11).</summary>
    private static readonly Gen<bool?> Kilograms = Gen.Frequency((2, (bool?)null), (1, true));

    /// <summary>The fraction of a kilogram a line adds to its whole quantity, one line in two (RT-11); an item in pieces ignores it.</summary>
    private static readonly Gen<int?> Thousandths = Gen.Frequency((2, Gen.Const((int?)null)), (1, OneOf<int?>(1, 125, 500, 999)), (1, Gen.Int[1, 999].Select(grams => (int?)grams)));

    /// <summary>The index of a lot number that a line uses for a lot of another item, or for an unknown lot when no other item has one.</summary>
    private const int ForeignLot = 9;

    /// <summary>The lot of a line: mostly the first or second lot of its item, sometimes none, which a lot-tracked item is refused for, or one that is not the item's (D-76).</summary>
    private static readonly Gen<int?> LineLot = Gen.Frequency((9, (int?)0), (4, 1), (2, null), (1, ForeignLot));

    private static readonly Gen<LineSpec> Line = Gen.Select(Gen.Select(ItemIndex, UnknownItem), Quantity, LineWarehouse, StockStatus, EnteredUnitCost, CostOnOutbound, LineLot, Thousandths,
        (item, quantity, warehouse, status, cost, costOnOutbound, lot, thousandths) => new LineSpec(item.Item1, item.Item2, quantity, warehouse, status, quantity < 0 && !costOnOutbound ? null : cost, lot, thousandths));

    private static readonly Gen<string?> ReasonCode = Gen.Frequency((14, "CountDifference"), (1, "Scrap"), (1, (string?)null), (1, "Other"));

    private static readonly Gen<string?> PostingDate = Gen.Frequency(
        (14, Gen.Int[2, 12].Select(month => (string?)$"2026-{month:00}-15")),
        (1, Gen.Const<string?>("2026-01-15")),
        (1, Gen.Const((string?)null)),
        (1, Gen.Const<string?>("2027-03-01")));

    /// <summary>REVERSE's posting date: mostly December, which no original lies after, else as a posting's, so that dates before the original, in the Closed period and in no period occur (R-LED-04).</summary>
    private static readonly Gen<string?> ReversalDate = Gen.Frequency((6, Gen.Const<string?>("2026-12-20")), (3, PostingDate));

    private static readonly Gen<int?> HeaderWarehouse = Gen.Frequency((6, (int?)0), (3, 1), (1, null));

    private static readonly Gen<DraftSpec> Draft = Gen.Select(ReasonCode, PostingDate, HeaderWarehouse, Line.List[1, 3], (reason, date, warehouse, lines) => new DraftSpec(reason, date, warehouse, lines));

    private static readonly Gen<bool> Stale = Gen.Frequency((9, false), (1, true));

    /// <summary>How far a stale version is from the row's (RR-149): the next one, the one before, or one further off; an older version than 1 becomes the next one.</summary>
    private static readonly Gen<int?> StaleBy = OneOf<int?>(null, -1, 2, 1000);
    private static readonly Gen<bool> Preparer = Gen.Frequency((9, false), (1, true));

    /// <summary>Two lines in three move Available stock to Blocked, the rest back; one in twenty names the same status twice.</summary>
    private static readonly Gen<MoveSpec> Move = Gen.Select(ItemIndex, Gen.Frequency((6, Gen.Int[1, 10].Select(q => (decimal)q)), (1, Gen.Int[40, 200].Select(q => (decimal)q))), LineWarehouse, Gen.Frequency((2, "Available"), (1, "Blocked")), Gen.Frequency((19, false), (1, true)), LineLot, Thousandths,
        (item, quantity, warehouse, from, same, lot, thousandths) => new MoveSpec(item, quantity, warehouse, from, same == (from == "Available") ? "Available" : "Blocked", lot, thousandths));

    private static readonly Gen<StatusSpec> StatusDraft = Gen.Select(Gen.Frequency((8, "QualityHold"), (3, "Damaged"), (3, "Release"), (1, "Other"), (1, (string?)null)), PostingDate, HeaderWarehouse, Move.List[1, 3],
        (reason, date, warehouse, lines) => new StatusSpec(reason, date, warehouse, lines));

    /// <summary>The amount of a journal line: whole, with the two decimals SEK has and the test currency without decimals refuses (R-MON-02), or with three, which every company refuses.</summary>
    private static readonly Gen<decimal> JournalAmount = Gen.Select(Gen.Frequency((6, Gen.Int[1, 5_000].Select(amount => (decimal)amount)), (3, Gen.Int[1, 99_999].Select(amount => amount / 100m)), (1, Gen.Int[1, 9].Select(amount => amount / 1_000m))), Gen.Bool,
        (amount, debit) => debit ? amount : -amount);

    /// <summary>One line in twelve is on the control account, which POST refuses (R-ACC-01).</summary>
    private static readonly Gen<int> JournalAccount = Gen.Frequency((11, Gen.Int[0, 2]), (1, Gen.Const(3)));

    /// <summary>One to four lines and the last one that balances them, left out in one journal of six, which is then refused (R-LED-02).</summary>
    private static readonly Gen<JournalSpec> JournalDraft = Gen.Select(PostingDate, Gen.Select(JournalAccount, JournalAmount, (account, amount) => new PostingSpec(account, amount)).List[1, 4], JournalAccount, Gen.Frequency((5, true), (1, false)),
        (date, lines, account, balanced) => new JournalSpec(date, balanced ? [.. lines, new PostingSpec(account, -lines.Sum(line => line.Amount))] : lines));

    private static readonly Gen<Step> StepGen = Gen.Frequency(
        (3, Gen.Select(ItemIndex, Preparer, LotTracked, Kilograms, (item, preparer, tracked, kilograms) => new Step(Kind.CreateItem, item, 0, null, false, preparer, LotTracked: tracked, Kilograms: kilograms))),
        (1, ItemIndex.Select(item => new Step(Kind.CreateItemCompany, item, 0, null, false, false))),
        (4, Gen.Select(SlotIndex, Draft, (slot, draft) => new Step(Kind.Create, 0, slot, draft, false, false))),
        (2, Gen.Select(SlotIndex, Draft, Stale, (slot, draft, stale) => new Step(Kind.Update, 0, slot, draft, stale, false))),
        (1, Gen.Select(SlotIndex, Stale, (slot, stale) => new Step(Kind.Discard, 0, slot, null, stale, false))),
        (5, Gen.Select(SlotIndex, Stale, Preparer, (slot, stale, preparer) => new Step(Kind.Post, 0, slot, null, stale, preparer))),
        (4, Gen.Select(SlotIndex, Stale, Preparer, ReversalDate, (slot, stale, preparer, date) => new Step(Kind.Reverse, 0, slot, null, stale, preparer, date))),
        (4, Gen.Select(SlotIndex, StatusDraft, (slot, draft) => new Step(Kind.StatusCreate, 0, slot, null, false, false, Status: draft))),
        (4, Gen.Select(SlotIndex, Stale, Preparer, (slot, stale, preparer) => new Step(Kind.StatusPost, 0, slot, null, stale, preparer))),
        (3, Gen.Select(SlotIndex, Stale, Preparer, ReversalDate, (slot, stale, preparer, date) => new Step(Kind.StatusReverse, 0, slot, null, stale, preparer, date))),
        (2, Gen.Select(SlotIndex, JournalDraft, (slot, draft) => new Step(Kind.JournalCreate, 0, slot, null, false, false, Journal: draft))),
        (2, Gen.Select(SlotIndex, Stale, Preparer, (slot, stale, preparer) => new Step(Kind.JournalPost, 0, slot, null, stale, preparer))),
        (2, Gen.Select(SlotIndex, Stale, Preparer, ReversalDate, (slot, stale, preparer, date) => new Step(Kind.JournalReverse, 0, slot, null, stale, preparer, date))),
        (3, Gen.Select(ItemIndex, Gen.Frequency((3, Kind.LotCreate), (1, Kind.LotBlock), (1, Kind.LotRelease)), Gen.Int[0, 1], Stale, (item, kind, lot, stale) => new Step(kind, item, 0, null, kind != Kind.LotCreate && stale, false, Lot: lot))),
        (2, Gen.Const(new Step(Kind.Relay, 0, 0, null, false, false))),
        (2, Gen.Select(ItemIndex, OneOf(Kind.ItemBlock, Kind.ItemUnblock, Kind.ItemDeactivate, Kind.ItemReactivate), Stale, (item, kind, stale) => new Step(kind, item, 0, null, stale, false))),
        (2, Gen.Select(Gen.Frequency((1, 0), (3, 1)), OneOf(Kind.WarehouseBlock, Kind.WarehouseUnblock, Kind.WarehouseDeactivate, Kind.WarehouseReactivate), Stale, (warehouse, kind, stale) => new Step(kind, 0, 0, null, stale, false, Warehouse: warehouse))),
        (2, Gen.Select(Gen.Frequency((4, Gen.Const(2)), (2, Gen.Const(3)), (3, Gen.Int[1, 12])), OneOf(Kind.PeriodSoftClose, Kind.PeriodReopen, Kind.PeriodClose), Stale, (period, kind, stale) => new Step(kind, 0, 0, null, stale, false, Period: period))));

    /// <summary>
    /// One sequence in four stocks an item and posts a status change of it before its random steps (milestone 2 step 10): a move needs
    /// stock of the same item in the same warehouse, which random drafts alone almost never line up, so REVERSE would find nothing Posted.
    /// </summary>
    private static readonly Gen<Step[]> StatusOpening = Gen.Frequency(
        (3, Gen.Const(Array.Empty<Step>())),
        (1, Gen.Select(ItemIndex, SlotIndex, Gen.Int[1, 10], Gen.Bool, (item, slot, quantity, andBack) => new[]
        {
            new Step(Kind.CreateItem, item, 0, null, false, false),
            new Step(Kind.Create, 0, slot, new DraftSpec("CountDifference", "2026-02-15", 0, [new LineSpec(item, false, 20m, null, "Available", 2.35m)]), false, false),
            new Step(Kind.Post, 0, slot, null, false, false),
            new Step(Kind.StatusCreate, 0, slot, null, false, false, Status: new StatusSpec("QualityHold", "2026-03-15", 0, andBack ? [new MoveSpec(item, quantity, null, "Available", "Blocked"), new MoveSpec(item, 1m, null, "Blocked", "Available")] : [new MoveSpec(item, quantity, null, "Available", "Blocked")])),
            new Step(Kind.StatusPost, 0, slot, null, false, false),
        })));

    /// <summary>One sequence in eight empties stock of zero value and reverses that (MC-4), the case of the defect that reached main on 2026-12-23.</summary>
    private static readonly Gen<Step[]> ZeroValueOpening = Gen.Frequency(
        (7, Gen.Const(Array.Empty<Step>())),
        (1, Gen.Select(ItemIndex, SlotIndex, Gen.Int[1, 10], (item, slot, quantity) => new[]
        {
            new Step(Kind.CreateItem, item, 0, null, false, false),
            new Step(Kind.Create, 0, slot, new DraftSpec("CountDifference", "2026-02-15", 0, [new LineSpec(item, false, quantity, null, "Available", 0m)]), false, false),
            new Step(Kind.Post, 0, slot, null, false, false),
            new Step(Kind.Create, 0, slot, new DraftSpec("CountDifference", "2026-03-15", 0, [new LineSpec(item, false, -quantity, null, "Available", null)]), false, false),
            new Step(Kind.Post, 0, slot, null, false, false),
            new Step(Kind.Reverse, 0, slot, null, false, false, "2026-12-20"),
        })));

    /// <summary>One sequence in four posts a balanced manual journal before its random steps (milestone 2 step 11), so that a later JournalReverse finds one Posted.</summary>
    private static readonly Gen<Step[]> JournalOpening = Gen.Frequency(
        (3, Gen.Const(Array.Empty<Step>())),
        (1, Gen.Select(SlotIndex, Gen.Int[0, 2], Gen.Int[1, 5_000], (slot, account, amount) => new[]
        {
            new Step(Kind.JournalCreate, 0, slot, null, false, false, Journal: new JournalSpec("2026-03-15", [new PostingSpec(account, amount), new PostingSpec((account + 1) % 3, -amount)])),
            new Step(Kind.JournalPost, 0, slot, null, false, false),
        })));

    /// <summary>
    /// One sequence in six stocks two lots of a lot-tracked item and posts a status change of the first before its random steps (milestone 2
    /// step 12), because an item, its lot and stock of that lot rarely line up by chance.
    /// </summary>
    private static readonly Gen<Step[]> LotOpening = Gen.Frequency(
        (5, Gen.Const(Array.Empty<Step>())),
        (1, Gen.Select(ItemIndex, SlotIndex, Gen.Int[1, 10], (item, slot, quantity) => new[]
        {
            new Step(Kind.CreateItem, item, 0, null, false, false, LotTracked: true),
            new Step(Kind.LotCreate, item, 0, null, false, false, Lot: 0),
            new Step(Kind.LotCreate, item, 0, null, false, false, Lot: 1),
            new Step(Kind.Create, 0, slot, new DraftSpec("CountDifference", "2026-02-15", 0, [new LineSpec(item, false, 20m, null, "Available", 2.35m, 0), new LineSpec(item, false, 7m, null, "Available", 1.1m, 1)]), false, false),
            new Step(Kind.Post, 0, slot, null, false, false),
            new Step(Kind.StatusCreate, 0, slot, null, false, false, Status: new StatusSpec("QualityHold", "2026-03-15", 0, [new MoveSpec(item, quantity, null, "Available", "Blocked", 0)])),
            new Step(Kind.StatusPost, 0, slot, null, false, false),
        })));

    /// <summary>
    /// One sequence in five takes one row through its states in order (MC-5), because random steps alone rarely line up a CLOSE after a
    /// SOFT_CLOSE or a REACTIVATE after a DEACTIVATE of the same row.
    /// </summary>
    private static readonly Gen<Step[]> LifecycleOpening = Gen.Frequency(
        (12, Gen.Const(Array.Empty<Step>())),
        (1, Gen.Const(new[] { Kind.PeriodSoftClose, Kind.PeriodReopen, Kind.PeriodSoftClose, Kind.PeriodClose }.Select(kind => new Step(kind, 0, 0, null, false, false, Period: 2)).ToArray())),
        (1, ItemIndex.Select(item => new[] { Kind.ItemBlock, Kind.ItemUnblock, Kind.ItemDeactivate, Kind.ItemReactivate }.Select(kind => new Step(kind, item, 0, null, false, false)).ToArray())),
        (1, Gen.Const(new[] { Kind.WarehouseBlock, Kind.WarehouseUnblock, Kind.WarehouseDeactivate, Kind.WarehouseReactivate }.Select(kind => new Step(kind, 0, 0, null, false, false, Warehouse: 1)).ToArray())));

    /// <summary>
    /// One sequence in four switches four-eyes posting on for all three document types after its other openings (RR-149; R-SEC-03, D-62), in the company of
    /// the sequence; the second poster then sends most of its later POST steps.
    /// </summary>
    private static readonly Gen<Step[]> FourEyesOpening = Gen.Frequency(
        (3, Gen.Const(Array.Empty<Step>())),
        (1, Gen.Const(Enumerable.Range(0, 3).Select(type => new Step(Kind.FourEyesOn, 0, type, null, false, false)).ToArray())));

    /// <summary>The placeholder an opening gives a step of the second company; <see cref="InCompanies"/> replaces it.</summary>
    private const int Second = 1;

    /// <summary>
    /// One sequence in five stocks one item in two companies at different costs and issues from both (RT-10), because the item, its row in the
    /// second company and stock in both never line up by chance. The later steps of such a sequence run in either company.
    /// </summary>
    private static readonly Gen<Step[]> TwoCompanyOpening = Gen.Frequency(
        (4, Gen.Const(Array.Empty<Step>())),
        (1, Gen.Select(ItemIndex, SlotIndex, Kilograms, Gen.Int[1, 9], Thousandths, EdgeUnitCost, (item, slot, kilograms, quantity, thousandths, cost) => new[]
        {
            new Step(Kind.CreateItem, item, 0, null, false, false, Kilograms: kilograms),
            new Step(Kind.CreateItemCompany, item, 0, null, false, false, Company: Second),
            new Step(Kind.Create, 0, slot, new DraftSpec("CountDifference", "2026-02-15", 0, [new LineSpec(item, false, 20m, null, "Available", 2.35m, Thousandths: thousandths)]), false, false),
            new Step(Kind.Post, 0, slot, null, false, false),
            new Step(Kind.Create, 0, slot, new DraftSpec("CountDifference", "2026-02-15", 0, [new LineSpec(item, false, 10m, null, "Available", cost)]), false, false, Company: Second),
            new Step(Kind.Post, 0, slot, null, false, false, Company: Second),
            new Step(Kind.Create, 0, slot, new DraftSpec("CountDifference", "2026-03-15", 0, [new LineSpec(item, false, -quantity, null, "Available", null, Thousandths: thousandths)]), false, false),
            new Step(Kind.Post, 0, slot, null, false, false),
            new Step(Kind.Create, 0, slot, new DraftSpec("CountDifference", "2026-03-15", 0, [new LineSpec(item, false, -quantity, null, "Available", null)]), false, false, Company: Second),
            new Step(Kind.Post, 0, slot, null, false, false, Company: Second),
        })));

    /// <summary>Puts the steps of an opening or a fixed list in their companies: those marked <see cref="Second"/> in the company after <paramref name="first"/>, the others in it.</summary>
    private static IEnumerable<Step> InCompanies(IEnumerable<Step> steps, int? first)
    {
        int second = ((first ?? 0) + 1) % PropertyCompany.All.Count;
        return steps.Select(step => step with { Company = step.Company == Second ? second : first });
    }

    /// <summary>
    /// The cases of costing a random run may miss, once in every company with their answers (RT-09, RT-10, RT-11): a reversal of a document that
    /// took out before it brought in, whose cost depends on the order the lines are undone in (D-74); one item stocked in two companies and moved
    /// in each after the other; an item in kilograms, posted, moved between the statuses and reversed in fractions; and exact halves in and out.
    /// </summary>
    private static readonly Step[] EveryCostStep =
    [
        new(Kind.CreateItem, 0, 0, null, false, false, Expect: 200),
        new(Kind.CreateItemCompany, 0, 0, null, false, false, Company: Second, Expect: 200),
        new(Kind.CreateItemCompany, 0, 0, null, false, false, Company: Second, Expect: 422),
        new(Kind.Create, 0, 0, new DraftSpec("CountDifference", "2026-02-15", 0, [new LineSpec(0, false, 10m, null, "Available", 1m)]), false, false, Expect: 200),
        new(Kind.Post, 0, 0, null, false, false, Expect: 200, ExpectCosts: [10m]),
        new(Kind.Create, 0, 0, new DraftSpec("CountDifference", "2026-02-15", 0, [new LineSpec(0, false, 7m, null, "Available", 3m)]), false, false, Company: Second, Expect: 200),
        new(Kind.Post, 0, 0, null, false, false, Company: Second, Expect: 200, ExpectCosts: [21m]),
        new(Kind.Create, 0, 1, new DraftSpec("CountDifference", "2026-03-15", 0, [new LineSpec(0, false, -4m, null, "Available", null), new LineSpec(0, false, 6m, null, "Available", 2m)]), false, false, Expect: 200),
        new(Kind.Post, 0, 1, null, false, false, Expect: 200, ExpectCosts: [-4m, 12m]),
        new(Kind.Create, 0, 1, new DraftSpec("CountDifference", "2026-03-15", 0, [new LineSpec(0, false, -2m, null, "Available", null)]), false, false, Company: Second, Expect: 200),
        new(Kind.Post, 0, 1, null, false, false, Company: Second, Expect: 200, ExpectCosts: [-6m]),
        // First the 4 come back at 4, so 16 are worth 22 and the 6 leave at 8.25; the other way round they would leave at 9.
        new(Kind.Reverse, 0, 1, null, false, false, "2026-12-20", Expect: 200),
        new(Kind.Reverse, 0, 1, null, false, false, "2026-12-20", Company: Second, Expect: 200, ExpectCosts: [6m]),
        new(Kind.CreateItem, 1, 0, null, false, false, Expect: 200, Kilograms: true),
        new(Kind.Create, 0, 2, new DraftSpec("CountDifference", "2026-02-15", 0, [new LineSpec(1, false, 2m, null, "Available", 4m, Thousandths: 500)]), false, false, Expect: 200),
        new(Kind.Post, 0, 2, null, false, false, Expect: 200, ExpectCosts: [10m]),
        new(Kind.Create, 0, 3, new DraftSpec("CountDifference", "2026-03-15", 0, [new LineSpec(1, false, -1m, null, "Available", null, Thousandths: 125)]), false, false, Expect: 200),
        new(Kind.Post, 0, 3, null, false, false, Expect: 200),
        new(Kind.StatusCreate, 0, 0, null, false, false, Status: new StatusSpec("QualityHold", "2026-04-15", 0, [new MoveSpec(1, 1m, null, "Available", "Blocked", Thousandths: 250)]), Expect: 200),
        new(Kind.StatusPost, 0, 0, null, false, false, Expect: 200, ExpectCosts: [0m, 0m]),
        new(Kind.StatusReverse, 0, 0, null, false, false, "2026-12-20", Expect: 200, ExpectCosts: [0m, 0m]),
        new(Kind.Reverse, 0, 3, null, false, false, "2026-12-20", Expect: 200),
        new(Kind.Reverse, 0, 2, null, false, false, "2026-12-20", Expect: 200, ExpectCosts: [-10m]),
        // Exact halves of a cent, in at 2.125 and out at 6.03 / 6: each company rounds them in its own mode and decimals (RR-74, RT-08).
        new(Kind.CreateItem, 2, 0, null, false, false, Expect: 200),
        new(Kind.CreateItem, 3, 0, null, false, false, Expect: 200),
        new(Kind.Create, 0, 2, new DraftSpec("CountDifference", "2026-02-15", 0, [new LineSpec(2, false, 6m, null, "Available", 1.005m), new LineSpec(3, false, 1m, null, "Available", 2.125m)]), false, false, Expect: 200),
        new(Kind.Post, 0, 2, null, false, false, Expect: 200),
        new(Kind.Create, 0, 3, new DraftSpec("CountDifference", "2026-03-15", 0, [new LineSpec(2, false, -1m, null, "Available", null)]), false, false, Expect: 200),
        new(Kind.Post, 0, 3, null, false, false, Expect: 200),
        // 2 over 3 pieces is 0.6666666666..., so the average rounds up in its tenth decimal and a truncated one fails for every seed (RR-149).
        new(Kind.CreateItem, 4, 0, null, false, false, Expect: 200),
        new(Kind.Create, 0, 3, new DraftSpec("CountDifference", "2026-04-15", 0, [new LineSpec(4, false, 3m, null, "Available", 0.6666666667m)]), false, false, Expect: 200),
        new(Kind.Post, 0, 3, null, false, false, Expect: 200, ExpectCosts: [2m]),
    ];

    /// <summary>
    /// Every lifecycle command once with success and, for each kind of row, once refused, around a posting, a status change and their reversals
    /// (MC-5); then a manual journal posted and reversed, and one refused on each (milestone 2 step 11, P11-10); then a lot
    /// created, blocked and released around a posting and a status change of it and their reversals, each lot command also refused once
    /// (milestone 2 step 12, D-76). Each step expects its answer. The random run starts with it in every company.
    /// </summary>
    private static readonly Step[] EveryLifecycleStep =
    [
        new(Kind.CreateItem, 0, 0, null, false, false, Expect: 200),
        new(Kind.ItemBlock, 0, 0, null, false, false, Expect: 200),
        new(Kind.ItemBlock, 0, 0, null, false, false, Expect: 422),
        new(Kind.ItemUnblock, 0, 0, null, false, false, Expect: 200),
        new(Kind.ItemDeactivate, 0, 0, null, false, false, Expect: 200),
        new(Kind.ItemReactivate, 0, 0, null, false, false, Expect: 200),
        new(Kind.WarehouseBlock, 0, 0, null, false, false, Expect: 422, Warehouse: 0),
        new(Kind.WarehouseBlock, 0, 0, null, false, false, Expect: 200, Warehouse: 1),
        new(Kind.WarehouseUnblock, 0, 0, null, false, false, Expect: 200, Warehouse: 1),
        new(Kind.WarehouseDeactivate, 0, 0, null, false, false, Expect: 200, Warehouse: 1),
        new(Kind.WarehouseReactivate, 0, 0, null, false, false, Expect: 200, Warehouse: 1),
        // 5 at 0.5 is an exact half without currency decimals (MC-4).
        new(Kind.Create, 0, 0, new DraftSpec("CountDifference", "2026-02-15", 0, [new LineSpec(0, false, 5m, null, "Available", 0.5m)]), false, false, Expect: 200),
        new(Kind.Post, 0, 0, null, false, false, Expect: 200),
        new(Kind.ItemDeactivate, 0, 0, null, false, false, Expect: 422),
        new(Kind.StatusCreate, 0, 0, null, false, false, Status: new StatusSpec("QualityHold", "2026-03-15", 0, [new MoveSpec(0, 3m, null, "Available", "Blocked")]), Expect: 200),
        new(Kind.StatusPost, 0, 0, null, false, false, Expect: 200),
        new(Kind.PeriodSoftClose, 0, 0, null, false, false, Expect: 200, Period: 2),
        new(Kind.PeriodReopen, 0, 0, null, false, false, Expect: 200, Period: 2),
        new(Kind.PeriodSoftClose, 0, 0, null, false, false, Expect: 200, Period: 2),
        new(Kind.PeriodSoftClose, 0, 0, null, false, false, Expect: 422, Period: 2),
        new(Kind.PeriodClose, 0, 0, null, false, false, Expect: 200, Period: 2),
        new(Kind.StatusReverse, 0, 0, null, false, false, "2026-12-20", Expect: 200),
        new(Kind.Reverse, 0, 0, null, false, false, "2026-12-20", Expect: 200),
        new(Kind.JournalCreate, 0, 0, null, false, false, Journal: new JournalSpec("2026-04-15", [new PostingSpec(0, 1500m), new PostingSpec(1, -1000m), new PostingSpec(2, -500m)]), Expect: 200),
        new(Kind.JournalPost, 0, 0, null, false, false, Expect: 200),
        new(Kind.JournalReverse, 0, 0, null, false, false, "2026-04-14", Expect: 422),
        new(Kind.JournalReverse, 0, 0, null, false, false, "2026-12-20", Expect: 200),
        new(Kind.JournalCreate, 0, 1, null, false, false, Journal: new JournalSpec("2026-04-15", [new PostingSpec(0, 5m), new PostingSpec(3, -5m)]), Expect: 200),
        new(Kind.JournalPost, 0, 1, null, false, false, Expect: 422),
        new(Kind.JournalCreate, 0, 2, null, false, false, Journal: new JournalSpec("2026-05-15", [new PostingSpec(1, -7m), new PostingSpec(2, 7m)]), Expect: 200),
        new(Kind.JournalPost, 0, 2, null, false, false, Expect: 200),
        new(Kind.CreateItem, 1, 0, null, false, false, Expect: 200, LotTracked: true),
        new(Kind.LotCreate, 0, 0, null, false, false, Expect: 422, Lot: 0),
        new(Kind.LotCreate, 1, 0, null, false, false, Expect: 200, Lot: 0),
        new(Kind.LotCreate, 1, 0, null, false, false, Expect: 422, Lot: 0),
        new(Kind.LotCreate, 1, 0, null, false, false, Expect: 200, Lot: 1),
        new(Kind.Create, 0, 1, new DraftSpec("CountDifference", "2026-03-15", 0, [new LineSpec(1, false, 5m, null, "Available", 2m, 0), new LineSpec(1, false, 4m, null, "Available", 3m, 1)]), false, false, Expect: 200),
        new(Kind.Post, 0, 1, null, false, false, Expect: 200),
        // Both lots together hold 9, the first only 5 (R-INV-03 per lot).
        new(Kind.Create, 0, 2, new DraftSpec("CountDifference", "2026-04-15", 0, [new LineSpec(1, false, -6m, null, "Available", null, 0)]), false, false, Expect: 200),
        new(Kind.Post, 0, 2, null, false, false, Expect: 422),
        new(Kind.Create, 0, 3, new DraftSpec("CountDifference", "2026-04-15", 0, [new LineSpec(1, false, 1m, null, "Available", 2m)]), false, false, Expect: 200),
        new(Kind.Post, 0, 3, null, false, false, Expect: 422),
        new(Kind.LotBlock, 1, 0, null, false, false, Expect: 200, Lot: 0),
        new(Kind.LotBlock, 1, 0, null, false, false, Expect: 422, Lot: 0),
        new(Kind.StatusCreate, 0, 1, null, false, false, Status: new StatusSpec("QualityHold", "2026-04-15", 0, [new MoveSpec(1, 3m, null, "Available", "Blocked", 0)]), Expect: 200),
        new(Kind.StatusPost, 0, 1, null, false, false, Expect: 200),
        new(Kind.LotRelease, 1, 0, null, false, false, Expect: 200, Lot: 0),
        new(Kind.LotRelease, 1, 0, null, false, false, Expect: 422, Lot: 0),
        new(Kind.StatusReverse, 0, 1, null, false, false, "2026-12-20", Expect: 200),
        new(Kind.Reverse, 0, 1, null, false, false, "2026-12-20", Expect: 200),
    ];

    /// <summary>Half of the sequences run in SE01, a quarter each in the company without currency decimals and in the one that rounds halves away from zero (MC-4).</summary>
    private static readonly Gen<int?> CompanyIndex = Gen.Frequency((2, (int?)null), (1, 1), (1, 2));

    /// <summary>A sequence opens with one to three ITEM.CREATE steps and one CREATE, so that the later commands find items and a draft, in one case of four with a posted status change, in one of four with a posted manual journal, in one of six with stock of two lots, in one of five with an item stocked in two companies, in some with one of the other openings above, and goes on with up to 22 random steps.</summary>
    private static readonly Gen<Sequence> SequenceGen = Gen.Select(
        Gen.Select(ItemIndex, Preparer, LotTracked, Kilograms, (item, preparer, tracked, kilograms) => new Step(Kind.CreateItem, item, 0, null, false, preparer, LotTracked: tracked, Kilograms: kilograms)).List[1, 3],
        Gen.Select(SlotIndex, Draft, (slot, draft) => new Step(Kind.Create, 0, slot, draft, false, false)),
        Gen.Select(ZeroValueOpening, LifecycleOpening, StatusOpening, JournalOpening, LotOpening, TwoCompanyOpening, FourEyesOpening, (zeroValue, lifecycle, status, journal, lot, twoCompanies, fourEyes) => (Step[])[.. zeroValue, .. lifecycle, .. status, .. journal, .. lot, .. twoCompanies, .. fourEyes]),
        Gen.Select(StepGen, Gen.Frequency((2, false), (1, true)), Gen.Frequency((3, true), (1, false)), StaleBy, (step, elsewhere, second, staleBy) => (Step: step.StaleVersion ? step with { StaleBy = staleBy } : step, Elsewhere: elsewhere, Second: second)).List[0, 22],
        CompanyIndex,
        (items, draft, opening, steps, company) => new Sequence([.. InCompanies(
            items.Append(draft).Concat(opening).Concat(steps.Select(row => ToSecondPoster(row.Elsewhere && opening.Any(step => step.Company == Second) ? row.Step with { Company = Second } : row.Step, row.Second && opening.Any(step => step.Kind == Kind.FourEyesOn)))), company)]));

    /// <summary>With four-eyes on, three POST steps in four come from the second poster, and so do three UPDATE steps in four, after which that user may not post either.</summary>
    private static Step ToSecondPoster(Step step, bool second) =>
        second && !step.AsPreparer && (step.Kind is Kind.Post or Kind.StatusPost or Kind.JournalPost or Kind.Update) ? step with { BySecond = true } : step;

    // ---- the properties --------------------------------------------------------------------------------------------

    [Fact]
    public async Task Random_command_sequences_through_the_pipeline_keep_I_01_I_02_I_03_I_04_I_06_I_08_I_09_I_15_I_16_I_17_I_18_and_I_19_true_after_every_command()
    {
        string seed = Seed;
        int sequences = Sequences;
        int threads = Threads;
        TestContext.Current.TestOutputHelper?.WriteLine($"THEMIS_PROPERTY_SEED={seed} THEMIS_PROPERTY_SEQUENCES={sequences} THEMIS_PROPERTY_THREADS={threads}");

        // MC-4, MC-5: one fixed sequence per company first, so that what the run must have exercised does not depend on the seed.
        foreach (PropertyCompany company in PropertyCompany.All)
        {
            await RunFixedAsync(nameof(EveryLifecycleStep), EveryLifecycleStep.Select(step => step with { Company = company.Index }));
            await RunFixedAsync(nameof(EveryCostStep), InCompanies(EveryCostStep, company.Index));
            await RunFixedAsync(nameof(EveryFourEyesStep), EveryFourEyesStep.Select(step => step with { Company = company.Index }));
        }

        // The run is deterministic from its seed: the seed itself is the first sequence, every further sequence has a seed
        // drawn from it. A failing sequence is handed to CsCheck under its own seed, which regenerates it and shrinks it
        // within the shrink budget; the exception names the shrunk sequence's seed, which reproduces it as the first
        // sequence of the next run.
        PCG master = PCG.Parse(seed);
        List<string> caseSeeds = [seed];
        while (caseSeeds.Count < sequences)
        {
            caseSeeds.Add(new PCG(master.Next(), master.Next64()).ToString());
        }

        try
        {
            // A failing sequence stops the loop from starting further ones; its exception, with the seed and the shrunk commands, is the test's failure.
            await Parallel.ForEachAsync(caseSeeds, new ParallelOptions { MaxDegreeOfParallelism = threads, CancellationToken = Ct }, async (caseSeed, token) =>
            {
                Sequence sequence = SequenceGen.Generate(PCG.Parse(caseSeed), null, out Size _);
                try
                {
                    await RunSequenceAsync(sequence);
                }
                catch (Exception first) when (first is not OperationCanceledException)
                {
                    TestContext.Current.TestOutputHelper?.WriteLine($"Sequence with seed {caseSeed} failed; shrinking it over up to {ShrinkIterations} smaller sequences: {first.Message}");
                    await Check.SampleAsync(SequenceGen, RunSequenceAsync, seed: caseSeed, iter: ShrinkIterations, threads: 1, print: shrunk => shrunk.Report());
                    throw new InvalidOperationException($"The sequence with seed {caseSeed} failed and did not fail again while shrinking. {sequence.Report()}", first);
                }
            });
        }
        finally
        {
            TestContext.Current.TestOutputHelper?.WriteLine("Outcomes per command and status, random sequences: " + string.Join(", ", _outcomes.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key}={pair.Value}")));
            TestContext.Current.TestOutputHelper?.WriteLine("Checks made, random sequences: " + string.Join(", ", _checks.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key}={pair.Value}")));
        }

        TestContext.Current.TestOutputHelper?.WriteLine("Checks made, fixed sequences: " + string.Join(", ", _fixedChecks.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key}={pair.Value}")));

        // RR-149: what the bars on the random sequences below reach by chance, the fixed lists prove for every seed, and beyond it quantities with decimals, an
        // item in two companies, a reversal at a cost, and both kinds of refusal.
        Assert.All(
            (string[])["Post 200", "Post 422", "Reverse 200", "Reverse 422", "StatusPost 200", "StatusPost 422", "StatusReverse 200", "StatusReverse 422", "Post 422 four_eyes_required", "StatusPost 422 four_eyes_required", "JournalPost 422 four_eyes_required"],
            outcome => Assert.True(_fixedOutcomes.Any(pair => pair.Key == outcome || pair.Key.StartsWith(outcome + " ", StringComparison.Ordinal)), $"The fixed sequences have no {outcome} (RR-149)."));
        Assert.All((string[])[CostModel.InFractions, CostModel.InTwoCompanies, CostModel.ReversedAtCost, RefusalsStated, RefusalsDeclared], check => Assert.True(_fixedChecks.GetValueOrDefault(check) > 0, $"The fixed sequences have no {check} (RR-149)."));

        // These eight bars are on the random sequences alone and so are met by chance, at 200 sequences too with a wide margin.
        // The property is not vacuous: postings succeeded, and rejections of every kind the guards produce occurred.
        Assert.True(_outcomes.GetValueOrDefault("Post 200") > 0, "No INVENTORY_ADJUSTMENT.POST succeeded in the run.");
        Assert.True(_outcomes.Any(pair => pair.Key.StartsWith("Post 422 ", StringComparison.Ordinal)), "No INVENTORY_ADJUSTMENT.POST was rejected by a guard in the run.");
        Assert.True(_outcomes.GetValueOrDefault("Reverse 200") > 0, "No INVENTORY_ADJUSTMENT.REVERSE succeeded in the run (D-74).");
        Assert.True(_outcomes.Any(pair => pair.Key.StartsWith("Reverse 422 ", StringComparison.Ordinal)), "No INVENTORY_ADJUSTMENT.REVERSE was rejected by a guard in the run (D-74).");
        Assert.True(_outcomes.GetValueOrDefault("StatusPost 200") > 0, "No STOCK_STATUS_CHANGE.POST succeeded in the run (D-75).");
        Assert.True(_outcomes.Any(pair => pair.Key.StartsWith("StatusPost 422 ", StringComparison.Ordinal)), "No STOCK_STATUS_CHANGE.POST was rejected by a guard in the run (D-75).");
        Assert.True(_outcomes.GetValueOrDefault("StatusReverse 200") > 0, "No STOCK_STATUS_CHANGE.REVERSE succeeded in the run (D-75).");
        Assert.True(_outcomes.Any(pair => pair.Key.StartsWith("StatusReverse 422 ", StringComparison.Ordinal)), "No STOCK_STATUS_CHANGE.REVERSE was rejected by a guard in the run (D-75).");
        // MC-5: these bars cannot fail by chance, because EveryLifecycleStep, whose answers are expected one by one, ran before the random
        // sequences and is counted apart from them.
        Assert.All(CommandOf.Keys.Where(kind => kind is >= Kind.ItemBlock and <= Kind.PeriodClose), kind => Assert.True(_fixedOutcomes.GetValueOrDefault($"{kind} 200") > 0, $"No {kind} succeeded in the run (MC-5)."));
        // Milestone 2 step 11 (P11-10): the same for the manual journals.
        Assert.All((string[])["JournalPost 200", "JournalPost 422", "JournalReverse 200", "JournalReverse 422"], outcome => Assert.True(_fixedOutcomes.Any(pair => pair.Key.StartsWith(outcome, StringComparison.Ordinal)), $"The run has no {outcome} (D-75)."));
        // Milestone 2 step 12 (D-76): and for the lots.
        Assert.All((string[])["LotCreate 200", "LotCreate 422", "LotBlock 200", "LotBlock 422", "LotRelease 200", "LotRelease 422", "Post 422 stock_insufficient", "Post 422 lot_required"], outcome => Assert.True(_fixedOutcomes.Any(pair => pair.Key.StartsWith(outcome, StringComparison.Ordinal)), $"The run has no {outcome} (D-76)."));
        Assert.All((string[])[StockWatch.ReversalChecked, StockWatch.QuantityCompared, StockWatch.StatusChangeChecked, CostModel.Compared, AmountsChecked], check => Assert.True(_fixedChecks.GetValueOrDefault(check) > 0, $"The run never made the check '{check}' (MC-5, RT-09)."));
    }

    [Fact]
    public async Task R_LED_08_two_random_sequences_on_the_same_items_run_at_once_keep_the_invariants_and_never_retry_after_a_deadlock()
    {
        string seed = Seed;
        int pairs = Math.Max(10, Sequences / 10);
        TestContext.Current.TestOutputHelper?.WriteLine($"THEMIS_PROPERTY_SEED={seed} concurrent pairs={pairs}");
        PCG pcg = PCG.Parse(seed);
        Gen<List<ConcurrentSpec>> listGen = ConcurrentStep.List[2, 8];
        ConcurrentDictionary<int, long> reversals = new();
        ConcurrentDictionary<string, long> statusChanges = new(StringComparer.Ordinal);
        ConcurrentDictionary<string, long> journals = new(StringComparer.Ordinal);

        // Milestone 2 step 11: one fixed pair first, counted apart, so that what the run must have done with manual journals does not depend on the seed.
        // RR-149: and so with the reversals and the status changes. The bars on the random pairs at the end stay, and are met by chance.
        ConcurrentDictionary<string, long> fixedJournals = new(StringComparer.Ordinal);
        ConcurrentDictionary<string, long> fixedStatusChanges = new(StringComparer.Ordinal);
        ConcurrentDictionary<int, long> fixedReversals = new();
        try
        {
            await RunConcurrentPairAsync(FixedConcurrentList, FixedConcurrentList, fixedReversals, fixedStatusChanges, fixedJournals);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw new InvalidOperationException($"The fixed concurrent list {nameof(FixedConcurrentList)}, run as both lists at once, failed: {exception.Message}{Environment.NewLine}{Describe(FixedConcurrentList)}", exception);
        }

        Assert.Equal([new(200, 2L)], fixedReversals);
        Assert.Equal((2L, 2L, 2L), (fixedStatusChanges.GetValueOrDefault("POST 200"), fixedStatusChanges.GetValueOrDefault("POST 422"), fixedStatusChanges.GetValueOrDefault("REVERSE 200")));
        Assert.Equal((4L, 2L, 4L), (fixedJournals.GetValueOrDefault("POST 200"), fixedJournals.GetValueOrDefault("POST 422"), fixedJournals.GetValueOrDefault("REVERSE 200")));
        for (int pair = 1; pair <= pairs; pair++)
        {
            ulong state = pcg.State;
            List<ConcurrentSpec> first = listGen.Generate(pcg, null, out _);
            List<ConcurrentSpec> second = listGen.Generate(pcg, null, out _);
            try
            {
                await RunConcurrentPairAsync(first, second, reversals, statusChanges, journals);
            }
            catch (Exception exception)
            {
                // No shrinking: the failure is reported with the seed of this pair and both command lists (step 11 brief).
                string report = $"Concurrent pair {pair} failed (THEMIS_PROPERTY_SEED={pcg.ToString(state)} reproduces it as pair 1).{Environment.NewLine}" +
                                $"First list:{Environment.NewLine}{Describe(first)}{Environment.NewLine}Second list:{Environment.NewLine}{Describe(second)}";
                TestContext.Current.TestOutputHelper?.WriteLine(report);
                throw new InvalidOperationException(report, exception);
            }
        }

        TestContext.Current.TestOutputHelper?.WriteLine("Concurrent REVERSE per status: " + string.Join(", ", reversals.OrderBy(row => row.Key).Select(row => $"{row.Key}={row.Value}")));
        Assert.True(reversals.GetValueOrDefault(200) > 0, "No concurrent INVENTORY_ADJUSTMENT.REVERSE succeeded in the run (D-74).");
        TestContext.Current.TestOutputHelper?.WriteLine("Concurrent STOCK_STATUS_CHANGE per command and status: " + string.Join(", ", statusChanges.OrderBy(row => row.Key, StringComparer.Ordinal).Select(row => $"{row.Key}={row.Value}")));
        Assert.True(statusChanges.GetValueOrDefault("POST 200") > 0, "No concurrent STOCK_STATUS_CHANGE.POST succeeded in the run (D-75).");
        Assert.True(statusChanges.GetValueOrDefault("REVERSE 200") > 0, "No concurrent STOCK_STATUS_CHANGE.REVERSE succeeded in the run (D-75).");
        Assert.True(statusChanges.Any(row => row.Key.EndsWith(" 422", StringComparison.Ordinal)), "No concurrent STOCK_STATUS_CHANGE was refused in the run (D-75).");
        TestContext.Current.TestOutputHelper?.WriteLine("Concurrent MANUAL_JOURNAL per command and status: " + string.Join(", ", journals.OrderBy(row => row.Key, StringComparer.Ordinal).Select(row => $"{row.Key}={row.Value}")));
    }

    /// <summary>
    /// A step of a concurrent list: a draft to create and post, then, when <paramref name="Reverse"/> is set, the reversal of what the
    /// list posted that many documents back; then a status change to create and post, when <paramref name="Status"/> is set, and to
    /// reverse again when <paramref name="ReverseStatus"/> is (milestone 2 step 10); before it a manual journal to create and post, and to
    /// reverse again, in the same way (milestone 2 step 11).
    /// </summary>
    private sealed record ConcurrentSpec(DraftSpec Draft, int? Reverse, StatusSpec? Status, bool ReverseStatus, JournalSpec? Journal = null, bool ReverseJournal = false)
    {
        public override string ToString() => $"CREATE and POST {Draft}{(Reverse is null ? string.Empty : $", then REVERSE the document posted {Reverse} back")}{(Journal is null ? string.Empty : $", then MANUAL_JOURNAL {Journal}{(ReverseJournal ? " and its REVERSE" : string.Empty)}")}{(Status is null ? string.Empty : $", then STOCK_STATUS_CHANGE {Status}{(ReverseStatus ? " and its REVERSE" : string.Empty)}")}";
    }

    /// <summary>Posted drafts of the concurrent variant: small signed quantities over the shared items, costed (edge values included, MC-4) or uncosted inbound and uncosted outbound, Open periods only.</summary>
    private static readonly Gen<DraftSpec> ConcurrentDraft = Gen.Select(
        Gen.Int[2, 12].Select(month => (string?)$"2026-{month:00}-15"),
        Gen.Select(Gen.Int[0, 2], Gen.Frequency((1, Gen.Int[1, 20].Select(q => (decimal)q)), (1, Gen.Int[1, 20].Select(q => -(decimal)q))), Gen.Frequency((7, Gen.Const((decimal?)null)), (3, Gen.Const<decimal?>(1.25m)), (2, EdgeUnitCost)), Gen.Int[0, 1], (item, quantity, cost, lot) => new LineSpec(item, false, quantity, null, "Available", quantity > 0 ? cost : null, lot)).List[1, 3],
        (date, lines) => new DraftSpec("CountDifference", date, 0, lines));

    /// <summary>Status changes of the concurrent variant: one to three small moves over the shared items in the main warehouse, in either direction.</summary>
    private static readonly Gen<StatusSpec> ConcurrentStatus = Gen.Select(
        Gen.Select(Gen.Int[0, 2], Gen.Int[1, 20], Gen.Frequency((2, true), (1, false)), Gen.Int[0, 1], (item, quantity, block, lot) => new MoveSpec(item, quantity, null, block ? "Available" : "Blocked", block ? "Blocked" : "Available", lot)).List[1, 3],
        lines => new StatusSpec("QualityHold", "2026-06-15", 0, lines));

    /// <summary>Half of the steps also reverse the list's last, second last or third last posted document (milestone 2 step 9).</summary>
    private static readonly Gen<ConcurrentSpec> ConcurrentStep = Gen.Select(ConcurrentDraft, Gen.Frequency((1, Gen.Const((int?)null)), (1, Gen.Int[0, 2].Select(back => (int?)back))),
        Gen.Frequency((1, Gen.Const((StatusSpec?)null)), (3, ConcurrentStatus.Select(status => (StatusSpec?)status))), Gen.Bool, Gen.Frequency((1, Gen.Const((JournalSpec?)null)), (1, JournalDraft.Select(journal => (JournalSpec?)journal))), Gen.Bool,
        (draft, reverse, status, reverseStatus, journal, reverseJournal) => new ConcurrentSpec(draft, reverse, status, reverseStatus, journal, reverseJournal));

    /// <summary>Two manual journals posted and reversed and one refused, each beside an adjustment that takes a journal entry number too, one of which is reversed; a status change posted and reversed, and one of more than the stock refused; run as both lists at once.</summary>
    private static readonly ConcurrentSpec[] FixedConcurrentList =
    [
        new(new DraftSpec("CountDifference", "2026-06-15", 0, [new LineSpec(0, false, 1m, null, "Available", 1.25m)]), 0, null, false, new JournalSpec("2026-06-15", [new PostingSpec(1, 40m), new PostingSpec(2, -40m)]), true),
        new(new DraftSpec("CountDifference", "2026-06-15", 0, [new LineSpec(1, false, 1m, null, "Available", 1.25m)]), null, new StatusSpec("QualityHold", "2026-06-15", 0, [new MoveSpec(0, 2m, null, "Available", "Blocked")]), true, new JournalSpec("2026-06-15", [new PostingSpec(1, 40m), new PostingSpec(2, -39m)])),
        new(new DraftSpec("CountDifference", "2026-06-15", 0, [new LineSpec(0, false, 1m, null, "Available", 1.25m)]), null, new StatusSpec("QualityHold", "2026-06-15", 0, [new MoveSpec(1, 9_999m, null, "Available", "Blocked")]), false, new JournalSpec("2026-07-15", [new PostingSpec(2, 12.5m), new PostingSpec(0, -12.5m)]), true),
    ];

    // ---- known failures (MC-3) -------------------------------------------------------------------------------------

    /// <summary>Runs one stored list as a random sequence runs: the same statuses are allowed and every invariant holds after every command.</summary>
    internal Task ReplayAsync(string stored) => RunSequenceAsync(Sequence.FromStoredForm(stored));

    /// <summary>Random sequences written in the stored form, read back and written again; the two texts and the two readable lists of each are equal.</summary>
    internal static IEnumerable<(string Written, string Reread, string Readable, string ReadableReread)> StoredFormRoundTrips(int count)
    {
        PCG pcg = PCG.Parse(Seed);
        for (int i = 0; i < count; i++)
        {
            Sequence sequence = SequenceGen.Generate(pcg, null, out _);
            Sequence reread = Sequence.FromStoredForm(sequence.ToStoredForm());
            yield return (sequence.ToStoredForm(), reread.ToStoredForm(), sequence.ToString(), reread.ToString());
        }
    }

    // ---- running a sequence ----------------------------------------------------------------------------------------

    /// <summary>
    /// What a run knows of one company. The states of a sequence's companies share what belongs to no company: the items with their unit and lot
    /// tracking, and the lots (RT-10). Rows and documents are each company's own.
    /// </summary>
    private sealed class RunState
    {
        private readonly Dictionary<int, RunState> _companies;

        public RunState()
        {
            _companies = new() { [0] = this };
        }

        private RunState(RunState shared, PropertyCompany company)
        {
            (Documents, Statuses) = (shared.Documents, shared.Statuses);
            (_companies, Company, Accounts) = (shared._companies, company, shared.Accounts);
            (Items, Kilograms, LotTracked, Lots) = (shared.Items, shared.Kilograms, shared.LotTracked, shared.Lots);
        }

        /// <summary>The company of this state (MC-4); the concurrent variant stays in SE01.</summary>
        public PropertyCompany Company { get; } = PropertyCompany.All[0];

        public Dictionary<int, Guid> Items { get; } = [];

        /// <summary>The items in kilograms, whose lines take a fraction (RT-11).</summary>
        public HashSet<Guid> Kilograms { get; } = [];

        /// <summary>The state of the company a step runs in, made on its first step there.</summary>
        public RunState In(int? company)
        {
            int index = company ?? 0;
            return _companies.TryGetValue(index, out RunState? state) ? state : _companies[index] = new RunState(this, PropertyCompany.All[index]);
        }

        public string QuantityOf(Guid item, decimal quantity, int? thousandths) =>
            (quantity + (Kilograms.Contains(item) ? Math.Sign(quantity) * (thousandths ?? 0) / 1000m : 0m)).ToString(CultureInfo.InvariantCulture);

        /// <summary>The item company rows by item index, the warehouses by index and the periods by number, with the version the last reply gave (MC-5).</summary>
        public Dictionary<int, (Guid Id, long Version)> ItemRows { get; } = [];

        public Dictionary<int, (Guid Id, long Version)> WarehouseRows { get; } = [];

        public Dictionary<int, (Guid Id, long Version)> PeriodRows { get; } = [];

        /// <summary>The lot-tracked items, and the lots by item and index with the version the last reply gave (milestone 2 step 12).</summary>
        public HashSet<Guid> LotTracked { get; } = [];

        public Dictionary<(Guid Item, int Lot), (Guid Id, long Version)> Lots { get; } = [];

        public Dictionary<int, (Guid Id, long Version)> Slots { get; } = [];

        /// <summary>The stock status changes by slot, apart from the adjustments.</summary>
        public Dictionary<int, (Guid Id, long Version)> StatusSlots { get; } = [];

        /// <summary>The manual journals by slot, and the accounts their lines name by index (milestone 2 step 11).</summary>
        public Dictionary<int, (Guid Id, long Version)> JournalSlots { get; } = [];

        public Guid[] Accounts { get; init; } = [];

        /// <summary>What the run knows of every document (RR-149), and the status of every other row that has left its first one.</summary>
        public Dictionary<Guid, KnownDocument> Documents { get; } = [];

        public Dictionary<Guid, string> Statuses { get; } = [];

        /// <summary>The versions of this company's four-eyes settings in the order of <see cref="FourEyesKeys"/>: the template switches the first two off at version 1; a version changes when the run switches one on.</summary>
        public long[] FourEyesVersions { get; } = [1, 1, 0];

        public bool FourEyes(int type) => FourEyesVersions[type] > (type == 2 ? 0 : 1);

        /// <summary>The item of a line: the pool item by its index, one with a row in this company if there is any, another created item when that index was not created yet, an unknown id when none exists or the line asks for one.</summary>
        public Guid ItemOf(LineSpec line) => line.UnknownItem ? Guid.NewGuid() : ItemAt(line.Item);

        /// <summary>The lot a line of the item sends: none for an item without lot tracking, so that such lines are not refused for it, another lot of the item when that index was not created yet, and <see cref="ForeignLot"/> a lot of another item, or an unknown one, whatever the item.</summary>
        public Guid? LotOf(Guid item, int? index)
        {
            if (index is not { } lot)
            {
                return null;
            }

            if (lot == ForeignLot)
            {
                return Lots.OrderBy(pair => pair.Value.Id).FirstOrDefault(pair => pair.Key.Item != item) is { Value.Id: var foreign } && foreign != Guid.Empty ? foreign : Guid.NewGuid();
            }

            return !LotTracked.Contains(item) ? null
                : Lots.TryGetValue((item, lot), out (Guid Id, long Version) exact) ? exact.Id
                : Lots.TryGetValue((item, 1 - lot), out (Guid Id, long Version) other) ? other.Id
                : null;
        }

        public Guid ItemAt(int index) => IndexAt(index) is { } slot ? Items[slot] : Guid.NewGuid();

        /// <summary>The index of the item an index stands for; null when no item exists.</summary>
        public int? IndexAt(int index)
        {
            int[] indexes = [.. (ItemRows.Count > 0 ? ItemRows.Keys : (IEnumerable<int>)Items.Keys).Order()];
            return indexes.Length == 0 ? null : indexes.Contains(index) ? index : indexes[index % indexes.Length];
        }

        /// <summary>The draft a step targets: the slot's draft, another existing draft when the slot is empty, or an unknown id when no draft exists (a 404 is a valid outcome).</summary>
        public static (int Slot, Guid Id, long Version)? SlotOf(Dictionary<int, (Guid Id, long Version)> slots, int slot)
        {
            if (slots.TryGetValue(slot, out (Guid Id, long Version) exact))
            {
                return (slot, exact.Id, exact.Version);
            }

            if (slots.Count == 0)
            {
                return null;
            }

            KeyValuePair<int, (Guid Id, long Version)> other = slots.OrderBy(pair => pair.Key).ElementAt(slot % slots.Count);
            return (other.Key, other.Value.Id, other.Value.Version);
        }
    }

    /// <summary>Runs a fixed list, counted apart from the random sequences; its failure prints the list in the stored form too, as a random sequence's does (RR-149).</summary>
    private async Task RunFixedAsync(string name, IEnumerable<Step> steps)
    {
        Sequence sequence = new([.. steps]);
        try
        {
            await RunSequenceAsync(sequence, _fixedOutcomes, _fixedChecks);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw new InvalidOperationException($"The fixed list {name} failed: {exception.Message}{Environment.NewLine}{sequence.Report()}", exception);
        }
    }

    private Task RunSequenceAsync(Sequence sequence) => RunSequenceAsync(sequence, _outcomes, _checks);

    private async Task RunSequenceAsync(Sequence sequence, ConcurrentDictionary<string, long> outcomes, ConcurrentDictionary<string, long> checks)
    {
        string clone = await _db.CloneDatabaseAsync(_template, Ct);
        try
        {
            string database = new NpgsqlConnectionStringBuilder(clone).Database!;
            string migrator = new NpgsqlConnectionStringBuilder(clone) { Username = "themis_migrator", Password = PostgresFixture.TestRolePassword }.ConnectionString;
            await using PipelineTestHost host = await PipelineTestHost.StartAsync(_db, database);
            RunState states = new() { Accounts = _accounts };
            StockWatch watch = new(migrator, checks);
            CostModel model = new(migrator, checks);
            for (int i = 0; i < sequence.Steps.Count; i++)
            {
                Step step = sequence.Steps[i];
                RunState state = states.In(step.Company);
                Refusal? known = RefusalOf(state, step);
                CommandReply? reply = await ExecuteStepAsync(host, state, step, $"seq-{i + 1}");
                outcomes.AddOrUpdate($"{step.Kind} {reply?.Status.ToString(CultureInfo.InvariantCulture) ?? "pass"}{(reply is { Status: not 200, Code: { } code } ? " " + code : string.Empty)}", 1, (_, count) => count + 1);
                if (reply is not null && !AllowedStatuses.Contains(reply.Status))
                {
                    throw new InvalidOperationException($"Command {i + 1} ({step}) answered {reply.Status}: {reply.Body}");
                }

                if (step.Expect is { } expected && reply?.Status != expected)
                {
                    throw new InvalidOperationException($"Command {i + 1} ({step}) answered {reply?.Status}; the stored list expects {expected}: {reply?.Body}");
                }

                if (step.StaleVersion && reply?.Status == 200)
                {
                    throw new InvalidOperationException($"Command {i + 1} ({step}) succeeded on a version the row does not have (R-API-02).");
                }

                if (reply?.Status == 422 && !CommandOf[step.Kind].GetCustomAttribute<CommandErrorsAttribute>()!.Codes.Contains(reply.Code, StringComparer.Ordinal))
                {
                    throw new InvalidOperationException($"Command {i + 1} ({step}) was refused with a code its command does not declare: {reply.Body}");
                }

                if (reply is not null)
                {
                    if (RefusalDifference(known, reply) is { } unexpected)
                    {
                        throw new InvalidOperationException($"Command {i + 1} ({step}) {unexpected}");
                    }

                    if (reply.Status == 200)
                    {
                        Learn(state, step, reply);
                    }
                    else
                    {
                        checks.AddOrUpdate(known is null ? RefusalsDeclared : RefusalsStated, 1, (_, count) => count + 1);
                    }
                }

                if (reply?.Status == 200 && (step.Kind is Kind.Post or Kind.Reverse or Kind.StatusPost or Kind.StatusReverse))
                {
                    Guid document = reply.Json!["id"]!.GetValue<Guid>();
                    bool reversal = step.Kind is Kind.Reverse or Kind.StatusReverse;
                    string? broken = await watch.AfterAsync(document, reversal, step.OnStatusChange, Ct)
                        ?? await model.AfterAsync(document, state.Company, reversal, Ct)
                        ?? await CostDifferenceAsync(migrator, document, reversal, step.ExpectCosts);
                    if (broken is not null)
                    {
                        throw new InvalidOperationException($"After command {i + 1} ({step}): {broken}");
                    }
                }

                if (await AmountWithMoreDecimalsAsync(migrator) is { } amount)
                {
                    throw new InvalidOperationException($"After command {i + 1} ({step}): {amount} (RR-74, R-MON-02).");
                }

                checks.AddOrUpdate(AmountsChecked, 1, (_, count) => count + 1);

                IReadOnlyList<InvariantViolation> violations = await InvariantQueries.ViolationsAsync(migrator, Ct);
                if (violations.Count > 0)
                {
                    throw new InvalidOperationException($"After command {i + 1} ({step}, status {reply?.Status.ToString(CultureInfo.InvariantCulture) ?? "relay"}) the invariants are violated:{Environment.NewLine}{InvariantQueries.Describe(violations)}");
                }
            }
        }
        finally
        {
            await _db.DropDatabaseAsync(clone, CancellationToken.None);
        }
    }

    private const string AmountsChecked = "commands after which no amount had more decimals than its currency";

    /// <summary>The first stored or reported amount with more decimals than its currency (RR-74), or null; <c>trim_scale</c> drops the zeros the column's scale adds.</summary>
    private static async Task<string?> AmountWithMoreDecimalsAsync(string connectionString)
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(connectionString, Ct);
        await using NpgsqlCommand command = new(
            """
            WITH amount (source, company_id, currency, value) AS (
                SELECT 'inventory_entry.cost_amount', company_id, NULL, cost_amount FROM kernel.inventory_entry
                UNION ALL SELECT 'item_cost_state.inventory_value', company_id, NULL, inventory_value FROM kernel.item_cost_state
                UNION ALL SELECT 'document_line.cost_amount', company_id, NULL, cost_amount FROM kernel.document_line
                UNION ALL SELECT 'journal_line.amount', company_id, NULL, amount FROM kernel.journal_line
                UNION ALL SELECT 'journal_line.txn_amount', company_id, txn_currency, txn_amount FROM kernel.journal_line
                UNION ALL SELECT 'stock_by_warehouse.stock_value', company_id, NULL, stock_value FROM reporting.stock_by_warehouse)
            SELECT format('%s holds %s in %s, which has %s decimals', a.source, a.value, u.code, u.minor_units)
            FROM amount a
            JOIN kernel.company c ON c.id = a.company_id
            JOIN kernel.currency u ON u.code = coalesce(a.currency, c.base_currency)
            WHERE scale(trim_scale(a.value)) > u.minor_units
            LIMIT 1
            """, connection);
        return (string?)await command.ExecuteScalarAsync(Ct);
    }

    /// <summary>The costs of the entries a command wrote against those a fixed or stored list states by hand (RT-17); null when they agree or it states none.</summary>
    private static async Task<string?> CostDifferenceAsync(string connectionString, Guid document, bool reversal, IReadOnlyList<decimal>? expected)
    {
        if (expected is null)
        {
            return null;
        }

        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(connectionString, Ct);
        await using NpgsqlCommand command = new("SELECT array_agg(e.cost_amount ORDER BY l.line_number) FROM kernel.inventory_entry e JOIN kernel.document_line l ON l.id = e.source_line_id WHERE l.document_id = @document AND (e.reversal_of_entry_id IS NOT NULL) = @reversal", connection);
        command.Parameters.AddWithValue("document", document);
        command.Parameters.AddWithValue("reversal", reversal);
        decimal[] actual = await command.ExecuteScalarAsync(Ct) as decimal[] ?? [];
        return actual.SequenceEqual(expected) ? null : $"the entries cost {Text(actual)} and the list expects {Text(expected)}.";

        static string Text(IEnumerable<decimal> costs) => string.Join(", ", costs.Select(cost => cost.ToString(CultureInfo.InvariantCulture)));
    }

    private async Task RunConcurrentPairAsync(IReadOnlyList<ConcurrentSpec> first, IReadOnlyList<ConcurrentSpec> second, ConcurrentDictionary<int, long> reversals, ConcurrentDictionary<string, long> statusChanges, ConcurrentDictionary<string, long> journals)
    {
        string clone = await _db.CloneDatabaseAsync(_template, Ct);
        try
        {
            string database = new NpgsqlConnectionStringBuilder(clone).Database!;
            string migrator = new NpgsqlConnectionStringBuilder(clone) { Username = "themis_migrator", Password = PostgresFixture.TestRolePassword }.ConnectionString;
            await using PipelineTestHost host = await PipelineTestHost.StartAsync(_db, database);
            RunState state = new() { Accounts = _accounts };
            // Three shared items with opening stock, so that both lists lock the same cost state and balance rows (R-LED-08); the third is lot-tracked
            // and its stock lies in two lots (D-76).
            for (int item = 0; item < 3; item++)
            {
                CommandReply created = await ExecuteStepAsync(host, state, new Step(Kind.CreateItem, item, 0, null, false, false, LotTracked: item == 2 ? true : null), $"con-item-{item}") ?? throw new InvalidOperationException("no reply");
                Assert.Equal(200, created.Status);
                for (int lot = 0; item == 2 && lot < 2; lot++)
                {
                    Assert.Equal(200, (await ExecuteStepAsync(host, state, new Step(Kind.LotCreate, item, 0, null, false, false, Lot: lot), $"con-lot-{lot}"))?.Status);
                }

                DraftSpec opening = new("CountDifference", "2026-02-15", 0, [new LineSpec(item, false, 250m, null, "Available", 2.00m, 0), new LineSpec(item, false, 250m, null, "Available", 2.00m, 1)]);
                CommandReply posted = await PostNewAsync(host, state, opening, $"con-open-{item}");
                Assert.Equal(200, posted.Status);
            }

            long deadlockRetriesBefore = host.RetriesBySqlState.GetValueOrDefault("40P01");
            Task<List<CommandReply>> left = RunListAsync(host, state, first, "con-a", reversals, statusChanges, journals);
            Task<List<CommandReply>> right = RunListAsync(host, state, second, "con-b", reversals, statusChanges, journals);
            await Task.WhenAll(left, right);

            foreach (CommandReply reply in left.Result.Concat(right.Result))
            {
                if (!AllowedStatuses.Contains(reply.Status))
                {
                    throw new InvalidOperationException($"A concurrent command answered {reply.Status}: {reply.Body}");
                }
            }

            IReadOnlyList<InvariantViolation> violations = await InvariantQueries.ViolationsAsync(migrator, Ct);
            if (violations.Count > 0)
            {
                throw new InvalidOperationException($"After the concurrent lists the invariants are violated:{Environment.NewLine}{InvariantQueries.Describe(violations)}");
            }

            long deadlockRetries = host.RetriesBySqlState.GetValueOrDefault("40P01") - deadlockRetriesBefore;
            if (deadlockRetries != 0)
            {
                throw new InvalidOperationException($"{deadlockRetries} command retr{(deadlockRetries == 1 ? "y" : "ies")} after a deadlock (40P01); R-LED-08 requires none.");
            }
        }
        finally
        {
            await _db.DropDatabaseAsync(clone, CancellationToken.None);
        }
    }

    private static async Task<List<CommandReply>> RunListAsync(PipelineTestHost host, RunState state, IReadOnlyList<ConcurrentSpec> steps, string keyPrefix, ConcurrentDictionary<int, long> reversals, ConcurrentDictionary<string, long> statusChanges, ConcurrentDictionary<string, long> journals)
    {
        List<CommandReply> replies = [];
        List<(Guid Id, string ETag)> posted = [];
        for (int i = 0; i < steps.Count; i++)
        {
            // The state's item ids are read only; each list keeps its own posted documents, so nothing shared is written concurrently.
            CommandReply reply = await PostNewAsync(host, state, steps[i].Draft, $"{keyPrefix}-{i + 1}");
            replies.Add(reply);
            if (reply.Status == 200)
            {
                posted.Add((reply.Json!["id"]!.GetValue<Guid>(), reply.ETag!));
            }

            if (steps[i].Reverse is { } back && back < posted.Count)
            {
                (Guid id, string etag) = posted[^(back + 1)];
                CommandReply reversed = await host.PostAsync($"{Adjustments}/{id}/reverse", new { postingDate = "2026-12-20", reason = "Property run" }, $"{keyPrefix}-{i + 1}-reverse", ifMatch: etag, cancellationToken: Ct);
                replies.Add(reversed);
                reversals.AddOrUpdate(reversed.Status, 1, (_, count) => count + 1);
                if (reversed.Status == 200)
                {
                    posted.RemoveAt(posted.Count - 1 - back);
                }
            }

            if (steps[i].Journal is { } journal)
            {
                CommandReply entered = await host.PostAsync(ManualJournals, JournalBody(state, journal), $"{keyPrefix}-{i + 1}-journal", cancellationToken: Ct);
                replies.Add(entered);
                if (entered.Status == 200)
                {
                    string route = $"{ManualJournals}/{entered.Json!["id"]!.GetValue<Guid>()}";
                    entered = await host.PostAsync($"{route}/post", null, $"{keyPrefix}-{i + 1}-journal-post", ifMatch: entered.ETag, cancellationToken: Ct);
                    replies.Add(entered);
                    journals.AddOrUpdate($"POST {entered.Status}", 1, (_, count) => count + 1);
                    if (entered.Status == 200 && steps[i].ReverseJournal)
                    {
                        entered = await host.PostAsync($"{route}/reverse", new { postingDate = "2026-12-20", reason = "Property run" }, $"{keyPrefix}-{i + 1}-journal-reverse", ifMatch: entered.ETag, cancellationToken: Ct);
                        replies.Add(entered);
                        journals.AddOrUpdate($"REVERSE {entered.Status}", 1, (_, count) => count + 1);
                    }
                }
            }

            if (steps[i].Status is { } status)
            {
                CommandReply moved = await host.PostAsync(StatusChanges, StatusBody(state, status), $"{keyPrefix}-{i + 1}-status", cancellationToken: Ct);
                replies.Add(moved);
                if (moved.Status != 200)
                {
                    continue;
                }

                string route = $"{StatusChanges}/{moved.Json!["id"]!.GetValue<Guid>()}";
                moved = await host.PostAsync($"{route}/post", null, $"{keyPrefix}-{i + 1}-status-post", ifMatch: moved.ETag, cancellationToken: Ct);
                replies.Add(moved);
                statusChanges.AddOrUpdate($"POST {moved.Status}", 1, (_, count) => count + 1);
                if (moved.Status == 200 && steps[i].ReverseStatus)
                {
                    moved = await host.PostAsync($"{route}/reverse", new { postingDate = "2026-12-20", reason = "Property run" }, $"{keyPrefix}-{i + 1}-status-reverse", ifMatch: moved.ETag, cancellationToken: Ct);
                    replies.Add(moved);
                    statusChanges.AddOrUpdate($"REVERSE {moved.Status}", 1, (_, count) => count + 1);
                }
            }
        }

        return replies;
    }

    private static async Task<CommandReply> PostNewAsync(PipelineTestHost host, RunState state, DraftSpec draft, string key)
    {
        CommandReply created = await host.PostAsync(Adjustments, DraftBody(state, draft), key + "-create", cancellationToken: Ct);
        if (created.Status != 200)
        {
            return created;
        }

        Guid id = created.Json!["id"]!.GetValue<Guid>();
        return await host.PostAsync($"{Adjustments}/{id}/post", null, key + "-post", ifMatch: created.ETag, cancellationToken: Ct);
    }

    /// <summary>Runs one step against the host and keeps the run state (item ids, draft ids and versions) in step with the replies; a relay pass returns null.</summary>
    private static async Task<CommandReply?> ExecuteStepAsync(PipelineTestHost host, RunState state, Step step, string key)
    {
        string? subject = step.Subject;
        switch (step.Kind)
        {
            case Kind.CreateItem:
                {
                    string number = $"PROP-{step.Item:000}";
                    CommandReply reply = await host.PostAsync(Items, new { companyId = state.Company.Id, itemNumber = number, description = $"Property item {number}", itemType = "Stocked", baseUnit = step.Kilograms == true ? "KGM" : "H87", lotTracking = step.LotTracked == true ? "Required" : "None", itemPostingGroup = "TRADE_GOODS", taxClass = "Standard", costingMethod = "MovingAverage", salesAllowed = true, purchaseAllowed = true }, key, subject: subject, cancellationToken: Ct);
                    if (reply.Status == 200)
                    {
                        state.Items[step.Item] = reply.Json!["id"]!.GetValue<Guid>();
                        state.ItemRows[step.Item] = (reply.Json["company"]!["id"]!.GetValue<Guid>(), 1);
                        if (step.LotTracked == true)
                        {
                            state.LotTracked.Add(state.Items[step.Item]);
                        }

                        if (step.Kilograms == true)
                        {
                            state.Kilograms.Add(state.Items[step.Item]);
                        }
                    }

                    return reply;
                }

            case Kind.CreateItemCompany:
                {
                    // The item itself, whether or not this company has a row for it yet, else the one a line would name.
                    int? index = state.Items.ContainsKey(step.Item) ? step.Item : state.IndexAt(step.Item);
                    Guid item = index is { } known ? state.Items[known] : Guid.NewGuid();
                    CommandReply reply = await host.PostAsync(ItemCompanies, new { companyId = state.Company.Id, itemId = item, itemPostingGroup = "TRADE_GOODS", taxClass = "Standard", costingMethod = "MovingAverage", salesAllowed = true, purchaseAllowed = true }, key, cancellationToken: Ct);
                    if (reply.Status == 200)
                    {
                        state.ItemRows[index!.Value] = (reply.Json!["id"]!.GetValue<Guid>(), 1);
                    }

                    return reply;
                }

            case Kind.Create:
                {
                    CommandReply reply = await host.PostAsync(Adjustments, DraftBody(state, step.Draft!), key, cancellationToken: Ct);
                    if (reply.Status == 200)
                    {
                        state.Slots[step.Slot] = (reply.Json!["id"]!.GetValue<Guid>(), 1);
                    }

                    return reply;
                }

            case Kind.Update:
                {
                    (Guid id, string ifMatch) = Target(state, step);
                    DraftSpec draft = step.Draft!;
                    CommandReply reply = await host.PostAsync($"{Adjustments}/{id}/update", new { documentDate = "2026-06-15", reasonCode = draft.ReasonCode, warehouseId = WarehouseOf(state, draft.Warehouse), postingDate = draft.PostingDate, lines = Lines(state, draft) }, key, ifMatch: ifMatch, subject: subject, cancellationToken: Ct);
                    Advance(state, step, reply);
                    return reply;
                }

            case Kind.Discard:
                {
                    (Guid id, string ifMatch) = Target(state, step);
                    CommandReply reply = await host.PostAsync($"{Adjustments}/{id}/discard", null, key, ifMatch: ifMatch, cancellationToken: Ct);
                    Advance(state, step, reply);
                    return reply;
                }

            case Kind.Post:
                {
                    (Guid id, string ifMatch) = Target(state, step);
                    CommandReply reply = await host.PostAsync($"{Adjustments}/{id}/post", null, key, ifMatch: ifMatch, subject: subject, cancellationToken: Ct);
                    Advance(state, step, reply);
                    return reply;
                }

            case Kind.Reverse:
                {
                    (Guid id, string ifMatch) = Target(state, step);
                    CommandReply reply = await host.PostAsync($"{Adjustments}/{id}/reverse", new { postingDate = step.ReversalDate, reason = "Property run" }, key, ifMatch: ifMatch, subject: subject, cancellationToken: Ct);
                    Advance(state, step, reply);
                    return reply;
                }

            case Kind.StatusCreate:
                {
                    CommandReply reply = await host.PostAsync(StatusChanges, StatusBody(state, step.Status!), key, cancellationToken: Ct);
                    if (reply.Status == 200)
                    {
                        state.StatusSlots[step.Slot] = (reply.Json!["id"]!.GetValue<Guid>(), 1);
                    }

                    return reply;
                }

            case Kind.StatusPost:
            case Kind.StatusReverse:
                {
                    (Guid id, string ifMatch) = Target(state, step);
                    CommandReply reply = step.Kind == Kind.StatusPost
                        ? await host.PostAsync($"{StatusChanges}/{id}/post", null, key, ifMatch: ifMatch, subject: subject, cancellationToken: Ct)
                        : await host.PostAsync($"{StatusChanges}/{id}/reverse", new { postingDate = step.ReversalDate, reason = "Property run" }, key, ifMatch: ifMatch, subject: subject, cancellationToken: Ct);
                    Advance(state, step, reply);
                    return reply;
                }

            case Kind.JournalCreate:
                {
                    CommandReply reply = await host.PostAsync(ManualJournals, JournalBody(state, step.Journal!), key, cancellationToken: Ct);
                    if (reply.Status == 200)
                    {
                        state.JournalSlots[step.Slot] = (reply.Json!["id"]!.GetValue<Guid>(), 1);
                    }

                    return reply;
                }

            case Kind.JournalPost:
            case Kind.JournalReverse:
                {
                    (Guid id, string ifMatch) = Target(state, step);
                    CommandReply reply = step.Kind == Kind.JournalPost
                        ? await host.PostAsync($"{ManualJournals}/{id}/post", null, key, ifMatch: ifMatch, subject: subject, cancellationToken: Ct)
                        : await host.PostAsync($"{ManualJournals}/{id}/reverse", new { postingDate = step.ReversalDate, reason = "Property run" }, key, ifMatch: ifMatch, subject: subject, cancellationToken: Ct);
                    Advance(state, step, reply);
                    return reply;
                }

            case Kind.LotCreate:
                {
                    Guid item = state.ItemAt(step.Item);
                    CommandReply reply = await host.PostAsync(LotsRoute, new { itemId = item, lotNumber = $"LOT-{step.Lot}" }, key, cancellationToken: Ct);
                    if (reply.Status == 200)
                    {
                        state.Lots[(item, step.Lot!.Value)] = (reply.Json!["id"]!.GetValue<Guid>(), 1);
                    }

                    return reply;
                }

            case Kind.LotBlock:
            case Kind.LotRelease:
                {
                    (Guid Item, int Lot) lot = LotTarget(state, step) ?? default;
                    (Guid id, long current) = state.Lots.GetValueOrDefault(lot, (Guid.NewGuid(), 1));
                    long version = step.VersionSent(current);
                    CommandReply reply = await host.PostAsync($"{LotsRoute}/{id}/{(step.Kind == Kind.LotBlock ? "block" : "release")}", new { reason = "Property run" }, key, ifMatch: $"\"{version.ToString(CultureInfo.InvariantCulture)}\"", cancellationToken: Ct);
                    if (reply.Status == 200)
                    {
                        state.Lots[lot] = (id, long.Parse(reply.ETag!.Trim('"'), CultureInfo.InvariantCulture));
                    }

                    return reply;
                }

            case Kind.FourEyesOn:
                {
                    long version = state.FourEyesVersions[step.Slot];
                    CommandReply reply = await host.PostAsync("/v1/kernel/settings/set", new { key = FourEyesKeys[step.Slot], level = "Company", companyId = state.Company.Id, value = "true" }, key, ifMatch: $"\"{version.ToString(CultureInfo.InvariantCulture)}\"", subject: TestUsers.SettingsAdministratorSubject, cancellationToken: Ct);
                    if (reply.Status == 200)
                    {
                        state.FourEyesVersions[step.Slot] = version + 1;
                    }

                    return reply;
                }

            case Kind.Relay:
                await host.Relay.PublishPendingAsync(Ct);
                return null;

            default:
                return await LifecycleAsync(host, state, step, key);
        }
    }

    /// <summary>Runs a lifecycle step on an item company row, a warehouse or a period (MC-5) and keeps the row's version from the reply; an item that was not created yet is resolved as <see cref="RunState.ItemAt"/> does.</summary>
    private static async Task<CommandReply> LifecycleAsync(PipelineTestHost host, RunState state, Step step, string key)
    {
        string route = step.Warehouse is not null ? Warehouses : step.Period is not null ? Periods : ItemCompanies;
        (Dictionary<int, (Guid Id, long Version)> rows, int index, (Guid Id, long Version)? known) = RowTarget(state, step);
        (Guid Id, long Version) row = known ?? (Guid.NewGuid(), 1);
        (string action, bool reason) = LifecycleOf(step.Kind);
        long version = step.VersionSent(row.Version);
        CommandReply reply = await host.PostAsync($"{route}/{row.Id}/{action}", reason ? new { reason = "Property run" } : null, key, ifMatch: $"\"{version.ToString(CultureInfo.InvariantCulture)}\"", cancellationToken: Ct);
        if (reply.Status == 200)
        {
            rows[index] = (row.Id, long.Parse(reply.ETag!.Trim('"'), CultureInfo.InvariantCulture));
        }

        return reply;
    }

    /// <summary>The lot a step targets: its own, another one when that was not created yet, or null when there is none (a 404 is a valid outcome).</summary>
    private static (Guid Item, int Lot)? LotTarget(RunState state, Step step) =>
        state.Lots.ContainsKey((state.ItemAt(step.Item), step.Lot!.Value)) ? (state.ItemAt(step.Item), step.Lot.Value)
        : state.Lots.Count == 0 ? null
        : state.Lots.OrderBy(pair => pair.Value.Id).ElementAt(step.Item % state.Lots.Count).Key;

    /// <summary>The row a lifecycle step targets, by its index in the rows of its kind; no row for an item that no company row exists for.</summary>
    private static (Dictionary<int, (Guid Id, long Version)> Rows, int Index, (Guid Id, long Version)? Row) RowTarget(RunState state, Step step)
    {
        (Dictionary<int, (Guid Id, long Version)> rows, int index) = step switch
        {
            { Warehouse: { } warehouse } => (state.WarehouseRows, warehouse),
            { Period: { } period } => (state.PeriodRows, period),
            _ => (state.ItemRows, RunState.SlotOf(state.ItemRows, step.Item)?.Slot ?? step.Item),
        };
        return (rows, index, rows.TryGetValue(index, out (Guid Id, long Version) row) ? row
            : step.Warehouse is { } w ? (state.Company.Warehouse(w), 1)
            : step.Period is { } p ? (state.Company.Period(p), 1)
            : null);
    }

    /// <summary>The draft a step targets with the If-Match it sends; a stale step sends another version than the row's (<see cref="Step.VersionSent"/>), on a new row too (RT-17; R-API-02 rejects it with 412).</summary>
    private static (Guid Id, string IfMatch) Target(RunState state, Step step)
    {
        if (RunState.SlotOf(SlotsOf(state, step), step.Slot) is not { } slot)
        {
            return (Guid.NewGuid(), "\"1\"");
        }

        long version = step.VersionSent(slot.Version);
        return (slot.Id, $"\"{version.ToString(CultureInfo.InvariantCulture)}\"");
    }

    private static void Advance(RunState state, Step step, CommandReply reply)
    {
        if (reply.Status == 200 && reply.ETag is { } etag && RunState.SlotOf(SlotsOf(state, step), step.Slot) is { } slot)
        {
            SlotsOf(state, step)[slot.Slot] = (slot.Id, long.Parse(etag.Trim('"'), CultureInfo.InvariantCulture));
        }
    }

    private static Dictionary<int, (Guid Id, long Version)> SlotsOf(RunState state, Step step) => step.OnStatusChange ? state.StatusSlots : step.OnJournal ? state.JournalSlots : state.Slots;

    private static object JournalBody(RunState state, JournalSpec draft) =>
        new
        {
            companyId = state.Company.Id,
            documentDate = "2026-06-15",
            description = "Property journal",
            postingDate = draft.PostingDate,
            lines = draft.Lines.Select((line, index) => new { lineNumber = index + 1, accountId = state.Accounts[line.Account], amount = line.Amount.ToString(CultureInfo.InvariantCulture) }).ToArray(),
        };

    private static object StatusBody(RunState state, StatusSpec draft) =>
        new
        {
            companyId = state.Company.Id,
            documentDate = "2026-06-15",
            reasonCode = draft.ReasonCode,
            warehouseId = WarehouseOf(state, draft.Warehouse),
            postingDate = draft.PostingDate,
            lines = draft.Lines.Select((line, index) => new
            {
                lineNumber = index + 1,
                itemId = state.ItemAt(line.Item),
                lotId = state.LotOf(state.ItemAt(line.Item), line.Lot),
                quantity = state.QuantityOf(state.ItemAt(line.Item), line.Quantity, line.Thousandths),
                warehouseId = WarehouseOf(state, line.Warehouse),
                stockStatus = line.From,
                toStockStatus = line.To,
            }).ToArray(),
        };

    private static object DraftBody(RunState state, DraftSpec draft) =>
        new { companyId = state.Company.Id, documentDate = "2026-06-15", reasonCode = draft.ReasonCode, warehouseId = WarehouseOf(state, draft.Warehouse), postingDate = draft.PostingDate, lines = Lines(state, draft) };

    private static object[] Lines(RunState state, DraftSpec draft) =>
        [.. draft.Lines.Select((line, index) => (Line: line, Index: index, Item: state.ItemOf(line))).Select(row => new
        {
            lineNumber = row.Index + 1,
            itemId = row.Item,
            lotId = state.LotOf(row.Item, row.Line.Lot),
            quantity = state.QuantityOf(row.Item, row.Line.Quantity, row.Line.Thousandths),
            warehouseId = WarehouseOf(state, row.Line.Warehouse),
            stockStatus = row.Line.StockStatus,
            enteredUnitCost = row.Line.EnteredUnitCost?.ToString(CultureInfo.InvariantCulture),
        })];

    private static Guid? WarehouseOf(RunState state, int? index) => index is { } warehouse ? state.Company.Warehouse(warehouse) : null;

    private static string Describe(IReadOnlyList<ConcurrentSpec> steps) => string.Join(Environment.NewLine, steps.Select((step, index) => $"  {index + 1,3}. {step}"));

    private static int Setting(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) && value > 0 ? value : fallback;

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(connectionString, Ct);
        await using NpgsqlCommand command = new(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }
}
