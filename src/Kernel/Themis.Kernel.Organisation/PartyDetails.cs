using System.Data.Common;
using System.Globalization;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Organisation;

/// <summary>What the address, the contact and the party role commands share (milestone 3 step 3, D-88): their codes, the party lock and the audit fields of an erasure.</summary>
internal static class PartyDetails
{
    public const string PartyUnknown = "party_unknown";
    public const string PartyInactive = "party_inactive";
    public const string IsAnonymisedField = "isAnonymised";

    /// <summary>
    /// Lock class 1 (R-LED-08, lock order row 1; D-88): the party row FOR SHARE, before the command's own row, so that PARTY.DEACTIVATE and
    /// PARTY.ANONYMISE either wait for the command or have committed. Null when the party does not exist.
    /// </summary>
    public static async Task<LockedParty?> LockPartyForShareAsync(IUnitOfWork unitOfWork, Guid partyId, CancellationToken cancellationToken) =>
        await unitOfWork.QueryAsync(DatabaseRole.Kernel, "SELECT id, party_number, status, anonymised_at IS NOT NULL, duplicate_key_name FROM kernel.party WHERE id = @id FOR SHARE",
            new Dictionary<string, object?> { ["id"] = partyId },
            reader => new LockedParty(reader.GetGuid(0), reader.GetString(1), Enum.Parse<MasterDataStatus>(reader.GetString(2)), reader.GetBoolean(3), reader.IsDBNull(4) ? null : reader.GetString(4)),
            cancellationToken) is [var party] ? party : null;

    /// <summary>R-DOC-01 (D-88): a CREATE or an UPDATE is refused on an anonymised party and on an Inactive one; a Blocked party takes both, as PARTY.UPDATE does.</summary>
    public static Error? Refusal(LockedParty party, string command) =>
        party.IsAnonymised ? Error.Rule(OrganisationErrors.RuleGuard, PartyErrors.PartyAnonymised, $"{command} is not allowed on party {party.PartyNumber}, which was anonymised (R-MD-03).")
        : party.Status == MasterDataStatus.Inactive ? Error.Rule(OrganisationErrors.RuleGuard, PartyInactive, $"{command} is not allowed on party {party.PartyNumber}, which is Inactive.")
        : null;

    /// <summary>
    /// R-AUD-01 (D-66, D-88): what the audit event of an erasure holds: that it happened, the fields that held a value, by name, and the
    /// version. None of them is registered, so the event writes no PersonalDataValue row.
    /// </summary>
    public static Dictionary<string, FieldChange> Erasure(long version, params (string Field, string? Value)[] fields) => new(StringComparer.Ordinal)
    {
        [IsAnonymisedField] = new FieldChange("False", "True"),
        [PartyCommandNames.ErasedFieldsField] = new FieldChange(null, string.Join(",", fields.Where(field => field.Value is not null).Select(field => field.Field))),
        ["version"] = new FieldChange(version.ToString(CultureInfo.InvariantCulture), (version + 1).ToString(CultureInfo.InvariantCulture)),
    };

    public static string? OptionalText(DbDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
}

/// <summary>A party row as an address, a contact or a party role command holds it FOR SHARE.</summary>
internal sealed record LockedParty(Guid Id, string PartyNumber, MasterDataStatus Status, bool IsAnonymised, string? NameKey);

/// <summary>
/// The test seam of the address, contact, party role and site address commands (milestone 3 step 3, D-88; docs/development/test-seams.md): a pause point
/// right after the party row is held FOR SHARE and one after the command's last lock and write, so the race tests can hold a command there
/// while another waits. Internal to the organisation capability; the production registration does nothing.
/// </summary>
internal interface IPartyDetailSeam
{
    Task AfterPartyLockAsync(string command, CancellationToken cancellationToken);

    Task AfterWritesAsync(string command, CancellationToken cancellationToken);
}

/// <summary>The production seam: nothing happens at either point.</summary>
internal sealed class NoPartyDetailSeam : IPartyDetailSeam
{
    public Task AfterPartyLockAsync(string command, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task AfterWritesAsync(string command, CancellationToken cancellationToken) => Task.CompletedTask;
}
