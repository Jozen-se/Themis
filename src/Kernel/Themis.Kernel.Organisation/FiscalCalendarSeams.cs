namespace Themis.Kernel.Organisation;

/// <summary>
/// A test seam (Build Brief, Test seams; docs/development/test-seams.md), milestone 2 step 6: FISCAL_YEAR.CREATE calls it right
/// after it took the company row FOR UPDATE (class 1b) and before it reads anything, so the race tests can hold it there while
/// a posting, a rule END, an ITEM.CREATE or a COMPANY.UPDATE waits (P6-1, P6-5, R-MD-06, D-71). Internal to the organisation
/// capability; the production registration does nothing.
/// </summary>
internal interface IFiscalYearSeam
{
    Task AfterCompanyLockAsync(Guid companyId, CancellationToken cancellationToken);
}

/// <summary>The production seam: nothing happens.</summary>
internal sealed class NoFiscalYearSeam : IFiscalYearSeam
{
    public Task AfterCompanyLockAsync(Guid companyId, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// A test seam (Build Brief, Test seams; docs/development/test-seams.md), milestone 2 step 6: the period commands SOFT_CLOSE,
/// REOPEN and CLOSE call it at two named points of their lock order, so the P6-1 race tests can hold one there.
/// <see cref="BetweenLocksAsync"/> runs after lock class 1 (the period row's versioned update) and before lock class 1b (the
/// company row FOR UPDATE); <see cref="AfterLocksAsync"/> after both locks and before the command's checks. Internal to the
/// organisation capability; the production registration does nothing.
/// </summary>
internal interface IFiscalPeriodSeam
{
    Task BetweenLocksAsync(string verb, Guid periodId, CancellationToken cancellationToken);

    Task AfterLocksAsync(string verb, Guid periodId, CancellationToken cancellationToken);
}

/// <summary>The production seam: nothing happens.</summary>
internal sealed class NoFiscalPeriodSeam : IFiscalPeriodSeam
{
    public Task BetweenLocksAsync(string verb, Guid periodId, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task AfterLocksAsync(string verb, Guid periodId, CancellationToken cancellationToken) => Task.CompletedTask;
}
