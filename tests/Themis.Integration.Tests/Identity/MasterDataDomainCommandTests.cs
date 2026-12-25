using System.Text.Json.Nodes;
using Themis.Integration.Tests.Pipeline;

namespace Themis.Integration.Tests.Identity;

/// <summary>MASTER_DATA_DOMAIN.SET_OWNER and READ (milestone 2 step 13, release 13-2, P13-11; R-MD-04, D-78, Specification, Master data domains).</summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class MasterDataDomainCommandTests : IClassFixture<SeededDatabase>, IAsyncLifetime
{
    private const string Domains = "/v1/kernel/master-data-domains";

    private readonly PostgresFixture _server;
    private readonly SeededDatabase _db;
    private AccessControlHarness _access = null!;

    public MasterDataDomainCommandTests(PostgresFixture server, SeededDatabase db)
    {
        _server = server;
        _db = db;
    }

    public async ValueTask InitializeAsync() => _access = await AccessControlHarness.StartAsync(_server, _db);

    public ValueTask DisposeAsync() => _access.DisposeAsync();

    private Task<CommandReply> SetAsync(string code, Guid? role, long? version, string? subject = null) => _access.PostAsync($"{Domains}/{code}/set-owner", role is null ? new { } : new { roleId = role }, version, subject);

    private async Task<(Guid Id, Guid Owner, long Version)> StoredAsync(string code) => (
        (Guid)(await _access.ScalarAsync("SELECT id FROM kernel.master_data_domain WHERE code = @code", ("code", code)))!,
        (Guid)(await _access.ScalarAsync("SELECT owner_role_id FROM kernel.master_data_domain WHERE code = @code", ("code", code)))!,
        (long)(await _access.ScalarAsync("SELECT version FROM kernel.master_data_domain WHERE code = @code", ("code", code)))!);

    [Fact]
    public async Task R_MD_04_R_AUD_01_SET_OWNER_changes_the_owner_role_under_If_Match_audits_it_and_naming_the_same_owner_again_counts_as_a_change()
    {
        (Guid domain, Guid former, long version) = await StoredAsync("ITEM");
        (Guid role, _) = await _access.CreateRoleAsync();

        CommandReply set = await SetAsync("ITEM", role, version);
        Assert.True(set.Status == 200, set.Body);
        Assert.Equal(($"\"{version + 1}\"", "ITEM", role), (set.ETag, set.Json!["code"]!.GetValue<string>(), set.Json["ownerRoleId"]!.GetValue<Guid>()));
        Assert.Equal((domain, role, version + 1), await StoredAsync("ITEM"));
        JsonNode audit = await _access.AuditAsync("MASTER_DATA_DOMAIN.SET_OWNER", domain);
        Assert.Equal((former, role), (audit["ownerRoleId"]!["before"]!.GetValue<Guid>(), audit["ownerRoleId"]!["after"]!.GetValue<Guid>()));
        Assert.Equal(role, (await _access.EventAsync("MASTER_DATA_DOMAIN_OWNER_CHANGED", domain))["ownerRoleId"]!.GetValue<Guid>());
        Assert.Equal(AccessControlHarness.AdministratorId, await _access.ScalarAsync("SELECT updated_by FROM kernel.master_data_domain WHERE id = @id", ("id", domain)));

        CommandReply same = await SetAsync("ITEM", role, version + 1);
        Assert.Equal((200, $"\"{version + 2}\""), (same.Status, same.ETag));
        Assert.Equal(2L, await _access.ScalarAsync("SELECT count(*) FROM kernel.audit_event WHERE command_name = 'MASTER_DATA_DOMAIN.SET_OWNER' AND entity_id = @id", ("id", domain)));

        // A system role may own a domain, and owning one gives it nothing.
        Guid shipped = (Guid)(await _access.ScalarAsync("SELECT id FROM kernel.role WHERE code = 'ACCESS_ADMINISTRATOR'"))!;
        object? held = await _access.ScalarAsync("SELECT count(*) FROM kernel.role_permission WHERE role_id = @role", ("role", shipped));
        Assert.Equal(200, (await SetAsync("ITEM", shipped, version + 2)).Status);
        Assert.Equal(held, await _access.ScalarAsync("SELECT count(*) FROM kernel.role_permission WHERE role_id = @role", ("role", shipped)));
    }

    [Fact]
    public async Task R_MD_04_R_API_02_SET_OWNER_refuses_an_unknown_domain_a_stale_version_a_missing_If_Match_and_a_missing_or_unknown_role()
    {
        (Guid domain, Guid owner, long version) = await StoredAsync("PARTY");

        CommandReply unknownDomain = await SetAsync("NO_SUCH", owner, 1);
        CommandReply stale = await SetAsync("PARTY", owner, version + 1);
        CommandReply noHeader = await SetAsync("PARTY", owner, null);
        CommandReply noRole = await SetAsync("PARTY", null, version);
        CommandReply unknownRole = await SetAsync("PARTY", Guid.NewGuid(), version);

        Assert.Equal((404, "master_data_domain_not_found"), (unknownDomain.Status, unknownDomain.Code));
        Assert.Equal((412, "version_stale"), (stale.Status, stale.Code));
        Assert.Equal(428, noHeader.Status);
        Assert.Equal((400, "role_required"), (noRole.Status, noRole.Code));
        Assert.Equal((400, "role_unknown"), (unknownRole.Status, unknownRole.Code));
        Assert.Equal((domain, owner, version), await StoredAsync("PARTY"));
    }

    [Fact]
    public async Task R_MD_04_D_47_READ_returns_one_domain_with_its_ETag_and_the_five_in_order_and_SETTING_READ_returns_them_with_their_owner_roles()
    {
        (Guid domain, Guid owner, long version) = await StoredAsync("ORGANISATION");

        CommandReply one = await _access.GetAsync($"{Domains}/ORGANISATION");
        CommandReply list = await _access.GetAsync(Domains);
        CommandReply unknown = await _access.GetAsync($"{Domains}/organisation");
        CommandReply setting = await _access.GetAsync("/v1/kernel/settings/master_data.domains", TestUsers.SettingsAdministratorSubject);

        Assert.Equal((200, $"\"{version}\"", domain, owner), (one.Status, one.ETag, AccessControlHarness.Id(one), one.Json!["ownerRoleId"]!.GetValue<Guid>()));
        Assert.Equal(["CHART_OF_ACCOUNTS", "ITEM", "ORGANISATION", "PARTY", "POSTING_PROFILE"], list.Json!.AsArray().Select(row => row!["code"]!.GetValue<string>()));
        Assert.Equal((404, "master_data_domain_not_found"), (unknown.Status, unknown.Code));
        Assert.True(setting.Status == 200, setting.Body);
        Assert.Equal("Data", setting.Json!["source"]!.GetValue<string>());
        Assert.Null(setting.Json["conflictPairs"]);
        Assert.Equal(
            list.Json.AsArray().Select(row => (row!["code"]!.GetValue<string>(), row["ownerRoleId"]!.GetValue<Guid>())),
            setting.Json["masterDataDomains"]!.AsArray().Select(row => (row!["code"]!.GetValue<string>(), row["ownerRoleId"]!.GetValue<Guid>())));
    }

    [Fact]
    public async Task R_SEC_01_the_domain_commands_need_their_permissions()
    {
        CommandReply set = await SetAsync("ITEM", Guid.NewGuid(), 1, TestUsers.PreparerSubject);
        CommandReply one = await _access.GetAsync($"{Domains}/ITEM", TestUsers.PreparerSubject);
        CommandReply list = await _access.GetAsync(Domains, TestUsers.PreparerSubject);

        Assert.All(new[] { set, one, list }, reply => Assert.Equal((403, "R-SEC-01"), (reply.Status, reply.RuleId)));
    }
}
