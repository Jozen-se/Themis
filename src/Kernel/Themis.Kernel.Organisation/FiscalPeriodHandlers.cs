using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Messaging;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Contracts.Settings;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Organisation;

/// <summary>The registrations of the fiscal period commands (milestone 2 step 6 brief, Build item 5; P6-1, P6-9, P6-10, P6-13).</summary>
internal static class FiscalPeriodCommandServices
{
    public static IServiceCollection AddFiscalPeriodCommands(this IServiceCollection services)
    {
        services.AddScoped<ICommandHandler<SoftCloseFiscalPeriod, FiscalPeriodView>, SoftCloseFiscalPeriodHandler>();
        services.AddScoped<ICommandHandler<ReopenFiscalPeriod, FiscalPeriodView>, ReopenFiscalPeriodHandler>();
        services.AddScoped<ICommandHandler<CloseFiscalPeriod, FiscalPeriodView>, CloseFiscalPeriodHandler>();
        services.AddSingleton<ICommandValidator<ReopenFiscalPeriod>, ReopenFiscalPeriodValidator>();

        // Build Brief, Authorisation: the scope of a period command is the period's company, resolved after load.
        services.AddSingleton<FiscalPeriodScopeResolver>();
        services.AddSingleton<IScopeResolver<SoftCloseFiscalPeriod>>(provider => provider.GetRequiredService<FiscalPeriodScopeResolver>());
        services.AddSingleton<IScopeResolver<ReopenFiscalPeriod>>(provider => provider.GetRequiredService<FiscalPeriodScopeResolver>());
        services.AddSingleton<IScopeResolver<CloseFiscalPeriod>>(provider => provider.GetRequiredService<FiscalPeriodScopeResolver>());
        return services;
    }
}

/// <summary>The codes, names and shared steps of the fiscal period commands (milestone 2 step 6; P6-1, P6-9, P6-10, P6-11, P6-13).</summary>
internal static class FiscalPeriods
{
    public const string AggregateType = "FISCAL_PERIOD";
    public const string Entity = "FiscalPeriod";
    public const string NotFound = FiscalPeriodCodes.NotFound;
    public const string EarlierNotClosed = "fiscal_period_earlier_not_closed";
    public const string ReconciliationFailed = "reconciliation_failed";
    public const int ReasonMaxLength = 500;

    public const string SoftClose = "SOFT_CLOSE";
    public const string Reopen = "REOPEN";
    public const string Close = "CLOSE";

