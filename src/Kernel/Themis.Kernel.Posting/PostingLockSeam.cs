namespace Themis.Kernel.Posting;

/// <summary>
/// A test seam (Build Brief, Test seams; docs/development/test-seams.md), milestone 2 step 6: the posting service calls it
/// at two named points of its lock order, so the R-LED-04 and P6-1 race tests can hold a posting there while a period
/// command runs. <see cref="BeforeCompanyLockAsync"/> runs after lock class 1 (the document row, taken by the handler) and
/// before lock class 1b (the company row FOR SHARE); <see cref="AfterCompanyLockAsync"/> runs after the company row lock
/// and before the posting reads its period. Internal to the posting capability; the production registration does nothing.
/// </summary>
internal interface IPostingLockSeam
{
    Task BeforeCompanyLockAsync(Guid documentId, Guid companyId, CancellationToken cancellationToken);

    Task AfterCompanyLockAsync(Guid documentId, Guid companyId, CancellationToken cancellationToken);
}

/// <summary>The production seam: nothing happens between the locks.</summary>
internal sealed class NoPostingLockSeam : IPostingLockSeam
{
    public Task BeforeCompanyLockAsync(Guid documentId, Guid companyId, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task AfterCompanyLockAsync(Guid documentId, Guid companyId, CancellationToken cancellationToken) => Task.CompletedTask;
}
