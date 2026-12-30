using System.Data.Common;
using System.Globalization;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Messaging;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Organisation;

/// <summary>The codes, names, shared checks and audit fields of the contact commands (milestone 3 step 3, D-88).</summary>
internal static class Contacts
{
    public const string AggregateType = "CONTACT";
    public const string Entity = PersonalDataRegistry.ContactEntity;
    public const string NotFound = "contact_not_found";
    public const string PartyFixed = "contact_party_fixed";
    public const string Anonymised = "contact_anonymised";

    /// <summary>The fixed name an erasure writes (D-88); the database check ck_contact_anonymised holds it.</summary>
    public const string AnonymisedName = "Anonymised contact";

    public const int EmailMaxLength = 254;
    public const int PhoneMaxLength = 50;
    public const int JobTitleMaxLength = 100;

    /// <summary>The contact a CREATE or an UPDATE writes: the fields trimmed, an empty optional one null, each purpose once, Active.</summary>
    public static ContactView From(Guid id, Guid partyId, IContactFields fields, long version) => new(id, partyId, fields.Name.Trim(), OrganisationValidation.Trimmed(fields.Email),
        OrganisationValidation.Trimmed(fields.Phone), OrganisationValidation.Trimmed(fields.JobTitle), [.. (fields.Purposes ?? []).Distinct().Order()], ContactStatus.Active, IsAnonymised: false, version);

    /// <summary>The shape checks CONTACT.CREATE and UPDATE share (RR-51): pure, before the transaction, never stored.</summary>
    public static IEnumerable<Error> Validate(IContactFields fields)
    {
        foreach (Error error in OrganisationValidation.Name(fields.Name, "name", "The name")
            .Concat(OrganisationValidation.Name(fields.Email, "email", "The e-mail address", required: false, maxLength: EmailMaxLength))
            .Concat(OrganisationValidation.Name(fields.Phone, "phone", "The phone number", required: false, maxLength: PhoneMaxLength))
            .Concat(OrganisationValidation.Name(fields.JobTitle, "job_title", "The job title", required: false, maxLength: JobTitleMaxLength)))
        {
            yield return error;
        }

        // D-88: the shape only, one @ with text on both sides and no space; whether the address exists is not known here.
        if (OrganisationValidation.Trimmed(fields.Email) is { } email && (email.Any(char.IsWhiteSpace) || email.Split('@') is not [{ Length: > 0 }, { Length: > 0 }]))
        {
            yield return Error.Validation("email_invalid", "An e-mail address has one @ with text on both sides and no space.", details: OrganisationValidation.Field("email"));
        }
    }

    public static IReadOnlyDictionary<string, string?> Fields(ContactView c) => new Dictionary<string, string?>(StringComparer.Ordinal)
    {
        ["partyId"] = c.PartyId.ToString(),
        ["name"] = c.Name,
        ["email"] = c.Email,
        ["phone"] = c.Phone,
        ["jobTitle"] = c.JobTitle,
        ["purposes"] = string.Join(", ", c.Purposes),
        ["status"] = c.Status.ToString(),
        ["version"] = c.Version.ToString(CultureInfo.InvariantCulture),
    };

    public static void Publish(ICommandContext context, string verb, ContactView contact) =>
        context.Outbox.Publish(EventNames.Generated(AggregateType, verb), EventNames.DefaultSchemaVersion, AggregateType, contact.Id, companyId: null, ContactEventPayload.From(contact));

