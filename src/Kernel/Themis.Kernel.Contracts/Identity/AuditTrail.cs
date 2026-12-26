using System.Text.Json.Nodes;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;

namespace Themis.Kernel.Contracts.Identity;

/// <summary>
/// GET /v1/kernel/audit-events?entityType=&amp;entityId=&amp;userId=&amp;commandId=&amp;from=&amp;to=&amp;after=&amp;limit= (AUDIT.READ; milestone 2
/// step 13; R-AUD-01, D-73, D-78, P13-12): the audit events that match every filter given, in order of their time and then their id.
/// At least one of the entity (type and id together), the acting user and the command id is required; from (inclusive) and to
/// (exclusive) are instants with a UTC offset. Sensitive and installation scope: whoever may read the audit trail reads it for every
/// company. <c>after</c> is the id of the last event seen, <c>limit</c> 1 to 200 with 100 as the default. The page and the personal
/// data values it refers to are read in one snapshot. Reading writes no audit event.
/// </summary>
[Query("AUDIT.READ")]
[QuerySnapshot]
[ScopeKinds(ScopeKind.Installation)]
public sealed record ListAuditEvents(
    string? EntityType = null,
    Guid? EntityId = null,
    Guid? UserId = null,
    Guid? CommandId = null,
    DateTimeOffset? From = null,
    DateTimeOffset? To = null,
    Guid? After = null,
    int? Limit = null) : IQuery<AuditEventPage>, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>One audit event as stored (R-AUD-01), with the state of each personal data reference in place of the reference. The command id is absent on the oldest events (D-51). When the stored change is not a set of before and after pairs, changes is empty and unreadableChanges is true (D-80).</summary>
public sealed record AuditEventView(
    Guid Id,
    DateTimeOffset OccurredAt,
    Guid UserId,
    Guid? CommandId,
    string CommandName,
    string EntityType,
    Guid EntityId,
    IReadOnlyDictionary<string, AuditChangeView> Changes,
    string? IdempotencyKey,
    string? CorrelationId,
    bool UnreadableChanges);

/// <summary>
/// A field before and after the command: the value as text, null for none, or for personal data (D-66, D-73) an object with a state:
/// resolved (with the value; the caller holds AUDIT.READ_PERSONAL_DATA), restricted, erased or unavailable.
/// </summary>
public sealed record AuditChangeView(JsonNode? Before, JsonNode? After);

/// <summary>One page of audit events; <c>next</c> is the <c>after</c> of the next page, null on the last.</summary>
public sealed record AuditEventPage(IReadOnlyList<AuditEventView> Items, Guid? Next);

/// <summary>The audit trail route (P13-12; Build Brief, API conventions).</summary>
public static class AuditRoutes
{
    public const string AuditEvents = "/v1/kernel/audit-events";
}
