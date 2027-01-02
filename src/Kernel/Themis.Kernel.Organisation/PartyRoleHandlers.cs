using System.Globalization;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Messaging;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Organisation;

/// <summary>The codes, names, shared checks and audit fields of the party role commands (milestone 3 step 3, P33-7, P33-8, D-88).</summary>
internal static class PartyRoles
{
    public const string AggregateType = "PARTY_ROLE";
    public const string Entity = PersonalDataRegistry.PartyRoleEntity;
    public const string NotFound = "party_role_not_found";
    public const string Duplicate = "party_role_duplicate";
    public const string UniqueKey = "ak_party_role_party_company_role_type";
    public const string PartyFixed = "party_role_party_fixed";
    public const string CompanyFixed = "party_role_company_fixed";
    public const string TypeFixed = "party_role_type_fixed";
    public const string PartyBlocked = "party_blocked";
    public const string PartyOwnCompany = "party_own_company";
    public const string CompanyNotActive = "company_not_active";

    /// <summary>R-DOC-01 on PARTY.DEACTIVATE: a role of the party is Active or Blocked in some company.</summary>
    public const string PartyHasActiveRoles = "party_has_active_roles";

    public const int IncotermPlaceMaxLength = 100;
    public const decimal MaxTolerancePct = 100m;

    /// <summary>The eleven Incoterms 2020 codes (Phase 0 Specification, PartyRole); <c>ck_party_role_incoterm</c> lists the same.</summary>
    public static IReadOnlyList<string> Incoterms { get; } = ["EXW", "FCA", "CPT", "CIP", "DAP", "DPU", "DDP", "FAS", "FOB", "CFR", "CIF"];

    /// <summary>The names in a refusal's message: at most <see cref="Addresses.MaxNamed"/> of them.</summary>
    public static string Named(IReadOnlyList<string> names) => string.Join(", ", names.Take(Addresses.MaxNamed)) + (names.Count > Addresses.MaxNamed ? " and more" : string.Empty);

    /// <summary>The role a CREATE or an UPDATE writes: the place trimmed, an empty one null, the tolerance 0 when left out.</summary>
    public static PartyRoleView From(Guid id, Guid partyId, Guid companyId, PartyRoleType roleType, MasterDataStatus status, IPartyRoleFields fields, long version) => new(id, partyId, companyId, roleType, status,
        fields.Currency,
        fields.PaymentTermsId,
        fields.PartyPostingGroup!.Value,
        fields.VatStatus!.Value,
        fields.Incoterm,
        OrganisationValidation.Trimmed(fields.IncotermPlace),
        fields.DefaultBillToAddressId,
        fields.DefaultShipToAddressId,
        fields.CompleteDeliveryOnly,
        Percent.From(fields.OverDeliveryTolerancePct ?? 0m),
        fields.ValidFrom!.Value,
        fields.ValidTo,
        version);

