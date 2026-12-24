using Themis.Kernel.Primitives;

namespace Themis.Kernel.MasterData;

/// <summary>
/// A test seam (milestone 2 step 12, P12-4; docs/development/test-seams.md): LOT.CREATE calls it once after it took the item
/// row FOR SHARE and ran its checks, and before it writes, so the race tests can hold the command while a second LOT.CREATE
/// with the same number commits (R-MD-05, RR-45) or an ITEM.UPDATE of lot_tracking waits (R-MD-06, D-76). Internal to the
/// master data capability; the production registration does nothing.
/// </summary>
internal interface ILotCreateSeam
{
    Task AfterChecksAsync(Code lotNumber, CancellationToken cancellationToken);
}

/// <summary>The production seam: nothing happens between the checks and the write.</summary>
internal sealed class NoLotCreateSeam : ILotCreateSeam
{
    public Task AfterChecksAsync(Code lotNumber, CancellationToken cancellationToken) => Task.CompletedTask;
}
