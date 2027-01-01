using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Themis.Integration.Tests.Documents;
using Themis.Integration.Tests.Identity;
using Themis.Integration.Tests.MasterData;
using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Documents;

namespace Themis.Integration.Tests.Purchasing;

/// <summary>
/// Purchase orders through their commands (milestone 3 step 5, releases 5-2 and 5-3; D-90), on a class's own seeded database: a number series, a buyer whose role holds the
/// six permissions, given with ROLE.SET_PERMISSIONS as an administrator does, and a supplier and an item for each test. Every Incoterm place
/// carries the D-66 sentinel.
/// </summary>
internal sealed class PurchaseOrderTestData : IAsyncDisposable
{
    public const string Orders = "/v1/purchasing/purchase-orders";
    public const string RolePlace = "Port of the role " + TestPersonalData.Sentinel;
    public const string Place = "Gothenburg " + TestPersonalData.Sentinel;

    private readonly AccessControlHarness _access;
    private readonly CancellationToken _ct;

    private PurchaseOrderTestData(AccessControlHarness access, DocumentCallHold hold, CancellationToken cancellationToken)
    {
        _access = access;
        Hold = hold;
        _ct = cancellationToken;
    }

    public AccessControlHarness Access => _access;

    public PipelineTestHost Host => _access.Host;

    /// <summary>Holds a command after a call of the document contract, with the locks taken so far.</summary>
    public DocumentCallHold Hold { get; }

    public LifecycleTestData Lifecycle => new(Host, _ct);

    /// <summary>The subject of a user who holds the six permissions in SE01 and no other.</summary>
    public string Buyer { get; private set; } = string.Empty;

    public Guid BuyerId { get; private set; }

    public Guid BuyerRole { get; private set; }

    public Guid Item { get; private set; }

    public Guid Party { get; private set; }

    /// <summary>An Active Supplier role in SEK with payment terms and the term FCA at <see cref="RolePlace"/>.</summary>
    public Guid Role { get; private set; }

    public Guid Terms { get; private set; }

    public static async Task<PurchaseOrderTestData> StartAsync(PostgresFixture server, SeededDatabase database, CancellationToken cancellationToken)
    {
        DocumentCallHold hold = new();
        AccessControlHarness access = await AccessControlHarness.StartAsync(server, database, services =>
        {
            services.AddSingleton<ModuleDocuments>();
            services.AddSingleton<IModuleDocuments>(provider => new HoldingModuleDocuments(provider.GetRequiredService<ModuleDocuments>(), hold));
        });
        PurchaseOrderTestData data = new(access, hold, cancellationToken);
        await data.SeriesAsync(LifecycleTestData.Se01);
        (data.BuyerId, data.Buyer) = await access.CreateUserAsync();
        (data.BuyerRole, _) = await access.CreateRoleAsync("PURCHASE_ORDER.CANCEL", "PURCHASE_ORDER.CREATE", "PURCHASE_ORDER.READ", "PURCHASE_ORDER.RELEASE", "PURCHASE_ORDER.REOPEN", "PURCHASE_ORDER.UPDATE");
        await access.AssignAsync(data.BuyerId, data.BuyerRole);
        data.Item = (await data.Lifecycle.ItemAsync($"PO-{Guid.NewGuid():N}"[..20].ToUpperInvariant())).Item;
        data.Terms = await data.TermsAsync("ROLE30");
        (data.Party, data.Role) = await data.SupplierAsync();
        return data;
    }

    public static string Command(Guid id, string verb) => $"{Orders}/{id}/{verb}";

    public static string ReadPath(Guid company, Guid id) => $"/v1/purchasing/companies/{company}/purchase-orders/{id}";

    public static string ListPath(Guid company, string query = "") => $"/v1/purchasing/companies/{company}/purchase-orders{query}";

    public static string NewKey() => $"po-{Guid.NewGuid():N}";

    public static Guid Id(CommandReply reply) => Ok(reply)["id"]!.GetValue<Guid>();

    /// <summary>The body of a reply that succeeded.</summary>
    public static JsonNode Ok(CommandReply reply)
    {
        Assert.True(reply.Status == 200, $"{reply.Status} {reply.Body}");
        return reply.Json!;
    }

