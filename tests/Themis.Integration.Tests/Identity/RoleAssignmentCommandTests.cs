using System.Text.Json.Nodes;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Identity;
using Themis.Kernel.Organisation;

namespace Themis.Integration.Tests.Identity;

/// <summary>The role assignment commands and reads (milestone 2 step 13, P13-7; R-SEC-01, R-SEC-02, D-70, D-78, Specification, Role assignment commands).</summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class RoleAssignmentCommandTests : IClassFixture<SeededDatabase>, IAsyncLifetime
{
    private readonly PostgresFixture _server;
    private readonly SeededDatabase _db;
    private AccessControlHarness _access = null!;

    public RoleAssignmentCommandTests(PostgresFixture server, SeededDatabase db)
    {
        _server = server;
        _db = db;
    }

    public async ValueTask InitializeAsync() => _access = await AccessControlHarness.StartAsync(_server, _db);

    public ValueTask DisposeAsync() => _access.DisposeAsync();

    private Task<CommandReply> EndAsync(Guid assignment, long version, string? validTo) =>
        _access.PostAsync($"{AccessControlHarness.Assignments}/{assignment}/end", new { validTo }, version);

    [Fact]
    public async Task R_SEC_01_D_78_an_assignment_gives_the_permission_from_its_first_day_and_END_on_that_day_takes_it_back_at_once()
    {
        (Guid user, string subject) = await _access.CreateUserAsync();
        (Guid role, _) = await _access.CreateRoleAsync("USER.READ");
        Assert.Equal(403, (await _access.GetAsync(AccessControlHarness.Users, subject)).Status);

        CommandReply assigned = await _access.TryAssignAsync(user, role);
        CommandReply admitted = await _access.GetAsync(AccessControlHarness.Users, subject);

        Assert.True(assigned.Status == 200, assigned.Body);
        Guid id = AccessControlHarness.Id(assigned);
        Assert.Equal(AccessControlHarness.AdministratorId, assigned.Json!["assignedBy"]!.GetValue<Guid>());
        Assert.Equal(200, admitted.Status);
        Assert.Equal(user.ToString(), (await _access.AuditAsync("ROLE_ASSIGNMENT.ASSIGN", id))["userId"]!["after"]!.GetValue<string>());
        Assert.Equal(role, (await _access.EventAsync("ROLE_ASSIGNMENT_ASSIGNED", id))["roleId"]!.GetValue<Guid>());

        CommandReply ended = await EndAsync(id, 1, AccessControlHarness.Today.ToString());
        Assert.Equal((200, "\"2\""), (ended.Status, ended.ETag));
        Assert.Equal(403, (await _access.GetAsync(AccessControlHarness.Users, subject)).Status);
        Assert.NotNull(await _access.EventAsync("ROLE_ASSIGNMENT_ENDED", id));
    }

    [Fact]
    public async Task R_SEC_01_D_78_a_user_may_assign_a_role_to_themself()
    {
        (Guid role, _) = await _access.CreateRoleAsync("ITEM.READ");

        CommandReply reply = await _access.TryAssignAsync(AccessControlHarness.AdministratorId, role);

        Assert.True(reply.Status == 200, reply.Body);
    }

    [Fact]
    public async Task RR_51_ASSIGN_and_END_refuse_missing_members_and_an_end_that_is_not_after_the_start_with_400()
    {
        CommandReply empty = await _access.PostAsync(AccessControlHarness.Assignments, new { });
        CommandReply backwards = await _access.TryAssignAsync(Guid.NewGuid(), Guid.NewGuid(), AccessControlHarness.Days(2), AccessControlHarness.Days(2));
        CommandReply range = await _access.PostAsync(AccessControlHarness.Assignments, new { userId = Guid.NewGuid(), roleId = Guid.NewGuid(), companyId = AccessControlHarness.Company, validFrom = "0001-01-01" });
        CommandReply noEnd = await EndAsync((Guid)(await _access.ScalarAsync("SELECT min(id::text)::uuid FROM kernel.role_assignment"))!, 1, null);

        Assert.Equal(400, empty.Status);
        Assert.All(["user_required", "role_required", "company_required", "valid_from_required"], code => Assert.Contains($"\"{code}\"", empty.Body, StringComparison.Ordinal));
        Assert.Equal((400, "valid_to_not_after_valid_from"), (backwards.Status, backwards.Code));
        Assert.Equal((400, "date_out_of_range"), (range.Status, range.Code));
        Assert.Equal((400, "valid_to_required"), (noEnd.Status, noEnd.Code));
    }

    [Fact]
    public async Task R_TIME_01_ASSIGN_refuses_an_unknown_user_role_company_or_site_a_site_of_another_company_and_a_start_before_the_business_date()
    {
        (Guid user, _) = await _access.CreateUserAsync();
        (Guid role, _) = await _access.CreateRoleAsync();
        Guid elsewhere = await _access.CreateCompanyAsync();

        foreach ((string code, Task<CommandReply> attempt) in new[]
        {
            ("user_unknown", _access.TryAssignAsync(Guid.NewGuid(), role)),
            ("role_unknown", _access.TryAssignAsync(user, Guid.NewGuid())),
            ("company_unknown", _access.TryAssignAsync(user, role, company: Guid.NewGuid())),
            ("site_unknown", _access.TryAssignAsync(user, role, site: Guid.NewGuid())),
            ("site_other_company", _access.TryAssignAsync(user, role, company: elsewhere, site: Milestone1OrganisationFixture.SiteId)),
            ("valid_from_before_business_date", _access.TryAssignAsync(user, role, AccessControlHarness.Days(-2))),
        })
        {
            CommandReply reply = await attempt;
            Assert.Equal((400, code), (reply.Status, reply.Code));
        }

        CommandReply site = await _access.TryAssignAsync(user, role, site: Milestone1OrganisationFixture.SiteId);
        Assert.Equal((200, Milestone1OrganisationFixture.SiteId), (site.Status, site.Json!["siteId"]!.GetValue<Guid>()));
    }

    [Fact]
    public async Task R_SEC_01_ASSIGN_refuses_a_Disabled_user_the_system_user_and_an_Inactive_company()
    {
        (Guid user, _) = await _access.CreateUserAsync();
        (Guid role, _) = await _access.CreateRoleAsync();
        Guid closed = await _access.CreateCompanyAsync();
        await _access.ScalarAsync("UPDATE kernel.company SET status = 'Inactive' WHERE id = @id", ("id", closed));

        CommandReply inactive = await _access.TryAssignAsync(user, role, company: closed);
        Assert.Equal(200, (await _access.PostAsync($"{AccessControlHarness.Users}/{user}/disable", new { reason = "x" }, 1)).Status);
        CommandReply disabled = await _access.TryAssignAsync(user, role);
        CommandReply system = await _access.TryAssignAsync(WellKnownUsers.System.Value, role);

        Assert.Equal((422, "R-SEC-01", "company_not_active"), (inactive.Status, inactive.RuleId, inactive.Code));
        Assert.Equal((422, "R-SEC-01", "user_not_active"), (disabled.Status, disabled.RuleId, disabled.Code));
        Assert.Equal((422, "R-SEC-01", "user_not_active"), (system.Status, system.RuleId, system.Code));
    }

    [Fact]
    public async Task R_SEC_02_D_78_ASSIGN_refuses_a_conflict_pair_on_any_day_from_its_start_on_and_leaves_no_row()
    {
        (Guid user, _) = await _access.CreateUserAsync();
        (Guid poster, _) = await _access.CreateRoleAsync("MANUAL_JOURNAL.POST");
        (Guid reopener, _) = await _access.CreateRoleAsync("FISCAL_PERIOD.REOPEN");
        await _access.AssignAsync(user, poster, AccessControlHarness.Days(10), AccessControlHarness.Days(20));

        CommandReply open = await _access.TryAssignAsync(user, reopener);
        CommandReply oneDay = await _access.TryAssignAsync(user, reopener, AccessControlHarness.Days(1), AccessControlHarness.Days(11));
        CommandReply before = await _access.TryAssignAsync(user, reopener, AccessControlHarness.Days(1), AccessControlHarness.Days(10));
        CommandReply after = await _access.TryAssignAsync(user, reopener, AccessControlHarness.Days(20));

        foreach (CommandReply refused in new[] { open, oneDay })
        {
            Assert.Equal((422, "R-SEC-02", "segregation_of_duties_conflict"), (refused.Status, refused.RuleId, refused.Code));
            Assert.Contains(user.ToString(), refused.Body, StringComparison.Ordinal);
        }

        Assert.Equal((200, 200), (before.Status, after.Status));
        Assert.Equal(3L, await _access.ScalarAsync("SELECT count(*) FROM kernel.role_assignment WHERE user_id = @user", ("user", user)));
    }

    // The fixture company is in Europe/Stockholm. The same date starts there 12 or 13 hours after it starts on Kiritimati, so with days in
    // the future the outcome does not depend on the time the test runs at.
    [Theory]
    [InlineData(5, 6, 6, null, 422)] // ends as day 6 starts in Stockholm, hours after day 6 has started on Kiritimati
    [InlineData(5, 6, 7, null, 200)] // the next day is clear of it
    [InlineData(6, null, 5, 6, 200)] // the other way round: day 6 starts on Kiritimati first, so nothing is shared
    [InlineData(6, null, 5, 7, 422)]
    public async Task R_SEC_02_D_70_R_TIME_01_ASSIGN_compares_two_companies_in_different_time_zones_by_the_moments_their_days_start_and_end(int postFrom, int? postTo, int createFrom, int? createTo, int expected)
    {
        Guid kiritimati = await _access.CreateCompanyAsync("Pacific/Kiritimati");
        (Guid user, _) = await _access.CreateUserAsync();
        (Guid poster, _) = await _access.CreateRoleAsync("MANUAL_JOURNAL.POST");
        (Guid accounts, _) = await _access.CreateRoleAsync("ACCOUNT.CREATE");
        await _access.AssignAsync(user, poster, AccessControlHarness.Days(postFrom), postTo is { } end ? AccessControlHarness.Days(end) : null);

        CommandReply reply = await _access.TryAssignAsync(user, accounts, AccessControlHarness.Days(createFrom), createTo is { } to ? AccessControlHarness.Days(to) : null, kiritimati);

        Assert.True(reply.Status == expected, reply.Body);
        Assert.Equal(expected == 422 ? "segregation_of_duties_conflict" : null, reply.Code);
    }

    [Fact]
    public async Task R_SEC_02_D_70_ASSIGN_in_another_company_is_refused_only_for_a_pair_with_an_installation_scope_permission()
    {
        Guid elsewhere = await _access.CreateCompanyAsync();
        (Guid user, _) = await _access.CreateUserAsync();
        (Guid poster, _) = await _access.CreateRoleAsync("MANUAL_JOURNAL.POST");
        (Guid reopener, _) = await _access.CreateRoleAsync("FISCAL_PERIOD.REOPEN");
        (Guid accounts, _) = await _access.CreateRoleAsync("ACCOUNT.CREATE");
        await _access.AssignAsync(user, poster);

        CommandReply companyPair = await _access.TryAssignAsync(user, reopener, company: elsewhere);
        CommandReply installationPair = await _access.TryAssignAsync(user, accounts, company: elsewhere);

        Assert.True(companyPair.Status == 200, companyPair.Body);
        Assert.Equal((422, "R-SEC-02", "segregation_of_duties_conflict"), (installationPair.Status, installationPair.RuleId, installationPair.Code));
    }

    [Theory]
    [InlineData("AUDIT.READ_PERSONAL_DATA", "ROLE_ASSIGNMENT.ASSIGN")]
    [InlineData("AUDIT.READ_PERSONAL_DATA", "ROLE.SET_PERMISSIONS")]
    [InlineData("ROLE_ASSIGNMENT.ASSIGN", "AUDIT.READ_PERSONAL_DATA")]
    [InlineData("ROLE.SET_PERMISSIONS", "AUDIT.READ_PERSONAL_DATA")]
    public async Task R_SEC_02_D_70_D_78_ASSIGN_refuses_reading_personal_data_beside_giving_out_roles_in_the_same_and_in_another_company(string held, string added)
    {
        Guid elsewhere = await _access.CreateCompanyAsync();
        (Guid user, _) = await _access.CreateUserAsync();
        (Guid first, _) = await _access.CreateRoleAsync(held);
        (Guid second, _) = await _access.CreateRoleAsync(added);
        await _access.AssignAsync(user, first);

        foreach (Guid company in new[] { AccessControlHarness.Company, elsewhere })
        {
            CommandReply refused = await _access.TryAssignAsync(user, second, company: company);

            Assert.Equal((422, "R-SEC-02", "segregation_of_duties_conflict"), (refused.Status, refused.RuleId, refused.Code));
            Assert.Equal(user.ToString(), Assert.Single(refused.Json!["errors"]!.AsArray())!["details"]!["userIds"]!.GetValue<string>());
        }

        Assert.Equal(1L, await _access.ScalarAsync("SELECT count(*) FROM kernel.role_assignment WHERE user_id = @user", ("user", user)));
    }

    [Fact]
    public async Task R_SEC_02_D_78_RR_158_an_access_administrator_cannot_give_themself_the_right_to_read_personal_data_by_a_new_role()
    {
        Guid elsewhere = await _access.CreateCompanyAsync();
        (Guid reader, _) = await _access.CreateRoleAsync("AUDIT.READ_PERSONAL_DATA");
        (Guid harmless, _) = await _access.CreateRoleAsync("ITEM.READ");
        await _access.AssignAsync(AccessControlHarness.AdministratorId, harmless);

        CommandReply assigned = await _access.TryAssignAsync(AccessControlHarness.AdministratorId, reader);
        CommandReply assignedElsewhere = await _access.TryAssignAsync(AccessControlHarness.AdministratorId, reader, company: elsewhere);
        // The other way in: a role the administrator already holds gets the permission.
        CommandReply extended = await _access.SetPermissionsAsync(harmless, 2, "ITEM.READ", "AUDIT.READ_PERSONAL_DATA");

        foreach (CommandReply refused in new[] { assigned, assignedElsewhere, extended })
        {
            Assert.Equal((422, "R-SEC-02", "segregation_of_duties_conflict"), (refused.Status, refused.RuleId, refused.Code));
            // Both shipped pairs are named, since ACCESS_ADMINISTRATOR holds the other half of each.
            Assert.Equal(["ROLE.SET_PERMISSIONS", "ROLE_ASSIGNMENT.ASSIGN"], refused.Json!["errors"]!.AsArray().Select(error => error!["details"]!["permissionB"]!.GetValue<string>()).Order(StringComparer.Ordinal));
        }

        Assert.Equal(0L, await _access.ScalarAsync(
            "SELECT count(*) FROM kernel.role_assignment a JOIN kernel.role_permission p ON p.role_id = a.role_id WHERE a.user_id = @user AND p.permission_code = 'AUDIT.READ_PERSONAL_DATA'", ("user", AccessControlHarness.AdministratorId)));
    }

    [Fact]
    public async Task R_TIME_01_R_API_02_END_takes_a_day_from_today_or_a_later_start_up_to_the_present_end_and_no_other()
    {
        (Guid user, _) = await _access.CreateUserAsync();
        (Guid role, _) = await _access.CreateRoleAsync();
        Guid later = await _access.AssignAsync(user, role, AccessControlHarness.Days(5), AccessControlHarness.Days(9));

        CommandReply beforeStart = await EndAsync(later, 1, AccessControlHarness.Days(4).ToString());
        CommandReply afterEnd = await EndAsync(later, 1, AccessControlHarness.Days(10).ToString());
        CommandReply shorter = await EndAsync(later, 1, AccessControlHarness.Days(7).ToString());
        CommandReply stale = await EndAsync(later, 1, AccessControlHarness.Days(6).ToString());
        CommandReply takenBack = await EndAsync(later, 2, AccessControlHarness.Days(5).ToString());
        Guid started = (Guid)(await _access.ScalarAsync("SELECT min(id::text)::uuid FROM kernel.role_assignment WHERE user_id = @user", ("user", Milestone1IdentityFixture.PreparerId)))!;
        CommandReply yesterday = await EndAsync(started, 1, AccessControlHarness.Days(-2).ToString());
        CommandReply unknown = await EndAsync(Guid.NewGuid(), 1, AccessControlHarness.Days(1).ToString());

        foreach (CommandReply refused in new[] { beforeStart, afterEnd, yesterday })
        {
            Assert.Equal((400, "valid_to_out_of_range"), (refused.Status, refused.Code));
        }

        Assert.True(shorter.Status == 200, shorter.Body);
        Assert.Equal((412, "version_stale"), (stale.Status, stale.Code));
        // Two equal dates: an assignment that has not started is taken back, and the row stays.
        Assert.Equal((200, AccessControlHarness.Days(5).ToString()), (takenBack.Status, takenBack.Json!["validTo"]!.GetValue<string>()));
        Assert.Equal((404, "role_assignment_not_found"), (unknown.Status, unknown.Code));
    }

    [Fact]
    public async Task D_78_ROLE_ASSIGNMENT_READ_lists_by_user_by_role_and_by_company_paged_with_ended_ones_and_gives_one()
    {
        (Guid user, _) = await _access.CreateUserAsync();
        (Guid first, _) = await _access.CreateRoleAsync();
        (Guid second, _) = await _access.CreateRoleAsync();
        Guid a = await _access.AssignAsync(user, first);
        Guid b = await _access.AssignAsync(user, second);
        Assert.Equal(200, (await EndAsync(a, 1, AccessControlHarness.Today.ToString())).Status);

        async Task<Guid[]> Ids(string query)
        {
            CommandReply reply = await _access.GetAsync($"{AccessControlHarness.Assignments}?{query}");
            Assert.True(reply.Status == 200, reply.Body);
            return [.. reply.Json!["items"]!.AsArray().Select(item => item!["id"]!.GetValue<Guid>())];
        }

        Assert.Equal(new[] { a, b }.Order(), (await Ids($"userId={user}")).Order());
        Assert.Equal([a], await Ids($"roleId={first}"));
        Assert.Contains(b, await Ids($"companyId={AccessControlHarness.Company}&limit=200"));
        CommandReply page = await _access.GetAsync($"{AccessControlHarness.Assignments}?userId={user}&limit=1");
        Guid next = page.Json!["next"]!.GetValue<Guid>();
        Assert.Single(await Ids($"userId={user}&after={next}"));

        CommandReply one = await _access.GetAsync($"{AccessControlHarness.Assignments}/{a}");
        CommandReply unknown = await _access.GetAsync($"{AccessControlHarness.Assignments}/{Guid.NewGuid()}");
        CommandReply limit = await _access.GetAsync($"{AccessControlHarness.Assignments}?limit=0");
        Assert.Equal((200, "\"2\"", user), (one.Status, one.ETag, one.Json!["userId"]!.GetValue<Guid>()));
        Assert.Equal((404, "role_assignment_not_found"), (unknown.Status, unknown.Code));
        Assert.Equal((400, "limit_out_of_range"), (limit.Status, limit.Code));
    }

    [Fact]
    public async Task R_API_01_a_repeated_ASSIGN_with_the_same_key_answers_the_stored_result_and_makes_one_assignment()
    {
        (Guid user, _) = await _access.CreateUserAsync();
        (Guid role, _) = await _access.CreateRoleAsync();
        object body = new { userId = user, roleId = role, companyId = AccessControlHarness.Company, validFrom = AccessControlHarness.Days(1).ToString() };

        CommandReply first = await _access.PostAsync(AccessControlHarness.Assignments, body, key: $"assign-{user}");
        CommandReply second = await _access.PostAsync(AccessControlHarness.Assignments, body, key: $"assign-{user}");

        Assert.Equal((200, 200, true), (first.Status, second.Status, second.Replayed));
        Assert.True(JsonNode.DeepEquals(first.Json, second.Json));
        Assert.Equal(1L, await _access.ScalarAsync("SELECT count(*) FROM kernel.role_assignment WHERE user_id = @user", ("user", user)));
    }

    [Fact]
    public async Task R_SEC_02_D_78_ASSIGN_of_ACCESS_ADMINISTRATOR_is_refused_for_a_user_who_may_read_personal_data_and_the_reverse()
    {
        Guid administrator = (Guid)(await _access.ScalarAsync("SELECT id FROM kernel.role WHERE code = 'ACCESS_ADMINISTRATOR'"))!;
        (Guid reader, _) = await _access.CreateRoleAsync("AUDIT.READ_PERSONAL_DATA");
        Guid otherCompany = await _access.CreateCompanyAsync();
        foreach ((Guid held, Guid added) in new[] { (reader, administrator), (administrator, reader) })
        {
            (Guid user, _) = await _access.CreateUserAsync();
            await _access.AssignAsync(user, held);

            // One of the two permissions is of installation scope, so another company is no way around it (D-70).
            foreach (Guid company in new[] { AccessControlHarness.Company, otherCompany })
            {
                CommandReply refused = await _access.TryAssignAsync(user, added, company: company);
                Assert.Equal((422, "R-SEC-02", "segregation_of_duties_conflict"), (refused.Status, refused.RuleId, refused.Code));
            }

            Assert.Equal(1L, await _access.ScalarAsync("SELECT count(*) FROM kernel.role_assignment WHERE user_id = @user", ("user", user)));
        }
    }
}
