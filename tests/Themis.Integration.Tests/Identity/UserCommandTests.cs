using System.Text.Json.Nodes;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Identity;

namespace Themis.Integration.Tests.Identity;

/// <summary>The user commands and reads (milestone 2 step 13, P13-5; D-73, D-78, Specification, User commands).</summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class UserCommandTests : IClassFixture<SeededDatabase>, IAsyncLifetime
{
    private readonly PostgresFixture _server;
    private readonly SeededDatabase _db;
    private AccessControlHarness _access = null!;

    public UserCommandTests(PostgresFixture server, SeededDatabase db)
    {
        _server = server;
        _db = db;
    }

    public async ValueTask InitializeAsync() => _access = await AccessControlHarness.StartAsync(_server, _db);

    public ValueTask DisposeAsync() => _access.DisposeAsync();

    private Task<CommandReply> ChangeAsync(Guid user, string verb, long version, object? body = null) =>
        _access.PostAsync($"{AccessControlHarness.Users}/{user}/{verb}", body ?? new { reason = TestPersonalData.Name("Test reason") }, version);

    [Fact]
    public async Task R_AUD_01_D_73_D_78_USER_CREATE_stores_an_Active_user_and_audits_the_name_and_email_as_references_and_the_event_carries_neither()
    {
        string name = TestPersonalData.Name("Created User");
        string email = $"created-{TestPersonalData.Sentinel}@example.test";
        CommandReply reply = await _access.PostAsync(AccessControlHarness.Users, AccessControlHarness.UserBody("  created-subject  ", $" {name} ", $" {email} ", isServiceAccount: true));

        Assert.True(reply.Status == 200, reply.Body);
        Guid id = AccessControlHarness.Id(reply);
        Assert.Equal("\"1\"", reply.ETag);
        Assert.Equal(("created-subject", name, email, true, "Active"), (reply.Json!["externalSubject"]!.GetValue<string>(), reply.Json["displayName"]!.GetValue<string>(), reply.Json["email"]!.GetValue<string>(), reply.Json["isServiceAccount"]!.GetValue<bool>(), reply.Json["status"]!.GetValue<string>()));

        JsonNode audit = await _access.AuditAsync("USER.CREATE", id);
        // Since release 13-2 (P13-10) the external subject is personal data too.
        Assert.All(["externalSubject", "displayName", "email"], field => Assert.NotNull(audit[field]!["after"]!["ref"]));
        await _access.AssertNowhereInPlainAsync("created-subject");
        await _access.AssertNowhereInPlainAsync(name);
        await _access.AssertNowhereInPlainAsync(email);
        Assert.Equal(3L, await _access.ScalarAsync("SELECT count(*) FROM kernel.personal_data_value WHERE entity_type = 'User' AND entity_id = @id AND value IS NOT NULL", ("id", id)));

        JsonNode payload = await _access.EventAsync("USER_CREATED", id);
        Assert.Equal(["id", "isServiceAccount", "status"], payload.AsObject().Select(member => member.Key).Order(StringComparer.Ordinal));

        CommandReply read = await _access.GetAsync($"{AccessControlHarness.Users}/{id}");
        Assert.Equal((200, "\"1\"", name), (read.Status, read.ETag, read.Json!["displayName"]!.GetValue<string>()));
    }

    [Fact]
    public async Task R_MD_05_RR_45_a_subject_another_user_has_is_refused_with_user_subject_taken_the_system_subject_included()
    {
        (_, string subject) = await _access.CreateUserAsync();

        foreach (string taken in new[] { subject, $" {subject} ", WellKnownUsers.SystemSubject })
        {
            CommandReply reply = await _access.PostAsync(AccessControlHarness.Users, AccessControlHarness.UserBody(taken));
            Assert.Equal((422, "R-MD-05", "user_subject_taken"), (reply.Status, reply.RuleId, reply.Code));
        }
    }

    [Fact]
    public async Task RR_51_D_73_a_subject_kept_for_anonymised_users_is_refused_so_that_nobody_can_block_an_erasure()
    {
        (Guid id, _) = await _access.CreateUserAsync();

        foreach (string reserved in new[] { $"anonymised:{id}", $" Anonymised:{id}" })
        {
            CommandReply reply = await _access.PostAsync(AccessControlHarness.Users, AccessControlHarness.UserBody(reserved));
            Assert.Equal((400, "external_subject_reserved"), (reply.Status, reply.Code));
        }

        Assert.Equal(200, (await ChangeAsync(id, "disable", 1, new { reason = TestPersonalData.Name("Left") })).Status);
        CommandReply erased = await ChangeAsync(id, "anonymise", 2, new { reason = TestPersonalData.Name("Asked for it") });
        Assert.True(erased.Status == 200, erased.Body);
    }

    [Fact]
    public async Task RR_51_USER_CREATE_and_USER_UPDATE_refuse_missing_and_overlong_members_with_400_and_every_code()
    {
        CommandReply empty = await _access.PostAsync(AccessControlHarness.Users, new { email = "no-at-sign" });
        string tooLong = new('x', 400);
        CommandReply longer = await _access.PostAsync(AccessControlHarness.Users, AccessControlHarness.UserBody(tooLong, TestPersonalData.Name(tooLong), $"{tooLong}@example.test"));
        (Guid id, _) = await _access.CreateUserAsync();
        CommandReply update = await ChangeAsync(id, "update", 1, new { email = "a@b@c" });

        Assert.Equal((400, 400, 400), (empty.Status, longer.Status, update.Status));
        Assert.All(["external_subject_required", "display_name_required", "email_invalid", "is_service_account_required"], code => Assert.Contains($"\"{code}\"", empty.Body, StringComparison.Ordinal));
        Assert.All(["external_subject_too_long", "display_name_too_long", "email_too_long"], code => Assert.Contains($"\"{code}\"", longer.Body, StringComparison.Ordinal));
        Assert.All(["display_name_required", "email_invalid"], code => Assert.Contains($"\"{code}\"", update.Body, StringComparison.Ordinal));
        Assert.DoesNotContain("a@b@c", update.Body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("disable")]
    [InlineData("enable")]
    [InlineData("anonymise")]
    public async Task RR_51_a_status_change_of_a_user_needs_a_reason_of_1_to_500_characters(string verb)
    {
        (Guid id, _) = await _access.CreateUserAsync();

        CommandReply missing = await ChangeAsync(id, verb, 1, new { reason = "  " });
        CommandReply tooLong = await ChangeAsync(id, verb, 1, new { reason = new string('x', 501) });

        Assert.Equal((400, "reason_required"), (missing.Status, missing.Code));
        Assert.Equal((400, "reason_too_long"), (tooLong.Status, tooLong.Code));
    }

    [Fact]
    public async Task R_API_02_D_73_USER_UPDATE_changes_the_name_and_the_email_together_and_refuses_a_stale_version()
    {
        (Guid id, _) = await _access.CreateUserAsync($"old-{TestPersonalData.Sentinel}@example.test");
        string name = TestPersonalData.Name("Renamed User");

        CommandReply updated = await ChangeAsync(id, "update", 1, new { displayName = name });
        CommandReply stale = await ChangeAsync(id, "update", 1, new { displayName = name });

        Assert.True(updated.Status == 200, updated.Body);
        Assert.Equal(("\"2\"", name), (updated.ETag, updated.Json!["displayName"]!.GetValue<string>()));
        Assert.Null(updated.Json["email"]);
        Assert.Equal((412, "version_stale"), (stale.Status, stale.Code));
        JsonNode audit = await _access.AuditAsync("USER.UPDATE", id);
        Assert.Equal(["displayName", "email", "version"], audit.AsObject().Select(member => member.Key).Order(StringComparer.Ordinal));
        await _access.AssertNowhereInPlainAsync(name);
        Assert.NotNull(await _access.EventAsync("USER_UPDATED", id));
    }

    [Fact]
    public async Task R_SEC_01_R_DOC_01_D_73_a_Disabled_user_is_refused_at_once_an_Enabled_one_is_not_and_each_change_only_leaves_its_own_status()
    {
        (Guid id, string subject) = await _access.CreateUserAsync();
        string reason = TestPersonalData.Name("Left the company");

        CommandReply enableActive = await ChangeAsync(id, "enable", 1);
        CommandReply disabled = await ChangeAsync(id, "disable", 1, new { reason });
        CommandReply refused = await _access.GetAsync(AccessControlHarness.Users, subject);
        CommandReply again = await ChangeAsync(id, "disable", 2);
        CommandReply enabled = await ChangeAsync(id, "enable", 2);
        CommandReply admitted = await _access.GetAsync(AccessControlHarness.Users, subject);

        Assert.Equal((422, "R-DOC-01", "transition_not_allowed"), (enableActive.Status, enableActive.RuleId, enableActive.Code));
        Assert.Equal((200, "Disabled"), (disabled.Status, disabled.Json!["status"]!.GetValue<string>()));
        Assert.Equal((403, "user_disabled"), (refused.Status, refused.Code));
        Assert.Equal((422, "R-DOC-01", "transition_not_allowed"), (again.Status, again.RuleId, again.Code));
        Assert.Equal((200, "Active", "\"3\""), (enabled.Status, enabled.Json!["status"]!.GetValue<string>(), enabled.ETag));
        Assert.Equal((403, "permission_missing"), (admitted.Status, admitted.Code));
        // The reason is personal data (owner, 2026-12-25): a reference in the audit event, and in no outbox event.
        Assert.NotNull((await _access.AuditAsync("USER.DISABLE", id))["reason"]!["after"]);
        await _access.AssertNowhereInPlainAsync(reason);
        Assert.Equal("Disabled", (await _access.EventAsync("USER_DISABLED", id))["status"]!.GetValue<string>());
        Assert.Equal("Active", (await _access.EventAsync("USER_ENABLED", id))["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task R_MD_03_D_66_D_73_USER_ANONYMISE_needs_a_Disabled_user_without_an_open_assignment_erases_every_value_and_closes_the_row_for_good()
    {
        string email = $"erase-{TestPersonalData.Sentinel}@example.test";
        (Guid id, string subject) = await _access.CreateUserAsync(email);
        (Guid role, _) = await _access.CreateRoleAsync();
        Guid assignment = await _access.AssignAsync(id, role, AccessControlHarness.Days(1));

        CommandReply active = await ChangeAsync(id, "anonymise", 1);
        Assert.Equal((422, "R-DOC-01", "transition_not_allowed"), (active.Status, active.RuleId, active.Code));
        Assert.Equal(200, (await ChangeAsync(id, "disable", 1)).Status);
        CommandReply held = await ChangeAsync(id, "anonymise", 2);
        Assert.Equal((422, "R-MD-03", "user_has_assignments"), (held.Status, held.RuleId, held.Code));

        CommandReply ended = await _access.PostAsync($"{AccessControlHarness.Assignments}/{assignment}/end", new { validTo = AccessControlHarness.Days(1).ToString() }, 1);
        Assert.True(ended.Status == 200, ended.Body);
        string reason = TestPersonalData.Name("Asked to be erased");
        CommandReply anonymised = await ChangeAsync(id, "anonymise", 2, new { reason });

        Assert.True(anonymised.Status == 200, anonymised.Body);
        Assert.Equal((UserStore.AnonymisedName, UserStore.AnonymisedSubject(id), "Disabled"), (anonymised.Json!["displayName"]!.GetValue<string>(), anonymised.Json["externalSubject"]!.GetValue<string>(), anonymised.Json["status"]!.GetValue<string>()));
        Assert.Null(anonymised.Json["email"]);
        Assert.Equal(1L, await _access.ScalarAsync("SELECT count(*) FROM kernel.user_account WHERE id = @id AND anonymised_at IS NOT NULL AND email IS NULL", ("id", id)));
        // Every value written before is erased; the one left is the reason of this command, written after the erasure (D-73).
        Assert.Equal(1L, await _access.ScalarAsync("SELECT count(*) FROM kernel.personal_data_value WHERE entity_type = 'User' AND entity_id = @id AND value IS NOT NULL", ("id", id)));
        Assert.Equal(reason, await _access.ScalarAsync("SELECT value FROM kernel.personal_data_value WHERE entity_type = 'User' AND entity_id = @id AND value IS NOT NULL", ("id", id)));
        Assert.Equal(0L, await _access.ScalarAsync("SELECT count(*) FROM kernel.personal_data_value WHERE entity_type = 'User' AND entity_id = @id AND value IS NULL AND erased_at IS NULL", ("id", id)));
        Assert.Equal("externalSubject,displayName,email", (await _access.AuditAsync("USER.ANONYMISE", id))["erasedFields"]!["after"]!.GetValue<string>());
        await _access.AssertNowhereInPlainAsync(email);

        foreach ((string verb, object body) in new (string, object)[] { ("update", new { displayName = TestPersonalData.Name("Back") }), ("enable", new { reason = "x" }), ("disable", new { reason = "x" }), ("anonymise", new { reason = "x" }) })
        {
            CommandReply closed = await ChangeAsync(id, verb, 3, body);
            Assert.Equal((422, "R-DOC-01", "transition_not_allowed"), (closed.Status, closed.RuleId, closed.Code));
        }

        // R-SEC-01: the old subject names nobody any more.
        CommandReply gone = await _access.GetAsync(AccessControlHarness.Users, subject);
        Assert.Equal((403, "subject_unknown"), (gone.Status, gone.Code));
    }

    [Theory]
    [InlineData("update")]
    [InlineData("disable")]
    [InlineData("enable")]
    [InlineData("anonymise")]
    public async Task R_DOC_01_D_78_no_user_command_runs_on_the_system_user_and_one_on_an_unknown_user_answers_404(string verb)
    {
        object body = verb == "update" ? new { displayName = TestPersonalData.Name("System") } : new { reason = "x" };

        CommandReply system = await ChangeAsync(WellKnownUsers.System.Value, verb, 1, body);
        CommandReply unknown = await ChangeAsync(Guid.NewGuid(), verb, 1, body);

        Assert.Equal((422, "R-DOC-01", "transition_not_allowed"), (system.Status, system.RuleId, system.Code));
        Assert.Equal((404, "user_not_found"), (unknown.Status, unknown.Code));
    }

    [Fact]
    public async Task R_API_03_USER_READ_pages_every_user_once_in_order_of_id_and_refuses_a_limit_out_of_range()
    {
        await _access.CreateUserAsync();
        await _access.CreateUserAsync();
        List<Guid> seen = [];
        string? after = null;
        do
        {
            CommandReply page = await _access.GetAsync($"{AccessControlHarness.Users}?limit=2{(after is null ? string.Empty : $"&after={after}")}");
            Assert.True(page.Status == 200, page.Body);
            JsonArray items = page.Json!["items"]!.AsArray();
            Assert.InRange(items.Count, 1, 2);
            seen.AddRange(items.Select(item => item!["id"]!.GetValue<Guid>()));
            after = page.Json["next"]?.GetValue<string>();
        }
        while (after is not null);

        Assert.Equal(await _access.Host.CountAsync("kernel.user_account", TestContext.Current.CancellationToken), seen.Count);
        Assert.Equal(seen.Distinct().Count(), seen.Count);
        Assert.Contains(WellKnownUsers.System.Value, seen);
        foreach (int limit in new[] { 0, 201 })
        {
            CommandReply refused = await _access.GetAsync($"{AccessControlHarness.Users}?limit={limit}");
            Assert.Equal((400, "limit_out_of_range"), (refused.Status, refused.Code));
        }

        // A page size is text in a query string: digits only, so neither a plus sign nor another notation of the same number.
        foreach (string text in new[] { "%2B5", "%205", "5.0", "1e1", "0x5", "abc", "99999999999", string.Empty })
        {
            CommandReply refused = await _access.GetAsync($"{AccessControlHarness.Users}?limit={text}");
            Assert.Equal((400, "request_invalid"), (refused.Status, refused.Code));
        }

        CommandReply unknown = await _access.GetAsync($"{AccessControlHarness.Users}/{Guid.NewGuid()}");
        Assert.Equal((404, "user_not_found"), (unknown.Status, unknown.Code));
    }

    [Fact]
    public async Task R_SEC_01_the_user_role_and_role_assignment_requests_are_refused_without_their_permission()
    {
        Guid id = AccessControlHarness.AdministratorId;
        foreach ((string path, object body, long? version) in new (string, object, long?)[]
        {
            (AccessControlHarness.Users, AccessControlHarness.UserBody("refused"), null),
            ($"{AccessControlHarness.Users}/{id}/update", new { displayName = "x" }, 1),
            ($"{AccessControlHarness.Users}/{id}/disable", new { reason = "x" }, 1),
            ($"{AccessControlHarness.Users}/{id}/enable", new { reason = "x" }, 1),
            ($"{AccessControlHarness.Users}/{id}/anonymise", new { reason = "x" }, 1),
            (AccessControlHarness.Roles, new { code = "REFUSED", name = "x" }, null),
            ($"{AccessControlHarness.Roles}/{Milestone1IdentityFixture.PosterRoleId}/update", new { name = "x" }, 1),
            ($"{AccessControlHarness.Roles}/{Milestone1IdentityFixture.PosterRoleId}/set-permissions", new { permissions = Array.Empty<string>() }, 1),
            (AccessControlHarness.Assignments, new { userId = id, roleId = Milestone1IdentityFixture.PosterRoleId, companyId = AccessControlHarness.Company, validFrom = AccessControlHarness.Days(1).ToString() }, null),
            ($"{AccessControlHarness.Assignments}/{await _access.ScalarAsync("SELECT min(id::text) FROM kernel.role_assignment")}/end", new { validTo = AccessControlHarness.Days(1).ToString() }, 1),
        })
        {
            CommandReply reply = await _access.PostAsync(path, body, version, TestUsers.OrganisationAdministratorSubject);
            Assert.True((reply.Status, reply.RuleId, reply.Code) == (403, "R-SEC-01", "permission_missing"), $"{path}: {reply.Body}");
        }

        foreach (string path in new[] { AccessControlHarness.Users, AccessControlHarness.Roles, AccessControlHarness.Assignments, $"{AccessControlHarness.Users}/{id}" })
        {
            CommandReply reply = await _access.GetAsync(path, TestUsers.OrganisationAdministratorSubject);
            Assert.True((reply.Status, reply.Code) == (403, "permission_missing"), $"{path}: {reply.Body}");
        }
    }
}
