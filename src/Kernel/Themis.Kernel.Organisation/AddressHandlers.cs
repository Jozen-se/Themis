using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Messaging;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Organisation;

/// <summary>The codes, names, shared checks and audit fields of the address commands (milestone 3 step 3, D-88).</summary>
internal static class Addresses
{
    public const string AggregateType = "ADDRESS";
    public const string Entity = PersonalDataRegistry.AddressEntity;
    public const string NotFound = "address_not_found";
    public const string PartyFixed = "address_party_fixed";
    public const string Anonymised = "address_anonymised";
    public const string NotEnded = "address_not_ended";
    public const string InUse = "address_in_use";
    public const string LegalOverlap = "legal_address_overlap";
    public const string RuleOverlap = "R-MD-02";
    public const string OverlapConstraint = "ex_address_legal_no_overlap";

    // 400 on SITE.CREATE and SITE.UPDATE, stored as the key's result (Build Brief, Errors).
    public const string Unknown = "address_unknown";
    public const string OtherParty = "address_other_party";

    /// <summary>The fixed text an erasure writes in line1, postal_code and city (D-88); the database check ck_address_anonymised holds it.</summary>
    public const string AnonymisedText = "Anonymised";

    public const int PostalCodeMaxLength = 20;
    public const int PlaceMaxLength = 100;
    public const int MaxNamed = 10;

    public static bool IsLegal(AddressView address) => address.Purposes.Contains(AddressPurpose.Legal);

    /// <summary>The address a CREATE or an UPDATE writes: the fields trimmed, an empty optional one null, each purpose once.</summary>
    public static AddressView From(Guid id, Guid partyId, IAddressFields fields, long version) => new(id, partyId,
        [.. fields.Purposes!.Distinct().Order()],
        OrganisationValidation.Trimmed(fields.Attention),
        fields.Line1.Trim(),
        OrganisationValidation.Trimmed(fields.Line2),
        fields.PostalCode.Trim(),
        fields.City.Trim(),
        OrganisationValidation.Trimmed(fields.Region),
        fields.CountryCode,
        fields.ValidFrom!.Value,
        fields.ValidTo,
        IsAnonymised: false,
        version);

    /// <summary>The shape checks ADDRESS.CREATE and UPDATE share (RR-51): pure, before the transaction, never stored.</summary>
    public static IEnumerable<Error> Validate(IAddressFields fields)
    {
        if (fields.Purposes is null or { Count: 0 })
        {
            yield return Error.Validation("purposes_required", "An address has at least one purpose (Legal, BillTo, ShipTo).", details: OrganisationValidation.Field("purposes"));
        }

        foreach (Error error in OrganisationValidation.Name(fields.Attention, "attention", "The attention line", required: false)
            .Concat(OrganisationValidation.Name(fields.Line1, "line1", "The first address line"))
            .Concat(OrganisationValidation.Name(fields.Line2, "line2", "The second address line", required: false))
            .Concat(OrganisationValidation.Name(fields.PostalCode, "postal_code", "The postal code", maxLength: PostalCodeMaxLength))
            .Concat(OrganisationValidation.Name(fields.City, "city", "The city", maxLength: PlaceMaxLength))
            .Concat(OrganisationValidation.Name(fields.Region, "region", "The region", required: false, maxLength: PlaceMaxLength)))
        {
            yield return error;
        }

        if (fields.CountryCode.Value is null)
        {
            yield return Error.Validation("country_code_required", "A country code is required.", details: OrganisationValidation.Field("countryCode"));
        }

        if (fields.ValidFrom is null)
        {
            yield return Error.Validation("valid_from_required", "The first day the address is valid is required.", details: OrganisationValidation.Field("validFrom"));
        }

        foreach (Error error in BusinessDateRange.Check(("validFrom", fields.ValidFrom), ("validTo", fields.ValidTo)))
        {
            yield return error;
        }

        if (fields.ValidFrom is { } from && fields.ValidTo is { } to && to <= from)
        {
            yield return Error.Validation("valid_to_not_after_valid_from", $"The end {to} is not after the start {from}: valid_to is the first day the address is no longer valid.", details: OrganisationValidation.Field("validTo"));
        }
    }

