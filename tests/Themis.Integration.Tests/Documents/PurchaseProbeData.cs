using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Themis.FixtureModule.Contracts;
using Themis.Integration.Tests.MasterData;
using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.MasterData;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Primitives;

namespace Themis.Integration.Tests.Documents;

/// <summary>
/// Stands in for the handler of FIXTURE_ORDER.RELEASE: the steps a test gives for one order run in that order's command, on the contract and the
/// command's own transaction. The order itself is only the carrier.
/// </summary>
internal sealed class DocumentScript : ICommandHandler<ReleaseOrder, FixtureDocument>
{
    private readonly ConcurrentDictionary<Guid, Func<IModuleDocuments, ICommandContext, Task<IReadOnlyList<Error>>>> _steps = new();
    private IModuleDocuments _documents = null!;

    public Exception? Thrown { get; private set; }

    public DocumentScript With(IModuleDocuments documents)
    {
        _documents = documents;
        return this;
    }

    public void Set(Guid order, Func<IModuleDocuments, ICommandContext, Task<IReadOnlyList<Error>>> steps)
    {
        Thrown = null;
        _steps[order] = steps;
    }

    public async Task<Result<FixtureDocument>> HandleAsync(ReleaseOrder command, ICommandContext context, CancellationToken cancellationToken)
    {
        try
        {
            IReadOnlyList<Error> errors = await _steps[command.Id](_documents, context);
            return errors.Count > 0 ? Result<FixtureDocument>.Failure(errors) : new FixtureDocument(command.Id, null, DocumentStatus.Draft, 1, []);
        }
        catch (Exception exception)
        {
            Thrown = exception;
            throw;
        }
    }
}

/// <summary>
/// Documents of the type PROBE_PURCHASE (milestone 3 step 5, release 5-1), made through the document contract as a purchase order will be: a supplier with
/// two addresses, an item with pack units, and the calls of a CREATE, an UPDATE and a RELEASE. Each call runs in a command of its own.
/// </summary>
internal sealed class PurchaseProbeData
{
    public const string Type = "PROBE_PURCHASE";
    public const string PartyName = "Probe Supplier " + TestPersonalData.Sentinel;

    private readonly PipelineTestHost _host;
    private readonly DocumentScript _script;
    private readonly ModuleDocumentTestData _orders;
    private readonly CancellationToken _ct;

    private PurchaseProbeData(PipelineTestHost host, DocumentScript script, CancellationToken cancellationToken)
    {
        _host = host;
        _script = script;
        _orders = new ModuleDocumentTestData(host, cancellationToken);
        _ct = cancellationToken;
    }

    public static ModuleDocumentHeader Header { get; } = new(LifecycleTestData.Se01, BusinessDate.Parse(LifecycleTestData.June), WarehouseId: LifecycleTestData.DefaultWarehouse);

    public IModuleDocuments Documents => _host.Services.GetRequiredService<IModuleDocuments>();

    public Exception? Thrown => _script.Thrown;

    public ModuleDocumentTestData Orders => _orders;

    public Guid Item { get; private set; }

    public Guid Party { get; private set; }

    public Guid Role { get; private set; }

    public Guid Address { get; private set; }

    /// <summary>A header with the supplier.</summary>
    public ModuleDocumentHeader OfSupplier => Header with { PartyRoleId = Role };

    public static Action<IServiceCollection> Register(DocumentScript script) =>
        services => services.AddSingleton<ICommandHandler<ReleaseOrder, FixtureDocument>>(provider => script.With(provider.GetRequiredService<IModuleDocuments>()));

