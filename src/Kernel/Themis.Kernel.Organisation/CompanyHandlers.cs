using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Identity;
using Themis.Kernel.Contracts.Messaging;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Contracts.Settings;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Organisation;

/// <summary>
/// COMPANY.CREATE (milestone 2 step 3 brief, item 3; D-64, D-65): the company and, in the same command, its own party.
/// Checks inside the transaction, stored as the key's result (Build Brief, Errors): the base currency is a seeded
/// Currency and the chart exists (400); the code is unique per installation and the organisation number per
/// country, compared normalised by the duplicate key's function (R-MD-05, 422; the unique indexes ux_company_code and
/// ux_company_country_organisation_number catch a race, RR-45). The rounding mode defaults to the
/// company.rounding_mode setting definition, never a literal (P-11). The party is an Organisation party from the
/// legal name, organisation number, VAT number and country, in the installation's default locale, numbered from the
/// installation-level PARTY series as the last lock class (R-LED-08). One audit event per row and the events PARTY_CREATED
/// (no company: an installation-scope aggregate) and COMPANY_CREATED (the new company's id) (D-44, D-50). Since step 8a the
/// party carries its three duplicate keys (D-73, P8-6), the audit store writes the classified fields as references (D-66,
/// P8-3), and both events publish an explicit payload without them (P8-5).
/// Since step 8c (D-73, P8-8, P8-10, P8-15) the order is that of the step 8 brief's 8c table. Without partyId: the class 0
/// lock of the party duplicate check, then the R-MD-05 checks (company code; organisation number per country), then the
/// R-MD-01 check on every active key with the override, then the PARTY number and the inserts. With partyId and partyVersion
/// (the link): the first read of the party (404 party_not_found; 412 when partyVersion is stale; R-DOC-01 party_not_linkable,
/// checked as not_organisation, anonymised, not_active, identity_mismatch), the class 0 lock, the party row by its versioned
/// update (class 1), then R-MD-05 (company code; organisation number per country; party_already_company_party), the R-MD-01
/// check leaving out the linked party, and the company insert; no party number is taken. The base currency and chart checks
/// read reference rows only and run first, as before step 8c.
/// </summary>
internal sealed class CreateCompanyHandler : ICommandHandler<CreateCompany, CompanyInfo>
{
    private readonly IOrganisationCreateSeam _seam;
    private readonly ISettingsReader _settings;
    private readonly INumberSeriesService _numbers;
    private readonly PartyDuplicateCheck _check;

    public CreateCompanyHandler(IOrganisationCreateSeam seam, ISettingsReader settings, INumberSeriesService numbers, PartyDuplicateCheck check)
    {
        _seam = seam;
        _settings = settings;
        _numbers = numbers;
        _check = check;
    }

