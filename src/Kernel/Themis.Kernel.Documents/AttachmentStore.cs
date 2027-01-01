using System.Data.Common;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Documents;

/// <summary>Raw SQL on the command's unit of work as themis_kernel (R-DB-01) for the metadata of attachments. The bind is the one update, and nothing here deletes a row (R-ATT-01).</summary>
internal static class AttachmentStore
{
    private const string Columns = "id, owner_type, owner_id, company_id, file_name, media_type, size_bytes, sha256, classification, created_at, created_by, bound_at";

    public static async Task<AttachmentView?> FindAsync(IUnitOfWork unitOfWork, Guid id, CancellationToken cancellationToken)
    {
        IReadOnlyList<AttachmentView> rows = await unitOfWork.QueryAsync(DatabaseRole.Kernel, $"SELECT {Columns} FROM kernel.attachment WHERE id = @id",
            new Dictionary<string, object?> { ["id"] = id }, Read, cancellationToken);
        return rows.Count == 0 ? null : rows[0];
    }

    public static Task<IReadOnlyList<AttachmentView>> ListAsync(IUnitOfWork unitOfWork, string ownerType, Guid ownerId, int limit, CancellationToken cancellationToken) =>
        unitOfWork.QueryAsync(DatabaseRole.Kernel, $"SELECT {Columns} FROM kernel.attachment WHERE owner_type = @type AND owner_id = @owner ORDER BY created_at, id LIMIT @limit",
            new Dictionary<string, object?> { ["type"] = ownerType, ["owner"] = ownerId, ["limit"] = limit }, Read, cancellationToken);

    public static Task InsertAsync(IUnitOfWork unitOfWork, AttachmentView attachment, string storageKey, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            """
            INSERT INTO kernel.attachment (id, owner_type, company_id, file_name, media_type, size_bytes, sha256, storage_key, classification, created_at, created_by)
            VALUES (@id, @type, @company::uuid, @name, @media, @size, @sha, @key, @classification, @now, @by)
            """,
            new Dictionary<string, object?>
            {
                ["id"] = attachment.Id,
                ["type"] = attachment.OwnerType,
                ["company"] = attachment.CompanyId,
                ["name"] = attachment.FileName,
                ["media"] = attachment.MediaType,
                ["size"] = attachment.SizeBytes,
                ["sha"] = attachment.Sha256,
                ["key"] = storageKey,
                ["classification"] = attachment.Classification.ToString(),
                ["now"] = attachment.CreatedAt,
                ["by"] = attachment.CreatedBy,
            },
            cancellationToken);

    /// <summary>
    /// The one-time bind (R-ATT-01): 0 rows means the attachment is bound already. A second command that names the same attachment waits here
    /// on the row, reads owner_id again after the first one commits, and changes nothing.
    /// </summary>
    public static async Task<bool> BindAsync(IUnitOfWork unitOfWork, Guid id, Guid ownerId, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        await unitOfWork.ExecuteAsync(DatabaseRole.Kernel, "UPDATE kernel.attachment SET owner_id = @owner, bound_at = @now, bound_by = @by WHERE id = @id AND owner_id IS NULL",
            new Dictionary<string, object?> { ["id"] = id, ["owner"] = ownerId, ["now"] = now, ["by"] = by.Value }, cancellationToken) == 1;

    private static AttachmentView Read(DbDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetString(1),
        reader.IsDBNull(2) ? null : reader.GetGuid(2),
        reader.IsDBNull(3) ? null : reader.GetGuid(3),
        reader.GetString(4),
        reader.GetString(5),
        reader.GetInt64(6),
        reader.GetString(7),
        Enum.Parse<AttachmentClassification>(reader.GetString(8)),
        reader.GetFieldValue<DateTimeOffset>(9),
        reader.GetGuid(10),
        reader.IsDBNull(11) ? null : reader.GetFieldValue<DateTimeOffset>(11));
}

/// <summary>
/// Where the bytes of an attachment are kept (S4-2, D-89). The key is formed before the metadata row is written, because that row never
/// changes afterwards, and is stored with it. One implementation in milestone 3 step 4, in the command's own transaction; another one has to
/// say how it holds that.
/// </summary>
internal interface IAttachmentContentStore
{
    string KeyFor(Guid attachmentId);

    Task WriteAsync(IUnitOfWork unitOfWork, string storageKey, Guid? companyId, ReadOnlyMemory<byte> content, CancellationToken cancellationToken);

    /// <summary>The bytes, or null when the store has none under the key.</summary>
    Task<byte[]?> ReadAsync(IUnitOfWork unitOfWork, string storageKey, CancellationToken cancellationToken);
}

/// <summary>The bytes in kernel.attachment_content, one row per attachment with the attachment's company (D-79, D-89); the storage key is the attachment's id.</summary>
internal sealed class PostgresAttachmentContentStore : IAttachmentContentStore
{
    public string KeyFor(Guid attachmentId) => attachmentId.ToString();

    public Task WriteAsync(IUnitOfWork unitOfWork, string storageKey, Guid? companyId, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(unitOfWork);
        return unitOfWork.ExecuteAsync(DatabaseRole.Kernel, "INSERT INTO kernel.attachment_content (attachment_id, company_id, content) VALUES (@id, @company::uuid, @content)",
            new Dictionary<string, object?> { ["id"] = Guid.Parse(storageKey), ["company"] = companyId, ["content"] = content }, cancellationToken);
    }

    public async Task<byte[]?> ReadAsync(IUnitOfWork unitOfWork, string storageKey, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(unitOfWork);
        return await unitOfWork.ScalarAsync(DatabaseRole.Kernel, "SELECT content FROM kernel.attachment_content WHERE attachment_id = @id",
            new Dictionary<string, object?> { ["id"] = Guid.Parse(storageKey) }, cancellationToken) as byte[];
    }
}
