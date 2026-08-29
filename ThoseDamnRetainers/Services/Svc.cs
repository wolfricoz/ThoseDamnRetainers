using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace ThoseDamnRetainers.Services;

/// <summary>
/// Dalamud service locator. Populated once from <c>PluginInterface.Create&lt;Svc&gt;()</c>
/// so the rest of the plugin can reach services without threading them through constructors.
/// </summary>
public class Svc
{
    [PluginService] public static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] public static ICommandManager Commands { get; private set; } = null!;
    [PluginService] public static IChatGui Chat { get; private set; } = null!;
    [PluginService] public static IFramework Framework { get; private set; } = null!;
    [PluginService] public static IPluginLog Log { get; private set; } = null!;
    [PluginService] public static IClientState ClientState { get; private set; } = null!;
    [PluginService] public static ICondition Condition { get; private set; } = null!;
    [PluginService] public static IDataManager Data { get; private set; } = null!;

    /// <summary>Finds the retainer inventory addon we clip onto, and tells us when the UI is hidden.</summary>
    [PluginService] public static IGameGui GameGui { get; private set; } = null!;

    /// <summary>Opens and closes the panel in step with the retainer window.</summary>
    [PluginService] public static IAddonLifecycle AddonLifecycle { get; private set; } = null!;

    /// <summary>Which world we are on, for looking up market prices against the right listings.</summary>
    [PluginService] public static IPlayerState Player { get; private set; } = null!;

    /// <summary>Item icons in the list.</summary>
    [PluginService] public static ITextureProvider Textures { get; private set; } = null!;
}
