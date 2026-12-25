using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Messaging;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Posting;

/// <summary>The codes, names and audit fields shared by the posting profile rule commands (milestone 2 step 5, D-71).</summary>
internal static class PostingRules
{
    public const string AggregateType = "POSTING_PROFILE_RULE";
    public const string Entity = "PostingProfileRule";
    public const string NotFound = "posting_rule_not_found";
    public const string VersionStale = "version_stale";
    public const string Overlap = "posting_rule_overlap";
    public const string UsedAfterDate = "posting_rule_used_after_date";
    public const string DateOutOfRange = "posting_rule_date_out_of_range";
    public const string FieldFixed = "posting_rule_field_fixed";
    public const string OverlapConstraint = "ex_posting_profile_rule_no_overlap";

    public static Dictionary<string, string> Field(string name) => new(StringComparer.Ordinal) { ["field"] = name };

    /// <summary>The changed fields of a rule's audit event (R-AUD-01): every field from its value before (nothing on create) to its value after.</summary>
    public static IReadOnlyDictionary<string, FieldChange> Changes(PostingProfileRuleView? before, PostingProfileRuleView after)
    {
        Dictionary<string, FieldChange> changes = new(StringComparer.Ordinal);
        Add("companyId", before?.CompanyId.ToString(), after.CompanyId.ToString());
        Add("accountRole", before?.AccountRole, after.AccountRole);
        Add("itemPostingGroup", before?.ItemPostingGroup?.Value, after.ItemPostingGroup?.Value);
        Add("partyPostingGroup", before?.PartyPostingGroup?.ToString(), after.PartyPostingGroup?.ToString());
        Add("shipToScope", before?.ShipToScope?.ToString(), after.ShipToScope?.ToString());
        Add("taxCodeId", before?.TaxCodeId?.ToString(), after.TaxCodeId?.ToString());
        Add("reasonCode", before?.ReasonCode?.ToString(), after.ReasonCode?.ToString());
        Add("accountId", before?.AccountId.ToString(), after.AccountId.ToString());
        Add("chartId", before?.ChartId.ToString(), after.ChartId.ToString());
        Add("validFrom", before?.ValidFrom.ToString(), after.ValidFrom.ToString());
        Add("validTo", before?.ValidTo?.ToString(), after.ValidTo?.ToString());
        return changes;

        void Add(string name, string? from, string? to)
        {
            if (before is null || !string.Equals(from, to, StringComparison.Ordinal))
            {
                changes[name] = new FieldChange(from, to);
            }
        }
    }

    /// <summary>
    /// Loads the rule for UPDATE or END, checks its version (R-API-02) and takes lock class 1 (R-LED-08, D-71): the versioned
    /// update of the rule row, then lock class 1b: the company row FOR UPDATE, so postings of the company in flight have
    /// committed and later ones wait (P5-19).
    /// </summary>
    public static async Task<Result<(PostingProfileRuleView Rule, LockedCompany Company)>> LockAsync(Guid id, long expectedVersion, ICommandContext context, CancellationToken cancellationToken)
    {
        IUnitOfWork unitOfWork = context.UnitOfWork;
        PostingProfileRuleView? rule = await PostingProfileRuleStore.FindAsync(unitOfWork, id, cancellationToken);
        if (rule is null)
        {
            return Error.NotFound(NotFound, $"Posting profile rule {id} does not exist.");
        }

        if (rule.Version != expectedVersion)
        {
            return Error.PreconditionFailed(VersionStale, $"Posting profile rule {id} is at version {rule.Version}, not {expectedVersion}.");
        }

        // Lock class 1 (R-LED-08): a plain UPDATE of the version, never SELECT ... FOR UPDATE, so a posting's foreign key check passes it (D-71).
        if (await PostingProfileRuleStore.LockVersionAsync(unitOfWork, id, rule.Version + 1, expectedVersion, context.Now, context.Principal.UserId, cancellationToken) != 1)
        {
            return Error.PreconditionFailed(VersionStale, $"Posting profile rule {id} changed since version {expectedVersion} was read.");
        }

        // Lock class 1b (R-LED-08, D-71, P5-19): the company row FOR UPDATE, after the rule row.
        LockedCompany company = await PostingProfileRuleStore.LockCompanyForUpdateAsync(unitOfWork, rule.CompanyId, cancellationToken)
            ?? throw new InvalidOperationException($"Company {rule.CompanyId} of rule {id} has no row (fk_posting_profile_rule_company).");
        return (rule with { Version = rule.Version + 1 }, company);
    }