    public async Task<Result<CompanyInfo>> HandleAsync(CreateCompany command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;

        if (!await OrganisationStore.CurrencyExistsAsync(unitOfWork, command.BaseCurrency, cancellationToken))
        {
            return Error.Validation(OrganisationErrors.BaseCurrencyUnknown, $"Currency {command.BaseCurrency} is not a currency.", details: OrganisationValidation.Field("baseCurrency"));
        }

        if (await OrganisationStore.FindChartAsync(unitOfWork, command.ChartOfAccountsId, cancellationToken) is null)
        {
            return Error.Validation(OrganisationErrors.ChartUnknown, $"Chart of accounts {command.ChartOfAccountsId} does not exist.", details: OrganisationValidation.Field("chartOfAccountsId"));
        }

        string legalName = command.LegalName.Trim();
        string organisationNumber = command.OrganisationNumber.Trim();
        string? vatNumber = OrganisationValidation.Trimmed(command.VatNumber);
        string normalised = DuplicateKeys.Normalise(organisationNumber);
        DuplicateKeySet keys = DuplicateKeys.ForParty(command.CountryCode, organisationNumber, vatNumber, legalName);

        if (command.PartyId is { } partyId)
        {
            return await LinkAsync(command, partyId, command.PartyVersion!.Value, legalName, organisationNumber, vatNumber, normalised, keys, context, cancellationToken);
        }

        // Lock order class 0 (R-LED-08, P8-8): the party duplicate check lock, before any row lock; every check below reads after it.
        await unitOfWork.LockPartyDuplicateCheckAsync(cancellationToken);

        // R-MD-05 before R-MD-01 (P8-10): a second company with the same organisation number answers organisation_number_duplicate, which has no override.
        if (await CompanyKeyViolationAsync(unitOfWork, command, organisationNumber, normalised, cancellationToken) is { } taken)
        {
            return taken;
        }

        // R-MD-01 (D-73): every active key of the new party, against every party that is not anonymised.
        Result<DuplicateCheckOutcome> check = await _check.RunAsync(context, keys, previous: null, exceptPartyId: null, command, cancellationToken);
        if (check.IsFailure)
        {
            return Result<CompanyInfo>.Failure(check.Errors);
        }

        // P-11, D-58: the documented default of company.rounding_mode comes from the setting definition, read like any setting.
        RoundingMode roundingMode = command.RoundingMode ?? await DefaultRoundingModeAsync(unitOfWork, cancellationToken);
        string? language = await OrganisationStore.InstallationLocaleAsync(unitOfWork, cancellationToken);

        await _seam.AfterDuplicateChecksAsync(OrganisationAudit.CompanyEntity, command.Code, cancellationToken);

        // Last lock class (R-LED-08): the PARTY number, taken after every check; only writes follow (D-61).
        Result<IReadOnlyList<NumberTaken>> numbers = await _numbers.TakeInstallationAsync(unitOfWork, [new NumberRequest(DocumentTypes.Party)], context.Now, context.Principal.UserId, cancellationToken);
        if (numbers.IsFailure)
        {
            return Result<CompanyInfo>.Failure(numbers.Errors);
        }

        PartyRow party = new(EntityId.New(), numbers.Value[0].Number, PartyType.Organisation, legalName, organisationNumber, vatNumber, command.CountryCode, language, MasterDataStatus.Active,
            keys, IsSoleTrader: false, Version: 1);
        CompanyInfo company = NewCompany(command, party.Id, legalName, organisationNumber, vatNumber, roundingMode);

        await OrganisationStore.InsertPartyAsync(unitOfWork, party, context.Now, context.Principal.UserId, cancellationToken);
        await OrganisationStore.InsertCompanyAsync(unitOfWork, company, normalised, context.Now, context.Principal.UserId, cancellationToken);

        // R-AUD-01, D-44, D-50: one audit event and one event per created row; the party is an installation-scope aggregate. An override is
        // recorded on the Party entry (P8-15).
        Dictionary<string, FieldChange> partyChanges = new(OrganisationAudit.PartyChanges(null, party), StringComparer.Ordinal);
        check.Value.AddTo(partyChanges);
        context.Audit.Record(OrganisationAudit.PartyEntity, party.Id, partyChanges);
        context.Audit.Record(OrganisationAudit.CompanyEntity, company.Id, OrganisationAudit.CompanyChanges(null, company));
        // D-66, P8-5: explicit payloads, never the rows, so no event carries a classified field.
        context.Outbox.Publish(EventNames.Generated(OrganisationAudit.PartyType, "CREATE"), EventNames.DefaultSchemaVersion, OrganisationAudit.PartyType, party.Id, companyId: null, PartyEventPayload.From(party));
        context.Outbox.Publish(EventNames.Generated(OrganisationAudit.CompanyType, "CREATE"), EventNames.DefaultSchemaVersion, OrganisationAudit.CompanyType, company.Id, company.Id, CompanyEventPayload.From(company));
        return company;
    }

