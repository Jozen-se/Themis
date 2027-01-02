using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Contracts.Organisation;

/// <summary>Phase 0 Specification, PartyRole: what a company does with a party. Only Supplier is accepted until sales is built (D-88).</summary>
public enum PartyRoleType
{
    Customer,
    Supplier,
    Carrier,
}

/// <summary>Phase 0 Specification, PartyRole: whether the party is registered for VAT, an input to tax rules; nothing reads it before Phase 2.</summary>
public enum VatStatus
{
    Registered,
    NotRegistered,
}

/// <summary>
/// PARTY_ROLE.CREATE (milestone 3 step 3, P33-7, P33-8, D-88): makes a party a supplier of the company in the body, Active, with the terms the
/// company trades on. The party is Active and not anonymised, and not the company's own party; the company is Active (R-DOC-01). One role
/// per party, company and role type (R-MD-05, also under a race, RR-45); only role type Supplier is accepted (400, role_type_not_supported).
/// The currency and the payment terms exist; the default bill-to and ship-to address are addresses of the party with that purpose, not
/// anonymised, whatever their validity, since no rule knows today (R-TIME-01). complete_delivery_only is refused for a supplier. The
/// incoterm place names a place, not a street address. Nothing reads a role yet. Company scope and Normal.
/// </summary>
[CommandRules("D-88", "R-DOC-01", "R-MD-05", "RR-45", "R-MON-01", "R-LED-08", "R-SEC-01")]
[CommandAudits("PartyRole")]
[CommandEvents("PARTY_ROLE_CREATED")]
[CommandErrors("party_required", "company_required", "role_type_required", "role_type_not_supported", "currency_required", "payment_terms_required", "party_posting_group_required", "vat_status_required", "incoterm_unknown", "incoterm_place_too_long", "complete_delivery_not_supported", "over_delivery_tolerance_out_of_range", "value_out_of_range", "valid_from_required", "valid_to_not_after_valid_from", "date_out_of_range", "party_unknown", "company_unknown", "currency_unknown", "payment_terms_unknown", "default_bill_to_address_unknown", "default_bill_to_address_purpose", "default_ship_to_address_unknown", "default_ship_to_address_purpose", "address_anonymised", "party_anonymised", "party_inactive", "party_blocked", "party_own_company", "company_not_active", "party_role_duplicate")]
[Command("PARTY_ROLE.CREATE")]
[ScopeKinds(ScopeKind.Company)]
public sealed record CreatePartyRole(
    Guid CompanyId,
    Guid PartyId,
    [property: RequiredMember] PartyRoleType? RoleType,
    CurrencyCode Currency,
    Guid PaymentTermsId,
    [property: RequiredMember] PartyPostingGroup? PartyPostingGroup,
    [property: RequiredMember] VatStatus? VatStatus,
    [property: RequiredMember] BusinessDate? ValidFrom,
    BusinessDate? ValidTo = null,
    string? Incoterm = null,
    string? IncotermPlace = null,
    Guid? DefaultBillToAddressId = null,
    Guid? DefaultShipToAddressId = null,
    bool CompleteDeliveryOnly = false,
    decimal? OverDeliveryTolerancePct = null) : ICommand<PartyRoleView>, IScopedRequest, IPartyRoleFields
{
    public RequestScope Scope => RequestScope.ForCompany(CompanyId);
}

