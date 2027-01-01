using System.Globalization;
using System.Security.Cryptography;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Messaging;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Contracts.Settings;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Documents;

/// <summary>The codes, limits and first-byte signatures of the attachment commands (milestone 3 step 4; D-89, R-ATT-01).</summary>
internal static class Attachments
{
    public const string AggregateType = "ATTACHMENT";
    public const string Entity = PersonalDataRegistry.AttachmentEntity;
    public const string NotFound = "attachment_not_found";
    public const int FileNameMaxLength = 200;

    /// <summary>S4-4 (D-89): 1 MB of attachment.max_size_mb is 2^20 bytes of the decoded content.</summary>
    public const long BytesPerMegabyte = 1_048_576;

    public static Dictionary<string, string> Field(string name) => new(StringComparer.Ordinal) { ["field"] = name };

    public static Error NotFoundError(Guid id) => Error.NotFound(NotFound, $"Attachment {id} does not exist.");

    public static Error Required(string code, string field) => Error.Validation(code, $"An attachment names its {field}.", details: Field(field));

    public static Error? CheckOwnerType(string? ownerType) =>
        string.IsNullOrWhiteSpace(ownerType)
            ? Required("owner_type_required", "ownerType")
            : AttachmentOwnerTypes.All.Contains(ownerType, StringComparer.Ordinal)
                ? null
                : Error.Validation("owner_type_not_supported", $"The owner type of an attachment is one of {string.Join(", ", AttachmentOwnerTypes.All)}.", details: Field("ownerType"));

    /// <summary>R-ATT-01: the first bytes of the content fit the media type. It says nothing about the rest of the file.</summary>
    public static bool FitsMediaType(ReadOnlySpan<byte> content, string mediaType) => mediaType switch
    {
        AttachmentMediaTypes.Pdf => content.StartsWith("%PDF-"u8),
        AttachmentMediaTypes.Png => content.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]),
        AttachmentMediaTypes.Jpeg => content.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]),
        AttachmentMediaTypes.Tiff => content.StartsWith((ReadOnlySpan<byte>)[0x49, 0x49, 0x2A, 0x00]) || content.StartsWith((ReadOnlySpan<byte>)[0x4D, 0x4D, 0x00, 0x2A]),
        _ => false,
    };

    /// <summary>A file name is a name, not a path, and is safe inside a quoted header value: no separator, no double quote, no control character (D-89).</summary>
    public static bool IsValidFileName(string fileName) => !fileName.Any(character => character is '/' or '\\' or '"' || char.IsControl(character));

    /// <summary>64 lower-case hexadecimal characters.</summary>
    public static bool IsSha256(string text) => text.Length == 64 && text.All(char.IsAsciiHexDigitLower);
}

/// <summary>ATTACHMENT.CREATE's checks before the transaction (RR-51; D-89), every one a 400 without a rule ID and without a stored result.</summary>
internal sealed class CreateAttachmentValidator : ICommandValidator<CreateAttachment>
{
    public IEnumerable<Error> Validate(CreateAttachment command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (Attachments.CheckOwnerType(command.OwnerType) is { } ownerType)
        {
            yield return ownerType;
        }

        foreach (Error error in CheckFileName(command.FileName))
        {
            yield return error;
        }

        bool mediaTypeKnown = AttachmentMediaTypes.All.Contains(command.MediaType, StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(command.MediaType))
        {
            yield return Attachments.Required("media_type_required", "mediaType");
        }
        else if (!mediaTypeKnown)
        {
            yield return Error.Validation("media_type_not_supported", $"The media type of an attachment is one of {string.Join(", ", AttachmentMediaTypes.All)}.", details: Attachments.Field("mediaType"));
        }

        if (command.Classification is null)
        {
            yield return Attachments.Required("classification_required", "classification");
        }
        else if (command.Classification == AttachmentClassification.PersonalData)
        {
            yield return Error.Validation("classification_not_supported", "A file classified as personal data is not accepted, because a stored file cannot be erased (D-89).", details: Attachments.Field("classification"));
        }

        if (command.Content is null or { IsBase64: true, Bytes.IsEmpty: true })
        {
            yield return Attachments.Required("content_required", "content");
        }
        else if (!command.Content.IsBase64)
        {
            yield return Error.Validation("content_invalid", "The content is not base64 text.", details: Attachments.Field("content"));
        }
        else if (mediaTypeKnown && !Attachments.FitsMediaType(command.Content.Bytes.Span, command.MediaType!))
        {
            yield return Error.Validation("content_media_type_mismatch", $"The first bytes of the content are not those of {command.MediaType}.", details: Attachments.Field("content"));
        }

        if (command.Sha256 is not { } sha256)
        {
            yield break;
        }

        if (!Attachments.IsSha256(sha256))
        {
            yield return Error.Validation("sha256_invalid", "A sha256 is 64 lower-case hexadecimal characters.", details: Attachments.Field("sha256"));
        }
        else if (command.Content is { IsBase64: true, Bytes.IsEmpty: false } content && !string.Equals(content.Sha256, sha256, StringComparison.Ordinal))
        {
            yield return Error.Validation("sha256_mismatch", "The sha256 of the content is not the one in the request.", details: Attachments.Field("sha256"));
        }
    }

