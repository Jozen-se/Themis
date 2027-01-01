using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Themis.Integration.Tests.MasterData;
using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Persistence;

namespace Themis.Integration.Tests.Purchasing;

/// <summary>The guards of the DEACTIVATE commands and of ITEM.UPDATE on open documents (milestone 3 step 5, release 5-4; S5-9, D-90). Their races are in PurchaseOrderRaceTests and PurchaseOrderReleaseRaceTests.</summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class PurchaseOrderGuardTests : PurchaseOrderTestBase, IClassFixture<SeededDatabase>
{
    private readonly SeededDatabase _database;

    public PurchaseOrderGuardTests(PostgresFixture server, SeededDatabase database)
        : base(server, database)
    {
        _database = database;
    }

    /// <summary>
    /// One order is given every type and status of the registry in turn, by raw statements without triggers, and every guard must follow the flag. For the
    /// kernel's types that is Draft alone, as before this release.
    /// </summary>
    [Fact]
    public async Task R_DOC_01_S5_9_every_guard_counts_a_document_in_an_open_status_of_every_type_and_in_no_other()
    {
        Guid warehouse = await Data.Lifecycle.WarehouseAsync(Code());
        Guid order = await OrderAsync(warehouse);
        await using NpgsqlConnection raw = await PostgresFixture.OpenAsync(_database.SuperuserConnectionString, Ct);
        // The guard of the company counts every open document in it, and the other tests of this class leave some behind.
        await ExecuteAsync(raw, $"SET session_replication_role = replica; UPDATE kernel.document SET status = 'Cancelled' WHERE company_id = '{LifecycleTestData.Se01}' AND id <> '{order}'");
        List<(string Type, string Status, bool Open)> statuses = [];
        await using (NpgsqlCommand read = new("SELECT document_type, status, open FROM kernel.document_type_status ORDER BY 1, 2", raw))
        await using (NpgsqlDataReader reader = await read.ExecuteReaderAsync(Ct))
        {
            while (await reader.ReadAsync(Ct))
            {
                statuses.Add((reader.GetString(0), reader.GetString(1), reader.GetBoolean(2)));
            }
        }

        foreach ((string type, string status, bool open) in statuses)
        {
            await ExecuteAsync(raw, $"SET session_replication_role = replica; UPDATE kernel.document SET document_type = '{type}', status = '{status}', " +
                (status == "Reversed" ? "reversed_at = now(), reversed_by = created_by, reversal_posting_date = document_date" : "reversed_at = NULL, reversed_by = NULL, reversal_posting_date = NULL") + $" WHERE id = '{order}'");
            bool[] held = [await HoldsAsync((d, u) => d.OpenOfWarehouseAsync(u, LifecycleTestData.Se01, warehouse, Ct)), await HoldsAsync((d, u) => d.OpenOfItemCompanyAsync(u, LifecycleTestData.Se01, Data.Item, Ct)), await HoldsAsync((d, u) => d.OpenOfPartyRoleAsync(u, Data.Role, Ct)), await HoldsAsync((d, u) => d.OpenOfCompanyAsync(u, LifecycleTestData.Se01, Ct))];
            Assert.True(held.All(value => value == open), $"{type} {status}, open {open}: warehouse, item, role, company = {string.Join(", ", held)}");
            Assert.True(await HoldsAsync((d, u) => d.OpenPastDraftOfItemAsync(u, Data.Item, Ct)) == (open && status != "Draft"), $"{type} {status}: ITEM.UPDATE");
        }

        Assert.Equal(["INVENTORY_ADJUSTMENT Draft", "MANUAL_JOURNAL Draft", "PURCHASE_ORDER Draft", "PURCHASE_ORDER Released", "STOCK_STATUS_CHANGE Draft"], statuses.Where(row => row.Open).Select(row => $"{row.Type} {row.Status}"));
        await ExecuteAsync(raw, $"UPDATE kernel.document SET document_type = 'PURCHASE_ORDER', status = 'Cancelled', reversed_at = NULL, reversed_by = NULL, reversal_posting_date = NULL WHERE id = '{order}'");
    }

    /// <summary>The header names one warehouse and the line another; a line that is Cancelled names nothing.</summary>
    [Fact]
    public async Task R_DOC_01_S5_9_a_warehouse_is_held_by_the_header_or_a_line_and_an_item_by_a_line_that_is_not_Cancelled()
    {
        Guid onLine = await Data.Lifecycle.WarehouseAsync(Code());
        Guid onHeader = await Data.Lifecycle.WarehouseAsync(Code());
        Guid unnamed = await Data.Lifecycle.WarehouseAsync(Code());
        Guid order = PurchaseOrderTestData.Id(await Data.CreateAsync(Data.Body(Data.Line().With("unitPrice", "1").With("warehouseId", onLine)).With("warehouseId", onHeader)));
        Task<bool> Warehouse(Guid id) => HoldsAsync((d, u) => d.OpenOfWarehouseAsync(u, LifecycleTestData.Se01, id, Ct));
        Task<bool> Item() => HoldsAsync((d, u) => d.OpenOfItemCompanyAsync(u, LifecycleTestData.Se01, Data.Item, Ct));
        Assert.Equal((true, true, false, true), (await Warehouse(onLine), await Warehouse(onHeader), await Warehouse(unnamed), await Item()));
        // The item is one of the whole installation; an order holds off its row in the order's own company alone.
        Guid other = await Data.Access.CreateUpdatableCompanyAsync("Europe/Stockholm");
        Assert.False(await HoldsAsync((d, u) => d.OpenOfItemCompanyAsync(u, other, Data.Item, Ct)));
        Assert.False(await HoldsAsync((d, u) => d.OpenOfCompanyAsync(u, other, Ct)));

        // No command cancels one line of an order yet (step 6), so the status is set here.
        await using NpgsqlConnection raw = await PostgresFixture.OpenAsync(_database.SuperuserConnectionString, Ct);
        await ExecuteAsync(raw, $"SET session_replication_role = replica; UPDATE kernel.document_line SET line_status = 'Cancelled' WHERE document_id = '{order}'");
        Assert.Equal((false, true, false), (await Warehouse(onLine), await Warehouse(onHeader), await Item()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task R_DOC_01_S5_9_D_90_an_order_holds_off_the_commands_on_what_it_names_until_it_is_cancelled(bool released)
    {
        Guid warehouse = await Data.Lifecycle.WarehouseAsync(Code());
        Guid order = await OrderAsync(warehouse);
        string number = (string)(await Data.ScalarAsync("SELECT document_number FROM kernel.document WHERE id = @id", ("id", order)))!;
        if (released)
        {
            PurchaseOrderTestData.Ok(await Data.ReleaseAsync(order, 1));
        }

        Guid row = (Guid)(await Data.ScalarAsync("SELECT id FROM kernel.item_company WHERE item_id = @item", ("item", Data.Item)))!;
        List<(string Command, Func<Task<CommandReply>> Run)> commands =
        [
            ("PARTY_ROLE.DEACTIVATE", () => PartyRoleBodies.CommandAsync(Data.Host, Data.Role, "deactivate", 1, PurchaseOrderTestData.NewKey(), Ct)),
            ("ITEM_COMPANY.DEACTIVATE", () => Data.Lifecycle.ItemCompanyAsync(row, "deactivate", 1, PurchaseOrderTestData.NewKey())),
            ("WAREHOUSE.DEACTIVATE", () => Data.Lifecycle.WarehouseCommandAsync(warehouse, "deactivate", 1, PurchaseOrderTestData.NewKey())),
        ];
        if (released)
        {
            commands.Add(("ITEM.UPDATE of the type", () => Data.Lifecycle.UpdateItemAsync(Data.Item, 1, PurchaseOrderTestData.NewKey(), itemType: "Service")));
            commands.Add(("ITEM.UPDATE of the base unit", () => Data.Lifecycle.UpdateItemAsync(Data.Item, 1, PurchaseOrderTestData.NewKey(), baseUnit: "KGM")));
        }

        foreach ((string command, Func<Task<CommandReply>> run) in commands)
        {
            CommandReply refused = await run();
            Assert.True((refused.Status, refused.RuleId, refused.Code) == (422, "R-DOC-01", "open_documents"), $"{command}: {refused.Body}");
            Assert.Contains((command.StartsWith("ITEM.", StringComparison.Ordinal) ? "SE01 " : string.Empty) + $"PURCHASE_ORDER {number}", refused.Body, StringComparison.Ordinal);
            Assert.Equal("1", refused.Json!["errors"]![0]!["details"]!["count"]!.GetValue<string>());
        }

        PurchaseOrderTestData.Ok(await Data.CancelAsync(order, released ? 2 : 1));
        foreach ((string command, Func<Task<CommandReply>> run) in commands.Where(command => command.Command != "ITEM.UPDATE of the base unit"))
        {
            CommandReply accepted = await run();
            Assert.True(accepted.Status == 200, $"{command}: {accepted.Body}");
        }
    }

    /// <summary>An item belongs to the whole installation: an order that is Released in another company alone holds off ITEM.UPDATE, and the refusal names that company.</summary>
    [Fact]
    public async Task R_DOC_01_S5_9_an_ITEM_UPDATE_is_held_off_by_a_Released_order_of_another_company()
    {
        Guid company = await Data.Lifecycle.SecondCompanyAsync();
        Guid warehouse = await Data.Lifecycle.PostingSetupAsync(company);
        await Data.SeriesAsync(company);
        await Data.Access.AssignAsync(Data.BuyerId, Data.BuyerRole, company: company);
        PurchaseOrderTestData.Ok(await Data.Lifecycle.CreateItemCompanyAsync(Data.Item, company, PurchaseOrderTestData.NewKey()));
        Guid role = PurchaseOrderTestData.Id(await PartyRoleBodies.CreateAsync(Data.Host, PartyRoleBodies.Create(Data.Party, await Data.TermsAsync("ROLE30"), company), PurchaseOrderTestData.NewKey(), Ct));
        await Data.FullAddressAsync(Data.Party, "Supplier street", "Legal");
        Guid order = PurchaseOrderTestData.Id(await Data.CreateAsync(Data.Body(Data.Line().With("unitPrice", "1")).With("companyId", company).With("supplierRoleId", role).With("warehouseId", warehouse)));
        PurchaseOrderTestData.Ok(await Data.ReleaseAsync(order, 1));
        string name = (string)(await Data.ScalarAsync("SELECT c.code || ' PURCHASE_ORDER ' || d.document_number FROM kernel.document d JOIN kernel.company c ON c.id = d.company_id WHERE d.id = @id", ("id", order)))!;

        CommandReply refused = await Data.Lifecycle.UpdateItemAsync(Data.Item, 1, PurchaseOrderTestData.NewKey(), baseUnit: "KGM");
        Assert.Equal((422, "R-DOC-01", "open_documents"), (refused.Status, refused.RuleId, refused.Code));
        Assert.Contains(name, refused.Body, StringComparison.Ordinal);
        PurchaseOrderTestData.Ok(await Data.ReopenAsync(order, 2));
        PurchaseOrderTestData.Ok(await Data.Lifecycle.UpdateItemAsync(Data.Item, 1, PurchaseOrderTestData.NewKey(), baseUnit: "KGM"));
    }

    /// <summary>A Released order does not fix what it was not judged with.</summary>
    [Fact]
    public async Task R_DOC_01_S5_9_an_ITEM_UPDATE_of_the_description_or_lot_tracking_ignores_a_Released_order()
    {
        Guid order = await OrderAsync(LifecycleTestData.DefaultWarehouse);
        PurchaseOrderTestData.Ok(await Data.ReleaseAsync(order, 1));
        PurchaseOrderTestData.Ok(await Data.Lifecycle.UpdateItemAsync(Data.Item, 1, PurchaseOrderTestData.NewKey(), description: "Another text"));
        PurchaseOrderTestData.Ok(await Data.Lifecycle.UpdateItemAsync(Data.Item, 2, PurchaseOrderTestData.NewKey(), lotTracking: "Required", description: "Another text"));
        PurchaseOrderTestData.Ok(await Data.CancelAsync(order, 2));
    }

    [Fact]
    public async Task R_DOC_01_S5_9_a_refusal_names_ten_documents_and_counts_the_others()
    {
        foreach (int _ in Enumerable.Range(0, 11))
        {
            PurchaseOrderTestData.Id(await Data.CreateAsync(Data.Body()));
        }

        CommandReply refused = await PartyRoleBodies.CommandAsync(Data.Host, Data.Role, "deactivate", 1, PurchaseOrderTestData.NewKey(), Ct);
        Assert.Equal((422, "open_documents", "11"), (refused.Status, refused.Code, refused.Json!["errors"]![0]!["details"]!["count"]!.GetValue<string>()));
        Assert.Equal(10, refused.Json["errors"]![0]!["message"]!.GetValue<string>().Split("PURCHASE_ORDER PO-").Length - 1);
        Assert.Contains("and 1 more", refused.Body, StringComparison.Ordinal);
        Assert.Equal("Active", await Data.Lifecycle.StatusAsync("party_role", Data.Role));
    }

    private static string Code() => $"G{Guid.NewGuid():N}"[..12].ToUpperInvariant();

    private Task<Guid> OrderAsync(Guid warehouse) => Data.ReleasableAsync(Data.Line().With("unitPrice", "1").With("warehouseId", warehouse));

    private async Task<bool> HoldsAsync(Func<IDocumentReferences, IUnitOfWork, Task<NamedDocuments?>> read)
    {
        await using IKernelUnitOfWork unitOfWork = await Data.Host.Services.GetRequiredService<IUnitOfWorkFactory>().BeginAsync(UnitOfWorkContext.Installation, Ct);
        return await read(Data.Host.Services.GetRequiredService<IDocumentReferences>(), unitOfWork) is not null;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using NpgsqlCommand command = new(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }
}