/// <summary>
/// PARTY_ROLE.UPDATE (milestone 3 step 3, P33-7, D-88): the whole Active or Blocked role on the current version (R-API-02), corrected in
/// place; an optional member left out is cleared, the tolerance to 0. The party, the company and the role type are fixed from creation: a
/// request carrying one is invalid input (400, party_role_party_fixed, party_role_company_fixed, party_role_type_fixed). A default address
/// is checked when it changes, so one that has ended or lost its purpose since may stay.
/// </summary>
[CommandRules("D-88", "R-API-02", "R-DOC-01", "R-MON-01", "R-LED-08", "R-SEC-01")]
[CommandAudits("PartyRole")]
[CommandEvents("PARTY_ROLE_UPDATED")]
[CommandErrors("party_role_party_fixed", "party_role_company_fixed", "party_role_type_fixed", "currency_required", "payment_terms_required", "party_posting_group_required", "vat_status_required", "incoterm_unknown", "incoterm_place_too_long", "complete_delivery_not_supported", "over_delivery_tolerance_out_of_range", "value_out_of_range", "valid_from_required", "valid_to_not_after_valid_from", "date_out_of_range", "party_role_not_found", "version_stale", "transition_not_allowed", "currency_unknown", "payment_terms_unknown", "default_bill_to_address_unknown", "default_bill_to_address_purpose", "default_ship_to_address_unknown", "default_ship_to_address_purpose", "address_anonymised")]
[Command("PARTY_ROLE.UPDATE")]
[ScopeKinds(ScopeKind.Company)]
public sealed record UpdatePartyRole(
    Guid Id,
    CurrencyCode Currency,
    Guid PaymentTermsId,
    [property: RequiredMember] PartyPostingGroup? PartyPostingGroup,
    [property: RequiredMember] VatStatus? VatStatus,
    [property: RequiredMember] BusinessDate? ValidFrom,
    long ExpectedVersion,
    BusinessDate? ValidTo = null,
    string? Incoterm = null,
    string? IncotermPlace = null,
    Guid? DefaultBillToAddressId = null,
    Guid? DefaultShipToAddressId = null,
    bool CompleteDeliveryOnly = false,
    decimal? OverDeliveryTolerancePct = null,
    Guid? PartyId = null,
    Guid? CompanyId = null,
    PartyRoleType? RoleType = null) : ICommand<PartyRoleView>, IVersionedCommand, IPartyRoleFields;

/// <summary>
/// PARTY_ROLE.BLOCK (milestone 3 step 3, D-88): Active to Blocked on the current version, with a reason of at most 500 characters. The reason
/// is classified as that of PARTY.BLOCK is: the audit event holds it as a reference (D-66), and PARTY_ROLE_BLOCKED carries none.
/// </summary>
[CommandRules("D-66", "D-88", "R-API-02", "R-DOC-01", "R-LED-08", "R-SEC-01")]
[CommandAudits("PartyRole")]
[CommandEvents("PARTY_ROLE_BLOCKED")]
[CommandErrors("reason_required", "reason_too_long", "party_role_not_found", "version_stale", "transition_not_allowed")]
[Command("PARTY_ROLE.BLOCK")]
[ScopeKinds(ScopeKind.Company)]
public sealed record BlockPartyRole(Guid Id, string? Reason, long ExpectedVersion) : ICommand<PartyRoleView>, IVersionedCommand;

/// <summary>PARTY_ROLE.UNBLOCK (milestone 3 step 3, P33-8, D-88): Blocked to Active on the current version, while the party is Active (R-DOC-01, party_blocked).</summary>
[CommandRules("D-88", "R-API-02", "R-DOC-01", "R-LED-08", "R-SEC-01")]
[CommandAudits("PartyRole")]
[CommandEvents("PARTY_ROLE_UNBLOCKED")]
[CommandErrors("party_role_not_found", "version_stale", "transition_not_allowed", "party_blocked")]
[Command("PARTY_ROLE.UNBLOCK")]
[ScopeKinds(ScopeKind.Company)]
public sealed record UnblockPartyRole(Guid Id, long ExpectedVersion) : ICommand<PartyRoleView>, IVersionedCommand;

/// <summary>
/// PARTY_ROLE.DEACTIVATE (milestone 3 step 3, D-88): Active or Blocked to Inactive on the current version. It is not refused because an
/// ItemCompany row names the role as its preferred supplier. Refused while a document in an open status names the role (open_documents; S5-9, D-90); the answer names at most 10.
/// </summary>
[CommandRules("D-88", "D-90", "R-API-02", "R-DOC-01", "R-MD-03", "R-LED-08", "R-SEC-01")]
[CommandAudits("PartyRole")]
[CommandEvents("PARTY_ROLE_DEACTIVATED")]
[CommandErrors("party_role_not_found", "version_stale", "transition_not_allowed", "open_documents")]
[Command("PARTY_ROLE.DEACTIVATE")]
[ScopeKinds(ScopeKind.Company)]
public sealed record DeactivatePartyRole(Guid Id, long ExpectedVersion) : ICommand<PartyRoleView>, IVersionedCommand;

/// <summary>PARTY_ROLE.REACTIVATE (milestone 3 step 3, P33-8, D-88): Inactive to Active on the current version, while the party is Active and not anonymised (R-DOC-01).</summary>
[CommandRules("D-88", "R-API-02", "R-DOC-01", "R-MD-03", "R-LED-08", "R-SEC-01")]
[CommandAudits("PartyRole")]
[CommandEvents("PARTY_ROLE_REACTIVATED")]
[CommandErrors("party_role_not_found", "version_stale", "transition_not_allowed", "party_anonymised", "party_inactive", "party_blocked")]
[Command("PARTY_ROLE.REACTIVATE")]
[ScopeKinds(ScopeKind.Company)]
public sealed record ReactivatePartyRole(Guid Id, long ExpectedVersion) : ICommand<PartyRoleView>, IVersionedCommand;

