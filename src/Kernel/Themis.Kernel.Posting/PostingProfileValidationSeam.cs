namespace Themis.Kernel.Posting;

/// <summary>
/// A test seam (Build Brief, Test seams; docs/development/test-seams.md), milestone 2 step 6: VALIDATE_POSTING_PROFILE calls it
/// between its statements, after the completeness check read the gaps and before the rules for the hidden-rule warnings are
/// read, so the P6-3 test can commit a change on another connection there and prove the query still reads one snapshot.
/// Internal to the posting capability; the production registration does nothing.
/// </summary>
internal interface IPostingProfileValidationSeam
{
    Task AfterGapsAsync(Guid companyId, CancellationToken cancellationToken);
}

/// <summary>The production seam: nothing happens between the statements.</summary>
internal sealed class NoPostingProfileValidationSeam : IPostingProfileValidationSeam
{
    public Task AfterGapsAsync(Guid companyId, CancellationToken cancellationToken) => Task.CompletedTask;
}
