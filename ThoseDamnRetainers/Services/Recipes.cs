using System;
using System.Collections.Generic;
using System.Linq;
using Lumina.Excel.Sheets;

namespace ThoseDamnRetainers.Services;

/// <summary>
/// Turns a craft into a shopping list.
///
/// The recipe sheet is thousands of rows and gets searched on every keystroke, so it is flattened
/// once into a plain list of what we actually need — result name, job, and the ingredients — and
/// searched from there.
/// </summary>
public static class Recipes
{
    public sealed record Ingredient(uint ItemId, int Amount);

    public sealed record Entry(
        uint RecipeId,
        uint ResultItemId,
        string ResultName,
        string Job,
        int Yield,
        IReadOnlyList<Ingredient> Ingredients);

    private static List<Entry>? all;

    /// <summary>
    /// Every craftable recipe, built on first use. Around ten thousand rows, so this costs a moment
    /// the first time the recipe box is opened and nothing afterwards.
    /// </summary>
    public static IReadOnlyList<Entry> All => all ??= Build();

    /// <summary>Recipes whose result name contains the search text, best (shortest) matches first.</summary>
    public static IReadOnlyList<Entry> Search(string text, int limit = 40)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Trim().Length < 2) return [];

        var needle = text.Trim();

        return All
            .Where(r => r.ResultName.Contains(needle, StringComparison.OrdinalIgnoreCase))
            .OrderBy(r => r.ResultName.StartsWith(needle, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(r => r.ResultName.Length)
            .ThenBy(r => r.ResultName, StringComparer.OrdinalIgnoreCase)
            .Take(limit)
            .ToList();
    }

    /// <summary>
    /// What a number of crafts needs. Note this is one level deep on purpose: it asks for the
    /// recipe's own ingredients, not for the ingredients of those ingredients. Sub-crafts are a
    /// different decision — you may well already have the intermediates.
    /// </summary>
    public static IReadOnlyList<Ingredient> For(Entry recipe, int crafts)
    {
        var runs = Math.Max(1, crafts);

        return recipe.Ingredients
            .Select(i => new Ingredient(i.ItemId, i.Amount * runs))
            .ToList();
    }

    /// <summary>How many runs it takes to end up with a given number of the result.</summary>
    public static int RunsFor(Entry recipe, int wanted) =>
        recipe.Yield <= 1 ? Math.Max(1, wanted) : (int)Math.Ceiling(wanted / (double)recipe.Yield);

    private static List<Entry> Build()
    {
        var result = new List<Entry>();

        var sheet = Svc.Data.GetExcelSheet<Recipe>();
        if (sheet is null) return result;

        foreach (var row in sheet)
        {
            var resultItem = row.ItemResult.RowId;
            if (resultItem == 0) continue;

            var ingredients = new List<Ingredient>();

            for (var i = 0; i < row.Ingredient.Count && i < row.AmountIngredient.Count; i++)
            {
                var itemId = row.Ingredient[i].RowId;
                var amount = row.AmountIngredient[i];

                if (itemId == 0 || amount == 0) continue;

                ingredients.Add(new Ingredient(itemId, amount));
            }

            if (ingredients.Count == 0) continue;

            var name = ItemNames.Get(resultItem).Name;
            if (string.IsNullOrWhiteSpace(name)) continue;

            result.Add(new Entry(
                row.RowId,
                resultItem,
                name,
                JobName(row.CraftType.RowId),
                Math.Max(1, (int)row.AmountResult),
                ingredients));
        }

        return result;
    }

    private static string JobName(uint craftType) => craftType switch
    {
        0 => "CRP",
        1 => "BSM",
        2 => "ARM",
        3 => "GSM",
        4 => "LTW",
        5 => "WVR",
        6 => "ALC",
        7 => "CUL",
        _ => string.Empty,
    };
}