    /// <summary>
    /// R-MD-02 (P5-8): a new end or change date D must lie after the latest posting date of every journal line that references
    /// the rule, so no posted line is left outside its rule's validity. Read in its own statement after the company row lock.
    /// </summary>
    public static async Task<Error?> UsedAfterAsync(IUnitOfWork unitOfWork, PostingProfileRuleView rule, BusinessDate date, string field, CancellationToken cancellationToken)
    {
        BusinessDate? latest = await PostingProfileRuleStore.LatestPostingDateAsync(unitOfWork, [rule.Id], cancellationToken);
        return latest is { } posted && date <= posted
            ? Error.Rule("R-MD-02", UsedAfterDate, $"Rule {rule.Id} is recorded on journal lines posted up to {posted}; {field} {date} must lie after that date (D-71).", Field(field))
            : null;
    }

    /// <summary>R-MD-02 (P5-8): a change or end date lies after valid_from and before the current valid_to when there is one.</summary>
    public static Error? OutOfRange(PostingProfileRuleView rule, BusinessDate date, string field) =>
        date <= rule.ValidFrom || (rule.ValidTo is { } to && date >= to)
            ? Error.Rule("R-MD-02", DateOutOfRange, $"{field} {date} must lie after valid_from {rule.ValidFrom}" + (rule.ValidTo is { } end ? $" and before valid_to {end}" : string.Empty) + "; a rule is extended by creating a new one (D-71).", Field(field))
            : null;
}

/// <summary>
/// POSTING_PROFILE_RULE.CREATE (milestone 2 step 5 brief, item 5; P5-8, P5-9, P5-10, P5-18, P5-19; D-71): lock class 1b, the
/// company row FOR UPDATE, then the references (400, all together), then the account FOR SHARE (D-69), then the rule checks
/// (422, all together): R-PP-07, R-PP-04, R-PP-06 and R-MD-02 (overlap, and a valid_from after the latest posting date of
/// every journal line whose recorded rule the new rule would beat). An overlap that only the exclusion constraint finds is
/// mapped to the same R-MD-02 rejection (23P01). One audit event and one POSTING_PROFILE_RULE_CREATED event.
/// </summary>
internal sealed class CreatePostingProfileRuleHandler : ICommandHandler<CreatePostingProfileRule, PostingProfileRuleView>
{
    private readonly IPostingProfileRuleSeam _seam;

    public CreatePostingProfileRuleHandler(IPostingProfileRuleSeam seam)
    {
        _seam = seam;
    }

