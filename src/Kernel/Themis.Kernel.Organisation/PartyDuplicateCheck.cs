using System.Globalization;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Contracts.Settings;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Organisation;

/// <summary>
/// What the duplicate check found and let pass (R-MD-01, D-73, P8-15): nothing, or the matched party numbers and the reason of
/// an override the caller was allowed to make. The override and its reason are recorded only when a match was found.
/// </summary>
internal sealed record DuplicateCheckOutcome(string? MatchedPartyNumbers, string? OverrideReason)
{
    public static DuplicateCheckOutcome None { get; } = new(null, null);

    /// <summary>The audit fields of a recorded override: duplicateOverride, the matched party numbers (not classified), and duplicateOverrideReason (classified, a reference, D-66).</summary>
    public void AddTo(IDictionary<string, FieldChange> changes)
    {
        ArgumentNullException.ThrowIfNull(changes);
        if (MatchedPartyNumbers is null)
        {
            return;
        }

        changes[PartyDuplicateCheck.OverrideField] = new FieldChange(null, MatchedPartyNumbers);
        changes[PartyDuplicateCheck.OverrideReasonField] = new FieldChange(null, OverrideReason);
    }
}

/// <summary>
/// The party duplicate check of R-MD-01 (milestone 2 step 8b; D-73, P8-7, P8-8, P8-15), one internal service so that the
/// company commands of step 8c call it too. The caller has taken the class 0 lock (<see cref="IUnitOfWork.LockPartyDuplicateCheckAsync"/>)
/// before any row lock; the setting and the matches are read here, in statements after it. The active keys come from the
/// installation setting master_data.duplicate_check_fields; a party matches when it is not anonymised, whatever its status,
/// and shares one active key that is not null. A match is 422 duplicate_party naming up to 10 matches, unless the command
/// carries an override and the caller holds PARTY.OVERRIDE_DUPLICATE at installation scope (D-70), which is checked only
/// when a match is found; without it the answer is 403 override_not_permitted (R-SEC-01). Since milestone 3 step 3 (D-88) a
/// match on the name also needs equal postal keys, or a party without one on either side. The party's own postal key is read
/// here for every caller, after the class 0 lock: an address command writes it without raising the party's version, so a key
/// from the caller's first read could be stale and no 412 would say so.
/// </summary>
internal sealed class PartyDuplicateCheck
{
    public const string RuleId = "R-MD-01";
    public const string DuplicateParty = "duplicate_party";
    public const string OverrideNotPermitted = "override_not_permitted";
    public const string MatchesDetail = "matches";
    public const string OverrideField = "duplicateOverride";
    public const string OverrideReasonField = "duplicateOverrideReason";
    public const int MaxMatches = 10;

    private readonly ISettingsReader _settings;
    private readonly IAccessControl _accessControl;

    public PartyDuplicateCheck(ISettingsReader settings, IAccessControl accessControl)
    {
        _settings = settings;
        _accessControl = accessControl;
    }