    private static IEnumerable<Error> CheckFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            yield return Attachments.Required("file_name_required", "fileName");
            yield break;
        }

        string trimmed = fileName.Trim();
        if (trimmed.Length > Attachments.FileNameMaxLength)
        {
            yield return Error.Validation("file_name_too_long", $"A file name holds at most {Attachments.FileNameMaxLength} characters.", details: Attachments.Field("fileName"));
        }

        if (!Attachments.IsValidFileName(trimmed))
        {
            yield return Error.Validation("file_name_invalid", "A file name holds no path separator, double quote or control character.", details: Attachments.Field("fileName"));
        }
    }
}

/// <summary>
/// ATTACHMENT.CREATE (D-89, R-ATT-01): the size limit in force, read in this transaction, then the metadata row, unbound and without a company,
/// and its bytes through the content store. It locks nothing but what it inserts.
/// </summary>
internal sealed class CreateAttachmentHandler : ICommandHandler<CreateAttachment, AttachmentView>
{
    private readonly ISettingsReader _settings;
    private readonly IAttachmentContentStore _contents;

    public CreateAttachmentHandler(ISettingsReader settings, IAttachmentContentStore contents)
    {
        _settings = settings;
        _contents = contents;
    }

    public async Task<Result<AttachmentView>> HandleAsync(CreateAttachment command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;
        AttachmentContent content = command.Content!;
        int megabytes = await _settings.GetIntegerAsync(unitOfWork, SettingKeys.AttachmentMaxSizeMb, SettingTarget.Installation, cancellationToken);
        if (content.Bytes.Length > megabytes * Attachments.BytesPerMegabyte)
        {
            return Error.Validation("content_too_large", $"The content holds {content.Bytes.Length} bytes; an attachment holds at most {megabytes} MB of {Attachments.BytesPerMegabyte} bytes.", details: Attachments.Field("content"));
        }

        AttachmentView attachment = new(EntityId.New(), command.OwnerType!, OwnerId: null, CompanyId: null, command.FileName!.Trim(), command.MediaType!, content.Bytes.Length, content.Sha256, command.Classification!.Value, context.Now, context.Principal.UserId.Value, BoundAt: null);
        string storageKey = _contents.KeyFor(attachment.Id);
        await AttachmentStore.InsertAsync(unitOfWork, attachment, storageKey, cancellationToken);
        await _contents.WriteAsync(unitOfWork, storageKey, attachment.CompanyId, content.Bytes, cancellationToken);

        // R-AUD-01: the file name is a classified field, so the audit event keeps a reference to it (D-66); the event leaves it out (D-44).
        Dictionary<string, FieldChange> changes = new(StringComparer.Ordinal)
        {
            ["ownerType"] = new(null, attachment.OwnerType),
            ["fileName"] = new(null, attachment.FileName),
            ["mediaType"] = new(null, attachment.MediaType),
            ["sizeBytes"] = new(null, attachment.SizeBytes.ToString(CultureInfo.InvariantCulture)),
            ["sha256"] = new(null, attachment.Sha256),
            ["classification"] = new(null, attachment.Classification.ToString()),
        };
        if (attachment.CompanyId is { } company)
        {
            changes["companyId"] = new(null, company.ToString());
        }

        context.Audit.Record(Attachments.Entity, attachment.Id, changes);
        context.Outbox.Publish(EventNames.Generated(Attachments.AggregateType, "CREATE"), EventNames.DefaultSchemaVersion, Attachments.AggregateType, attachment.Id, attachment.CompanyId,
            new AttachmentCreatedPayload(attachment.Id, attachment.OwnerType, attachment.MediaType, attachment.SizeBytes, attachment.Sha256, attachment.Classification, attachment.CompanyId));
        return attachment;
    }
}

