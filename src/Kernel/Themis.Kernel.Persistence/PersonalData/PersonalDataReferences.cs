using System.Text.Json;
using System.Text.Json.Nodes;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Persistence.Entities;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Persistence.PersonalData;

/// <summary>
/// The one function that writes personal data references (milestone 2 step 8a; D-66, D-73, P8-3). For every field of the
/// changes that <see cref="PersonalDataCatalogue"/> lists, the kernel's and the modules', for the entity type, it adds one PersonalDataValue row per before
/// value and per after value that is not null to the given context, and writes <c>{"ref": "&lt;row id&gt;"}</c> in place of that
/// value; a null stays null, and every other field is written as it was. The rows are saved by the caller's SaveChanges,
/// with the audit event, in the same transaction: the audit store's, as themis_kernel, and the organisation fixture
/// seeder's, as themis_migrator. Handlers mark nothing.
/// </summary>
internal static class PersonalDataReferences
{
    private const string Before = "before";
    private const string After = "after";
    private const string Reference = "ref";

    private static readonly JsonSerializerOptions ChangesJson = new(JsonSerializerDefaults.Web);

    /// <summary>The changes as the JSON an audit event stores, with each registered value replaced by a reference to its new row.</summary>
    public static string ChangesJsonWithReferences(KernelDbContext context, PersonalDataCatalogue catalogue, string entityType, Guid entityId, IReadOnlyDictionary<string, FieldChange> changes, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(catalogue);
        ArgumentNullException.ThrowIfNull(changes);
        JsonObject json = [];
        foreach ((string field, FieldChange change) in changes)
        {
            bool registered = catalogue.IsRegistered(entityType, field);
            json[field] = new JsonObject
            {
                [Before] = Value(change.Before),
                [After] = Value(change.After),
            };

            JsonNode? Value(string? value)
            {
                if (value is null || !registered)
                {
                    return value is null ? null : JsonValue.Create(value);
                }

                // D-66: the value lives in the erasable table; the insert-only audit trail holds only the row id.
                Guid id = EntityId.New();
                context.PersonalDataValues.Add(new PersonalDataValue
                {
                    Id = id,
                    EntityType = entityType,
                    EntityId = entityId,
                    Field = field,
                    Value = value,
                    CreatedAt = now,
                });
                return new JsonObject { [Reference] = id.ToString() };
            }
        }

        return json.ToJsonString(ChangesJson);
    }
}
