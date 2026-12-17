namespace Themis.Kernel.Posting;

/// <summary>
/// A test seam (Build Brief, Test seams; docs/development/test-seams.md), milestone 2 step 5: POSTING_PROFILE_RULE.CREATE,
/// UPDATE and END call it once after they took every lock of the command (the rule row, the company row FOR UPDATE and,
/// for CREATE and UPDATE, the account FOR SHARE) and before their checks, so the race tests of the step 5 brief (RR-150,
/// P5-16, P5-19) can hold a rule command while a posting, an account command, an item creation or another rule command
/// runs, and prove that the other side waits. Internal to the posting capability; the production registration does nothing.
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