/// <summary>Build Brief, Authorisation (S4-7, D-89): the reads by id take their scope from the row, installation when it has no company; a row that does not exist is a 404.</summary>
internal sealed class AttachmentScopeResolver : IScopeResolver<GetAttachment>, IScopeResolver<GetAttachmentContent>
{
    public Task<Result<RequestScope>> ResolveAsync(GetAttachment request, IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ResolveAsync(request.Id, unitOfWork, cancellationToken);
    }

    public Task<Result<RequestScope>> ResolveAsync(GetAttachmentContent request, IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ResolveAsync(request.Id, unitOfWork, cancellationToken);
    }

    private static async Task<Result<RequestScope>> ResolveAsync(Guid id, IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        AttachmentView? attachment = await AttachmentStore.FindAsync(unitOfWork, id, cancellationToken);
        return attachment is null
            ? Attachments.NotFoundError(id)
            : attachment.CompanyId is { } company ? RequestScope.ForCompany(company) : RequestScope.Installation;
    }
}

/// <summary>GET one attachment's metadata (ATTACHMENT.READ): 404 when it does not exist.</summary>
internal sealed class GetAttachmentHandler : IQueryHandler<GetAttachment, AttachmentView>
{
    public async Task<Result<AttachmentView>> HandleAsync(GetAttachment query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        AttachmentView? attachment = await AttachmentStore.FindAsync(context.UnitOfWork, query.Id, cancellationToken);
        return attachment is null ? Attachments.NotFoundError(query.Id) : attachment;
    }
}

/// <summary>GET the attachments bound to one owner (ATTACHMENT.READ), in the order they were created, at most OrganisationRoutes.ListLimit rows.</summary>
internal sealed class ListAttachmentsHandler : IQueryHandler<ListAttachments, IReadOnlyList<AttachmentView>>
{
    public async Task<Result<IReadOnlyList<AttachmentView>>> HandleAsync(ListAttachments query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        if (Attachments.CheckOwnerType(query.OwnerType) is { } ownerType)
        {
            return ownerType;
        }

        return query.OwnerId == Guid.Empty
            ? Error.Validation("owner_id_required", "The attachments are listed for one owner; name it in ownerId.", details: Attachments.Field("ownerId"))
            : Result<IReadOnlyList<AttachmentView>>.Success(await AttachmentStore.ListAsync(context.UnitOfWork, query.OwnerType!, query.OwnerId, OrganisationRoutes.ListLimit, cancellationToken));
    }
}

/// <summary>GET the file (ATTACHMENT_CONTENT.READ, D-47): the stored bytes, only when their sha256 is the stored one (R-ATT-01).</summary>
internal sealed class GetAttachmentContentHandler : IQueryHandler<GetAttachmentContent, FileContent>
{
    private readonly IAttachmentContentStore _contents;

    public GetAttachmentContentHandler(IAttachmentContentStore contents)
    {
        _contents = contents;
    }

    public async Task<Result<FileContent>> HandleAsync(GetAttachmentContent query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        AttachmentView? attachment = await AttachmentStore.FindAsync(context.UnitOfWork, query.Id, cancellationToken);
        if (attachment is null)
        {
            return Attachments.NotFoundError(query.Id);
        }

        byte[]? bytes = await _contents.ReadAsync(context.UnitOfWork, _contents.KeyFor(attachment.Id), cancellationToken);
        if (bytes is null || !string.Equals(Convert.ToHexStringLower(SHA256.HashData(bytes)), attachment.Sha256, StringComparison.Ordinal))
        {
            // R-ATT-01: an error of the installation, not of the request: the dispatcher logs it and the answer is a 500 without a code. The file name is personal data and stays out of the log (D-66).
            throw new InvalidDataException($"The stored content of attachment {attachment.Id} is missing or does not have the stored sha256 (R-ATT-01).");
        }

        return new FileContent(bytes, attachment.MediaType, attachment.FileName);
    }
}