    /// <summary>
    /// The effects of an erasure on one contact (D-66, D-88): the fixed name, the emptied fields, the flag, Inactive and a new version by a
    /// versioned update, every PersonalDataValue row erased, one audit event and one event. Null when the row changed since it was read.
    /// PARTY.ANONYMISE erases an Active contact too, whose change of status the audit event then holds.
    /// </summary>
    public static async Task<ContactView?> EraseAsync(ICommandContext context, ContactView before, CancellationToken cancellationToken)
    {
        ContactView after = before with { Name = AnonymisedName, Email = null, Phone = null, JobTitle = null, Status = ContactStatus.Inactive, IsAnonymised = true, Version = before.Version + 1 };
        if (await ContactStore.UpdateAsync(context.UnitOfWork, after, before.Version, context.Now, context.Principal.UserId, cancellationToken) != 1)
        {
            return null;
        }

        await PartyStore.EraseValuesAsync(context.UnitOfWork, Entity, before.Id, context.Now, cancellationToken);
        Dictionary<string, FieldChange> changes = PartyDetails.Erasure(before.Version, ("name", before.Name), ("email", before.Email), ("phone", before.Phone), ("jobTitle", before.JobTitle));
        if (before.Status != after.Status)
        {
            changes["status"] = new FieldChange(before.Status.ToString(), after.Status.ToString());
        }

        context.Audit.Record(Entity, before.Id, changes);
        Publish(context, PartyCommandNames.Anonymise, after);
        return after;
    }
}

/// <summary>The payload of every CONTACT event (D-66, D-88): an explicit record without a classified field. Schema version 1.</summary>
internal sealed record ContactEventPayload(Guid Id, Guid PartyId, IReadOnlyList<ContactPurpose> Purposes, ContactStatus Status, bool IsAnonymised, long Version)
{
    public static ContactEventPayload From(ContactView contact) => new(contact.Id, contact.PartyId, contact.Purposes, contact.Status, contact.IsAnonymised, contact.Version);
}

/// <summary>CONTACT.CREATE (D-88): the party row FOR SHARE first (R-LED-08, lock order row 1), whose status decides, then the insert.</summary>
internal sealed class CreateContactHandler : ICommandHandler<CreateContact, ContactView>
{
    private const string Name = "CONTACT.CREATE";

    private readonly IPartyDetailSeam _seam;

    public CreateContactHandler(IPartyDetailSeam seam)
    {
        _seam = seam;
    }

    public async Task<Result<ContactView>> HandleAsync(CreateContact command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        if (await PartyDetails.LockPartyForShareAsync(context.UnitOfWork, command.PartyId, cancellationToken) is not { } party)
        {
            return Error.Validation(PartyDetails.PartyUnknown, $"Party {command.PartyId} does not exist.", details: OrganisationValidation.Field("partyId"));
        }

        await _seam.AfterPartyLockAsync(Name, cancellationToken);
        if (PartyDetails.Refusal(party, Name) is { } refusal)
        {
            return refusal;
        }

        ContactView contact = Contacts.From(EntityId.New(), command.PartyId, command, version: 1);
        await ContactStore.InsertAsync(context.UnitOfWork, contact, context.Now, context.Principal.UserId, cancellationToken);
        await _seam.AfterWritesAsync(Name, cancellationToken);
        context.Audit.Record(Contacts.Entity, contact.Id, OrganisationAudit.Diff(null, Contacts.Fields(contact)));
        Contacts.Publish(context, PartyCommandNames.Create, contact);
        return contact;
    }
}

