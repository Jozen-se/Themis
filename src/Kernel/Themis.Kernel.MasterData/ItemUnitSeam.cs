namespace Themis.Kernel.MasterData;

/// <summary>
/// A test seam (milestone 3 step 2, P32-11, P32-13; docs/development/test-seams.md): ITEM_UNIT.CREATE calls it once after it took the item row
/// FOR SHARE and ran its checks, before its insert (verb CREATE), and ITEM_UNIT.UPDATE after its versioned update and its guards,
/// before its audit and outbox writes (verb UPDATE), so the race tests can hold one while a second create, an ITEM.UPDATE of the base
/// unit or an ITEM_COMPANY command that names the unit runs. Internal to the master data capability; the production registration
/// does nothing.
/// </summary>
internal interface IItemUnitSeam
{
    Task AfterLocksAsync(string verb, CancellationToken cancellationToken);
}

/// <summary>The production seam: nothing happens between the checks and the writes.</summary>
internal sealed class NoItemUnitSeam : IItemUnitSeam
{
    public Task AfterLocksAsync(string verb, CancellationToken cancellationToken) => Task.CompletedTask;
}