    /// <summary>
    /// COMPANY.CREATE with partyId and partyVersion (milestone 2 step 8c; D-64, P8-8, P8-10): links an existing party in place of
    /// creating one. The order of the step 8 brief's 8c table: the first read of the party and its link conditions, class 0, the
    /// party row by its versioned update (class 1, 412 when stale), R-MD-05, the R-MD-01 check leaving out the linked party, the
    /// company insert. The versioned update is what keeps a PARTY.BLOCK, DEACTIVATE or key-changing UPDATE that crosses the link
    /// from passing too: the loser answers 412.
    /// </summary>
    private async Task<Result<CompanyInfo>> LinkAsync(CreateCompany command, Guid partyId, long partyVersion, string legalName, string organisationNumber, string? vatNumber, string normalised, DuplicateKeySet keys, ICommandContext context, CancellationToken cancellationToken)
    {
        IUnitOfWork unitOfWork = context.UnitOfWork;

        // The first read (P8-8, P8-10).
        PartyRow? linked = await PartyStore.FindAsync(unitOfWork, partyId, cancellationToken);
        if (linked is null)
        {
            return Error.NotFound(PartyErrors.PartyNotFound, $"Party {partyId} does not exist.");
        }

        if (linked.Version != partyVersion)
        {
            return Error.PreconditionFailed(OrganisationErrors.VersionStale, $"Party {linked.PartyNumber} is at version {linked.Version}, not {partyVersion}.");
        }

        // R-DOC-01 (D-64, P8-10): the conditions of a link, in this order; the party is named by its number, never by its name (P8-16).
        string? notLinkable = linked.PartyType != PartyType.Organisation ? OrganisationErrors.LinkNotOrganisation
            : linked.AnonymisedAt is not null ? OrganisationErrors.LinkAnonymised
            : linked.Status != MasterDataStatus.Active ? OrganisationErrors.LinkNotActive
            : IdentityMismatch(linked, command.CountryCode, normalised) ? OrganisationErrors.LinkIdentityMismatch
            : null;
        if (notLinkable is not null)
        {
            return Error.Rule(OrganisationErrors.RuleGuard, OrganisationErrors.PartyNotLinkable,
                $"Party {linked.PartyNumber} cannot be linked to company {command.Code}: {notLinkable} (D-64).",
                new Dictionary<string, string>(StringComparer.Ordinal) { [OrganisationErrors.LinkReasonDetail] = notLinkable });
        }

        // Lock order class 0 (R-LED-08, P8-8): the party duplicate check lock, before the party's row lock.
        await unitOfWork.LockPartyDuplicateCheckAsync(cancellationToken);

        // Lock class 1 (R-LED-08, R-API-02): the versioned update of the party's name, organisation number as the command writes it,
        // VAT number and keys; it always raises the version. 0 rows means the first read was stale.
        PartyRow partyAfter = linked with { Name = legalName, OrganisationNumber = organisationNumber, VatNumber = vatNumber, Keys = keys, Version = partyVersion + 1 };
        if (await PartyStore.LinkCompanyPartyAsync(unitOfWork, partyAfter, partyVersion, context.Now, context.Principal.UserId, cancellationToken) != 1)
        {
            return Error.PreconditionFailed(OrganisationErrors.VersionStale, $"Party {linked.PartyNumber} changed since version {partyVersion} was read.");
        }

        // R-MD-05: the company keys, then a party keeps to one company (D-64); the unique index ux_company_party stays the backstop.
        if (await CompanyKeyViolationAsync(unitOfWork, command, organisationNumber, normalised, cancellationToken) is { } taken)
        {
            return taken;
        }

        if (await PartyStore.IsCompanyPartyAsync(unitOfWork, linked.Id, cancellationToken))
        {
            return Error.Rule(OrganisationErrors.RuleUnique, OrganisationErrors.PartyAlreadyCompanyParty, $"Party {linked.PartyNumber} is already a company's own party (D-64).");
        }

        // R-MD-01 (D-73, P8-10): every active key of the result, leaving out the linked party, so a party created with an override needs it again here.
        Result<DuplicateCheckOutcome> check = await _check.RunAsync(context, keys, previous: null, exceptPartyId: linked.Id, command, cancellationToken);
        if (check.IsFailure)
        {
            return Result<CompanyInfo>.Failure(check.Errors);
        }

        RoundingMode roundingMode = command.RoundingMode ?? await DefaultRoundingModeAsync(unitOfWork, cancellationToken);

        await _seam.AfterDuplicateChecksAsync(OrganisationAudit.CompanyEntity, command.Code, cancellationToken);

        CompanyInfo company = NewCompany(command, linked.Id, legalName, organisationNumber, vatNumber, roundingMode);
        await OrganisationStore.InsertCompanyAsync(unitOfWork, company, normalised, context.Now, context.Principal.UserId, cancellationToken);

        // R-AUD-01, D-44, D-50: the party's own audit event, with before references for the changed fields (D-66), and PARTY_UPDATED;
        // an override is recorded on the Party entry (P8-15). Then the company's event.
        Dictionary<string, FieldChange> partyChanges = new(OrganisationAudit.PartyChanges(linked, partyAfter), StringComparer.Ordinal);
        check.Value.AddTo(partyChanges);
        context.Audit.Record(OrganisationAudit.PartyEntity, partyAfter.Id, partyChanges);
        context.Audit.Record(OrganisationAudit.CompanyEntity, company.Id, OrganisationAudit.CompanyChanges(null, company));
        context.Outbox.Publish(EventNames.Generated(OrganisationAudit.PartyType, "UPDATE"), EventNames.DefaultSchemaVersion, OrganisationAudit.PartyType, partyAfter.Id, companyId: null, PartyEventPayload.From(partyAfter));
        context.Outbox.Publish(EventNames.Generated(OrganisationAudit.CompanyType, "CREATE"), EventNames.DefaultSchemaVersion, OrganisationAudit.CompanyType, company.Id, company.Id, CompanyEventPayload.From(company));
        return company;
    }