    /// <summary>
    /// The lock order of SOFT_CLOSE, REOPEN and CLOSE (R-LED-08, P6-1, P6-13), then the transition check, the command's guards and
    /// the status change with its audit event and outbox event (R-AUD-01, D-44, P6-11):
    /// load the period (404 fiscal_period_not_found), check the version (412, R-API-02), lock class 1 by the versioned update of
    /// the period row (version, updated_at and updated_by only; 0 rows is 412), the seam between the locks, lock class 1b with the
    /// company row FOR UPDATE, the seam after the locks, then the period's status read in a statement after both locks and checked
    /// against <paramref name="from"/> (422 under R-DOC-01, transition_not_allowed; a Closed period is final, R-PER-01), then the
    /// guards, every failing one reported, then the status update.
    /// </summary>
    public static async Task<Result<FiscalPeriodView>> TransitionAsync(
        Guid id,
        long expectedVersion,
        string verb,
        FiscalPeriodStatus from,
        FiscalPeriodStatus to,
        ICommandContext context,
        IFiscalPeriodSeam seam,
        Func<FiscalPeriodView, CancellationToken, Task<IReadOnlyList<Error>>>? guards,
        string? reason,
        CancellationToken cancellationToken)
    {
        IUnitOfWork unitOfWork = context.UnitOfWork;
        FiscalPeriodView? loaded = await FiscalPeriodStore.FindAsync(unitOfWork, id, cancellationToken);
        if (loaded is null)
        {
            return Error.NotFound(NotFound, $"Fiscal period {id} does not exist.");
        }

        if (loaded.Version != expectedVersion)
        {
            return Error.PreconditionFailed(OrganisationErrors.VersionStale, $"Fiscal period {id} is at version {loaded.Version}, not {expectedVersion}.");
        }

        // Lock class 1 (R-LED-08, P6-1): a plain versioned UPDATE of version, updated_at and updated_by, never SELECT ... FOR UPDATE
        // and never a key column, so a posting's foreign key check on fiscal_period_id (FOR KEY SHARE) passes it.
        if (await FiscalPeriodStore.LockVersionAsync(unitOfWork, id, expectedVersion, context.Now, context.Principal.UserId, cancellationToken) != 1)
        {
            return Error.PreconditionFailed(OrganisationErrors.VersionStale, $"Fiscal period {id} changed since version {expectedVersion} was read.");
        }

        await seam.BetweenLocksAsync(verb, id, cancellationToken);

        // Lock class 1b (R-LED-08, P6-1, P6-13): the company row FOR UPDATE after the period row, so a posting of the company in
        // flight has committed and a later one waits until this command commits; CLOSE holds it through its I-06 scan.
        if (!await FiscalPeriodStore.LockCompanyForUpdateAsync(unitOfWork, loaded.CompanyId, cancellationToken))
        {
            throw new InvalidOperationException($"Company {loaded.CompanyId} of fiscal period {id} has no row (fk_fiscal_period_year_company).");
        }

        await seam.AfterLocksAsync(verb, id, cancellationToken);

        // R-DOC-01 and R-PER-01: the status is read in a statement after both locks; no status read before them is reused.
        FiscalPeriodView before = await FiscalPeriodStore.FindAsync(unitOfWork, id, cancellationToken)
            ?? throw new InvalidOperationException($"Fiscal period {id} disappeared under its own row lock; periods are never deleted.");
        if (before.Status != from)
        {
            return Error.Rule(OrganisationErrors.RuleGuard, OrganisationErrors.TransitionNotAllowed,
                $"FISCAL_PERIOD.{verb} is not allowed on period {before.PeriodNumber} starting {before.StartDate} in {before.Status}; it needs a {from} period" +
                (before.Status == FiscalPeriodStatus.Closed ? " and a Closed period is final (R-PER-01)." : "."));
        }

        if (guards is not null)
        {
            IReadOnlyList<Error> errors = await guards(before, cancellationToken);
            if (errors.Count > 0)
            {
                return Result<FiscalPeriodView>.Failure(errors);
            }
        }

        await FiscalPeriodStore.SetStatusAsync(unitOfWork, id, to, cancellationToken);
        FiscalPeriodView after = before with { Status = to };

        // R-AUD-01 (D-44, P6-11): one audit event and one event for the changed row; REOPEN's reason has no column, so it is kept in
        // the audit event's changes and in the FISCAL_PERIOD_REOPENED payload (P6-10).
        Dictionary<string, FieldChange> changes = new(StringComparer.Ordinal) { ["status"] = new FieldChange(before.Status.ToString(), after.Status.ToString()) };
        object payload = after;
        if (reason is not null)
        {
            changes["reason"] = new FieldChange(null, reason);
            payload = new FiscalPeriodReopenedPayload(after.Id, after.FiscalYearId, after.CompanyId, after.PeriodNumber, after.StartDate, after.EndDate, after.Status, after.Version, reason);
        }

        context.Audit.Record(Entity, after.Id, changes);
        context.Outbox.Publish(EventNames.Generated(AggregateType, verb), EventNames.DefaultSchemaVersion, AggregateType, after.Id, after.CompanyId, payload);
        return after;
    }
}

