using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Identity;
using Themis.Kernel.Contracts.Messaging;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Identity;

/// <summary>The identity part of INSTALLATION.BOOTSTRAP (milestone 2 step 13; D-78, P13-2): the owner roles, their domains and the first administrator's assignment.</summary>
internal sealed class InstallationIdentity : IInstallationIdentity
{
    private readonly PermissionCatalogue _permissions;

    public InstallationIdentity(PermissionCatalogue permissions)
    {
        _permissions = permissions;
    }

    public Task<Result<RoleAssignmentView>> CreateAsync(ICommandContext context, Guid administratorUserId, Guid companyId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        return CreateCoreAsync(context, administratorUserId, companyId, cancellationToken).ThenResetRoleAsync(context.UnitOfWork, cancellationToken);
    }

    private async Task<Result<RoleAssignmentView>> CreateCoreAsync(ICommandContext context, Guid administratorUserId, Guid companyId, CancellationToken cancellationToken)
    {
        IUnitOfWork unitOfWork = context.UnitOfWork;
        UserId by = context.Principal.UserId;
        foreach (DomainOwner owner in AccessRoles.Owners)
        {
            RoleRow role = new(EntityId.New(), owner.Role.Code, owner.Role.Name, IsSystem: false, Version: 1);
            await RoleStore.InsertAsync(unitOfWork, role, context.Now, by, cancellationToken);
            await RoleStore.AddPermissionsAsync(unitOfWork, role.Id, owner.Role.Permissions, context.Now, by, cancellationToken);
            Dictionary<string, FieldChange> changes = IdentityAudit.RoleChanges(null, role);
            changes["permissions"] = new FieldChange(null, IdentityAudit.PermissionList(owner.Role.Permissions));
            context.Audit.Record(IdentityAudit.RoleEntity, role.Id, changes);
            context.Outbox.Publish(EventNames.Generated(IdentityAudit.RoleType, "CREATE"), EventNames.DefaultSchemaVersion, IdentityAudit.RoleType, role.Id, companyId: null, role.ToPayload());

            Guid domainId = EntityId.New();
            await RoleStore.InsertDomainAsync(unitOfWork, domainId, owner.Domain, role.Id, context.Now, by, cancellationToken);
            context.Audit.Record(IdentityAudit.MasterDataDomainEntity, domainId, new Dictionary<string, FieldChange>(StringComparer.Ordinal)
            {
                ["code"] = new FieldChange(null, owner.Domain),
                ["ownerRoleId"] = new FieldChange(null, role.Id.ToString()),
                ["version"] = new FieldChange(null, "1"),
            });
            context.Outbox.Publish(EventNames.Generated(IdentityAudit.MasterDataDomainType, "CREATE"), EventNames.DefaultSchemaVersion, IdentityAudit.MasterDataDomainType, domainId, companyId: null, new MasterDataDomainEventPayload(domainId, owner.Domain, role.Id, Version: 1));
        }

        Guid administratorRoleId = await AccessAdministratorRole.IdAsync(unitOfWork, cancellationToken);
        return await RoleAssigner.AssignAsync(context, _permissions, new NewRoleAssignment(administratorUserId, administratorRoleId, companyId, SiteId: null, ValidFrom: null, ValidTo: null), operatorName: null, reason: null, cancellationToken);
    }
}

/// <summary>The principal of the operator commands (D-78): the system user, whose id the audit events carry as the actor.</summary>
internal sealed class OperatorPrincipal : IOperatorPrincipal
{
    public Principal Principal { get; } = new(WellKnownUsers.System, "Themis operator", IsServiceAccount: true);
}
