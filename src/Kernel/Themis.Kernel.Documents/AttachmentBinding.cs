using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Messaging;
using Themis.Kernel.Contracts.Persistence;

namespace Themis.Kernel.Documents;

/// <summary>The bind of R-ATT-01 (D-89) for the commands of every owner type: see <see cref="IAttachmentBinding"/>. It hands the connection back without a role (RR-62).</summary>
internal sealed class AttachmentBinding : IAttachmentBinding
{
    private readonly IAttachmentBindSeam _seam;

    public AttachmentBinding(IAttachmentBindSeam seam)
    {
        _seam = seam;
    }

    public Task<AttachmentReference?> FindAsync(IUnitOfWork unitOfWork, Guid id, CancellationToken cancellationToken) =>
        FindCoreAsync(unitOfWork, id, cancellationToken).ThenResetRoleAsync(unitOfWork, cancellationToken);

    public Task<bool> BindAsync(ICommandContext context, AttachmentReference attachment, Guid ownerId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(attachment);
        return BindCoreAsync(context, attachment, ownerId, cancellationToken).ThenResetRoleAsync(context.UnitOfWork, cancellationToken);
    }

    private static async Task<AttachmentReference?> FindCoreAsync(IUnitOfWork unitOfWork, Guid id, CancellationToken cancellationToken) =>
        await AttachmentStore.FindAsync(unitOfWork, id, cancellationToken) is { } attachment ? new AttachmentReference(attachment.Id, attachment.OwnerType, attachment.OwnerId) : null;

    private async Task<bool> BindCoreAsync(ICommandContext context, AttachmentReference attachment, Guid ownerId, CancellationToken cancellationToken)
    {
        if (attachment.OwnerId == ownerId)
        {
            return true;
        }

        if (!await AttachmentStore.BindAsync(context.UnitOfWork, attachment.Id, ownerId, context.Now, context.Principal.UserId, cancellationToken))
        {
            return false;
        }

        await _seam.AfterBindAsync(attachment.Id, ownerId, cancellationToken);
        context.Audit.Record(Attachments.Entity, attachment.Id, new Dictionary<string, FieldChange>(StringComparer.Ordinal) { ["ownerId"] = new(null, ownerId.ToString()) });
        // Every attachment of milestone 3 step 4 is installation-wide, so the event names no company (D-50, D-89).
        context.Outbox.Publish(EventNames.AttachmentBound, EventNames.DefaultSchemaVersion, Attachments.AggregateType, attachment.Id, companyId: null, new AttachmentBoundPayload(attachment.Id, attachment.OwnerType, ownerId));
        return true;
    }
}

/// <summary>
/// A test seam (Build Brief, Test seams; docs/development/test-seams.md), milestone 3 step 4: called once after a command bound an attachment,
/// while it holds the attachment's row, so the race tests can hold it there while a second command names the same attachment (R-ATT-01).
/// Internal to the documents capability; the production registration does nothing.
/// </summary>
internal interface IAttachmentBindSeam
{
    Task AfterBindAsync(Guid attachmentId, Guid ownerId, CancellationToken cancellationToken);
}

/// <summary>The production seam: nothing happens.</summary>
internal sealed class NoAttachmentBindSeam : IAttachmentBindSeam
{
    public Task AfterBindAsync(Guid attachmentId, Guid ownerId, CancellationToken cancellationToken) => Task.CompletedTask;
}
