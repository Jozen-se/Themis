using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Messaging;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Organisation;

/// <summary>
/// SITE.CREATE (milestone 2 step 3 brief, item 6): a site of the company in the body, the command's scope. The
/// company must exist (400, stored); the code is unique per company (R-MD-05, 422; ux_site_company_code catches a
/// race, RR-45). The time zone is optional and an IANA name; empty means the company's (Specification, Site). One
/// audit event and one SITE_CREATED event with the company (D-44, D-50).
/// </summary>
internal sealed class CreateSiteHandler : ICommandHandler<CreateSite, SiteInfo>
{
    private readonly IOrganisationCreateSeam _seam;
    private readonly IPartyDetailSeam _addressSeam;

    public CreateSiteHandler(IOrganisationCreateSeam seam, IPartyDetailSeam addressSeam)
    {
        _seam = seam;
        _addressSeam = addressSeam;
    }

    public async Task<Result<SiteInfo>> HandleAsync(CreateSite command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;

        if (await OrganisationStore.FindCompanyAsync(unitOfWork, command.CompanyId, cancellationToken) is not { } company)
        {
            return Error.Validation(OrganisationErrors.CompanyUnknown, $"Company {command.CompanyId} does not exist.");
        }

        // R-MD-05: the site code is unique per company (Specification, Site).
        if (await OrganisationStore.SiteCodeExistsAsync(unitOfWork, command.CompanyId, command.Code, cancellationToken))
        {
            return Error.Rule(OrganisationErrors.RuleUnique, OrganisationErrors.SiteCodeDuplicate, $"Site code {command.Code} already exists in the company.");
        }

        await _seam.AfterDuplicateChecksAsync(OrganisationAudit.SiteEntity, command.Code, cancellationToken);

        // Lock class 1 (R-LED-08, D-88): the address row FOR SHARE before the insert.
        if (command.AddressId is { } addressId && (await SiteAddress.UnusableAsync(unitOfWork, addressId, company, cancellationToken) ?? await SiteAddress.LockAsync(unitOfWork, addressId, cancellationToken)) is { } unusable)
        {
            return unusable;
        }

        SiteInfo site = new(EntityId.New(), command.CompanyId, command.Code, command.Name.Trim(), OrganisationValidation.Trimmed(command.TimeZone), command.AddressId, Version: 1);
        await OrganisationStore.InsertSiteAsync(unitOfWork, site, context.Now, context.Principal.UserId, cancellationToken);
        await _addressSeam.AfterWritesAsync("SITE.CREATE", cancellationToken);
        context.Audit.Record(OrganisationAudit.SiteEntity, site.Id, OrganisationAudit.SiteChanges(null, site));
        context.Outbox.Publish(EventNames.Generated(OrganisationAudit.SiteType, "CREATE"), EventNames.DefaultSchemaVersion, OrganisationAudit.SiteType, site.Id, site.CompanyId, site);
        return site;
    }
}

/// <summary>The address of a site (milestone 3 step 3, D-88): an address of the company's own party that is not anonymised.</summary>
internal static class SiteAddress
{
    /// <summary>400: the address does not exist or belongs to another party than the company's own. A plain read: neither ever changes, and no address is deleted.</summary>
    public static async Task<Error?> UnusableAsync(IUnitOfWork unitOfWork, Guid addressId, CompanyInfo company, CancellationToken cancellationToken) =>
        await AddressStore.FindAsync(unitOfWork, addressId, cancellationToken) is not { } address
            ? Error.Validation(Addresses.Unknown, $"Address {addressId} does not exist.", details: OrganisationValidation.Field("addressId"))
            : address.PartyId != company.PartyId
                ? Error.Validation(Addresses.OtherParty, $"Address {addressId} is not an address of the own party of company {company.Code}.", details: OrganisationValidation.Field("addressId"))
                : null;

    /// <summary>R-DOC-01, R-LED-08 (lock order row 1): the address row FOR SHARE, so an ADDRESS.ANONYMISE that crosses waits and finds the site, or has committed and is seen here.</summary>
    public static async Task<Error?> LockAsync(IUnitOfWork unitOfWork, Guid addressId, CancellationToken cancellationToken) =>
        await AddressStore.LockIsAnonymisedAsync(unitOfWork, addressId, cancellationToken)
            ? Error.Rule(OrganisationErrors.RuleGuard, Addresses.Anonymised, $"Address {addressId} was anonymised and cannot be the address of a site.", OrganisationValidation.Field("addressId"))
            : null;
}

/// <summary>SITE.UPDATE (step 3 brief, item 6; D-88): name, time zone and address on the current version (R-API-02, lock class 1); the code never changes (R-MD-06).</summary>
internal sealed class UpdateSiteHandler : ICommandHandler<UpdateSite, SiteInfo>
{
    private readonly IPartyDetailSeam _addressSeam;

    public UpdateSiteHandler(IPartyDetailSeam addressSeam)
    {
        _addressSeam = addressSeam;
    }

