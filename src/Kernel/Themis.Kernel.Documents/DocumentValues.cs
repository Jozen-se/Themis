using System.Text.Json;
using System.Text.Json.Nodes;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Documents;

/// <summary>A snapshot about to be stored: what the column holds, and the values of its rows by the field names of <see cref="DocumentSnapshots"/>.</summary>
internal sealed record SnapshotDraft(string Name, DocumentAddressSnapshot Snapshot, IReadOnlyDictionary<string, string> Values);

/// <summary>
/// The document value store (S5-7, C-18, D-66, D-73): a classified value of a document is a PersonalDataValue row under the document's id, and
/// the document, or the module's own row, holds the row's id. Raw SQL as themis_kernel (R-DB-01). A row is inserted and never changed here; the
/// old rows stay when a value is written again, and an erasure finds them all by the document's id.
/// </summary>
internal static class DocumentValues
{
    private const string AddressIdKey = "addressId";
    private const string CountryCodeKey = "countryCode";
    private const string ReferenceKey = "ref";

    /// <summary>Stores one row per value under the ids given.</summary>
    public static async Task InsertAsync(ICommandContext context, string entityType, Guid documentId, IEnumerable<(Guid Id, string Field, string Value)> values, CancellationToken cancellationToken)
    {
        foreach ((Guid id, string field, string value) in values)
        {
            await context.UnitOfWork.ExecuteAsync(DatabaseRole.Kernel,
                "INSERT INTO kernel.personal_data_value (id, entity_type, entity_id, field, value, created_at) VALUES (@id, @entityType, @document, @field, @value, @now)",
                new Dictionary<string, object?> { ["id"] = id, ["entityType"] = entityType, ["document"] = documentId, ["field"] = field, ["value"] = value, ["now"] = context.Now },
                cancellationToken);
        }
    }

