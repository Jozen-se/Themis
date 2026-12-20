using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Organisation;
using Themis.Kernel.Persistence.UnitOfWork;
using Themis.Kernel.Primitives;

namespace Themis.Integration.Tests.Organisation;

/// <summary>
/// The request bodies of the party commands (milestone 2 step 8b, P8-12). Every name, organisation number, VAT number and
/// reason carries the D-66 sentinel through <see cref="TestPersonalData"/>, so the leak guard covers every new command.
/// </summary>
internal static class PartyBodies
{
    public const string Parties = "/v1/kernel/parties";

    public static string Path(Guid id, string verb) => $"{Parties}/{id}/{verb}";

    public static string Read(Guid id) => $"{Parties}/{id}";

    public static object Create(
        string name,
        string? organisationNumber = null,
        string? vatNumber = null,
        string countryCode = "SE",
        string? partyType = "Organisation",
        string? language = null,
        bool isSoleTrader = false,
        bool overrideDuplicate = false,
        string? overrideReason = null) =>
        new { partyType, name, countryCode, organisationNumber, vatNumber, language, isSoleTrader, overrideDuplicate, overrideReason };

    /// <summary>PARTY.UPDATE restates the whole record; isSoleTrader is required.</summary>
    public static object Update(
        string name,
        string? organisationNumber = null,
        string? vatNumber = null,
        string countryCode = "SE",
        string? language = null,
        bool? isSoleTrader = false,
        bool overrideDuplicate = false,
        string? overrideReason = null) =>
        new { name, countryCode, organisationNumber, vatNumber, language, isSoleTrader, overrideDuplicate, overrideReason };

    /// <summary>Creates an Organisation party with the given values (sentinel data expected) and returns its id and number.</summary>
    public static async Task<(Guid Id, string Number)> CreateAsync(PipelineTestHost host, string key, object body, CancellationToken cancellationToken)
    {
        CommandReply created = await host.PostAsync(Parties, body, key, cancellationToken: cancellationToken);
        Assert.True(created.Status == 200, created.Body);
        return (created.Json!["id"]!.GetValue<Guid>(), created.Json["partyNumber"]!.GetValue<string>());
    }

    /// <summary>A lifecycle command (block, unblock, deactivate, reactivate, anonymise) on the version; a BLOCK reason carries the sentinel.</summary>
    public static Task<CommandReply> CommandAsync(PipelineTestHost host, Guid party, string verb, long version, string key, CancellationToken cancellationToken, string? subject = null) =>
        host.PostAsync(Path(party, verb), verb == "block" ? new { reason = BlockReason } : null, key, ifMatch: $"\"{version}\"", subject: subject, cancellationToken: cancellationToken);

    /// <summary>The BLOCK reason the tests give, classified for a party (D-66, P8-3).</summary>
    public const string BlockReason = "Credit hold " + TestPersonalData.Sentinel;

    /// <summary>The codes of every error in a problem details reply.</summary>
    public static IReadOnlyList<string> Codes(CommandReply reply) =>
        [.. reply.Json!["errors"]!.AsArray().Select(error => error!["code"]!.GetValue<string>())];

    /// <summary>The matches detail of a duplicate_party rejection: party number, a colon and party id, comma-separated.</summary>
    public static string? Matches(CommandReply reply) =>
        reply.Json!["errors"]!.AsArray().Select(error => error!["details"]?["matches"]?.GetValue<string>()).FirstOrDefault(matches => matches is not null);

    /// <summary>A company created by COMPANY.CREATE with sentinel data, the fixture administrator assigned in it; returns the company and its party.</summary>
    public static async Task<(Guid Company, Guid Party)> CreateCompanyAsync(PipelineTestHost host, string code, string organisationNumber, CancellationToken cancellationToken)
    {
        CommandReply created = await host.PostAsync(
            OrganisationBodies.Companies,
            OrganisationBodies.Company(code, legalName: TestPersonalData.Name($"Company {code}"), organisationNumber: TestPersonalData.OrganisationNumber(organisationNumber), vatNumber: null),
            $"party-company-{code}",
            cancellationToken: cancellationToken);
        Assert.True(created.Status == 200, created.Body);
        Guid company = created.Json!["id"]!.GetValue<Guid>();
        await OrganisationTestUsers.GrantFixtureAdministratorAsync(host, company, cancellationToken);
        return (company, created.Json["partyId"]!.GetValue<Guid>());
    }