    /// <summary>
    /// The identity condition of a link (P8-10, as amended by P8-18): the same country and the same normalised organisation number. A party
    /// whose normalised organisation number is empty never matches, whatever the command carries.
    /// </summary>
    private static bool IdentityMismatch(PartyRow party, CountryCode country, string normalised)
    {
        string partyNormalised = DuplicateKeys.Normalise(party.OrganisationNumber ?? string.Empty);
        return party.CountryCode != country || partyNormalised.Length == 0 || !string.Equals(partyNormalised, normalised, StringComparison.Ordinal);
    }

    /// <summary>R-MD-05 (D-64): the company code is unique per installation, and two companies never share an organisation number in one country, compared normalised like the duplicate key (RR-130).</summary>
    private static async Task<Error?> CompanyKeyViolationAsync(IUnitOfWork unitOfWork, CreateCompany command, string organisationNumber, string normalised, CancellationToken cancellationToken)
    {
        if (await OrganisationStore.CompanyCodeExistsAsync(unitOfWork, command.Code, cancellationToken))
        {
            return Error.Rule(OrganisationErrors.RuleUnique, OrganisationErrors.CompanyCodeDuplicate, $"Company code {command.Code} already exists.");
        }

        if (await OrganisationStore.OrganisationNumberTakenAsync(unitOfWork, command.CountryCode, normalised, exceptCompanyId: null, cancellationToken))
        {
            return Error.Rule(OrganisationErrors.RuleUnique, OrganisationErrors.OrganisationNumberDuplicate, $"A company of {command.CountryCode} with organisation number {organisationNumber} already exists.");
        }

        return null;
    }

    private static CompanyInfo NewCompany(CreateCompany command, Guid partyId, string legalName, string organisationNumber, string? vatNumber, RoundingMode roundingMode) =>
        new(EntityId.New(), command.Code, partyId, legalName, organisationNumber, vatNumber, command.CountryCode, command.BaseCurrency, command.TimeZone.Trim(),
            command.FiscalYearStartMonth!.Value, command.ChartOfAccountsId, roundingMode, command.TaxRoundingLevel!.Value, CompanyStatus.Active, Version: 1);

    private async Task<RoundingMode> DefaultRoundingModeAsync(IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        // Without a company target a Column-backed definition answers its documented default (Specification, Resolution).
        SettingResolution resolution = await _settings.ResolveAsync(unitOfWork, SettingKeys.CompanyRoundingMode, SettingTarget.Installation, cancellationToken);
        return resolution.Value is { } value && Enum.TryParse(value, out RoundingMode mode)
            ? mode
            : throw new InvalidOperationException($"Setting {SettingKeys.CompanyRoundingMode} has no documented default to apply (P-11).");
    }
}

/// <summary>
/// COMPANY.UPDATE (step 3 brief, item 4; D-65, R-MD-06): the changeable attributes on the current version. The
/// versioned update of the company row is lock class 1, which waits behind a posting's FOR SHARE (class 1b); the
/// R-MD-06 trigger checks run after it in their own statements, so they see a posting that committed meanwhile, and a
/// blocked change is 422 with a code naming the attribute. The code never changes. The company's own party follows
/// the legal name, organisation number, VAT number and country in the same command, with its duplicate keys
/// recomputed (D-73, P8-6), its audit event and PARTY_UPDATED only when one of them changed (D-64); since step 8b by an
/// unconditional update that raises the party's version (P8-11). The VAT rounding level is
/// fixed only from the first posted tax line, which milestone 2 never writes, so no check exists for it yet (D-65).
/// Since step 8c (D-73, P8-8, P8-9): a change of one of those four fields, decided from the first read, takes the class 0 lock
/// of the party duplicate check before the company row; the statement order is otherwise as before, with the R-MD-01 check on
/// the party keys whose value changes, leaving out the company's own party, after the R-MD-06 checks and before the party write.
/// Since step 13, release 13-4 (R-SEC-02, D-78): a change of the time zone, decided from the first read too, takes the access
/// control lock (class 0b) after class 0 and before the company row, and runs the segregation of duties check with the new zone
/// right after the R-MD-06 checks.
/// </summary>
internal sealed class UpdateCompanyHandler : ICommandHandler<UpdateCompany, CompanyInfo>
{
    private readonly ICompanyUpdateSeam _seam;
    private readonly PartyDuplicateCheck _check;
    private readonly ICompanyAccessCheck _access;

    public UpdateCompanyHandler(ICompanyUpdateSeam seam, PartyDuplicateCheck check, ICompanyAccessCheck access)
    {
        _seam = seam;
        _check = check;
        _access = access;
    }