/// <summary>
/// The commands on an existing contact (D-88): the first read (404, 412, contact_anonymised, the state), the party row FOR SHARE, then the
/// versioned update of the contact (R-LED-08, R-API-02).
/// </summary>
internal static class ContactLifecycle
{
    public static async Task<Result<ContactView>> ChangeAsync(
        Guid id,
        long expectedVersion,
        string verb,
        ContactStatus from,
        Func<ContactView, ContactView> change,
        bool refuseOnInactiveParty,
        IPartyDetailSeam seam,
        ICommandContext context,
        CancellationToken cancellationToken)
    {
        IUnitOfWork unitOfWork = context.UnitOfWork;
        ContactView? before = await ContactStore.FindAsync(unitOfWork, id, cancellationToken);
        if (before is null)
        {
            return Error.NotFound(Contacts.NotFound, $"Contact {id} does not exist.");
        }

        if (before.Version != expectedVersion)
        {
            return Error.PreconditionFailed(OrganisationErrors.VersionStale, $"Contact {id} is at version {before.Version}, not {expectedVersion}.");
        }

        // R-DOC-01 (D-88): an anonymised contact takes CONTACT.READ only.
        if (before.IsAnonymised)
        {
            return Error.Rule(OrganisationErrors.RuleGuard, Contacts.Anonymised, $"Contact {id} was anonymised and can only be read (R-MD-03).");
        }

        if (before.Status != from)
        {
            return Error.Rule(OrganisationErrors.RuleGuard, OrganisationErrors.TransitionNotAllowed, $"CONTACT.{verb} is not allowed on contact {id} in {before.Status}.");
        }

        LockedParty party = await PartyDetails.LockPartyForShareAsync(unitOfWork, before.PartyId, cancellationToken) ?? throw new InvalidOperationException($"Contact {id} names a party that does not exist (R-MD-03).");
        await seam.AfterPartyLockAsync($"CONTACT.{verb}", cancellationToken);
        if (refuseOnInactiveParty && PartyDetails.Refusal(party, $"CONTACT.{verb}") is { } refusal)
        {
            return refusal;
        }

        ContactView? after;
        if (string.Equals(verb, PartyCommandNames.Anonymise, StringComparison.Ordinal))
        {
            after = await Contacts.EraseAsync(context, before, cancellationToken);
        }
        else
        {
            after = change(before) with { Version = before.Version + 1 };
            after = await ContactStore.UpdateAsync(unitOfWork, after, expectedVersion, context.Now, context.Principal.UserId, cancellationToken) == 1 ? after : null;
            if (after is not null)
            {
                context.Audit.Record(Contacts.Entity, id, OrganisationAudit.Diff(Contacts.Fields(before), Contacts.Fields(after)));
                Contacts.Publish(context, verb, after);
            }
        }

        if (after is null)
        {
            return Error.PreconditionFailed(OrganisationErrors.VersionStale, $"Contact {id} changed since version {expectedVersion} was read.");
        }

        await seam.AfterWritesAsync($"CONTACT.{verb}", cancellationToken);
        return after;
    }
}

/// <summary>CONTACT.UPDATE (D-88): the whole Active contact; refused on an Inactive or anonymised party.</summary>
internal sealed class UpdateContactHandler : ICommandHandler<UpdateContact, ContactView>
{
    private readonly IPartyDetailSeam _seam;

    public UpdateContactHandler(IPartyDetailSeam seam)
    {
        _seam = seam;
    }

    public Task<Result<ContactView>> HandleAsync(UpdateContact command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        return ContactLifecycle.ChangeAsync(command.Id, command.ExpectedVersion, PartyCommandNames.Update, ContactStatus.Active, before => Contacts.From(before.Id, before.PartyId, command, before.Version),
            refuseOnInactiveParty: true, _seam, context, cancellationToken);
    }
}

/// <summary>CONTACT.DEACTIVATE (D-88): Active to Inactive, whatever the status of the party.</summary>
internal sealed class DeactivateContactHandler : ICommandHandler<DeactivateContact, ContactView>
{
    private readonly IPartyDetailSeam _seam;

    public DeactivateContactHandler(IPartyDetailSeam seam)
    {
        _seam = seam;
    }

    public Task<Result<ContactView>> HandleAsync(DeactivateContact command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        return ContactLifecycle.ChangeAsync(command.Id, command.ExpectedVersion, PartyCommandNames.Deactivate, ContactStatus.Active, before => before with { Status = ContactStatus.Inactive },
            refuseOnInactiveParty: false, _seam, context, cancellationToken);
    }
}

/// <summary>CONTACT.REACTIVATE (D-88): Inactive to Active, whatever the status of the party; an anonymised contact stays Inactive.</summary>
internal sealed class ReactivateContactHandler : ICommandHandler<ReactivateContact, ContactView>
{
    private readonly IPartyDetailSeam _seam;

    public ReactivateContactHandler(IPartyDetailSeam seam)
    {
        _seam = seam;
    }

    public Task<Result<ContactView>> HandleAsync(ReactivateContact command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        return ContactLifecycle.ChangeAsync(command.Id, command.ExpectedVersion, PartyCommandNames.Reactivate, ContactStatus.Inactive, before => before with { Status = ContactStatus.Active },
            refuseOnInactiveParty: false, _seam, context, cancellationToken);
    }
}