    /// <summary>The value the D-66 reference of one audited party field points to, from the one audit event of the command and party.</summary>
    public static async Task<string?> ReferencedAsync(PipelineTestHost host, string command, Guid party, string field, string side, CancellationToken cancellationToken) =>
        (string?)await host.ScalarAsync(
            "SELECT v.value FROM kernel.audit_event a JOIN kernel.personal_data_value v ON v.id = (a.changes -> @field -> @side ->> 'ref')::uuid AND v.entity_id = a.entity_id AND v.field = @field WHERE a.command_name = @command AND a.entity_id = @id",
            cancellationToken, ("field", field), ("side", side), ("command", command), ("id", party));

    /// <summary>The one outbox payload of the event type for the party.</summary>
    public static async Task<JsonNode> PayloadAsync(PipelineTestHost host, string eventType, Guid party, CancellationToken cancellationToken) =>
        JsonNode.Parse((string)(await host.ScalarAsync("SELECT payload::text FROM kernel.outbox_event WHERE event_type = @type AND aggregate_id = @id", cancellationToken, ("type", eventType), ("id", party)))!)!;

    /// <summary>The resolver's answers for the references, for the subject (D-73, SC-07), as PersonalDataReferenceTests resolves them.</summary>
    public static async Task<IReadOnlyDictionary<Guid, PersonalDataResolution>> ResolveAsync(PipelineTestHost host, PostgresFixture db, string subject, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
        IAccessControl access = scope.ServiceProvider.GetRequiredService<IAccessControl>();
        IPersonalDataResolver resolver = scope.ServiceProvider.GetRequiredService<IPersonalDataResolver>();
        await using NpgsqlDataSource dataSource = NpgsqlDataSource.Create(db.ConnectionStringFor("themis_app"));
        await using NpgsqlUnitOfWork unitOfWork = await NpgsqlUnitOfWork.BeginAsync(dataSource, cancellationToken);
        Result<Principal> principal = await access.ResolvePrincipalAsync(unitOfWork, new AuthenticatedSubject(subject), cancellationToken);
        Assert.True(principal.IsSuccess);
        IReadOnlyDictionary<Guid, PersonalDataResolution> answers = await resolver.ResolveAsync(unitOfWork, principal.Value, ids, TimeProvider.System.GetUtcNow(), cancellationToken);
        await unitOfWork.RollbackAsync(cancellationToken);
        return answers;
    }
}

/// <summary>
/// The duplicate check override permission (milestone 2 step 8b, P8-15), written as test data like <see cref="PersonalDataReaders"/>
/// and removed on dispose: a test-only role holding PARTY.OVERRIDE_DUPLICATE, assigned to the fixture organisation administrator
/// company-wide in SE01, which satisfies the installation-scope check (D-70). The production fixture never grants it. Nothing here
/// deletes audit or outbox rows, so the leak guard of TruncateAsync sees everything the tests wrote (8b carried item (c)).
/// </summary>
internal sealed class PartyOverriders : IAsyncDisposable
{
    private readonly PostgresFixture _db;
    private readonly Guid _role = Guid.NewGuid();

    private PartyOverriders(PostgresFixture db)
    {
        _db = db;
    }

    public static async Task<PartyOverriders> GrantAsync(PostgresFixture db, CancellationToken cancellationToken)
    {
        PartyOverriders overriders = new(db);
        string system = WellKnownUsers.System.Value.ToString();
        string audit = $"now(), '{system}', now(), '{system}'";
        string code = "PARTY_OVERRIDER_" + overriders._role.ToString("N")[..8].ToUpperInvariant();
        await db.ExecuteAsMigratorAsync(
            $"INSERT INTO kernel.role (id, code, name, created_at, created_by, updated_at, updated_by) VALUES ('{overriders._role}', '{code}', 'Party duplicate overrider (test only)', {audit}); " +
            $"INSERT INTO kernel.role_permission (id, role_id, permission_code, created_at, created_by, updated_at, updated_by) VALUES (gen_random_uuid(), '{overriders._role}', '{PartyPermissions.OverrideDuplicate}', {audit}); " +
            "INSERT INTO kernel.role_assignment (id, user_id, role_id, company_id, site_id, valid_from, valid_to, assigned_by, created_at, created_by, updated_at, updated_by) " +
            $"VALUES (gen_random_uuid(), '{TestUsers.OrganisationAdministrator}', '{overriders._role}', '{Milestone1OrganisationFixture.CompanyId}', NULL, '2026-01-01', NULL, '{system}', {audit})",
            cancellationToken);
        return overriders;
    }

    public async ValueTask DisposeAsync() =>
        await _db.ExecuteAsMigratorAsync($"DELETE FROM kernel.role_assignment WHERE role_id = '{_role}'; DELETE FROM kernel.role_permission WHERE role_id = '{_role}'; DELETE FROM kernel.role WHERE id = '{_role}'", CancellationToken.None);
}