    /// <summary>
    /// The values of this document behind the ids, each as a value or as erased; any other id is left out. A value row has no company, so the
    /// document's row, which row-level security hides outside its company (D-79), decides whether it is answered. A row that an audit event
    /// of the document refers to is the audit trail's, which has a permission of its own, and is left out too: the two kinds of row differ in nothing else.
    /// </summary>
    public static async Task<IReadOnlyDictionary<Guid, PersonalDataResolution>> ReadAsync(IUnitOfWork unitOfWork, Guid documentId, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) =>
        (await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            """
            SELECT v.id, v.value, v.erased_at IS NOT NULL
            FROM kernel.personal_data_value v
            WHERE v.entity_id = @document AND v.id = ANY(@ids)
              AND EXISTS (SELECT 1 FROM kernel.document d WHERE d.id = v.entity_id)
              AND NOT EXISTS (
                SELECT 1 FROM kernel.audit_event e CROSS JOIN LATERAL jsonb_each(e.changes) f
                WHERE e.entity_type = v.entity_type AND e.entity_id = v.entity_id AND v.id::text IN (f.value -> 'before' ->> 'ref', f.value -> 'after' ->> 'ref'))
            """,
            new Dictionary<string, object?> { ["document"] = documentId, ["ids"] = ids.ToArray() },
            reader => (Id: reader.GetGuid(0), Resolution: reader.GetBoolean(2) ? new PersonalDataResolution(PersonalDataState.Erased, null) : new PersonalDataResolution(PersonalDataState.Value, reader.GetString(1))),
            cancellationToken)).ToDictionary(row => row.Id, row => row.Resolution);

    /// <summary>
    /// The snapshot of a party's name and one of its addresses as they are now. R-MD-03: an anonymised party has only a fixed text for a name and
    /// an anonymised address fixed texts for its fields; neither is stored, so the snapshot then holds the address id and the country alone.
    /// </summary>
    public static async Task<SnapshotDraft> DraftAsync(IUnitOfWork unitOfWork, IOrganisationReader organisation, string name, DocumentAddressSource source, CancellationToken cancellationToken)
    {
        PartyNameInfo party = await organisation.GetPartyNameAsync(unitOfWork, source.PartyId, cancellationToken)
            ?? throw new InvalidOperationException($"Party {source.PartyId} of the {name} snapshot does not exist.");
        AddressView address = (await organisation.GetAddressesAsync(unitOfWork, source.PartyId, cancellationToken)).FirstOrDefault(candidate => candidate.Id == source.AddressId)
            ?? throw new InvalidOperationException($"Address {source.AddressId} of the {name} snapshot is not an address of party {source.PartyId}.");
        Dictionary<string, string?> all = new(StringComparer.Ordinal) { [DocumentSnapshots.PartyName] = party.Name };
        if (!address.IsAnonymised)
        {
            all[DocumentSnapshots.Attention] = address.Attention;
            all[DocumentSnapshots.Line1] = address.Line1;
            all[DocumentSnapshots.Line2] = address.Line2;
            all[DocumentSnapshots.PostalCode] = address.PostalCode;
            all[DocumentSnapshots.City] = address.City;
            all[DocumentSnapshots.Region] = address.Region;
        }

        Dictionary<string, string> values = all.Where(field => field.Value is not null).ToDictionary(field => field.Key, field => field.Value!, StringComparer.Ordinal);
        return new SnapshotDraft(name, new DocumentAddressSnapshot(address.Id, address.CountryCode, values.Keys.ToDictionary(field => field, _ => EntityId.New(), StringComparer.Ordinal)), values);
    }

    /// <summary>The rows of a snapshot, by the field names the audit trail uses too, such as billTo.line1.</summary>
    public static Task InsertAsync(ICommandContext context, Guid documentId, SnapshotDraft draft, CancellationToken cancellationToken) =>
        InsertAsync(context, DocumentAudit.DocumentEntity, documentId, draft.Snapshot.Values.Select(field => (field.Value, DocumentSnapshots.Field(draft.Name, field.Key), draft.Values[field.Key])), cancellationToken);

    /// <summary>What the column holds: the address id, the country, and {"ref": "&lt;row id&gt;"} for every other field that had a value.</summary>
    public static string ToJson(DocumentAddressSnapshot snapshot)
    {
        JsonObject json = new() { [AddressIdKey] = snapshot.AddressId.ToString(), [CountryCodeKey] = snapshot.CountryCode.Value };
        foreach ((string field, Guid id) in snapshot.Values)
        {
            json[field] = new JsonObject { [ReferenceKey] = id.ToString() };
        }

        return json.ToJsonString();
    }

    public static DocumentAddressSnapshot? FromJson(string? json)
    {
        if (json is null)
        {
            return null;
        }

        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        return new DocumentAddressSnapshot(root.GetProperty(AddressIdKey).GetGuid(), CountryCode.From(root.GetProperty(CountryCodeKey).GetString()!),
            DocumentSnapshots.AddressFields.Where(field => root.TryGetProperty(field, out _)).ToDictionary(field => field, field => root.GetProperty(field).GetProperty(ReferenceKey).GetGuid(), StringComparer.Ordinal));
    }

    /// <summary>
    /// The audit changes of a snapshot (R-AUD-01), compared by value: the same address written again changes nothing. The audit store replaces the
    /// classified ones with references of its own (D-73); an erased value reads as none. Without <paramref name="after"/> the snapshot was emptied.
    /// </summary>
    public static async Task AddChangesAsync(IUnitOfWork unitOfWork, Guid documentId, string? beforeJson, string name, SnapshotDraft? after, Dictionary<string, FieldChange> changes, CancellationToken cancellationToken)
    {
        DocumentAddressSnapshot? before = FromJson(beforeJson);
        IReadOnlyDictionary<Guid, PersonalDataResolution> values = before is null ? new Dictionary<Guid, PersonalDataResolution>() : await ReadAsync(unitOfWork, documentId, [.. before.Values.Values], cancellationToken);
        DocumentAudit.Add(changes, DocumentSnapshots.Field(name, AddressIdKey), before?.AddressId.ToString(), after?.Snapshot.AddressId.ToString());
        DocumentAudit.Add(changes, DocumentSnapshots.Field(name, CountryCodeKey), before?.CountryCode.Value, after?.Snapshot.CountryCode.Value);
        foreach (string field in DocumentSnapshots.AddressFields)
        {
            string? old = before is not null && before.Values.TryGetValue(field, out Guid id) ? values.GetValueOrDefault(id)?.Value : null;
            DocumentAudit.Add(changes, DocumentSnapshots.Field(name, field), old, after?.Values.GetValueOrDefault(field));
        }
    }
}