    public async Task<Result<CompanyInfo>> HandleAsync(UpdateCompany command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;

        CompanyInfo? before = await OrganisationStore.FindCompanyAsync(unitOfWork, command.Id, cancellationToken);
        if (before is null)
        {
            return Error.NotFound(OrganisationErrors.CompanyNotFound, $"Company {command.Id} does not exist.");
        }

        if (before.Version != command.ExpectedVersion)
        {
            return Error.PreconditionFailed(OrganisationErrors.VersionStale, $"Company {command.Id} is at version {before.Version}, not {command.ExpectedVersion}.");
        }

        // R-DOC-01 (Specification, Changing master data; P7-14): UPDATE is listed only from Active; an Inactive company is reactivated first.
        if (before.Status != CompanyStatus.Active)
        {
            return Error.Rule(OrganisationErrors.RuleGuard, OrganisationErrors.TransitionNotAllowed, $"COMPANY.UPDATE is not allowed on company {before.Code} in {before.Status}.");
        }

        // R-MD-06: the code is fixed from creation.
        if (command.Code is { } code && code != before.Code)
        {
            return Error.Rule(OrganisationErrors.RuleFixed, OrganisationErrors.CompanyCodeFixed, $"The code of company {before.Code} never changes (R-MD-06).");
        }

        // P8-8, P8-9: whether a key field changes is decided from the first read; the versioned update below answers 412 if that read was stale.
        bool keyFieldChanged = !string.Equals(before.LegalName, command.LegalName.Trim(), StringComparison.Ordinal) || !string.Equals(before.OrganisationNumber, command.OrganisationNumber.Trim(), StringComparison.Ordinal)
            || !string.Equals(before.VatNumber, OrganisationValidation.Trimmed(command.VatNumber), StringComparison.Ordinal) || before.CountryCode != command.CountryCode;
        if (keyFieldChanged)
        {
            // Lock order class 0 (R-LED-08, P8-8): the party duplicate check lock, before the company row (class 1).
            await unitOfWork.LockPartyDuplicateCheckAsync(cancellationToken);
        }

        // R-SEC-02 (release 13-4): decided from the first read in the same way, so a stale read ends in 412 and never in an unchecked change.
        // H1-2 (D-80), D-87: the official spelling of a name stored earlier in another letter case corrects it and is no change of zone.
        bool timeZoneChanged = !string.Equals(before.TimeZone, command.TimeZone.Trim(), StringComparison.OrdinalIgnoreCase);
        if (timeZoneChanged)
        {
            // Lock order class 0b (R-LED-08): the access control lock, after class 0 and before the company row (class 1).
            await unitOfWork.LockAccessControlAsync(cancellationToken);
        }

        if (!await OrganisationStore.CurrencyExistsAsync(unitOfWork, command.BaseCurrency, cancellationToken))
        {
            return Error.Validation(OrganisationErrors.BaseCurrencyUnknown, $"Currency {command.BaseCurrency} is not a currency.", details: OrganisationValidation.Field("baseCurrency"));
        }

        if (await OrganisationStore.FindChartAsync(unitOfWork, command.ChartOfAccountsId, cancellationToken) is null)
        {
            return Error.Validation(OrganisationErrors.ChartUnknown, $"Chart of accounts {command.ChartOfAccountsId} does not exist.", details: OrganisationValidation.Field("chartOfAccountsId"));
        }

        string legalName = command.LegalName.Trim();
        string organisationNumber = command.OrganisationNumber.Trim();
        string? vatNumber = OrganisationValidation.Trimmed(command.VatNumber);
        string normalised = DuplicateKeys.Normalise(organisationNumber);
        CompanyInfo after = before with
        {
            LegalName = legalName,
            OrganisationNumber = organisationNumber,
            VatNumber = vatNumber,
            CountryCode = command.CountryCode,
            BaseCurrency = command.BaseCurrency,
            TimeZone = command.TimeZone.Trim(),
            FiscalYearStartMonth = command.FiscalYearStartMonth!.Value,
            ChartOfAccountsId = command.ChartOfAccountsId,
            RoundingMode = command.RoundingMode!.Value,
            TaxRoundingLevel = command.TaxRoundingLevel!.Value,
            Version = before.Version + 1,
        };

        // R-MD-05, D-64: checked again on change, against every other company of the country.
        bool identityChanged = after.CountryCode != before.CountryCode || !string.Equals(normalised, DuplicateKeys.Normalise(before.OrganisationNumber), StringComparison.Ordinal);
        if (identityChanged && await OrganisationStore.OrganisationNumberTakenAsync(unitOfWork, after.CountryCode, normalised, before.Id, cancellationToken))
        {
            return Error.Rule(OrganisationErrors.RuleUnique, OrganisationErrors.OrganisationNumberDuplicate, $"A company of {after.CountryCode} with organisation number {organisationNumber} already exists.");
        }

        // Lock class 1 (R-LED-08): the versioned update waits behind a posting's FOR SHARE of class 1b (D-65). It keeps the stored
        // chart: since milestone 2 step 5 the posting profile rules reference (company, chart) (D-69), so the chart is written only
        // after the R-MD-06 checks passed, and fk_posting_profile_rule_company_chart never answers in their place.
        if (await OrganisationStore.UpdateCompanyAsync(unitOfWork, after with { ChartOfAccountsId = before.ChartOfAccountsId }, normalised, command.ExpectedVersion, context.Now, context.Principal.UserId, cancellationToken) != 1)
        {
            return Error.PreconditionFailed(OrganisationErrors.VersionStale, $"Company {command.Id} changed since version {command.ExpectedVersion} was read.");
        }

        await _seam.AfterVersionedUpdateAsync(before.Id, cancellationToken);

        // R-MD-06 (D-65): the triggers, read in their own statements after the update returned, so they see a posting that
        // committed while the update waited; a NOT EXISTS inside the UPDATE would run on the snapshot from before the wait.
        List<Error> fixedAttributes = await FixedAttributeViolationsAsync(unitOfWork, before, after, cancellationToken);
        if (fixedAttributes.Count > 0)
        {
            return Result<CompanyInfo>.Failure(fixedAttributes);
        }

        if (timeZoneChanged)
        {
            // R-SEC-02, D-70, R-TIME-01: the row holds the new zone now, and the check reads it there.
            Result access = await _access.CheckAsync(context, before.Id, cancellationToken);
            if (access.IsFailure)
            {
                return Result<CompanyInfo>.Failure(access.Errors);
            }
        }

        // The four before values of the party, read after the company row lock (P8-11): only company commands write them, and those are serialised by the company row.
        PartyRow? partyRead = null;
        DuplicateCheckOutcome outcome = DuplicateCheckOutcome.None;
        if (keyFieldChanged)
        {
            partyRead = await OrganisationStore.FindPartyAsync(unitOfWork, before.PartyId, cancellationToken)
                ?? throw new InvalidOperationException($"Company {before.Id} names party {before.PartyId}, which does not exist (D-64).");

            // R-MD-01 (D-73, P8-9): the party keys whose value changes, leaving out the company's own party, with the same override as PARTY.UPDATE.
            Result<DuplicateCheckOutcome> check = await _check.RunAsync(context, DuplicateKeys.ForParty(after.CountryCode, organisationNumber, vatNumber, legalName), partyRead.Keys, before.PartyId, command, cancellationToken);
            if (check.IsFailure)
            {
                return Result<CompanyInfo>.Failure(check.Errors);
            }

            outcome = check.Value;
        }

        if (after.ChartOfAccountsId != before.ChartOfAccountsId)
        {
            // R-MD-06 passed: the company has no posting profile rule and no posting, so no composite foreign key refers to the old chart.
            await OrganisationStore.SetCompanyChartAsync(unitOfWork, before.Id, after.ChartOfAccountsId, cancellationToken);
        }

        // D-64: the company's own party follows the four fields it shares, in the same command, with its own audit event and event.
        if (partyRead is not null)
        {
            // Lock class 1 continues: the company row, then its party row (Lock order, 1b). Since step 8b the party write is unconditional and
            // raises the version (P8-11): a PARTY.UPDATE of the language or the sole trader flag that crossed it is kept, never a 500. The new
            // version comes from the update itself (RETURNING).
            PartyRow partyAfter = await PartyStore.UpdateCompanyPartyAsync(unitOfWork, before.PartyId, legalName, organisationNumber, vatNumber, after.CountryCode,
                    DuplicateKeys.ForParty(after.CountryCode, organisationNumber, vatNumber, legalName), context.Now, context.Principal.UserId, cancellationToken)
                ?? throw new InvalidOperationException($"Company {before.Id} names party {before.PartyId}, which does not exist (D-64).");

            // R-AUD-01: the before row is the row as the update found it, with the four fields as read; so the entry holds those fields and the version.
            PartyRow partyBefore = partyAfter with
            {
                Name = partyRead.Name,
                OrganisationNumber = partyRead.OrganisationNumber,
                VatNumber = partyRead.VatNumber,
                CountryCode = partyRead.CountryCode,
                Keys = partyRead.Keys,
                Version = partyAfter.Version - 1,
            };
            // P8-15: an override is recorded on the Party entry.
            Dictionary<string, FieldChange> partyChanges = new(OrganisationAudit.PartyChanges(partyBefore, partyAfter), StringComparer.Ordinal);
            outcome.AddTo(partyChanges);
            context.Audit.Record(OrganisationAudit.PartyEntity, partyAfter.Id, partyChanges);
            context.Outbox.Publish(EventNames.Generated(OrganisationAudit.PartyType, "UPDATE"), EventNames.DefaultSchemaVersion, OrganisationAudit.PartyType, partyAfter.Id, companyId: null, PartyEventPayload.From(partyAfter));
        }

        context.Audit.Record(OrganisationAudit.CompanyEntity, after.Id, OrganisationAudit.CompanyChanges(before, after));
        // D-66, P8-5: an explicit payload without the legal name, organisation number and VAT number.
        context.Outbox.Publish(EventNames.Generated(OrganisationAudit.CompanyType, "UPDATE"), EventNames.DefaultSchemaVersion, OrganisationAudit.CompanyType, after.Id, after.Id, CompanyEventPayload.From(after));
        return after;
    }

