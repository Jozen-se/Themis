using System.Security.Cryptography;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;

namespace Themis.Kernel.Contracts.Documents;

/// <summary>Phase 0 Specification, Attachment: who a file may be shown to (D-89). PersonalData is refused, because a stored file cannot be erased; nothing reads the value yet.</summary>
public enum AttachmentClassification
{
    Internal,
    Customer,
    PersonalData,
}

/// <summary>The owner types an attachment may have (D-89): only a lot in milestone 3 step 4. The table checks the same list.</summary>
public static class AttachmentOwnerTypes
{
    public const string Lot = "Lot";

    public static IReadOnlyList<string> All { get; } = [Lot];
}

/// <summary>The media types an attachment may have, fixed by R-ATT-01; the table checks the same list.</summary>
public static class AttachmentMediaTypes
{
    public const string Pdf = "application/pdf";
    public const string Png = "image/png";
    public const string Jpeg = "image/jpeg";
    public const string Tiff = "image/tiff";

    public static IReadOnlyList<string> All { get; } = [Pdf, Png, Jpeg, Tiff];
}

/// <summary>
/// The content member of ATTACHMENT.CREATE (D-89): a base64 text in the request, decoded once when the request is bound, with the sha256 of
/// the decoded bytes, which stands for the content in the request fingerprint (R-API-04). A text that is not base64 is kept as that state, for
/// the validator to answer. White space inside the base64 is accepted. The text is left out of the pipeline's scan for the NUL character (D-77).
/// </summary>
public sealed class AttachmentContent
{
    private AttachmentContent(ReadOnlyMemory<byte> bytes, string sha256, bool isBase64)
    {
        Bytes = bytes;
        Sha256 = sha256;
        IsBase64 = isBase64;
    }

    /// <summary>A text that is not base64: no bytes and no checksum.</summary>
    public static AttachmentContent NotBase64 { get; } = new(default, string.Empty, isBase64: false);

    public ReadOnlyMemory<byte> Bytes { get; }

    /// <summary>The sha256 of the decoded bytes, 64 lower-case hexadecimal characters.</summary>
    public string Sha256 { get; }

    public bool IsBase64 { get; }

    public static AttachmentContent From(ReadOnlyMemory<byte> bytes) => new(bytes, Convert.ToHexStringLower(SHA256.HashData(bytes.Span)), isBase64: true);
}