/// <summary>The FISCAL_PERIOD_REOPENED payload: the period after the change with the reason (P6-10).</summary>
internal sealed record FiscalPeriodReopenedPayload(Guid Id, Guid FiscalYearId, Guid CompanyId, int PeriodNumber, BusinessDate StartDate, BusinessDate EndDate, FiscalPeriodStatus Status, long Version, string Reason);

/// <summary>
/// FISCAL_PERIOD.SOFT_CLOSE (step 6 brief, Build item 5; P6-1, P6-10, P6-13; D-71): Open to SoftClosed under the shared lock
/// order. Guard: the completeness check VALIDATE_POSTING_PROFILE reports as gaps, run with no pending change under the company
/// row lock, so its reads are final; a gap rejects under R-PP-05 (posting_profile_incomplete) naming every gap. No order guard:
/// any Open period may be soft-closed (P6-10).
/// </summary>
internal sealed class SoftCloseFiscalPeriodHandler : ICommandHandler<SoftCloseFiscalPeriod, FiscalPeriodView>
{
    private readonly IPostingProfileCompleteness _completeness;
    private readonly IFiscalPeriodSeam _seam;

    public SoftCloseFiscalPeriodHandler(IPostingProfileCompleteness completeness, IFiscalPeriodSeam seam)
    {
        _completeness = completeness;
        _seam = seam;
    }

    public Task<Result<FiscalPeriodView>> HandleAsync(SoftCloseFiscalPeriod command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        return FiscalPeriods.TransitionAsync(command.Id, command.ExpectedVersion, FiscalPeriods.SoftClose, FiscalPeriodStatus.Open, FiscalPeriodStatus.SoftClosed, context, _seam, GuardsAsync, reason: null, cancellationToken);

        async Task<IReadOnlyList<Error>> GuardsAsync(FiscalPeriodView period, CancellationToken ct)
        {
            // R-PP-05 (D-71, P6-3): the whole company's profile, as VALIDATE_POSTING_PROFILE checks it, under the class 1b lock.
            IReadOnlyList<PostingProfileGap> gaps = await _completeness.FindGapsAsync(context.UnitOfWork, period.CompanyId, null, ct);
            return gaps.Count > 0 ? [PostingProfileIncomplete.For(gaps, $"Soft-closing fiscal period {period.PeriodNumber} starting {period.StartDate}")] : [];
        }
    }
}

/// <summary>
/// FISCAL_PERIOD.REOPEN (step 6 brief, Build item 5; P6-1, P6-10, P6-12, P6-13): SoftClosed to Open under the shared lock order,
/// with the reason the validator checked. No R-PP-05 check: it only leaves SoftClosed, and Closed periods are final in v1
/// (R-PER-01), so a Closed period is refused as a wrong state. Permission FISCAL_PERIOD.REOPEN (R-SEC-01, R-SEC-02: its
/// conflict pair with MANUAL_JOURNAL.POST is in effect since step 11, P6-12, P11-2).
/// </summary>
internal sealed class ReopenFiscalPeriodHandler : ICommandHandler<ReopenFiscalPeriod, FiscalPeriodView>
{
    private readonly IFiscalPeriodSeam _seam;

    public ReopenFiscalPeriodHandler(IFiscalPeriodSeam seam)
    {
        _seam = seam;
    }

    public Task<Result<FiscalPeriodView>> HandleAsync(ReopenFiscalPeriod command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        string reason = command.Reason!.Trim();
        return FiscalPeriods.TransitionAsync(command.Id, command.ExpectedVersion, FiscalPeriods.Reopen, FiscalPeriodStatus.SoftClosed, FiscalPeriodStatus.Open, context, _seam, guards: null, reason, cancellationToken);
    }
}

