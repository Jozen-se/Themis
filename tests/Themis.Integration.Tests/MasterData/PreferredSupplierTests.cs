using System.Text.Json.Nodes;
using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;
using static Themis.Integration.Tests.MasterData.LifecycleTestData;

namespace Themis.Integration.Tests.MasterData;

/// <summary>
/// The preferred supplier of an ItemCompany row (milestone 3 step 3, release 3-2, P33-9, D-88): what ITEM.CREATE, ITEM_COMPANY.CREATE and
/// ITEM_COMPANY.UPDATE accept, store and answer, and that PARTY_ROLE.DEACTIVATE does not look for it.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class PreferredSupplierTests : IAsyncLifetime
{
    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;
    private LifecycleTestData _data = null!;

    public PreferredSupplierTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _db.TruncateAsync(Ct);
        _host = await PipelineTestHost.StartAsync(_db);
        _data = new LifecycleTestData(_host, Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        await _db.TruncateAsync(CancellationToken.None);
    }

    private static string? Supplier(JsonNode? row) => row!["preferredSupplierRoleId"]?.GetValue<string>();

    private Task<CommandReply> CreateItemAsync(string number, Guid supplier) =>
        _host.PostAsync("/v1/kernel/items", new { companyId = Se01, itemNumber = number, description = "Supplied item", itemType = "Stocked", baseUnit = "H87", lotTracking = "None", itemPostingGroup = "TRADE_GOODS", taxClass = "Standard", costingMethod = "MovingAverage", salesAllowed = true, purchaseAllowed = true, preferredSupplierRoleId = supplier },
            "item-" + number, subject: TestUsers.ClerkSubject, cancellationToken: Ct);

    private async Task<JsonNode> PayloadAsync(string eventType) => JsonNode.Parse((string)(await _host.ScalarAsync("SELECT payload::text FROM kernel.outbox_event WHERE event_type = @type", Ct, ("type", eventType)))!)!;

    [Fact]
    public async Task P33_9_D_88_R_AUD_01_ITEM_CREATE_stores_the_preferred_supplier_and_every_answer_event_and_audit_record_has_it()
    {
        Guid role = (await PartyRoleBodies.SupplierAsync(_host, "Item Supplier", Ct)).Role;

        CommandReply created = await CreateItemAsync("SUP-ITEM", role);

        Assert.True(created.Status == 200, created.Body);
        Guid row = created.Json!["company"]!["id"]!.GetValue<Guid>();
        CommandReply item = await _host.GetAsync($"/v1/kernel/companies/{Se01}/items/{created.Json["id"]!.GetValue<Guid>()}", cancellationToken: Ct);
        CommandReply read = await _host.GetAsync(ItemCompanyRead(Se01, row), cancellationToken: Ct);
        Assert.Equal(created.Body, item.Body);
        Assert.All([created.Json["company"], read.Json, (await PayloadAsync("ITEM_CREATED"))["company"], (await PayloadAsync("ITEM_COMPANY_CREATED"))["row"]], node => Assert.Equal(role.ToString(), Supplier(node)));
        Assert.Equal(role.ToString(), await _host.ScalarAsync("SELECT changes->'preferredSupplierRoleId'->>'after' FROM kernel.audit_event WHERE entity_type = 'ItemCompany' AND entity_id = @id", Ct, ("id", row)));
    }

    [Fact]
    public async Task P33_9_D_88_ITEM_COMPANY_CREATE_and_UPDATE_store_it_the_BLOCKED_event_has_it_and_an_update_without_it_clears_it()
    {
        Guid se02 = await _data.SecondCompanyAsync();
        Guid first = (await PartyRoleBodies.SupplierAsync(_host, "First Supplier", Ct, se02)).Role;
        Guid second = (await PartyRoleBodies.SupplierAsync(_host, "Second Supplier", Ct, se02)).Role;
        (Guid item, _) = await _data.ItemAsync("SUP-ROW");

        CommandReply created = await _data.CreateItemCompanyAsync(item, se02, "sup-create", preferredSupplier: first);
        Assert.True(created.Status == 200, created.Body);
        Guid row = created.Json!["id"]!.GetValue<Guid>();
        CommandReply changed = await _data.UpdateItemCompanyAsync(row, 1, "sup-change", preferredSupplier: second);
        CommandReply blocked = await _data.ItemCompanyAsync(row, "block", 2, "sup-block", "Quality hold");
        CommandReply cleared = await _data.UpdateItemCompanyAsync(row, 3, "sup-clear");

        Assert.Equal((first.ToString(), second.ToString(), second.ToString()), (Supplier(created.Json), Supplier(changed.Json), Supplier(blocked.Json)));
        Assert.Equal(second.ToString(), Supplier(await PayloadAsync("ITEM_COMPANY_BLOCKED")));
        Assert.True(cleared.Status == 200, cleared.Body);
        Assert.Null(Supplier(cleared.Json));
        Assert.Equal($$$"""{"version": {"after": "4", "before": "3"}, "preferredSupplierRoleId": {"after": null, "before": "{{{second}}}"}}""",
            await _host.ScalarAsync("SELECT changes::text FROM kernel.audit_event WHERE command_name = 'ITEM_COMPANY.UPDATE' AND changes->'version'->>'after' = '4'", Ct));
    }

    [Fact]
    public async Task P33_9_D_79_D_88_a_role_that_does_not_exist_and_one_of_another_company_are_the_same_400_on_all_three_commands()
    {
        Guid se02 = await _data.SecondCompanyAsync();
        Guid inSe01 = (await PartyRoleBodies.SupplierAsync(_host, "Of SE01", Ct)).Role;
        Guid inSe02 = (await PartyRoleBodies.SupplierAsync(_host, "Of SE02", Ct, se02)).Role;
        (Guid item, Guid row) = await _data.ItemAsync("SUP-UNKNOWN");

        CommandReply[] replies =
        [
            await CreateItemAsync("SUP-UNKNOWN-1", inSe02),
            await CreateItemAsync("SUP-UNKNOWN-2", Guid.NewGuid()),
            await _data.CreateItemCompanyAsync(item, se02, "unknown-create", preferredSupplier: inSe01),
            await _data.CreateItemCompanyAsync(item, se02, "unknown-create-2", preferredSupplier: Guid.NewGuid()),
            await _data.UpdateItemCompanyAsync(row, 1, "unknown-update", preferredSupplier: inSe02),
            await _data.UpdateItemCompanyAsync(row, 1, "unknown-update-2", preferredSupplier: Guid.NewGuid()),
        ];

        Assert.All(replies, reply => Assert.Equal((400, "preferred_supplier_unknown", "preferredSupplierRoleId"), (reply.Status, reply.Code, reply.Json!["errors"]![0]!["details"]!["field"]!.GetValue<string>())));
    }

    [Fact]
    public async Task P33_9_D_88_a_role_of_another_type_is_400_on_all_three_commands()
    {
        Guid se02 = await _data.SecondCompanyAsync();
        Guid inSe01 = (await PartyRoleBodies.SupplierAsync(_host, "Customer SE01", Ct)).Role;
        Guid inSe02 = (await PartyRoleBodies.SupplierAsync(_host, "Customer SE02", Ct, se02)).Role;
        (Guid item, Guid row) = await _data.ItemAsync("SUP-TYPE");
        // No command makes a Customer yet, so the type is planted.
        await _db.ExecuteAsMigratorAsync("UPDATE kernel.party_role SET role_type = 'Customer'", Ct);

        CommandReply[] replies =
        [
            await CreateItemAsync("SUP-TYPE-1", inSe01),
            await _data.CreateItemCompanyAsync(item, se02, "type-create", preferredSupplier: inSe02),
            await _data.UpdateItemCompanyAsync(row, 1, "type-update", preferredSupplier: inSe01),
        ];

        Assert.All(replies, reply => Assert.Equal((400, "preferred_supplier_not_supplier"), (reply.Status, reply.Code)));
    }

    [Fact]
    public async Task P33_9_R_DOC_01_D_88_an_Inactive_role_is_refused_when_it_is_set_a_Blocked_one_is_accepted_and_one_that_becomes_Inactive_stays()
    {
        Guid se02 = await _data.SecondCompanyAsync();
        Guid role = (await PartyRoleBodies.SupplierAsync(_host, "Status SE01", Ct)).Role;
        Guid inSe02 = (await PartyRoleBodies.SupplierAsync(_host, "Status SE02", Ct, se02)).Role;
        (Guid item, Guid row) = await _data.ItemAsync("SUP-STATUS");
        (_, Guid other) = await _data.ItemAsync("SUP-STATUS-2");
        Assert.Equal(200, (await PartyRoleBodies.CommandAsync(_host, role, "block", 1, "block", Ct)).Status);
        CommandReply blocked = await _data.UpdateItemCompanyAsync(row, 1, "status-blocked", preferredSupplier: role);
        Assert.True(blocked.Status == 200, blocked.Body);

        // PARTY_ROLE.DEACTIVATE is not refused because a row names the role (P33-9), and that row still takes other changes.
        CommandReply deactivated = await PartyRoleBodies.CommandAsync(_host, role, "deactivate", 2, "deactivate", Ct);
        CommandReply kept = await _data.UpdateItemCompanyAsync(row, 2, "status-kept", taxClass: "Reduced", preferredSupplier: role);
        Assert.Equal(200, (await PartyRoleBodies.CommandAsync(_host, inSe02, "deactivate", 1, "deactivate-2", Ct)).Status);
        CommandReply[] refused =
        [
            await CreateItemAsync("SUP-STATUS-3", role),
            await _data.CreateItemCompanyAsync(item, se02, "status-create", preferredSupplier: inSe02),
            await _data.UpdateItemCompanyAsync(other, 1, "status-update", preferredSupplier: role),
        ];

        Assert.True(deactivated.Status == 200, deactivated.Body);
        Assert.True(kept.Status == 200, kept.Body);
        Assert.Equal(role.ToString(), Supplier(kept.Json));
        Assert.All(refused, reply => Assert.Equal((422, "R-DOC-01", "preferred_supplier_inactive"), (reply.Status, reply.RuleId, reply.Code)));
    }
}
