namespace Themis.Kernel.Documents;

/// <summary>
/// A test seam (Build Brief, Test seams; docs/development/test-seams.md), milestone 2 step 6: the number series commands call
/// it while they hold their locks, so the race tests can hold one while a posting or a second command runs (RR-45, P6-2).
/// NUMBER_SERIES.CREATE calls it after the company row FOR UPDATE and its duplicate pre-check, before it inserts;
/// NUMBER_SERIES.UPDATE after the company row FOR UPDATE and its own row's versioned update (class Last), before its checks.
/// Internal to the documents capability; the production registration does nothing.
/// </summary>
internal interface INumberSeriesCommandSeam
{
    Task AfterLocksAsync(string verb, Guid companyId, CancellationToken cancellationToken);
}

/// <summary>The production seam: nothing happens.</summary>
internal sealed class NoNumberSeriesCommandSeam : INumberSeriesCommandSeam
{
    public Task AfterLocksAsync(string verb, Guid companyId, CancellationToken cancellationToken) => Task.CompletedTask;
}