    /// <summary>The R-MD-06 checks of the Specification's Fixed attributes table, one error per blocked attribute (D-65).</summary>
    private static async Task<List<Error>> FixedAttributeViolationsAsync(IUnitOfWork unitOfWork, CompanyInfo before, CompanyInfo after, CancellationToken cancellationToken)
    {
        List<(string Code, string Attribute, bool Changed)> postingFixed =
        [
            (OrganisationErrors.CompanyBaseCurrencyFixed, "base currency", before.BaseCurrency != after.BaseCurrency),
            // H1-2 (D-80), D-87: without regard to letter case, so a name stored in another case can be corrected after the first posting.
            (OrganisationErrors.CompanyTimeZoneFixed, "time zone", !string.Equals(before.TimeZone, after.TimeZone, StringComparison.OrdinalIgnoreCase)),
            (OrganisationErrors.CompanyCountryCodeFixed, "country", before.CountryCode != after.CountryCode),
            // RR-130: compared in normalised form, as the duplicate key is, so a reformatted number is no change.
            (OrganisationErrors.CompanyOrganisationNumberFixed, "organisation number", !string.Equals(DuplicateKeys.Normalise(before.OrganisationNumber), DuplicateKeys.Normalise(after.OrganisationNumber), StringComparison.Ordinal)),
            (OrganisationErrors.CompanyRoundingModeFixed, "rounding mode", before.RoundingMode != after.RoundingMode),
        ];
        bool chartChanged = before.ChartOfAccountsId != after.ChartOfAccountsId;
        bool monthChanged = before.FiscalYearStartMonth != after.FiscalYearStartMonth;

        List<Error> errors = [];
        bool? hasPostings = null;
        if (postingFixed.Any(attribute => attribute.Changed) || chartChanged)
        {
            hasPostings = await OrganisationStore.CompanyHasPostingsAsync(unitOfWork, before.Id, cancellationToken);
        }

        foreach ((string code, string attribute, bool changed) in postingFixed)
        {
            if (changed && hasPostings == true)
            {
                errors.Add(Error.Rule(OrganisationErrors.RuleFixed, code, $"The {attribute} of company {before.Code} is fixed since its first posting (R-MD-06, D-65)."));
            }
        }

        if (chartChanged && (hasPostings == true || await OrganisationStore.CompanyHasPostingProfileRulesAsync(unitOfWork, before.Id, cancellationToken)))
        {
            errors.Add(Error.Rule(OrganisationErrors.RuleFixed, OrganisationErrors.CompanyChartOfAccountsFixed, $"The chart of accounts of company {before.Code} is fixed since its first posting profile rule or posting (R-MD-06, D-65)."));
        }

        if (monthChanged && await OrganisationStore.CompanyHasFiscalYearsAsync(unitOfWork, before.Id, cancellationToken))
        {
            errors.Add(Error.Rule(OrganisationErrors.RuleFixed, OrganisationErrors.CompanyFiscalYearStartMonthFixed, $"The fiscal year start month of company {before.Code} is fixed since its first fiscal year (R-MD-06, D-65)."));
        }

        return errors;
    }
}

