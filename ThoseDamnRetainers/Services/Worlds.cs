using System.Collections.Generic;
using FFXIVClientStructs.FFXIV.Client.Game;
using ThoseDamnRetainers.Models;

namespace ThoseDamnRetainers.Services;

/// <summary>Where to compare prices, and whose listings to ignore while doing it.</summary>
public static class Worlds
{
    /// <summary>The world or data centre name Universalis wants, or empty when not logged in.</summary>
    public static string ScopeName(PriceScope scope)
    {
        if (!Svc.Player.IsLoaded) return string.Empty;

        var world = Svc.Player.CurrentWorld.ValueNullable;
        if (world is not { } row) return string.Empty;

        if (scope == PriceScope.HomeWorld) return row.Name.ExtractText();

        var centre = row.DataCenter.ValueNullable;
        return centre is { } dc ? dc.Name.ExtractText() : row.Name.ExtractText();
    }

    /// <summary>
    /// Every retainer on this character. Their listings are excluded when working out the cheapest
    /// price, so a run of undercutting never chases its own tail.
    /// </summary>
    public static unsafe IReadOnlyList<string> OwnRetainers()
    {
        var names = new List<string>();

        var manager = RetainerManager.Instance();
        if (manager == null) return names;

        foreach (ref var retainer in manager->Retainers)
        {
            if (retainer.RetainerId == 0) continue;

            var name = retainer.NameString;
            if (!string.IsNullOrWhiteSpace(name)) names.Add(name);
        }

        return names;
    }
}
