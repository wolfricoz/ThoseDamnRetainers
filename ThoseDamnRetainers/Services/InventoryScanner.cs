using System.Collections.Generic;
using FFXIVClientStructs.FFXIV.Client.Game;
using ThoseDamnRetainers.Models;

namespace ThoseDamnRetainers.Services;

/// <summary>Reads the game's inventory containers into the plain snapshots the planner works on.</summary>
public static class InventoryScanner
{
    /// <summary>
    /// Snapshots the given containers. A container the game has not loaded is skipped rather than
    /// reported as empty — the retainer's pages only exist in memory while its window is open, and
    /// "not loaded" must never be mistaken for "nothing in there".
    /// </summary>
    public static unsafe InventorySnapshot Scan(IReadOnlyList<Bag> bags)
    {
        var manager = InventoryManager.Instance();
        if (manager == null) return InventorySnapshot.Empty;

        var result = new List<BagSnapshot>(bags.Count);

        foreach (var bag in bags)
        {
            var container = manager->GetInventoryContainer((InventoryType)bag);
            if (container == null || !container->IsLoaded || container->Size <= 0) continue;

            var slots = new SlotSnapshot[container->Size];

            for (var i = 0; i < container->Size; i++)
            {
                var item = container->GetInventorySlot(i);

                slots[i] = item == null || item->ItemId == 0 || item->Quantity <= 0
                    ? SlotSnapshot.Empty(bag, (ushort)i)
                    : new SlotSnapshot(bag, (ushort)i, item->GetBaseItemId(), item->IsHighQuality(), item->Quantity);
            }

            result.Add(new BagSnapshot(bag, slots));
        }

        return new InventorySnapshot(result);
    }

    /// <summary>True once every requested container is loaded — i.e. the snapshot is complete.</summary>
    public static unsafe bool AllLoaded(IReadOnlyList<Bag> bags)
    {
        var manager = InventoryManager.Instance();
        if (manager == null) return false;

        foreach (var bag in bags)
        {
            var container = manager->GetInventoryContainer((InventoryType)bag);
            if (container == null || !container->IsLoaded) return false;
        }

        return true;
    }

    /// <summary>
    /// Sends one request, through the single gateway that checks it first.
    /// </summary>
    public static GameActions.Outcome Execute(Operation operation) =>
        operation.Kind == OperationKind.Split
            ? GameActions.SplitStack(operation.SrcBag, operation.SrcSlot, operation.Amount)
            : GameActions.MoveWholeSlot(operation.SrcBag, operation.SrcSlot, operation.DstBag, operation.DstSlot);

    /// <inheritdoc cref="GameActions.PendingRequests"/>
    public static int PendingRequests() => GameActions.PendingRequests();
}