/// <summary>The scope of COMPANY.UPDATE: the company it names, once loaded (Build Brief, Authorisation); a missing company is 404.</summary>
internal sealed class UpdateCompanyScopeResolver : IScopeResolver<UpdateCompany>
{
    public async Task<Result<RequestScope>> ResolveAsync(UpdateCompany request, IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        CompanyInfo? company = await OrganisationStore.FindCompanyAsync(unitOfWork, request.Id, cancellationToken);
        return company is null ? Error.NotFound(OrganisationErrors.CompanyNotFound, $"Company {request.Id} does not exist.") : RequestScope.ForCompany(company.Id);
    }
}

/// <summary>Shape checks of COMPANY.CREATE before the transaction (RR-51); a value that breaks a rule is the handler's 422.</summary>
internal sealed class CreateCompanyValidator : ICommandValidator<CreateCompany>
{
    public IEnumerable<Error> Validate(CreateCompany command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (OrganisationValidation.RequiredCode(command.Code, "code", "A company") is { } code)
        {
            yield return code;
        }

        foreach (Error error in CompanyValidation.Shared(command.LegalName, command.OrganisationNumber, command.VatNumber, command.CountryCode, command.BaseCurrency, command.TimeZone, command.FiscalYearStartMonth, command.ChartOfAccountsId, command.TaxRoundingLevel))
        {
            yield return error;
        }

        // P8-10: a link names the party and the version it was read at; a version without a party has nothing to link.
        if (command.PartyId is not null && command.PartyVersion is null)
        {
            yield return Error.Validation("party_version_required", "A link to an existing party names the party's version (partyVersion).", details: OrganisationValidation.Field("partyVersion"));
        }
        else if (command.PartyId is null && command.PartyVersion is not null)
        {
            yield return Error.Validation("party_version_without_party", "partyVersion is given without partyId.", details: OrganisationValidation.Field("partyVersion"));
        }

        // P8-15: the override fields' shape checks, as on the party commands.
        foreach (Error error in DuplicateOverrideValidation.Validate(command))
        {
            yield return error;
        }
    }
}

