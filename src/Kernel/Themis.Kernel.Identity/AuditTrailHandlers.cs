using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Nodes;
using Themis.Kernel.Contracts.Identity;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Identity;

/// <summary>
/// GET the audit events (AUDIT.READ; milestone 2 step 13; R-AUD-01, D-73, D-78, P13-12): the filters are checked, the event the
/// cursor names gives the time to continue after, and one page is read in order of time and id. Every reference to personal data
/// of the page is resolved in one call, which checks AUDIT.READ_PERSONAL_DATA at installation scope; the reference's id is never shown.
/// </summary>
internal sealed class ListAuditEventsHandler : IQueryHandler<ListAuditEvents, AuditEventPage>
{
    private readonly IPersonalDataResolver _personalData;
    private readonly TimeProvider _time;

    public ListAuditEventsHandler(IPersonalDataResolver personalData, TimeProvider time)
    {
        _personalData = personalData;
        _time = time;
    }

    public async Task<Result<AuditEventPage>> HandleAsync(ListAuditEvents query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        Result<int> limit = IdentityValidation.Limit(query.Limit);
        Error[] errors = [.. FilterErrors(query), .. limit.IsFailure ? limit.Errors : []];
        if (errors.Length > 0)
        {
            return Result<AuditEventPage>.Failure(errors);
        }

        DateTimeOffset? afterTime = null;
        if (query.After is { } after)
        {
            afterTime = await AuditTrailStore.TimeOfAsync(context.UnitOfWork, after, cancellationToken);
            if (afterTime is null)
            {
                return Error.Validation(IdentityErrors.AuditCursorUnknown, $"{after} is not an audit event.", details: IdentityValidation.Field("after"));
            }
        }

        // One row more than the page tells whether another page follows.
        IReadOnlyList<StoredAuditEvent> rows = await AuditTrailStore.ListAsync(context.UnitOfWork, query, afterTime, limit.Value + 1, cancellationToken);
        StoredAuditEvent[] page = [.. rows.Take(limit.Value)];
        Guid[] references = [.. page.SelectMany(row => row.Changes.Values).SelectMany(change => new[] { AuditReferences.IdOf(change.Before), AuditReferences.IdOf(change.After) }).OfType<Guid>()];
        IReadOnlyDictionary<Guid, PersonalDataResolution> answers = await _personalData.ResolveAsync(context.UnitOfWork, context.Principal, references, _time.GetUtcNow(), cancellationToken);
        return new AuditEventPage([.. page.Select(row => row.ToView(answers))], rows.Count > page.Length ? page[^1].Id : null);
    }

    private static IEnumerable<Error> FilterErrors(ListAuditEvents query)
    {
        bool hasType = !string.IsNullOrWhiteSpace(query.EntityType);
        if (hasType != query.EntityId is not null)
        {
            yield return Error.Validation(IdentityErrors.AuditEntityIncomplete, "An entity is named by its type and its id together.", details: IdentityValidation.Field(hasType ? "entityId" : "entityType"));
        }
        else if (!hasType && query.UserId is null && query.CommandId is null)
        {
            yield return Error.Validation(IdentityErrors.AuditFilterRequired, "Name an entity (entityType and entityId), a user (userId) or a command (commandId).");
        }

        if (query.From is { } from && query.To is { } to && to < from)
        {
            yield return Error.Validation(IdentityErrors.AuditRangeInvalid, "The end of the range is before its start.", details: IdentityValidation.Field("to"));
        }
    }
}

/// <summary>An audit event as read, before and after as stored; no changes and <paramref name="UnreadableChanges"/> when the stored change is not a set of before and after pairs (H1-1, D-80).</summary>
internal sealed record StoredAuditEvent(
    Guid Id,
    DateTimeOffset OccurredAt,
    Guid UserId,
    Guid? CommandId,
    string CommandName,
    string EntityType,
    Guid EntityId,
    IReadOnlyDictionary<string, (JsonNode? Before, JsonNode? After)> Changes,
    bool UnreadableChanges,
    string? IdempotencyKey,
    string? CorrelationId)
{
    public AuditEventView ToView(IReadOnlyDictionary<Guid, PersonalDataResolution> answers) => new(
        Id,
        OccurredAt,
        UserId,
        CommandId,
        CommandName,
        EntityType,
        EntityId,
        Changes.ToDictionary(change => change.Key, change => new AuditChangeView(AuditReferences.Shown(change.Value.Before, answers), AuditReferences.Shown(change.Value.After, answers)), StringComparer.Ordinal),
        IdempotencyKey,
        CorrelationId,
        UnreadableChanges);
}

/// <summary>
/// References to personal data in the stored changes (D-66): the audit store writes a plain value as text and a reference as
/// <c>{"ref": "&lt;row id&gt;"}</c>, so every object is a reference and is never shown as stored.
/// </summary>
internal static class AuditReferences
{
    private const string Reference = "ref";

    public static Guid? IdOf(JsonNode? stored) =>
        stored is JsonObject reference && reference[Reference] is JsonValue text && text.TryGetValue(out string? value) && Guid.TryParse(value, out Guid id) ? id : null;

