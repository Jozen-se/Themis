using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Contracts.Organisation;

/// <summary>
/// PARTY.CREATE (milestone 2 step 8b; D-73, P8-8, P8-12, P8-15): an Organisation or Person party, numbered from the
/// installation-level PARTY series (D-61). Installation scope and Normal. The name holds 1 to 200 characters, the
/// organisation number and the VAT number at most 50 each, the language at most 35 (the installation locale when left
/// out). isSoleTrader marks an Organisation party that ANONYMISE may erase; true on a Person is 400. Before the insert the
/// command takes the party duplicate check lock (Lock order, class 0) and compares the active keys of the setting
/// master_data.duplicate_check_fields with every party that is not anonymised (R-MD-01): a match is 422 duplicate_party,
/// naming up to 10 matches by party number and id, unless the command carries overrideDuplicate with an overrideReason and
/// the caller holds PARTY.OVERRIDE_DUPLICATE (otherwise 403 override_not_permitted, R-SEC-01).
/// </summary>
[CommandRules("D-61", "D-66", "D-73", "R-MD-01", "R-DOC-01", "R-SEC-01", "R-LED-08")]
[CommandAudits("Party")]
[CommandEvents("PARTY_CREATED")]
[CommandErrors("is_sole_trader_required", "number_already_issued", "party_type_required", "name_required", "name_too_long", "country_code_required", "organisation_number_too_long", "vat_number_too_long", "language_too_long", "sole_trader_not_applicable", "reason_required", "reason_too_long", "override_reason_without_override", "duplicate_party", "override_not_permitted", "number_series_missing")]
[Command("PARTY.CREATE")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record CreateParty(
    PartyType? PartyType,
    string Name,
    CountryCode CountryCode,
    string? OrganisationNumber = null,
    string? VatNumber = null,
    string? Language = null,
    [property: RequiredMember] bool? IsSoleTrader = null,
    bool OverrideDuplicate = false,
    string? OverrideReason = null) : ICommand<PartyView>, IScopedRequest, IDuplicateOverrideRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>
/// PARTY.UPDATE (milestone 2 step 8b; D-64, D-73, P8-8, P8-11, P8-12): the whole record without partyNumber and partyType
/// (which never change), on the current version (R-API-02), from Active or Blocked (an Inactive party is 422 under R-DOC-01,
/// transition_not_allowed). A field counts as changed when its trimmed value differs from the stored one; the language is
/// written as given, so an omitted language clears it. isSoleTrader is required, so an omitted flag is 400, never false.
/// A change of name, organisation number, VAT number or country takes the party duplicate check lock first (class 0) and
/// runs the R-MD-01 check on the keys whose value changes, leaving out the party itself, with the same override as
/// PARTY.CREATE. On a company's own party those four fields belong to the company (R-DOC-01, party_field_owned_by_company);
/// the language and isSoleTrader may change.
/// </summary>
[CommandRules("D-64", "D-66", "D-73", "R-API-02", "R-DOC-01", "R-MD-01", "R-SEC-01", "R-LED-08")]
[CommandAudits("Party")]
[CommandEvents("PARTY_UPDATED")]
[CommandErrors("name_required", "name_too_long", "country_code_required", "organisation_number_too_long", "vat_number_too_long", "language_too_long", "is_sole_trader_required", "sole_trader_not_applicable", "reason_required", "reason_too_long", "override_reason_without_override", "party_not_found", "version_stale", "transition_not_allowed", "party_field_owned_by_company", "duplicate_party", "override_not_permitted")]
[Command("PARTY.UPDATE")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record UpdateParty(
    Guid Id,
    string Name,
    CountryCode CountryCode,
    bool? IsSoleTrader,
    long ExpectedVersion,
    string? OrganisationNumber = null,
    string? VatNumber = null,
    string? Language = null,
    bool OverrideDuplicate = false,
    string? OverrideReason = null) : ICommand<PartyView>, IVersionedCommand, IDuplicateOverrideRequest;

/// <summary>
/// PARTY.BLOCK (milestone 2 step 8b; P8-11, P8-12, P8-15): Active to Blocked on the current version, with a reason of at
/// most 500 characters. The reason is classified: the audit event holds it as a reference to its PersonalDataValue row
/// (D-66), and PARTY_BLOCKED carries none. A company's own party cannot be blocked (R-DOC-01, party_is_company_party).
/// </summary>
[CommandRules("D-64", "D-66", "R-API-02", "R-DOC-01")]
[CommandAudits("Party")]
[CommandEvents("PARTY_BLOCKED")]
[CommandErrors("reason_required", "reason_too_long", "party_not_found", "version_stale", "transition_not_allowed", "party_is_company_party")]
[Command("PARTY.BLOCK")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record BlockParty(Guid Id, string? Reason, long ExpectedVersion) : ICommand<PartyView>, IVersionedCommand;

/// <summary>PARTY.UNBLOCK (milestone 2 step 8b, P8-12): Blocked to Active on the current version; no guard.</summary>
[CommandRules("R-API-02", "R-DOC-01")]
[CommandAudits("Party")]
[CommandEvents("PARTY_UNBLOCKED")]
[CommandErrors("party_not_found", "version_stale", "transition_not_allowed")]
[Command("PARTY.UNBLOCK")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record UnblockParty(Guid Id, long ExpectedVersion) : ICommand<PartyView>, IVersionedCommand;

/// <summary>
/// PARTY.DEACTIVATE (milestone 2 step 8b; P8-11, P8-12): Active or Blocked to Inactive on the current version. A company's own party cannot
/// be deactivated (R-DOC-01, party_is_company_party), and since milestone 3 step 3 (P33-8, D-88) neither can a party with an Active or
/// Blocked role in any company (R-DOC-01, party_has_active_roles, naming up to 10 as company code/role type).
/// </summary>
[CommandRules("D-64", "D-88", "R-API-02", "R-DOC-01", "R-MD-03")]
[CommandAudits("Party")]
[CommandEvents("PARTY_DEACTIVATED")]
[CommandErrors("party_not_found", "version_stale", "transition_not_allowed", "party_is_company_party", "party_has_active_roles")]
[Command("PARTY.DEACTIVATE")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record DeactivateParty(Guid Id, long ExpectedVersion) : ICommand<PartyView>, IVersionedCommand;

/// <summary>PARTY.REACTIVATE (milestone 2 step 8b, P8-12): Inactive to Active on the current version; an anonymised party cannot be reactivated (R-DOC-01, party_anonymised).</summary>
[CommandRules("R-API-02", "R-DOC-01", "R-MD-03")]
[CommandAudits("Party")]
[CommandEvents("PARTY_REACTIVATED")]
[CommandErrors("party_not_found", "version_stale", "transition_not_allowed", "party_anonymised")]
[Command("PARTY.REACTIVATE")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record ReactivateParty(Guid Id, long ExpectedVersion) : ICommand<PartyView>, IVersionedCommand;

/// <summary>
/// PARTY.ANONYMISE (milestone 2 step 8b; D-66, D-73, P8-13): erases a party's personal data. This cannot be undone. Sensitive.
/// Allowed for a Person party and for an Organisation party marked as a sole trader (otherwise 422 under R-MD-03,
/// party_not_erasable), when the party is Inactive (transition_not_allowed), not yet anonymised (party_anonymised) and not
/// a company's own party (party_is_company_party). In one transaction the name becomes the fixed text "Anonymised party",
/// the organisation number, the VAT number and the duplicate keys are emptied, anonymised_at is set, and every
/// PersonalDataValue row of the party loses its value and gets erased_at. Every address and every contact of the party is
/// erased with it, as ADDRESS.ANONYMISE and CONTACT.ANONYMISE erase one, whatever its validity or status (milestone 3 step 3,
/// D-88), each with its own audit event and event. The stored block reasons and incoterm places of its roles in every company are erased, and each role
/// that holds an incoterm place loses it, with its own audit event and event. It is refused while a document that names a role of the party has
/// an address snapshot stored or was Posted and its retention has not ended (document.retention_years; retention_period_open, which names at most
/// 10 documents of any company). On every document that names a role of the party, in every company and status, the values of the
/// party address snapshot and of the Incoterm place are erased too; the company's own bill-to and ship-to stay, the documents themselves do not
/// change, and the Party audit event holds their number (milestone 3 step 5, S5-11, D-90). It takes no reason, writes no value rows, and
/// leaves the insert-only audit trail as it is; a stored command response keeps the party's fields until it expires (P8-16).
/// </summary>
[CommandRules("D-66", "D-73", "D-88", "D-90", "R-API-02", "R-DOC-01", "R-MD-03")]
[CommandAudits("Party", "Address", "Contact", "PartyRole")]
[CommandEvents("PARTY_ANONYMISED", "ADDRESS_ANONYMISED", "CONTACT_ANONYMISED", "PARTY_ROLE_ANONYMISED")]
[CommandErrors("party_not_found", "version_stale", "transition_not_allowed", "party_not_erasable", "party_anonymised", "party_is_company_party", "retention_period_open")]
[Command("PARTY.ANONYMISE")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record AnonymiseParty(Guid Id, long ExpectedVersion) : ICommand<PartyView>, IVersionedCommand;

/// <summary>
/// A party as the commands and queries return it (milestone 2 step 8b): its number, type, name, numbers, country, language,
/// status, sole trader flag, the time it was anonymised, and its version (R-API-02). An anonymised party shows the fixed
/// name and no numbers.
/// </summary>
public sealed record PartyView(
    Guid Id,
    string PartyNumber,
    PartyType PartyType,
    string Name,
    string? OrganisationNumber,
    string? VatNumber,
    CountryCode CountryCode,
    string? Language,
    MasterDataStatus Status,
    bool IsSoleTrader,
    DateTimeOffset? AnonymisedAt,
    long Version) : IVersionedResult;

/// <summary>
/// The override of the party duplicate check a command may carry (R-MD-01, D-73, P8-15): overrideDuplicate with an
/// overrideReason of at most 500 characters. The reason is classified and recorded only when a match was found.
/// </summary>
public interface IDuplicateOverrideRequest
{
    bool OverrideDuplicate { get; }

    string? OverrideReason { get; }
}

/// <summary>GET /v1/kernel/parties/{id} (PARTY.READ, D-47): installation scope; a missing party is 404; the ETag is the version.</summary>
[Query("PARTY.READ")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record GetParty(Guid Id) : IQuery<PartyView>, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>
/// GET /v1/kernel/parties?status=&amp;partyType=&amp;countryCode=&amp;partyNumber= (PARTY.READ): the parties ordered by party
/// number, at most <see cref="OrganisationRoutes.ListLimit"/> rows (the step 3 list limit), filtered by any of status, party
/// type, country and party number. Anonymised parties are listed.
/// </summary>
[Query("PARTY.READ")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record ListParties(MasterDataStatus? Status = null, PartyType? PartyType = null, CountryCode? CountryCode = null, string? PartyNumber = null) : IQuery<IReadOnlyList<PartyView>>, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>The party routes (milestone 2 step 8b, P8-12; Build Brief, API conventions).</summary>
public static class PartyRoutes
{
    public const string Parties = "/v1/kernel/parties";
    public const string Party = "/v1/kernel/parties/{id}";
    public const string PartyUpdate = "/v1/kernel/parties/{id}/update";
    public const string PartyBlock = "/v1/kernel/parties/{id}/block";
    public const string PartyUnblock = "/v1/kernel/parties/{id}/unblock";
    public const string PartyDeactivate = "/v1/kernel/parties/{id}/deactivate";
    public const string PartyReactivate = "/v1/kernel/parties/{id}/reactivate";
    public const string PartyAnonymise = "/v1/kernel/parties/{id}/anonymise";

    /// <summary>The command routes the composition root maps through the kernel pipeline.</summary>
    public static IReadOnlyList<ICommandRoute> Commands { get; } =
    [
        new CommandRoute<CreateParty, PartyView>(Parties),
        new CommandRoute<UpdateParty, PartyView>(PartyUpdate),
        new CommandRoute<BlockParty, PartyView>(PartyBlock),
        new CommandRoute<UnblockParty, PartyView>(PartyUnblock),
        new CommandRoute<DeactivateParty, PartyView>(PartyDeactivate),
        new CommandRoute<ReactivateParty, PartyView>(PartyReactivate),
        new CommandRoute<AnonymiseParty, PartyView>(PartyAnonymise),
    ];
}

/// <summary>The permission a duplicate check override needs (D-73, P8-14): Sensitive, installation scope, checked inside the handler.</summary>
public static class PartyPermissions
{
    public const string OverrideDuplicate = "PARTY.OVERRIDE_DUPLICATE";
}
