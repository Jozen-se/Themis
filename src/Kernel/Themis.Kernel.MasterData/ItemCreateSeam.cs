using Themis.Kernel.Primitives;

namespace Themis.Kernel.MasterData;

/// <summary>
/// A test seam (Build Brief, Test seams; docs/development/test-seams.md): ITEM.CREATE calls it once after its duplicate
/// pre-check and before it writes, so the RR-45 test can hold the first of two creates with the same item number
/// while the second commits, and prove that the unique index's violation is mapped to the R-MD-05 rejection. Since
/// milestone 2 step 5 ITEM_POSTING_GROUP.CREATE calls it the same way with the group's code, since milestone 3 step 2
/// PAYMENT_TERMS.CREATE with the terms' code and EXCHANGE_RATE.CREATE with the pair (EUR-SEK), and ITEM.CREATE calls
/// <see cref="AfterProfileCheckAsync"/> after it took the company row FOR SHARE and ran the completeness check, before it
/// writes, so the P5-19 race tests can hold an item creation while a posting profile rule command waits. Internal to the
/// master data capability; the production registration does nothing.
/// </summary>
internal interface IItemCreateSeam
{
    Task AfterDuplicateCheckAsync(Code itemNumber, CancellationToken cancellationToken);

    Task AfterProfileCheckAsync(Code itemNumber, CancellationToken cancellationToken);
}

/// <summary>The production seam: nothing happens between the pre-check and the write.</summary>
internal sealed class NoItemCreateSeam : IItemCreateSeam
{
    public Task AfterDuplicateCheckAsync(Code itemNumber, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task AfterProfileCheckAsync(Code itemNumber, CancellationToken cancellationToken) => Task.CompletedTask;
}