    public static IReadOnlyDictionary<string, string?> Fields(AddressView a) => new Dictionary<string, string?>(StringComparer.Ordinal)
    {
        ["partyId"] = a.PartyId.ToString(),
        ["purposes"] = string.Join(", ", a.Purposes),
        ["attention"] = a.Attention,
        ["line1"] = a.Line1,
        ["line2"] = a.Line2,
        ["postalCode"] = a.PostalCode,
        ["city"] = a.City,
        ["region"] = a.Region,
        ["countryCode"] = a.CountryCode.Value,
        ["validFrom"] = a.ValidFrom.ToString(),
        ["validTo"] = a.ValidTo?.ToString(),
        ["version"] = a.Version.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    public static void Publish(ICommandContext context, string verb, AddressView address) =>
        context.Outbox.Publish(EventNames.Generated(AggregateType, verb), EventNames.DefaultSchemaVersion, AggregateType, address.Id, companyId: null, AddressEventPayload.From(address));

    /// <summary>
    /// The effects of an erasure on one address row the command has locked or whose party row it holds exclusively (D-66, D-88): the fixed
    /// text, the emptied fields, the flag and a new version by a versioned update, every PersonalDataValue row erased, one audit event and
    /// one event. False when the row changed since it was read.
    /// </summary>
    public static async Task<AddressView?> EraseAsync(ICommandContext context, AddressView before, CancellationToken cancellationToken)
    {
        AddressView after = before with
        {
            Attention = null,
            Line1 = AnonymisedText,
            Line2 = null,
            PostalCode = AnonymisedText,
            City = AnonymisedText,
            Region = null,
            IsAnonymised = true,
            Version = before.Version + 1,
        };
        if (await AddressStore.UpdateAsync(context.UnitOfWork, after, before.Version, context.Now, context.Principal.UserId, cancellationToken) != 1)
        {
            return null;
        }

        await PartyStore.EraseValuesAsync(context.UnitOfWork, Entity, before.Id, context.Now, cancellationToken);
        context.Audit.Record(Entity, before.Id, PartyDetails.Erasure(before.Version, ("attention", before.Attention), ("line1", before.Line1), ("line2", before.Line2),
            ("postalCode", before.PostalCode), ("city", before.City), ("region", before.Region)));
        Publish(context, PartyCommandNames.Anonymise, after);
        return after;
    }
}

/// <summary>The payload of every ADDRESS event (D-66, D-88): an explicit record without a classified field. Schema version 1.</summary>
internal sealed record AddressEventPayload(Guid Id, Guid PartyId, IReadOnlyList<AddressPurpose> Purposes, CountryCode CountryCode, BusinessDate ValidFrom, BusinessDate? ValidTo, bool IsAnonymised, long Version)
{
    public static AddressEventPayload From(AddressView address) => new(address.Id, address.PartyId, address.Purposes, address.CountryCode, address.ValidFrom, address.ValidTo, address.IsAnonymised, address.Version);
}

/// <summary>
/// The write of a Legal address and what it does to its party (R-MD-01, R-MD-02, D-88). The order: class 0 (taken by the caller before any
/// row lock), the party row FOR SHARE, then the postal key on that row, then the address row. The party row is written before the address
/// row on purpose: a command on the same address that is not Legal holds the party FOR SHARE and waits for the address row, so writing the
/// party after the address would let the two wait for each other. Only commands under class 0 turn the share into a write, so never two at once.
/// </summary>
internal static class LegalAddress
{
    /// <summary>
    /// The postal key the party has once <paramref name="after"/> is stored: the normalised postal code of its Legal address with the latest
    /// valid_from, anonymised ones left out. Returns whether the stored key changed.
    /// </summary>
    public static async Task<bool> WritePostalKeyAsync(IUnitOfWork unitOfWork, Guid partyId, Guid addressId, AddressView? after, CancellationToken cancellationToken)
    {
        (BusinessDate ValidFrom, string PostalCode)? latest = await AddressStore.LatestLegalAsync(unitOfWork, partyId, addressId, cancellationToken);
        if (after is not null && Addresses.IsLegal(after) && (latest is null || after.ValidFrom > latest.Value.ValidFrom))
        {
            latest = (after.ValidFrom, after.PostalCode);
        }

        return await PartyStore.UpdatePostalKeyAsync(unitOfWork, partyId, DuplicateKeys.PostalKey(latest?.PostalCode), cancellationToken);
    }

