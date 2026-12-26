using System.Text.Json.Nodes;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Identity;

namespace Themis.Integration.Tests.Identity;

/// <summary>The role commands and reads (milestone 2 step 13, P13-6; R-SEC-02, D-70, D-78, Specification, Role commands).</summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class RoleCommandTests : IClassFixture<SeededDatabase>, IAsyncLifetime
{
    private readonly PostgresFixture _server;
    private readonly SeededDatabase _db;
    private AccessControlHarness _access = null!;

    public RoleCommandTests(PostgresFixture server, SeededDatabase db)
    {
        _server = server;
        _db = db;
    }

    public async ValueTask InitializeAsync() => _access = await AccessControlHarness.StartAsync(_server, _db);

    public ValueTask DisposeAsync() => _access.DisposeAsync();

    private async Task<string[]> StoredAsync(Guid role) =>
        ((string?)await _access.ScalarAsync("SELECT string_agg(permission_code, ',' ORDER BY permission_code COLLATE \"C\") FROM kernel.role_permission WHERE role_id = @role", ("role", role)))?.Split(',') ?? [];

    [Fact]
    public async Task R_MD_05_D_78_ROLE_CREATE_stores_an_empty_role_and_refuses_a_code_another_role_has()
    {
        CommandReply created = await _access.PostAsync(AccessControlHarness.Roles, new { code = "SALES", name = " Sales " });
        CommandReply taken = await _access.PostAsync(AccessControlHarness.Roles, new { code = "SALES", name = "Other" });

        Assert.True(created.Status == 200, created.Body);
        Assert.Equal(("SALES", "Sales", false, 0), (created.Json!["code"]!.GetValue<string>(), created.Json["name"]!.GetValue<string>(), created.Json["isSystem"]!.GetValue<bool>(), created.Json["permissions"]!.AsArray().Count));
        Assert.Equal((422, "R-MD-05", "role_code_taken"), (taken.Status, taken.RuleId, taken.Code));
        Guid id = AccessControlHarness.Id(created);
        Assert.Equal("SALES", (await _access.AuditAsync("ROLE.CREATE", id))["code"]!["after"]!.GetValue<string>());
        Assert.Equal("SALES", (await _access.EventAsync("ROLE_CREATED", id))["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task RR_51_ROLE_CREATE_and_ROLE_UPDATE_refuse_missing_and_overlong_members_with_400()
    {
        CommandReply empty = await _access.PostAsync(AccessControlHarness.Roles, new { });
        (Guid role, long version) = await _access.CreateRoleAsync();
        CommandReply tooLong = await _access.PostAsync($"{AccessControlHarness.Roles}/{role}/update", new { name = new string('x', 201) }, version);

        Assert.Equal(400, empty.Status);
        Assert.All(["code_required", "name_required"], code => Assert.Contains($"\"{code}\"", empty.Body, StringComparison.Ordinal));
        Assert.Equal((400, "name_too_long"), (tooLong.Status, tooLong.Code));
    }

    [Fact]
    public async Task R_API_02_ROLE_UPDATE_changes_the_name_refuses_a_stale_version_and_an_unknown_role_answers_404()
    {
        (Guid role, _) = await _access.CreateRoleAsync("ITEM.READ");

        CommandReply updated = await _access.PostAsync($"{AccessControlHarness.Roles}/{role}/update", new { name = "New name" }, 2);
        CommandReply stale = await _access.PostAsync($"{AccessControlHarness.Roles}/{role}/update", new { name = "New name" }, 2);
        CommandReply staleList = await _access.SetPermissionsAsync(role, 2);

        Assert.Equal((200, "\"3\"", "New name"), (updated.Status, updated.ETag, updated.Json!["name"]!.GetValue<string>()));
        Assert.Equal("ITEM.READ", Assert.Single(updated.Json["permissions"]!.AsArray())!.GetValue<string>());
        Assert.Equal((412, "version_stale"), (stale.Status, stale.Code));
        Assert.Equal((412, "version_stale"), (staleList.Status, staleList.Code));
        Assert.NotNull(await _access.EventAsync("ROLE_UPDATED", role));
        foreach (CommandReply reply in new[]
        {
            await _access.PostAsync($"{AccessControlHarness.Roles}/{Guid.NewGuid()}/update", new { name = "x" }, 1),
            await _access.SetPermissionsAsync(Guid.NewGuid(), 1),
            await _access.GetAsync($"{AccessControlHarness.Roles}/{Guid.NewGuid()}"),
        })
        {
            Assert.Equal((404, "role_not_found"), (reply.Status, reply.Code));
        }
    }

    [Fact]
    public async Task R_AUD_01_D_78_ROLE_SET_PERMISSIONS_replaces_the_whole_list_keeps_the_rows_that_stay_and_audits_the_list_before_and_after()
    {
        (Guid role, _) = await _access.CreateRoleAsync();
        Assert.Equal(200, (await _access.SetPermissionsAsync(role, 1, "ITEM.READ", "ITEM.CREATE")).Status);
        object? kept = await _access.ScalarAsync("SELECT id FROM kernel.role_permission WHERE role_id = @role AND permission_code = 'ITEM.READ'", ("role", role));

        CommandReply reply = await _access.SetPermissionsAsync(role, 2, "ITEM.UPDATE", "ITEM.READ");

        Assert.True(reply.Status == 200, reply.Body);
        Assert.Equal(["ITEM.READ", "ITEM.UPDATE"], await StoredAsync(role));
        Assert.Equal(kept, await _access.ScalarAsync("SELECT id FROM kernel.role_permission WHERE role_id = @role AND permission_code = 'ITEM.READ'", ("role", role)));
        JsonNode audit = JsonNode.Parse((string)(await _access.ScalarAsync("SELECT changes::text FROM kernel.audit_event WHERE command_name = 'ROLE.SET_PERMISSIONS' AND entity_id = @role ORDER BY occurred_at DESC LIMIT 1", ("role", role)))!)!;
        Assert.Equal(("ITEM.CREATE,ITEM.READ", "ITEM.READ,ITEM.UPDATE"), (audit["permissions"]!["before"]!.GetValue<string>(), audit["permissions"]!["after"]!.GetValue<string>()));
        Assert.Equal(2L, await _access.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE event_type = 'ROLE_PERMISSIONS_CHANGED' AND aggregate_id = @role", ("role", role)));

        Assert.Equal(200, (await _access.SetPermissionsAsync(role, 3)).Status);
        Assert.Empty(await StoredAsync(role));
    }

    [Fact]
    public async Task R_SEC_01_D_78_the_list_is_required_and_holds_each_permission_of_the_catalogue_once_and_no_operator_command()
    {
        (Guid role, _) = await _access.CreateRoleAsync();

        CommandReply missing = await _access.PostAsync($"{AccessControlHarness.Roles}/{role}/set-permissions", new { }, 1);
        CommandReply repeated = await _access.SetPermissionsAsync(role, 1, "ITEM.READ", "ITEM.READ");
        Assert.Equal((400, "permissions_required"), (missing.Status, missing.Code));
        Assert.Equal((400, "permission_repeated"), (repeated.Status, repeated.Code));
        foreach (string code in new[] { "NO.SUCH", "item.read", "INSTALLATION.SUSPEND", "INSTALLATION.RESUME", "INSTALLATION.BOOTSTRAP", "ROLE_ASSIGNMENT.RECOVER" })
        {
            CommandReply unknown = await _access.SetPermissionsAsync(role, 1, code);
            Assert.Equal((400, "permission_unknown"), (unknown.Status, unknown.Code));
        }
    }

    [Fact]
    public async Task R_DOC_01_D_78_the_shipped_role_ACCESS_ADMINISTRATOR_changes_neither_its_name_nor_its_permissions()
    {
        Guid role = (Guid)(await _access.ScalarAsync("SELECT id FROM kernel.role WHERE code = 'ACCESS_ADMINISTRATOR' AND is_system"))!;

        CommandReply renamed = await _access.PostAsync($"{AccessControlHarness.Roles}/{role}/update", new { name = "x" }, 1);
        CommandReply emptied = await _access.SetPermissionsAsync(role, 1);

        Assert.Equal((422, "R-DOC-01", "role_is_system"), (renamed.Status, renamed.RuleId, renamed.Code));
        Assert.Equal((422, "R-DOC-01", "role_is_system"), (emptied.Status, emptied.RuleId, emptied.Code));
    }

    [Fact]
    public async Task R_SEC_02_a_list_that_holds_a_conflict_pair_itself_is_refused_with_the_pair_named_and_nothing_changes()
    {
        (Guid role, _) = await _access.CreateRoleAsync("ITEM.READ");

        CommandReply refused = await _access.SetPermissionsAsync(role, 2, "FISCAL_PERIOD.REOPEN", "MANUAL_JOURNAL.POST");

        Assert.Equal((422, "R-SEC-02", "segregation_of_duties_conflict"), (refused.Status, refused.RuleId, refused.Code));
        Assert.Contains("FISCAL_PERIOD.REOPEN", refused.Body, StringComparison.Ordinal);
        Assert.Contains("MANUAL_JOURNAL.POST", refused.Body, StringComparison.Ordinal);
        Assert.Equal(["ITEM.READ"], await StoredAsync(role));
        Assert.Equal(2L, await _access.ScalarAsync("SELECT version FROM kernel.role WHERE id = @role", ("role", role)));
    }

    [Theory]
    [InlineData("ROLE_ASSIGNMENT.ASSIGN")]
    [InlineData("ROLE.SET_PERMISSIONS")]
    public async Task R_SEC_02_D_78_no_role_holds_the_handler_checked_AUDIT_READ_PERSONAL_DATA_beside_a_permission_that_gives_out_roles(string administers)
    {
        // Checked inside a handler and without a command of its own (P6-8, P8-14), it counts in the check like any other permission.
        Assert.Contains("AUDIT.READ_PERSONAL_DATA", PermissionCatalog.HandlerChecked.Keys);
        (Guid role, _) = await _access.CreateRoleAsync("AUDIT.READ_PERSONAL_DATA", "AUDIT.READ");

        CommandReply refused = await _access.SetPermissionsAsync(role, 2, "AUDIT.READ_PERSONAL_DATA", "AUDIT.READ", administers);

        Assert.Equal((422, "R-SEC-02", "segregation_of_duties_conflict"), (refused.Status, refused.RuleId, refused.Code));
        JsonNode details = Assert.Single(refused.Json!["errors"]!.AsArray())!["details"]!;
        Assert.Equal(("AUDIT.READ_PERSONAL_DATA", administers), (details["permissionA"]!.GetValue<string>(), details["permissionB"]!.GetValue<string>()));
        Assert.Equal(["AUDIT.READ", "AUDIT.READ_PERSONAL_DATA"], await StoredAsync(role));
        CommandReply without = await _access.SetPermissionsAsync(role, 2, "AUDIT.READ", administers);
        Assert.True(without.Status == 200, without.Body);
    }

    [Fact]
    public async Task R_SEC_02_D_70_a_list_that_gives_a_holder_a_pair_with_another_role_is_refused_with_the_users_ids_and_no_name_and_allowed_once_that_assignment_has_ended()
    {
        (Guid user, _) = await _access.CreateUserAsync();
        (Guid poster, _) = await _access.CreateRoleAsync("MANUAL_JOURNAL.POST");
        (Guid other, _) = await _access.CreateRoleAsync("ITEM.READ");
        Guid posting = await _access.AssignAsync(user, poster);
        await _access.AssignAsync(user, other);

        CommandReply refused = await _access.SetPermissionsAsync(other, 2, "FISCAL_PERIOD.REOPEN");

        Assert.Equal((422, "R-SEC-02", "segregation_of_duties_conflict"), (refused.Status, refused.RuleId, refused.Code));
        Assert.Contains(user.ToString(), refused.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(TestPersonalData.Sentinel, refused.Body, StringComparison.Ordinal);
        Assert.Equal(["ITEM.READ"], await StoredAsync(other));

        Assert.Equal(200, (await _access.PostAsync($"{AccessControlHarness.Assignments}/{posting}/end", new { validTo = AccessControlHarness.Today.ToString() }, 1)).Status);
        CommandReply allowed = await _access.SetPermissionsAsync(other, 2, "FISCAL_PERIOD.REOPEN");
        Assert.True(allowed.Status == 200, allowed.Body);
    }

    [Fact]
    public async Task R_SEC_02_D_70_a_pair_across_companies_is_refused_only_when_a_permission_of_it_acts_installation_wide_and_an_assignment_that_starts_later_counts()
    {
        Guid elsewhere = await _access.CreateCompanyAsync();
        (Guid user, _) = await _access.CreateUserAsync();
        (Guid poster, _) = await _access.CreateRoleAsync("MANUAL_JOURNAL.POST");
        (Guid other, _) = await _access.CreateRoleAsync("ITEM.READ");
        await _access.AssignAsync(user, poster, AccessControlHarness.Days(30));
        await _access.AssignAsync(user, other, company: elsewhere);

        CommandReply companyPair = await _access.SetPermissionsAsync(other, 2, "FISCAL_PERIOD.REOPEN");
        CommandReply installationPair = await _access.SetPermissionsAsync(other, 3, "ACCOUNT.CREATE");

        Assert.True(companyPair.Status == 200, companyPair.Body);
        Assert.Equal((422, "R-SEC-02", "segregation_of_duties_conflict"), (installationPair.Status, installationPair.RuleId, installationPair.Code));
    }

    [Theory]
    [InlineData(6, 422)] // day 6 starts on Kiritimati before day 5 ends in Stockholm
    [InlineData(7, 200)]
    public async Task R_SEC_02_D_70_R_TIME_01_SET_PERMISSIONS_compares_two_companies_in_different_time_zones_by_the_moments_their_days_start_and_end(int from, int expected)
    {
        Guid kiritimati = await _access.CreateCompanyAsync("Pacific/Kiritimati");
        (Guid user, _) = await _access.CreateUserAsync();
        (Guid poster, _) = await _access.CreateRoleAsync("MANUAL_JOURNAL.POST");
        (Guid other, _) = await _access.CreateRoleAsync("ITEM.READ");
        await _access.AssignAsync(user, poster, AccessControlHarness.Days(5), AccessControlHarness.Days(6));
        await _access.AssignAsync(user, other, AccessControlHarness.Days(from), company: kiritimati);

        CommandReply reply = await _access.SetPermissionsAsync(other, 2, "ACCOUNT.CREATE");

        Assert.True(reply.Status == expected, reply.Body);
        if (expected == 422)
        {
            Assert.Equal(("R-SEC-02", "segregation_of_duties_conflict"), (reply.RuleId, reply.Code));
        }
    }

    [Fact]
    public async Task D_78_ROLE_READ_lists_every_role_by_code_with_the_shipped_one_marked_and_gives_one_with_its_permissions()
    {
        CommandReply list = await _access.GetAsync(AccessControlHarness.Roles);
        CommandReply one = await _access.GetAsync($"{AccessControlHarness.Roles}/{Kernel.Identity.Milestone1IdentityFixture.PosterRoleId}");

        Assert.True(list.Status == 200, list.Body);
        string[] codes = [.. list.Json!.AsArray().Select(role => role!["code"]!.GetValue<string>())];
        Assert.Equal(await _access.Host.CountAsync("kernel.role", TestContext.Current.CancellationToken), codes.Length);
        JsonNode shipped = Assert.Single(list.Json.AsArray(), role => role!["isSystem"]!.GetValue<bool>())!;
        Assert.Equal("ACCESS_ADMINISTRATOR", shipped["code"]!.GetValue<string>());
        Assert.Contains("INVENTORY_ADJUSTMENT.POST", one.Json!["permissions"]!.AsArray().Select(code => code!.GetValue<string>()));
        Assert.Equal("\"1\"", one.ETag);
    }
}