    public async Task<Result<PostingProfileRuleView>> HandleAsync(CreatePostingProfileRule command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;
        AccountRoleDefinition role = AccountRoles.Get(command.AccountRole);
        BusinessDate validFrom = command.ValidFrom!.Value;

        // Lock class 1b (R-LED-08, D-71, P5-19): the company row FOR UPDATE before anything of the profile is read.
        LockedCompany? company = await PostingProfileRuleStore.LockCompanyForUpdateAsync(unitOfWork, command.CompanyId, cancellationToken);
        List<Error> invalid = [];
        if (company is null)
        {
            invalid.Add(Error.Validation("company_unknown", $"Company {command.CompanyId} does not exist.", details: PostingRules.Field("companyId")));
        }

        if (command.ItemPostingGroup is { } group && !await PostingProfileRuleStore.ItemPostingGroupExistsAsync(unitOfWork, group, cancellationToken))
        {
            // As on ITEM.CREATE: a reference not found is invalid input.
            invalid.Add(Error.Validation("item_posting_group_unknown", $"Item posting group {group} does not exist.", details: PostingRules.Field("itemPostingGroup")));
        }

        // D-69: the account FOR SHARE after the company row; status, control flag and chart come from this locked read.
        LockedAccount? account = await PostingProfileRuleStore.LockAccountAsync(unitOfWork, command.AccountId, cancellationToken);
        if (account is null)
        {
            invalid.Add(Error.Validation("account_unknown", $"Account {command.AccountId} does not exist.", details: PostingRules.Field("accountId")));
        }

        if (invalid.Count > 0)
        {
            return Result<PostingProfileRuleView>.Failure(invalid);
        }

        await _seam.AfterLocksAsync("CREATE", command.CompanyId, cancellationToken);
        List<Error> errors = [.. PostingProfileValidator.CheckRule(role, command.ToKeys(), account!.ChartId, account.AccountNumber, account.Status, account.IsControl, company!.ChartId)];

        // R-MD-02: no two rules with the same role and keys overlap in time.
        IReadOnlyList<Guid> overlapping = await PostingProfileRuleStore.OverlappingAsync(unitOfWork, command.CompanyId, role.Code, command.ToKeys(), validFrom, command.ValidTo, cancellationToken);
        if (overlapping.Count > 0)
        {
            errors.Add(Error.Rule("R-MD-02", PostingRules.Overlap, $"Rule {string.Join(", ", overlapping)} has the same role and keys and overlaps {validFrom}" + (command.ValidTo is { } to ? $" to {to}." : " onwards.")));
        }

        // R-MD-02 (P5-18, D-71): a rule that would now win lines already posted must start after the latest of them; the company
        // row lock makes this read final, because no posting of the company can commit until this command does.
        IReadOnlyList<PostingRuleCandidate> rules = await PostingProfileStore.RulesAsync(unitOfWork, command.CompanyId, role.Code, cancellationToken);
        List<Guid> beaten = [.. rules.Where(rule => AccountResolver.WouldBeat(role, command.ToKeys(), rule.Keys)).Select(rule => rule.Id)];
        if (await PostingProfileRuleStore.LatestPostingDateAsync(unitOfWork, beaten, cancellationToken) is { } posted && validFrom <= posted)
        {
            errors.Add(Error.Rule("R-MD-02", PostingRules.UsedAfterDate, $"The new rule would win journal lines posted up to {posted} under a less specific rule; valid_from {validFrom} must lie after that date, so posted history stays as it was posted (D-71).", PostingRules.Field("validFrom")));
        }

        if (errors.Count > 0)
        {
            return Result<PostingProfileRuleView>.Failure(errors);
        }

        PostingProfileRuleView created = new(EntityId.New(), command.CompanyId, role.Code, command.ItemPostingGroup, command.PartyPostingGroup, command.ShipToScope, command.TaxCodeId, command.ReasonCode,
            account.Id, company.ChartId, validFrom, command.ValidTo, Version: 1);
        await PostingProfileRuleStore.InsertAsync(unitOfWork, created, context.Now, context.Principal.UserId, cancellationToken);
        context.Audit.Record(PostingRules.Entity, created.Id, PostingRules.Changes(null, created));
        context.Outbox.Publish(EventNames.Generated(PostingRules.AggregateType, "CREATE"), EventNames.DefaultSchemaVersion, PostingRules.AggregateType, created.Id, created.CompanyId, created);
        return created;
    }
}

/// <summary>The POSTING_PROFILE_RULE_UPDATED payload: the row with the rule it was split from or into (P5-15).</summary>
internal sealed record PostingProfileRuleUpdatedPayload(PostingProfileRuleView Rule, Guid? PredecessorId, Guid? SuccessorId);