    public async Task SeriesAsync(Guid company)
    {
        if ((long)(await Host.ScalarAsync("SELECT count(*) FROM kernel.number_series WHERE company_id = @company AND document_type = 'PURCHASE_ORDER'", _ct, ("company", company)))! == 0)
        {
            Ok(await Host.PostAsync("/v1/kernel/number-series", new { companyId = company, documentType = "PURCHASE_ORDER", prefix = "PO-", padding = 5, seriesScope = "Continuous", startNumber = 1 }, NewKey(), cancellationToken: _ct));
        }
    }

    public async Task<Guid> TermsAsync(string code) =>
        await Host.ScalarAsync("SELECT id FROM kernel.payment_terms WHERE code = @code", _ct, ("code", code)) as Guid?
        ?? Id(await Host.PostAsync("/v1/kernel/payment-terms", new { code, name = "Terms " + code, netDays = 30, basis = "DocumentDate" }, NewKey(), cancellationToken: _ct));

    /// <summary>A new party with an Active Supplier role; <paramref name="change"/> changes the role's body.</summary>
    public async Task<(Guid Party, Guid Role)> SupplierAsync(Guid? company = null, Func<Dictionary<string, object?>, Dictionary<string, object?>>? change = null)
    {
        Guid party = Id(await Host.PostAsync("/v1/kernel/parties", PartyBodies.Create(TestPersonalData.Name($"Supplier {Guid.NewGuid():N}")), NewKey(), cancellationToken: _ct));
        Dictionary<string, object?> role = PartyRoleBodies.Create(party, await TermsAsync("ROLE30"), company).With("incoterm", "FCA").With("incotermPlace", RolePlace);
        return (party, Id(await PartyRoleBodies.CreateAsync(Host, change is null ? role : change(role), NewKey(), _ct)));
    }

    public Task<Guid> AddressAsync(Guid party, string validFrom = "2026-01-01", string? validTo = null) =>
        PartyDetailBodies.IdAsync(PartyDetailBodies.CreateAddressAsync(Host, PartyDetailBodies.Address(party, PartyDetailBodies.ShipTo, validFrom: validFrom, validTo: validTo), NewKey(), _ct));

    /// <summary>An address with all seven texts, each with the sentinel; <paramref name="line1"/> tells it from another.</summary>
    public Task<Guid> FullAddressAsync(Guid party, string line1, string purpose, string validFrom = "2026-01-01", string? validTo = null) =>
        PartyDetailBodies.IdAsync(PartyDetailBodies.CreateAddressAsync(Host, PartyDetailBodies.Address(party, [purpose], validFrom: validFrom, validTo: validTo).With("line1", TestPersonalData.Name(line1)).With("line2", TestPersonalData.Name("Port 3"))
            .With("attention", TestPersonalData.Name("Goods in")).With("region", TestPersonalData.Name("Uppland")).With("postalCode", TestPersonalData.Name("75320")), NewKey(), _ct));

    /// <summary>An order that can be released: a Legal address of the supplier, which a test makes once, and a price on every line.</summary>
    public async Task<Guid> ReleasableAsync(params Dictionary<string, object?>[] lines)
    {
        if (await CountAsync("SELECT count(*) FROM kernel.address WHERE party_id = @id AND NOT is_anonymised", ("id", Party)) == 0)
        {
            await FullAddressAsync(Party, "Supplier street 1", "Legal");
        }

        return Id(await CreateAsync(Body(lines.Length == 0 ? [Line().With("unitPrice", "2.5")] : lines)));
    }

    /// <summary>The members CREATE requires, with the header warehouse and one line of 10.</summary>
    public Dictionary<string, object?> Body(params Dictionary<string, object?>[] lines) => new(StringComparer.Ordinal)
    {
        ["companyId"] = LifecycleTestData.Se01,
        ["supplierRoleId"] = Role,
        ["documentDate"] = LifecycleTestData.June,
        ["warehouseId"] = LifecycleTestData.DefaultWarehouse,
        ["lines"] = lines.Length == 0 ? [Line()] : lines,
    };

    /// <summary>The same without the members only CREATE has to give.</summary>
    public Dictionary<string, object?> Change(params Dictionary<string, object?>[] lines)
    {
        Dictionary<string, object?> body = Body(lines);
        body.Remove("companyId");
        body.Remove("supplierRoleId");
        return body;
    }

