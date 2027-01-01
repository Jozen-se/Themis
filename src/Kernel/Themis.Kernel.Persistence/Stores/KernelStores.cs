using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Persistence.Entities;
using Themis.Kernel.Persistence.PersonalData;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Persistence.Stores;

/// <summary>Idempotency records on the command's unit of work, written as themis_kernel (R-API-01, R-API-04).</summary>
internal sealed class KernelIdempotencyStore : IIdempotencyStore
{
    private static readonly JsonSerializerOptions ResponseJson = new(JsonSerializerDefaults.Web);

    public async Task<StoredIdempotencyRecord?> FindAsync(IKernelUnitOfWork unitOfWork, UserId userId, IdempotencyKey key, CancellationToken cancellationToken)
    {
        await using KernelDbContext context = KernelDbContextFactory.OnUnitOfWork(unitOfWork);
        string keyValue = key.Value;
        IdempotencyRecord? record = await context.IdempotencyRecords.AsNoTracking()
            .SingleOrDefaultAsync(r => r.UserId == userId.Value && r.Key == keyValue, cancellationToken);
        if (record is null)
        {
            return null;
        }

        StoredResponse stored = JsonSerializer.Deserialize<StoredResponse>(record.Response, ResponseJson)
            ?? throw new InvalidOperationException("Stored idempotency response is unreadable.");
        return new StoredIdempotencyRecord(key, userId, record.CommandName, record.RequestHash,
            new CommandResponse(stored.StatusCode, stored.ContentType, stored.Body, Replayed: true, stored.Version), record.ExpiresAt);
    }

    public async Task AddAsync(IKernelUnitOfWork unitOfWork, StoredIdempotencyRecord record, CancellationToken cancellationToken)
    {
        await using KernelDbContext context = KernelDbContextFactory.OnUnitOfWork(unitOfWork);
        context.IdempotencyRecords.Add(new IdempotencyRecord
        {
            UserId = record.UserId.Value,
            Key = record.Key.Value,
            CommandName = record.CommandName,
            RequestHash = record.RequestHash,
            Response = JsonSerializer.Serialize(new StoredResponse(record.Response.StatusCode, record.Response.ContentType, record.Response.Body, record.Response.Version), ResponseJson),
            ExpiresAt = record.ExpiresAt,
        });
        await context.SaveChangesAsync(cancellationToken);
    }

    public async Task DeleteAsync(IKernelUnitOfWork unitOfWork, UserId userId, IdempotencyKey key, CancellationToken cancellationToken)
    {
        // RR-42: themis_kernel holds DELETE on idempotency records for exactly this (privilege matrix, R-API-01).
        await unitOfWork.ExecuteAsync(DatabaseRole.Kernel, "DELETE FROM kernel.idempotency_record WHERE user_id = @user AND key = @key",
            new Dictionary<string, object?> { ["user"] = userId.Value, ["key"] = key.Value }, cancellationToken);
    }

    private sealed record StoredResponse(int StatusCode, string ContentType, string Body, long? Version);
}

/// <summary>The status of the one Installation row (D-78), read as themis_kernel; the database holds at most one row (ux_installation_single).</summary>
internal sealed class KernelInstallationStatusStore : IInstallationStatusStore
{
    public async Task<InstallationStatus?> FindAsync(IKernelUnitOfWork unitOfWork, CancellationToken cancellationToken) =>
        await unitOfWork.ScalarAsync(DatabaseRole.Kernel, "SELECT status FROM kernel.installation", null, cancellationToken) is string status
            ? Enum.Parse<InstallationStatus>(status)
            : null;
}

/// <summary>
/// Audit events on the command's unit of work, insert only (R-AUD-01, R-LED-06), each carrying the command id (D-51). Since
/// milestone 2 step 8a every entry's changes go through the reference function, so each field the personal data catalogue
/// lists, the kernel's and since milestone 3 step 5 the modules', is stored as a reference to its PersonalDataValue row, written in the same transaction (D-66, D-73, P8-3).
/// </summary>
internal sealed class KernelAuditStore : IAuditStore
{
    private readonly PersonalDataCatalogue _classified;

    public KernelAuditStore(PersonalDataCatalogue classified)
    {
        _classified = classified;
    }

    public async Task AddAsync(IKernelUnitOfWork unitOfWork, ICommandContext commandContext, string commandName, IReadOnlyList<AuditEntry> entries, CancellationToken cancellationToken)
    {
        if (entries.Count == 0)
        {
            return;
        }

        await using KernelDbContext context = KernelDbContextFactory.OnUnitOfWork(unitOfWork);
        foreach (AuditEntry entry in entries)
        {
            context.AuditEvents.Add(new AuditEvent
            {
                Id = EntityId.New(),
                CommandId = commandContext.CommandId.Value,
                OccurredAt = commandContext.Now,
                UserId = commandContext.Principal.UserId.Value,
                CommandName = commandName,
                EntityType = entry.EntityType,
                EntityId = entry.EntityId,
                // D-66, P8-3: the one reference function, for every entry; no handler marks a field.
                Changes = PersonalDataReferences.ChangesJsonWithReferences(context, _classified, entry.EntityType, entry.EntityId, entry.Changes, commandContext.Now),
                IdempotencyKey = commandContext.IdempotencyKey.Value,
                CorrelationId = commandContext.CorrelationId.Value,
            });
        }

        await context.SaveChangesAsync(cancellationToken);
    }
}

/// <summary>
/// Outbox events on the command's unit of work, in the same transaction as the change (D-44), each with the full
/// envelope (D-50): the publisher's aggregate type, aggregate id and company, and the command's occurrence time,
/// name and correlation id. The idempotency key and the user are not written.
/// </summary>
internal sealed class KernelOutboxStore : IOutboxStore
{
    public async Task AddAsync(IKernelUnitOfWork unitOfWork, ICommandContext commandContext, string commandName, IReadOnlyList<OutboxEntry> entries, CancellationToken cancellationToken)
    {
        if (entries.Count == 0)
        {
            return;
        }

        await using KernelDbContext context = KernelDbContextFactory.OnUnitOfWork(unitOfWork);
        foreach (OutboxEntry entry in entries)
        {
            context.OutboxEvents.Add(new OutboxEvent
            {
                Id = EntityId.New(),
                EventType = entry.EventType,
                SchemaVersion = entry.SchemaVersion,
                AggregateType = entry.AggregateType,
                AggregateId = entry.AggregateId,
                CompanyId = entry.CompanyId,
                CommandName = commandName,
                CorrelationId = commandContext.CorrelationId.Value,
                Payload = entry.PayloadJson,
                OccurredAt = commandContext.Now,
            });
        }

        await context.SaveChangesAsync(cancellationToken);
    }
}
