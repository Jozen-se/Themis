using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Persistence;

namespace Themis.Integration.Tests.Identity;

/// <summary>
/// The operator tool end to end (milestone 2 step 13, P13-1 to P13-3 and P13-7; D-78): Themis.Operator run in process against
/// databases the migrator set up without the fixture, and the API's answers before the bootstrap and while suspended.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class OperatorToolTests : IAsyncLifetime
{
    private const string Operator = "Test Operator";
    private const string AdministratorSubject = "first-administrator";

    private static readonly string LegalName = TestPersonalData.Name("Bootstrap Bolts AB");
    private static readonly string OrganisationNumber = TestPersonalData.OrganisationNumber("556000-1313");
    private static readonly string AdministratorName = TestPersonalData.Name("First Administrator");
    private static readonly string AdministratorEmail = $"first-{TestPersonalData.Sentinel}@example.test";

    private readonly PostgresFixture _server;
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"themis-bootstrap-{Guid.NewGuid():N}.json");
    private string _database = string.Empty;

    public OperatorToolTests(PostgresFixture server)
    {
        _server = server;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _database = await _server.CreateEmptyDatabaseAsync(Ct);
        Assert.Equal(0, await Themis.Migrator.Program.RunAsync(["--connection", As("themis_migrator")], PostgresFixture.MigratorEnvironment));
    }

    public async ValueTask DisposeAsync()
    {
        File.Delete(_file);
        await _server.DropDatabaseAsync(_database, CancellationToken.None);
    }

    [Fact]
    public async Task D_78_D_64_R_AUD_01_BOOTSTRAP_sets_an_empty_installation_up_in_one_transaction_with_the_system_user_as_actor_and_names_the_operator_and_the_reason()
    {
        (int exitCode, string output, string error) = await BootstrapAsync(BootstrapFile());

        Assert.True(exitCode == 0, error);
        Assert.Equal(string.Empty, error);
        JsonNode result = JsonNode.Parse(output)!;
        Guid company = result["companyId"]!.GetValue<Guid>();
        Guid administrator = result["administratorUserId"]!.GetValue<Guid>();
        Assert.Equal("TEST-1|Test installation|Active|sv-SE", await ScalarAsync("SELECT concat_ws('|', code, name, status, default_locale) FROM kernel.installation"));
        Assert.Equal("BAS|Test chart", await ScalarAsync("SELECT concat_ws('|', code, name) FROM kernel.chart_of_accounts"));
        // D-64: the company gets a party of its own, numbered from the PARTY series, in the installation's default locale.
        Assert.Equal($"C1|{LegalName}|P-000001|{LegalName}|sv-SE", await ScalarAsync("SELECT concat_ws('|', c.code, c.legal_name, p.party_number, p.name, p.language) FROM kernel.company c JOIN kernel.party p ON p.id = c.party_id"));
        Assert.Equal($"{AdministratorSubject}|{AdministratorName}|Active|false", await ScalarAsync("SELECT concat_ws('|', external_subject, display_name, status, is_service_account::text) FROM kernel.user_account WHERE id = @id", ("id", administrator)));
        Assert.Equal(
            "CHART_OF_ACCOUNTS:CHART_OWNER,ITEM:ITEM_OWNER,ORGANISATION:ORGANISATION_OWNER,PARTY:PARTY_OWNER,POSTING_PROFILE:POSTING_PROFILE_OWNER",
            await ScalarAsync("SELECT string_agg(d.code || ':' || r.code, ',' ORDER BY d.code COLLATE \"C\") FROM kernel.master_data_domain d JOIN kernel.role r ON r.id = d.owner_role_id AND NOT r.is_system"));
        Assert.Equal(6L, await ScalarAsync("SELECT count(*) FROM kernel.role"));
        Assert.Equal(1L, await ScalarAsync(
            "SELECT count(*) FROM kernel.role_assignment a JOIN kernel.role r ON r.id = a.role_id AND r.is_system AND r.code = 'ACCESS_ADMINISTRATOR' WHERE a.user_id = @user AND a.company_id = @company AND a.site_id IS NULL AND a.valid_to IS NULL AND a.valid_from = @today",
            ("user", administrator), ("company", company), ("today", DateOnly.Parse(AccessControlHarness.Today.ToString(), System.Globalization.CultureInfo.InvariantCulture))));

        // R-AUD-01: one command id, the system user, one audit event and one outbox event per row; who and why on the installation's.
        Assert.Equal("ChartOfAccounts:1,Company:1,Installation:1,MasterDataDomain:5,Party:1,Role:5,RoleAssignment:1,User:1",
            await ScalarAsync("SELECT string_agg(entity_type || ':' || n, ',' ORDER BY entity_type COLLATE \"C\") FROM (SELECT entity_type, count(*) n FROM kernel.audit_event WHERE command_name = 'INSTALLATION.BOOTSTRAP' GROUP BY entity_type) t"));
        Assert.Equal(1L, await ScalarAsync("SELECT count(DISTINCT (command_id, user_id)) FROM kernel.audit_event WHERE command_name = 'INSTALLATION.BOOTSTRAP' AND user_id = @system", ("system", WellKnownUsers.System.Value)));
        Assert.Equal("CHART_OF_ACCOUNTS_CREATED:1,COMPANY_CREATED:1,INSTALLATION_CREATED:1,MASTER_DATA_DOMAIN_CREATED:5,PARTY_CREATED:1,ROLE_ASSIGNMENT_ASSIGNED:1,ROLE_CREATED:5,USER_CREATED:1",
            await ScalarAsync("SELECT string_agg(event_type || ':' || n, ',' ORDER BY event_type COLLATE \"C\") FROM (SELECT event_type, count(*) n FROM kernel.outbox_event GROUP BY event_type) t"));
        Assert.Equal($"{Operator}|Set up the test", await ScalarAsync("SELECT concat_ws('|', changes->'operatorName'->>'after', changes->'reason'->>'after') FROM kernel.audit_event WHERE entity_type = 'Installation'"));
        Assert.Equal($"{Operator}|Set up the test", await ScalarAsync("SELECT concat_ws('|', payload->>'operatorName', payload->>'reason') FROM kernel.outbox_event WHERE event_type = 'INSTALLATION_CREATED'"));
        // RR-158: the subject carries no sentinel, so it is looked at by name: a reference in the audit event to the value kept apart, and in no plain text.
        string change = (string)(await ScalarAsync("SELECT changes->'externalSubject'->>'after' FROM kernel.audit_event WHERE entity_type = 'User' AND entity_id = @id", ("id", administrator)))!;
        KeyValuePair<string, JsonNode?> reference = Assert.Single(JsonNode.Parse(change)!.AsObject());
        Assert.Equal(("ref", AdministratorSubject), (reference.Key, await ScalarAsync("SELECT value FROM kernel.personal_data_value WHERE id = @id", ("id", reference.Value!.GetValue<Guid>()))));
        Assert.Equal(0L, await ScalarAsync("SELECT (SELECT count(*) FROM kernel.audit_event WHERE changes::text LIKE @needle) + (SELECT count(*) FROM kernel.outbox_event WHERE payload::text LIKE @needle)", ("needle", $"%{AdministratorSubject}%")));
        // D-66, D-73: the company's, the party's and the administrator's values are references in the audit trail and in no event.
        Assert.Equal(0L, await ScalarAsync("SELECT (SELECT count(*) FROM kernel.audit_event WHERE changes::text LIKE @needle) + (SELECT count(*) FROM kernel.outbox_event WHERE payload::text LIKE @needle)", ("needle", $"%{TestPersonalData.Sentinel}%")));
    }

    [Fact]
    public async Task R_SEC_01_D_78_the_API_answers_503_before_the_bootstrap_and_the_first_administrator_then_sets_the_access_up_alone()
    {
        await using PipelineTestHost host = await HostAsync();
        CommandReply early = await host.PostAsync(AccessControlHarness.Users, AccessControlHarness.UserBody("early"), "boot-key", subject: AdministratorSubject, cancellationToken: Ct);
        Assert.Equal((503, "installation_not_bootstrapped"), (early.Status, early.Code));
        Assert.Null(early.RuleId);
        Assert.Equal(0L, await ScalarAsync("SELECT count(*) FROM kernel.idempotency_record"));
        // Queries are not checked; this one is refused because its subject has no user row yet.
        CommandReply query = await host.GetAsync(AccessControlHarness.Users, AdministratorSubject, cancellationToken: Ct);
        Assert.Equal((403, "subject_unknown"), (query.Status, query.Code));

        (_, string output, _) = await BootstrapAsync(BootstrapFile());
        JsonNode result = JsonNode.Parse(output)!;

        CommandReply user = await host.PostAsync(AccessControlHarness.Users, AccessControlHarness.UserBody("early"), "boot-key", subject: AdministratorSubject, cancellationToken: Ct);
        Assert.True(user.Status == 200, user.Body);
        Guid owner = (Guid)(await ScalarAsync("SELECT id FROM kernel.role WHERE code = 'PARTY_OWNER'"))!;
        CommandReply assigned = await host.PostAsync(AccessControlHarness.Assignments,
            new { userId = AccessControlHarness.Id(user), roleId = owner, companyId = result["companyId"]!.GetValue<Guid>(), validFrom = AccessControlHarness.Today.ToString() }, "boot-assign", subject: AdministratorSubject, cancellationToken: Ct);
        Assert.True(assigned.Status == 200, assigned.Body);
        CommandReply party = await host.PostAsync(Organisation.PartyBodies.Parties, Organisation.PartyBodies.Create(TestPersonalData.Name("First customer")), "boot-party", subject: "early", cancellationToken: Ct);
        Assert.True(party.Status == 200, party.Body);
    }

    [Fact]
    public async Task R_MD_05_D_78_a_second_BOOTSTRAP_is_refused_with_installation_exists_and_changes_nothing()
    {
        Assert.Equal(0, (await BootstrapAsync(BootstrapFile())).ExitCode);
        JsonObject second = BootstrapFile();
        second["installation"]!["code"] = "OTHER";
        second["administrator"]!["externalSubject"] = "someone-else";

        (int exitCode, string output, string error) = await BootstrapAsync(second);

        Assert.Equal((4, string.Empty), (exitCode, output));
        JsonNode problem = JsonNode.Parse(error)!;
        Assert.Equal((422, "R-MD-05", "installation_exists"), (problem["status"]!.GetValue<int>(), problem["ruleId"]!.GetValue<string>(), problem["code"]!.GetValue<string>()));
        Assert.Equal(1L, await ScalarAsync("SELECT count(*) FROM kernel.installation WHERE code = 'TEST-1'"));
        Assert.Equal(0L, await ScalarAsync("SELECT count(*) FROM kernel.user_account WHERE external_subject = 'someone-else'"));
    }

    [Fact]
    public async Task R_MD_05_D_78_BOOTSTRAP_is_refused_on_a_database_that_holds_the_development_fixture()
    {
        await File.WriteAllTextAsync(_file, BootstrapFile().ToJsonString(), Ct);
        using StringWriter output = new();
        using StringWriter error = new();

        int exitCode = await Themis.Operator.Program.RunAsync(["bootstrap", _file, "--operator-name", Operator, "--reason", "x"], _server.ConnectionStringFor("themis_app"), output, error, Ct);

        Assert.Equal((4, "installation_exists"), (exitCode, JsonNode.Parse(error.ToString())!["code"]!.GetValue<string>()));
    }

    [Fact]
    public async Task R_LED_08_RR_45_D_78_of_two_BOOTSTRAP_at_the_same_time_one_is_refused_with_installation_exists()
    {
        await File.WriteAllTextAsync(_file, BootstrapFile().ToJsonString(), Ct);

        (int ExitCode, string Output, string Error)[] runs = await Task.WhenAll(
            RunAsync("bootstrap", _file, "--operator-name", Operator, "--reason", "One"), RunAsync("bootstrap", _file, "--operator-name", Operator, "--reason", "Two"));

        Assert.Equal([0, 4], runs.Select(run => run.ExitCode).Order());
        Assert.Equal("installation_exists", JsonNode.Parse(runs.Single(run => run.ExitCode == 4).Error)!["code"]!.GetValue<string>());
        Assert.Equal(1L, await ScalarAsync("SELECT count(*) FROM kernel.installation"));
    }

    [Fact]
    public async Task R_MD_05_D_78_the_database_itself_holds_at_most_one_installation_row()
    {
        Assert.Equal(0, (await BootstrapAsync(BootstrapFile())).ExitCode);

        PostgresException refused = await Assert.ThrowsAsync<PostgresException>(() => ScalarAsync(
            "INSERT INTO kernel.installation (id, code, name, status, default_locale, created_at, created_by, updated_at, updated_by) SELECT gen_random_uuid(), 'SECOND', name, status, default_locale, now(), created_by, now(), created_by FROM kernel.installation"));

        Assert.Equal(("23505", "ux_installation_single"), (refused.SqlState, refused.ConstraintName));
    }

    [Fact]
    public async Task RR_51_D_78_BOOTSTRAP_names_every_missing_part_and_every_invalid_member_by_its_path_in_the_file_and_writes_nothing()
    {
        (int empty, _, string emptyError) = await RunWithFileAsync([], "--operator-name", " ");
        Assert.Equal(4, empty);
        AssertCodes(emptyError, "operator_name_required", "reason_required", "installation_required", "chart_of_accounts_required", "company_required", "administrator_required");

        string tooLong = new('x', 600);
        JsonObject invalid = BootstrapFile();
        invalid["installation"] = new JsonObject { ["defaultLocale"] = new string('x', 36) };
        invalid["chartOfAccounts"]!["code"] = "OTHER";
        invalid["company"]!["legalName"] = null;
        invalid["administrator"]!["email"] = "no-at-sign";
        invalid["administrator"]!["externalSubject"] = "anonymised:someone";
        (int refused, _, string error) = await RunWithFileAsync(invalid, "--operator-name", tooLong, "--reason", tooLong);
        Assert.Equal(4, refused);
        AssertCodes(error, "operator_name_too_long", "reason_too_long", "code_required", "name_required", "default_locale_too_long", "chart_of_accounts_code_mismatch", "legal_name_required", "email_invalid", "external_subject_reserved");
        Assert.All(["installation.code", "company.legalName", "company.chartOfAccountsCode", "administrator.email"], path => Assert.Contains($"\"{path}\"", error, StringComparison.Ordinal));

        JsonObject noLocale = BootstrapFile();
        noLocale["installation"]!.AsObject().Remove("defaultLocale");
        noLocale["installation"]!["name"] = tooLong;
        (_, _, string localeError) = await RunWithFileAsync(noLocale, "--operator-name", Operator, "--reason", "x");
        AssertCodes(localeError, "default_locale_required", "name_too_long");

        Assert.Equal(0L, await ScalarAsync("SELECT (SELECT count(*) FROM kernel.installation) + (SELECT count(*) FROM kernel.company) + (SELECT count(*) FROM kernel.idempotency_record)"));
    }

    [Fact]
    public async Task R_API_03_D_78_a_BOOTSTRAP_whose_administrator_is_refused_after_the_company_was_written_leaves_nothing_behind()
    {
        JsonObject file = BootstrapFile();
        file["administrator"]!["externalSubject"] = WellKnownUsers.SystemSubject;

        (int exitCode, _, string error) = await BootstrapAsync(file);

        Assert.Equal(4, exitCode);
        Assert.Equal("user_subject_taken", JsonNode.Parse(error)!["code"]!.GetValue<string>());
        Assert.Equal(0L, await ScalarAsync("SELECT (SELECT count(*) FROM kernel.installation) + (SELECT count(*) FROM kernel.company) + (SELECT count(*) FROM kernel.party) + (SELECT count(*) FROM kernel.outbox_event)"));
        Assert.Equal(0, (await BootstrapAsync(BootstrapFile())).ExitCode);
    }

    [Fact]
    public async Task D_78_R_DOC_01_a_suspended_installation_answers_every_command_503_before_it_reads_the_user_or_a_stored_result_keeps_its_queries_and_works_again_after_RESUME()
    {
        Assert.Equal(0, (await BootstrapAsync(BootstrapFile())).ExitCode);
        await using PipelineTestHost host = await HostAsync();
        Task<CommandReply> Create(string subject, string key, string? token = null) =>
            host.PostAsync(AccessControlHarness.Users, AccessControlHarness.UserBody("suspended-user"), key, subject: subject, token: token, cancellationToken: Ct);
        Assert.Equal(200, (await Create(AdministratorSubject, "stored")).Status);

        (int suspended, string view, string suspendError) = await RunAsync("suspend", "--operator-name", Operator, "--reason", "Maintenance");
        Assert.True(suspended == 0, suspendError);
        Assert.Equal("Suspended", JsonNode.Parse(view)!["status"]!.GetValue<string>());

        // A known user with a new key, the stored key, and a subject without a user row all get the same answer, and none is stored.
        foreach (CommandReply reply in new[] { await Create(AdministratorSubject, "new"), await Create(AdministratorSubject, "stored"), await Create("nobody", "nobody") })
        {
            Assert.Equal((503, "installation_suspended", false), (reply.Status, reply.Code, reply.Replayed));
            Assert.Null(reply.RuleId);
        }

        Assert.Equal(0L, await ScalarAsync("SELECT count(*) FROM kernel.idempotency_record WHERE key IN ('new', 'nobody')"));
        Assert.Equal(401, (await host.PostAnonymousAsync(AccessControlHarness.Users, AccessControlHarness.UserBody("x"), "anonymous", Ct)).Status);
        Assert.Equal(200, (await host.GetAsync(AccessControlHarness.Users, AdministratorSubject, cancellationToken: Ct)).Status);
        // ROLE_ASSIGNMENT.RECOVER is an operator command, but not one of the two that run while suspended.
        (int recover, _, string recoverError) = await RunAsync("grant-access-administrator", AdministratorSubject, "C1", "--operator-name", Operator, "--reason", "x");
        Assert.Equal((4, "installation_suspended"), (recover, JsonNode.Parse(recoverError)!["code"]!.GetValue<string>()));
        await AssertRefusedTransitionAsync("suspend");

        Assert.Equal(0, (await RunAsync("resume", "--operator-name", Operator, "--reason", "Done")).ExitCode);
        CommandReply replayed = await Create(AdministratorSubject, "stored");
        Assert.Equal((200, true), (replayed.Status, replayed.Replayed));
        await AssertRefusedTransitionAsync("resume");
        Assert.Equal("Active:3", await ScalarAsync("SELECT status || ':' || version FROM kernel.installation"));
        Assert.Equal("INSTALLATION_CREATED:Set up the test,INSTALLATION_RESUMED:Done,INSTALLATION_SUSPENDED:Maintenance",
            await ScalarAsync("SELECT string_agg(event_type || ':' || (payload->>'reason'), ',' ORDER BY event_type COLLATE \"C\") FROM kernel.outbox_event WHERE aggregate_type = 'INSTALLATION'"));
        Assert.Equal(2L, await ScalarAsync("SELECT count(*) FROM kernel.audit_event WHERE entity_type = 'Installation' AND command_name IN ('INSTALLATION.SUSPEND', 'INSTALLATION.RESUME') AND user_id = @system AND changes->'operatorName'->>'after' = @operator", ("system", WellKnownUsers.System.Value), ("operator", Operator)));
    }

    [Fact]
    public async Task D_78_SUSPEND_RESUME_and_RECOVER_answer_503_before_the_bootstrap()
    {
        foreach (string[] arguments in new string[][] { ["suspend"], ["resume"], ["grant-access-administrator", "someone", "C1"] })
        {
            (int exitCode, _, string error) = await RunAsync([.. arguments, "--operator-name", Operator, "--reason", "x"]);
            JsonNode problem = JsonNode.Parse(error)!;
            Assert.Equal((4, 503, "installation_not_bootstrapped"), (exitCode, problem["status"]!.GetValue<int>(), problem["code"]!.GetValue<string>()));
        }
    }

    [Fact]
    public async Task R_SEC_01_R_SEC_02_D_78_RECOVER_gives_ACCESS_ADMINISTRATOR_back_with_the_checks_of_ASSIGN_when_nobody_can_assign_roles()
    {
        Assert.Equal(0, (await BootstrapAsync(BootstrapFile())).ExitCode);
        await using PipelineTestHost host = await HostAsync();
        Guid user = AccessControlHarness.Id(await host.PostAsync(AccessControlHarness.Users, AccessControlHarness.UserBody("rescuer"), "rescuer", subject: AdministratorSubject, cancellationToken: Ct));
        // The only administrator ends the assignment of their own; from now on nobody can assign a role.
        Guid own = (Guid)(await ScalarAsync("SELECT id FROM kernel.role_assignment"))!;
        Assert.Equal(200, (await host.PostAsync($"{AccessControlHarness.Assignments}/{own}/end", new { validTo = AccessControlHarness.Today.ToString() }, "end-own", ifMatch: "\"1\"", subject: AdministratorSubject, cancellationToken: Ct)).Status);
        Assert.Equal(403, (await host.GetAsync(AccessControlHarness.Users, AdministratorSubject, cancellationToken: Ct)).Status);

        Task<(int, string, string)> Recover(string subject, string company) => RunAsync("grant-access-administrator", subject, company, "--operator-name", Operator, "--reason", "Locked out");
        foreach ((string subject, string company, string code) in new[] { ("no-such-user", "C1", "user_unknown"), ("rescuer", "NONE", "company_unknown"), (" ", "C1", "external_subject_required"), (WellKnownUsers.SystemSubject, "C1", "user_not_active") })
        {
            (int refused, _, string refusal) = await Recover(subject, company);
            Assert.Equal((4, code), (refused, JsonNode.Parse(refusal)!["code"]!.GetValue<string>()));
        }

        (int exitCode, string output, string error) = await Recover("rescuer", "C1");

        Assert.True(exitCode == 0, error);
        JsonNode assignment = JsonNode.Parse(output)!;
        Assert.Equal((user, WellKnownUsers.System.Value, AccessControlHarness.Today.ToString()), (assignment["userId"]!.GetValue<Guid>(), assignment["assignedBy"]!.GetValue<Guid>(), assignment["validFrom"]!.GetValue<string>()));
        Assert.Equal(200, (await host.GetAsync(AccessControlHarness.Users, "rescuer", cancellationToken: Ct)).Status);
        Assert.Equal($"{Operator}|Locked out", await ScalarAsync("SELECT concat_ws('|', changes->'operatorName'->>'after', changes->'reason'->>'after') FROM kernel.audit_event WHERE command_name = 'ROLE_ASSIGNMENT.RECOVER'"));
        Assert.Equal($"{Operator}|Locked out", await ScalarAsync("SELECT concat_ws('|', payload->>'operatorName', payload->>'reason') FROM kernel.outbox_event WHERE aggregate_id = @id", ("id", assignment["id"]!.GetValue<Guid>())));
    }

    [Fact]
    public async Task R_SEC_02_D_78_RECOVER_is_refused_for_a_user_who_may_read_personal_data_and_assigns_nothing()
    {
        Assert.Equal(0, (await BootstrapAsync(BootstrapFile())).ExitCode);
        await using PipelineTestHost host = await HostAsync();
        async Task<Guid> PostedAsync(string path, object body, string key, string? version = null)
        {
            CommandReply reply = await host.PostAsync(path, body, key, ifMatch: version, subject: AdministratorSubject, cancellationToken: Ct);
            Assert.True(reply.Status == 200, reply.Body);
            return AccessControlHarness.Id(reply);
        }

        Guid user = await PostedAsync(AccessControlHarness.Users, AccessControlHarness.UserBody("auditor"), "sod-user");
        Guid role = await PostedAsync(AccessControlHarness.Roles, new { code = "AUDITOR", name = "Auditor" }, "sod-role");
        await PostedAsync($"{AccessControlHarness.Roles}/{role}/set-permissions", new { permissions = new List<string> { "AUDIT.READ_PERSONAL_DATA" } }, "sod-permissions", "\"1\"");
        Guid company = (Guid)(await ScalarAsync("SELECT id FROM kernel.company"))!;
        await PostedAsync(AccessControlHarness.Assignments, new { userId = user, roleId = role, companyId = company, validFrom = AccessControlHarness.Today.ToString() }, "sod-assign");

        (int exitCode, string output, string error) = await RunAsync("grant-access-administrator", "auditor", "C1", "--operator-name", Operator, "--reason", "Locked out");

        Assert.Equal((4, string.Empty), (exitCode, output));
        JsonNode problem = JsonNode.Parse(error)!;
        Assert.Equal((422, "R-SEC-02", "segregation_of_duties_conflict"), (problem["status"]!.GetValue<int>(), problem["ruleId"]!.GetValue<string>(), problem["code"]!.GetValue<string>()));
        Assert.Equal(1L, await ScalarAsync("SELECT count(*) FROM kernel.role_assignment WHERE user_id = @user", ("user", user)));
        Assert.Equal(0L, await ScalarAsync("SELECT count(*) FROM kernel.audit_event WHERE command_name = 'ROLE_ASSIGNMENT.RECOVER'"));
    }

    [Fact]
    public async Task D_78_D_41_a_wrong_command_line_file_or_connection_has_its_own_exit_code_and_prints_no_connection_string()
    {
        string[] signed = ["--operator-name", Operator, "--reason", "x"];
        foreach (string[] arguments in new string[][] { [], ["suspend", "extra", .. signed], ["bootstrap", .. signed], ["migrate", .. signed], ["suspend", "--operator-name"], ["suspend", "--force", .. signed], ["suspend", "--reason", "a", .. signed] })
        {
            (int usage, _, string text) = await RunAsync(arguments);
            Assert.Equal(1, usage);
            Assert.StartsWith("Usage:", text, StringComparison.Ordinal);
        }

        using StringWriter discard = new();
        Assert.Equal(1, await Themis.Operator.Program.RunAsync(["suspend", .. signed], " ", discard, discard, Ct));
        using StringWriter refused = new();
        Assert.Equal(2, await Themis.Operator.Program.RunAsync(["suspend", .. signed], As("themis_migrator"), discard, refused, Ct));
        Assert.Contains("themis_app", refused.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Password", refused.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(3, await Themis.Operator.Program.RunAsync(["suspend", .. signed], "Host=127.0.0.1;Port=1;Database=themis;Username=themis_app;Password=unused;Timeout=2", discard, discard, Ct));

        Assert.Equal(1, (await RunAsync(["bootstrap", _file + ".missing", .. signed])).ExitCode);
        // A company code that is no code is refused as the API refuses such a member: it cannot be read.
        Assert.Equal(1, (await RunAsync(["grant-access-administrator", AdministratorSubject, " ", .. signed])).ExitCode);
        await File.WriteAllTextAsync(_file, "{ \"installation\": ", Ct);
        Assert.Equal(1, (await RunAsync(["bootstrap", _file, .. signed])).ExitCode);
        // H1-3 (D-80): a value that is none of the allowed ones is refused with the field's name and those values.
        JsonObject rounding = BootstrapFile();
        rounding["company"]!["roundingMode"] = "Down";
        (int malformed, _, string malformedError) = await BootstrapAsync(rounding);
        Assert.Equal(1, malformed);
        Assert.Contains("'company.roundingMode' is one of HalfAwayFromZero, HalfEven, sent as that name (D-77).", malformedError, StringComparison.Ordinal);
        JsonObject named = BootstrapFile();
        named["operatorName"] = "From the file";
        (int inFile, _, string inFileError) = await BootstrapAsync(named);
        Assert.Equal(1, inFile);
        Assert.Contains("operatorName", inFileError, StringComparison.Ordinal);
        Assert.Equal(0L, await ScalarAsync("SELECT count(*) FROM kernel.installation"));
    }

    [Fact]
    public async Task R_MD_05_D_78_the_migration_stops_on_a_database_with_two_installation_rows()
    {
        string database = await _server.CreateEmptyDatabaseAsync(Ct);
        try
        {
            string migrator = As("themis_migrator", database);
            await KernelMigrations.ApplyUpToAsync(migrator, "20261225173634_DatabaseHardening", Ct);
            await using (NpgsqlConnection connection = await PostgresFixture.OpenAsync(migrator, Ct))
            {
                await using NpgsqlCommand plant = new(
                    $"INSERT INTO kernel.installation (id, code, name, status, default_locale, created_at, created_by, updated_at, updated_by) SELECT gen_random_uuid(), code, code, 'Active', 'sv-SE', now(), '{WellKnownUsers.System.Value}', now(), '{WellKnownUsers.System.Value}' FROM (VALUES ('ONE'), ('TWO')) v(code)", connection);
                await plant.ExecuteNonQueryAsync(Ct);
            }

            Assert.Equal(8, await Themis.Migrator.Program.RunAsync(["--connection", migrator], PostgresFixture.MigratorEnvironment));
        }
        finally
        {
            await _server.DropDatabaseAsync(database, CancellationToken.None);
        }
    }

    // ---- helpers --------------------------------------------------------------------------------------------------

    private static JsonObject BootstrapFile() => new()
    {
        ["installation"] = new JsonObject { ["code"] = "TEST-1", ["name"] = "Test installation", ["defaultLocale"] = "sv-SE" },
        ["chartOfAccounts"] = new JsonObject { ["code"] = "BAS", ["name"] = "Test chart" },
        ["company"] = new JsonObject
        {
            ["code"] = "C1",
            ["legalName"] = LegalName,
            ["organisationNumber"] = OrganisationNumber,
            ["countryCode"] = "SE",
            ["baseCurrency"] = "SEK",
            ["timeZone"] = "Europe/Stockholm",
            ["fiscalYearStartMonth"] = 1,
            ["chartOfAccountsCode"] = "BAS",
            ["taxRoundingLevel"] = "Line",
        },
        ["administrator"] = new JsonObject { ["externalSubject"] = AdministratorSubject, ["displayName"] = AdministratorName, ["email"] = AdministratorEmail },
    };

    private Task<(int ExitCode, string Output, string Error)> BootstrapAsync(JsonObject file) => RunWithFileAsync(file, "--operator-name", Operator, "--reason", "Set up the test");

    private async Task<(int ExitCode, string Output, string Error)> RunWithFileAsync(JsonObject file, params string[] options)
    {
        await File.WriteAllTextAsync(_file, file.ToJsonString(new JsonSerializerOptions()), Ct);
        return await RunAsync(["bootstrap", _file, .. options]);
    }

    private async Task<(int ExitCode, string Output, string Error)> RunAsync(params string[] arguments)
    {
        using StringWriter output = new();
        using StringWriter error = new();
        int exitCode = await Themis.Operator.Program.RunAsync(arguments, As("themis_app"), output, error, Ct);
        return (exitCode, output.ToString().Trim(), error.ToString().Trim());
    }

    private async Task AssertRefusedTransitionAsync(string verb)
    {
        (int exitCode, _, string error) = await RunAsync(verb, "--operator-name", Operator, "--reason", "Again");
        JsonNode problem = JsonNode.Parse(error)!;
        Assert.Equal((4, 422, "R-DOC-01", "transition_not_allowed"), (exitCode, problem["status"]!.GetValue<int>(), problem["ruleId"]!.GetValue<string>(), problem["code"]!.GetValue<string>()));
    }

    private static void AssertCodes(string error, params string[] codes) =>
        Assert.All(codes, code => Assert.Contains($"\"{code}\"", error, StringComparison.Ordinal));

    private Task<PipelineTestHost> HostAsync() => PipelineTestHost.StartAsync(_server, new NpgsqlConnectionStringBuilder(_database).Database);

    private string As(string role, string? database = null) =>
        new NpgsqlConnectionStringBuilder(database ?? _database) { Username = role, Password = PostgresFixture.TestRolePassword }.ConnectionString;

    private async Task<object?> ScalarAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_database, Ct);
        await using NpgsqlCommand command = new(sql, connection);
        foreach ((string name, object value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        object? result = await command.ExecuteScalarAsync(Ct);
        return result is DBNull ? null : result;
    }
}