    /// <summary>The shape checks PARTY_ROLE.CREATE and UPDATE share (RR-51): pure, before the transaction, never stored.</summary>
    public static IEnumerable<Error> Validate(IPartyRoleFields fields)
    {
        if (fields.Currency.Value is null)
        {
            yield return Error.Validation("currency_required", "The currency the company trades in with the party is required.", details: OrganisationValidation.Field("currency"));
        }

        if (OrganisationValidation.RequiredId(fields.PaymentTermsId, "payment_terms", "The payment terms of the role", "paymentTermsId") is { } terms)
        {
            yield return terms;
        }

        if (fields.PartyPostingGroup is null)
        {
            yield return Error.Validation("party_posting_group_required", "A party posting group (Domestic, EU or NonEU) is required.", details: OrganisationValidation.Field("partyPostingGroup"));
        }

        if (fields.VatStatus is null)
        {
            yield return Error.Validation("vat_status_required", "A VAT status (Registered or NotRegistered) is required.", details: OrganisationValidation.Field("vatStatus"));
        }

        if (fields.Incoterm is { } incoterm && !Incoterms.Contains(incoterm, StringComparer.Ordinal))
        {
            yield return Error.Validation("incoterm_unknown", $"The incoterm is one of {string.Join(", ", Incoterms)}.", details: OrganisationValidation.Field("incoterm"));
        }

        foreach (Error error in OrganisationValidation.Name(fields.IncotermPlace, "incoterm_place", "The incoterm place", required: false, maxLength: IncotermPlaceMaxLength))
        {
            yield return error;
        }

        // D-88: a supplier decides what it delivers; the flag belongs to a customer, whose role type is not accepted yet.
        if (fields.CompleteDeliveryOnly)
        {
            yield return Error.Validation("complete_delivery_not_supported", "completeDeliveryOnly is not used for a supplier; leave it out or send false.", details: OrganisationValidation.Field("completeDeliveryOnly"));
        }

        if (fields.OverDeliveryTolerancePct is { } tolerance)
        {
            if (tolerance is < 0m or > MaxTolerancePct)
            {
                yield return Error.Validation("over_delivery_tolerance_out_of_range", $"The over-delivery tolerance is 0 to {MaxTolerancePct} percent.", details: OrganisationValidation.Field("overDeliveryTolerancePct"));
            }
            else if (Percent.Create(tolerance, "overDeliveryTolerancePct") is { IsFailure: true } inexact)
            {
                yield return inexact.Errors[0];
            }
        }

        if (fields.ValidFrom is null)
        {
            yield return Error.Validation("valid_from_required", "The first day the role is valid is required.", details: OrganisationValidation.Field("validFrom"));
        }

        foreach (Error error in BusinessDateRange.Check(("validFrom", fields.ValidFrom), ("validTo", fields.ValidTo)))
        {
            yield return error;
        }

        if (fields.ValidFrom is { } from && fields.ValidTo is { } to && to <= from)
        {
            yield return Error.Validation("valid_to_not_after_valid_from", $"The end {to} is not after the start {from}: valid_to is the first day the role is no longer valid.", details: OrganisationValidation.Field("validTo"));
        }
    }

    /// <summary>R-DOC-01 (P33-8): CREATE, UNBLOCK and REACTIVATE need the party Active and not anonymised; read from the row held FOR SHARE.</summary>
    public static Error? PartyNotActive(LockedParty party, string command) =>
        PartyDetails.Refusal(party, command)
        ?? (party.Status == MasterDataStatus.Blocked ? Error.Rule(OrganisationErrors.RuleGuard, PartyBlocked, $"{command} is not allowed on party {party.PartyNumber}, which is Blocked.") : null);

    /// <summary>400: the currency and the payment terms exist. Neither is ever deleted and payment terms have no status, so a plain read is enough.</summary>
    public static async Task<Error?> TermsAsync(IUnitOfWork unitOfWork, PartyRoleView role, CancellationToken cancellationToken)
    {
        if (!await OrganisationStore.CurrencyExistsAsync(unitOfWork, role.Currency, cancellationToken))
        {
            return Error.Validation("currency_unknown", $"Currency {role.Currency} is not a currency.", details: OrganisationValidation.Field("currency"));
        }

        return await PartyRoleStore.PaymentTermsExistAsync(unitOfWork, role.PaymentTermsId, cancellationToken)
            ? null
            : Error.Validation("payment_terms_unknown", $"Payment terms {role.PaymentTermsId} do not exist.", details: OrganisationValidation.Field("paymentTermsId"));
    }