    /// <summary>The stored value, or for a reference its state (D-73): resolved with the value, restricted, erased, or unavailable when no value row exists.</summary>
    public static JsonNode? Shown(JsonNode? stored, IReadOnlyDictionary<Guid, PersonalDataResolution> answers)
    {
        if (stored is not JsonObject)
        {
            return stored?.DeepClone();
        }

        PersonalDataResolution? answer = IdOf(stored) is { } id ? answers.GetValueOrDefault(id) : null;
        return answer?.State switch
        {
            PersonalDataState.Value => new JsonObject { ["state"] = "resolved", ["value"] = answer.Value },
            PersonalDataState.Restricted => new JsonObject { ["state"] = "restricted" },
            PersonalDataState.Erased => new JsonObject { ["state"] = "erased" },
            _ => new JsonObject { ["state"] = "unavailable" },
        };
    }
}

/// <summary>Raw SQL of the audit trail query (P13-12) on the query's read-only unit of work as themis_kernel (R-DB-01).</summary>
internal static class AuditTrailStore
{
    /// <summary>The time of the event the cursor names, or null when no event has that id.</summary>
    public static async Task<DateTimeOffset?> TimeOfAsync(IUnitOfWork unitOfWork, Guid id, CancellationToken cancellationToken)
    {
        IReadOnlyList<DateTimeOffset> rows = await unitOfWork.QueryAsync(DatabaseRole.Kernel, "SELECT occurred_at FROM kernel.audit_event WHERE id = @id", new Dictionary<string, object?> { ["id"] = id }, reader => reader.GetFieldValue<DateTimeOffset>(0), cancellationToken);
        return rows.Count == 0 ? null : rows[0];
    }

    /// <summary>
    /// The events that match the filters, after the pair (time, id) of the cursor, at most <paramref name="limit"/> rows. A filter not
    /// given is a clause left out (42P08), so each of the three filters is served by its own index, which ends in (occurred_at, id).
    /// </summary>
    public static Task<IReadOnlyList<StoredAuditEvent>> ListAsync(IUnitOfWork unitOfWork, ListAuditEvents filter, DateTimeOffset? afterTime, int limit, CancellationToken cancellationToken)
    {
        Dictionary<string, object?> parameters = new() { ["limit"] = limit };
        List<string> conditions = [];
        void Add(string condition, string name, object? value)
        {
            if (value is not null)
            {
                parameters[name] = value;
                conditions.Add(condition);
            }
        }

        Add("entity_type = @entityType", "entityType", string.IsNullOrWhiteSpace(filter.EntityType) ? null : filter.EntityType);
        Add("entity_id = @entityId", "entityId", filter.EntityId);
        Add("user_id = @user", "user", filter.UserId);
        Add("command_id = @command", "command", filter.CommandId);
        Add("occurred_at >= @from", "from", filter.From?.ToUniversalTime());
        Add("occurred_at < @to", "to", filter.To?.ToUniversalTime());
        if (afterTime is { } time)
        {
            parameters["afterTime"] = time;
            parameters["afterId"] = filter.After;
            conditions.Add("(occurred_at, id) > (@afterTime, @afterId)");
        }

        return unitOfWork.QueryAsync(DatabaseRole.Kernel,
            $"""
            SELECT id, occurred_at, user_id, command_id, command_name, entity_type, entity_id, changes, idempotency_key, correlation_id
            FROM kernel.audit_event
            WHERE {string.Join(" AND ", conditions)}
            ORDER BY occurred_at, id
            LIMIT @limit
            """,
            parameters, Read, cancellationToken);
    }

    private static StoredAuditEvent Read(DbDataReader reader)
    {
        IReadOnlyDictionary<string, (JsonNode? Before, JsonNode? After)>? changes = Pairs(reader.GetString(7));
        return new(
            reader.GetGuid(0),
            reader.GetFieldValue<DateTimeOffset>(1),
            reader.GetGuid(2),
            reader.IsDBNull(3) ? null : reader.GetGuid(3),
            reader.GetString(4),
            reader.GetString(5),
            reader.GetGuid(6),
            changes ?? new Dictionary<string, (JsonNode? Before, JsonNode? After)>(),
            changes is null,
            reader.IsDBNull(8) ? null : reader.GetString(8),
            reader.IsDBNull(9) ? null : reader.GetString(9));
    }

    /// <summary>
    /// The stored change as its before and after pairs, or null when it is not a set of them (H1-1, D-80): every writer stores an object
    /// whose members each hold a before and an after, a text, null or a reference. The stored value of anything else is not shown, since
    /// it could hold personal data (D-66); it is an answer about the row, never a 500.
    /// </summary>
    private static Dictionary<string, (JsonNode? Before, JsonNode? After)>? Pairs(string stored)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(stored);
        }
        catch (JsonException)
        {
            // jsonb holds valid JSON only, but nested deeper than the reader follows.
            return null;
        }

        if (node is not JsonObject changes)
        {
            return null;
        }

        Dictionary<string, (JsonNode? Before, JsonNode? After)> pairs = new(StringComparer.Ordinal);
        foreach ((string field, JsonNode? change) in changes)
        {
            if (change is not JsonObject pair || !pair.TryGetPropertyValue("before", out JsonNode? before) || !pair.TryGetPropertyValue("after", out JsonNode? after)
                || before is JsonArray || after is JsonArray)
            {
                return null;
            }

            pairs[field] = (before, after);
        }

        return pairs;
    }
}
