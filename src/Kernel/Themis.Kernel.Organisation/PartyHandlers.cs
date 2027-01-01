using System.Globalization;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Messaging;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Organisation;

/// <summary>The rejection codes of the party commands (milestone 2 step 8b; P8-11 to P8-15), one place so the tests and the pull request can list them.</summary>
internal static class PartyErrors
{
    public const string RuleErasure = "R-MD-03";

    public const string PartyNotFound = "party_not_found";
    public const string PartyTypeRequired = "party_type_required";
    public const string LanguageTooLong = "language_too_long";
    public const string IsSoleTraderRequired = "is_sole_trader_required";

    // 400 (P8-12): isSoleTrader true on a Person party; the database check ck_party_sole_trader refuses it too.
    public const string SoleTraderNotApplicable = "sole_trader_not_applicable";

    // R-DOC-01 (422): a guard without a rule of its own (P8-11, P8-12).
    public const string PartyIsCompanyParty = "party_is_company_party";
    public const string PartyFieldOwnedByCompany = "party_field_owned_by_company";
    public const string PartyAnonymised = "party_anonymised";

    // R-MD-03 (422, P8-13): neither a Person nor a sole trader.
    public const string PartyNotErasable = "party_not_erasable";
}

/// <summary>
/// The test seams of the party commands (milestone 2 step 8b; docs/development/test-seams.md): a pause point right after the
/// class 0 advisory lock of the duplicate check, and one right after the party's versioned update (class 1), so the race
/// tests can hold a command there while another waits. Internal to the organisation capability; the production
/// registration does nothing.
/// </summary>
internal interface IPartySeam
{
    Task AfterAdvisoryLockAsync(string verb, Guid? partyId, CancellationToken cancellationToken);

    Task AfterVersionedUpdateAsync(string verb, Guid partyId, CancellationToken cancellationToken);
}