    /// <summary>R-MD-02: the refusal when another Legal address of the party, an anonymised one included, overlaps the validity; ex_address_legal_no_overlap is the backstop.</summary>
    public static async Task<Error?> OverlapAsync(IUnitOfWork unitOfWork, AddressView after, CancellationToken cancellationToken) =>
        Addresses.IsLegal(after) && await AddressStore.LegalOverlapAsync(unitOfWork, after, cancellationToken) is { } other
            ? Error.Rule(Addresses.RuleOverlap, Addresses.LegalOverlap, $"Legal address {other} of the party overlaps this validity; end it first (R-MD-02).", new Dictionary<string, string>(StringComparer.Ordinal) { ["addressId"] = other.ToString() })
            : null;
}

/// <summary>
/// ADDRESS.CREATE (D-88). The order (R-LED-08): for a Legal address class 0 first; then the party row FOR SHARE, whose status decides; the
/// overlap check; the postal key; the insert; and, when the postal key changed, the name check of R-MD-01 in statements after them all.
/// </summary>
internal sealed class CreateAddressHandler : ICommandHandler<CreateAddress, AddressView>
{
    private const string Name = "ADDRESS.CREATE";

    private readonly PartyDuplicateCheck _check;
    private readonly IPartyDetailSeam _seam;

    public CreateAddressHandler(PartyDuplicateCheck check, IPartyDetailSeam seam)
    {
        _check = check;
        _seam = seam;
    }

    public async Task<Result<AddressView>> HandleAsync(CreateAddress command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;
        AddressView address = Addresses.From(EntityId.New(), command.PartyId, command, version: 1);
        if (Addresses.IsLegal(address))
        {
            // Lock order class 0 (R-LED-08, D-88): before any row lock.
            await unitOfWork.LockPartyDuplicateCheckAsync(cancellationToken);
        }

        if (await PartyDetails.LockPartyForShareAsync(unitOfWork, command.PartyId, cancellationToken) is not { } party)
        {
            return Error.Validation(PartyDetails.PartyUnknown, $"Party {command.PartyId} does not exist.", details: OrganisationValidation.Field("partyId"));
        }

        await _seam.AfterPartyLockAsync(Name, cancellationToken);
        if (PartyDetails.Refusal(party, Name) is { } refusal)
        {
            return refusal;
        }

        if (await LegalAddress.OverlapAsync(unitOfWork, address, cancellationToken) is { } overlap)
        {
            return overlap;
        }

        bool keyChanged = Addresses.IsLegal(address) && await LegalAddress.WritePostalKeyAsync(unitOfWork, party.Id, address.Id, address, cancellationToken);
        await AddressStore.InsertAsync(unitOfWork, address, context.Now, context.Principal.UserId, cancellationToken);
        await _seam.AfterWritesAsync(Name, cancellationToken);

        Result<DuplicateCheckOutcome> check = await _check.RunForPostalKeyAsync(context, party, keyChanged, command, cancellationToken);
        if (check.IsFailure)
        {
            return Result<AddressView>.Failure(check.Errors);
        }

        Dictionary<string, FieldChange> changes = OrganisationAudit.Diff(null, Addresses.Fields(address));
        check.Value.AddTo(changes);
        context.Audit.Record(Addresses.Entity, address.Id, changes);
        Addresses.Publish(context, PartyCommandNames.Create, address);
        return address;
    }
}

/// <summary>
/// ADDRESS.UPDATE (D-88), in place. The first read decides whether the address is Legal before the command; if that read was stale, the
/// versioned update answers 412. The locks and checks are those of ADDRESS.CREATE when the address is Legal before or after.
/// </summary>
internal sealed class UpdateAddressHandler : ICommandHandler<UpdateAddress, AddressView>
{
    private const string Name = "ADDRESS.UPDATE";

    private readonly PartyDuplicateCheck _check;
    private readonly IPartyDetailSeam _seam;

    public UpdateAddressHandler(PartyDuplicateCheck check, IPartyDetailSeam seam)
    {
        _check = check;
        _seam = seam;
    }

