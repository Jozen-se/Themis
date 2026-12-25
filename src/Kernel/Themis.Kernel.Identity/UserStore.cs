using System.Data.Common;
using Themis.Kernel.Contracts.Identity;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Identity;

/// <summary>A User row as the commands work on it.</summary>
internal sealed record UserRow(Guid Id, string ExternalSubject, string DisplayName, string? Email, bool IsServiceAccount, UserStatus Status, DateTimeOffset? AnonymisedAt, long Version)
{
    public UserView ToView() => new(Id, ExternalSubject, DisplayName, Email, IsServiceAccount, Status, AnonymisedAt, Version);

    public UserEventPayload ToPayload() => new(Id, Status, IsServiceAccount);
}

/// <summary>
/// Raw SQL of the user commands and reads (milestone 2 step 13; D-78, P13-5) on the command's unit of work as themis_kernel
/// (R-DB-01). Lock class 1 is the user row, always by a versioned UPDATE (R-API-02). Nothing here deletes a row (R-MD-03).
/// </summary>
internal static class UserStore
{
    /// <summary>The fixed name ANONYMISE writes in place of the display name (D-73).</summary>
    public const string AnonymisedName = "Anonymised user";

    /// <summary>What the subject of an anonymised user starts with. USER.CREATE refuses it, so that no user can take the subject another one gets when it is erased (D-73).</summary>
    public const string AnonymisedSubjectPrefix = "anonymised:";

    /// <summary>The subject an anonymised user gets; the id keeps it unique.</summary>
    public static string AnonymisedSubject(Guid id) => $"{AnonymisedSubjectPrefix}{id}";

    private const string Columns = "id, external_subject, display_name, email, is_service_account, status, anonymised_at, version";

    private static UserRow Read(DbDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetString(1),
        reader.GetString(2),
        reader.IsDBNull(3) ? null : reader.GetString(3),
        reader.GetBoolean(4),
        Enum.Parse<UserStatus>(reader.GetString(5)),
        reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6),
        reader.GetInt64(7));

    public static async Task<UserRow?> FindAsync(IUnitOfWork unitOfWork, Guid id, CancellationToken cancellationToken)
    {
        IReadOnlyList<UserRow> rows = await unitOfWork.QueryAsync(DatabaseRole.Kernel, $"SELECT {Columns} FROM kernel.user_account WHERE id = @id", new Dictionary<string, object?> { ["id"] = id }, Read, cancellationToken);
        return rows.Count == 0 ? null : rows[0];
    }

    public static async Task<Guid?> FindIdBySubjectAsync(IUnitOfWork unitOfWork, string externalSubject, CancellationToken cancellationToken) =>
        await unitOfWork.ScalarAsync(DatabaseRole.Kernel, "SELECT id FROM kernel.user_account WHERE external_subject = @subject", new Dictionary<string, object?> { ["subject"] = externalSubject }, cancellationToken) as Guid?;

    /// <summary>The users in order of id, those after the given one, at most <paramref name="limit"/> rows. A filter not given is a clause left out, not a null parameter (42P08).</summary>
    public static Task<IReadOnlyList<UserRow>> ListAsync(IUnitOfWork unitOfWork, Guid? after, int limit, CancellationToken cancellationToken)
    {
        Dictionary<string, object?> parameters = new() { ["limit"] = limit };
        string where = string.Empty;
        if (after is { } last)
        {
            parameters["after"] = last;
            where = " WHERE id > @after";
        }

        return unitOfWork.QueryAsync(DatabaseRole.Kernel, $"SELECT {Columns} FROM kernel.user_account{where} ORDER BY id LIMIT @limit", parameters, Read, cancellationToken);
    }

    public static Task InsertAsync(IUnitOfWork unitOfWork, UserRow user, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            """
            INSERT INTO kernel.user_account (id, external_subject, display_name, email, is_service_account, status, created_at, created_by, updated_at, updated_by, version)
            VALUES (@id, @subject, @name, @email, @isServiceAccount, @status, @now, @by, @now, @by, @version)
            """,
            new Dictionary<string, object?>
            {
                ["id"] = user.Id,
                ["subject"] = user.ExternalSubject,
                ["name"] = user.DisplayName,
                ["email"] = user.Email,
                ["isServiceAccount"] = user.IsServiceAccount,
                ["status"] = user.Status.ToString(),
                ["now"] = now,
                ["by"] = by.Value,
                ["version"] = user.Version,
            },
            cancellationToken);

    /// <summary>
    /// Lock class 1 of every command on an existing user (R-LED-08): the versioned UPDATE of the fields the commands change; 0 rows
    /// means the version is stale (R-API-02). It never writes the subject, the one column of a unique key.
    /// </summary>
    public static Task<int> UpdateAsync(IUnitOfWork unitOfWork, UserRow user, long expectedVersion, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            "UPDATE kernel.user_account SET display_name = @name, email = @email, status = @status, updated_at = @now, updated_by = @by, version = @version WHERE id = @id AND version = @expected",
            new Dictionary<string, object?>
            {
                ["id"] = user.Id,
                ["name"] = user.DisplayName,
                ["email"] = user.Email,
                ["status"] = user.Status.ToString(),
                ["now"] = now,
                ["by"] = by.Value,
                ["version"] = user.Version,
                ["expected"] = expectedVersion,
            },
            cancellationToken);

    /// <summary>ANONYMISE's effects on the user row (D-73), after its class 1 update and its guards: the fixed name, no email, the replaced subject and anonymised_at.</summary>
    public static async Task AnonymiseAsync(IUnitOfWork unitOfWork, Guid id, DateTimeOffset now, CancellationToken cancellationToken)
    {
        int rows = await unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            "UPDATE kernel.user_account SET external_subject = @subject, display_name = @name, email = NULL, anonymised_at = @now WHERE id = @id AND anonymised_at IS NULL",
            new Dictionary<string, object?> { ["id"] = id, ["subject"] = AnonymisedSubject(id), ["name"] = AnonymisedName, ["now"] = now },
            cancellationToken);
        if (rows != 1)
        {
            throw new InvalidOperationException($"User {id} changed under its own row lock; the guards found it not anonymised (D-73).");
        }
    }

    /// <summary>ANONYMISE (D-66, D-73): every PersonalDataValue row of the user loses its value and gets erased_at in one statement, as PARTY.ANONYMISE does.</summary>
    public static Task<int> EraseValuesAsync(IUnitOfWork unitOfWork, Guid id, DateTimeOffset now, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            "UPDATE kernel.personal_data_value SET value = NULL, erased_at = @now WHERE entity_type = @entityType AND entity_id = @id AND erased_at IS NULL",
            new Dictionary<string, object?> { ["id"] = id, ["entityType"] = PersonalDataRegistry.UserEntity, ["now"] = now },
            cancellationToken);
}
