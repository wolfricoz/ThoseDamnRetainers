using System;

namespace ThoseDamnRetainers.Models;

/// <summary>The verdict on a request the plugin is about to send the game.</summary>
public readonly record struct Verdict(bool Allowed, string Reason, int Amount)
{
    public static Verdict Ok(int amount = 0) => new(true, string.Empty, amount);

    public static Verdict No(string reason) => new(false, reason, 0);

    public bool Refused => !Allowed;
}

/// <summary>
/// Every limit the game's own interface would impose, written down in one place.
///
/// The functions this plugin calls enforce nothing. They will happily create a listing of nine
/// hundred, a price of zero, or a move out of a container no player can touch — states that cannot
/// be reached by playing the game, and exactly the kind of thing that gets an account actioned. So
/// the rules the interface applies have to be applied here instead, before anything is sent.
///
/// These are pure functions on purpose: they are the safety net, so they are tested without a game
/// anywhere near them.
/// </summary>
public static class Guards
{
    /// <summary>The most gil the market board accepts for one unit.</summary>
    public const uint MaxUnitPrice = 999_999_999;

    /// <summary>A retainer has twenty sale slots.</summary>
    public const int SaleSlots = 20;

    /// <summary>Containers this plugin is ever allowed to move things out of or into.</summary>
    public static bool IsTouchable(Bag bag) => bag is
        Bag.Inventory1 or Bag.Inventory2 or Bag.Inventory3 or Bag.Inventory4 or Bag.Crystals or
        Bag.RetainerPage1 or Bag.RetainerPage2 or Bag.RetainerPage3 or Bag.RetainerPage4 or
        Bag.RetainerPage5 or Bag.RetainerPage6 or Bag.RetainerPage7 or Bag.RetainerCrystals;

    /// <summary>Moving a whole slot from one container to another.</summary>
    public static Verdict Move(Bag source, ushort sourceSlot, Bag destination, ushort destinationSlot,
        int sourceSlotCount, int destinationSlotCount)
    {
        if (!IsTouchable(source)) return Verdict.No($"{source} is not a container this plugin may touch");
        if (!IsTouchable(destination)) return Verdict.No($"{destination} is not a container this plugin may touch");

        if (source == destination && sourceSlot == destinationSlot)
            return Verdict.No("a slot cannot be moved onto itself");

        if (sourceSlot >= sourceSlotCount) return Verdict.No($"slot {sourceSlot} is past the end of {source}");
        if (destinationSlot >= destinationSlotCount) return Verdict.No($"slot {destinationSlot} is past the end of {destination}");

        return Verdict.Ok();
    }

    /// <summary>Peeling an amount off a stack. Splitting off the whole stack, or more, is nonsense.</summary>
    public static Verdict Split(Bag bag, ushort slot, int amount, int slotCount, int held)
    {
        if (!IsTouchable(bag)) return Verdict.No($"{bag} is not a container this plugin may touch");
        if (Bags.IsFixedSlot(bag)) return Verdict.No("crystal containers cannot be split");
        if (slot >= slotCount) return Verdict.No($"slot {slot} is past the end of {bag}");

        if (amount <= 0) return Verdict.No("a split of nothing");
        if (held <= 0) return Verdict.No("that slot is empty");
        if (amount >= held) return Verdict.No($"cannot split {amount} off a stack of {held}");

        return Verdict.Ok(amount);
    }

    /// <summary>
    /// Putting a stack up for sale. The quantity is clamped down to what one listing may hold rather
    /// than refused, since that is what the sell dialog does; everything else is refused outright.
    /// </summary>
    public static Verdict Listing(Bag source, ushort sourceSlot, int quantity, int held, int maxStack,
        uint unitPrice, int saleSlot, int sourceSlotCount)
    {
        if (!IsTouchable(source)) return Verdict.No($"{source} is not a container this plugin may touch");
        if (sourceSlot >= sourceSlotCount) return Verdict.No($"slot {sourceSlot} is past the end of {source}");

        if (saleSlot < 0 || saleSlot >= SaleSlots) return Verdict.No($"sale slot {saleSlot} does not exist");

        if (unitPrice == 0) return Verdict.No("a price of zero");
        if (unitPrice > MaxUnitPrice) return Verdict.No($"a price above {MaxUnitPrice:N0}");

        if (quantity <= 0) return Verdict.No("a listing of nothing");
        if (held <= 0) return Verdict.No("that slot is empty");
        if (quantity > held) return Verdict.No($"only {held} are there, not {quantity}");

        var allowed = MarketLimits.Clamp(quantity, maxStack);
        if (allowed <= 0) return Verdict.No("nothing may be listed");

        return Verdict.Ok(allowed);
    }

    /// <summary>Changing the asking price on an existing listing.</summary>
    public static Verdict Reprice(int saleSlot, uint unitPrice, uint itemAtSlot)
    {
        if (saleSlot < 0 || saleSlot >= SaleSlots) return Verdict.No($"sale slot {saleSlot} does not exist");
        if (itemAtSlot == 0) return Verdict.No("there is no listing in that slot");

        if (unitPrice == 0) return Verdict.No("a price of zero");
        if (unitPrice > MaxUnitPrice) return Verdict.No($"a price above {MaxUnitPrice:N0}");

        return Verdict.Ok((int)Math.Min(unitPrice, int.MaxValue));
    }
}