    /// <summary>
    /// Runs the check for <paramref name="keys"/>. With <paramref name="previous"/> given (an update), only the keys whose value
    /// changes are compared, so a party created with an override needs none for an unrelated change. <paramref name="exceptPartyId"/>
    /// leaves the party itself out.
    /// </summary>
    public async Task<Result<DuplicateCheckOutcome>> RunAsync(ICommandContext context, DuplicateKeySet keys, DuplicateKeySet? previous, Guid? exceptPartyId, IDuplicateOverrideRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(request);
        IUnitOfWork unitOfWork = context.UnitOfWork;

        // P8-7: the active keys, read after the class 0 lock; a value outside the seven never switches the check off.
        SettingResolution setting = await _settings.ResolveAsync(unitOfWork, SettingKeys.MasterDataDuplicateCheckFields, SettingTarget.Installation, cancellationToken);
        IReadOnlySet<string> active = DuplicateCheckFields.Parse(setting.Value);
        DuplicateKeySet compared = new(
            Compared(active.Contains(DuplicateCheckFields.OrganisationNumber), keys.Organisation, previous?.Organisation, previous is not null),
            Compared(active.Contains(DuplicateCheckFields.VatNumber), keys.Vat, previous?.Vat, previous is not null),
            Compared(active.Contains(DuplicateCheckFields.Name), keys.Name, previous?.Name, previous is not null));

        // D-88: a party that is being created has no address yet, so no postal key.
        string? postalKey = compared.Name is not null && exceptPartyId is { } own ? await PartyStore.PostalKeyAsync(unitOfWork, own, cancellationToken) : null;
        IReadOnlyList<(Guid Id, string PartyNumber)> matches = await PartyStore.MatchesAsync(unitOfWork, compared, postalKey, exceptPartyId, MaxMatches, cancellationToken);
        if (matches.Count == 0)
        {
            return DuplicateCheckOutcome.None;
        }

        string numbers = string.Join(",", matches.Select(match => match.PartyNumber));
        if (!request.OverrideDuplicate)
        {
            // P8-16: a party is named by its number, never by its name.
            Dictionary<string, string> details = new(StringComparer.Ordinal)
            {
                [MatchesDetail] = string.Join(",", matches.Select(match => string.Create(CultureInfo.InvariantCulture, $"{match.PartyNumber}:{match.Id}"))),
            };
            return Error.Rule(RuleId, DuplicateParty, $"The party matches party {string.Join(", ", matches.Select(match => match.PartyNumber))} on a duplicate key; an override with a reason and PARTY.OVERRIDE_DUPLICATE is needed (R-MD-01).", details);
        }

        // D-73, P8-14, P8-15: checked only on a match, at installation scope.
        Result allowed = await _accessControl.AuthorizeAsync(unitOfWork, context.Principal, PartyPermissions.OverrideDuplicate, RequestScope.Installation, context.Now, cancellationToken);
        if (allowed.IsFailure)
        {
            return Error.Forbidden(OverrideNotPermitted, $"Overriding the duplicate check needs {PartyPermissions.OverrideDuplicate} (R-SEC-01); the party matches party {string.Join(", ", matches.Select(match => match.PartyNumber))}.");
        }

        return new DuplicateCheckOutcome(numbers, request.OverrideReason!.Trim());
    }

    /// <summary>
    /// The check of an address command (D-88), after the class 0 lock: when the party's postal key changed, its name key alone is compared
    /// again, with the new postal key; a postal key that did not change needs no check and no override.
    /// </summary>
    public async Task<Result<DuplicateCheckOutcome>> RunForPostalKeyAsync(ICommandContext context, LockedParty party, bool postalKeyChanged, IDuplicateOverrideRequest request, CancellationToken cancellationToken) =>
        postalKeyChanged
            ? await RunAsync(context, new DuplicateKeySet(null, null, party.NameKey), previous: null, exceptPartyId: party.Id, request, cancellationToken)
            : DuplicateCheckOutcome.None;

    private static string? Compared(bool active, string? key, string? previous, bool onlyChanged) =>
        !active || key is null || (onlyChanged && string.Equals(key, previous, StringComparison.Ordinal)) ? null : key;
}

/// <summary>The override fields' shape checks (P8-15): 400 before the transaction, never stored (RR-51).</summary>
internal static class DuplicateOverrideValidation
{
    public const int ReasonMaxLength = 500;
    public const string OverrideReasonWithoutOverride = "override_reason_without_override";

    public static IEnumerable<Error> Validate(IDuplicateOverrideRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.OverrideDuplicate)
        {
            if (string.IsNullOrWhiteSpace(request.OverrideReason))
            {
                yield return Error.Validation(OrganisationErrors.ReasonRequired, "An override of the duplicate check needs a reason.", details: OrganisationValidation.Field("overrideReason"));
            }
            else if (request.OverrideReason.Trim().Length > ReasonMaxLength)
            {
                yield return Error.Validation(OrganisationErrors.ReasonTooLong, $"The override reason holds at most {ReasonMaxLength} characters.", details: OrganisationValidation.Field("overrideReason"));
            }
        }
        else if (request.OverrideReason is not null)
        {
            yield return Error.Validation(OverrideReasonWithoutOverride, "An override reason is given without overrideDuplicate.", details: OrganisationValidation.Field("overrideReason"));
        }
    }
}
