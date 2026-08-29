using System;

namespace ThoseDamnRetainers.Models;

/// <summary>Why an item cannot go up for sale.</summary>
public enum SellRefusal
{
    /// <summary>It can.</summary>
    None,

    /// <summary>The item is flagged untradable, so it never reaches the market board.</summary>
    Untradable,

    /// <summary>It has no market board search category, which is the game's own way of saying no.</summary>
    NotOnTheMarket,

    /// <summary>Collectables go to a collectable turn-in, not the market.</summary>
    Collectable,

    /// <summary>Every one of the retainer's twenty sale slots is taken.</summary>
    NoSaleSlot,
}

/// <summary>How to price against whatever is already listed.</summary>
public enum PricingRule
{
    /// <summary>Ask exactly what the cheapest listing asks.</summary>
    MatchLowest,

    /// <summary>Ask a fixed number of gil less.</summary>
    UndercutGil,

    /// <summary>Ask a percentage less.</summary>
    UndercutPercent,
}

/// <summary>Which listings to compare against.</summary>
public enum PriceScope
{
    HomeWorld,
    DataCentre,
}

/// <summary>
/// The cheapest thing anyone else is asking for an item, and when that was last reported.
/// Universalis is crowd-sourced, so the age matters as much as the number.
/// </summary>
public sealed record MarketPrice(uint ItemId, bool Hq, uint Lowest, string World, DateTimeOffset Updated)
{
    public bool HasPrice => Lowest > 0;

    public TimeSpan Age => DateTimeOffset.UtcNow - Updated;
}

/// <summary>One stack in the retainer's bags, considered for sale.</summary>
public sealed record SellCandidate(
    Bag Bag,
    ushort Slot,
    uint ItemId,
    bool Hq,
    int Quantity,
    SellRefusal Refusal)
{
    public bool CanSell => Refusal == SellRefusal.None;
}

/// <summary>One listing to create: this stack, this many, at this price.</summary>
public sealed record SellOrder(
    Bag Bag,
    ushort Slot,
    uint ItemId,
    bool Hq,
    int Quantity,
    uint UnitPrice)
{
    public long Total => (long)UnitPrice * Quantity;
}

/// <summary>
/// How much may go into a single market board listing.
///
/// The sell dialog will not let you put more than ninety-nine of something up at once, whatever the
/// stack size is — crystals and shards being the exception, which list in far larger amounts. The
/// game function this plugin calls does not enforce that, so a stack of several hundred went up as
/// one listing: a state no player could reach through the interface, and not one to leave lying
/// around on an account.
/// </summary>
public static class MarketLimits
{
    public const int PerListing = 99;

    /// <summary>
    /// Crystals are told apart by their stack size rather than a category id: nothing else in the
    /// game stacks past 999, and a number is steadier than a row id or a translated name.
    /// </summary>
    public static bool IsCrystal(int maxStack) => maxStack > 999;

    public static int MaxListing(int maxStack)
    {
        var stack = Math.Max(1, maxStack);
        return IsCrystal(stack) ? stack : Math.Min(stack, PerListing);
    }

    public static int Clamp(int quantity, int maxStack) =>
        Math.Clamp(quantity, 0, MaxListing(maxStack));
}

/// <summary>Works out what to ask, given what everyone else is asking.</summary>
public static class Pricing
{
    /// <summary>
    /// The asking price for an item. Never returns zero or less — a listing at nothing would be
    /// bought instantly and is the single most expensive mistake this could make.
    /// </summary>
    public static uint Apply(uint lowest, PricingRule rule, int undercutGil, float undercutPercent)
    {
        if (lowest == 0) return 0;

        var price = rule switch
        {
            PricingRule.MatchLowest => (long)lowest,
            PricingRule.UndercutGil => (long)lowest - Math.Max(0, undercutGil),
            PricingRule.UndercutPercent => (long)Math.Floor(lowest * (1.0 - Math.Clamp(undercutPercent, 0f, 99f) / 100.0)),
            _ => (long)lowest,
        };

        return (uint)Math.Clamp(price, 1L, uint.MaxValue);
    }
}