    /// <summary>
    /// The default addresses that differ from the stored role, or all of a new one (D-88): each is an address of the role's party with the
    /// fitting purpose (400) and not anonymised (R-DOC-01). The rows are read FOR SHARE in id order (R-LED-08, lock order row 1), so an
    /// ADDRESS.ANONYMISE waits and then finds the role, or was first and is seen here.
    /// </summary>
    public static async Task<Error?> LockAddressesAsync(IUnitOfWork unitOfWork, PartyRoleView? before, PartyRoleView after, CancellationToken cancellationToken)
    {
        (Guid? Before, Guid? After, AddressPurpose Purpose, string Code, string Field)[] named =
        [
            (before?.DefaultBillToAddressId, after.DefaultBillToAddressId, AddressPurpose.BillTo, "default_bill_to_address", "defaultBillToAddressId"),
            (before?.DefaultShipToAddressId, after.DefaultShipToAddressId, AddressPurpose.ShipTo, "default_ship_to_address", "defaultShipToAddressId"),
        ];
        Guid[] changed = [.. named.Where(address => address.After != address.Before).Select(address => address.After).OfType<Guid>().Distinct()];
        if (changed.Length == 0)
        {
            return null;
        }

        IReadOnlyDictionary<Guid, PartyRoleAddress> rows = await PartyRoleStore.LockAddressesForShareAsync(unitOfWork, after.PartyId, changed, cancellationToken);
        foreach ((Guid? old, Guid? id, AddressPurpose purpose, string code, string field) in named)
        {
            if (id is not { } address || id == old)
            {
                continue;
            }

            if (!rows.TryGetValue(address, out PartyRoleAddress? row))
            {
                return Error.Validation($"{code}_unknown", $"Address {address} is not an address of party {after.PartyId}.", details: OrganisationValidation.Field(field));
            }

            if (row.IsAnonymised)
            {
                return Error.Rule(OrganisationErrors.RuleGuard, Addresses.Anonymised, $"Address {address} was anonymised and cannot be a role's default address (R-MD-03).", OrganisationValidation.Field(field));
            }

            if (!(purpose == AddressPurpose.BillTo ? row.IsBillTo : row.IsShipTo))
            {
                return Error.Validation($"{code}_purpose", $"Address {address} has no purpose {purpose}.", details: OrganisationValidation.Field(field));
            }
        }

        return null;
    }

    public static IReadOnlyDictionary<string, string?> Fields(PartyRoleView r) => new Dictionary<string, string?>(StringComparer.Ordinal)
    {
        ["partyId"] = r.PartyId.ToString(),
        ["companyId"] = r.CompanyId.ToString(),
        ["roleType"] = r.RoleType.ToString(),
        ["status"] = r.Status.ToString(),
        ["currency"] = r.Currency.Value,
        ["paymentTermsId"] = r.PaymentTermsId.ToString(),
        ["partyPostingGroup"] = r.PartyPostingGroup.ToString(),
        ["vatStatus"] = r.VatStatus.ToString(),
        ["incoterm"] = r.Incoterm,
        ["incotermPlace"] = r.IncotermPlace,
        ["defaultBillToAddressId"] = r.DefaultBillToAddressId?.ToString(),
        ["defaultShipToAddressId"] = r.DefaultShipToAddressId?.ToString(),
        ["completeDeliveryOnly"] = r.CompleteDeliveryOnly ? "True" : "False",
        ["overDeliveryTolerancePct"] = r.OverDeliveryTolerancePct.ToString(),
        ["validFrom"] = r.ValidFrom.ToString(),
        ["validTo"] = r.ValidTo?.ToString(),
        ["version"] = r.Version.ToString(CultureInfo.InvariantCulture),
    };

    /// <summary>D-44, D-50: one event with the role's company in its envelope.</summary>
    public static void Publish(ICommandContext context, string verb, PartyRoleView role) =>
        context.Outbox.Publish(EventNames.Generated(AggregateType, verb), EventNames.DefaultSchemaVersion, AggregateType, role.Id, role.CompanyId, PartyRoleEventPayload.From(role));