    public async Task<Result<AddressView>> HandleAsync(UpdateAddress command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;
        Result<AddressView> read = await AddressStore.ReadForChangeAsync(unitOfWork, command.Id, command.ExpectedVersion, cancellationToken);
        if (read.IsFailure)
        {
            return read;
        }

        AddressView before = read.Value;
        AddressView after = Addresses.From(before.Id, before.PartyId, command, before.Version + 1);
        bool legal = Addresses.IsLegal(before) || Addresses.IsLegal(after);
        if (legal)
        {
            // Lock order class 0 (R-LED-08, D-88): Legal before or after the command.
            await unitOfWork.LockPartyDuplicateCheckAsync(cancellationToken);
        }

        LockedParty party = await PartyDetails.LockPartyForShareAsync(unitOfWork, before.PartyId, cancellationToken) ?? throw new InvalidOperationException($"Address {before.Id} names a party that does not exist (R-MD-03).");
        await _seam.AfterPartyLockAsync(Name, cancellationToken);
        if (PartyDetails.Refusal(party, Name) is { } refusal)
        {
            return refusal;
        }

        if (await LegalAddress.OverlapAsync(unitOfWork, after, cancellationToken) is { } overlap)
        {
            return overlap;
        }

        bool keyChanged = legal && await LegalAddress.WritePostalKeyAsync(unitOfWork, party.Id, after.Id, after, cancellationToken);
        if (await AddressStore.UpdateAsync(unitOfWork, after, command.ExpectedVersion, context.Now, context.Principal.UserId, cancellationToken) != 1)
        {
            return AddressStore.Stale(command.Id, command.ExpectedVersion);
        }

        await _seam.AfterWritesAsync(Name, cancellationToken);

        Result<DuplicateCheckOutcome> check = await _check.RunForPostalKeyAsync(context, party, keyChanged, command, cancellationToken);
        if (check.IsFailure)
        {
            return Result<AddressView>.Failure(check.Errors);
        }

        Dictionary<string, FieldChange> changes = OrganisationAudit.Diff(Addresses.Fields(before), Addresses.Fields(after));
        check.Value.AddTo(changes);
        context.Audit.Record(Addresses.Entity, after.Id, changes);
        Addresses.Publish(context, PartyCommandNames.Update, after);
        return after;
    }
}

/// <summary>
/// ADDRESS.ANONYMISE (D-66, D-88). Class 0 when the address is Legal, the party row FOR SHARE, the postal key from the Legal addresses left
/// (without the name check: a match must not stop an erasure), then the versioned update that erases the row. The sites are read in a
/// statement after it, without a lock: a SITE command that names the address holds its row FOR SHARE until it commits, or waits for this
/// command and then finds the address anonymised.
/// </summary>
internal sealed class AnonymiseAddressHandler : ICommandHandler<AnonymiseAddress, AddressView>
{
    private const string Name = "ADDRESS.ANONYMISE";

    private readonly IPartyDetailSeam _seam;

    public AnonymiseAddressHandler(IPartyDetailSeam seam)
    {
        _seam = seam;
    }