    public async Task<Result<SiteInfo>> HandleAsync(UpdateSite command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;

        SiteInfo? before = await OrganisationStore.FindSiteAsync(unitOfWork, command.Id, companyId: null, cancellationToken);
        if (before is null)
        {
            return Error.NotFound(OrganisationErrors.SiteNotFound, $"Site {command.Id} does not exist.");
        }

        if (before.Version != command.ExpectedVersion)
        {
            return Error.PreconditionFailed(OrganisationErrors.VersionStale, $"Site {command.Id} is at version {before.Version}, not {command.ExpectedVersion}.");
        }

        // R-MD-06: the code is fixed from creation.
        if (command.Code is { } code && code != before.Code)
        {
            return Error.Rule(OrganisationErrors.RuleFixed, OrganisationErrors.SiteCodeFixed, $"The code of site {before.Code} never changes (R-MD-06).");
        }

        SiteInfo after = before with { Name = command.Name.Trim(), TimeZone = OrganisationValidation.Trimmed(command.TimeZone), AddressId = command.AddressId, Version = before.Version + 1 };
        if (command.AddressId is { } named)
        {
            // Before the update, whose foreign key would otherwise answer for an unknown address.
            CompanyInfo company = await OrganisationStore.FindCompanyAsync(unitOfWork, before.CompanyId, cancellationToken) ?? throw new InvalidOperationException($"Site {before.Id} names a company that does not exist (R-MD-03).");
            if (await SiteAddress.UnusableAsync(unitOfWork, named, company, cancellationToken) is { } unusable)
            {
                return unusable;
            }
        }

        if (await OrganisationStore.UpdateSiteAsync(unitOfWork, after, command.ExpectedVersion, context.Now, context.Principal.UserId, cancellationToken) != 1)
        {
            return Error.PreconditionFailed(OrganisationErrors.VersionStale, $"Site {command.Id} changed since version {command.ExpectedVersion} was read.");
        }

        // Lock class 1 continues (R-LED-08, D-88): the address row FOR SHARE after the site's own versioned update.
        if (command.AddressId is { } addressId && await SiteAddress.LockAsync(unitOfWork, addressId, cancellationToken) is { } anonymised)
        {
            return anonymised;
        }

        await _addressSeam.AfterWritesAsync("SITE.UPDATE", cancellationToken);

        context.Audit.Record(OrganisationAudit.SiteEntity, after.Id, OrganisationAudit.SiteChanges(before, after));
        context.Outbox.Publish(EventNames.Generated(OrganisationAudit.SiteType, "UPDATE"), EventNames.DefaultSchemaVersion, OrganisationAudit.SiteType, after.Id, after.CompanyId, after);
        return after;
    }
}

/// <summary>The scope of SITE.UPDATE: the site's company, once loaded; a missing site is 404.</summary>
internal sealed class UpdateSiteScopeResolver : IScopeResolver<UpdateSite>
{
    public async Task<Result<RequestScope>> ResolveAsync(UpdateSite request, IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        SiteInfo? site = await OrganisationStore.FindSiteAsync(unitOfWork, request.Id, companyId: null, cancellationToken);
        return site is null ? Error.NotFound(OrganisationErrors.SiteNotFound, $"Site {request.Id} does not exist.") : RequestScope.ForCompany(site.CompanyId);
    }
}

internal sealed class CreateSiteValidator : ICommandValidator<CreateSite>
{
    public IEnumerable<Error> Validate(CreateSite command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (OrganisationValidation.RequiredId(command.CompanyId, "company", "A site's company") is { } company)
        {
            yield return company;
        }

        if (OrganisationValidation.RequiredCode(command.Code, "code", "A site") is { } code)
        {
            yield return code;
        }

        foreach (Error error in OrganisationValidation.Name(command.Name, "name", "The name").Concat(OrganisationValidation.TimeZone(command.TimeZone, "time_zone", required: false)))
        {
            yield return error;
        }
    }
}

internal sealed class UpdateSiteValidator : ICommandValidator<UpdateSite>
{
    public IEnumerable<Error> Validate(UpdateSite command)
    {
        ArgumentNullException.ThrowIfNull(command);
        return OrganisationValidation.Name(command.Name, "name", "The name").Concat(OrganisationValidation.TimeZone(command.TimeZone, "time_zone", required: false));
    }
}

/// <summary>GET one site in a company (SITE.READ): 404 when it does not exist there.</summary>
internal sealed class GetSiteHandler : IQueryHandler<GetSite, SiteInfo>
{
    public async Task<Result<SiteInfo>> HandleAsync(GetSite query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        SiteInfo? site = await OrganisationStore.FindSiteAsync(context.UnitOfWork, query.Id, query.CompanyId, cancellationToken);
        return site is null ? Error.NotFound(OrganisationErrors.SiteNotFound, $"Site {query.Id} does not exist in company {query.CompanyId}.") : site;
    }
}

/// <summary>GET the sites of a company (SITE.READ), ordered by code, at most OrganisationRoutes.ListLimit rows.</summary>
internal sealed class ListSitesHandler : IQueryHandler<ListSites, IReadOnlyList<SiteInfo>>
{
    public async Task<Result<IReadOnlyList<SiteInfo>>> HandleAsync(ListSites query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        return Result<IReadOnlyList<SiteInfo>>.Success(await OrganisationStore.ListSitesAsync(context.UnitOfWork, query.CompanyId, OrganisationRoutes.ListLimit, cancellationToken));
    }
}