    public static async Task<PurchaseProbeData> CreateAsync(PipelineTestHost host, DocumentScript script, CancellationToken cancellationToken)
    {
        PurchaseProbeData data = new(host, script, cancellationToken);
        await data._orders.SeriesAsync();
        CommandReply series = await host.PostAsync("/v1/kernel/number-series", new { companyId = LifecycleTestData.Se01, documentType = Type, prefix = "PP-", padding = 4, seriesScope = "Continuous", startNumber = 1 }, ModuleDocumentTestData.NewKey(), cancellationToken: cancellationToken);
        Assert.True(series.Status == 200, series.Body);
        data.Item = await data._orders.ItemAsync();
        (data.Party, data.Role) = await data.SupplierAsync();
        data.Address = await data.AddressAsync(data.Party);
        return data;
    }

    /// <summary>The second company SE02, made once in the class's database.</summary>
    public async Task<Guid> SecondCompanyAsync() =>
        await _host.ScalarAsync("SELECT id FROM kernel.company WHERE code = 'SE02'", _ct) is Guid company ? company : await new LifecycleTestData(_host, _ct).SecondCompanyAsync();

    /// <summary>A new party with an Active Supplier role, in SE01 unless another company is named.</summary>
    public async Task<(Guid Party, Guid Role)> SupplierAsync(Guid? company = null, string partyType = "Organisation")
    {
        // A name of its own, since R-MD-01 asks for an override for a second party of one name.
        CommandReply party = await _host.PostAsync("/v1/kernel/parties", PartyBodies.Create($"{PartyName} {Guid.NewGuid():N}", partyType: partyType), ModuleDocumentTestData.NewKey(), cancellationToken: _ct);
        Assert.True(party.Status == 200, party.Body);
        Guid id = party.Json!["id"]!.GetValue<Guid>();
        return (id, await RoleAsync(id, company));
    }

    /// <summary>An Active role of the party, in SE01 unless another company is named.</summary>
    public async Task<Guid> RoleAsync(Guid party, Guid? company = null)
    {
        // The terms stay in the class's database when the idempotency record that would give them again is gone.
        if (await _host.ScalarAsync("SELECT id FROM kernel.payment_terms WHERE code = 'ROLE30'", _ct) is not Guid terms)
        {
            terms = await PartyRoleBodies.TermsAsync(_host, _ct);
        }

        return await PartyDetailBodies.IdAsync(PartyRoleBodies.CreateAsync(_host, PartyRoleBodies.Create(party, terms, company), ModuleDocumentTestData.NewKey(), _ct));
    }

    /// <summary>A BillTo and ShipTo address of the party, with a value in every field.</summary>
    public Task<Guid> AddressAsync(Guid party, string line1 = "Lagergatan 7") => PartyDetailBodies.IdAsync(PartyDetailBodies.CreateAddressAsync(_host,
        PartyDetailBodies.Address(party, ["BillTo", "ShipTo"]).With("line1", TestPersonalData.Name(line1)).With("line2", TestPersonalData.Name("Port 3")).With("attention", TestPersonalData.Name("Goods in")).With("region", TestPersonalData.Name("Uppland")).With("postalCode", TestPersonalData.Name("75320")),
        ModuleDocumentTestData.NewKey(), _ct));

    public Task<Guid> UnitAsync(string code, string factor, params string[] purposes) => new LifecycleTestData(_host, _ct).ItemUnitAsync(Item, code, ModuleDocumentTestData.NewKey(), factor, purposes);

    public ModuleDocumentLineInput Line(int number = 1, decimal quantity = 3m, string? unit = null, string price = "10") =>
        new(number, Item, quantity, StockStatus.Available, UnitCode: unit is null ? null : UnitCode.From(unit), UnitPrice: UnitPrice.Parse(price));

    /// <summary>Runs the steps in a command of their own, on a new carrier order.</summary>
    public async Task<CommandReply> RunAsync(Func<IModuleDocuments, ICommandContext, Task<IReadOnlyList<Error>>> steps)
    {
        Func<Task<CommandReply>> run = await PreparedAsync(steps);
        return await run();
    }