/// <summary>
/// POSTING_PROFILE_RULE.UPDATE (step 5 brief, item 5; P5-8, D-71): lock class 1 (the rule row's versioned update), lock class
/// 1b (the company row FOR UPDATE), then the referencing journal lines, then the new account FOR SHARE (D-69). An unreferenced
/// rule whose valid_from is D changes its account in place (one row, one event); otherwise D lies after valid_from, before the
/// current valid_to and after every referencing line's posting date (R-MD-02), the rule is shortened to end at D and then its
/// successor is inserted with the same role, keys and end, which fits the immediate exclusion constraint. The new account
/// passes R-PP-07 and R-PP-04. Both rows get POSTING_PROFILE_RULE_UPDATED with payloads that link them.
/// </summary>
internal sealed class UpdatePostingProfileRuleHandler : ICommandHandler<UpdatePostingProfileRule, PostingProfileRuleChange>
{
    private readonly IPostingProfileRuleSeam _seam;

    public UpdatePostingProfileRuleHandler(IPostingProfileRuleSeam seam)
    {
        _seam = seam;
    }

    public async Task<Result<PostingProfileRuleChange>> HandleAsync(UpdatePostingProfileRule command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;
        BusinessDate from = command.EffectiveFrom!.Value;

        Result<(PostingProfileRuleView Rule, LockedCompany Company)> locked = await PostingRules.LockAsync(command.Id, command.ExpectedVersion, context, cancellationToken);
        if (locked.IsFailure)
        {
            return Result<PostingProfileRuleChange>.Failure(locked.Errors);
        }

        (PostingProfileRuleView before, LockedCompany company) = locked.Value;
        AccountRoleDefinition role = AccountRoles.Get(before.AccountRole);

        // P5-8: the in-place exception, only for a rule no journal line references and only at its valid_from; read after the locks.
        bool inPlace = from == before.ValidFrom && !await PostingProfileRuleStore.IsReferencedAsync(unitOfWork, before.Id, cancellationToken);
        List<Error> errors = [];
        if (!inPlace)
        {
            if (PostingRules.OutOfRange(before, from, "effectiveFrom") is { } range)
            {
                errors.Add(range);
            }
            else if (await PostingRules.UsedAfterAsync(unitOfWork, before, from, "effectiveFrom", cancellationToken) is { } used)
            {
                errors.Add(used);
            }
        }

        // D-69: the new account FOR SHARE after the rule row and the company row.
        LockedAccount? account = await PostingProfileRuleStore.LockAccountAsync(unitOfWork, command.AccountId, cancellationToken);
        if (account is null)
        {
            return Error.Validation("account_unknown", $"Account {command.AccountId} does not exist.", details: PostingRules.Field("accountId"));
        }

        await _seam.AfterLocksAsync("UPDATE", before.CompanyId, cancellationToken);
        errors.AddRange(PostingProfileValidator.CheckAccount(role, account.ChartId, account.AccountNumber, account.Status, account.IsControl, company.ChartId));
        if (errors.Count > 0)
        {
            return Result<PostingProfileRuleChange>.Failure(errors);
        }

        if (inPlace)
        {
            await PostingProfileRuleStore.SetAccountAsync(unitOfWork, before.Id, account.Id, cancellationToken);
            PostingProfileRuleView changed = before with { AccountId = account.Id };
            context.Audit.Record(PostingRules.Entity, changed.Id, PostingRules.Changes(before, changed));
            context.Outbox.Publish(EventNames.Generated(PostingRules.AggregateType, "UPDATE"), EventNames.DefaultSchemaVersion, PostingRules.AggregateType, changed.Id, changed.CompanyId, new PostingProfileRuleUpdatedPayload(changed, null, null));
            return new PostingProfileRuleChange(changed, Predecessor: null);
        }

        // Shorten first, then insert the successor, so the immediate exclusion constraint never sees two rules on one date (R-MD-02).
        await PostingProfileRuleStore.SetValidToAsync(unitOfWork, before.Id, from, cancellationToken);
        PostingProfileRuleView predecessor = before with { ValidTo = from };
        PostingProfileRuleView successor = before with { Id = EntityId.New(), AccountId = account.Id, ValidFrom = from, ValidTo = before.ValidTo, Version = 1 };
        await PostingProfileRuleStore.InsertAsync(unitOfWork, successor, context.Now, context.Principal.UserId, cancellationToken);

        string eventName = EventNames.Generated(PostingRules.AggregateType, "UPDATE");
        context.Audit.Record(PostingRules.Entity, predecessor.Id, PostingRules.Changes(before, predecessor));
        context.Audit.Record(PostingRules.Entity, successor.Id, PostingRules.Changes(null, successor));
        context.Outbox.Publish(eventName, EventNames.DefaultSchemaVersion, PostingRules.AggregateType, predecessor.Id, predecessor.CompanyId, new PostingProfileRuleUpdatedPayload(predecessor, null, successor.Id));
        context.Outbox.Publish(eventName, EventNames.DefaultSchemaVersion, PostingRules.AggregateType, successor.Id, successor.CompanyId, new PostingProfileRuleUpdatedPayload(successor, predecessor.Id, null));
        return new PostingProfileRuleChange(successor, predecessor);
    }
}