    /// <summary>
    /// D-66, D-88 (PARTY.ANONYMISE): empties the incoterm place of one role, free text that can hold a sole trader's home address, with its own
    /// audit event and event. Null when the role changed. The caller erases the value rows of all the party's roles.
    /// </summary>
    public static async Task<PartyRoleView?> EraseAsync(ICommandContext context, PartyRoleView before, CancellationToken cancellationToken)
    {
        PartyRoleView after = before with { IncotermPlace = null, Version = before.Version + 1 };
        if (await PartyRoleStore.UpdateAsync(context.UnitOfWork, after, before.Version, context.Now, context.Principal.UserId, cancellationToken) != 1)
        {
            return null;
        }

        // R-AUD-01: the erased field by name, as for an address; no registered field, so no value row.
        context.Audit.Record(Entity, before.Id, new Dictionary<string, FieldChange>(StringComparer.Ordinal)
        {
            [PartyCommandNames.ErasedFieldsField] = new FieldChange(null, "incotermPlace"),
            ["version"] = new FieldChange(before.Version.ToString(CultureInfo.InvariantCulture), after.Version.ToString(CultureInfo.InvariantCulture)),
        });
        Publish(context, PartyCommandNames.Anonymise, after);
        return after;
    }
}

/// <summary>The payload of every PARTY_ROLE event (D-66, P33-7): an explicit record without a classified field, so without the incoterm place and the reason of a BLOCK. Schema version 1.</summary>
internal sealed record PartyRoleEventPayload(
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
    Guid? DefaultBillToAddressId,
    Guid? DefaultShipToAddressId,
    bool CompleteDeliveryOnly,
    Percent OverDeliveryTolerancePct,
    BusinessDate ValidFrom,
    BusinessDate? ValidTo,
    long Version)
{
    public static PartyRoleEventPayload From(PartyRoleView role) => new(role.Id, role.PartyId, role.CompanyId, role.RoleType, role.Status, role.Currency, role.PaymentTermsId, role.PartyPostingGroup, role.VatStatus,
        role.Incoterm, role.DefaultBillToAddressId, role.DefaultShipToAddressId, role.CompleteDeliveryOnly, role.OverDeliveryTolerancePct, role.ValidFrom, role.ValidTo, role.Version);
}

/// <summary>
/// PARTY_ROLE.CREATE (P33-7, P33-8, D-88). The order of the command (R-LED-08, lock order row 1): the party row FOR SHARE, so that
/// PARTY.DEACTIVATE, BLOCK and ANONYMISE either wait for the command or have committed; the company as a plain read; the R-MD-05 check; the
/// default addresses FOR SHARE; the insert. The company row is not locked here: COMPANY.UPDATE locks its company and then its party, and
/// a lock here would take the two in the other order. Nothing is lost, because COMPANY.DEACTIVATE has no guard on roles.
/// </summary>
internal sealed class CreatePartyRoleHandler : ICommandHandler<CreatePartyRole, PartyRoleView>
{
    private const string Name = "PARTY_ROLE.CREATE";

    private readonly IPartyDetailSeam _seam;

    public CreatePartyRoleHandler(IPartyDetailSeam seam)
    {
        _seam = seam;
    }

    public async Task<Result<PartyRoleView>> HandleAsync(CreatePartyRole command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;
        if (await PartyDetails.LockPartyForShareAsync(unitOfWork, command.PartyId, cancellationToken) is not { } party)
        {
            return Error.Validation(PartyDetails.PartyUnknown, $"Party {command.PartyId} does not exist.", details: OrganisationValidation.Field("partyId"));
        }

        await _seam.AfterPartyLockAsync(Name, cancellationToken);
        if (PartyRoles.PartyNotActive(party, Name) is { } refusal)
        {
            return refusal;
        }

        if (await OrganisationStore.FindCompanyAsync(unitOfWork, command.CompanyId, cancellationToken) is not { } company)
        {
            return Error.Validation(OrganisationErrors.CompanyUnknown, $"Company {command.CompanyId} does not exist.", details: OrganisationValidation.Field("companyId"));
        }

        if (company.Status != CompanyStatus.Active)
        {
            return Error.Rule(OrganisationErrors.RuleGuard, PartyRoles.CompanyNotActive, $"{Name} is not allowed in company {company.Code}, which is {company.Status}.");
        }

        // P33-8 (D-64): a company does not trade with itself. A company's party never changes, so the answer holds after this read.
        if (company.PartyId == command.PartyId)
        {
            return Error.Rule(OrganisationErrors.RuleGuard, PartyRoles.PartyOwnCompany, $"Party {party.PartyNumber} is the own party of company {company.Code}, which cannot be its own supplier (D-64).");
        }

        // R-MD-05: one role per party, company and role type, whatever its status; two creates racing past this check meet the unique key (RR-45).
        if (await PartyRoleStore.ExistsAsync(unitOfWork, command.PartyId, command.CompanyId, command.RoleType!.Value, cancellationToken))
        {
            return Error.Rule(OrganisationErrors.RuleUnique, PartyRoles.Duplicate, $"Party {party.PartyNumber} already has the role {command.RoleType} in company {company.Code}.");
        }

        PartyRoleView role = PartyRoles.From(EntityId.New(), command.PartyId, command.CompanyId, command.RoleType.Value, MasterDataStatus.Active, command, version: 1);
        if (await PartyRoles.TermsAsync(unitOfWork, role, cancellationToken) is { } termsError)
        {
            return termsError;
        }

        if (await PartyRoles.LockAddressesAsync(unitOfWork, before: null, role, cancellationToken) is { } addressError)
        {
            return addressError;
        }

        await PartyRoleStore.InsertAsync(unitOfWork, role, context.Now, context.Principal.UserId, cancellationToken);
        await _seam.AfterWritesAsync(Name, cancellationToken);
        context.Audit.Record(PartyRoles.Entity, role.Id, OrganisationAudit.Diff(null, PartyRoles.Fields(role)));
        PartyRoles.Publish(context, PartyCommandNames.Create, role);
        return role;
    }
}

