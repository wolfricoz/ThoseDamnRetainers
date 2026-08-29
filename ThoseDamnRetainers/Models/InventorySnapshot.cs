using System.Collections.Generic;
using System.Linq;

namespace ThoseDamnRetainers.Models;

/// <summary>One inventory slot as it looked at the moment of the scan.</summary>
public readonly record struct SlotSnapshot(Bag Bag, ushort Slot, uint ItemId, bool Hq, int Quantity)
{
    public static SlotSnapshot Empty(Bag bag, ushort slot) => new(bag, slot, 0, false, 0);

    public bool IsEmpty => ItemId == 0 || Quantity <= 0;

    public bool Holds(uint itemId, bool hq) => !IsEmpty && ItemId == itemId && Hq == hq;

    /// <summary>A crystal slot: fixed to one type, and never somewhere to put anything else.</summary>
    public bool IsFixed => Bags.IsFixedSlot(Bag);
}

/// <summary>One container, with every slot in it — empty ones included, because we need to find them.</summary>
public sealed record BagSnapshot(Bag Bag, IReadOnlyList<SlotSnapshot> Slots);

/// <summary>
/// A side of the transfer — either your bags or the retainer's pages — frozen at one instant.
/// Immutable, so the planner can look ahead by simulating moves onto copies of it.
/// </summary>
public sealed class InventorySnapshot
{
    public static readonly InventorySnapshot Empty = new([]);

    public InventorySnapshot(IReadOnlyList<BagSnapshot> containers) => Containers = containers;

    public IReadOnlyList<BagSnapshot> Containers { get; }

    public IEnumerable<SlotSnapshot> AllSlots => Containers.SelectMany(b => b.Slots);

    public IEnumerable<SlotSnapshot> FilledSlots => AllSlots.Where(s => !s.IsEmpty);

    /// <summary>
    /// Slots that can take anything. An empty crystal slot is not free space — nothing but that one
    /// crystal type will ever go in it — so it is excluded from every count and every search.
    /// </summary>
    public IEnumerable<SlotSnapshot> FlexibleSlots =>
        Containers.Where(b => !Bags.IsFixedSlot(b.Bag)).SelectMany(b => b.Slots);

    public int FreeSlotCount => FlexibleSlots.Count(s => s.IsEmpty);

    public bool HasAnyBag => Containers.Count > 0;

    public IEnumerable<SlotSnapshot> SlotsOf(uint itemId, bool hq) =>
        FilledSlots.Where(s => s.Holds(itemId, hq));

    public int TotalOf(uint itemId, bool hq) =>
        SlotsOf(itemId, hq).Sum(s => s.Quantity);

    /// <summary>One specific slot, or null when that container is not in this snapshot.</summary>
    public SlotSnapshot? SlotAt(Bag bag, ushort slot) =>
        Containers.FirstOrDefault(b => b.Bag == bag)?.Slots
            .Where(s => s.Slot == slot)
            .Cast<SlotSnapshot?>()
            .FirstOrDefault();

    /// <summary>
    /// How many separate stacks of an item sit in one container. Used to spot a split landing:
    /// the total is unchanged, but there is one stack more than there was.
    /// </summary>
    public int StackCountIn(Bag bag, uint itemId, bool hq) =>
        Containers.FirstOrDefault(b => b.Bag == bag)?.Slots.Count(s => s.Holds(itemId, hq)) ?? 0;

    public SlotSnapshot? FirstEmptySlot() =>
        FlexibleSlots.Where(s => s.IsEmpty).Cast<SlotSnapshot?>().FirstOrDefault();

    /// <summary>Where a split could land. Never a crystal container: those have no spare slots.</summary>
    public SlotSnapshot? FirstEmptySlotIn(Bag bag)
    {
        if (Bags.IsFixedSlot(bag)) return null;

        return Containers.FirstOrDefault(b => b.Bag == bag)?.Slots
            .Where(s => s.IsEmpty).Cast<SlotSnapshot?>().FirstOrDefault();
    }

    /// <summary>
    /// Everything in here rolled up per item, which is what the list in the window is drawn from.
    /// </summary>
    public IReadOnlyList<ItemHolding> Rollup()
    {
        return FilledSlots
            .GroupBy(s => (s.ItemId, s.Hq))
            .Select(g => new ItemHolding(
                g.Key.ItemId,
                g.Key.Hq,
                g.Sum(s => s.Quantity),
                g.Count(),
                g.Any(s => s.IsFixed)))
            .ToList();
    }

    /// <summary>Returns a copy with one slot replaced. Used by the planner to look ahead.</summary>
    public InventorySnapshot With(SlotSnapshot updated)
    {
        var containers = new List<BagSnapshot>(Containers.Count);

        foreach (var container in Containers)
        {
            if (container.Bag != updated.Bag)
            {
                containers.Add(container);
                continue;
            }

            var slots = container.Slots.ToArray();
            for (var i = 0; i < slots.Length; i++)
            {
                if (slots[i].Slot != updated.Slot) continue;
                slots[i] = updated;
                break;
            }

            containers.Add(new BagSnapshot(container.Bag, slots));
        }

        return new InventorySnapshot(containers);
    }
}

/// <summary>One item type, totalled across every slot holding it.</summary>
public sealed record ItemHolding(uint ItemId, bool Hq, int Total, int Stacks, bool FixedSlot);
