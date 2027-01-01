namespace Themis.Kernel.Persistence.Entities;

/// <summary>
/// Phase 0 Specification, PersonalDataValue (milestone 2 step 8a; D-66, D-73, P8-4): one value of a classified audit field,
/// referenced by its id from the audit event's changes in place of the value. Inserted by the reference function, and since milestone 3 step 5 by the
/// document contract for a value that lives nowhere else (S5-7, D-90);
/// ANONYMISE (step 8b) is the only command that updates a row, setting value to null and erased_at once. Nothing deletes a
/// row: the trigger ct_personal_data_value_immutable refuses any other change, also for the table's owner.
/// </summary>
internal sealed class PersonalDataValue
{
    public required Guid Id { get; init; }

    /// <summary>The audit entity type the value belongs to, as the audit event names it (Party, Company).</summary>
    public required string EntityType { get; init; }

    public required Guid EntityId { get; init; }

    /// <summary>The audit field name, as the registry lists it (for example legalName).</summary>
    public required string Field { get; init; }

    /// <summary>The value; null once erased.</summary>
    public string? Value { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? ErasedAt { get; init; }
}