/// <summary>The production seam: nothing happens at either point.</summary>
internal sealed class NoPartySeam : IPartySeam
{
    public Task AfterAdvisoryLockAsync(string verb, Guid? partyId, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task AfterVersionedUpdateAsync(string verb, Guid partyId, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>The type code, entity and verbs of the party commands, and the audit fields of ANONYMISE (P8-13).</summary>
internal static class PartyCommandNames
{
    public const string Create = "CREATE";
    public const string Update = "UPDATE";
    public const string Block = "BLOCK";
    public const string Unblock = "UNBLOCK";
    public const string Deactivate = "DEACTIVATE";
    public const string Reactivate = "REACTIVATE";
    public const string Anonymise = "ANONYMISE";

    public const string AnonymisedAtField = "anonymisedAt";
    public const string ErasedFieldsField = "erasedFields";
    public const string DocumentsErasedField = "documentsErased";
}

/// <summary>
/// PARTY.CREATE (milestone 2 step 8b; D-61, D-73, P8-8, P8-12, P8-15). The order (P8-8): no first read; class 0, the party
/// duplicate check lock; then the setting and the matches in statements after it, on a match the refusal or the override
/// permission; then the PARTY number as the last lock class (D-61), then the insert. One audit event, with the override when
/// one was recorded, and PARTY_CREATED (an installation-scope aggregate, D-44, D-50); the classified fields become references
/// in the audit store (D-66).
/// </summary>
internal sealed class CreatePartyHandler : ICommandHandler<CreateParty, PartyView>
{
    private readonly PartyDuplicateCheck _check;
    private readonly INumberSeriesService _numbers;
    private readonly IPartySeam _seam;

    public CreatePartyHandler(PartyDuplicateCheck check, INumberSeriesService numbers, IPartySeam seam)
    {
        _check = check;
        _numbers = numbers;
        _seam = seam;
    }

    public async Task<Result<PartyView>> HandleAsync(CreateParty command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;

        // Lock order class 0 (R-LED-08, P8-8): before any row lock.
        await unitOfWork.LockPartyDuplicateCheckAsync(cancellationToken);
        await _seam.AfterAdvisoryLockAsync(PartyCommandNames.Create, partyId: null, cancellationToken);

        string name = command.Name.Trim();
        string? organisationNumber = OrganisationValidation.Trimmed(command.OrganisationNumber);
        string? vatNumber = OrganisationValidation.Trimmed(command.VatNumber);
        // P8-12: the language defaults to the installation locale, as COMPANY.CREATE's party does.
        string? language = OrganisationValidation.Trimmed(command.Language) ?? await OrganisationStore.InstallationLocaleAsync(unitOfWork, cancellationToken);
        DuplicateKeySet keys = DuplicateKeys.ForParty(command.CountryCode, organisationNumber, vatNumber, name);

        // R-MD-01 (D-73): every active key, against every party that is not anonymised.
        Result<DuplicateCheckOutcome> check = await _check.RunAsync(context, keys, previous: null, exceptPartyId: null, command, cancellationToken);
        if (check.IsFailure)
        {
            return Result<PartyView>.Failure(check.Errors);
        }

        // Last lock class (R-LED-08, D-61): the PARTY number, after every check; only writes follow.
        Result<IReadOnlyList<NumberTaken>> numbers = await _numbers.TakeInstallationAsync(unitOfWork, [new NumberRequest(DocumentTypes.Party)], context.Now, context.Principal.UserId, cancellationToken);
        if (numbers.IsFailure)
        {
            return Result<PartyView>.Failure(numbers.Errors);
        }

        PartyRow party = new(EntityId.New(), numbers.Value[0].Number, command.PartyType!.Value, name, organisationNumber, vatNumber, command.CountryCode, language, MasterDataStatus.Active,
            keys, command.IsSoleTrader!.Value, Version: 1);
        await OrganisationStore.InsertPartyAsync(unitOfWork, party, context.Now, context.Principal.UserId, cancellationToken);

        // R-AUD-01, D-44, D-50: one audit event and PARTY_CREATED, whose payload carries no classified field (D-66, P8-5).
        Dictionary<string, FieldChange> changes = new(OrganisationAudit.PartyChanges(null, party), StringComparer.Ordinal);
        check.Value.AddTo(changes);
        context.Audit.Record(OrganisationAudit.PartyEntity, party.Id, changes);
        context.Outbox.Publish(EventNames.Generated(OrganisationAudit.PartyType, PartyCommandNames.Create), EventNames.DefaultSchemaVersion, OrganisationAudit.PartyType, party.Id, companyId: null, PartyEventPayload.From(party));
        return party.ToView();
    }
}

/// <summary>
/// PARTY.UPDATE (milestone 2 step 8b; D-64, D-73, P8-8, P8-11, P8-12). The order (P8-8): the first read decides whether a key
/// field (name, organisation number, VAT number, country) changes; if one does, class 0, the duplicate check lock; then class
/// 1, the party row by its versioned update (412 when the first read was stale); then, in statements after the locks, the
/// own-party guard (a plain read) and, for a key change, the R-MD-01 check on the keys whose value changes, leaving out the
/// party itself. A company's own party keeps the four fields its company owns (R-DOC-01, party_field_owned_by_company).
/// </summary>
internal sealed class UpdatePartyHandler : ICommandHandler<UpdateParty, PartyView>
{
    private readonly PartyDuplicateCheck _check;
    private readonly IPartySeam _seam;

    public UpdatePartyHandler(PartyDuplicateCheck check, IPartySeam seam)
    {
        _check = check;
        _seam = seam;
    }

    public async Task<Result<PartyView>> HandleAsync(UpdateParty command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;

        // The first read (P8-8).
        PartyRow? before = await PartyStore.FindAsync(unitOfWork, command.Id, cancellationToken);
        if (before is null)
        {
            return Error.NotFound(PartyErrors.PartyNotFound, $"Party {command.Id} does not exist.");
        }

        if (before.Version != command.ExpectedVersion)
        {
            return Error.PreconditionFailed(OrganisationErrors.VersionStale, $"Party {before.PartyNumber} is at version {before.Version}, not {command.ExpectedVersion}.");
        }

        // R-DOC-01 (Specification, Changing master data; P8-12): UPDATE from Active or Blocked only.
        if (before.Status == MasterDataStatus.Inactive)
        {
            return Error.Rule(OrganisationErrors.RuleGuard, OrganisationErrors.TransitionNotAllowed, $"PARTY.UPDATE is not allowed on party {before.PartyNumber} in {before.Status}.");
        }

        // P8-12: the party type never changes, so a Person stays without the sole trader flag; the database check ck_party_sole_trader backs it.
        if (command.IsSoleTrader == true && before.PartyType == PartyType.Person)
        {
            return Error.Validation(PartyErrors.SoleTraderNotApplicable, $"Party {before.PartyNumber} is a Person party; only an Organisation party is marked as a sole trader.", details: OrganisationValidation.Field("isSoleTrader"));
        }

        string name = command.Name.Trim();
        string? organisationNumber = OrganisationValidation.Trimmed(command.OrganisationNumber);
        string? vatNumber = OrganisationValidation.Trimmed(command.VatNumber);
        PartyRow after = before with
        {
            Name = name,
            OrganisationNumber = organisationNumber,
            VatNumber = vatNumber,
            CountryCode = command.CountryCode,
            Language = OrganisationValidation.Trimmed(command.Language),
            IsSoleTrader = command.IsSoleTrader!.Value,
            Keys = DuplicateKeys.ForParty(command.CountryCode, organisationNumber, vatNumber, name),
            Version = before.Version + 1,
        };

        // P8-8, P8-11: a field counts as changed when its trimmed value differs from the stored one.
        bool keyFieldChanged = !string.Equals(before.Name, after.Name, StringComparison.Ordinal) || !string.Equals(before.OrganisationNumber, after.OrganisationNumber, StringComparison.Ordinal)
            || !string.Equals(before.VatNumber, after.VatNumber, StringComparison.Ordinal) || before.CountryCode != after.CountryCode;
        if (keyFieldChanged)
        {
            // Lock order class 0 (R-LED-08, P8-8): before the party's row lock.
            await unitOfWork.LockPartyDuplicateCheckAsync(cancellationToken);
            await _seam.AfterAdvisoryLockAsync(PartyCommandNames.Update, before.Id, cancellationToken);
        }

        // Lock class 1 (R-LED-08, R-API-02): the versioned update; 0 rows means the first read was stale.
        if (await PartyStore.UpdateAsync(unitOfWork, after, command.ExpectedVersion, context.Now, context.Principal.UserId, cancellationToken) != 1)
        {
            return Error.PreconditionFailed(OrganisationErrors.VersionStale, $"Party {before.PartyNumber} changed since version {command.ExpectedVersion} was read.");
        }

        await _seam.AfterVersionedUpdateAsync(PartyCommandNames.Update, before.Id, cancellationToken);

        // D-64, P8-11: the four fields of a company's own party follow its company; a plain read after the row lock.
        if (keyFieldChanged && await PartyStore.IsCompanyPartyAsync(unitOfWork, before.Id, cancellationToken))
        {
            return Error.Rule(OrganisationErrors.RuleGuard, PartyErrors.PartyFieldOwnedByCompany,
                $"Party {before.PartyNumber} is a company's own party; its name, organisation number, VAT number and country change only through COMPANY.UPDATE (D-64).");
        }

        DuplicateCheckOutcome outcome = DuplicateCheckOutcome.None;
        if (keyFieldChanged)
        {
            // R-MD-01 (D-73): only the keys whose value changes, leaving out the party itself.
            Result<DuplicateCheckOutcome> check = await _check.RunAsync(context, after.Keys, before.Keys, before.Id, command, cancellationToken);
            if (check.IsFailure)
            {
                return Result<PartyView>.Failure(check.Errors);
            }

            outcome = check.Value;
        }

        Dictionary<string, FieldChange> changes = new(OrganisationAudit.PartyChanges(before, after), StringComparer.Ordinal);
        outcome.AddTo(changes);
        context.Audit.Record(OrganisationAudit.PartyEntity, after.Id, changes);
        context.Outbox.Publish(EventNames.Generated(OrganisationAudit.PartyType, PartyCommandNames.Update), EventNames.DefaultSchemaVersion, OrganisationAudit.PartyType, after.Id, companyId: null, PartyEventPayload.From(after));
        return after.ToView();
    }
}

/// <summary>
/// The party's own copy of the lifecycle pattern (milestone 2 step 8b; P7-12, P8-12): load, check the version and the state
/// (R-API-02, R-DOC-01), the plain versioned UPDATE of status and version (lock class 1), the seam, every guard in a statement
/// after the lock, then one audit event and one event (R-AUD-01, D-44, D-50). A party is installation-scope, so no company row
/// is locked and the events carry no company. A BLOCK reason is classified: it goes into the audit changes, where the audit
/// store writes it as a reference (D-66), and into no event (P8-15).
/// </summary>
internal static class PartyLifecycle
{
    public static async Task<Result<PartyView>> TransitionAsync(
        Guid id,
        long expectedVersion,
        string verb,
        IReadOnlyList<MasterDataStatus> from,
        MasterDataStatus to,
        IPartySeam seam,
        ICommandContext context,
        Func<PartyRow, CancellationToken, Task<IReadOnlyList<Error>>>? guards,
        string? reason,
        CancellationToken cancellationToken)
    {
        IUnitOfWork unitOfWork = context.UnitOfWork;
        PartyRow? before = await PartyStore.FindAsync(unitOfWork, id, cancellationToken);
        if (before is null)
        {
            return Error.NotFound(PartyErrors.PartyNotFound, $"Party {id} does not exist.");
        }

        if (before.Version != expectedVersion)
        {
            return Error.PreconditionFailed(OrganisationErrors.VersionStale, $"Party {before.PartyNumber} is at version {before.Version}, not {expectedVersion}.");
        }

        // R-DOC-01: only the listed transitions of the master data lifecycle (Specification, State machines, part 1).
        if (!from.Contains(before.Status))
        {
            return Error.Rule(OrganisationErrors.RuleGuard, OrganisationErrors.TransitionNotAllowed, $"PARTY.{verb} is not allowed on party {before.PartyNumber} in {before.Status}.");
        }

        // Lock class 1 (R-LED-08): the plain versioned UPDATE of status and version; 0 rows means a change since the read.
        PartyRow after = before with { Status = to, Version = expectedVersion + 1 };
        if (await PartyStore.UpdateStatusAsync(unitOfWork, id, to, after.Version, expectedVersion, context.Now, context.Principal.UserId, cancellationToken) != 1)
        {
            return Error.PreconditionFailed(OrganisationErrors.VersionStale, $"Party {before.PartyNumber} changed since version {expectedVersion} was read.");
        }

        await seam.AfterVersionedUpdateAsync(verb, id, cancellationToken);

        if (guards is not null)
        {
            IReadOnlyList<Error> errors = await guards(after, cancellationToken);
            if (errors.Count > 0)
            {
                return Result<PartyView>.Failure(errors);
            }
        }

        Dictionary<string, FieldChange> changes = new(OrganisationAudit.PartyChanges(before, after), StringComparer.Ordinal);
        if (reason is not null)
        {
            // D-66, P8-15: the reason has no column; the audit store writes it as a reference, and no event carries it.
            changes["reason"] = new FieldChange(null, reason);
        }

        context.Audit.Record(OrganisationAudit.PartyEntity, id, changes);
        context.Outbox.Publish(EventNames.Generated(OrganisationAudit.PartyType, verb), EventNames.DefaultSchemaVersion, OrganisationAudit.PartyType, id, companyId: null, PartyEventPayload.From(after));
        return after.ToView();
    }

    /// <summary>D-64, P8-11: a company's own party has no lifecycle of its own; a plain read after the party's row lock.</summary>
    public static async Task<IReadOnlyList<Error>> NotCompanyPartyAsync(IUnitOfWork unitOfWork, PartyRow party, string verb, CancellationToken cancellationToken) =>
        await PartyStore.IsCompanyPartyAsync(unitOfWork, party.Id, cancellationToken)
            ? [Error.Rule(OrganisationErrors.RuleGuard, PartyErrors.PartyIsCompanyParty, $"PARTY.{verb} is not allowed on party {party.PartyNumber}: it is a company's own party, whose status lives on the company (D-64).")]
            : [];
}

/// <summary>PARTY.BLOCK (milestone 2 step 8b; P8-11, P8-12, P8-15): Active to Blocked with a classified reason; not a company's own party.</summary>
internal sealed class BlockPartyHandler : ICommandHandler<BlockParty, PartyView>
{
    private readonly IPartySeam _seam;

    public BlockPartyHandler(IPartySeam seam)
    {
        _seam = seam;
    }

    public Task<Result<PartyView>> HandleAsync(BlockParty command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        return PartyLifecycle.TransitionAsync(command.Id, command.ExpectedVersion, PartyCommandNames.Block, [MasterDataStatus.Active], MasterDataStatus.Blocked, _seam, context,
            (party, ct) => PartyLifecycle.NotCompanyPartyAsync(context.UnitOfWork, party, PartyCommandNames.Block, ct), command.Reason!.Trim(), cancellationToken);
    }
}

/// <summary>PARTY.UNBLOCK (milestone 2 step 8b, P8-12): Blocked to Active; no guard.</summary>
internal sealed class UnblockPartyHandler : ICommandHandler<UnblockParty, PartyView>
{
    private readonly IPartySeam _seam;

    public UnblockPartyHandler(IPartySeam seam)
    {
        _seam = seam;
    }

    public Task<Result<PartyView>> HandleAsync(UnblockParty command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        return PartyLifecycle.TransitionAsync(command.Id, command.ExpectedVersion, PartyCommandNames.Unblock, [MasterDataStatus.Blocked], MasterDataStatus.Active, _seam, context, guards: null, reason: null, cancellationToken);
    }
}

/// <summary>
/// PARTY.DEACTIVATE (milestone 2 step 8b; P8-11, P8-12): Active or Blocked to Inactive; not a company's own party and, since milestone 3 step 3
/// (P33-8, D-88), not while a role of the party is Active or Blocked in any company. The roles are read in a statement after the party's
/// versioned update, and every role command reads the party FOR SHARE first, so none becomes Active or Blocked after that read.
/// </summary>
internal sealed class DeactivatePartyHandler : ICommandHandler<DeactivateParty, PartyView>
{
    private readonly IPartySeam _seam;

    public DeactivatePartyHandler(IPartySeam seam)
    {
        _seam = seam;
    }

    public Task<Result<PartyView>> HandleAsync(DeactivateParty command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        return PartyLifecycle.TransitionAsync(command.Id, command.ExpectedVersion, PartyCommandNames.Deactivate, [MasterDataStatus.Active, MasterDataStatus.Blocked], MasterDataStatus.Inactive, _seam, context,
            GuardsAsync, reason: null, cancellationToken);

        async Task<IReadOnlyList<Error>> GuardsAsync(PartyRow party, CancellationToken ct)
        {
            IReadOnlyList<Error> own = await PartyLifecycle.NotCompanyPartyAsync(context.UnitOfWork, party, PartyCommandNames.Deactivate, ct);
            if (own.Count > 0)
            {
                return own;
            }

            IReadOnlyList<string> roles = await PartyRoleStore.ActiveOrBlockedAsync(context.UnitOfWork, party.Id, ct);
            return roles.Count == 0
                ? []
                : [Error.Rule(OrganisationErrors.RuleGuard, PartyRoles.PartyHasActiveRoles, $"PARTY.DEACTIVATE is not allowed on party {party.PartyNumber}: it is Active or Blocked as {PartyRoles.Named(roles)}; PARTY_ROLE.DEACTIVATE comes first.",
                    new Dictionary<string, string>(StringComparer.Ordinal) { ["roles"] = string.Join(",", roles.Take(Addresses.MaxNamed)) })];
        }
    }
}

/// <summary>PARTY.REACTIVATE (milestone 2 step 8b, P8-12): Inactive to Active; an anonymised party stays Inactive (R-DOC-01, party_anonymised).</summary>
internal sealed class ReactivatePartyHandler : ICommandHandler<ReactivateParty, PartyView>
{
    private readonly IPartySeam _seam;

    public ReactivatePartyHandler(IPartySeam seam)
    {
        _seam = seam;
    }

    public Task<Result<PartyView>> HandleAsync(ReactivateParty command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        return PartyLifecycle.TransitionAsync(command.Id, command.ExpectedVersion, PartyCommandNames.Reactivate, [MasterDataStatus.Inactive], MasterDataStatus.Active, _seam, context, GuardsAsync, reason: null, cancellationToken);

        async Task<IReadOnlyList<Error>> GuardsAsync(PartyRow party, CancellationToken ct)
        {
            // Read in a statement after the row lock: ANONYMISE raises the version, so the first read cannot have missed it.
            PartyRow current = await PartyStore.FindAsync(context.UnitOfWork, party.Id, ct) ?? throw new InvalidOperationException($"Party {party.Id} disappeared under its own row lock (R-MD-03).");
            return current.AnonymisedAt is null
                ? []
                : [Error.Rule(OrganisationErrors.RuleGuard, PartyErrors.PartyAnonymised, $"Party {party.PartyNumber} was anonymised and cannot be reactivated (R-MD-03, D-73).")];
        }
    }
}

/// <summary>
/// PARTY.ANONYMISE (milestone 2 step 8b; D-66, D-73, P8-13, P8-16). From Inactive (R-DOC-01, transition_not_allowed). Class 1 is
/// the party row by its plain versioned update of status and version; then, in statements after it, the guards: a Person or
/// a sole trader Organisation (R-MD-03, party_not_erasable), not yet anonymised (party_anonymised), not a company's own party
/// (party_is_company_party). Then the effects in the same transaction: the fixed name, no numbers and keys, anonymised_at, and
/// every PersonalDataValue row of the party erased by one statement that sets value to null and erased_at together. Its audit
/// event holds anonymisedAt, the version and erasedFields, none registered, so it writes no value rows. Since milestone 3
/// step 3 (D-88) it empties the postal key and erases the party's addresses and then its contacts, each in id order, each with
/// its own audit event and event (lock order row 1), and then the value rows of its roles, and empties the
/// incoterm place of each role that holds one, with its own audit event and event. Since milestone 3 step 5 (S5-11, D-90) it is refused while a
/// document that names a role of the party must be kept (retention_period_open), and erases the party's address and the Incoterm place on every
/// document that names a role, whose number the Party audit event holds. It touches no idempotency record (P8-16).
/// </summary>
internal sealed class AnonymisePartyHandler : ICommandHandler<AnonymiseParty, PartyView>
{
    private readonly IPartySeam _seam;
    private readonly IDocumentReferences _documents;

    public AnonymisePartyHandler(IPartySeam seam, IDocumentReferences documents)
    {
        _seam = seam;
        _documents = documents;
    }

    public async Task<Result<PartyView>> HandleAsync(AnonymiseParty command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;
        PartyRow? before = await PartyStore.FindAsync(unitOfWork, command.Id, cancellationToken);
        if (before is null)
        {
            return Error.NotFound(PartyErrors.PartyNotFound, $"Party {command.Id} does not exist.");
        }

        if (before.Version != command.ExpectedVersion)
        {
            return Error.PreconditionFailed(OrganisationErrors.VersionStale, $"Party {before.PartyNumber} is at version {before.Version}, not {command.ExpectedVersion}.");
        }

        // R-DOC-01 (State machines, part 1): ANONYMISE from Inactive to Inactive only.
        if (before.Status != MasterDataStatus.Inactive)
        {
            return Error.Rule(OrganisationErrors.RuleGuard, OrganisationErrors.TransitionNotAllowed, $"PARTY.ANONYMISE is not allowed on party {before.PartyNumber} in {before.Status}.");
        }

        // Lock class 1 (R-LED-08): the plain versioned update; 0 rows means a change since the read.
        if (await PartyStore.UpdateStatusAsync(unitOfWork, before.Id, MasterDataStatus.Inactive, before.Version + 1, command.ExpectedVersion, context.Now, context.Principal.UserId, cancellationToken) != 1)
        {
            return Error.PreconditionFailed(OrganisationErrors.VersionStale, $"Party {before.PartyNumber} changed since version {command.ExpectedVersion} was read.");
        }

        await _seam.AfterVersionedUpdateAsync(PartyCommandNames.Anonymise, before.Id, cancellationToken);

        // The guards, in statements after the row lock (P8-13).
        PartyRow current = await PartyStore.FindAsync(unitOfWork, before.Id, cancellationToken) ?? throw new InvalidOperationException($"Party {before.Id} disappeared under its own row lock (R-MD-03).");
        List<Error> errors = [];
        if (current.PartyType == PartyType.Organisation && !current.IsSoleTrader)
        {
            errors.Add(Error.Rule(PartyErrors.RuleErasure, PartyErrors.PartyNotErasable, $"Party {current.PartyNumber} is an Organisation party not marked as a sole trader; only a Person or a sole trader is anonymised (R-MD-03, D-66)."));
        }

        if (current.AnonymisedAt is not null)
        {
            errors.Add(Error.Rule(OrganisationErrors.RuleGuard, PartyErrors.PartyAnonymised, $"Party {current.PartyNumber} is already anonymised."));
        }

        errors.AddRange(await PartyLifecycle.NotCompanyPartyAsync(unitOfWork, current, PartyCommandNames.Anonymise, cancellationToken));

        // S5-11 (D-90): an Inactive party has no Active role, and a role becomes Active again only under the party row, which is held here; so
        // no document of the party gains a snapshot after this read.
        if (await _documents.RetainedOfPartyAsync(unitOfWork, current.Id, context.Now, cancellationToken) is { } retained)
        {
            errors.Add(retained.Refusal(DocumentReferences.RetentionPeriodOpen, $"Party {current.PartyNumber} cannot be anonymised while documents that name it must be kept"));
        }

        if (errors.Count > 0)
        {
            return Result<PartyView>.Failure(errors);
        }

        // D-73, P8-13: the effects, in the same transaction.
        await PartyStore.AnonymiseAsync(unitOfWork, current.Id, context.Now, cancellationToken);
        await PartyStore.EraseValuesAsync(unitOfWork, OrganisationAudit.PartyEntity, current.Id, context.Now, cancellationToken);
        long documents = await _documents.EraseOfPartyAsync(unitOfWork, current.Id, context.Now, cancellationToken);
        PartyRow after = current with { Name = PartyStore.AnonymisedName, OrganisationNumber = null, VatNumber = null, Keys = new DuplicateKeySet(null, null, null), AnonymisedAt = context.Now };

        // R-AUD-01 (P8-13): anonymisedAt, the version and the cleared fields by name; no registered field, so no value row.
        List<string> erased = ["name"];
        if (current.OrganisationNumber is not null)
        {
            erased.Add("organisationNumber");
        }

        if (current.VatNumber is not null)
        {
            erased.Add("vatNumber");
        }

        Dictionary<string, FieldChange> changes = new(StringComparer.Ordinal)
        {
            [PartyCommandNames.AnonymisedAtField] = new FieldChange(null, context.Now.ToString("O", CultureInfo.InvariantCulture)),
            [PartyCommandNames.ErasedFieldsField] = new FieldChange(null, string.Join(",", erased)),
            [PartyCommandNames.DocumentsErasedField] = new FieldChange(null, documents.ToString(CultureInfo.InvariantCulture)),
            ["version"] = new FieldChange(before.Version.ToString(CultureInfo.InvariantCulture), after.Version.ToString(CultureInfo.InvariantCulture)),
        };
        context.Audit.Record(OrganisationAudit.PartyEntity, after.Id, changes);
        context.Outbox.Publish(EventNames.Generated(OrganisationAudit.PartyType, PartyCommandNames.Anonymise), EventNames.DefaultSchemaVersion, OrganisationAudit.PartyType, after.Id, companyId: null, PartyEventPayload.From(after));

        // D-88: every address and then every contact, in id order. The party row is held exclusively, and every command on them reads it
        // FOR SHARE first, so none is added or changed after these reads.
        foreach (AddressView address in await AddressStore.ToEraseAsync(unitOfWork, current.Id, cancellationToken))
        {
            _ = await Addresses.EraseAsync(context, address, cancellationToken) ?? throw new InvalidOperationException($"Address {address.Id} changed under its party's row lock (D-88).");
        }

        foreach (ContactView contact in await ContactStore.ToEraseAsync(unitOfWork, current.Id, cancellationToken))
        {
            _ = await Contacts.EraseAsync(context, contact, cancellationToken) ?? throw new InvalidOperationException($"Contact {contact.Id} changed under its party's row lock (D-88).");
        }

        // D-88: the roles of the party in every company, last, as a role command takes its address before its role: the values of their block
        // reasons and incoterm places, and the place itself on each role that holds one. The other roles do not change.
        await PartyRoleStore.EraseValuesAsync(unitOfWork, current.Id, context.Now, cancellationToken);
        foreach (PartyRoleView role in await PartyRoleStore.ToEraseAsync(unitOfWork, current.Id, cancellationToken))
        {
            _ = await PartyRoles.EraseAsync(context, role, cancellationToken) ?? throw new InvalidOperationException($"Party role {role.Id} changed under its party's row lock (D-88).");
        }

        return after.ToView();
    }
}

/// <summary>Shape checks of PARTY.CREATE before the transaction (RR-51; P8-12, P8-15).</summary>
internal sealed class CreatePartyValidator : ICommandValidator<CreateParty>
{
    public IEnumerable<Error> Validate(CreateParty command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.PartyType is null || !Enum.IsDefined(command.PartyType.Value))
        {
            yield return Error.Validation(PartyErrors.PartyTypeRequired, "A party type (Organisation or Person) is required.", details: OrganisationValidation.Field("partyType"));
        }

        foreach (Error error in PartyValidation.Shared(command.Name, command.CountryCode, command.OrganisationNumber, command.VatNumber, command.Language))
        {
            yield return error;
        }

        if (command.IsSoleTrader is null)
        {
            yield return Error.Validation(PartyErrors.IsSoleTraderRequired, "A party names whether it is a sole trader (true or false).", details: OrganisationValidation.Field("isSoleTrader"));
        }

        // P8-12: a Person party is personal data as a whole; the sole trader flag marks an Organisation party only.
        if (command.IsSoleTrader == true && command.PartyType == PartyType.Person)
        {
            yield return Error.Validation(PartyErrors.SoleTraderNotApplicable, "Only an Organisation party is marked as a sole trader.", details: OrganisationValidation.Field("isSoleTrader"));
        }

        foreach (Error error in DuplicateOverrideValidation.Validate(command))
        {
            yield return error;
        }
    }
}

/// <summary>Shape checks of PARTY.UPDATE before the transaction (RR-51; P8-12, P8-15); the Person check needs the stored type and runs in the handler.</summary>
internal sealed class UpdatePartyValidator : ICommandValidator<UpdateParty>
{
    public IEnumerable<Error> Validate(UpdateParty command)
    {
        ArgumentNullException.ThrowIfNull(command);
        foreach (Error error in PartyValidation.Shared(command.Name, command.CountryCode, command.OrganisationNumber, command.VatNumber, command.Language))
        {
            yield return error;
        }

        if (command.IsSoleTrader is null)
        {
            yield return Error.Validation(PartyErrors.IsSoleTraderRequired, "The update restates isSoleTrader (true or false).", details: OrganisationValidation.Field("isSoleTrader"));
        }

        foreach (Error error in DuplicateOverrideValidation.Validate(command))
        {
            yield return error;
        }
    }
}

/// <summary>PARTY.BLOCK's reason (D-69, P7-8, P8-15): required, at most 500 characters.</summary>
internal sealed class BlockPartyValidator : ICommandValidator<BlockParty>
{
    public IEnumerable<Error> Validate(BlockParty command)
    {
        ArgumentNullException.ThrowIfNull(command);
        return BlockReason.Validate(command.Reason, "a party");
    }
}

internal static class PartyValidation
{
    public const int LanguageMaxLength = 35;

    public static IEnumerable<Error> Shared(string? name, CountryCode country, string? organisationNumber, string? vatNumber, string? language)
    {
        foreach (Error error in OrganisationValidation.Name(name, "name", "The name")
            .Concat(OrganisationValidation.Name(organisationNumber, "organisation_number", "The organisation number", required: false, maxLength: OrganisationValidation.NumberMaxLength))
            .Concat(OrganisationValidation.Name(vatNumber, "vat_number", "The VAT number", required: false, maxLength: OrganisationValidation.NumberMaxLength)))
        {
            yield return error;
        }

        if (country.Value is null)
        {
            yield return Error.Validation("country_code_required", "A country code is required.", details: OrganisationValidation.Field("countryCode"));
        }

        if (language is not null && language.Trim().Length > LanguageMaxLength)
        {
            yield return Error.Validation(PartyErrors.LanguageTooLong, $"The language holds at most {LanguageMaxLength} characters.", details: OrganisationValidation.Field("language"));
        }
    }
}

/// <summary>The scope of a command on an existing party: installation scope once the party is loaded (Build Brief, Authorisation); a missing party is 404.</summary>
internal sealed class PartyScopeResolver :
    IScopeResolver<UpdateParty>,
    IScopeResolver<BlockParty>,
    IScopeResolver<UnblockParty>,
    IScopeResolver<DeactivateParty>,
    IScopeResolver<ReactivateParty>,
    IScopeResolver<AnonymiseParty>
{
    public Task<Result<RequestScope>> ResolveAsync(UpdateParty request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) => ResolveAsync(NotNull(request).Id, unitOfWork, cancellationToken);

    public Task<Result<RequestScope>> ResolveAsync(BlockParty request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) => ResolveAsync(NotNull(request).Id, unitOfWork, cancellationToken);

    public Task<Result<RequestScope>> ResolveAsync(UnblockParty request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) => ResolveAsync(NotNull(request).Id, unitOfWork, cancellationToken);

    public Task<Result<RequestScope>> ResolveAsync(DeactivateParty request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) => ResolveAsync(NotNull(request).Id, unitOfWork, cancellationToken);

    public Task<Result<RequestScope>> ResolveAsync(ReactivateParty request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) => ResolveAsync(NotNull(request).Id, unitOfWork, cancellationToken);

    public Task<Result<RequestScope>> ResolveAsync(AnonymiseParty request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) => ResolveAsync(NotNull(request).Id, unitOfWork, cancellationToken);

    private static T NotNull<T>(T request)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(request);
        return request;
    }

    private static async Task<Result<RequestScope>> ResolveAsync(Guid id, IUnitOfWork unitOfWork, CancellationToken cancellationToken) =>
        await PartyStore.FindAsync(unitOfWork, id, cancellationToken) is null
            ? Error.NotFound(PartyErrors.PartyNotFound, $"Party {id} does not exist.")
            : RequestScope.Installation;
}

/// <summary>GET one party (PARTY.READ, P8-12): 404 when it does not exist; the ETag is its version.</summary>
internal sealed class GetPartyHandler : IQueryHandler<GetParty, PartyView>
{
    public async Task<Result<PartyView>> HandleAsync(GetParty query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        PartyRow? party = await PartyStore.FindAsync(context.UnitOfWork, query.Id, cancellationToken);
        return party is null ? Error.NotFound(PartyErrors.PartyNotFound, $"Party {query.Id} does not exist.") : party.ToView();
    }
}

/// <summary>GET the parties (PARTY.READ, P8-12), ordered by party number, filtered, at most OrganisationRoutes.ListLimit rows; anonymised parties are listed.</summary>
internal sealed class ListPartiesHandler : IQueryHandler<ListParties, IReadOnlyList<PartyView>>
{
    public async Task<Result<IReadOnlyList<PartyView>>> HandleAsync(ListParties query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        IReadOnlyList<PartyRow> rows = await PartyStore.ListAsync(context.UnitOfWork, query, OrganisationRoutes.ListLimit, cancellationToken);
        return Result<IReadOnlyList<PartyView>>.Success([.. rows.Select(row => row.ToView())]);
    }
}
