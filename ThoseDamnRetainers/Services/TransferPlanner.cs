using System;
using System.Collections.Generic;
using System.Linq;
using ThoseDamnRetainers.Models;

namespace ThoseDamnRetainers.Services;

/// <summary>
/// Decides what single request to send the game next, given what is actually lying in both sets of
/// bags right now.
///
/// It deliberately hands out one operation at a time rather than a finished script. The game only
/// gives us two primitives — move a whole slot, and peel an amount off a stack inside one container
/// without saying where it lands — so the result of each request has to be observed before the next
/// one can be chosen. Re-deciding from live state every time also makes a stale plan impossible.
///
/// Nothing in here touches Dalamud or the game, which is what makes it testable outside FFXIV.
/// </summary>
public static class TransferPlanner
{
    /// <summary>Merges duplicate lines, drops empty ones, keeps the order they were typed in.</summary>
    public static List<WishLine> Consolidate(IEnumerable<WishLine> wish)
    {
        var order = new List<(uint ItemId, bool Hq)>();
        var totals = new Dictionary<(uint, bool), int>();

        foreach (var line in wish)
        {
            if (line.Amount <= 0) continue;

            var key = (line.ItemId, line.Hq);
            if (!totals.ContainsKey(key))
            {
                totals[key] = 0;
                order.Add(key);
            }

            totals[key] += line.Amount;
        }

        return order.Select(k => new WishLine(k.ItemId, k.Hq, totals[k])).ToList();
    }

    /// <summary>
    /// The next request to send, or null when nothing on the list can be acted on. Amounts on the
    /// wish lines are what is <em>still</em> wanted, not what was originally asked for.
    /// </summary>
    public static Operation? Next(
        InventorySnapshot source,
        InventorySnapshot destination,
        IReadOnlyList<WishLine> wish,
        IStackLimits limits,
        PlannerOptions? options = null)
    {
        options ??= PlannerOptions.Default;

        foreach (var line in wish)
        {
            if (line.Amount <= 0) continue;

            var operation = PlanLine(source, destination, line, limits, options);
            if (operation is not null) return operation;
        }

        return null;
    }

    /// <summary>
    /// Dry-runs the whole wish list so the window can say up front how much work it is and what
    /// will not fit — far better than stranding a batch halfway through.
    /// </summary>
    public static Feasibility Check(
        InventorySnapshot source,
        InventorySnapshot destination,
        IReadOnlyList<WishLine> wish,
        IStackLimits limits,
        PlannerOptions? options = null)
    {
        options ??= PlannerOptions.Default;

        var lines = Consolidate(wish);
        if (lines.Count == 0) return Feasibility.Nothing with { FreeDestinationSlots = destination.FreeSlotCount };

        var remaining = lines.Select(l => l.Amount).ToArray();
        var wanted = remaining.Sum();

        var currentSource = source;
        var currentDestination = destination;
        var operations = 0;

        // A batch is bounded by the number of slots in play; this only guards against a bug
        // in the rules above turning into a hang.
        const int operationCap = 4000;

        while (operations < operationCap)
        {
            var outstanding = new List<WishLine>();
            for (var i = 0; i < lines.Count; i++)
                if (remaining[i] > 0)
                    outstanding.Add(lines[i] with { Amount = remaining[i] });

            if (outstanding.Count == 0) break;

            var operation = Next(currentSource, currentDestination, outstanding, limits, options);
            if (operation is null) break;

            (currentSource, currentDestination) = Simulate(currentSource, currentDestination, operation);
            operations++;

            if (operation.Kind != OperationKind.Move) continue;

            for (var i = 0; i < lines.Count; i++)
            {
                if (lines[i].ItemId != operation.ItemId || lines[i].Hq != operation.Hq) continue;
                remaining[i] -= operation.Amount;
                break;
            }
        }

        var shortfalls = new List<Shortfall>();
        for (var i = 0; i < lines.Count; i++)
        {
            if (remaining[i] <= 0) continue;

            var line = lines[i] with { Amount = remaining[i] };
            shortfalls.Add(new Shortfall(
                line.ItemId,
                line.Hq,
                remaining[i],
                Diagnose(currentSource, currentDestination, line, limits, options)));
        }

        return new Feasibility(
            operations,
            wanted - remaining.Where(r => r > 0).Sum(),
            currentDestination.FreeSlotCount,
            shortfalls);
    }

    /// <summary>
    /// Applies an operation to a pair of snapshots, so a whole batch can be worked out on paper.
    /// The split case assumes the game drops the new stack in the first free slot of the same
    /// container; the executor never relies on that assumption, it looks at what actually happened.
    /// </summary>
    public static (InventorySnapshot Source, InventorySnapshot Destination) Simulate(
        InventorySnapshot source,
        InventorySnapshot destination,
        Operation operation)
    {
        if (operation.Kind == OperationKind.Split)
        {
            if (source.SlotAt(operation.SrcBag, operation.SrcSlot) is not { } origin) return (source, destination);
            if (source.FirstEmptySlotIn(operation.SrcBag) is not { } landing) return (source, destination);

            var split = source
                .With(origin with { Quantity = origin.Quantity - operation.Amount })
                .With(landing with { ItemId = operation.ItemId, Hq = operation.Hq, Quantity = operation.Amount });

            return (split, destination);
        }

        if (source.SlotAt(operation.SrcBag, operation.SrcSlot) is not { } moving) return (source, destination);
        if (destination.SlotAt(operation.DstBag, operation.DstSlot) is not { } target) return (source, destination);

        var emptied = moving.Quantity <= operation.Amount
            ? SlotSnapshot.Empty(operation.SrcBag, operation.SrcSlot)
            : moving with { Quantity = moving.Quantity - operation.Amount };

        var filled = target.IsEmpty
            ? new SlotSnapshot(operation.DstBag, operation.DstSlot, operation.ItemId, operation.Hq, operation.Amount)
            : target with { Quantity = target.Quantity + operation.Amount };

        return (source.With(emptied), destination.With(filled));
    }

