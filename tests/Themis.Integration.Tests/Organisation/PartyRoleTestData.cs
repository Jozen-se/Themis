using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Organisation;

namespace Themis.Integration.Tests.Organisation;

/// <summary>A party with its Supplier role in a company, and the payment terms the role names.</summary>
internal sealed record TestSupplier(Guid Party, Guid Role, Guid Terms);

/// <summary>The request bodies and shared steps of the party role tests (milestone 3 step 3, release 3-2, D-88), through the commands.</summary>
internal static class PartyRoleBodies
{
    public const string Roles = "/v1/kernel/party-roles";

    public static string Read(Guid company, Guid id) => $"/v1/kernel/companies/{company}/party-roles/{id}";

    public static string List(Guid company, Guid? party = null) => $"/v1/kernel/companies/{company}/party-roles" + (party is { } id ? $"?partyId={id}" : string.Empty);

    /// <summary>The members PARTY_ROLE.CREATE and UPDATE share, the required ones only.</summary>
    public static Dictionary<string, object?> Fields(Guid terms) => new(StringComparer.Ordinal)
    {
        ["currency"] = "SEK",
        ["paymentTermsId"] = terms,
        ["partyPostingGroup"] = "Domestic",
        ["vatStatus"] = "Registered",
        ["validFrom"] = "2026-01-01",
    };

    public static Dictionary<string, object?> Create(Guid party, Guid terms, Guid? company = null) =>
        Fields(terms).With("companyId", company ?? Milestone1OrganisationFixture.CompanyId).With("partyId", party).With("roleType", "Supplier");

    /// <summary>Payment terms for the roles; the same terms on every call in a test, by the idempotency key.</summary>
    public static Task<Guid> TermsAsync(PipelineTestHost host, CancellationToken cancellationToken) =>
        PartyDetailBodies.IdAsync(host.PostAsync("/v1/kernel/payment-terms", new { code = "ROLE30", name = "30 days", netDays = 30, basis = "DocumentDate" }, "role-terms", cancellationToken: cancellationToken));

    public static async Task<Guid> PartyAsync(PipelineTestHost host, string name, CancellationToken cancellationToken, string partyType = "Organisation") =>
        (await PartyBodies.CreateAsync(host, "party-" + name.Replace(' ', '-'), PartyBodies.Create(TestPersonalData.Name(name), partyType: partyType), cancellationToken)).Id;

    public static Task<CommandReply> CreateAsync(PipelineTestHost host, object body, string key, CancellationToken cancellationToken) =>
        host.PostAsync(Roles, body, key, cancellationToken: cancellationToken);

    /// <summary>A command on an existing role, on the version; a BLOCK reason carries the sentinel.</summary>
    public static Task<CommandReply> CommandAsync(PipelineTestHost host, Guid id, string verb, long version, string key, CancellationToken cancellationToken, object? body = null) =>
        host.PostAsync($"{Roles}/{id}/{verb}", body ?? (verb == "block" ? new { reason = PartyBodies.BlockReason } : null), key, ifMatch: $"\"{version}\"", cancellationToken: cancellationToken);

    /// <summary>A new party with an Active Supplier role in the company, SE01 unless named.</summary>
    public static async Task<TestSupplier> SupplierAsync(PipelineTestHost host, string name, CancellationToken cancellationToken, Guid? company = null, string partyType = "Organisation")
    {
        Guid party = await PartyAsync(host, name, cancellationToken, partyType);
        Guid terms = await TermsAsync(host, cancellationToken);
        return new TestSupplier(party, await PartyDetailBodies.IdAsync(CreateAsync(host, Create(party, terms, company), "role-" + name.Replace(' ', '-'), cancellationToken)), terms);
    }
}
