using System.Data.Common;
using Themis.Kernel.Contracts.Identity;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Identity;

/// <summary>An assignment with its company's time zone and the permissions its role holds now, as the segregation of duties check and USER.ANONYMISE read it.</summary>
internal sealed record DatedAssignment(Guid Id, Guid UserId, Guid RoleId, Guid CompanyId, BusinessDate ValidFrom, BusinessDate? ValidTo, string CompanyTimeZone, IReadOnlyList<string> Permissions)
{
    /// <summary>The business date in the assignment's company (R-TIME-01).</summary>
    public BusinessDate Today(DateTimeOffset now) => BusinessDate.InZone(now, CompanyTimeZone);

    /// <summary>Whether the assignment is valid today or on a later day; one taken back before it started (two equal dates) has ended.</summary>
    public bool HasNotEnded(DateTimeOffset now) => ValidTo is not { } end || (end > Today(now) && end > ValidFrom);

    /// <summary>What the user holds through this assignment from the moment on, cut at the business date its own company has then (R-TIME-01); the period is empty when it has ended by then.</summary>
    public HeldPermissions HeldFrom(DateTimeOffset moment)
    {
        BusinessDate from = Today(moment);
        return new HeldPermissions(UserId, CompanyId, Permissions, ValidFrom > from ? ValidFrom : from, ValidTo, CompanyTimeZone);
    }
}

/// <summary>
/// Raw SQL of the role assignment commands and reads (milestone 2 step 13; D-70, D-78, P13-7) on the command's unit of work as
/// themis_kernel (R-DB-01). ASSIGN and RECOVER lock the user, the role and the company row FOR SHARE, each by its id and in
/// that order, after the access control lock (R-LED-08); END locks its assignment by a versioned UPDATE. No row is deleted.
/// </summary>
internal static class RoleAssignmentStore
{
    private const string Columns = "id, user_id, role_id, company_id, site_id, valid_from, valid_to, assigned_by, version";

    private const string Dated =
        """
        SELECT a.id, a.user_id, a.role_id, a.company_id, a.valid_from, a.valid_to, c.time_zone, ARRAY(SELECT rp.permission_code FROM kernel.role_permission rp WHERE rp.role_id = a.role_id)
        FROM kernel.role_assignment a
        JOIN kernel.company c ON c.id = a.company_id
        """;

    private static Dictionary<string, object?> Id(Guid id) => new() { ["id"] = id };

