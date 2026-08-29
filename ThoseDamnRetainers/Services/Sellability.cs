using System.Collections.Generic;
using Lumina.Excel.Sheets;
using ThoseDamnRetainers.Models;

namespace ThoseDamnRetainers.Services;

/// <summary>
/// Whether an item is allowed on the market board at all.
///
/// Two flags in the item sheet settle it. <c>IsUntradable</c> is the obvious one. The quieter one is
/// the market board search category: an item with none has no place to be listed under, which is the
/// game's own way of saying it does not go on the market — that covers gear you have bound, quest
/// items, and everything else the sell dialog would simply refuse.
/// </summary>
public static class Sellability
{
    private static readonly Dictionary<uint, SellRefusal> Cache = new();

    public static SellRefusal Check(uint itemId)
    {
        if (itemId == 0) return SellRefusal.NotOnTheMarket;
        if (Cache.TryGetValue(itemId, out var cached)) return cached;

        var refusal = SellRefusal.NotOnTheMarket;

        var sheet = Svc.Data.GetExcelSheet<Item>();
        if (sheet is not null && sheet.TryGetRow(itemId, out var row))
        {
            if (row.IsUntradable) refusal = SellRefusal.Untradable;
            else if (row.AlwaysCollectable) refusal = SellRefusal.Collectable;
            else if (row.ItemSearchCategory.RowId == 0) refusal = SellRefusal.NotOnTheMarket;
            else refusal = SellRefusal.None;
        }

        Cache[itemId] = refusal;
        return refusal;
    }

    public static bool CanSell(uint itemId) => Check(itemId) == SellRefusal.None;

    public static string Explain(SellRefusal refusal) => refusal switch
    {
        SellRefusal.None => string.Empty,
        SellRefusal.Untradable => "untradable",
        SellRefusal.NotOnTheMarket => "not sold on the market board",
        SellRefusal.Collectable => "a collectable",
        SellRefusal.NoSaleSlot => "no free sale slot",
        _ => "cannot be sold",
    };
}