    // ------------------------------------------------------------------ rules

    private static Operation? PlanLine(
        InventorySnapshot source,
        InventorySnapshot destination,
        WishLine line,
        IStackLimits limits,
        PlannerOptions options)
    {
        var available = source.SlotsOf(line.ItemId, line.Hq).ToList();
        if (available.Count == 0) return null;

        var maxStack = Math.Max(1, limits.MaxStack(line.ItemId));

        // Crystals live in one fixed slot per type and that container cannot be split, so it is the
        // whole pile or nothing.
        if (available[0].IsFixed) return PlanFixedSlot(destination, available[0], line, maxStack);

        // Prefer shifting a whole slot: it is one request, and the fullest one that still fits
        // inside what is wanted makes the most progress per round trip.
        var whole = available
            .Where(s => s.Quantity <= line.Amount)
            .OrderByDescending(s => s.Quantity)
            .ThenBy(s => (uint)s.Bag)
            .ThenBy(s => s.Slot)
            .Cast<SlotSnapshot?>()
            .FirstOrDefault();

        if (whole is { } w)
        {
            return ChooseDestination(destination, line.ItemId, line.Hq, w.Quantity, maxStack, options) is { } target
                ? Operation.Move(line.ItemId, line.Hq, w, target, w.Quantity)
                : null;
        }

        // Everything left is a bigger stack than what is still wanted, so peel the remainder off
        // first. Splitting needs a free slot in the very container the stack sits in.
        var smallest = available
            .OrderBy(s => s.Quantity)
            .ThenBy(s => (uint)s.Bag)
            .ThenBy(s => s.Slot)
            .First();

        if (ChooseDestination(destination, line.ItemId, line.Hq, line.Amount, maxStack, options) is null) return null;
        if (source.FirstEmptySlotIn(smallest.Bag) is null) return null;

        return Operation.Split(line.ItemId, line.Hq, smallest, line.Amount);
    }

    private static Operation? PlanFixedSlot(
        InventorySnapshot destination,
        SlotSnapshot slot,
        WishLine line,
        int maxStack)
    {
        // Asking for part of a crystal pile is refused rather than quietly rounded up.
        if (line.Amount < slot.Quantity) return null;

        if (MirrorSlot(destination, slot) is not { } target) return null;
        if (!target.IsEmpty && maxStack - target.Quantity < slot.Quantity) return null;

        return Operation.Move(line.ItemId, line.Hq, slot, target, slot.Quantity);
    }

    /// <summary>
    /// The crystal slot on the other side that matches this one. Preference goes to whichever slot
    /// already holds that crystal type; the same index is the fallback for when the other side has
    /// none of it yet.
    /// </summary>
    private static SlotSnapshot? MirrorSlot(InventorySnapshot destination, SlotSnapshot slot)
    {
        var mirror = Bags.Mirror(slot.Bag);

        var holding = destination.SlotsOf(slot.ItemId, slot.Hq)
            .Where(s => s.Bag == mirror)
            .Cast<SlotSnapshot?>()
            .FirstOrDefault();

        return holding ?? destination.SlotAt(mirror, slot.Slot);
    }

    /// <summary>
    /// Where an amount can land. A matching stack with room for all of it is best — it costs no
    /// slot at all. Otherwise an empty slot, provided that does not eat into the reserve. A stack
    /// with only partial room is refused on purpose: merging into it would move some amount we did
    /// not choose.
    /// </summary>
    private static SlotSnapshot? ChooseDestination(
        InventorySnapshot destination,
        uint itemId,
        bool hq,
        int amount,
        int maxStack,
        PlannerOptions options)
    {
        if (maxStack > 1)
        {
            var merge = destination.SlotsOf(itemId, hq)
                .Where(s => !s.IsFixed && maxStack - s.Quantity >= amount)
                .OrderBy(s => maxStack - s.Quantity)
                .ThenBy(s => (uint)s.Bag)
                .ThenBy(s => s.Slot)
                .Cast<SlotSnapshot?>()
                .FirstOrDefault();

            if (merge is not null) return merge;
        }

        if (destination.FreeSlotCount <= options.ReserveDestinationSlots) return null;

        return destination.FirstEmptySlot();
    }

    private static ShortfallReason Diagnose(
        InventorySnapshot source,
        InventorySnapshot destination,
        WishLine line,
        IStackLimits limits,
        PlannerOptions options)
    {
        var available = source.SlotsOf(line.ItemId, line.Hq).ToList();
        if (available.Count == 0) return ShortfallReason.NotInStock;

        var maxStack = Math.Max(1, limits.MaxStack(line.ItemId));

        if (available[0].IsFixed)
            return line.Amount < available[0].Quantity
                ? ShortfallReason.WholeStackOnly
                : ShortfallReason.NoRoom;

        if (available.Any(s => s.Quantity <= line.Amount))
            return ShortfallReason.NoRoom;

        if (ChooseDestination(destination, line.ItemId, line.Hq, line.Amount, maxStack, options) is null)
            return ShortfallReason.NoRoom;

        return ShortfallReason.CannotSplit;
    }
}
