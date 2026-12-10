using BinBack.Core.Inventory;
using BinBack.Core.Platform;

namespace BinBack.App.Services;

/// <summary>
/// <see cref="IProgramSource"/> over <see cref="ProgramInventory"/>. Session-user detection (WTS, account translation,
/// registry) and <see cref="ProgramInventory.Load"/> are blocking and therefore run on the thread pool.
/// </summary>
public sealed class InventoryProgramSource(ProgramInventory inventory, IRegistryView registry) : IProgramSource
{
    public Task<ProgramSnapshot> LoadAsync() => Task.Run(() =>
    {
        var user = SessionUser.Detect(registry);
        return new ProgramSnapshot(user, inventory.Load(user));
    });
}
