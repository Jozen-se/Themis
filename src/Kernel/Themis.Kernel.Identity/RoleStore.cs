using System.Data.Common;
using Themis.Kernel.Contracts.Identity;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Identity;

/// <summary>A Role row as the commands work on it, without its permissions.</summary>
internal sealed record RoleRow(Guid Id, Code Code, string Name, bool IsSystem, long Version)
{
    public RoleView ToView(IReadOnlyList<string> permissions) => new(Id, Code, Name, IsSystem, permissions, Version);

    public RoleSummary ToSummary() => new(Id, Code, Name, IsSystem, Version);

    public RoleEventPayload ToPayload() => new(Id, Code, Name, IsSystem, Version);
}

/// <summary>
/// Raw SQL of the role and conflict pair commands and reads (milestone 2 step 13; D-78, P13-6, P13-9) on the command's unit of work as themis_kernel
/// (R-DB-01). Lock class 1 is the role row, always by a versioned UPDATE (R-API-02). A role is never deleted; the rows of
/// role_permission are, by ROLE.SET_PERMISSIONS alone.
/// </summary>
internal static class RoleStore
{
    private const string Columns = "id, code, name, is_system, version";

    private static RoleRow Read(DbDataReader reader) => new(reader.GetGuid(0), Code.From(reader.GetString(1)), reader.GetString(2), reader.GetBoolean(3), reader.GetInt64(4));

    public static async Task<RoleRow?> FindAsync(IUnitOfWork unitOfWork, Guid id, CancellationToken cancellationToken)
    {
        IReadOnlyList<RoleRow> rows = await unitOfWork.QueryAsync(DatabaseRole.Kernel, $"SELECT {Columns} FROM kernel.role WHERE id = @id", new Dictionary<string, object?> { ["id"] = id }, Read, cancellationToken);
        return rows.Count == 0 ? null : rows[0];
    }

    public static async Task<RoleRow?> FindByCodeAsync(IUnitOfWork unitOfWork, string code, CancellationToken cancellationToken)
    {
        IReadOnlyList<RoleRow> rows = await unitOfWork.QueryAsync(DatabaseRole.Kernel, $"SELECT {Columns} FROM kernel.role WHERE code = @code", new Dictionary<string, object?> { ["code"] = code }, Read, cancellationToken);
        return rows.Count == 0 ? null : rows[0];
    }

    public static Task<IReadOnlyList<RoleRow>> ListAsync(IUnitOfWork unitOfWork, int limit, CancellationToken cancellationToken) =>
        unitOfWork.QueryAsync(DatabaseRole.Kernel, $"SELECT {Columns} FROM kernel.role ORDER BY code LIMIT @limit", new Dictionary<string, object?> { ["limit"] = limit }, Read, cancellationToken);

    /// <summary>The role's permission codes in ordinal order, whatever the database's collation.</summary>
    public static async Task<IReadOnlyList<string>> PermissionsAsync(IUnitOfWork unitOfWork, Guid roleId, CancellationToken cancellationToken)
    {
        IReadOnlyList<string> codes = await unitOfWork.QueryAsync(DatabaseRole.Kernel, "SELECT permission_code FROM kernel.role_permission WHERE role_id = @role", new Dictionary<string, object?> { ["role"] = roleId }, reader => reader.GetString(0), cancellationToken);
        return [.. codes.Order(StringComparer.Ordinal)];
    }

    /// <summary>The conflict pairs in force (R-SEC-02), read from the table; the marking of installation-scope permissions stays in the catalogue in code (D-70).</summary>
    public static Task<IReadOnlyList<SodConflictDefinition>> ConflictsAsync(IUnitOfWork unitOfWork, CancellationToken cancellationToken) =>
        unitOfWork.QueryAsync(DatabaseRole.Kernel, "SELECT permission_a, permission_b FROM kernel.sod_conflict ORDER BY permission_a COLLATE \"C\", permission_b COLLATE \"C\"", null, reader => new SodConflictDefinition(reader.GetString(0), reader.GetString(1)), cancellationToken);

    /// <summary>The conflict pairs with their ids, in ordinal order (SOD_CONFLICT.READ).</summary>
    public static Task<IReadOnlyList<SodConflictView>> ListConflictsAsync(IUnitOfWork unitOfWork, int limit, CancellationToken cancellationToken) =>
        unitOfWork.QueryAsync(DatabaseRole.Kernel, "SELECT id, permission_a, permission_b FROM kernel.sod_conflict ORDER BY permission_a COLLATE \"C\", permission_b COLLATE \"C\" LIMIT @limit",
            new Dictionary<string, object?> { ["limit"] = limit }, reader => new SodConflictView(reader.GetGuid(0), reader.GetString(1), reader.GetString(2)), cancellationToken);

