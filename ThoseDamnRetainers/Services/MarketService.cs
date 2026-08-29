using System.Collections.Generic;
using System.Linq;
using FFXIVClientStructs.FFXIV.Client.Game;
using ThoseDamnRetainers.Models;

namespace ThoseDamnRetainers.Services;

/// <summary>Reads what the open retainer currently has up for sale, and what it is asking for it.</summary>
public static class MarketService
{
    /// <summary>The container holding market listings. Twenty slots, one listing each.</summary>
    private const InventoryType Market = InventoryType.RetainerMarket;

    public static unsafe bool IsLoaded()
    {
        var manager = InventoryManager.Instance();
        if (manager == null) return false;

        var container = manager->GetInventoryContainer(Market);
        return container != null && container->IsLoaded;
    }

    public static unsafe IReadOnlyList<MarketListing> Read()
    {
        var manager = InventoryManager.Instance();
        if (manager == null) return [];

        var container = manager->GetInventoryContainer(Market);
        if (container == null || !container->IsLoaded) return [];

        var listings = new List<MarketListing>(container->Size);

        for (var i = 0; i < container->Size; i++)
        {
            var item = container->GetInventorySlot(i);
            if (item == null || item->ItemId == 0 || item->Quantity <= 0) continue;

            listings.Add(new MarketListing(
                (ushort)i,
                item->GetBaseItemId(),
                item->IsHighQuality(),
                item->Quantity,
                (uint)manager->GetRetainerMarketPrice((short)i)));
        }

        return listings;
    }

    /// <summary>
    /// Listings gathered per item and quality. Items that can only be listed one at a time — the
    /// whole reason this exists — come out as one group with a row of separate listings under it.
    /// </summary>
    public static IReadOnlyList<MarketGroup> Group(IEnumerable<MarketListing> listings)
    {
        return listings
            .GroupBy(l => (l.ItemId, l.Hq))
            .Select(g =>
            {
                var rows = g.OrderBy(l => l.Slot).ToList();

                return new MarketGroup(g.Key.ItemId, g.Key.Hq, rows)
                {
                    LowestPrice = rows.Min(l => l.UnitPrice),
                    HighestPrice = rows.Max(l => l.UnitPrice),
                };
            })
            .OrderBy(g => ItemNames.Get(g.ItemId).Name, System.StringComparer.OrdinalIgnoreCase)
            .ThenBy(g => g.Hq)
            .ToList();
    }

    /// <summary>Reads one slot's price straight from the game, for verifying a change actually took.</summary>
    public static unsafe uint PriceAt(ushort slot)
    {
        var manager = InventoryManager.Instance();
        return manager == null ? 0u : (uint)manager->GetRetainerMarketPrice((short)slot);
    }

    /// <summary>Reads one slot's item, so a price is never written to a listing that has moved.</summary>
    public static unsafe (uint ItemId, bool Hq) ItemAt(ushort slot)
    {
        var manager = InventoryManager.Instance();
        if (manager == null) return (0, false);

        var container = manager->GetInventoryContainer(Market);
        if (container == null || !container->IsLoaded || slot >= container->Size) return (0, false);

        var item = container->GetInventorySlot(slot);
        if (item == null || item->ItemId == 0) return (0, false);

        return (item->GetBaseItemId(), item->IsHighQuality());
    }

    /// <summary>How many of the retainer's twenty sale slots are still free.</summary>
    public static unsafe int FreeSaleSlots()
    {
        var manager = InventoryManager.Instance();
        if (manager == null) return 0;

        var container = manager->GetInventoryContainer(Market);
        if (container == null || !container->IsLoaded) return 0;

        var free = 0;

        for (var i = 0; i < container->Size; i++)
        {
            var item = container->GetInventorySlot(i);
            if (item == null || item->ItemId == 0 || item->Quantity <= 0) free++;
        }

        return free;
    }

    /// <summary>The first sale slot with nothing in it, or null when all twenty are taken.</summary>
    public static unsafe ushort? FirstFreeSaleSlot()
    {
        var manager = InventoryManager.Instance();
        if (manager == null) return null;

        var container = manager->GetInventoryContainer(Market);
        if (container == null || !container->IsLoaded) return null;

        for (var i = 0; i < container->Size; i++)
        {
            var item = container->GetInventorySlot(i);
            if (item == null || item->ItemId == 0 || item->Quantity <= 0) return (ushort)i;
        }

        return null;
    }

    /// <summary>Puts a stack up for sale. Checked and clamped by the gateway before it is sent.</summary>
    public static GameActions.Outcome List(SellOrder order, ushort saleSlot) =>
        GameActions.ListForSale(order, saleSlot);

    /// <summary>Asks the game to put a new asking price on one listing.</summary>
    public static GameActions.Outcome SetPrice(ushort slot, uint price) =>
        GameActions.Reprice(slot, price);
}