/// <summary>
/// The commands on an existing role (D-88): the first read (404, 412, the state), the party row FOR SHARE, what the command checks under that
/// lock, then the versioned update of the role (R-LED-08, R-API-02), one audit event and one event.
/// </summary>
internal static class PartyRoleLifecycle
{
    public static async Task<Result<PartyRoleView>> ChangeAsync(
        Guid id,
        long expectedVersion,
        string verb,
        IReadOnlyList<MasterDataStatus> from,
        Func<PartyRoleView, PartyRoleView> change,
        Func<LockedParty, PartyRoleView, PartyRoleView, Task<Error?>>? check,
        string? reason,
        IPartyDetailSeam seam,
        ICommandContext context,
        CancellationToken cancellationToken,
        Func<PartyRoleView, Task<Error?>>? checkAfterUpdate = null)
    {
        IUnitOfWork unitOfWork = context.UnitOfWork;
        string name = $"PARTY_ROLE.{verb}";
        PartyRoleView? before = await PartyRoleStore.FindAsync(unitOfWork, id, companyId: null, cancellationToken);
        if (before is null)
        {
            return Error.NotFound(PartyRoles.NotFound, $"Party role {id} does not exist.");
        }

        if (before.Version != expectedVersion)
        {
            return Error.PreconditionFailed(OrganisationErrors.VersionStale, $"Party role {id} is at version {before.Version}, not {expectedVersion}.");
        }

        // R-DOC-01: only the listed transitions of the master data lifecycle (Specification, State machines, part 1).
        if (!from.Contains(before.Status))
        {
            return Error.Rule(OrganisationErrors.RuleGuard, OrganisationErrors.TransitionNotAllowed, $"{name} is not allowed on party role {id} in {before.Status}.");
        }

        LockedParty party = await PartyDetails.LockPartyForShareAsync(unitOfWork, before.PartyId, cancellationToken) ?? throw new InvalidOperationException($"Party role {id} names a party that does not exist (R-MD-03).");
        await seam.AfterPartyLockAsync(name, cancellationToken);
        PartyRoleView after = change(before) with { Version = before.Version + 1 };
        if (check is not null && await check(party, before, after) is { } refusal)
        {
            return refusal;
        }

        if (await PartyRoleStore.UpdateAsync(unitOfWork, after, expectedVersion, context.Now, context.Principal.UserId, cancellationToken) != 1)
        {
            return Error.PreconditionFailed(OrganisationErrors.VersionStale, $"Party role {id} changed since version {expectedVersion} was read.");
        }

        // RR-67: what another command may have committed while the update waited for its lock on the role is read in a statement after it.
        if (checkAfterUpdate is not null && await checkAfterUpdate(after) is { } refused)
        {
            return refused;
        }

        await seam.AfterWritesAsync(name, cancellationToken);
        Dictionary<string, FieldChange> changes = new(OrganisationAudit.Diff(PartyRoles.Fields(before), PartyRoles.Fields(after)), StringComparer.Ordinal);
        if (reason is not null)
        {
            // D-66: the reason has no column; the audit store writes it as a reference, and no event carries it.
            changes["reason"] = new FieldChange(null, reason);
        }

        context.Audit.Record(PartyRoles.Entity, id, changes);
        PartyRoles.Publish(context, verb, after);
        return after;
    }

