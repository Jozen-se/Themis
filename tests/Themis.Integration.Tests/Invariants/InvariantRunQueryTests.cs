using System.Text.Json;
using System.Text.Json.Nodes;
using Themis.Integration.Tests.Identity;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Organisation;

namespace Themis.Integration.Tests.Invariants;

/// <summary>
/// GET /v1/kernel/invariant-runs/latest (milestone 2 step 14, release 14-1; D-80, P14-8): INVARIANT_RUN.READ in installation scope or in
/// one company, the findings the caller may see and their number, and what it answers before the first run.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class InvariantRunQueryTests : IClassFixture<SeededDatabase>, IAsyncLifetime
{
    private static readonly string Latest = InvariantRunRoutes.Latest;

    private readonly PostgresFixture _server;
    private readonly SeededDatabase _db;
    private AccessControlHarness _access = null!;

    public InvariantRunQueryTests(PostgresFixture server, SeededDatabase db)
    {
        _server = server;
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _access = await AccessControlHarness.StartAsync(_server, _db);
        await _access.ScalarAsync("TRUNCATE kernel.invariant_finding, kernel.invariant_run");
    }

    public async ValueTask DisposeAsync() => await _access.DisposeAsync();

    [Fact]
    public async Task D_80_P14_8_before_the_first_run_the_query_is_404_invariant_run_not_found_in_both_scopes()
    {
        foreach (string path in new[] { Latest, $"{Latest}?companyId={AccessControlHarness.Company}" })
        {
            CommandReply reply = await _access.GetAsync(path);
            Assert.True(reply.Status == 404, reply.Body);
            Assert.Equal("invariant_run_not_found", reply.Code);
        }
    }

    [Fact]
    public async Task D_80_P14_8_in_installation_scope_the_latest_run_by_finish_time_comes_with_every_finding_and_in_a_company_with_its_own_and_those_without_a_company()
    {
        Guid other = await _access.CreateCompanyAsync();
        DateTimeOffset now = TimeProvider.System.GetUtcNow();
        Guid latest = await PlantAsync(now, ("I-03", AccessControlHarness.Company), ("I-01", other), ("I-01", null), ("I-01", AccessControlHarness.Company));
        await PlantAsync(now.AddHours(-1), ("I-19", AccessControlHarness.Company));

        JsonNode all = await ReadAsync(Latest);
        Assert.Equal((latest, 4, "planted", InvariantRunData.Hash), (all["id"]!.GetValue<Guid>(), all["findingCount"]!.GetValue<int>(), all["runnerVersion"]!.GetValue<string>(), all["queryHash"]!.GetValue<string>()));
        Assert.Equal(new[] { "I-01 -", $"I-01 {AccessControlHarness.Company}", $"I-01 {other}", $"I-03 {AccessControlHarness.Company}" }.Order(StringComparer.Ordinal), Findings(all).Order(StringComparer.Ordinal));

        JsonNode company = await ReadAsync($"{Latest}?companyId={AccessControlHarness.Company}");
        Assert.Equal((latest, 3), (company["id"]!.GetValue<Guid>(), company["findingCount"]!.GetValue<int>()));
        Assert.Equal(["I-01 -", $"I-01 {AccessControlHarness.Company}", $"I-03 {AccessControlHarness.Company}"], Findings(company));
        Assert.DoesNotContain(other.ToString(), company.ToJsonString(), StringComparison.Ordinal);

        // The number of violating rows and the sample come as stored, a null value as null.
        JsonNode finding = company["findings"]![0]!;
        Assert.Equal(21L, finding["rowCount"]!.GetValue<long>());
        Assert.Equal("""[{"number":null,"violation":"planted"}]""", finding["sample"]!.ToJsonString());

        // A client reads the null back as null, and the published schema allows it.
        InvariantFindingView read = finding.Deserialize<InvariantFindingView>(JsonSerializerOptions.Web)!;
        Assert.Equal([new("number", null), new KeyValuePair<string, string?>("violation", "planted")], Assert.Single(read.Sample).OrderBy(pair => pair.Key, StringComparer.Ordinal));
        JsonNode published = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(InvariantCheckData.RepositoryRoot(), "openapi", "v1.json"), Ct))!;
        JsonNode values = published["components"]!["schemas"]!["InvariantFindingView"]!["properties"]!["sample"]!["items"]!["additionalProperties"]!["type"]!;
        Assert.Equal(["null", "string"], values.AsArray().Select(type => type!.GetValue<string>()).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task R_SEC_01_P14_8_RR_52_a_reader_in_one_company_may_name_only_that_company_but_reads_every_companys_findings_in_installation_scope_and_without_INVARIANT_RUN_READ_it_is_403()
    {
        Guid other = await _access.CreateCompanyAsync();
        await PlantAsync(TimeProvider.System.GetUtcNow(), ("I-01", other), ("I-02", AccessControlHarness.Company));
        (Guid role, _) = await _access.CreateRoleAsync("INVARIANT_RUN.READ");
        (Guid reader, string subject) = await _access.CreateUserAsync();
        await _access.AssignAsync(reader, role, company: other);

        JsonNode own = await ReadAsync($"{Latest}?companyId={other}", subject);
        Assert.Equal([$"I-01 {other}"], Findings(own));
        await AssertForbiddenAsync($"{Latest}?companyId={AccessControlHarness.Company}", subject, "out_of_scope");
        // A company that does not exist answers the same.
        await AssertForbiddenAsync($"{Latest}?companyId={Guid.NewGuid()}", subject, "out_of_scope");
        // Installation scope is met by a company-wide assignment in any company, so this reader sees the finding of the company refused above.
        Assert.Equal([$"I-01 {other}", $"I-02 {AccessControlHarness.Company}"], Findings(await ReadAsync(Latest, subject)));

        (_, string stranger) = await _access.CreateUserAsync();
        foreach (string without in new[] { stranger, TestUsers.OrganisationAdministratorSubject, TestUsers.SettingsAdministratorSubject })
        {
            await AssertForbiddenAsync(Latest, without);
            await AssertForbiddenAsync($"{Latest}?companyId={AccessControlHarness.Company}", without);
        }
    }

    [Fact]
    public async Task P14_8_the_migrations_and_the_catalogue_ship_INVARIANT_RUN_READ_to_ACCESS_ADMINISTRATOR_only() =>
        Assert.Equal("ACCESS_ADMINISTRATOR", await _access.ScalarAsync("SELECT string_agg(r.code, ',') FROM kernel.role_permission p JOIN kernel.role r ON r.id = p.role_id WHERE p.permission_code = 'INVARIANT_RUN.READ' AND r.code NOT LIKE 'R-%'"));

    private Task<Guid> PlantAsync(DateTimeOffset finishedAt, params (string, Guid?)[] findings) => InvariantRunData.PlantAsync(_db.ConnectionStringFor("themis_migrator"), finishedAt, Ct, findings);

    private async Task<JsonNode> ReadAsync(string path, string? subject = null)
    {
        CommandReply reply = await _access.GetAsync(path, subject);
        Assert.True(reply.Status == 200, reply.Body);
        return reply.Json!;
    }

    private async Task AssertForbiddenAsync(string path, string subject, string code = "permission_missing")
    {
        CommandReply reply = await _access.GetAsync(path, subject);
        Assert.True(reply.Status == 403, $"{subject} {path}: {reply.Status} {reply.Body}");
        Assert.Equal(("R-SEC-01", code), (reply.RuleId, reply.Code));
    }

    private static string[] Findings(JsonNode run) => [.. run["findings"]!.AsArray().Select(finding => $"{finding!["invariantId"]!.GetValue<string>()} {finding["companyId"]?.GetValue<string>() ?? "-"}")];
}