/// <summary>
/// POSTING_PROFILE_RULE.END (step 5 brief, item 5; P5-6, P5-8, D-71): lock class 1 (the rule row's versioned update), lock
/// class 1b (the company row FOR UPDATE), then the referencing journal lines and the R-MD-02 date checks, then the R-PP-05
/// completeness check with the end applied when the rule's role is counted. One audit event and POSTING_PROFILE_RULE_ENDED.
/// </summary>
internal sealed class EndPostingProfileRuleHandler : ICommandHandler<EndPostingProfileRule, PostingProfileRuleView>
{
    private readonly IPostingProfileCompleteness _completeness;
    private readonly IPostingProfileRuleSeam _seam;

    public EndPostingProfileRuleHandler(IPostingProfileCompleteness completeness, IPostingProfileRuleSeam seam)
    {
        _completeness = completeness;
        _seam = seam;
    }

    public async Task<Result<PostingProfileRuleView>> HandleAsync(EndPostingProfileRule command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;
        BusinessDate validTo = command.ValidTo!.Value;

        Result<(PostingProfileRuleView Rule, LockedCompany Company)> locked = await PostingRules.LockAsync(command.Id, command.ExpectedVersion, context, cancellationToken);
        if (locked.IsFailure)
        {
            return Result<PostingProfileRuleView>.Failure(locked.Errors);
        }

        PostingProfileRuleView before = locked.Value.Rule;
        await _seam.AfterLocksAsync("END", before.CompanyId, cancellationToken);

        // R-MD-02 (P5-8): END sets or shortens valid_to, never extends or clears it, and keeps every referencing line inside the rule.
        if (PostingRules.OutOfRange(before, validTo, "validTo") is { } range)
        {
            return range;
        }

        if (await PostingRules.UsedAfterAsync(unitOfWork, before, validTo, "validTo", cancellationToken) is { } used)
        {
            return used;
        }

        // R-PP-05 (D-71, P5-6): rejected when the profile would become incomplete; a rule whose role is not counted runs no check.
        IReadOnlyList<PostingProfileGap> gaps = await _completeness.FindGapsAsync(unitOfWork, before.CompanyId, new PendingRuleEnd(before.Id, validTo), cancellationToken);
        if (gaps.Count > 0)
        {
            return PostingProfileIncomplete.For(gaps, $"Ending rule {before.Id} at {validTo}");
        }

        await PostingProfileRuleStore.SetValidToAsync(unitOfWork, before.Id, validTo, cancellationToken);
        PostingProfileRuleView ended = before with { ValidTo = validTo };
        context.Audit.Record(PostingRules.Entity, ended.Id, PostingRules.Changes(before, ended));
        context.Outbox.Publish(EventNames.Generated(PostingRules.AggregateType, "END"), EventNames.DefaultSchemaVersion, PostingRules.AggregateType, ended.Id, ended.CompanyId, ended);
        return ended;
    }
}