    public Dictionary<string, object?> Line(int number = 1, string quantity = "10", Guid? item = null) =>
        new(StringComparer.Ordinal) { ["lineNumber"] = number, ["itemId"] = item ?? Item, ["quantity"] = quantity };

    public Task<CommandReply> CreateAsync(Dictionary<string, object?> body, string? key = null, string? subject = null) => Host.PostAsync(Orders, body, key ?? NewKey(), subject: subject ?? Buyer, cancellationToken: _ct);

    public Task<CommandReply> UpdateAsync(Guid id, long version, Dictionary<string, object?> body, string? subject = null) => Host.PostAsync(Command(id, "update"), body, NewKey(), $"\"{version}\"", subject ?? Buyer, cancellationToken: _ct);

    public Task<CommandReply> CancelAsync(Guid id, long version, string? reason = "Ordered twice", string? subject = null) => Host.PostAsync(Command(id, "cancel"), new { reason }, NewKey(), $"\"{version}\"", subject ?? Buyer, cancellationToken: _ct);

    public Task<CommandReply> ReleaseAsync(Guid id, long version, string? subject = null, string? key = null) => Host.PostAsync(Command(id, "release"), null, key ?? NewKey(), $"\"{version}\"", subject ?? Buyer, cancellationToken: _ct);

    public Task<CommandReply> ReopenAsync(Guid id, long version, string? subject = null) => Host.PostAsync(Command(id, "reopen"), null, NewKey(), $"\"{version}\"", subject ?? Buyer, cancellationToken: _ct);

    public Task<CommandReply> ReadAsync(Guid id, Guid? company = null, string? subject = null) => Host.GetAsync(ReadPath(company ?? LifecycleTestData.Se01, id), subject ?? Buyer, cancellationToken: _ct);

    public Task<CommandReply> ListAsync(string query = "", Guid? company = null, string? subject = null) => Host.GetAsync(ListPath(company ?? LifecycleTestData.Se01, query), subject ?? Buyer, cancellationToken: _ct);

    public Task<object?> ScalarAsync(string sql, params (string Name, object? Value)[] parameters) => Host.ScalarAsync(sql, _ct, parameters);

    public async Task<long> CountAsync(string sql, params (string Name, object? Value)[] parameters) => (long)(await ScalarAsync(sql, parameters))!;

    /// <summary>How many rows of the audit trail, the outbox, the module's tables and the document hold the sentinel as plain text (D-66, D-73): none may.</summary>
    public Task<long> LeaksAsync() => CountAsync(
        "SELECT (SELECT count(*) FROM kernel.audit_event WHERE strpos(changes::text, @sentinel) > 0) + (SELECT count(*) FROM kernel.outbox_event WHERE strpos(payload::text, @sentinel) > 0) " +
        "+ (SELECT count(*) FROM purchasing.purchase_order o WHERE strpos(o::text, @sentinel) > 0) + (SELECT count(*) FROM purchasing.purchase_order_line l WHERE strpos(l::text, @sentinel) > 0) " +
        "+ (SELECT count(*) FROM kernel.document d WHERE strpos(d::text, @sentinel) > 0)", ("sentinel", TestPersonalData.Sentinel));

    public ValueTask DisposeAsync() => _access.DisposeAsync();
}

/// <summary>A host and its supplier, item and buyer, new for every test on the class's database.</summary>
public abstract class PurchaseOrderTestBase : IAsyncLifetime
{
    private readonly PostgresFixture _server;
    private readonly SeededDatabase _database;

    protected PurchaseOrderTestBase(PostgresFixture server, SeededDatabase database)
    {
        _server = server;
        _database = database;
    }

    private protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    private protected PurchaseOrderTestData Data { get; private set; } = null!;

    private protected string ConnectionStringFor(string role) => _database.ConnectionStringFor(role);

    public async ValueTask InitializeAsync() => Data = await PurchaseOrderTestData.StartAsync(_server, _database, Ct);

    public async ValueTask DisposeAsync()
    {
        await Data.DisposeAsync();
        GC.SuppressFinalize(this);
    }
}