    public static Task<Error?> PartyActive(LockedParty party, string verb) => Task.FromResult(PartyRoles.PartyNotActive(party, $"PARTY_ROLE.{verb}"));
}

/// <summary>
/// PARTY_ROLE.UPDATE (P33-7, D-88): the whole role, from Active or Blocked. The party needs no check of its own: a party becomes Inactive only
/// when none of its roles is Active or Blocked, and a Blocked party's roles go on (P33-8).
/// </summary>
internal sealed class UpdatePartyRoleHandler : ICommandHandler<UpdatePartyRole, PartyRoleView>
{
    private readonly IPartyDetailSeam _seam;

    public UpdatePartyRoleHandler(IPartyDetailSeam seam)
    {
        _seam = seam;
    }

    public Task<Result<PartyRoleView>> HandleAsync(UpdatePartyRole command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        return PartyRoleLifecycle.ChangeAsync(command.Id, command.ExpectedVersion, PartyCommandNames.Update, [MasterDataStatus.Active, MasterDataStatus.Blocked],
            before => PartyRoles.From(before.Id, before.PartyId, before.CompanyId, before.RoleType, before.Status, command, before.Version),
            async (_, before, after) => await PartyRoles.TermsAsync(context.UnitOfWork, after, cancellationToken) ?? await PartyRoles.LockAddressesAsync(context.UnitOfWork, before, after, cancellationToken),
            reason: null, _seam, context, cancellationToken);
    }
}

/// <summary>PARTY_ROLE.BLOCK (P33-7, D-88): Active to Blocked with a classified reason, whatever the status of the party.</summary>
internal sealed class BlockPartyRoleHandler : ICommandHandler<BlockPartyRole, PartyRoleView>
{
    private readonly IPartyDetailSeam _seam;

    public BlockPartyRoleHandler(IPartyDetailSeam seam)
    {
        _seam = seam;
    }

    public Task<Result<PartyRoleView>> HandleAsync(BlockPartyRole command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        return PartyRoleLifecycle.ChangeAsync(command.Id, command.ExpectedVersion, PartyCommandNames.Block, [MasterDataStatus.Active], before => before with { Status = MasterDataStatus.Blocked },
            check: null, command.Reason!.Trim(), _seam, context, cancellationToken);
    }
}

/// <summary>PARTY_ROLE.UNBLOCK (P33-8, D-88): Blocked to Active, while the party is Active.</summary>
internal sealed class UnblockPartyRoleHandler : ICommandHandler<UnblockPartyRole, PartyRoleView>
{
    private readonly IPartyDetailSeam _seam;

    public UnblockPartyRoleHandler(IPartyDetailSeam seam)
    {
        _seam = seam;
    }

    public Task<Result<PartyRoleView>> HandleAsync(UnblockPartyRole command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        return PartyRoleLifecycle.ChangeAsync(command.Id, command.ExpectedVersion, PartyCommandNames.Unblock, [MasterDataStatus.Blocked], before => before with { Status = MasterDataStatus.Active },
            (party, _, _) => PartyRoleLifecycle.PartyActive(party, PartyCommandNames.Unblock), reason: null, _seam, context, cancellationToken);
    }
}

