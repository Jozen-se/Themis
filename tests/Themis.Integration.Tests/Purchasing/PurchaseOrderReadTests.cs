using System.Text.Json.Nodes;
using Npgsql;
using Themis.Integration.Tests.MasterData;
using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Persistence.UnitOfWork;
using Themis.Modules.Purchasing.Contracts;

namespace Themis.Integration.Tests.Purchasing;

/// <summary>The two reads of a purchase order, its permissions, and what a user of one company gets of another's (milestone 3 step 5, release 5-2; S5-6, S5-17, D-79, D-90, R-SEC-01).</summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class PurchaseOrderReadTests : PurchaseOrderTestBase, IClassFixture<SeededDatabase>
{
    private static readonly string[] AllPermissions = ["PURCHASE_ORDER.CANCEL", "PURCHASE_ORDER.CREATE", "PURCHASE_ORDER.READ", "PURCHASE_ORDER.RELEASE", "PURCHASE_ORDER.REOPEN", "PURCHASE_ORDER.UPDATE"];

    public PurchaseOrderReadTests(PostgresFixture server, SeededDatabase database)
        : base(server, database)
    {
    }

    [Fact]
    public async Task D_90_S5_6_the_list_is_paged_in_id_order_and_filtered_by_one_status_and_by_supplier_role()
    {
        (_, Guid role) = await Data.SupplierAsync();
        List<Guid> ids = [];
        for (int i = 0; i < 3; i++)
        {
            ids.Add(PurchaseOrderTestData.Id(await Data.CreateAsync(Data.Body().With("supplierRoleId", role).With("externalReference", $"Ref {i}"))));
        }

        PurchaseOrderTestData.Ok(await Data.CreateAsync(Data.Body()));
        PurchaseOrderTestData.Ok(await Data.CancelAsync(ids[1], 1));
        Guid cancelled = ids[1];
        ids.Sort();

        JsonNode all = PurchaseOrderTestData.Ok(await Data.ListAsync($"?supplierRoleId={role}"));
        Assert.Equal(ids, Ids(all));
        Assert.Null(all["next"]);
        Assert.Equal([cancelled], Ids(PurchaseOrderTestData.Ok(await Data.ListAsync($"?supplierRoleId={role}&status=Cancelled"))));
        Assert.Equal(2, Ids(PurchaseOrderTestData.Ok(await Data.ListAsync($"?supplierRoleId={role}&status=Draft"))).Count);

        JsonNode first = PurchaseOrderTestData.Ok(await Data.ListAsync($"?supplierRoleId={role}&limit=2"));
        Assert.Equal(ids.Take(2), Ids(first));
        JsonNode second = PurchaseOrderTestData.Ok(await Data.ListAsync($"?supplierRoleId={role}&limit=2&after={first["next"]!.GetValue<Guid>()}"));
        Assert.Equal(ids.Skip(2), Ids(second));
        Assert.Null(second["next"]);

        JsonNode item = all["items"]![0]!;
        Assert.Equal((role.ToString(), "SEK", LifecycleTestData.DefaultWarehouse.ToString(), "2026-06-15"), (item["supplierRoleId"]!.GetValue<string>(), item["currency"]!.GetValue<string>(), item["warehouseId"]!.GetValue<string>(), item["documentDate"]!.GetValue<string>()));
        // D-73: the list carries no place, not even a mark that there is one.
        Assert.DoesNotContain("incoterm", all.ToJsonString(), StringComparison.OrdinalIgnoreCase);
        // A status no purchase order has matches none; text that is no status at all is refused.
        Assert.Empty(Ids(PurchaseOrderTestData.Ok(await Data.ListAsync("?status=Posted"))));
        Assert.Equal(400, (await Data.ListAsync("?status=not%20a%20status")).Status);
        Assert.Equal(400, (await Data.ListAsync("?limit=0")).Status);
    }

    [Fact]
    public async Task R_SEC_01_S5_17_each_request_needs_its_own_permission_of_the_module_and_the_clerk_of_the_fixture_has_none()
    {
        Guid id = PurchaseOrderTestData.Id(await Data.CreateAsync(Data.Body()));
        foreach (string held in AllPermissions)
        {
            (Guid user, string subject) = await Data.Access.CreateUserAsync();
            await Data.Access.AssignAsync(user, (await Data.Access.CreateRoleAsync(held)).Id);
            // Each request would fail after the permission check, on a missing member or a version, so no order is made or ended here.
            Dictionary<string, CommandReply> replies = new(StringComparer.Ordinal)
            {
                ["PURCHASE_ORDER.CREATE"] = await Data.CreateAsync(Data.Body().With("supplierRoleId", Guid.NewGuid()), subject: subject),
                ["PURCHASE_ORDER.UPDATE"] = await Data.UpdateAsync(id, 99, Data.Change(), subject),
                ["PURCHASE_ORDER.RELEASE"] = await Data.ReleaseAsync(id, 99, subject),
                ["PURCHASE_ORDER.REOPEN"] = await Data.ReopenAsync(id, 99, subject),
                ["PURCHASE_ORDER.CANCEL"] = await Data.CancelAsync(id, 99, subject: subject),
                ["PURCHASE_ORDER.READ"] = await Data.ReadAsync(id, subject: subject),
            };
            Assert.All(replies, reply => Assert.Equal(reply.Key != held, reply.Value is { Status: 403, RuleId: "R-SEC-01" }));
            Assert.Equal(held == "PURCHASE_ORDER.READ" ? 200 : 403, (await Data.ListAsync(subject: subject)).Status);
        }

        Assert.Equal(403, (await Data.CreateAsync(Data.Body(), subject: TestUsers.ClerkSubject)).Status);
    }

    /// <summary>RR-163: a command on another company's order is 403, on one that does not exist 404; in the caller's own company the order of another one does not exist.</summary>
    [Fact]
    public async Task D_79_RR_163_a_buyer_of_one_company_neither_reads_lists_nor_changes_the_order_of_another()
    {
        (Guid company, Guid foreign) = await ForeignOrderAsync();

        foreach (CommandReply reply in new[] { await Data.ReadAsync(foreign, company), await Data.ListAsync(company: company), await Data.UpdateAsync(foreign, 1, Data.Change()), await Data.CancelAsync(foreign, 1), await Data.ReleaseAsync(foreign, 1), await Data.ReopenAsync(foreign, 1) })
        {
            Assert.Equal((403, "R-SEC-01"), (reply.Status, reply.RuleId));
        }

        CommandReply own = await Data.ReadAsync(foreign);
        Assert.Equal((404, "document_not_found"), (own.Status, own.Code));
        Assert.Equal(404, (await Data.CancelAsync(Guid.NewGuid(), 1)).Status);
        Assert.DoesNotContain(foreign, Ids(PurchaseOrderTestData.Ok(await Data.ListAsync("?limit=200"))));
    }

    /// <summary>A caller of both companies meets the same rules: the company of the path, and references of the order's own company only.</summary>
    [Fact]
    public async Task D_79_D_90_an_order_takes_no_supplier_and_no_warehouse_of_another_company_even_from_a_buyer_of_both()
    {
        (Guid company, Guid foreign) = await ForeignOrderAsync();
        await Data.Access.AssignAsync(Data.BuyerId, Data.BuyerRole, company: company);
        Assert.Equal(200, (await Data.ReadAsync(foreign, company)).Status);
        Assert.Equal(404, (await Data.ReadAsync(foreign)).Status);

        (_, Guid role) = await Data.SupplierAsync(company);
        CommandReply supplier = await Data.CreateAsync(Data.Body().With("supplierRoleId", role));
        Assert.Equal((400, "party_role_unknown"), (supplier.Status, supplier.Code));
        Dictionary<string, object?> body = Data.Body().With("companyId", company).With("supplierRoleId", role);
        body["lines"] = Array.Empty<object>();
        CommandReply warehouse = await Data.CreateAsync(body);
        Assert.Equal((400, "warehouse_other_company"), (warehouse.Status, warehouse.Code));
    }

    /// <summary>The policies on the module's own two tables, as the module's role on a command's unit of work, without the pipeline's checks before them.</summary>
    [Fact]
    public async Task D_79_S5_5_the_module_s_role_sees_and_writes_the_rows_of_the_company_of_its_context_only()
    {
        Guid own = PurchaseOrderTestData.Id(await Data.CreateAsync(Data.Body()));
        (Guid company, Guid foreign) = await ForeignOrderAsync();
        DatabaseRole role = DatabaseRole.From(PurchasingContracts.RoleName);
        await using NpgsqlDataSource dataSource = NpgsqlDataSource.Create(ConnectionStringFor("themis_app"));
        await using NpgsqlUnitOfWork unitOfWork = await NpgsqlUnitOfWork.BeginAsync(dataSource, Ct, installationContext: true);
        string both = $"SELECT count(*) FROM purchasing.purchase_order WHERE id IN ('{own}', '{foreign}')";
        Assert.Equal(2L, await unitOfWork.ScalarAsync(role, both, null, Ct));

        await unitOfWork.NarrowAsync(RequestScope.ForCompany(LifecycleTestData.Se01), Ct);
        Assert.Equal(1L, await unitOfWork.ScalarAsync(role, both, null, Ct));
        foreach (string table in new[] { "purchase_order", "purchase_order_line" })
        {
            Assert.Equal(0L, await unitOfWork.ScalarAsync(role, $"SELECT count(*) FROM purchasing.{table} WHERE company_id = '{company}'", null, Ct));
            Assert.Equal(0, await unitOfWork.ExecuteAsync(role, $"UPDATE purchasing.{table} SET version = 9 WHERE company_id = '{company}'", null, Ct));
            await unitOfWork.SavepointAsync("refused", Ct);
            PostgresException refused = await Assert.ThrowsAsync<PostgresException>(() => unitOfWork.ExecuteAsync(role, $"UPDATE purchasing.{table} SET company_id = '{company}'", null, Ct));
            Assert.StartsWith("new row violates row-level security policy for table", refused.MessageText, StringComparison.Ordinal);
            await unitOfWork.RollbackToSavepointAsync("refused", Ct);
        }

        await unitOfWork.RollbackAsync(Ct);
    }

    /// <summary>S5-17: the role and conflict commands read the combined catalogue, so a permission of a module is one like any other; the buyer's role above came through ROLE.SET_PERMISSIONS.</summary>
    [Fact]
    public async Task R_SEC_02_S5_17_a_conflict_pair_may_name_a_permission_of_a_module_and_then_binds_the_roles()
    {
        CommandReply pair = await Data.Access.PostAsync("/v1/kernel/sod-conflicts", new { permissionA = "PARTY.ANONYMISE", permissionB = "PURCHASE_ORDER.CANCEL" });
        Assert.True(pair.Status == 200, pair.Body);

        (Guid role, long version) = await Data.Access.CreateRoleAsync("PARTY.ANONYMISE");
        CommandReply both = await Data.Access.SetPermissionsAsync(role, version, "PARTY.ANONYMISE", "PURCHASE_ORDER.CANCEL");
        Assert.Equal((422, "R-SEC-02"), (both.Status, both.RuleId));
        CommandReply unknown = await Data.Access.SetPermissionsAsync(role, version, "PURCHASE_ORDER.NO_SUCH_COMMAND");
        Assert.Equal(400, unknown.Status);
    }

    /// <summary>A second company with its own series, supplier and buyer, and one order there.</summary>
    private async Task<(Guid Company, Guid Order)> ForeignOrderAsync()
    {
        Guid company = await Data.Access.CreateUpdatableCompanyAsync("Europe/Stockholm");
        await Data.SeriesAsync(company);
        (Guid user, string subject) = await Data.Access.CreateUserAsync();
        await Data.Access.AssignAsync(user, Data.BuyerRole, company: company);
        (_, Guid role) = await Data.SupplierAsync(company);
        Dictionary<string, object?> body = Data.Body().With("companyId", company).With("supplierRoleId", role).With("warehouseId", null);
        body["lines"] = Array.Empty<object>();
        return (company, PurchaseOrderTestData.Id(await Data.CreateAsync(body, subject: subject)));
    }

    private static List<Guid> Ids(JsonNode page) => [.. page["items"]!.AsArray().Select(item => item!["id"]!.GetValue<Guid>())];
}
