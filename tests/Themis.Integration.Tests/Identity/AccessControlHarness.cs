using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Organisation;
using Themis.Kernel.Primitives;

namespace Themis.Integration.Tests.Identity;

/// <summary>
/// The host of the user, role and role assignment tests (milestone 2 step 13; D-78) on a class's own seeded database, with one
/// access administrator. No fixture user holds ACCESS_ADMINISTRATOR, so the harness writes that user and assignment as test data;
/// everything else goes through the commands. Every name, email and reason carries the personal data sentinel.
/// </summary>
internal sealed class AccessControlHarness : IAsyncDisposable
{
    public const string Users = "/v1/kernel/users";
    public const string Roles = "/v1/kernel/roles";
    public const string Assignments = "/v1/kernel/role-assignments";
    public const string Administrator = "access-administrator";

    public static readonly Guid AdministratorId = Guid.Parse("01980000-0000-7000-8000-0000000013a1");
    public static readonly Guid Company = Milestone1OrganisationFixture.CompanyId;

    private int _keys;

    private AccessControlHarness(PipelineTestHost host)
    {
        Host = host;
    }

    public PipelineTestHost Host { get; }

    /// <summary>The business date in the fixture company, whose time zone is Europe/Stockholm.</summary>
    public static BusinessDate Today => BusinessDate.InZone(TimeProvider.System.GetUtcNow(), "Europe/Stockholm");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task<AccessControlHarness> StartAsync(PostgresFixture server, SeededDatabase database, Action<IServiceCollection>? configure = null)
    {
        PipelineTestHost host = await PipelineTestHost.StartAsync(server, new NpgsqlConnectionStringBuilder(database.SuperuserConnectionString).Database, configure);
        string system = WellKnownUsers.System.Value.ToString();
        await host.ScalarAsync(
            "INSERT INTO kernel.user_account (id, external_subject, display_name, is_service_account, status, created_at, created_by, updated_at, updated_by) " +
            $"VALUES ('{AdministratorId}', '{Administrator}', '{TestPersonalData.Name("Access administrator")}', false, 'Active', now(), '{system}', now(), '{system}') ON CONFLICT DO NOTHING", Ct);
        await host.ScalarAsync(
            "INSERT INTO kernel.role_assignment (id, user_id, role_id, company_id, valid_from, assigned_by, created_at, created_by, updated_at, updated_by) " +
            $"SELECT gen_random_uuid(), '{AdministratorId}', r.id, '{Company}', '2026-01-01', '{system}', now(), '{system}', now(), '{system}' FROM kernel.role r " +
            $"WHERE r.code = 'ACCESS_ADMINISTRATOR' AND NOT EXISTS (SELECT 1 FROM kernel.role_assignment a WHERE a.user_id = '{AdministratorId}')", Ct);
        return new AccessControlHarness(host);
    }

    public Task<CommandReply> PostAsync(string path, object? body, long? version = null, string? subject = null, string? key = null) =>
        Host.PostAsync(path, body, key ?? $"access-{Interlocked.Increment(ref _keys)}-{Guid.NewGuid():N}", ifMatch: version is null ? null : $"\"{version}\"", subject: subject ?? Administrator, cancellationToken: Ct);

    public Task<CommandReply> GetAsync(string path, string? subject = null) => Host.GetAsync(path, subject ?? Administrator, cancellationToken: Ct);

    public Task<object?> ScalarAsync(string sql, params (string Name, object? Value)[] parameters) => Host.ScalarAsync(sql, Ct, parameters);

    public static object UserBody(string subject, string? displayName = null, string? email = null, bool? isServiceAccount = false) =>
        new { externalSubject = subject, displayName = displayName ?? TestPersonalData.Name("Test user"), email, isServiceAccount };

    public static string Unique(string prefix) => $"{prefix}-{Guid.NewGuid():N}"[..(prefix.Length + 13)];

    /// <summary>A new Active user through USER.CREATE.</summary>
    public async Task<(Guid Id, string Subject)> CreateUserAsync(string? email = null)
    {
        string subject = Unique("user");
        CommandReply reply = await PostAsync(Users, UserBody(subject, email: email));
        Assert.True(reply.Status == 200, reply.Body);
        return (Id(reply), subject);
    }

    /// <summary>A new role through ROLE.CREATE, with its permissions through ROLE.SET_PERMISSIONS.</summary>
    public async Task<(Guid Id, long Version)> CreateRoleAsync(params string[] permissions)
    {
        CommandReply created = await PostAsync(Roles, new { code = Unique("R").ToUpperInvariant(), name = "Test role" });
        Assert.True(created.Status == 200, created.Body);
        if (permissions.Length == 0)
        {
            return (Id(created), 1);
        }

        CommandReply set = await SetPermissionsAsync(Id(created), 1, permissions);
        Assert.True(set.Status == 200, set.Body);
        return (Id(created), 2);
    }

    public Task<CommandReply> SetPermissionsAsync(Guid role, long version, params string[] permissions) =>
        PostAsync($"{Roles}/{role}/set-permissions", new { permissions }, version);

    public Task<CommandReply> TryAssignAsync(Guid user, Guid role, BusinessDate? from = null, BusinessDate? to = null, Guid? company = null, Guid? site = null) =>
        PostAsync(Assignments, new { userId = user, roleId = role, companyId = company ?? Company, siteId = site, validFrom = (from ?? Today).ToString(), validTo = to?.ToString() });