    /// <summary>The carrier is there, so that a race starts at the first step.</summary>
    public async Task<Func<Task<CommandReply>>> PreparedAsync(Func<IModuleDocuments, ICommandContext, Task<IReadOnlyList<Error>>> steps)
    {
        Doc carrier = await _orders.OrderAsync(Item, "1");
        _script.Set(carrier.Id, steps);
        return () => _orders.OrderCommandAsync(carrier, "release");
    }

    /// <summary>Runs one call that must succeed and returns what it answered.</summary>
    public async Task<T> SucceedAsync<T>(Func<IModuleDocuments, ICommandContext, Task<Result<T>>> call)
        where T : notnull
    {
        T? value = default;
        CommandReply reply = await RunAsync(async (documents, context) =>
        {
            Result<T> result = await call(documents, context);
            value = result.IsSuccess ? result.Value : default;
            return result.Errors;
        });
        Assert.True(reply.Status == 200, $"{reply.Body} {Thrown}");
        return value!;
    }

    /// <summary>The status, the rule and the code of a call that is refused and keeps nothing.</summary>
    public async Task<string> RefusalAsync<T>(Func<IModuleDocuments, ICommandContext, Task<Result<T>>> call)
    {
        Func<Task<CommandReply>> run = await PreparedAsync(async (documents, context) => (await call(documents, context)).Errors);
        string before = await RowsAsync();
        CommandReply reply = await run();
        Assert.Equal(before, await RowsAsync());
        return string.Join(' ', new[] { reply.Status.ToString(CultureInfo.InvariantCulture), reply.RuleId, reply.Code }.Where(part => part is not null));
    }

    /// <summary>The steps are a defect of a handler: an InvalidOperationException with the text, a 500, and every row as it was.</summary>
    public async Task AssertDefectAsync(string message, Func<IModuleDocuments, ICommandContext, Task> calls)
    {
        Func<Task<CommandReply>> run = await PreparedAsync(async (documents, context) =>
        {
            await calls(documents, context);
            return [];
        });
        string before = await RowsAsync();
        CommandReply reply = await run();
        Assert.True(reply.Status == 500, $"{message}: {reply.Status} {reply.Body}");
        Assert.Contains(message, Assert.IsType<InvalidOperationException>(Thrown).Message, StringComparison.Ordinal);
        Assert.Equal(before, await RowsAsync());
    }

    /// <summary>A Draft of the supplier with the lines given.</summary>
    public Task<ModuleDocument> DraftAsync(params ModuleDocumentLineInput[] lines) =>
        SucceedAsync((documents, context) => documents.CreateAsync(context, Type, "CREATE", OfSupplier, lines, null, _ct));

    /// <summary>The RELEASE of a purchase order, in the order of its locks (S5-4, D-90): the order, the company, the party role, the item units, then the change.</summary>
    public async Task<IReadOnlyList<Error>> ReleaseAsync(IModuleDocuments documents, ICommandContext context, ModuleDocument draft, IReadOnlyCollection<Guid> units, Func<string, Task>? afterLock = null, bool snapshots = true)
    {
        afterLock ??= _ => Task.CompletedTask;
        Result<ModuleDocument> own = await documents.LockOwnAsync(context, Type, draft.Id, draft.Version, _ct);
        if (own.IsFailure)
        {
            return own.Errors;
        }

        await afterLock("own");
        Result<CompanyInfo> company = await documents.LockCompanyAsync(context, draft.CompanyId, _ct);
        await afterLock("company");
        Result<PartyRoleView> role = await documents.LockPartyRoleAsync(context, Type, draft.PartyRoleId!.Value, _ct);
        await afterLock("role");
        if (company.IsFailure || role.IsFailure)
        {
            return [.. company.Errors, .. role.Errors];
        }

        IReadOnlyList<ItemUnitView> locked = await documents.LockItemUnitsAsync(context, units, _ct);
        await afterLock("units");

        // The guards of the order itself, as a handler makes them on what it read after its locks.
        if (company.Value.Status != CompanyStatus.Active)
        {
            return [Error.Rule("R-DOC-01", "company_not_active", "The company is not Active.")];
        }

        if (role.Value.Status != MasterDataStatus.Active)
        {
            return [Error.Rule("R-DOC-01", "party_role_not_active", "The supplier is not Active.")];
        }

        if (own.Value.Lines.Any(line => locked.FirstOrDefault(unit => unit.ItemId == line.ItemId && unit.UnitCode == line.UnitCode) is { } unit && unit.FactorToBase.Value * line.Quantity != line.QuantityBase))
        {
            return [Error.Rule("R-DOC-01", "line_base_quantity_stale", "A factor changed.")];
        }

        return (await documents.TransitionAsync(context, Type, draft.Id, "RELEASE", draft.Version, snapshots ? Derived(own.Value) : new ModuleDocumentDerived(), null, _ct)).Errors;
    }

