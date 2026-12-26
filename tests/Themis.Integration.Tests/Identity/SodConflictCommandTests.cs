using System.Text.Json.Nodes;
using Themis.Integration.Tests.Pipeline;

namespace Themis.Integration.Tests.Identity;

/// <summary>
/// SOD_CONFLICT.CREATE and READ (milestone 2 step 13, release 13-2, P13-9; R-SEC-02, D-70, D-78, Specification, Conflict pair commands).
/// Most pairs hold AUDIT.READ_PERSONAL_DATA, which no shipped or fixture role has, so only the roles a test makes can stand in the way.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class SodConflictCommandTests : IClassFixture<SeededDatabase>, IAsyncLifetime
{
    private const string Conflicts = "/v1/kernel/sod-conflicts";
    private const string PersonalData = "AUDIT.READ_PERSONAL_DATA";

    private readonly PostgresFixture _server;
    private readonly SeededDatabase _db;
    private AccessControlHarness _access = null!;

    public SodConflictCommandTests(PostgresFixture server, SeededDatabase db)
    {
        _server = server;
        _db = db;
    }

    public async ValueTask InitializeAsync() => _access = await AccessControlHarness.StartAsync(_server, _db);

    public ValueTask DisposeAsync() => _access.DisposeAsync();

    private Task<CommandReply> CreateAsync(string? a, string? b, string? subject = null) => _access.PostAsync(Conflicts, new { permissionA = a, permissionB = b }, subject: subject);

    private async Task<long> StoredAsync(string a, string b) =>
        (long)(await _access.ScalarAsync("SELECT count(*) FROM kernel.sod_conflict WHERE permission_a = @a AND permission_b = @b", ("a", a), ("b", b)))!;

    private async Task AssertConflictAsync(CommandReply reply, string a, string b, string subject, params Guid[] ids)
    {
        Assert.Equal((422, "R-SEC-02", "segregation_of_duties_conflict"), (reply.Status, reply.RuleId, reply.Code));
        JsonNode details = reply.Json!["errors"]![0]!["details"]!;
        Assert.Equal((a, b), (details["permissionA"]!.GetValue<string>(), details["permissionB"]!.GetValue<string>()));
        Assert.Equal(ids.Order(), details[subject]!.GetValue<string>().Split(',').Select(Guid.Parse).Order());
        Assert.Equal(0L, await StoredAsync(a, b));
    }

    [Fact]
    public async Task R_SEC_02_R_AUD_01_D_78_a_new_pair_is_stored_in_ordinal_order_audited_listed_and_binds_the_role_commands_from_then_on()
    {
        CommandReply created = await CreateAsync("WAREHOUSE.READ", PersonalData);

        Assert.True(created.Status == 200, created.Body);
        Assert.Equal((PersonalData, "WAREHOUSE.READ"), (created.Json!["permissionA"]!.GetValue<string>(), created.Json["permissionB"]!.GetValue<string>()));
        Guid id = AccessControlHarness.Id(created);
        JsonNode audit = await _access.AuditAsync("SOD_CONFLICT.CREATE", id);
        Assert.Equal((PersonalData, "WAREHOUSE.READ"), (audit["permissionA"]!["after"]!.GetValue<string>(), audit["permissionB"]!["after"]!.GetValue<string>()));
        Assert.Null(audit["permissionA"]!["before"]);
        Assert.Equal("SodConflict", await _access.ScalarAsync("SELECT entity_type FROM kernel.audit_event WHERE entity_id = @id", ("id", id)));
        Assert.Equal("WAREHOUSE.READ", (await _access.EventAsync("SOD_CONFLICT_CREATED", id))["permissionB"]!.GetValue<string>());

        CommandReply list = await _access.GetAsync(Conflicts);
        Assert.True(list.Status == 200, list.Body);
        (string, string)[] pairs = [.. list.Json!.AsArray().Select(pair => (pair!["permissionA"]!.GetValue<string>(), pair["permissionB"]!.GetValue<string>()))];
        Assert.Contains((PersonalData, "WAREHOUSE.READ"), pairs);
        Assert.Contains(("FISCAL_PERIOD.REOPEN", "MANUAL_JOURNAL.POST"), pairs);
        Assert.Equal(pairs.OrderBy(pair => pair.Item1, StringComparer.Ordinal).ThenBy(pair => pair.Item2, StringComparer.Ordinal), pairs);
        Assert.Equal(await _access.ScalarAsync("SELECT count(*) FROM kernel.sod_conflict"), (long)pairs.Length);

        (Guid role, _) = await _access.CreateRoleAsync();
        CommandReply refused = await _access.SetPermissionsAsync(role, 1, "WAREHOUSE.READ", PersonalData);
        Assert.Equal((422, "segregation_of_duties_conflict"), (refused.Status, refused.Code));
    }

    [Fact]
    public async Task R_SEC_02_a_pair_that_exists_is_refused_with_sod_conflict_exists_in_either_order_also_a_shipped_one()
    {
        Assert.Equal(200, (await CreateAsync(PersonalData, "SITE.READ")).Status);

        foreach ((string a, string b) in new[] { (PersonalData, "SITE.READ"), ("SITE.READ", PersonalData), ("MANUAL_JOURNAL.POST", "FISCAL_PERIOD.REOPEN") })
        {
            CommandReply again = await CreateAsync(a, b);
            Assert.Equal((422, "R-SEC-02", "sod_conflict_exists"), (again.Status, again.RuleId, again.Code));
        }

        Assert.Equal(1L, await StoredAsync(PersonalData, "SITE.READ"));
    }

    [Fact]
    public async Task R_SEC_02_D_78_both_codes_are_different_permissions_of_the_catalogue_that_a_role_can_hold()
    {
        foreach (string? code in new[] { "NO.SUCH", "site.read", "", null, "INSTALLATION.SUSPEND", "INSTALLATION.RESUME", "INSTALLATION.BOOTSTRAP", "ROLE_ASSIGNMENT.RECOVER" })
        {
            CommandReply first = await CreateAsync(code, "SITE.READ");
            CommandReply second = await CreateAsync("SITE.READ", code);
            Assert.Equal((400, "permission_unknown"), (first.Status, first.Code));
            Assert.Equal((400, "permission_unknown"), (second.Status, second.Code));
            Assert.Equal(("permissionA", "permissionB"), (first.Json!["errors"]![0]!["details"]!["field"]!.GetValue<string>(), second.Json!["errors"]![0]!["details"]!["field"]!.GetValue<string>()));
        }

        CommandReply same = await CreateAsync("SITE.READ", "SITE.READ");
        Assert.Equal((400, "permission_repeated"), (same.Status, same.Code));
    }

    [Fact]
    public async Task R_SEC_02_a_pair_that_a_role_holds_is_refused_with_the_roles_ids_also_a_role_nobody_is_assigned_and_a_system_role()
    {
        (Guid one, _) = await _access.CreateRoleAsync(PersonalData, "ITEM.READ");
        (Guid two, _) = await _access.CreateRoleAsync("ITEM.READ", PersonalData, "LOT.READ");
        await _access.CreateRoleAsync("ITEM.READ");
        Guid shipped = (Guid)(await _access.ScalarAsync("SELECT id FROM kernel.role WHERE code = 'ACCESS_ADMINISTRATOR'"))!;

        await AssertConflictAsync(await CreateAsync("ITEM.READ", PersonalData), PersonalData, "ITEM.READ", "roleIds", one, two);
        await AssertConflictAsync(await CreateAsync("USER.UPDATE", "USER.CREATE"), "USER.CREATE", "USER.UPDATE", "roleIds", shipped);
    }

    [Fact]
    public async Task R_SEC_02_D_70_a_pair_that_a_user_holds_through_two_roles_now_or_later_is_refused_with_the_users_ids_and_accepted_once_one_assignment_has_ended()
    {
        (Guid auditor, _) = await _access.CreateRoleAsync(PersonalData);
        (Guid reader, _) = await _access.CreateRoleAsync("NUMBER_SERIES.READ");
        (Guid now, string subject) = await _access.CreateUserAsync();
        (Guid later, _) = await _access.CreateUserAsync();
        (Guid never, _) = await _access.CreateUserAsync();
        Guid nowAssignment = await _access.AssignAsync(now, auditor);
        await _access.AssignAsync(now, reader);
        await _access.AssignAsync(later, auditor, from: AccessControlHarness.Days(10));
        Guid laterAssignment = await _access.AssignAsync(later, reader, from: AccessControlHarness.Days(20));
        // One after the other, so never both at once.
        await _access.AssignAsync(never, auditor, to: AccessControlHarness.Days(5));
        await _access.AssignAsync(never, reader, from: AccessControlHarness.Days(6));

        CommandReply refused = await CreateAsync(PersonalData, "NUMBER_SERIES.READ");
        await AssertConflictAsync(refused, PersonalData, "NUMBER_SERIES.READ", "userIds", now, later);
        Assert.DoesNotContain(subject, refused.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(TestPersonalData.Sentinel, refused.Body, StringComparison.Ordinal);

        foreach (Guid assignment in new[] { nowAssignment, laterAssignment })
        {
            await _access.ScalarAsync("UPDATE kernel.role_assignment SET valid_from = '2026-01-01', valid_to = '2026-02-01' WHERE id = @id", ("id", assignment));
        }

        CommandReply accepted = await CreateAsync(PersonalData, "NUMBER_SERIES.READ");
        Assert.True(accepted.Status == 200, accepted.Body);
    }

    [Fact]
    public async Task D_70_an_installation_scope_permission_conflicts_across_companies_and_two_company_permissions_only_within_one()
    {
        Guid other = await _access.CreateCompanyAsync();
        (Guid user, _) = await _access.CreateUserAsync();
        (Guid site, _) = await _access.CreateRoleAsync("SITE.CREATE");
        (Guid poster, _) = await _access.CreateRoleAsync("INVENTORY_ADJUSTMENT.POST");
        (Guid auditor, _) = await _access.CreateRoleAsync(PersonalData);
        await _access.AssignAsync(user, site);
        await _access.AssignAsync(user, poster, company: other);
        await _access.AssignAsync(user, auditor, company: other);

        await AssertConflictAsync(await CreateAsync(PersonalData, "SITE.CREATE"), PersonalData, "SITE.CREATE", "userIds", user);
        CommandReply apart = await CreateAsync("SITE.CREATE", "INVENTORY_ADJUSTMENT.POST");
        Assert.True(apart.Status == 200, apart.Body);
    }

    [Fact]
    public async Task R_SEC_01_the_pair_commands_need_their_permissions()
    {
        CommandReply create = await CreateAsync(PersonalData, "WAREHOUSE.READ", TestUsers.PreparerSubject);
        CommandReply read = await _access.GetAsync(Conflicts, TestUsers.PreparerSubject);

        Assert.Equal((403, "R-SEC-01"), (create.Status, create.RuleId));
        Assert.Equal((403, "R-SEC-01"), (read.Status, read.RuleId));
    }
}