/// <summary>
/// FISCAL_PERIOD.CLOSE (step 6 brief, Build item 5; P6-1, P6-9, P6-13): SoftClosed to Closed under the shared lock order, final in
/// v1 (R-PER-01). Its guards run under the company row lock (class 1b), which it holds through the I-06 scan: every earlier period
/// of the company, in any year, is Closed (R-DOC-01, fiscal_period_earlier_not_closed); I-06 holds for the company at every posting
/// date up to the period's end (R-DOC-01, reconciliation_failed, naming I-06 and the first failing date); the I-07 step; the
/// latest invariant check run (D-80, <see cref="InvariantCheckGuard"/>). Every failing guard is reported.
/// </summary>
internal sealed class CloseFiscalPeriodHandler : ICommandHandler<CloseFiscalPeriod, FiscalPeriodView>
{
    private readonly IFiscalPeriodSeam _seam;
    private readonly ISettingsReader _settings;

    public CloseFiscalPeriodHandler(IFiscalPeriodSeam seam, ISettingsReader settings)
    {
        _seam = seam;
        _settings = settings;
    }

    public Task<Result<FiscalPeriodView>> HandleAsync(CloseFiscalPeriod command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        return FiscalPeriods.TransitionAsync(command.Id, command.ExpectedVersion, FiscalPeriods.Close, FiscalPeriodStatus.SoftClosed, FiscalPeriodStatus.Closed, context, _seam, GuardsAsync, reason: null, cancellationToken);

        async Task<IReadOnlyList<Error>> GuardsAsync(FiscalPeriodView period, CancellationToken ct)
        {
            List<Error> errors = [];
            if (await EarlierPeriodsClosedAsync(context.UnitOfWork, period, ct) is { } earlier)
            {
                errors.Add(earlier);
            }

            if (await I06Async(context.UnitOfWork, period, ct) is { } reconciliation)
            {
                errors.Add(reconciliation);
            }

            if (await I07Async(context.UnitOfWork, period, ct) is { } receivables)
            {
                errors.Add(receivables);
            }

            // D-80 (milestone 2 step 14, P14-7): the latest run of the invariant check program, read under the same locks.
            if (await InvariantCheckGuard.CheckAsync(context.UnitOfWork, _settings, period, context.Now, ct) is { } invariants)
            {
                errors.Add(invariants);
            }

            return errors;
        }
    }

    /// <summary>R-DOC-01 (P6-9): every period of the company that starts before this one, in this or any earlier year, is Closed.</summary>
    private static async Task<Error?> EarlierPeriodsClosedAsync(IUnitOfWork unitOfWork, FiscalPeriodView period, CancellationToken cancellationToken)
    {
        IReadOnlyList<EarlierOpenPeriod> open = await FiscalPeriodStore.EarlierNotClosedAsync(unitOfWork, period.CompanyId, period.StartDate, cancellationToken);
        if (open.Count == 0)
        {
            return null;
        }

        EarlierOpenPeriod first = open[0];
        Dictionary<string, string> details = new(StringComparer.Ordinal)
        {
            ["periodIds"] = string.Join(",", open.Select(earlier => earlier.Id)),
            ["count"] = open.Count.ToString(CultureInfo.InvariantCulture),
        };
        return Error.Rule(OrganisationErrors.RuleGuard, FiscalPeriods.EarlierNotClosed,
            $"Fiscal period {period.PeriodNumber} starting {period.StartDate} cannot be closed while {open.Count} earlier period(s) of the company are not Closed; the earliest is period {first.PeriodNumber} starting {first.StartDate} in {first.Status} (P6-9).",
            details);
    }

