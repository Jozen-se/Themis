using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;

namespace Themis.Kernel.Contracts.Organisation;

/// <summary>Phase 0 Specification, Contact: what a contact person of a party is asked about.</summary>
public enum ContactPurpose
{
    Ordering,
    Invoicing,
    Delivery,
    Certificates,
}

/// <summary>Phase 0 Specification, Contact: the two states of a contact.</summary>
public enum ContactStatus
{
    Active,
    Inactive,
}

/// <summary>
/// CONTACT.CREATE (milestone 3 step 3, D-88): a contact person of a party, Active, with any of four purposes or none. An Inactive or
/// anonymised party takes none (R-DOC-01); a company's own party takes contacts as any other. The name, the e-mail address, the phone
/// number and the job title are personal data (D-66). The e-mail address is checked by shape only: one @ with text on both sides and no
/// space. Installation scope and Normal.
/// </summary>
[CommandRules("D-66", "D-88", "R-DOC-01", "R-LED-08")]
[CommandAudits("Contact")]
[CommandEvents("CONTACT_CREATED")]
[CommandErrors("party_required", "name_required", "name_too_long", "email_too_long", "email_invalid", "phone_too_long", "job_title_too_long", "party_unknown", "party_inactive", "party_anonymised")]
[Command("CONTACT.CREATE")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record CreateContact(
    Guid PartyId,
    string Name,
    string? Email = null,
    string? Phone = null,
    string? JobTitle = null,
    IReadOnlyList<ContactPurpose>? Purposes = null) : ICommand<ContactView>, IScopedRequest, IContactFields
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>
/// CONTACT.UPDATE (milestone 3 step 3, D-88): the whole Active contact on the current version (R-API-02); an optional field left out is
/// cleared. The party is fixed from creation: a request carrying one is invalid input (400, contact_party_fixed). An Inactive contact, an
/// anonymised one and a contact of an Inactive party are refused (R-DOC-01).
/// </summary>
[CommandRules("D-66", "D-88", "R-API-02", "R-DOC-01", "R-LED-08")]
[CommandAudits("Contact")]
[CommandEvents("CONTACT_UPDATED")]
[CommandErrors("contact_party_fixed", "name_required", "name_too_long", "email_too_long", "email_invalid", "phone_too_long", "job_title_too_long", "contact_not_found", "version_stale", "contact_anonymised", "transition_not_allowed", "party_inactive", "party_anonymised")]
[Command("CONTACT.UPDATE")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record UpdateContact(
    Guid Id,
    string Name,
    long ExpectedVersion,
    string? Email = null,
    string? Phone = null,
    string? JobTitle = null,
    IReadOnlyList<ContactPurpose>? Purposes = null,
    Guid? PartyId = null) : ICommand<ContactView>, IVersionedCommand, IScopedRequest, IContactFields
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>CONTACT.DEACTIVATE (milestone 3 step 3, D-88): Active to Inactive on the current version, whatever the status of the party.</summary>
[CommandRules("D-88", "R-API-02", "R-DOC-01", "R-MD-03", "R-LED-08")]
[CommandAudits("Contact")]
[CommandEvents("CONTACT_DEACTIVATED")]
[CommandErrors("contact_not_found", "version_stale", "contact_anonymised", "transition_not_allowed")]
[Command("CONTACT.DEACTIVATE")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record DeactivateContact(Guid Id, long ExpectedVersion) : ICommand<ContactView>, IVersionedCommand, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>CONTACT.REACTIVATE (milestone 3 step 3, D-88): Inactive to Active on the current version; an anonymised contact stays Inactive (R-DOC-01, contact_anonymised).</summary>
[CommandRules("D-88", "R-API-02", "R-DOC-01", "R-MD-03", "R-LED-08")]
[CommandAudits("Contact")]
[CommandEvents("CONTACT_REACTIVATED")]
[CommandErrors("contact_not_found", "version_stale", "contact_anonymised", "transition_not_allowed")]
[Command("CONTACT.REACTIVATE")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record ReactivateContact(Guid Id, long ExpectedVersion) : ICommand<ContactView>, IVersionedCommand, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>
/// CONTACT.ANONYMISE (milestone 3 step 3, D-88): erases the personal data of one Inactive contact of any party. This cannot be undone.
/// Sensitive, and held by no owner role. The name becomes the fixed text "Anonymised contact", the e-mail address, the phone number and
/// the job title are emptied, and every PersonalDataValue row of the contact is erased. A stored command response keeps the fields until
/// it expires (P8-16).
/// </summary>
[CommandRules("D-66", "D-88", "R-API-02", "R-DOC-01", "R-MD-03", "R-LED-08")]
[CommandAudits("Contact")]
[CommandEvents("CONTACT_ANONYMISED")]
[CommandErrors("contact_not_found", "version_stale", "contact_anonymised", "transition_not_allowed")]
[Command("CONTACT.ANONYMISE")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record AnonymiseContact(Guid Id, long ExpectedVersion) : ICommand<ContactView>, IVersionedCommand, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>The fields CONTACT.CREATE and CONTACT.UPDATE share.</summary>
public interface IContactFields
{
    string Name { get; }

    string? Email { get; }

    string? Phone { get; }

    string? JobTitle { get; }

    IReadOnlyList<ContactPurpose>? Purposes { get; }
}

/// <summary>A contact as the commands and queries return it (Specification, Contact); isAnonymised marks an erased one.</summary>
public sealed record ContactView(
    Guid Id,
    Guid PartyId,
    string Name,
    string? Email,
    string? Phone,
    string? JobTitle,
    IReadOnlyList<ContactPurpose> Purposes,
    ContactStatus Status,
    bool IsAnonymised,
    long Version) : IVersionedResult;

/// <summary>GET /v1/kernel/contacts/{id} (CONTACT.READ): installation scope; a missing contact is 404.</summary>
[Query("CONTACT.READ")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record GetContact(Guid Id) : IQuery<ContactView>, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>GET /v1/kernel/contacts?partyId= (CONTACT.READ): the contacts of one party ordered by name and id, Inactive and anonymised ones included, at most <see cref="OrganisationRoutes.ListLimit"/> rows.</summary>
[Query("CONTACT.READ")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record ListContacts(Guid PartyId) : IQuery<IReadOnlyList<ContactView>>, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>The contact routes (milestone 3 step 3, D-88; Build Brief, API conventions).</summary>
public static class ContactRoutes
{
    public const string Contacts = "/v1/kernel/contacts";
    public const string Contact = "/v1/kernel/contacts/{id}";
    public const string Update = "/v1/kernel/contacts/{id}/update";
    public const string Deactivate = "/v1/kernel/contacts/{id}/deactivate";
    public const string Reactivate = "/v1/kernel/contacts/{id}/reactivate";
    public const string Anonymise = "/v1/kernel/contacts/{id}/anonymise";

    /// <summary>The command routes the composition root maps through the kernel pipeline.</summary>
    public static IReadOnlyList<ICommandRoute> Commands { get; } =
    [
        new CommandRoute<CreateContact, ContactView>(Contacts),
        new CommandRoute<UpdateContact, ContactView>(Update),
        new CommandRoute<DeactivateContact, ContactView>(Deactivate),
        new CommandRoute<ReactivateContact, ContactView>(Reactivate),
        new CommandRoute<AnonymiseContact, ContactView>(Anonymise),
    ];
}