/// <summary>PARTY_ROLE.DEACTIVATE (P33-7, P33-9, D-88): Active or Blocked to Inactive, whatever the status of the party and whichever ItemCompany row names the role; not while an open document names it (S5-9, D-90).</summary>
internal sealed class DeactivatePartyRoleHandler : ICommandHandler<DeactivatePartyRole, PartyRoleView>
{
    private readonly IPartyDetailSeam _seam;
    private readonly IDocumentReferences _documents;

    public DeactivatePartyRoleHandler(IPartyDetailSeam seam, IDocumentReferences documents)
    {
        _seam = seam;
        _documents = documents;
    }

    public Task<Result<PartyRoleView>> HandleAsync(DeactivatePartyRole command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        return PartyRoleLifecycle.ChangeAsync(command.Id, command.ExpectedVersion, PartyCommandNames.Deactivate, [MasterDataStatus.Active, MasterDataStatus.Blocked], before => before with { Status = MasterDataStatus.Inactive },
            check: null, reason: null, _seam, context, cancellationToken, OpenDocumentsAsync);

        // R-DOC-01 (S5-9, D-90): PURCHASE_ORDER.CREATE and RELEASE hold the role FOR SHARE, so after this command's own update of it none is in between.
        async Task<Error?> OpenDocumentsAsync(PartyRoleView role) =>
            (await _documents.OpenOfPartyRoleAsync(context.UnitOfWork, role.Id, cancellationToken))?.Refusal(DocumentReferences.OpenDocuments, $"Party role {role.Id} cannot be deactivated while open documents name it");
    }
}

/// <summary>PARTY_ROLE.REACTIVATE (P33-8, D-88): Inactive to Active, while the party is Active and not anonymised.</summary>
internal sealed class ReactivatePartyRoleHandler : ICommandHandler<ReactivatePartyRole, PartyRoleView>
{
    private readonly IPartyDetailSeam _seam;

    public ReactivatePartyRoleHandler(IPartyDetailSeam seam)
    {
        _seam = seam;
    }

    public Task<Result<PartyRoleView>> HandleAsync(ReactivatePartyRole command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        return PartyRoleLifecycle.ChangeAsync(command.Id, command.ExpectedVersion, PartyCommandNames.Reactivate, [MasterDataStatus.Inactive], before => before with { Status = MasterDataStatus.Active },
            (party, _, _) => PartyRoleLifecycle.PartyActive(party, PartyCommandNames.Reactivate), reason: null, _seam, context, cancellationToken);
    }
}

/// <summary>PARTY_ROLE.CREATE's shape checks before the transaction (RR-51).</summary>
internal sealed class CreatePartyRoleValidator : ICommandValidator<CreatePartyRole>
{
    public IEnumerable<Error> Validate(CreatePartyRole command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (OrganisationValidation.RequiredId(command.CompanyId, "company", "The company the role belongs to") is { } company)
        {
            yield return company;
        }

        if (OrganisationValidation.RequiredId(command.PartyId, "party", "The party that has the role") is { } party)
        {
            yield return party;
        }

        if (command.RoleType is null)
        {
            yield return Error.Validation("role_type_required", "A role type (Supplier) is required.", details: OrganisationValidation.Field("roleType"));
        }
        else if (command.RoleType != PartyRoleType.Supplier)
        {
            yield return Error.Validation("role_type_not_supported", $"Role type {command.RoleType} is not accepted yet; only Supplier is.", details: OrganisationValidation.Field("roleType"));
        }

        foreach (Error error in PartyRoles.Validate(command))
        {
            yield return error;
        }
    }
}

/// <summary>PARTY_ROLE.UPDATE's shape checks before the transaction (RR-51); the party, the company and the role type are fixed from creation, so a request carrying one is invalid input.</summary>
internal sealed class UpdatePartyRoleValidator : ICommandValidator<UpdatePartyRole>
{
    public IEnumerable<Error> Validate(UpdatePartyRole command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.PartyId is not null)
        {
            yield return Error.Validation(PartyRoles.PartyFixed, "The party of a role never changes; PARTY_ROLE.UPDATE takes no partyId.", details: OrganisationValidation.Field("partyId"));
        }