internal sealed class UpdateCompanyValidator : ICommandValidator<UpdateCompany>
{
    public IEnumerable<Error> Validate(UpdateCompany command)
    {
        ArgumentNullException.ThrowIfNull(command);
        foreach (Error error in CompanyValidation.Shared(command.LegalName, command.OrganisationNumber, command.VatNumber, command.CountryCode, command.BaseCurrency, command.TimeZone, command.FiscalYearStartMonth, command.ChartOfAccountsId, command.TaxRoundingLevel))
        {
            yield return error;
        }

        if (command.RoundingMode is null)
        {
            yield return Error.Validation("rounding_mode_required", "The update names the rounding mode.", details: OrganisationValidation.Field("roundingMode"));
        }

        // P8-15: the override fields' shape checks, as on the party commands.
        foreach (Error error in DuplicateOverrideValidation.Validate(command))
        {
            yield return error;
        }
    }
}

internal static class CompanyValidation
{
    public static IEnumerable<Error> Shared(string? legalName, string? organisationNumber, string? vatNumber, CountryCode country, CurrencyCode currency, string? timeZone, int? month, Guid chartId, TaxRoundingLevel? taxRoundingLevel)
    {
        foreach (Error error in OrganisationValidation.Name(legalName, "legal_name", "The legal name")
            .Concat(OrganisationValidation.Name(organisationNumber, "organisation_number", "The organisation number", maxLength: OrganisationValidation.NumberMaxLength))
            .Concat(OrganisationValidation.Name(vatNumber, "vat_number", "The VAT number", required: false, maxLength: OrganisationValidation.NumberMaxLength))
            .Concat(OrganisationValidation.TimeZone(timeZone, "time_zone", required: true)))
        {
            yield return error;
        }

        // P8-18 (amends P8-10): an organisation number without any letter or digit normalises to the empty string, which would match a party
        // without a number at a link and give the company no R-MD-05 key; it is refused with the other shape checks.
        if (!string.IsNullOrWhiteSpace(organisationNumber) && DuplicateKeys.Normalise(organisationNumber).Length == 0)
        {
            yield return Error.Validation(OrganisationErrors.OrganisationNumberInvalid, "The organisation number holds no letter or digit.", details: OrganisationValidation.Field("organisationNumber"));
        }

        if (country.Value is null)
        {
            yield return Error.Validation("country_code_required", "A country code is required.", details: OrganisationValidation.Field("countryCode"));
        }

        if (currency.Value is null)
        {
            yield return Error.Validation("base_currency_required", "A base currency is required.", details: OrganisationValidation.Field("baseCurrency"));
        }

        if (OrganisationValidation.Month(month) is { } monthError)
        {
            yield return monthError;
        }

        if (OrganisationValidation.RequiredId(chartId, "chart_of_accounts", "A chart of accounts") is { } chart)
        {
            yield return chart;
        }

        // D-65: the VAT rounding level is stated explicitly while D-10 is open, since there is no default to apply.
        if (taxRoundingLevel is null)
        {
            yield return Error.Validation("tax_rounding_level_required", "The VAT rounding level (Line or Document) is required while D-10 is open.", details: OrganisationValidation.Field("taxRoundingLevel"));
        }
    }
}