/// <summary>CONTACT.ANONYMISE (D-66, D-88): from Inactive to Inactive, erased; whatever the status and the kind of the party.</summary>
internal sealed class AnonymiseContactHandler : ICommandHandler<AnonymiseContact, ContactView>
{
    private readonly IPartyDetailSeam _seam;

    public AnonymiseContactHandler(IPartyDetailSeam seam)
    {
        _seam = seam;
    }

    public Task<Result<ContactView>> HandleAsync(AnonymiseContact command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        return ContactLifecycle.ChangeAsync(command.Id, command.ExpectedVersion, PartyCommandNames.Anonymise, ContactStatus.Inactive, before => before,
            refuseOnInactiveParty: false, _seam, context, cancellationToken);
    }
}

/// <summary>CONTACT.CREATE's shape checks before the transaction (RR-51).</summary>
internal sealed class CreateContactValidator : ICommandValidator<CreateContact>
{
    public IEnumerable<Error> Validate(CreateContact command)
    {
        ArgumentNullException.ThrowIfNull(command);
        IEnumerable<Error> party = OrganisationValidation.RequiredId(command.PartyId, "party", "A contact's party") is { } error ? [error] : [];
        return party.Concat(Contacts.Validate(command));
    }
}

/// <summary>CONTACT.UPDATE's shape checks before the transaction (RR-51); the party is fixed from creation, so a request carrying one is invalid input.</summary>
internal sealed class UpdateContactValidator : ICommandValidator<UpdateContact>
{
    public IEnumerable<Error> Validate(UpdateContact command)
    {
        ArgumentNullException.ThrowIfNull(command);
        IEnumerable<Error> party = command.PartyId is null
            ? []
            : [Error.Validation(Contacts.PartyFixed, "The party of a contact never changes; CONTACT.UPDATE takes no partyId.", details: OrganisationValidation.Field("partyId"))];
        return party.Concat(Contacts.Validate(command));
    }
}

/// <summary>GET one contact (CONTACT.READ): 404 when it does not exist.</summary>
internal sealed class GetContactHandler : IQueryHandler<GetContact, ContactView>
{
    public async Task<Result<ContactView>> HandleAsync(GetContact query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        ContactView? contact = await ContactStore.FindAsync(context.UnitOfWork, query.Id, cancellationToken);
        return contact is null ? Error.NotFound(Contacts.NotFound, $"Contact {query.Id} does not exist.") : contact;
    }
}

/// <summary>GET the contacts of one party (CONTACT.READ), ordered by name and id, at most OrganisationRoutes.ListLimit rows.</summary>
internal sealed class ListContactsHandler : IQueryHandler<ListContacts, IReadOnlyList<ContactView>>
{
    public async Task<Result<IReadOnlyList<ContactView>>> HandleAsync(ListContacts query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        return query.PartyId == Guid.Empty
            ? Error.Validation("party_required", "The contacts are listed for one party; name it in partyId.", details: OrganisationValidation.Field("partyId"))
            : Result<IReadOnlyList<ContactView>>.Success(await ContactStore.ListAsync(context.UnitOfWork, query.PartyId, OrganisationRoutes.ListLimit, cancellationToken));
    }
}

/// <summary>Raw SQL on the command's unit of work as themis_kernel (R-DB-01) for the contacts. Nothing here deletes a row (R-MD-03).</summary>
internal static class ContactStore
{
    private const string Columns = "id, party_id, name, email, phone, job_title, for_ordering, for_invoicing, for_delivery, for_certificates, status, is_anonymised, version";

    public static async Task<ContactView?> FindAsync(IUnitOfWork unitOfWork, Guid id, CancellationToken cancellationToken) =>
        await unitOfWork.QueryAsync(DatabaseRole.Kernel, $"SELECT {Columns} FROM kernel.contact WHERE id = @id", new Dictionary<string, object?> { ["id"] = id }, Read, cancellationToken) is [var contact] ? contact : null;