/// <summary>
/// Shape checks of the rule commands before the transaction (RR-51): never stored. CREATE: a company, a role that is a rule
/// role (BANK maps through its bank account, 400 account_role_not_rule_mapped), an account, a valid_from, and a valid_to
/// after it when given. UPDATE and END: none of the fixed fields (role, keys, valid_from; and UPDATE keeps the end), 400
/// posting_rule_field_fixed naming them.
/// </summary>
internal sealed class CreatePostingProfileRuleValidator : ICommandValidator<CreatePostingProfileRule>
{
    public IEnumerable<Error> Validate(CreatePostingProfileRule command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.CompanyId == Guid.Empty)
        {
            yield return Error.Validation("company_required", "A rule is created in a company.", details: PostingRules.Field("companyId"));
        }

        if (string.IsNullOrWhiteSpace(command.AccountRole))
        {
            yield return Error.Validation("account_role_required", "A rule names its account role.", details: PostingRules.Field("accountRole"));
        }
        else if (!AccountRoles.Contains(command.AccountRole))
        {
            yield return Error.Validation("account_role_unknown", $"{command.AccountRole} is not an account role.", details: PostingRules.Field("accountRole"));
        }
        else if (string.Equals(command.AccountRole, AccountRoles.Bank, StringComparison.Ordinal))
        {
            // Specification, Posting profile commands: BANK resolves through the bank account, not a rule (invalid input, no ruleId).
            yield return Error.Validation("account_role_not_rule_mapped", "BANK is not mapped by a posting profile rule; it resolves through the bank account.", details: PostingRules.Field("accountRole"));
        }

        if (command.AccountId == Guid.Empty)
        {
            yield return Error.Validation("account_required", "A rule names its account.", details: PostingRules.Field("accountId"));
        }

        foreach (Error error in BusinessDateRange.Check(("validFrom", command.ValidFrom), ("validTo", command.ValidTo)))
        {
            yield return error;
        }

        if (command.ValidFrom is null)
        {
            yield return Error.Validation("valid_from_required", "A rule has a valid_from date.", details: PostingRules.Field("validFrom"));
        }
        else if (command.ValidTo is { } to && to <= command.ValidFrom.Value)
        {
            yield return Error.Validation("valid_to_not_after_valid_from", "valid_to is exclusive and lies after valid_from.", details: PostingRules.Field("validTo"));
        }
    }
}

internal sealed class UpdatePostingProfileRuleValidator : ICommandValidator<UpdatePostingProfileRule>
{
    public IEnumerable<Error> Validate(UpdatePostingProfileRule command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (FixedFields.Error(command.AccountRole, command.ItemPostingGroup, command.PartyPostingGroup, command.ShipToScope, command.TaxCodeId, command.ReasonCode, command.ValidFrom, command.ValidTo) is { } fixedError)
        {
            yield return fixedError;
        }

        if (command.AccountId == Guid.Empty)
        {
            yield return Error.Validation("account_required", "The update names the new account.", details: PostingRules.Field("accountId"));
        }

        // A valid_from or valid_to given here is refused as a fixed field, whatever its date.
        foreach (Error error in BusinessDateRange.Check(("effectiveFrom", command.EffectiveFrom)))
        {
            yield return error;
        }

        if (command.EffectiveFrom is null)
        {
            yield return Error.Validation("effective_from_required", "The update names the date the new account applies from.", details: PostingRules.Field("effectiveFrom"));
        }
    }
}

internal sealed class EndPostingProfileRuleValidator : ICommandValidator<EndPostingProfileRule>
{
    public IEnumerable<Error> Validate(EndPostingProfileRule command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (FixedFields.Error(command.AccountRole, command.ItemPostingGroup, command.PartyPostingGroup, command.ShipToScope, command.TaxCodeId, command.ReasonCode, command.ValidFrom, validTo: null) is { } fixedError)
        {
            yield return fixedError;
        }

        foreach (Error error in BusinessDateRange.Check(("validTo", command.ValidTo)))
        {
            yield return error;
        }

        if (command.ValidTo is null)
        {
            yield return Error.Validation("valid_to_required", "END names the new valid_to.", details: PostingRules.Field("validTo"));
        }
    }
}