    public ModuleDocumentDerived Derived(ModuleDocument order, Guid? address = null) => new(
        Reason: "Released for test", ExchangeRate: Rate.Parse("11.25"),
        PartyAddress: new DocumentAddressSource(Party, address ?? Address), BillTo: new DocumentAddressSource(Party, address ?? Address), ShipTo: new DocumentAddressSource(Party, address ?? Address),
        Lines: [.. order.Lines.Select(line => new ModuleDocumentLineDerived(line.Id, LineNetAmount: 30.5m, OpenQuantityBase: line.QuantityBase))]);

    public async Task<ModuleDocument> ReleasedAsync(ModuleDocument draft)
    {
        CommandReply reply = await RunAsync((documents, context) => ReleaseAsync(documents, context, draft, []));
        Assert.True(reply.Status == 200, $"{reply.Body} {Thrown}");
        return await FindAsync(draft.Id);
    }

    public async Task<ModuleDocument> FindAsync(Guid id)
    {
        await using IKernelUnitOfWork unitOfWork = await OpenAsync();
        return await Documents.FindAsync(unitOfWork, Type, id, _ct) ?? throw new InvalidOperationException($"Document {id} was not found.");
    }

    /// <summary>A unit of work in the context of one company, SE01 unless named, as a query of that company has one (D-79).</summary>
    public async Task<IKernelUnitOfWork> OpenAsync(Guid? company = null)
    {
        IKernelUnitOfWork unitOfWork = await _host.Services.GetRequiredService<IUnitOfWorkFactory>().BeginAsync(UnitOfWorkContext.Installation, _ct);
        await unitOfWork.NarrowAsync(RequestScope.ForCompany(company ?? LifecycleTestData.Se01), _ct);
        return unitOfWork;
    }

    /// <summary>Everything a call of the contract may write, as text.</summary>
    public async Task<string> RowsAsync() => await _orders.RowsAsync() + (string?)await _host.ScalarAsync(
        "SELECT concat_ws('|', (SELECT string_agg(t::text, ';' ORDER BY t::text) FROM kernel.document_link t), (SELECT string_agg(t::text, ';' ORDER BY t::text) FROM kernel.personal_data_value t))", _ct);

    /// <summary>The changes of the last audit event of the entity.</summary>
    public async Task<JsonObject> AuditAsync(Guid entity, string entityType = "Document") =>
        JsonNode.Parse((string)(await _host.ScalarAsync("SELECT changes::text FROM kernel.audit_event WHERE entity_id = @id AND entity_type = @type ORDER BY occurred_at DESC, id DESC LIMIT 1", _ct, ("id", entity), ("type", entityType)))!)!.AsObject();

    /// <summary>The payload of the last outbox event of the document.</summary>
    public async Task<JsonObject> EventAsync(Guid document) =>
        JsonNode.Parse((string)(await _host.ScalarAsync("SELECT payload::text FROM kernel.outbox_event WHERE aggregate_id = @id ORDER BY occurred_at DESC, id DESC LIMIT 1", _ct, ("id", document)))!)!.AsObject();
}
