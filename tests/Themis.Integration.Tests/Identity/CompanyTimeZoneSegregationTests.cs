using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Primitives;

namespace Themis.Integration.Tests.Identity;

/// <summary>
/// The conflict pair check of a COMPANY.UPDATE that changes the time zone (milestone 2 step 13, release 13-4; R-SEC-02, D-70, D-78,
/// R-TIME-01, RR-156 a), through the commands. Etc/GMT+12 is 26 hours behind Pacific/Kiritimati and 13 or 14 behind Stockholm, the
/// zone of the fixture company, so with days in the future no outcome depends on the time the test runs at. The races and the lock
/// are in <see cref="AccessControlRaceTests"/>.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class CompanyTimeZoneSegregationTests : IClassFixture<SeededDatabase>, IAsyncLifetime
{
    private const string West = "Etc/GMT+12";
    private const string East = "Pacific/Kiritimati";
    private const string Reader = "AUDIT.READ_PERSONAL_DATA";
    private const string Assigner = "ROLE_ASSIGNMENT.ASSIGN";

    private readonly PostgresFixture _server;
    private readonly SeededDatabase _db;
    private AccessControlHarness _access = null!;

    public CompanyTimeZoneSegregationTests(PostgresFixture server, SeededDatabase db)
    {
        _server = server;
        _db = db;
    }

    public async ValueTask InitializeAsync() => _access = await AccessControlHarness.StartAsync(_server, _db);

    public ValueTask DisposeAsync() => _access.DisposeAsync();

    private async Task<string> ZoneAsync(Guid company) => (string)(await _access.ScalarAsync("SELECT time_zone || ' ' || version FROM kernel.company WHERE id = @id", ("id", company)))!;

    private Task<object?> UpdateTracesAsync(Guid company) => _access.ScalarAsync(
        "SELECT (SELECT count(*) FROM kernel.audit_event WHERE entity_id = @id AND command_name = 'COMPANY.UPDATE') + (SELECT count(*) FROM kernel.outbox_event WHERE aggregate_id = @id AND event_type = 'COMPANY_UPDATED')", ("id", company));

    [Fact]
    public async Task R_SEC_02_D_70_R_TIME_01_COMPANY_UPDATE_of_the_time_zone_that_would_make_a_user_hold_an_installation_scope_pair_is_refused_and_writes_nothing()
    {
        Guid company = await _access.CreateUpdatableCompanyAsync(West);
        (Guid user, _) = await _access.CreateUserAsync();
        (Guid assigner, _) = await _access.CreateRoleAsync(Assigner);
        (Guid reader, _) = await _access.CreateRoleAsync(Reader);
        // Until day 3 in Stockholm, then from day 3 at UTC-12: one after the other.
        await _access.AssignAsync(user, assigner, to: AccessControlHarness.Days(3));
        await _access.AssignAsync(user, reader, from: AccessControlHarness.Days(3), company: company);

        CommandReply refused = await _access.UpdateCompanyAsync(company, East);

        Assert.Equal((422, "R-SEC-02", "segregation_of_duties_conflict"), (refused.Status, refused.RuleId, refused.Code));
        System.Text.Json.Nodes.JsonNode details = Assert.Single(refused.Json!["errors"]!.AsArray())!["details"]!;
        Assert.Equal((Reader, Assigner, user.ToString()), (details["permissionA"]!.GetValue<string>(), details["permissionB"]!.GetValue<string>(), details["userIds"]!.GetValue<string>()));
        Assert.Equal($"{West} 1", await ZoneAsync(company));
        Assert.Equal(0L, await UpdateTracesAsync(company));
    }

    [Fact]
    public async Task H1_2_R_SEC_02_D_80_D_87_COMPANY_UPDATE_with_the_official_spelling_of_a_time_zone_stored_in_another_letter_case_is_no_change_of_it_so_a_pair_already_held_does_not_refuse_it()
    {
        Guid company = await _access.CreateUpdatableCompanyAsync(West);
        (Guid user, _) = await _access.CreateUserAsync();
        (Guid assigner, _) = await _access.CreateRoleAsync(Assigner);
        (Guid reader, _) = await _access.CreateRoleAsync(Reader);
        await _access.AssignAsync(user, assigner);
        // Completed past the commands: every change of the zone is refused while the user holds the pair.
        await _access.PlantAssignmentAsync(user, reader, company, AccessControlHarness.Today.AddDays(-5));

        // Test data: a name in another letter case, which a command could store before D-87.
        Assert.NotEqual(West, West.ToLowerInvariant());
        await _access.ScalarAsync("UPDATE kernel.company SET time_zone = @zone WHERE id = @id", ("zone", West.ToLowerInvariant()), ("id", company));

        CommandReply sameZone = await _access.UpdateCompanyAsync(company, West);
        CommandReply anotherZone = await _access.UpdateCompanyAsync(company, East);

        Assert.True(sameZone.Status == 200, sameZone.Body);
        Assert.Equal((422, "R-SEC-02", "segregation_of_duties_conflict"), (anotherZone.Status, anotherZone.RuleId, anotherZone.Code));
        Assert.Equal($"{West} 2", await ZoneAsync(company));
    }

    [Fact]
    public async Task R_SEC_02_D_70_R_TIME_01_COMPANY_UPDATE_of_the_time_zone_is_accepted_when_the_periods_stay_apart_or_the_pair_is_of_two_companies()
    {
        Guid company = await _access.CreateUpdatableCompanyAsync(West);
        (Guid apart, _) = await _access.CreateUserAsync();
        (Guid assigner, _) = await _access.CreateRoleAsync(Assigner);
        (Guid reader, _) = await _access.CreateRoleAsync(Reader);
        await _access.AssignAsync(apart, assigner, to: AccessControlHarness.Days(3));
        await _access.AssignAsync(apart, reader, from: AccessControlHarness.Days(4), company: company);
        // Two company-scope permissions in different companies are no held pair, whatever the zones.
        (Guid twoCompanies, _) = await _access.CreateUserAsync();
        (Guid poster, _) = await _access.CreateRoleAsync("MANUAL_JOURNAL.POST");
        (Guid reopener, _) = await _access.CreateRoleAsync("FISCAL_PERIOD.REOPEN");
        await _access.AssignAsync(twoCompanies, poster);
        await _access.AssignAsync(twoCompanies, reopener, from: AccessControlHarness.Days(3), company: company);

        CommandReply moved = await _access.UpdateCompanyAsync(company, East);

        Assert.True(moved.Status == 200, moved.Body);
        Assert.Equal($"{East} 2", await ZoneAsync(company));
        Assert.Equal(2L, await UpdateTracesAsync(company));
    }

    [Fact]
    public async Task R_SEC_02_R_TIME_01_COMPANY_UPDATE_to_a_zone_in_the_west_is_refused_when_it_brings_back_an_assignment_that_ended_today_beside_the_other_half()
    {
        Guid company = await _access.CreateUpdatableCompanyAsync(East);
        (Guid user, _) = await _access.CreateUserAsync();
        (Guid assigner, _) = await _access.CreateRoleAsync(Assigner);
        (Guid reader, _) = await _access.CreateRoleAsync(Reader);
        // Ended by the date on Kiritimati; at UTC-12 that date has not come yet, at any time of day.
        BusinessDate today = BusinessDate.InZone(TimeProvider.System.GetUtcNow(), East);
        await _access.PlantAssignmentAsync(user, assigner, company, today.AddDays(-5), today);
        await _access.AssignAsync(user, reader);

        CommandReply refused = await _access.UpdateCompanyAsync(company, West);

        Assert.Equal((422, "R-SEC-02", "segregation_of_duties_conflict"), (refused.Status, refused.RuleId, refused.Code));
        Assert.Equal($"{East} 1", await ZoneAsync(company));
    }

    [Theory]
    [InlineData(false, 422)] // an assignment in the company that has not ended: the user is checked, over all assignments
    [InlineData(true, 200)] // the only one there ended long ago: the user is not checked
    public async Task R_SEC_02_COMPANY_UPDATE_of_the_time_zone_checks_the_users_with_an_assignment_there_that_has_not_ended_also_for_a_pair_they_already_hold(bool ended, int expected)
    {
        Guid company = await _access.CreateUpdatableCompanyAsync(West);
        (Guid user, _) = await _access.CreateUserAsync();
        (Guid assigner, _) = await _access.CreateRoleAsync(Assigner);
        (Guid reader, _) = await _access.CreateRoleAsync(Reader);
        (Guid harmless, _) = await _access.CreateRoleAsync("ITEM.READ");
        BusinessDate start = AccessControlHarness.Days(-30);
        await _access.PlantAssignmentAsync(user, harmless, company, start, ended ? AccessControlHarness.Days(-10) : null);
        await _access.PlantAssignmentAsync(user, assigner, AccessControlHarness.Company, start);
        await _access.PlantAssignmentAsync(user, reader, AccessControlHarness.Company, start);

        CommandReply reply = await _access.UpdateCompanyAsync(company, East);

        Assert.True(reply.Status == expected, reply.Body);
        Assert.Equal(expected == 422 ? "R-SEC-02" : null, reply.RuleId);
        // Without a change of the zone nothing is checked.
        Assert.Equal(200, (await _access.UpdateCompanyAsync(company, legalName: TestPersonalData.Name($"Renamed {company}"))).Status);
    }

    // ---- the gaps of the review of pull request 126 (Note 3) -------------------------------------------------------------------

    [Fact]
    public async Task R_SEC_02_R_API_01_R_TIME_01_a_refused_COMPANY_UPDATE_of_the_time_zone_and_the_legal_name_changes_neither_the_company_nor_its_party_and_its_key_replays_the_refusal()
    {
        Guid company = await _access.CreateUpdatableCompanyAsync(West);
        (Guid user, _) = await _access.CreateUserAsync();
        (Guid assigner, _) = await _access.CreateRoleAsync(Assigner);
        (Guid reader, _) = await _access.CreateRoleAsync(Reader);
        Guid own = await _access.AssignAsync(user, assigner, to: AccessControlHarness.Days(3));
        await _access.AssignAsync(user, reader, from: AccessControlHarness.Days(3), company: company);
        string name = TestPersonalData.Name("Renamed and moved");
        string key = AccessControlHarness.Unique("zone-name");
        const string row = "SELECT concat_ws('|', c.time_zone, c.version, c.legal_name, p.version, p.name) FROM kernel.company c JOIN kernel.party p ON p.id = c.party_id WHERE c.id = @id";
        const string traces = "SELECT (SELECT count(*) FROM kernel.audit_event WHERE command_name = 'COMPANY.UPDATE' AND entity_id IN (c.id, c.party_id)) + " +
            "(SELECT count(*) FROM kernel.outbox_event WHERE event_type IN ('COMPANY_UPDATED', 'PARTY_UPDATED') AND aggregate_id IN (c.id, c.party_id)) FROM kernel.company c WHERE c.id = @id";
        object? before = await _access.ScalarAsync(row, ("id", company));

        CommandReply refused = await _access.UpdateCompanyAsync(company, East, name, key: key);
        CommandReply replayed = await _access.UpdateCompanyAsync(company, East, name, key: key);

        Assert.Equal((422, "R-SEC-02", "segregation_of_duties_conflict", false), (refused.Status, refused.RuleId, refused.Code, refused.Replayed));
        Assert.Equal((422, true, refused.Body), (replayed.Status, replayed.Replayed, replayed.Body));
        Assert.Equal(before, await _access.ScalarAsync(row, ("id", company)));
        Assert.Equal(0L, await _access.ScalarAsync(traces, ("id", company)));

        // The same change with a new key goes through once the user no longer holds both halves, and then writes the four traces.
        Assert.Equal(200, (await _access.PostAsync($"{AccessControlHarness.Assignments}/{own}/end", new { validTo = AccessControlHarness.Today.ToString() }, 1)).Status);
        CommandReply accepted = await _access.UpdateCompanyAsync(company, East, name);
        Assert.True(accepted.Status == 200, accepted.Body);
        Assert.Equal($"{East}|2|{name}|2|{name}", await _access.ScalarAsync(row, ("id", company)));
        Assert.Equal(4L, await _access.ScalarAsync(traces, ("id", company)));
    }

    [Fact]
    public async Task R_SEC_02_R_TIME_01_COMPANY_UPDATE_to_a_zone_in_the_west_is_refused_when_a_later_end_there_overlaps_an_assignment_in_the_future()
    {
        Guid company = await _access.CreateUpdatableCompanyAsync(East);
        (Guid user, _) = await _access.CreateUserAsync();
        (Guid assigner, _) = await _access.CreateRoleAsync(Assigner);
        (Guid reader, _) = await _access.CreateRoleAsync(Reader);
        await _access.AssignAsync(user, assigner, from: AccessControlHarness.Days(1), to: AccessControlHarness.Days(5), company: company);
        await _access.AssignAsync(user, reader, from: AccessControlHarness.Days(5));

        CommandReply refused = await _access.UpdateCompanyAsync(company, West);

        Assert.Equal((422, "R-SEC-02", "segregation_of_duties_conflict"), (refused.Status, refused.RuleId, refused.Code));
        Assert.Equal($"{East} 1", await ZoneAsync(company));
        Assert.Equal(0L, await UpdateTracesAsync(company));
    }

    [Fact]
    public async Task R_SEC_02_D_70_COMPANY_UPDATE_of_the_time_zone_finds_the_other_half_in_a_third_company_and_does_not_check_a_holder_without_an_assignment_in_the_company()
    {
        Guid company = await _access.CreateUpdatableCompanyAsync(West);
        Guid quiet = await _access.CreateUpdatableCompanyAsync(West);
        Guid third = await _access.CreateCompanyAsync("Asia/Tokyo");
        (Guid user, _) = await _access.CreateUserAsync();
        (Guid assigner, _) = await _access.CreateRoleAsync(Assigner);
        (Guid reader, _) = await _access.CreateRoleAsync(Reader);
        await _access.AssignAsync(user, assigner, from: AccessControlHarness.Days(1), to: AccessControlHarness.Days(3), company: third);
        await _access.AssignAsync(user, reader, from: AccessControlHarness.Days(3), company: company);
        // Holds the pair already, in two other companies.
        (Guid elsewhere, _) = await _access.CreateUserAsync();
        await _access.PlantAssignmentAsync(elsewhere, assigner, third, AccessControlHarness.Days(-30));
        await _access.PlantAssignmentAsync(elsewhere, reader, AccessControlHarness.Company, AccessControlHarness.Days(-30));

        CommandReply refused = await _access.UpdateCompanyAsync(company, East);
        CommandReply moved = await _access.UpdateCompanyAsync(quiet, East);

        Assert.Equal((422, "R-SEC-02", "segregation_of_duties_conflict"), (refused.Status, refused.RuleId, refused.Code));
        Assert.Equal(user.ToString(), refused.Json!["errors"]![0]!["details"]!["userIds"]!.GetValue<string>());
        Assert.True(moved.Status == 200, moved.Body);
        Assert.Equal(($"{West} 1", $"{East} 2"), (await ZoneAsync(company), await ZoneAsync(quiet)));
    }

    [Fact]
    public async Task R_API_02_COMPANY_UPDATE_of_the_time_zone_on_a_stale_version_answers_412_also_when_it_would_complete_a_pair()
    {
        Guid company = await _access.CreateUpdatableCompanyAsync(West);
        (Guid user, _) = await _access.CreateUserAsync();
        (Guid assigner, _) = await _access.CreateRoleAsync(Assigner);
        (Guid reader, _) = await _access.CreateRoleAsync(Reader);
        await _access.AssignAsync(user, assigner, to: AccessControlHarness.Days(3));
        await _access.AssignAsync(user, reader, from: AccessControlHarness.Days(3), company: company);
        Assert.Equal(200, (await _access.UpdateCompanyAsync(company, legalName: TestPersonalData.Name("Renamed first"))).Status);

        CommandReply stale = await _access.UpdateCompanyAsync(company, East, version: 1);

        Assert.Equal((412, "R-API-02", "version_stale"), (stale.Status, stale.RuleId, stale.Code));
        Assert.Equal($"{West} 2", await ZoneAsync(company));
    }
}