    public async Task<Result<AddressView>> HandleAsync(AnonymiseAddress command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;
        Result<AddressView> read = await AddressStore.ReadForChangeAsync(unitOfWork, command.Id, command.ExpectedVersion, cancellationToken);
        if (read.IsFailure)
        {
            return read;
        }

        AddressView before = read.Value;

        // R-DOC-01 (D-88): the address has an end, in the past or the future, since no rule depends on today (R-TIME-01).
        if (before.ValidTo is null)
        {
            return Error.Rule(OrganisationErrors.RuleGuard, Addresses.NotEnded, $"Address {before.Id} has no valid_to; ADDRESS.UPDATE sets one before the address is anonymised.", OrganisationValidation.Field("validTo"));
        }

        bool legal = Addresses.IsLegal(before);
        if (legal)
        {
            // Lock order class 0 (R-LED-08, D-88): the postal key is written below.
            await unitOfWork.LockPartyDuplicateCheckAsync(cancellationToken);
        }

        _ = await PartyDetails.LockPartyForShareAsync(unitOfWork, before.PartyId, cancellationToken) ?? throw new InvalidOperationException($"Address {before.Id} names a party that does not exist (R-MD-03).");
        await _seam.AfterPartyLockAsync(Name, cancellationToken);
        if (legal)
        {
            await LegalAddress.WritePostalKeyAsync(unitOfWork, before.PartyId, before.Id, after: null, cancellationToken);
        }

        if (await Addresses.EraseAsync(context, before, cancellationToken) is not { } after)
        {
            return AddressStore.Stale(command.Id, command.ExpectedVersion);
        }

        await _seam.AfterWritesAsync(Name, cancellationToken);

        // R-DOC-01 (D-88): a site would show the fixed text as its address, so the site is changed first.
        IReadOnlyList<string> sites = await AddressStore.SitesNamingAsync(unitOfWork, before.Id, cancellationToken);
        if (sites.Count > 0)
        {
            return Error.Rule(OrganisationErrors.RuleGuard, Addresses.InUse, $"Address {before.Id} is the address of site {PartyRoles.Named(sites)}; SITE.UPDATE changes that first.", new Dictionary<string, string>(StringComparer.Ordinal) { ["sites"] = string.Join(",", sites.Take(Addresses.MaxNamed)) });
        }

        // R-DOC-01 (D-88): nor may a role, whatever its status, name it as a default address. A role command holds the address FOR SHARE.
        IReadOnlyList<string> roles = await PartyRoleStore.NamingAddressAsync(unitOfWork, before.Id, cancellationToken);
        if (roles.Count > 0)
        {
            return Error.Rule(OrganisationErrors.RuleGuard, Addresses.InUse, $"Address {before.Id} is a default address of role {PartyRoles.Named(roles)}; PARTY_ROLE.UPDATE changes that first.", new Dictionary<string, string>(StringComparer.Ordinal) { ["roles"] = string.Join(",", roles.Take(Addresses.MaxNamed)) });
        }

        return after;
    }
}

/// <summary>ADDRESS.CREATE's shape checks before the transaction (RR-51).</summary>
internal sealed class CreateAddressValidator : ICommandValidator<CreateAddress>
{
    public IEnumerable<Error> Validate(CreateAddress command)
    {
        ArgumentNullException.ThrowIfNull(command);
        IEnumerable<Error> party = OrganisationValidation.RequiredId(command.PartyId, "party", "An address's party") is { } error ? [error] : [];
        return party.Concat(Addresses.Validate(command)).Concat(DuplicateOverrideValidation.Validate(command));
    }
}

/// <summary>ADDRESS.UPDATE's shape checks before the transaction (RR-51); the party is fixed from creation, so a request carrying one is invalid input.</summary>
internal sealed class UpdateAddressValidator : ICommandValidator<UpdateAddress>
{
    public IEnumerable<Error> Validate(UpdateAddress command)
    {
        ArgumentNullException.ThrowIfNull(command);
        IEnumerable<Error> party = command.PartyId is null
            ? []
            : [Error.Validation(Addresses.PartyFixed, "The party of an address never changes; ADDRESS.UPDATE takes no partyId.", details: OrganisationValidation.Field("partyId"))];
        return party.Concat(Addresses.Validate(command)).Concat(DuplicateOverrideValidation.Validate(command));
    }
}

/// <summary>GET one address (ADDRESS.READ): 404 when it does not exist.</summary>
internal sealed class GetAddressHandler : IQueryHandler<GetAddress, AddressView>
{
    public async Task<Result<AddressView>> HandleAsync(GetAddress query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        AddressView? address = await AddressStore.FindAsync(context.UnitOfWork, query.Id, cancellationToken);
        return address is null ? Error.NotFound(Addresses.NotFound, $"Address {query.Id} does not exist.") : address;
    }
}

/// <summary>GET the addresses of one party (ADDRESS.READ), ordered by valid_from and id, at most OrganisationRoutes.ListLimit rows.</summary>
internal sealed class ListAddressesHandler : IQueryHandler<ListAddresses, IReadOnlyList<AddressView>>
{
    public async Task<Result<IReadOnlyList<AddressView>>> HandleAsync(ListAddresses query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        return query.PartyId == Guid.Empty
            ? Error.Validation("party_required", "The addresses are listed for one party; name it in partyId.", details: OrganisationValidation.Field("partyId"))
            : Result<IReadOnlyList<AddressView>>.Success(await AddressStore.ListAsync(context.UnitOfWork, query.PartyId, OrganisationRoutes.ListLimit, cancellationToken));
    }
}