    public async Task<Guid> AssignAsync(Guid user, Guid role, BusinessDate? from = null, BusinessDate? to = null, Guid? company = null)
    {
        CommandReply reply = await TryAssignAsync(user, role, from, to, company);
        Assert.True(reply.Status == 200, reply.Body);
        return Id(reply);
    }

    /// <summary>A second company on the fixture's chart of accounts, through COMPANY.CREATE.</summary>
    public async Task<Guid> CreateCompanyAsync(string timeZone = "Europe/Stockholm")
    {
        string code = Unique("C").ToUpperInvariant();
        CommandReply reply = await PostAsync(Organisation.OrganisationBodies.Companies,
            Organisation.OrganisationBodies.Company(code, TestPersonalData.Name($"Company {code}"), TestPersonalData.OrganisationNumber(code), vatNumber: null, timeZone: timeZone), subject: TestUsers.OrganisationAdministratorSubject);
        Assert.True(reply.Status == 200, reply.Body);
        return Id(reply);
    }

    /// <summary>A second company as <see cref="CreateCompanyAsync"/> makes it, which the fixture's organisation administrator may update.</summary>
    public async Task<Guid> CreateUpdatableCompanyAsync(string timeZone)
    {
        Guid company = await CreateCompanyAsync(timeZone);
        await Organisation.OrganisationTestUsers.GrantFixtureAdministratorAsync(Host, company, Ct);
        return company;
    }

    /// <summary>COMPANY.UPDATE of a company that <see cref="CreateUpdatableCompanyAsync"/> made: its stored values on its current version, with the changes given.</summary>
    public async Task<CommandReply> UpdateCompanyAsync(Guid company, string? timeZone = null, string? legalName = null, long? version = null, string? key = null)
    {
        JsonNode row = JsonNode.Parse((string)(await ScalarAsync("SELECT to_jsonb(c)::text FROM kernel.company c WHERE id = @id", ("id", company)))!)!;
        return await PostAsync(Organisation.OrganisationBodies.CompanyUpdate(company), new
        {
            legalName = legalName ?? row["legal_name"]!.GetValue<string>(),
            organisationNumber = row["organisation_number"]!.GetValue<string>(),
            vatNumber = (string?)null,
            countryCode = row["country_code"]!.GetValue<string>(),
            baseCurrency = row["base_currency"]!.GetValue<string>(),
            timeZone = timeZone ?? row["time_zone"]!.GetValue<string>(),
            fiscalYearStartMonth = row["fiscal_year_start_month"]!.GetValue<int>(),
            chartOfAccountsId = row["chart_of_accounts_id"]!.GetValue<Guid>(),
            roundingMode = row["rounding_mode"]!.GetValue<string>(),
            taxRoundingLevel = row["tax_rounding_level"]!.GetValue<string>(),
        }, version ?? row["version"]!.GetValue<long>(), TestUsers.OrganisationAdministratorSubject, key);
    }

    /// <summary>An assignment written past the commands: one that started in the past, or one that completes a pair as the migrator's new pairs can (RR-157).</summary>
    public Task<object?> PlantAssignmentAsync(Guid user, Guid role, Guid company, BusinessDate from, BusinessDate? to = null) => ScalarAsync(
        "INSERT INTO kernel.role_assignment (id, user_id, role_id, company_id, valid_from, valid_to, assigned_by, created_at, created_by, updated_at, updated_by) " +
        $"VALUES (gen_random_uuid(), @user, @role, @company, '{from}', {(to is { } end ? $"'{end}'" : "NULL")}, @by, now(), @by, now(), @by)",
        ("user", user), ("role", role), ("company", company), ("by", WellKnownUsers.System.Value));

    public static Guid Id(CommandReply reply) => reply.Json!["id"]!.GetValue<Guid>();

    public static BusinessDate Days(int days) => BusinessDate.Parse(DateOnly.Parse(Today.ToString(), CultureInfo.InvariantCulture).AddDays(days).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

    /// <summary>The changes of the one audit event of the command on the entity.</summary>
    public async Task<JsonNode> AuditAsync(string command, Guid entity) =>
        JsonNode.Parse((string)(await ScalarAsync("SELECT changes::text FROM kernel.audit_event WHERE command_name = @command AND entity_id = @entity", ("command", command), ("entity", entity)))!)!;

    /// <summary>The payload of the one outbox event of the type on the aggregate.</summary>
    public async Task<JsonNode> EventAsync(string type, Guid aggregate) =>
        JsonNode.Parse((string)(await ScalarAsync("SELECT payload::text FROM kernel.outbox_event WHERE event_type = @type AND aggregate_id = @id", ("type", type), ("id", aggregate)))!)!;

    /// <summary>D-73: no audit event, outbox event or stored command result outside the value table holds the text.</summary>
    public async Task AssertNowhereInPlainAsync(string text)
    {
        foreach (string column in new[] { "kernel.audit_event WHERE changes::text", "kernel.outbox_event WHERE payload::text" })
        {
            Assert.Equal(0L, await ScalarAsync($"SELECT count(*) FROM {column} LIKE '%' || @text || '%'", ("text", text)));
        }
    }

    public ValueTask DisposeAsync() => Host.DisposeAsync();
}

/// <summary>Holds the first command that reaches a seam until released; later ones pass.</summary>
internal sealed class SeamHold
{
    public static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    private readonly TaskCompletionSource _paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _holds;

    public Task Paused => _paused.Task;

    public void Release() => _release.TrySetResult();

    public async Task EnterAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _holds, 1) == 0)
        {
            _paused.TrySetResult();
            await _release.Task.WaitAsync(Wait, cancellationToken);
        }
    }
}