/// <summary>The fields PARTY_ROLE.CREATE and PARTY_ROLE.UPDATE share.</summary>
public interface IPartyRoleFields
{
    CurrencyCode Currency { get; }

    Guid PaymentTermsId { get; }

    PartyPostingGroup? PartyPostingGroup { get; }

    VatStatus? VatStatus { get; }

    BusinessDate? ValidFrom { get; }

    BusinessDate? ValidTo { get; }

    string? Incoterm { get; }

    string? IncotermPlace { get; }

    Guid? DefaultBillToAddressId { get; }

    Guid? DefaultShipToAddressId { get; }

    bool CompleteDeliveryOnly { get; }

    decimal? OverDeliveryTolerancePct { get; }
}

/// <summary>
/// A party role as the commands and queries return it (Specification, PartyRole). It names its party by id only: the party's name is personal
/// data and is read with PARTY.READ (D-66). validTo is the first day the terms no longer apply.
/// </summary>
public sealed record PartyRoleView(
    Guid Id,
    Guid PartyId,
    Guid CompanyId,
    PartyRoleType RoleType,
    MasterDataStatus Status,
    CurrencyCode Currency,
    Guid PaymentTermsId,
    PartyPostingGroup PartyPostingGroup,
    VatStatus VatStatus,
    string? Incoterm,
    string? IncotermPlace,
    Guid? DefaultBillToAddressId,
    Guid? DefaultShipToAddressId,
    bool CompleteDeliveryOnly,
    Percent OverDeliveryTolerancePct,
    BusinessDate ValidFrom,
    BusinessDate? ValidTo,
    long Version) : IVersionedResult;

/// <summary>GET /v1/kernel/companies/{companyId}/party-roles/{id} (PARTY_ROLE.READ, D-47): one role of the company; a role of another company is 404 (D-79).</summary>
[Query("PARTY_ROLE.READ")]
[ScopeKinds(ScopeKind.Company)]
public sealed record GetPartyRole(Guid CompanyId, Guid Id) : IQuery<PartyRoleView>, IScopedRequest
{
    public RequestScope Scope => RequestScope.ForCompany(CompanyId);
}

/// <summary>
/// GET /v1/kernel/companies/{companyId}/party-roles?partyId= (PARTY_ROLE.READ): the company's roles, or those of one party when partyId is
/// given, in any status, ordered by party number, role type and id, at most <see cref="OrganisationRoutes.ListLimit"/> rows.
/// </summary>
[Query("PARTY_ROLE.READ")]
[ScopeKinds(ScopeKind.Company)]
public sealed record ListPartyRoles(Guid CompanyId, Guid? PartyId = null) : IQuery<IReadOnlyList<PartyRoleView>>, IScopedRequest
{
    public RequestScope Scope => RequestScope.ForCompany(CompanyId);
}

/// <summary>The party role routes (milestone 3 step 3, D-88; Build Brief, API conventions).</summary>
public static class PartyRoleRoutes
{
    public const string PartyRoles = "/v1/kernel/party-roles";
    public const string Update = "/v1/kernel/party-roles/{id}/update";
    public const string Block = "/v1/kernel/party-roles/{id}/block";
    public const string Unblock = "/v1/kernel/party-roles/{id}/unblock";
    public const string Deactivate = "/v1/kernel/party-roles/{id}/deactivate";
    public const string Reactivate = "/v1/kernel/party-roles/{id}/reactivate";
    public const string PartyRole = "/v1/kernel/companies/{companyId}/party-roles/{id}";
    public const string CompanyPartyRoles = "/v1/kernel/companies/{companyId}/party-roles";

    /// <summary>The command routes the composition root maps through the kernel pipeline.</summary>
    public static IReadOnlyList<ICommandRoute> Commands { get; } =
    [
        new CommandRoute<CreatePartyRole, PartyRoleView>(PartyRoles),
        new CommandRoute<UpdatePartyRole, PartyRoleView>(Update),
        new CommandRoute<BlockPartyRole, PartyRoleView>(Block),
        new CommandRoute<UnblockPartyRole, PartyRoleView>(Unblock),
        new CommandRoute<DeactivatePartyRole, PartyRoleView>(Deactivate),
        new CommandRoute<ReactivatePartyRole, PartyRoleView>(Reactivate),
    ];
}
