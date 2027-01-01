using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Themis.Integration.Tests.MasterData;
using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Organisation;
using Themis.Kernel.Primitives;

namespace Themis.Integration.Tests.Purchasing;

/// <summary>
/// PURCHASE_ORDER.RELEASE against the commands that change what it decides on, each in both orders where both exist (milestone 3 step 5, release 5-3; P35-7,
/// D-90): the change waits for a release that holds its locks, and a release that waited decides on what the change left (RR-67).
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class PurchaseOrderReleaseRaceTests : PurchaseOrderTestBase, IClassFixture<SeededDatabase>
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private static readonly string[] ReadTables = ["warehouse", "site", "item", "item_company", "address", "party", "payment_terms", "currency"];

    private readonly PostgresFixture _server;
    private readonly SeededDatabase _database;
    private Guid _unit;
    private Guid _warehouse;
    private Guid _itemCompany;

    public PurchaseOrderReleaseRaceTests(PostgresFixture server, SeededDatabase database)
        : base(server, database)
    {
        _server = server;
        _database = database;
    }

    /// <summary>Each command with what it answers once the release has ended. Since release 5-4 a Released order holds off the DEACTIVATE of what it names and the ITEM.UPDATE (S5-9); only the last one shows a wait, since a Draft holds off the others too.</summary>
    [Theory]
    [InlineData("PARTY_ROLE.BLOCK", 200, null)]
    [InlineData("PARTY_ROLE.DEACTIVATE", 422, "R-DOC-01")]
    [InlineData("ITEM_UNIT.UPDATE", 422, "R-UOM-01")]
    [InlineData("ITEM.UPDATE", 422, "R-DOC-01")]
    [InlineData("ITEM_COMPANY.DEACTIVATE", 422, "R-DOC-01")]
    [InlineData("WAREHOUSE.DEACTIVATE", 422, "R-DOC-01")]
    [InlineData("COMPANY.UPDATE", 200, null)]
    public async Task R_LED_08_P35_7_D_90_a_command_that_changes_what_a_RELEASE_read_waits_until_it_ends(string change, int status, string? rule)
    {
        Guid id = await OrderAsync();
        LifecycleTestData.Gate gate = HoldAfter(nameof(IModuleDocuments.LockItemUnitsAsync));
        Task<CommandReply> releasing = Data.ReleaseAsync(id, 1);
        await ReachedAsync(gate, releasing);
        Task<CommandReply> changing = ChangeAsync(change);
        await Data.Host.WaitForLockWaiterAsync(changing, $"The lock of a RELEASE that {change} needs", Ct);
        gate.Release();

        PurchaseOrderTestData.Ok(await releasing);
        Assert.True((status, rule) == ((await changing).Status, (await changing).RuleId), $"{change}: {(await changing).Status} {(await changing).Body}");
        Assert.Equal(rule == "R-DOC-01", (await changing).Code == "open_documents");
        Assert.Equal(0L, Data.Host.Retries);
    }

    [Theory]
    [InlineData("PARTY_ROLE.BLOCK", "party_role_not_active")]
    [InlineData("ITEM_UNIT.UPDATE", "line_base_quantity_stale")]
    [InlineData("ITEM.UPDATE", "item_not_stocked")]
    public async Task RR_67_P35_7_D_90_a_RELEASE_that_waited_for_the_change_decides_on_what_it_left(string change, string refusal)
    {
        Guid id = await OrderAsync();
        LifecycleTestData.Gate gate = HoldChanges();
        Task<CommandReply> changing = ChangeAsync(change);
        await ReachedAsync(gate, changing);
        Task<CommandReply> releasing = Data.ReleaseAsync(id, 1);
        await Data.Host.WaitForLockWaiterAsync(releasing, $"The lock of {change} that a RELEASE needs", Ct);
        gate.Release();

        PurchaseOrderTestData.Ok(await changing);
        Assert.Equal((422, "R-DOC-01", refusal), ((await releasing).Status, (await releasing).RuleId, (await releasing).Code));
        Assert.Equal("Draft", await Data.Lifecycle.StatusAsync("document", id));
        Assert.Equal(0L, Data.Host.Retries);
    }

    /// <summary>
    /// The limit of release 5-4: an UPDATE of a draft checks and writes its lines without a lock on the company; only its outbox row, written last, waits for the company row that a
    /// DEACTIVATE holds. So it can add a line that names what the DEACTIVATE, whose guard did not see that line, makes Inactive. The next RELEASE refuses the order.
    /// </summary>
    [Theory]
    [InlineData("ITEM_COMPANY.DEACTIVATE", "item_not_active")]
    [InlineData("WAREHOUSE.DEACTIVATE", "warehouse_not_active")]
    public async Task R_DOC_01_P35_7_S5_9_D_90_a_line_that_an_UPDATE_adds_beside_a_DEACTIVATE_gets_through_and_the_RELEASE_is_refused(string change, string refusal)
    {
        Guid item = (await Data.Lifecycle.ItemAsync($"PO-{Guid.NewGuid():N}"[..20].ToUpperInvariant())).Item;
        Guid id = await Data.ReleasableAsync(Data.Line(item: item).With("unitPrice", "1"));
        _warehouse = await Data.Lifecycle.WarehouseAsync($"R{Guid.NewGuid():N}"[..12].ToUpperInvariant());
        _itemCompany = await ItemCompanyAsync();
        LifecycleTestData.Gate gate = HoldChanges();
        Task<CommandReply> changing = ChangeAsync(change);
        await ReachedAsync(gate, changing);
        Task<CommandReply> updating = Data.UpdateAsync(id, 1, Data.Change(Data.Line().With("unitPrice", "1").With("warehouseId", _warehouse)));
        await Data.Host.WaitForLockWaiterAsync(updating, $"The company row that {change} holds and the outbox row of the UPDATE refers to", Ct);
        gate.Release();

        PurchaseOrderTestData.Ok(await changing);
        PurchaseOrderTestData.Ok(await updating);
        CommandReply released = await Data.ReleaseAsync(id, 2);
        Assert.Equal((422, "R-DOC-01", refusal), (released.Status, released.RuleId, released.Code));
        Assert.Equal(0L, Data.Host.Retries);
    }

    /// <summary>
    /// What a RELEASE reads after its locks, when it waited for a row to become Inactive. PARTY_ROLE, ITEM_COMPANY and WAREHOUSE.DEACTIVATE are refused now while a draft names their
    /// row (open_documents, release 5-4), so none of them can be held in front of this RELEASE. The raw statements stand in for them: they take the lock that the command
    /// holds against a RELEASE, the role's own row or the company row FOR UPDATE, and change the two columns that the command changes, status and version.
    /// </summary>
    [Theory]
    [InlineData("party_role", "party_role_not_active")]
    [InlineData("item_company", "item_not_active")]
    [InlineData("warehouse", "warehouse_not_active")]
    public async Task RR_67_P35_7_D_90_a_RELEASE_that_waited_for_a_row_to_become_Inactive_is_refused(string table, string refusal)
    {
        Guid id = await OrderAsync();
        Guid row = table switch { "party_role" => Data.Role, "item_company" => _itemCompany, _ => _warehouse };
        string company = table == "party_role" ? "" : $"SELECT id FROM kernel.company WHERE id = '{LifecycleTestData.Se01}' FOR UPDATE; ";
        await using NpgsqlConnection raw = await PostgresFixture.OpenAsync(_database.SuperuserConnectionString, Ct);
        await ExecuteAsync(raw, $"BEGIN; {company}UPDATE kernel.{table} SET status = 'Inactive', version = version + 1 WHERE id = '{row}'");
        Task<CommandReply> releasing = Data.ReleaseAsync(id, 1);
        await Data.Host.WaitForLockWaiterAsync(releasing, $"The lock against a change of {table}", Ct);
        await ExecuteAsync(raw, "COMMIT");
        Assert.Equal((422, "R-DOC-01", refusal), ((await releasing).Status, (await releasing).RuleId, (await releasing).Code));
        Assert.Equal("Draft", await Data.Lifecycle.StatusAsync("document", id));
        Assert.Equal(0L, Data.Host.Retries);
    }

    /// <summary>S5-10: the rounding mode is the one of the company row the release locked. 0.125 is a half of a cent: 0.13 away from zero, 0.12 to even.</summary>
    [Fact]
    public async Task R_MON_02_P35_7_a_RELEASE_that_waited_for_COMPANY_UPDATE_rounds_with_the_new_mode()
    {
        Guid id = await Data.ReleasableAsync(Data.Line(quantity: "1").With("unitPrice", "0.125"));
        LifecycleTestData.Gate gate = HoldChanges();
        Task<CommandReply> changing = RoundingAsync("HalfEven");
        await ReachedAsync(gate, changing);
        Task<CommandReply> releasing = Data.ReleaseAsync(id, 1);
        await Data.Host.WaitForLockWaiterAsync(releasing, "The company row lock of a RELEASE", Ct);
        gate.Release();

        PurchaseOrderTestData.Ok(await changing);
        Assert.Equal("0.12", PurchaseOrderTestData.Ok(await releasing)["lines"]![0]!["lineNetAmount"]!.GetValue<string>());
        PurchaseOrderTestData.Ok(await RoundingAsync("HalfAwayFromZero"));
        Assert.Equal(0L, Data.Host.Retries);
    }

    /// <summary>COMPANY.DEACTIVATE counts open documents, so it is refused while a draft can still be released and, since release 5-4 (S5-9), once the order is Released.</summary>
    [Fact]
    public async Task R_LED_08_P35_7_D_90_COMPANY_DEACTIVATE_waits_for_the_RELEASE_and_then_finds_the_Released_order_and_a_raw_change_is_seen()
    {
        Guid company = await Data.Lifecycle.SecondCompanyAsync();
        Guid warehouse = await Data.Lifecycle.PostingSetupAsync(company);
        await Data.SeriesAsync(company);
        await Data.Access.AssignAsync(Data.BuyerId, Data.BuyerRole, company: company);
        PurchaseOrderTestData.Ok(await Data.Lifecycle.CreateItemCompanyAsync(Data.Item, company, PurchaseOrderTestData.NewKey()));
        (Guid party, Guid role) = await Data.SupplierAsync(company);
        await Data.FullAddressAsync(party, "Second street", "Legal");
        Guid id = PurchaseOrderTestData.Id(await Data.CreateAsync(Data.Body(Data.Line().With("unitPrice", "1")).With("companyId", company).With("supplierRoleId", role).With("warehouseId", warehouse)));
        Assert.Equal((422, "R-DOC-01"), ((await DeactivateAsync(company)).Status, (await DeactivateAsync(company)).RuleId));

        // No command makes a company with a draft Inactive, so the change that the release waits for is a raw one.
        await using (NpgsqlConnection raw = await PostgresFixture.OpenAsync(_database.SuperuserConnectionString, Ct))
        {
            await ExecuteAsync(raw, $"BEGIN; UPDATE kernel.company SET status = 'Inactive' WHERE id = '{company}'");
            Task<CommandReply> waiting = Data.ReleaseAsync(id, 1);
            await Data.Host.WaitForLockWaiterAsync(waiting, "The company row lock of a RELEASE", Ct);
            await ExecuteAsync(raw, "COMMIT");
            Assert.Equal((422, "R-DOC-01", "company_not_active"), ((await waiting).Status, (await waiting).RuleId, (await waiting).Code));
            await ExecuteAsync(raw, $"UPDATE kernel.company SET status = 'Active' WHERE id = '{company}'");
        }

        LifecycleTestData.Gate gate = HoldAfter(nameof(IModuleDocuments.LockPartyRoleAsync));
        Task<CommandReply> releasing = Data.ReleaseAsync(id, 1);
        await ReachedAsync(gate, releasing);
        Task<CommandReply> deactivating = DeactivateAsync(company);
        await Data.Host.WaitForLockWaiterAsync(deactivating, "The row lock of the company", Ct);
        gate.Release();
        PurchaseOrderTestData.Ok(await releasing);
        Assert.Equal((422, "R-DOC-01", "open_documents"), ((await deactivating).Status, (await deactivating).RuleId, (await deactivating).Code));
        PurchaseOrderTestData.Ok(await Data.CancelAsync(id, 2));
        PurchaseOrderTestData.Ok(await DeactivateAsync(company));
        Assert.Equal(0L, Data.Host.Retries);
    }

    [Theory]
    [InlineData("release")]
    [InlineData("update")]
    [InlineData("cancel")]
    public async Task R_LED_08_R_API_02_P35_7_a_second_command_on_the_order_waits_at_its_row_and_is_stale(string second)
    {
        Guid id = await Data.ReleasableAsync();
        LifecycleTestData.Gate gate = HoldAfter(nameof(IModuleDocuments.LockOwnAsync));
        Task<CommandReply> releasing = Data.ReleaseAsync(id, 1);
        await ReachedAsync(gate, releasing);
        Data.Hold.After = null;
        Task<CommandReply> waiting = second switch
        {
            "release" => Data.ReleaseAsync(id, 1),
            "update" => Data.UpdateAsync(id, 1, Data.Change()),
            _ => Data.CancelAsync(id, 1),
        };
        await Data.Host.WaitForLockWaiterAsync(waiting, "The row lock of the order", Ct);
        gate.Release();

        PurchaseOrderTestData.Ok(await releasing);
        Assert.Equal((412, "R-API-02", "version_stale"), ((await waiting).Status, (await waiting).RuleId, (await waiting).Code));
        Assert.Equal(0L, Data.Host.Retries);
    }

    /// <summary>
    /// No lock holds an address, so ADDRESS.ANONYMISE can end between the choice of the supplier's address and the kernel's read of it. The release has then written
    /// the document, and its refusal keeps none of that: no status, no value row, no audit entry, no event.
    /// </summary>
    [Fact]
    public async Task S5_8_R_MD_03_an_address_anonymised_after_it_was_chosen_refuses_the_RELEASE_which_keeps_nothing()
    {
        Guid legal = await Data.FullAddressAsync(Data.Party, "Erased street", "Legal", validTo: "2027-06-01");
        Guid id = await Data.ReleasableAsync();
        AddressReadHook hook = new();
        await using PipelineTestHost host = await PipelineTestHost.StartAsync(_server, new NpgsqlConnectionStringBuilder(_database.SuperuserConnectionString).Database, services =>
        {
            services.AddSingleton<OrganisationReader>();
            services.AddSingleton<IOrganisationReader>(provider => new HookedOrganisationReader(provider.GetRequiredService<OrganisationReader>(), hook));
        });
        const string Rows = "SELECT (SELECT d::text FROM kernel.document d WHERE d.id = @id) || (SELECT string_agg(l::text, '') FROM kernel.document_line l WHERE l.document_id = @id) || (SELECT o::text FROM purchasing.purchase_order o WHERE o.id = @id) " +
            "|| (SELECT count(*) FROM kernel.personal_data_value WHERE entity_id = @id) || ' ' || (SELECT count(*) FROM kernel.audit_event WHERE command_name = 'PURCHASE_ORDER.RELEASE') || ' ' || (SELECT count(*) FROM kernel.outbox_event WHERE aggregate_id = @id)";
        object? before = await Data.ScalarAsync(Rows, ("id", id));
        // The company's own addresses are the last thing the release reads before it calls the kernel; the kernel then reads the supplier's again.
        List<Guid> reads = [];
        hook.After = async party =>
        {
            reads.Add(party);
            if (reads.Count == 2)
            {
                PurchaseOrderTestData.Ok(await PartyDetailBodies.ChangeAsync(Data.Host, PartyDetailBodies.AddressesRoute, legal, "anonymise", 1, null, PurchaseOrderTestData.NewKey(), Ct).WaitAsync(Wait, Ct));
            }
        };

        CommandReply refused = await host.PostAsync(PurchaseOrderTestData.Command(id, "release"), null, PurchaseOrderTestData.NewKey(), "\"1\"", Data.Buyer, cancellationToken: Ct);

        Assert.Equal((422, "R-DOC-01", "supplier_address_not_valid"), (refused.Status, refused.RuleId, refused.Code));
        Assert.Equal((Data.Party, Data.Party), (reads[0], reads[2]));
        Assert.Equal(before, await Data.ScalarAsync(Rows, ("id", id)));
    }

    /// <summary>
    /// The circle a RELEASE can join (design note, f): it holds its company and waits for the role; the change of the role waits for another company, which its
    /// outbox row names; an ITEM.UPDATE holds that one and wants the first. The two others are raw statements here. PostgreSQL ends one of the three, and when it is the
    /// release, the whole command runs again (D-41).
    /// </summary>
    [Fact]
    public async Task D_41_R_LED_08_a_RELEASE_in_a_circle_of_three_commands_ends_well_after_a_retry_of_the_whole_command()
    {
        Guid id = await Data.ReleasableAsync();
        Guid other = await Data.Access.CreateUpdatableCompanyAsync("Europe/Stockholm");
        await using NpgsqlConnection role = await PostgresFixture.OpenAsync(_database.SuperuserConnectionString, Ct);
        await using NpgsqlConnection item = await PostgresFixture.OpenAsync(_database.SuperuserConnectionString, Ct);
        // The release looks for a circle first, so that it is the one PostgreSQL ends.
        await ExecuteAsync(item, $"SET deadlock_timeout = '20s'; BEGIN; SELECT id FROM kernel.company WHERE id = '{other}' FOR UPDATE");
        await ExecuteAsync(role, $"SET deadlock_timeout = '20s'; BEGIN; UPDATE kernel.party_role SET version = version + 1 WHERE id = '{Data.Role}'");
        Task<CommandReply> releasing = Data.ReleaseAsync(id, 1);
        await Data.Host.WaitForLockWaiterAsync(releasing, "The row lock of the supplier role", Ct);
        Task company = ExecuteAsync(role, $"SELECT id FROM kernel.company WHERE id = '{other}' FOR KEY SHARE");
        Task first = ExecuteAsync(item, $"SELECT id FROM kernel.company WHERE id = '{LifecycleTestData.Se01}' FOR UPDATE");

        await first.WaitAsync(Wait, Ct);
        await ExecuteAsync(item, "ROLLBACK");
        await company.WaitAsync(Wait, Ct);
        await ExecuteAsync(role, "ROLLBACK");
        PurchaseOrderTestData.Ok(await releasing);
        Assert.Equal(1L, Data.Host.RetriesBySqlState["40P01"]);
    }

    /// <summary>After its four locks a RELEASE waits for no row of the master data it read or refers to: its updates change no foreign key of theirs.</summary>
    [Fact]
    public async Task R_LED_08_D_90_a_RELEASE_waits_for_no_row_of_the_master_data_beyond_its_own_locks()
    {
        Guid address = await Data.FullAddressAsync(Data.Party, "Held street", "Legal");
        Guid id = PurchaseOrderTestData.Id(await Data.CreateAsync(Data.Body(Data.Line().With("unitPrice", "1")).With("supplierAddressId", address)));
        await using NpgsqlConnection held = await PostgresFixture.OpenAsync(_database.SuperuserConnectionString, Ct);
        await ExecuteAsync(held, "BEGIN; " + string.Join("; ", ReadTables.Select(table => $"SELECT 1 FROM kernel.{table} FOR UPDATE")));
        PurchaseOrderTestData.Ok(await Data.ReleaseAsync(id, 1).WaitAsync(Wait, Ct));
        await ExecuteAsync(held, "ROLLBACK");
    }

    /// <summary>An order of one line in the pack unit BX, in a warehouse of its own, with every lock a RELEASE can take.</summary>
    private async Task<Guid> OrderAsync()
    {
        _unit = await Data.Lifecycle.ItemUnitAsync(Data.Item, "BX", PurchaseOrderTestData.NewKey(), "100");
        _warehouse = await Data.Lifecycle.WarehouseAsync($"R{Guid.NewGuid():N}"[..12].ToUpperInvariant());
        _itemCompany = await ItemCompanyAsync();
        return await Data.ReleasableAsync(Data.Line().With("unitCode", "BX").With("unitPrice", "1").With("warehouseId", _warehouse));
    }

    private async Task<Guid> ItemCompanyAsync() => (Guid)(await Data.ScalarAsync("SELECT id FROM kernel.item_company WHERE item_id = @item AND company_id = @company", ("item", Data.Item), ("company", LifecycleTestData.Se01)))!;

    private async Task<CommandReply> ChangeAsync(string change)
    {
        string key = PurchaseOrderTestData.NewKey();
        return change switch
        {
            "PARTY_ROLE.BLOCK" => await PartyRoleBodies.CommandAsync(Data.Host, Data.Role, "block", 1, key, Ct),
            "PARTY_ROLE.DEACTIVATE" => await PartyRoleBodies.CommandAsync(Data.Host, Data.Role, "deactivate", 1, key, Ct),
            "ITEM_UNIT.UPDATE" => await Data.Lifecycle.UpdateItemUnitAsync(_unit, 1, key, "50"),
            "ITEM.UPDATE" => await Data.Lifecycle.UpdateItemAsync(Data.Item, 1, key, itemType: "Service"),
            "ITEM_COMPANY.DEACTIVATE" => await Data.Lifecycle.ItemCompanyAsync(_itemCompany, "deactivate", 1, key),
            "WAREHOUSE.DEACTIVATE" => await Data.Lifecycle.WarehouseCommandAsync(_warehouse, "deactivate", 1, key),
            "COMPANY.UPDATE" => await RoundingAsync("HalfAwayFromZero"),
            _ => throw new ArgumentOutOfRangeException(nameof(change), change, "No such change."),
        };
    }

    private async Task<CommandReply> RoundingAsync(string mode) => await Data.Host.PostAsync(OrganisationBodies.CompanyUpdate(LifecycleTestData.Se01), OrganisationBodies.Se01Update(roundingMode: mode), PurchaseOrderTestData.NewKey(),
        $"\"{await Data.Lifecycle.VersionAsync("company", LifecycleTestData.Se01)}\"", cancellationToken: Ct);

    private async Task<CommandReply> DeactivateAsync(Guid company) => await Data.Lifecycle.CompanyCommandAsync(company, "deactivate", await Data.Lifecycle.VersionAsync("company", company), PurchaseOrderTestData.NewKey());

    private LifecycleTestData.Gate HoldAfter(string call)
    {
        LifecycleTestData.Gate gate = new();
        Data.Hold.After = (returned, cancellationToken) => returned == call ? gate.HoldAsync(cancellationToken) : Task.CompletedTask;
        return gate;
    }

    /// <summary>Holds the one command of the other side with its locks taken and its rows written.</summary>
    private LifecycleTestData.Gate HoldChanges()
    {
        LifecycleTestData.Gate gate = new();
        Data.Host.PartyDetailSeam.AfterWrites = (_, cancellationToken) => gate.HoldAsync(cancellationToken);
        Data.Host.ItemUnitSeam.AfterLocks = (_, cancellationToken) => gate.HoldAsync(cancellationToken);
        Data.Host.ItemUpdateSeam.AfterLocks = (_, cancellationToken) => gate.HoldAsync(cancellationToken);
        Data.Host.ItemCompanyLifecycleSeam.AfterLocks = (_, _, cancellationToken) => gate.HoldAsync(cancellationToken);
        Data.Host.OrganisationLifecycleSeam.AfterLocks = (_, _, _, cancellationToken) => gate.HoldAsync(cancellationToken);
        Data.Host.CompanyUpdateSeam.AfterVersionedUpdate = (_, cancellationToken) => gate.HoldAsync(cancellationToken);
        return gate;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using NpgsqlCommand command = new(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task ReachedAsync(LifecycleTestData.Gate gate, Task<CommandReply> running)
    {
        await Task.WhenAny(gate.Paused, running).WaitAsync(Wait, Ct);
        Assert.True(gate.Paused.IsCompleted, running.IsCompleted ? (await running).Body : "The command did not reach the pause.");
    }

    private sealed class AddressReadHook
    {
        public Func<Guid, Task>? After { get; set; }
    }

    /// <summary>The kernel's reader, with a hook after each read of a party's addresses.</summary>
    private sealed class HookedOrganisationReader(OrganisationReader inner, AddressReadHook hook) : IOrganisationReader
    {
        public Task<CompanyInfo?> GetCompanyAsync(IUnitOfWork unitOfWork, Guid companyId, CancellationToken cancellationToken) => inner.GetCompanyAsync(unitOfWork, companyId, cancellationToken);

        public Task<WarehouseInfo?> GetWarehouseAsync(IUnitOfWork unitOfWork, Guid warehouseId, CancellationToken cancellationToken) => inner.GetWarehouseAsync(unitOfWork, warehouseId, cancellationToken);

        public Task<PartyRoleView?> GetPartyRoleAsync(IUnitOfWork unitOfWork, Guid partyRoleId, CancellationToken cancellationToken) => inner.GetPartyRoleAsync(unitOfWork, partyRoleId, cancellationToken);

        public Task<PartyNameInfo?> GetPartyNameAsync(IUnitOfWork unitOfWork, Guid partyId, CancellationToken cancellationToken) => inner.GetPartyNameAsync(unitOfWork, partyId, cancellationToken);

        public async Task<IReadOnlyList<AddressView>> GetAddressesAsync(IUnitOfWork unitOfWork, Guid partyId, CancellationToken cancellationToken)
        {
            IReadOnlyList<AddressView> addresses = await inner.GetAddressesAsync(unitOfWork, partyId, cancellationToken);
            await (hook.After?.Invoke(partyId) ?? Task.CompletedTask);
            return addresses;
        }

        public BusinessDate BusinessDateFor(CompanyInfo company, DateTimeOffset instant) => inner.BusinessDateFor(company, instant);

        public Task<Result<FiscalPeriodInfo>> ResolveFiscalPeriodAsync(IUnitOfWork unitOfWork, Guid companyId, BusinessDate businessDate, CancellationToken cancellationToken) => inner.ResolveFiscalPeriodAsync(unitOfWork, companyId, businessDate, cancellationToken);
    }
}
