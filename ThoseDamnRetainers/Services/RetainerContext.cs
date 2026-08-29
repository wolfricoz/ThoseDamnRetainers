using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Component.GUI;
using ThoseDamnRetainers.Models;

namespace ThoseDamnRetainers.Services;

/// <summary>
/// Answers what the rest of the plugin wants to know about the game world: are we standing at a
/// retainer with one of its windows open, which window, and whose retainer it is.
///
/// There is more than one window it can be. Whether the bags come up as one panel or several
/// depends on a UI setting, and selling on the market board is a different screen again — so the
/// panel has to be able to clip onto any of them.
/// </summary>
public sealed unsafe class RetainerContext
{
    /// <summary>
    /// Windows the panel can clip onto, in order of preference. The bag windows come first because
    /// they are the bigger, steadier target; the sell list is where you end up when repricing.
    /// </summary>
    public static readonly string[] AnchorAddons =
    [
        "InventoryRetainerLarge",
        "InventoryRetainer",
        "RetainerSellList",
    ];

    /// <summary>
    /// The bag windows specifically. Only these reset the panel when they close — the sell list
    /// coming and going should not throw away prices you have typed.
    /// </summary>
    public static readonly string[] InventoryAddons =
    [
        "InventoryRetainerLarge",
        "InventoryRetainer",
    ];

    private string lastLoggedAnchor = string.Empty;

    /// <summary>
    /// One of the retainer's windows is on screen. This is the one that says whether you are still
    /// at a retainer at all — it does not go false just because the client is between updates.
    /// </summary>
    public bool IsAddonOpen { get; private set; }

    /// <summary>
    /// The retainer's pages are loaded in memory. The client drops and refills these while a window
    /// is up, so a false here means "look again in a moment", never "the items are gone".
    /// </summary>
    public bool IsLoaded { get; private set; }

    /// <summary>Open with its bags readable: safe to plan a transfer against.</summary>
    public bool IsOpen => IsAddonOpen && IsLoaded;

    /// <summary>True when the window on screen is the market sell list rather than the bags.</summary>
    public bool IsMarketScreen { get; private set; }

    public string RetainerName { get; private set; } = string.Empty;

    public ulong RetainerId { get; private set; }

    /// <summary>Which window is currently in use, for the panel to clip onto.</summary>
    public string ActiveAddon { get; private set; } = string.Empty;

    public void Tick()
    {
        IsAddonOpen = false;
        IsLoaded = false;
        IsMarketScreen = false;
        ActiveAddon = string.Empty;

        if (!Svc.ClientState.IsLoggedIn) return;
        if (!TryGetAddon(out var addon, out var name)) return;
        if (!addon->IsVisible || !addon->IsReady) return;

        ActiveAddon = name;
        IsAddonOpen = true;
        IsMarketScreen = name == "RetainerSellList";

        // Which window is up is worth one line in the log: if the panel ever fails to appear on a
        // screen it should be on, this says whether the name was recognised at all.
        if (lastLoggedAnchor != name)
        {
            lastLoggedAnchor = name;
            Svc.Log.Information($"TDR: clipped onto {name}.");
        }

        // Crystals are left out of this check: a retainer holding none of them may never load that
        // container, and waiting on it would keep the panel shut forever.
        IsLoaded = InventoryScanner.AllLoaded(Bags.RetainerPages);

        var manager = RetainerManager.Instance();
        if (manager == null) return;

        var retainer = manager->GetActiveRetainer();
        if (retainer == null) return;

        RetainerId = retainer->RetainerId;
        RetainerName = retainer->NameString;
    }

    /// <summary>
    /// The window the panel clips onto, or null when there is none.
    ///
    /// Several of these can exist at once — the game keeps unused ones loaded but hidden — so a
    /// visible one always wins over merely the first one found.
    /// </summary>
    public bool TryGetAddon(out AtkUnitBase* addon, out string name)
    {
        AtkUnitBase* fallback = null;
        var fallbackName = string.Empty;

        foreach (var candidate in AnchorAddons)
        {
            var found = Svc.GameGui.GetAddonByName<AtkUnitBase>(candidate);
            if (found == null) continue;

            if (found->IsVisible && found->IsReady)
            {
                addon = found;
                name = candidate;
                return true;
            }

            if (fallback != null) continue;

            fallback = found;
            fallbackName = candidate;
        }

        addon = fallback;
        name = fallbackName;
        return fallback != null;
    }

    public bool TryGetAddon(out AtkUnitBase* addon) => TryGetAddon(out addon, out _);
}