/// <summary>
/// ATTACHMENT.CREATE (milestone 3 step 4; D-89, R-ATT-01): stores a file with its metadata, unbound until a command of its owner binds it. The
/// server computes the sha256 and the size; a sha256 the request sends must match. The media type is one of a fixed list and the first bytes of
/// the content must fit it, which is no check of the content itself. The decoded content holds at most attachment.max_size_mb times 2^20 bytes.
/// The request body holds at most 33,554,432 bytes on this route: 20 MiB of content is 27,962,028 characters of base64, and an encoder that
/// writes + as an escape needs more than the host's own limit. Normal, installation scope.
/// </summary>
[CommandRules("R-ATT-01", "D-89", "D-66")]
[CommandAudits("Attachment")]
[CommandEvents("ATTACHMENT_CREATED")]
[CommandErrors("owner_type_required", "owner_type_not_supported", "file_name_required", "file_name_too_long", "file_name_invalid", "media_type_required", "media_type_not_supported", "classification_required", "classification_not_supported", "content_required", "content_invalid", "content_media_type_mismatch", "sha256_invalid", "sha256_mismatch", "content_too_large")]
[Command("ATTACHMENT.CREATE")]
[RequestBodyLimit(MaxRequestBodyBytes)]
[ScopeKinds(ScopeKind.Installation)]
public sealed record CreateAttachment(
    [property: RequiredMember] string? OwnerType,
    [property: RequiredMember] string? FileName,
    [property: RequiredMember] string? MediaType,
    [property: RequiredMember] AttachmentClassification? Classification,
    [property: RequiredMember] AttachmentContent? Content,
    string? Sha256 = null) : ICommand<AttachmentView>, IScopedRequest
{
    public const long MaxRequestBodyBytes = 33_554_432;

    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>An attachment's metadata as the command and the queries return it (D-89). The storage key is never shown; there is no version, because nothing but the one bind changes the row (R-ATT-01).</summary>
public sealed record AttachmentView(
    Guid Id,
    string OwnerType,
    Guid? OwnerId,
    Guid? CompanyId,
    string FileName,
    string MediaType,
    long SizeBytes,
    string Sha256,
    AttachmentClassification Classification,
    DateTimeOffset CreatedAt,
    Guid CreatedBy,
    DateTimeOffset? BoundAt);

/// <summary>What ATTACHMENT_CREATED carries (D-44, D-66): the file name is a classified field and stays out.</summary>
public sealed record AttachmentCreatedPayload(Guid Id, string OwnerType, string MediaType, long SizeBytes, string Sha256, AttachmentClassification Classification, Guid? CompanyId);

/// <summary>What ATTACHMENT_BOUND carries (D-44, D-89), written by the command of the owner.</summary>
public sealed record AttachmentBoundPayload(Guid Id, string OwnerType, Guid OwnerId);

/// <summary>GET /v1/kernel/attachments/{id} (ATTACHMENT.READ): the metadata; the scope comes from the row, installation for one without a company; an unknown id is 404 (attachment_not_found).</summary>
[Query("ATTACHMENT.READ")]
[ScopeKinds(ScopeKind.Installation, ScopeKind.Company)]
public sealed record GetAttachment(Guid Id) : IQuery<AttachmentView>;

/// <summary>GET /v1/kernel/attachments?ownerType=&amp;ownerId= (ATTACHMENT.READ): the attachments bound to one owner in the order they were created, at most <see cref="Organisation.OrganisationRoutes.ListLimit"/> rows; without an owner it is 400 (owner_type_required, owner_id_required).</summary>
[Query("ATTACHMENT.READ")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record ListAttachments(string? OwnerType = null, Guid OwnerId = default) : IQuery<IReadOnlyList<AttachmentView>>, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>
/// GET /v1/kernel/attachments/{id}/content (ATTACHMENT_CONTENT.READ; D-47, D-89): the file itself, sent as an attachment with its stored media
/// type after its stored sha256 was checked. A mismatch is a 500 and a log line. The scope comes from the row, as in <see cref="GetAttachment"/>.
/// </summary>
[Query("ATTACHMENT_CONTENT.READ")]
[AnswersFile(AttachmentMediaTypes.Pdf, AttachmentMediaTypes.Png, AttachmentMediaTypes.Jpeg, AttachmentMediaTypes.Tiff)]
[ScopeKinds(ScopeKind.Installation, ScopeKind.Company)]
public sealed record GetAttachmentContent(Guid Id) : IQuery<FileContent>;

/// <summary>The attachment routes (milestone 3 step 4; Build Brief, API conventions).</summary>
public static class AttachmentRoutes
{
    public const string Attachments = "/v1/kernel/attachments";
    public const string Attachment = "/v1/kernel/attachments/{id}";
    public const string Content = "/v1/kernel/attachments/{id}/content";

    /// <summary>The command routes the composition root maps through the kernel pipeline.</summary>
    public static IReadOnlyList<ICommandRoute> Commands { get; } = [new CommandRoute<CreateAttachment, AttachmentView>(Attachments)];
}

/// <summary>The two facts a command of an owner needs of an attachment: the owner type, which never changes, and the owner it was bound to when it was read.</summary>
internal sealed record AttachmentReference(Guid Id, string OwnerType, Guid? OwnerId);

/// <summary>
/// How a kernel command binds an attachment to the record it writes (R-ATT-01, D-89), implemented in Themis.Kernel.Documents on the caller's
/// unit of work. Internal on purpose: no module has an owner type yet. The caller reads the attachment first, writes its own row, and
/// then binds, so the lock order is the owner's row before the attachment's (R-LED-08).
/// </summary>
internal interface IAttachmentBinding
{
    /// <summary>The attachment, without a lock; null when it does not exist. Attachments are never deleted and their owner type never changes.</summary>
    Task<AttachmentReference?> FindAsync(IUnitOfWork unitOfWork, Guid id, CancellationToken cancellationToken);

    /// <summary>
    /// Binds the attachment to the owner and writes its audit event and ATTACHMENT_BOUND; one that was bound to this owner already is left
    /// alone, without a write or an event. False when it is bound to another owner, also when that happened after it was read.
    /// </summary>
    Task<bool> BindAsync(ICommandContext context, AttachmentReference attachment, Guid ownerId, CancellationToken cancellationToken);
}
