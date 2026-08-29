using System.Collections.Generic;

namespace ThoseDamnRetainers.Models;

/// <summary>One line of "move this many of this item", as typed into the window.</summary>
public sealed record WishLine(uint ItemId, bool Hq, int Amount);

/// <summary>A single request to send to the game. Never more than one of these is in flight.</summary>
public sealed record Operation(
    OperationKind Kind,
    uint ItemId,
    bool Hq,
    Bag SrcBag,
    ushort SrcSlot,
    Bag DstBag,
    ushort DstSlot,
    int Amount)
{
    public static Operation Move(uint itemId, bool hq, SlotSnapshot from, SlotSnapshot to, int amount) =>
        new(OperationKind.Move, itemId, hq, from.Bag, from.Slot, to.Bag, to.Slot, amount);

    /// <summary>The game picks where the peeled-off stack lands, so there is no destination here.</summary>
    public static Operation Split(uint itemId, bool hq, SlotSnapshot from, int amount) =>
        new(OperationKind.Split, itemId, hq, from.Bag, from.Slot, from.Bag, from.Slot, amount);
}

/// <summary>Something the wish list asks for that cannot be delivered, and why.</summary>
public sealed record Shortfall(uint ItemId, bool Hq, int Missing, ShortfallReason Reason);

/// <summary>
/// The result of dry-running a wish list against the current state: how much work it is, and
/// whatever will not fit. Shown under the list so a batch never strands halfway.
/// </summary>
public sealed record Feasibility(
    int Operations,
    int ItemsMoved,
    int FreeDestinationSlots,
    IReadOnlyList<Shortfall> Shortfalls)
{
    public static readonly Feasibility Nothing = new(0, 0, 0, []);

    public bool Ok => Shortfalls.Count == 0;

    public bool HasWork => Operations > 0;
}

/// <summary>Maximum stack size per item. Backed by the game's item sheet; a dictionary in the tests.</summary>
public interface IStackLimits
{
    int MaxStack(uint itemId);
}

/// <summary>Knobs that change what the planner is willing to do.</summary>
public sealed record PlannerOptions
{
    public static readonly PlannerOptions Default = new();

    /// <summary>
    /// Slots to leave empty on the receiving side. Merging onto a stack already there still counts
    /// as free, since it costs no slot — this only holds back the last few empty ones, so a batch
    /// cannot leave you with nowhere to put a quest reward.
    /// </summary>
    public int ReserveDestinationSlots { get; init; }
}
