using System.Collections.Generic;

namespace ThoseDamnRetainers.Models;

/// <summary>
/// One thing the retainer has up for sale. Each listing is its own slot with its own price, which
/// is why an item that can only be listed one at a time turns into a row of near-identical entries
/// that all have to be repriced separately.
/// </summary>
public readonly record struct MarketListing(ushort Slot, uint ItemId, bool Hq, int Quantity, uint UnitPrice)
{
    public bool IsEmpty => ItemId == 0 || Quantity <= 0;

    /// <summary>What a buyer pays for the whole listing, before the market's own tax.</summary>
    public long Total => (long)UnitPrice * Quantity;
}

/// <summary>Every listing of the same item and quality, which is what gets repriced as a group.</summary>
public sealed record MarketGroup(uint ItemId, bool Hq, IReadOnlyList<MarketListing> Listings)
{
    public int Count => Listings.Count;

    public uint LowestPrice { get; init; }

    public uint HighestPrice { get; init; }

    /// <summary>True when the listings do not all carry the same price.</summary>
    public bool Mixed => LowestPrice != HighestPrice;
}

/// <summary>A price to put on one listing, worked out before anything is sent.</summary>
public readonly record struct PriceChange(ushort Slot, uint ItemId, bool Hq, uint From, uint To)
{
    public bool IsChange => From != To;
}
