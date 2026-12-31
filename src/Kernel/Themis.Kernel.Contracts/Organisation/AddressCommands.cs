using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Contracts.Organisation;

/// <summary>Phase 0 Specification, Address: what an address of a party is used for.</summary>
public enum AddressPurpose
{
    Legal,
    BillTo,
    ShipTo,
}

/// <summary>
/// ADDRESS.CREATE (milestone 3 step 3, D-88): an address of a party with one or more purposes, valid from validFrom (inclusive) to validTo
/// (exclusive; empty is open-ended). A party has at most one Legal address at a time (R-MD-02, legal_address_overlap). An Inactive or
/// anonymised party takes none (R-DOC-01). A Legal address takes the party duplicate check lock first (Lock order, class 0); when it
/// changes the party's stored postal key, the name check of R-MD-01 runs again, with the override of PARTY.CREATE. The address lines, the
/// postal code, the city, the region and the attention line are personal data (D-66). Installation scope and Normal.
/// </summary>
[CommandRules("D-66", "D-88", "R-MD-01", "R-MD-02", "R-DOC-01", "R-SEC-01", "R-LED-08", "R-TIME-01")]
[CommandAudits("Address")]
[CommandEvents("ADDRESS_CREATED")]
[CommandErrors("party_required", "purposes_required", "line1_required", "line1_too_long", "line2_too_long", "attention_too_long", "postal_code_required", "postal_code_too_long", "city_required", "city_too_long", "region_too_long", "country_code_required", "valid_from_required", "date_out_of_range", "valid_to_not_after_valid_from", "reason_required", "reason_too_long", "override_reason_without_override", "party_unknown", "party_inactive", "party_anonymised", "legal_address_overlap", "duplicate_party", "override_not_permitted")]
[Command("ADDRESS.CREATE")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record CreateAddress(
    Guid PartyId,
    [property: RequiredMember] IReadOnlyList<AddressPurpose>? Purposes,
    string Line1,
    string PostalCode,
    string City,
    CountryCode CountryCode,
    [property: RequiredMember] BusinessDate? ValidFrom,
    BusinessDate? ValidTo = null,
    string? Attention = null,
    string? Line2 = null,
    string? Region = null,
    bool OverrideDuplicate = false,
    string? OverrideReason = null) : ICommand<AddressView>, IScopedRequest, IDuplicateOverrideRequest, IAddressFields
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>
/// ADDRESS.UPDATE (milestone 3 step 3, D-88): the whole address on the current version (R-API-02), corrected in place and audited; an
/// optional field left out is cleared. A move is a validTo on the old address and a new address, two commands. The party is fixed from
/// creation: a request carrying one is invalid input (400, address_party_fixed). When the address is Legal before or after the command,
/// it takes the locks and runs the checks of ADDRESS.CREATE. An anonymised address and an address of an Inactive party are refused
/// (R-DOC-01).
/// </summary>
[CommandRules("D-66", "D-88", "R-API-02", "R-MD-01", "R-MD-02", "R-DOC-01", "R-SEC-01", "R-LED-08", "R-TIME-01")]
[CommandAudits("Address")]
[CommandEvents("ADDRESS_UPDATED")]
[CommandErrors("address_party_fixed", "purposes_required", "line1_required", "line1_too_long", "line2_too_long", "attention_too_long", "postal_code_required", "postal_code_too_long", "city_required", "city_too_long", "region_too_long", "country_code_required", "valid_from_required", "date_out_of_range", "valid_to_not_after_valid_from", "reason_required", "reason_too_long", "override_reason_without_override", "address_not_found", "version_stale", "address_anonymised", "party_inactive", "party_anonymised", "legal_address_overlap", "duplicate_party", "override_not_permitted")]
[Command("ADDRESS.UPDATE")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record UpdateAddress(
    Guid Id,
    [property: RequiredMember] IReadOnlyList<AddressPurpose>? Purposes,
    string Line1,
    string PostalCode,
    string City,
    CountryCode CountryCode,
    [property: RequiredMember] BusinessDate? ValidFrom,
    long ExpectedVersion,
    BusinessDate? ValidTo = null,
    string? Attention = null,
    string? Line2 = null,
    string? Region = null,
    bool OverrideDuplicate = false,
    string? OverrideReason = null,
    Guid? PartyId = null) : ICommand<AddressView>, IVersionedCommand, IScopedRequest, IDuplicateOverrideRequest, IAddressFields
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>
/// ADDRESS.ANONYMISE (milestone 3 step 3, D-88): erases the personal data of one address of any party, a company's own party included. This
/// cannot be undone. Sensitive, and held by no owner role. The address has a validTo, which may lie in the future (otherwise
/// address_not_ended), is not anonymised yet (address_anonymised) and is named by no site and by no party role of any status
/// (address_in_use, naming up to 10 of them), each 422 under R-DOC-01. line1, postalCode and city become the fixed text "Anonymised", attention, line2 and region are emptied, and every
/// PersonalDataValue row of the address is erased. The purposes, the country and the validity stay, so a Legal address keeps its period.
/// A Legal address takes the duplicate check lock first and the party's postal key is written again from the Legal addresses left; the name
/// check does not run, because a match must not stop an erasure. A stored command response keeps the fields until it expires (P8-16).
/// </summary>
[CommandRules("D-66", "D-88", "R-API-02", "R-DOC-01", "R-MD-03", "R-LED-08")]
[CommandAudits("Address")]
[CommandEvents("ADDRESS_ANONYMISED")]
[CommandErrors("address_not_found", "version_stale", "address_anonymised", "address_not_ended", "address_in_use")]
[Command("ADDRESS.ANONYMISE")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record AnonymiseAddress(Guid Id, long ExpectedVersion) : ICommand<AddressView>, IVersionedCommand, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>The fields ADDRESS.CREATE and ADDRESS.UPDATE share.</summary>
public interface IAddressFields
{
    IReadOnlyList<AddressPurpose>? Purposes { get; }

    string? Attention { get; }

    string Line1 { get; }

    string? Line2 { get; }

    string PostalCode { get; }

    string City { get; }

    string? Region { get; }

    CountryCode CountryCode { get; }

    BusinessDate? ValidFrom { get; }

    BusinessDate? ValidTo { get; }
}

/// <summary>An address as the commands and queries return it (Specification, Address): valid from validFrom to the day before validTo; isAnonymised marks an erased one.</summary>
public sealed record AddressView(
    Guid Id,
    Guid PartyId,
    IReadOnlyList<AddressPurpose> Purposes,
    string? Attention,
    string Line1,
    string? Line2,
    string PostalCode,
    string City,
    string? Region,
    CountryCode CountryCode,
    BusinessDate ValidFrom,
    BusinessDate? ValidTo,
    bool IsAnonymised,
    long Version) : IVersionedResult;

/// <summary>GET /v1/kernel/addresses/{id} (ADDRESS.READ): installation scope; a missing address is 404.</summary>
[Query("ADDRESS.READ")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record GetAddress(Guid Id) : IQuery<AddressView>, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>GET /v1/kernel/addresses?partyId= (ADDRESS.READ): the addresses of one party ordered by validFrom and id, anonymised ones included, at most <see cref="OrganisationRoutes.ListLimit"/> rows.</summary>
[Query("ADDRESS.READ")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record ListAddresses(Guid PartyId) : IQuery<IReadOnlyList<AddressView>>, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>The address routes (milestone 3 step 3, D-88; Build Brief, API conventions).</summary>
public static class AddressRoutes
{
    public const string Addresses = "/v1/kernel/addresses";
    public const string Address = "/v1/kernel/addresses/{id}";
    public const string Update = "/v1/kernel/addresses/{id}/update";
    public const string Anonymise = "/v1/kernel/addresses/{id}/anonymise";

    /// <summary>The command routes the composition root maps through the kernel pipeline.</summary>
    public static IReadOnlyList<ICommandRoute> Commands { get; } =
    [
        new CommandRoute<CreateAddress, AddressView>(Addresses),
        new CommandRoute<UpdateAddress, AddressView>(Update),
        new CommandRoute<AnonymiseAddress, AddressView>(Anonymise),
    ];
}