    public static Task<IReadOnlyList<ContactView>> ListAsync(IUnitOfWork unitOfWork, Guid partyId, int limit, CancellationToken cancellationToken) =>
        unitOfWork.QueryAsync(DatabaseRole.Kernel, $"SELECT {Columns} FROM kernel.contact WHERE party_id = @party ORDER BY name, id LIMIT @limit",
            new Dictionary<string, object?> { ["party"] = partyId, ["limit"] = limit }, Read, cancellationToken);

    /// <summary>Every contact of the party that is not anonymised, in id order, for PARTY.ANONYMISE, which holds the party row exclusively (lock order row 1); no limit, since none may be left.</summary>
    public static Task<IReadOnlyList<ContactView>> ToEraseAsync(IUnitOfWork unitOfWork, Guid partyId, CancellationToken cancellationToken) =>
        unitOfWork.QueryAsync(DatabaseRole.Kernel, $"SELECT {Columns} FROM kernel.contact WHERE party_id = @party AND NOT is_anonymised ORDER BY id", new Dictionary<string, object?> { ["party"] = partyId }, Read, cancellationToken);

    public static Task InsertAsync(IUnitOfWork unitOfWork, ContactView contact, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            """
            INSERT INTO kernel.contact (id, party_id, name, email, phone, job_title, for_ordering, for_invoicing, for_delivery, for_certificates, status, is_anonymised, created_at, created_by, updated_at, updated_by, version)
            VALUES (@id, @party, @name, @email, @phone, @jobTitle, @ordering, @invoicing, @delivery, @certificates, @status, @anonymised, @now, @by, @now, @by, @version)
            """,
            new Dictionary<string, object?>(Values(contact, now, by)) { ["party"] = contact.PartyId },
            cancellationToken);

    /// <summary>Lock class 1 (R-LED-08): the plain versioned UPDATE; 0 rows means the version is stale (R-API-02).</summary>
    public static Task<int> UpdateAsync(IUnitOfWork unitOfWork, ContactView after, long expectedVersion, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            """
            UPDATE kernel.contact
            SET name = @name, email = @email, phone = @phone, job_title = @jobTitle, for_ordering = @ordering, for_invoicing = @invoicing, for_delivery = @delivery, for_certificates = @certificates,
                status = @status, is_anonymised = @anonymised, updated_at = @now, updated_by = @by, version = @version
            WHERE id = @id AND version = @expected
            """,
            new Dictionary<string, object?>(Values(after, now, by)) { ["expected"] = expectedVersion },
            cancellationToken);

    private static Dictionary<string, object?> Values(ContactView contact, DateTimeOffset now, UserId by) => new()
    {
        ["id"] = contact.Id,
        ["name"] = contact.Name,
        ["email"] = contact.Email,
        ["phone"] = contact.Phone,
        ["jobTitle"] = contact.JobTitle,
        ["ordering"] = contact.Purposes.Contains(ContactPurpose.Ordering),
        ["invoicing"] = contact.Purposes.Contains(ContactPurpose.Invoicing),
        ["delivery"] = contact.Purposes.Contains(ContactPurpose.Delivery),
        ["certificates"] = contact.Purposes.Contains(ContactPurpose.Certificates),
        ["status"] = contact.Status.ToString(),
        ["anonymised"] = contact.IsAnonymised,
        ["now"] = now,
        ["by"] = by.Value,
        ["version"] = contact.Version,
    };

    private static ContactView Read(DbDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetGuid(1),
        reader.GetString(2),
        PartyDetails.OptionalText(reader, 3),
        PartyDetails.OptionalText(reader, 4),
        PartyDetails.OptionalText(reader, 5),
        [.. new[] { (ContactPurpose.Ordering, reader.GetBoolean(6)), (ContactPurpose.Invoicing, reader.GetBoolean(7)), (ContactPurpose.Delivery, reader.GetBoolean(8)), (ContactPurpose.Certificates, reader.GetBoolean(9)) }
            .Where(purpose => purpose.Item2).Select(purpose => purpose.Item1)],
        Enum.Parse<ContactStatus>(reader.GetString(10)),
        reader.GetBoolean(11),
        reader.GetInt64(12));
}
