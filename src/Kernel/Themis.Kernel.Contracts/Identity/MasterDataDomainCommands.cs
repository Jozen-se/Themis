using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;

namespace Themis.Kernel.Contracts.Identity;

/// <summary>
/// MASTER_DATA_DOMAIN.SET_OWNER (milestone 2 step 13; D-78, P13-11; R-MD-04): the role that owns one of the five master data
/// domains, on the domain's current version (R-API-02). Installation scope and Sensitive. The role exists and may be a system
/// role; naming the current owner again is accepted and counts as a change. The owner role records who answers for the domain
/// and grants nothing by itself.
/// </summary>
[CommandRules("D-78", "R-API-02", "R-MD-04")]
[CommandAudits("MasterDataDomain")]
[CommandEvents("MASTER_DATA_DOMAIN_OWNER_CHANGED")]
[CommandErrors("role_required", "master_data_domain_not_found", "version_stale", "role_unknown")]
[Command("MASTER_DATA_DOMAIN.SET_OWNER")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record SetMasterDataDomainOwner(string Code, Guid RoleId, long ExpectedVersion) : ICommand<MasterDataDomainView>, IVersionedCommand, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>A master data domain with its owner role and its version (R-API-02).</summary>
public sealed record MasterDataDomainView(Guid Id, string Code, Guid OwnerRoleId, long Version) : IVersionedResult;

/// <summary>GET /v1/kernel/master-data-domains/{code} (MASTER_DATA_DOMAIN.READ, D-47): an unknown code is 404; the ETag is the version SET_OWNER needs.</summary>
[Query("MASTER_DATA_DOMAIN.READ")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record GetMasterDataDomain(string Code) : IQuery<MasterDataDomainView>, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>GET /v1/kernel/master-data-domains (MASTER_DATA_DOMAIN.READ): the five domains in order of their code.</summary>
[Query("MASTER_DATA_DOMAIN.READ")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record ListMasterDataDomains : IQuery<IReadOnlyList<MasterDataDomainView>>, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>The master data domain routes (P13-11; Build Brief, API conventions); a domain is addressed by its code.</summary>
public static class MasterDataDomainRoutes
{
    public const string Domains = "/v1/kernel/master-data-domains";
    public const string Domain = "/v1/kernel/master-data-domains/{code}";
    public const string DomainSetOwner = "/v1/kernel/master-data-domains/{code}/set-owner";

    /// <summary>The command routes the composition root maps through the kernel pipeline.</summary>
    public static IReadOnlyList<ICommandRoute> Commands { get; } = [new CommandRoute<SetMasterDataDomainOwner, MasterDataDomainView>(DomainSetOwner)];
}
