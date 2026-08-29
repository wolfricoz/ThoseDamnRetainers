using FFXIVClientStructs.FFXIV.Client.Game;
using ThoseDamnRetainers.Models;

namespace ThoseDamnRetainers.Services;

/// <summary>
/// The only place in this plugin that changes anything in the game.
///
/// Every one of these game functions enforces nothing at all. They will create a market listing of
/// nine hundred, a price of zero, or a move out of a container no player can reach — states that
/// cannot be produced by playing the game, and the kind of thing that gets an account actioned. The
/// checks the interface would have applied are applied here instead, in <see cref="Guards"/>, and a
/// request that fails one is not sent.
///
/// Nothing outside this file may call those functions. That is not a convention to remember: a test
/// reads the source and fails the build if any other file mentions them.
/// </summary>
public static class GameActions
{
    /// <summary>What happened to a request, for the caller to report or abort on.</summary>
    public readonly record struct Outcome(bool Sent, string Refusal)
    {
        public static readonly Outcome Success = new(true, string.Empty);

        public static Outcome Refused(string why) => new(false, why);
    }

    // ------------------------------------------------------------------ moving

    /// <summary>Moves a whole slot across, merging onto a matching stack if one is waiting there.</summary>
    public static unsafe Outcome MoveWholeSlot(Bag source, ushort sourceSlot, Bag destination, ushort destinationSlot)
    {
        var manager = InventoryManager.Instance();
        if (manager == null) return Outcome.Refused("the game is not ready");

        var from = manager->GetInventoryContainer((InventoryType)source);
        var to = manager->GetInventoryContainer((InventoryType)destination);

        if (from == null || !from->IsLoaded) return Outcome.Refused($"{source} is not loaded");
        if (to == null || !to->IsLoaded) return Outcome.Refused($"{destination} is not loaded");

        var verdict = Guards.Move(source, sourceSlot, destination, destinationSlot, from->Size, to->Size);
        if (verdict.Refused) return Refuse(verdict);

        // That last argument is what turns this into a request the server hears. Left at its default
        // the client only rearranges its own copy and the move is gone on the next reload.
        var result = manager->MoveItemSlot(
            (InventoryType)source, sourceSlot,
            (InventoryType)destination, destinationSlot,
            true);

        return result >= 0 ? Outcome.Success : Outcome.Refused("the game rejected the move");
    }

    /// <summary>Peels an amount off a stack. The game picks where the new stack lands.</summary>
    public static unsafe Outcome SplitStack(Bag bag, ushort slot, int amount)
    {
        var manager = InventoryManager.Instance();
        if (manager == null) return Outcome.Refused("the game is not ready");

        var container = manager->GetInventoryContainer((InventoryType)bag);
        if (container == null || !container->IsLoaded) return Outcome.Refused($"{bag} is not loaded");

        var held = 0;
        if (slot < container->Size)
        {
            var item = container->GetInventorySlot(slot);
            if (item != null) held = item->Quantity;
        }

        var verdict = Guards.Split(bag, slot, amount, container->Size, held);
        if (verdict.Refused) return Refuse(verdict);

        var result = manager->SplitItem((InventoryType)bag, slot, verdict.Amount);

        return result >= 0 ? Outcome.Success : Outcome.Refused("the game rejected the split");
    }

    // ------------------------------------------------------------------ the market

    /// <summary>
    /// Puts a stack up for sale. The quantity is clamped to what one listing may hold — ninety-nine
    /// for everything but crystals — because the function itself will not do it for you.
    /// </summary>
    public static unsafe Outcome ListForSale(SellOrder order, ushort saleSlot)
    {
        var manager = InventoryManager.Instance();
        if (manager == null) return Outcome.Refused("the game is not ready");

        var container = manager->GetInventoryContainer((InventoryType)order.Bag);
        if (container == null || !container->IsLoaded) return Outcome.Refused($"{order.Bag} is not loaded");

        var held = 0;
        if (order.Slot < container->Size)
        {
            var item = container->GetInventorySlot(order.Slot);
            if (item != null && item->GetBaseItemId() == order.ItemId) held = item->Quantity;
        }

        var verdict = Guards.Listing(
            order.Bag,
            order.Slot,
            order.Quantity,
            held,
            ItemNames.Get(order.ItemId).MaxStack,
            order.UnitPrice,
            saleSlot,
            container->Size);

        if (verdict.Refused) return Refuse(verdict);

        if (verdict.Amount != order.Quantity)
        {
            Svc.Log.Warning($"TDR: trimmed a listing of {order.Quantity}x "
                          + $"{ItemNames.NameOf(order.ItemId, order.Hq)} down to {verdict.Amount}.");
        }

        manager->MoveToRetainerMarket(
            (InventoryType)order.Bag,
            order.Slot,
            InventoryType.RetainerMarket,
            saleSlot,
            (uint)verdict.Amount,
            order.UnitPrice);

        return Outcome.Success;
    }

    /// <summary>Changes the asking price on an existing listing.</summary>
    public static unsafe Outcome Reprice(ushort saleSlot, uint unitPrice)
    {
        var manager = InventoryManager.Instance();
        if (manager == null) return Outcome.Refused("the game is not ready");

        var container = manager->GetInventoryContainer(InventoryType.RetainerMarket);
        if (container == null || !container->IsLoaded) return Outcome.Refused("the listings are not loaded");

        uint itemAtSlot = 0;
        if (saleSlot < container->Size)
        {
            var item = container->GetInventorySlot(saleSlot);
            if (item != null) itemAtSlot = item->GetBaseItemId();
        }

        var verdict = Guards.Reprice(saleSlot, unitPrice, itemAtSlot);
        if (verdict.Refused) return Refuse(verdict);

        manager->SetRetainerMarketPrice((short)saleSlot, unitPrice);

        return Outcome.Success;
    }

    // ------------------------------------------------------------------ observation

    /// <summary>
    /// How many inventory requests the client is waiting on the server to answer.
    ///
    /// This is the only honest way to tell a real change from one the client made to its own copy.
    /// Reading the bags back cannot do it, which is how a batch once reported moving forty items and
    /// left nothing behind.
    /// </summary>
    public static unsafe int PendingRequests()
    {
        var manager = InventoryManager.Instance();
        if (manager == null) return 0;

        var count = 0;

        foreach (ref var operation in manager->PendingOperations)
            if (!operation.IsEmpty || operation.ContextId != 0)
                count++;

        return count;
    }

    private static Outcome Refuse(Verdict verdict)
    {
        Svc.Log.Error($"TDR: refused to send a request - {verdict.Reason}.");
        return Outcome.Refused(verdict.Reason);
    }
}
