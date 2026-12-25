using System.Globalization;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Identity;
using Themis.Kernel.Contracts.Messaging;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Identity;

/// <summary>
/// MASTER_DATA_DOMAIN.SET_OWNER (milestone 2 step 13; R-MD-04, D-78, P13-11): the domain by its code, its version (R-API-02), an
/// existing role, then the versioned update of the domain row (lock class 1, R-LED-08). A role is never deleted, so the role needs no lock.
/// The current owner named again is a change like any other: the version moves and the audit event says so.
/// </summary>
internal sealed class SetMasterDataDomainOwnerHandler : ICommandHandler<SetMasterDataDomainOwner, MasterDataDomainView>
{
    public async Task<Result<MasterDataDomainView>> HandleAsync(SetMasterDataDomainOwner command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;
        MasterDataDomainView? before = await MasterDataDomainStore.FindAsync(unitOfWork, command.Code, cancellationToken);
        if (before is null)
        {
            return MasterDataDomainStore.NotFound(command.Code);
        }

        if (before.Version != command.ExpectedVersion)
        {
            return IdentityErrors.StaleVersion("Master data domain", before.Id, before.Version, command.ExpectedVersion);
        }

        if (await RoleStore.FindAsync(unitOfWork, command.RoleId, cancellationToken) is null)
        {
            return Error.Validation(IdentityErrors.RoleUnknown, $"Role {command.RoleId} does not exist.", details: IdentityValidation.Field("roleId"));
        }

        MasterDataDomainView after = before with { OwnerRoleId = command.RoleId, Version = before.Version + 1 };
        if (await MasterDataDomainStore.UpdateAsync(unitOfWork, after, command.ExpectedVersion, context.Now, context.Principal.UserId, cancellationToken) != 1)
        {
            return IdentityErrors.ChangedSince("Master data domain", before.Id, command.ExpectedVersion);
        }

        Dictionary<string, FieldChange> changes = new(StringComparer.Ordinal)
        {
            ["ownerRoleId"] = new FieldChange(before.OwnerRoleId.ToString(), after.OwnerRoleId.ToString()),
            ["version"] = new FieldChange(before.Version.ToString(CultureInfo.InvariantCulture), after.Version.ToString(CultureInfo.InvariantCulture)),
        };
        context.Audit.Record(IdentityAudit.MasterDataDomainEntity, after.Id, changes);
        context.Outbox.Publish(IdentityAudit.MasterDataDomainOwnerChanged, EventNames.DefaultSchemaVersion, IdentityAudit.MasterDataDomainType, after.Id, companyId: null, new MasterDataDomainEventPayload(after.Id, after.Code, after.OwnerRoleId, after.Version));
        return after;
    }
}

/// <summary>Shape checks of MASTER_DATA_DOMAIN.SET_OWNER (RR-51; P13-11).</summary>
internal sealed class SetMasterDataDomainOwnerValidator : ICommandValidator<SetMasterDataDomainOwner>
{
    public IEnumerable<Error> Validate(SetMasterDataDomainOwner command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (IdentityValidation.RequiredId(command.RoleId, IdentityErrors.RoleRequired, "roleId", "The role") is { } error)
        {
            yield return error;
        }
    }
}

/// <summary>GET one master data domain by its code (MASTER_DATA_DOMAIN.READ): 404 when the code is none of the five; the ETag is its version.</summary>
internal sealed class GetMasterDataDomainHandler : IQueryHandler<GetMasterDataDomain, MasterDataDomainView>
{
    public async Task<Result<MasterDataDomainView>> HandleAsync(GetMasterDataDomain query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        MasterDataDomainView? domain = await MasterDataDomainStore.FindAsync(context.UnitOfWork, query.Code, cancellationToken);
        return domain is null ? MasterDataDomainStore.NotFound(query.Code) : domain;
    }
}

/// <summary>GET the master data domains (MASTER_DATA_DOMAIN.READ) in order of their code.</summary>
internal sealed class ListMasterDataDomainsHandler : IQueryHandler<ListMasterDataDomains, IReadOnlyList<MasterDataDomainView>>
{
    public async Task<Result<IReadOnlyList<MasterDataDomainView>>> HandleAsync(ListMasterDataDomains query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        return Result<IReadOnlyList<MasterDataDomainView>>.Success(await MasterDataDomainStore.ListAsync(context.UnitOfWork, cancellationToken));
    }
}

/// <summary>Raw SQL of the master data domains (D-78) on the caller's unit of work as themis_kernel (R-DB-01). No command adds or removes a domain.</summary>
internal static class MasterDataDomainStore
{
    private const string Columns = "id, code, owner_role_id, version";

    public static Error NotFound(string code) => Error.NotFound(IdentityErrors.MasterDataDomainNotFound, $"Master data domain {code} does not exist.");

    public static async Task<MasterDataDomainView?> FindAsync(IUnitOfWork unitOfWork, string code, CancellationToken cancellationToken)
    {
        IReadOnlyList<MasterDataDomainView> rows = await unitOfWork.QueryAsync(DatabaseRole.Kernel, $"SELECT {Columns} FROM kernel.master_data_domain WHERE code = @code", new Dictionary<string, object?> { ["code"] = code }, Read, cancellationToken);
        return rows.Count == 0 ? null : rows[0];
    }

    public static Task<IReadOnlyList<MasterDataDomainView>> ListAsync(IUnitOfWork unitOfWork, CancellationToken cancellationToken) =>
        unitOfWork.QueryAsync(DatabaseRole.Kernel, $"SELECT {Columns} FROM kernel.master_data_domain ORDER BY code COLLATE \"C\"", null, Read, cancellationToken);

    /// <summary>Lock class 1 of SET_OWNER (R-LED-08): the versioned UPDATE; 0 rows means the version is stale (R-API-02).</summary>
    public static Task<int> UpdateAsync(IUnitOfWork unitOfWork, MasterDataDomainView domain, long expectedVersion, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            "UPDATE kernel.master_data_domain SET owner_role_id = @owner, updated_at = @now, updated_by = @by, version = @version WHERE id = @id AND version = @expected",
            new Dictionary<string, object?> { ["id"] = domain.Id, ["owner"] = domain.OwnerRoleId, ["now"] = now, ["by"] = by.Value, ["version"] = domain.Version, ["expected"] = expectedVersion },
            cancellationToken);

    private static MasterDataDomainView Read(System.Data.Common.DbDataReader reader) => new(reader.GetGuid(0), reader.GetString(1), reader.GetGuid(2), reader.GetInt64(3));
}