/// <summary>P5-8: a rule's role, keys and valid_from never change; a request carrying any of them is invalid input, naming them.</summary>
internal static class FixedFields
{
    public static Error? Error(string? role, Code? group, PartyPostingGroup? party, ShipToScope? scope, Guid? tax, ReasonCode? reason, BusinessDate? validFrom, BusinessDate? validTo)
    {
        List<string> named = [];
        Add(role is not null, "accountRole");
        Add(group is not null, "itemPostingGroup");
        Add(party is not null, "partyPostingGroup");
        Add(scope is not null, "shipToScope");
        Add(tax is not null, "taxCodeId");
        Add(reason is not null, "reasonCode");
        Add(validFrom is not null, "validFrom");
        Add(validTo is not null, "validTo");
        return named.Count == 0
            ? null
            : Primitives.Error.Validation(PostingRules.FieldFixed, $"A rule's role, keys and valid_from never change; the request carries {string.Join(", ", named)} (D-71).", details: PostingRules.Field(string.Join(",", named)));

        void Add(bool present, string name)
        {
            if (present)
            {
                named.Add(name);
            }
        }
    }
}

/// <summary>The scope of a command or read on an existing rule: the rule's company (Build Brief, Authorisation); a missing rule is 404.</summary>
internal sealed class PostingProfileRuleScopeResolver :
    IScopeResolver<UpdatePostingProfileRule>,
    IScopeResolver<EndPostingProfileRule>,
    IScopeResolver<GetPostingProfileRule>
{
    public Task<Result<RequestScope>> ResolveAsync(UpdatePostingProfileRule request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) => ResolveAsync(NotNull(request).Id, unitOfWork, cancellationToken);

    public Task<Result<RequestScope>> ResolveAsync(EndPostingProfileRule request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) => ResolveAsync(NotNull(request).Id, unitOfWork, cancellationToken);

    public Task<Result<RequestScope>> ResolveAsync(GetPostingProfileRule request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) => ResolveAsync(NotNull(request).Id, unitOfWork, cancellationToken);

    private static T NotNull<T>(T request)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(request);
        return request;
    }

    private static async Task<Result<RequestScope>> ResolveAsync(Guid id, IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        PostingProfileRuleView? rule = await PostingProfileRuleStore.FindAsync(unitOfWork, id, cancellationToken);
        return rule is null ? Error.NotFound(PostingRules.NotFound, $"Posting profile rule {id} does not exist.") : RequestScope.ForCompany(rule.CompanyId);
    }
}

/// <summary>GET one rule (POSTING_PROFILE_RULE.READ): 404 when it does not exist.</summary>
internal sealed class GetPostingProfileRuleHandler : IQueryHandler<GetPostingProfileRule, PostingProfileRuleView>
{
    public async Task<Result<PostingProfileRuleView>> HandleAsync(GetPostingProfileRule query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        PostingProfileRuleView? rule = await PostingProfileRuleStore.FindAsync(context.UnitOfWork, query.Id, cancellationToken);
        return rule is null ? Error.NotFound(PostingRules.NotFound, $"Posting profile rule {query.Id} does not exist.") : rule;
    }
}

/// <summary>GET a company's rules (POSTING_PROFILE_RULE.READ), optionally by role and date, at most OrganisationRoutes.ListLimit rows.</summary>
internal sealed class ListPostingProfileRulesHandler : IQueryHandler<ListPostingProfileRules, IReadOnlyList<PostingProfileRuleView>>
{
    public async Task<Result<IReadOnlyList<PostingProfileRuleView>>> HandleAsync(ListPostingProfileRules query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        return Result<IReadOnlyList<PostingProfileRuleView>>.Success(
            await PostingProfileRuleStore.ListAsync(context.UnitOfWork, query.CompanyId, query.AccountRole, query.Date, OrganisationRoutes.ListLimit, cancellationToken));
    }
}
