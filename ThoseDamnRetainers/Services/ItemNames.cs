using System.Collections.Generic;
using Dalamud.Game.Text;
using Lumina.Excel.Sheets;
using ThoseDamnRetainers.Models;

namespace ThoseDamnRetainers.Services;

/// <summary>
/// Names, icons, stack sizes and categories out of the game's item sheet, looked up once per item
/// and kept. The list redraws every frame, so this must not hit Lumina on every row.
/// </summary>
public static class ItemNames
{
    public sealed record Entry(
        uint ItemId,
        string Name,
        ushort Icon,
        int MaxStack,
        bool CanBeHq,
        uint CategoryId,
        string Category);

    private static readonly Dictionary<uint, Entry> Cache = new();

    private static readonly Dictionary<uint, string> CategoryNames = new();

    private static readonly Entry Unknown = new(0, "?", 0, 1, false, 0, string.Empty);

    public static Entry Get(uint itemId)
    {
        if (itemId == 0) return Unknown;
        if (Cache.TryGetValue(itemId, out var cached)) return cached;

        var entry = Unknown with { ItemId = itemId, Name = $"#{itemId}" };

        var sheet = Svc.Data.GetExcelSheet<Item>();
        if (sheet is not null && sheet.TryGetRow(itemId, out var row))
        {
            var name = row.Name.ExtractText();
            var categoryId = row.ItemUICategory.RowId;

            entry = new Entry(
                itemId,
                string.IsNullOrWhiteSpace(name) ? $"#{itemId}" : name,
                row.Icon,
                row.StackSize == 0 ? 1 : (int)row.StackSize,
                row.CanBeHq,
                categoryId,
                CategoryName(categoryId));
        }

        Cache[itemId] = entry;
        return entry;
    }

    /// <summary>The item's name, with the game's own high-quality glyph appended when it applies.</summary>
    public static string NameOf(uint itemId, bool hq)
    {
        var entry = Get(itemId);
        return hq ? entry.Name + " " + SeIconChar.HighQuality.ToIconString() : entry.Name;
    }

    private static string CategoryName(uint categoryId)
    {
        if (categoryId == 0) return string.Empty;
        if (CategoryNames.TryGetValue(categoryId, out var cached)) return cached;

        var name = string.Empty;

        var sheet = Svc.Data.GetExcelSheet<ItemUICategory>();
        if (sheet is not null && sheet.TryGetRow(categoryId, out var row))
            name = row.Name.ExtractText();

        CategoryNames[categoryId] = name;
        return name;
    }

    /// <summary>The planner's view of stack sizes.</summary>
    public sealed class Limits : IStackLimits
    {
        public static readonly Limits Instance = new();

        public int MaxStack(uint itemId) => Get(itemId).MaxStack;
    }
}
