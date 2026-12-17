namespace Themis.Kernel.Posting;

/// <summary>
/// A test seam (Build Brief, Test seams; docs/development/test-seams.md), milestone 2 step 5: the rule commands call it
/// once while they hold their locks, so the race tests of the step 5 brief (RR-150, P5-16, P5-19) can hold a rule command
/// while a posting, an account command, an item creation or another rule command runs, and prove that the other side
/// waits. Where each command calls it: CREATE after the company row FOR UPDATE, its 400 reference checks and the account
/// FOR SHARE, before its 422 rule checks; UPDATE after the rule row, the company row FOR UPDATE, its in-place decision, its
/// R-MD-02 date checks and the new account FOR SHARE, before the account checks; END after the rule row and the company row
/// FOR UPDATE, before its date checks and the completeness check. Internal to the posting capability; the production
/// registration does nothing.
/// </summary>
internal interface IPostingProfileRuleSeam
{
    Task AfterLocksAsync(string verb, Guid companyId, CancellationToken cancellationToken);
}

/// <summary>The production seam: nothing happens between the locks and the checks.</summary>
internal sealed class NoPostingProfileRuleSeam : IPostingProfileRuleSeam
{
    public Task AfterLocksAsync(string verb, Guid companyId, CancellationToken cancellationToken) => Task.CompletedTask;
}