    /// <summary>
    /// I-06 (P6-9): the bounded form of db/invariants/I-06.sql for the company at every posting date up to the period's end, over
    /// the whole history. Runs under the company row lock (class 1b), so no posting of the company commits during the scan (P6-1).
    /// </summary>
    private static async Task<Error?> I06Async(IUnitOfWork unitOfWork, FiscalPeriodView period, CancellationToken cancellationToken)
    {
        InventoryReconciliationFailure? failure = await FiscalPeriodReconciliation.FirstI06FailureAsync(unitOfWork, period.CompanyId, period.EndDate, cancellationToken);
        if (failure is null)
        {
            return null;
        }

        Dictionary<string, string> details = new(StringComparer.Ordinal)
        {
            ["invariant"] = "I-06",
            ["date"] = failure.PostingDate.ToString(),
            ["ledgerBalance"] = failure.LedgerBalance.ToString(CultureInfo.InvariantCulture),
            ["inventoryCost"] = failure.InventoryCost.ToString(CultureInfo.InvariantCulture),
            ["difference"] = failure.Difference.ToString(CultureInfo.InvariantCulture),
        };
        return Error.Rule(OrganisationErrors.RuleGuard, FiscalPeriods.ReconciliationFailed,
            $"Fiscal period {period.PeriodNumber} ending {period.EndDate} cannot be closed: I-06 fails first at posting date {failure.PostingDate}, where the INVENTORY balance {failure.LedgerBalance.ToString(CultureInfo.InvariantCulture)} differs from the inventory cost {failure.InventoryCost.ToString(CultureInfo.InvariantCulture)} by {failure.Difference.ToString(CultureInfo.InvariantCulture)} (P6-9).",
            details);
    }

    /// <summary>
    /// I-07 (P6-9; step 6 brief, Before you build): receivable open items reconcile to the receivables control accounts. It checks
    /// nothing until receivables exist: I-07 holds without receivables until Phase 2, whose release that adds receivable open items
    /// replaces this step with a real check.
    /// </summary>
    private static Task<Error?> I07Async(IUnitOfWork unitOfWork, FiscalPeriodView period, CancellationToken cancellationToken) =>
        Task.FromResult<Error?>(null);
}

/// <summary>
/// The shape check of REOPEN before the transaction (RR-51, P6-10): a reason is required and holds at most 500 characters
/// (400, reason_required and reason_too_long), as ACCOUNT.BLOCK.
/// </summary>
internal sealed class ReopenFiscalPeriodValidator : ICommandValidator<ReopenFiscalPeriod>
{
    public IEnumerable<Error> Validate(ReopenFiscalPeriod command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (string.IsNullOrWhiteSpace(command.Reason))
        {
            yield return Error.Validation(OrganisationErrors.ReasonRequired, "Reopening a fiscal period needs a reason.", details: OrganisationValidation.Field("reason"));
        }
        else if (command.Reason.Trim().Length > FiscalPeriods.ReasonMaxLength)
        {
            yield return Error.Validation(OrganisationErrors.ReasonTooLong, $"The reason holds at most {FiscalPeriods.ReasonMaxLength} characters.", details: OrganisationValidation.Field("reason"));
        }
    }
}

/// <summary>The scope of a fiscal period command: the period's company, resolved after load (Build Brief, Authorisation); a missing period is 404.</summary>
internal sealed class FiscalPeriodScopeResolver :
    IScopeResolver<SoftCloseFiscalPeriod>,
    IScopeResolver<ReopenFiscalPeriod>,
    IScopeResolver<CloseFiscalPeriod>
{
    public Task<Result<RequestScope>> ResolveAsync(SoftCloseFiscalPeriod request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) => ResolveAsync(NotNull(request).Id, unitOfWork, cancellationToken);

    public Task<Result<RequestScope>> ResolveAsync(ReopenFiscalPeriod request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) => ResolveAsync(NotNull(request).Id, unitOfWork, cancellationToken);

    public Task<Result<RequestScope>> ResolveAsync(CloseFiscalPeriod request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) => ResolveAsync(NotNull(request).Id, unitOfWork, cancellationToken);

    private static T NotNull<T>(T request)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(request);
        return request;
    }

    private static async Task<Result<RequestScope>> ResolveAsync(Guid id, IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        FiscalPeriodView? period = await FiscalPeriodStore.FindAsync(unitOfWork, id, cancellationToken);
        return period is null ? Error.NotFound(FiscalPeriods.NotFound, $"Fiscal period {id} does not exist.") : RequestScope.ForCompany(period.CompanyId);
    }
}