    private static BusinessDate? OptionalDate(DbDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : new BusinessDate(reader.GetFieldValue<DateOnly>(ordinal));

    private static RoleAssignmentView Read(DbDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetGuid(1),
        reader.GetGuid(2),
        reader.GetGuid(3),
        reader.IsDBNull(4) ? null : reader.GetGuid(4),
        new BusinessDate(reader.GetFieldValue<DateOnly>(5)),
        OptionalDate(reader, 6),
        reader.GetGuid(7),
        reader.GetInt64(8));

    private static DatedAssignment ReadDated(DbDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetGuid(1),
        reader.GetGuid(2),
        reader.GetGuid(3),
        new BusinessDate(reader.GetFieldValue<DateOnly>(4)),
        OptionalDate(reader, 5),
        reader.GetString(6),
        reader.GetFieldValue<string[]>(7));

    public static async Task<RoleAssignmentView?> FindAsync(IUnitOfWork unitOfWork, Guid id, CancellationToken cancellationToken)
    {
        IReadOnlyList<RoleAssignmentView> rows = await unitOfWork.QueryAsync(DatabaseRole.Kernel, $"SELECT {Columns} FROM kernel.role_assignment WHERE id = @id", Id(id), Read, cancellationToken);
        return rows.Count == 0 ? null : rows[0];
    }

    /// <summary>The assignments in order of id, filtered by what the query names, those after the given id, at most <paramref name="limit"/> rows. A filter not given is a clause left out (42P08).</summary>
    public static Task<IReadOnlyList<RoleAssignmentView>> ListAsync(IUnitOfWork unitOfWork, ListRoleAssignments filter, int limit, CancellationToken cancellationToken)
    {
        Dictionary<string, object?> parameters = new() { ["limit"] = limit };
        List<string> conditions = [];
        void Add(string condition, string name, Guid? value)
        {
            if (value is { } given)
            {
                parameters[name] = given;
                conditions.Add(condition);
            }
        }

        Add("user_id = @user", "user", filter.UserId);
        Add("role_id = @role", "role", filter.RoleId);
        Add("company_id = @company", "company", filter.CompanyId);
        Add("id > @after", "after", filter.After);
        string where = conditions.Count == 0 ? string.Empty : " WHERE " + string.Join(" AND ", conditions);
        return unitOfWork.QueryAsync(DatabaseRole.Kernel, $"SELECT {Columns} FROM kernel.role_assignment{where} ORDER BY id LIMIT @limit", parameters, Read, cancellationToken);
    }

    /// <summary>Every assignment of the user, ended ones included.</summary>
    public static Task<IReadOnlyList<DatedAssignment>> OfUserAsync(IUnitOfWork unitOfWork, Guid userId, CancellationToken cancellationToken) =>
        unitOfWork.QueryAsync(DatabaseRole.Kernel, $"{Dated}\nWHERE a.user_id = @id", Id(userId), ReadDated, cancellationToken);

    /// <summary>Every assignment of every user who has an assignment of the role, whatever its dates.</summary>
    public static Task<IReadOnlyList<DatedAssignment>> OfHoldersAsync(IUnitOfWork unitOfWork, Guid roleId, CancellationToken cancellationToken) =>
        unitOfWork.QueryAsync(DatabaseRole.Kernel, $"{Dated}\nWHERE a.user_id IN (SELECT h.user_id FROM kernel.role_assignment h WHERE h.role_id = @id)", Id(roleId), ReadDated, cancellationToken);

    /// <summary>Every assignment, in any company, of every user who has an assignment in the company, whatever its dates.</summary>
    public static Task<IReadOnlyList<DatedAssignment>> OfCompanyUsersAsync(IUnitOfWork unitOfWork, Guid companyId, CancellationToken cancellationToken) =>
        unitOfWork.QueryAsync(DatabaseRole.Kernel, $"{Dated}\nWHERE a.user_id IN (SELECT h.user_id FROM kernel.role_assignment h WHERE h.company_id = @id)", Id(companyId), ReadDated, cancellationToken);

    /// <summary>Every assignment of a role that holds one of the permissions, whatever its dates: the business date that ends one depends on its company's time zone (R-TIME-01).</summary>
    public static Task<IReadOnlyList<DatedAssignment>> OfPermissionsAsync(IUnitOfWork unitOfWork, IReadOnlyCollection<string> permissions, CancellationToken cancellationToken) =>
        unitOfWork.QueryAsync(DatabaseRole.Kernel, $"{Dated}\nWHERE a.role_id IN (SELECT h.role_id FROM kernel.role_permission h WHERE h.permission_code = ANY(@codes))",
            new Dictionary<string, object?> { ["codes"] = permissions.ToArray() }, ReadDated, cancellationToken);

    /// <summary>The user row FOR SHARE: the status it reads stays until this transaction ends, so DISABLE and ANONYMISE wait (R-SEC-01, P13-7).</summary>
    public static async Task<UserStatus?> LockUserAsync(IUnitOfWork unitOfWork, Guid userId, CancellationToken cancellationToken) =>
        await unitOfWork.ScalarAsync(DatabaseRole.Kernel, "SELECT status FROM kernel.user_account WHERE id = @id FOR SHARE", Id(userId), cancellationToken) is string status ? Enum.Parse<UserStatus>(status) : null;

    /// <summary>The role row FOR SHARE, after the user row (P13-7); false when the role does not exist.</summary>
    public static async Task<bool> LockRoleAsync(IUnitOfWork unitOfWork, Guid roleId, CancellationToken cancellationToken) =>
        await unitOfWork.ScalarAsync(DatabaseRole.Kernel, "SELECT id FROM kernel.role WHERE id = @id FOR SHARE", Id(roleId), cancellationToken) is not null;

    /// <summary>The company row FOR SHARE (lock order, class 1b), after the user and the role row: its status and time zone stay until this transaction ends.</summary>
    public static async Task<(CompanyStatus Status, string TimeZone)?> LockCompanyAsync(IUnitOfWork unitOfWork, Guid companyId, CancellationToken cancellationToken)
    {
        IReadOnlyList<(CompanyStatus, string)> rows = await unitOfWork.QueryAsync(DatabaseRole.Kernel, "SELECT status, time_zone FROM kernel.company WHERE id = @id FOR SHARE", Id(companyId),
            reader => (Enum.Parse<CompanyStatus>(reader.GetString(0)), reader.GetString(1)), cancellationToken);
        return rows.Count == 0 ? null : rows[0];
    }

    public static async Task<Guid?> SiteCompanyAsync(IUnitOfWork unitOfWork, Guid siteId, CancellationToken cancellationToken) =>
        await unitOfWork.ScalarAsync(DatabaseRole.Kernel, "SELECT company_id FROM kernel.site WHERE id = @id", Id(siteId), cancellationToken) as Guid?;

    public static async Task<Guid?> CompanyIdByCodeAsync(IUnitOfWork unitOfWork, Code code, CancellationToken cancellationToken) =>
        await unitOfWork.ScalarAsync(DatabaseRole.Kernel, "SELECT id FROM kernel.company WHERE code = @code", new Dictionary<string, object?> { ["code"] = code.Value }, cancellationToken) as Guid?;

    public static async Task<string> CompanyTimeZoneAsync(IUnitOfWork unitOfWork, Guid companyId, CancellationToken cancellationToken) =>
        await unitOfWork.ScalarAsync(DatabaseRole.Kernel, "SELECT time_zone FROM kernel.company WHERE id = @id", Id(companyId), cancellationToken) as string
            ?? throw new InvalidOperationException($"Company {companyId} of a role assignment does not exist; the foreign key forbids that.");

    public static Task InsertAsync(IUnitOfWork unitOfWork, RoleAssignmentView assignment, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            """
            INSERT INTO kernel.role_assignment (id, user_id, role_id, company_id, site_id, valid_from, valid_to, assigned_by, created_at, created_by, updated_at, updated_by, version)
            VALUES (@id, @user, @role, @company, @site, @from, @to, @assignedBy, @now, @by, @now, @by, @version)
            """,
            new Dictionary<string, object?>
            {
                ["id"] = assignment.Id,
                ["user"] = assignment.UserId,
                ["role"] = assignment.RoleId,
                ["company"] = assignment.CompanyId,
                ["site"] = assignment.SiteId,
                ["from"] = assignment.ValidFrom.Value,
                ["to"] = assignment.ValidTo?.Value,
                ["assignedBy"] = assignment.AssignedBy,
                ["now"] = now,
                ["by"] = by.Value,
                ["version"] = assignment.Version,
            },
            cancellationToken);

    /// <summary>Lock class 1 of ROLE_ASSIGNMENT.END (R-LED-08): the versioned UPDATE of valid_to; 0 rows means the version is stale (R-API-02).</summary>
    public static Task<int> EndAsync(IUnitOfWork unitOfWork, RoleAssignmentView assignment, long expectedVersion, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            "UPDATE kernel.role_assignment SET valid_to = @to, updated_at = @now, updated_by = @by, version = @version WHERE id = @id AND version = @expected",
            new Dictionary<string, object?> { ["id"] = assignment.Id, ["to"] = assignment.ValidTo!.Value.Value, ["now"] = now, ["by"] = by.Value, ["version"] = assignment.Version, ["expected"] = expectedVersion },
            cancellationToken);
}