    /// <summary>Every role that holds both permissions of the pair, system roles and roles nobody is assigned included, in order of id.</summary>
    public static Task<IReadOnlyList<Guid>> HoldingBothAsync(IUnitOfWork unitOfWork, SodConflictDefinition pair, CancellationToken cancellationToken) =>
        unitOfWork.QueryAsync(DatabaseRole.Kernel,
            """
            SELECT a.role_id FROM kernel.role_permission a
            JOIN kernel.role_permission b ON b.role_id = a.role_id AND b.permission_code = @b
            WHERE a.permission_code = @a
            ORDER BY a.role_id
            """,
            new Dictionary<string, object?> { ["a"] = pair.PermissionA, ["b"] = pair.PermissionB }, reader => reader.GetGuid(0), cancellationToken);

    public static Task InsertConflictAsync(IUnitOfWork unitOfWork, SodConflictView conflict, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            "INSERT INTO kernel.sod_conflict (id, permission_a, permission_b, created_at, created_by, updated_at, updated_by, version) VALUES (@id, @a, @b, @now, @by, @now, @by, 1)",
            new Dictionary<string, object?> { ["id"] = conflict.Id, ["a"] = conflict.PermissionA, ["b"] = conflict.PermissionB, ["now"] = now, ["by"] = by.Value },
            cancellationToken);

    public static Task InsertAsync(IUnitOfWork unitOfWork, RoleRow role, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            "INSERT INTO kernel.role (id, code, name, is_system, created_at, created_by, updated_at, updated_by, version) VALUES (@id, @code, @name, @isSystem, @now, @by, @now, @by, @version)",
            new Dictionary<string, object?> { ["id"] = role.Id, ["code"] = role.Code.Value, ["name"] = role.Name, ["isSystem"] = role.IsSystem, ["now"] = now, ["by"] = by.Value, ["version"] = role.Version },
            cancellationToken);

    /// <summary>Lock class 1 of ROLE.UPDATE and ROLE.SET_PERMISSIONS (R-LED-08): the versioned UPDATE; 0 rows means the version is stale (R-API-02).</summary>
    public static Task<int> UpdateAsync(IUnitOfWork unitOfWork, RoleRow role, long expectedVersion, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            "UPDATE kernel.role SET name = @name, updated_at = @now, updated_by = @by, version = @version WHERE id = @id AND version = @expected",
            new Dictionary<string, object?> { ["id"] = role.Id, ["name"] = role.Name, ["now"] = now, ["by"] = by.Value, ["version"] = role.Version, ["expected"] = expectedVersion },
            cancellationToken);

    /// <summary>Takes the permissions away from the role (P13-6): the one DELETE outside the idempotency records; the audit event keeps the list.</summary>
    public static Task RemovePermissionsAsync(IUnitOfWork unitOfWork, Guid roleId, IReadOnlyCollection<string> permissions, CancellationToken cancellationToken) =>
        permissions.Count == 0
            ? Task.CompletedTask
            : unitOfWork.ExecuteAsync(DatabaseRole.Kernel, "DELETE FROM kernel.role_permission WHERE role_id = @role AND permission_code = ANY(@codes)",
                new Dictionary<string, object?> { ["role"] = roleId, ["codes"] = permissions.ToArray() }, cancellationToken);

    public static Task AddPermissionsAsync(IUnitOfWork unitOfWork, Guid roleId, IReadOnlyCollection<string> permissions, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        permissions.Count == 0
            ? Task.CompletedTask
            : unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
                """
                INSERT INTO kernel.role_permission (id, role_id, permission_code, created_at, created_by, updated_at, updated_by, version)
                SELECT added.id, @role, added.code, @now, @by, @now, @by, 1 FROM unnest(@ids, @codes) AS added (id, code)
                """,
                new Dictionary<string, object?> { ["role"] = roleId, ["ids"] = permissions.Select(_ => EntityId.New()).ToArray(), ["codes"] = permissions.ToArray(), ["now"] = now, ["by"] = by.Value },
                cancellationToken);

    public static Task InsertDomainAsync(IUnitOfWork unitOfWork, Guid id, string code, Guid ownerRoleId, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            "INSERT INTO kernel.master_data_domain (id, code, owner_role_id, created_at, created_by, updated_at, updated_by, version) VALUES (@id, @code, @owner, @now, @by, @now, @by, 1)",
            new Dictionary<string, object?> { ["id"] = id, ["code"] = code, ["owner"] = ownerRoleId, ["now"] = now, ["by"] = by.Value },
            cancellationToken);
}