        if (command.CompanyId is not null)
        {
            yield return Error.Validation(PartyRoles.CompanyFixed, "The company of a role never changes; PARTY_ROLE.UPDATE takes no companyId.", details: OrganisationValidation.Field("companyId"));
        }

        if (command.RoleType is not null)
        {
            yield return Error.Validation(PartyRoles.TypeFixed, "The type of a role never changes; PARTY_ROLE.UPDATE takes no roleType.", details: OrganisationValidation.Field("roleType"));
        }

        foreach (Error error in PartyRoles.Validate(command))
        {
            yield return error;
        }
    }
}

/// <summary>PARTY_ROLE.BLOCK's reason rule before the transaction (D-69).</summary>
internal sealed class BlockPartyRoleValidator : ICommandValidator<BlockPartyRole>
{
    public IEnumerable<Error> Validate(BlockPartyRole command)
    {
        ArgumentNullException.ThrowIfNull(command);
        return BlockReason.Validate(command.Reason, "a party role");
    }
}

/// <summary>The scope of a PARTY_ROLE command (Build Brief, Authorisation): the role's company, read from the row; a missing role is 404.</summary>
internal sealed class PartyRoleScopeResolver :
    IScopeResolver<UpdatePartyRole>,
    IScopeResolver<BlockPartyRole>,
    IScopeResolver<UnblockPartyRole>,
    IScopeResolver<DeactivatePartyRole>,
    IScopeResolver<ReactivatePartyRole>
{
    public Task<Result<RequestScope>> ResolveAsync(UpdatePartyRole request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) => ResolveAsync(NotNull(request).Id, unitOfWork, cancellationToken);

    public Task<Result<RequestScope>> ResolveAsync(BlockPartyRole request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) => ResolveAsync(NotNull(request).Id, unitOfWork, cancellationToken);

    public Task<Result<RequestScope>> ResolveAsync(UnblockPartyRole request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) => ResolveAsync(NotNull(request).Id, unitOfWork, cancellationToken);

    public Task<Result<RequestScope>> ResolveAsync(DeactivatePartyRole request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) => ResolveAsync(NotNull(request).Id, unitOfWork, cancellationToken);

    public Task<Result<RequestScope>> ResolveAsync(ReactivatePartyRole request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) => ResolveAsync(NotNull(request).Id, unitOfWork, cancellationToken);

    private static T NotNull<T>(T request)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(request);
        return request;
    }

    private static async Task<Result<RequestScope>> ResolveAsync(Guid id, IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        PartyRoleView? role = await PartyRoleStore.FindAsync(unitOfWork, id, companyId: null, cancellationToken);
        return role is null ? Error.NotFound(PartyRoles.NotFound, $"Party role {id} does not exist.") : RequestScope.ForCompany(role.CompanyId);
    }
}

/// <summary>GET one role in a company (PARTY_ROLE.READ): a role of another company is 404.</summary>
internal sealed class GetPartyRoleHandler : IQueryHandler<GetPartyRole, PartyRoleView>
{
    public async Task<Result<PartyRoleView>> HandleAsync(GetPartyRole query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        PartyRoleView? role = await PartyRoleStore.FindAsync(context.UnitOfWork, query.Id, query.CompanyId, cancellationToken);
        return role is null ? Error.NotFound(PartyRoles.NotFound, $"Party role {query.Id} does not exist in company {query.CompanyId}.") : role;
    }
}

/// <summary>GET the roles of a company, or of one party in it (PARTY_ROLE.READ), at most OrganisationRoutes.ListLimit rows.</summary>
internal sealed class ListPartyRolesHandler : IQueryHandler<ListPartyRoles, IReadOnlyList<PartyRoleView>>
{
    public async Task<Result<IReadOnlyList<PartyRoleView>>> HandleAsync(ListPartyRoles query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        return Result<IReadOnlyList<PartyRoleView>>.Success(await PartyRoleStore.ListAsync(context.UnitOfWork, query.CompanyId, query.PartyId, OrganisationRoutes.ListLimit, cancellationToken));
    }
}
