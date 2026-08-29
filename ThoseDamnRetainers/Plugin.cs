using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using ThoseDamnRetainers.Models;
using ThoseDamnRetainers.Services;
using ThoseDamnRetainers.Windows;

namespace ThoseDamnRetainers;

public sealed class Plugin : IDalamudPlugin
{
    private const string CommandName = "/tdr";

    public static Configuration Config { get; private set; } = null!;

    private readonly WindowSystem windows = new("ThoseDamnRetainers");

    private readonly RetainerContext context;
    private readonly TransferQueue queue;
    private readonly PriceQueue prices;
    private readonly SellQueue sales;
    private readonly UniversalisClient universalis;

    private readonly TransferWindow panel;
    private readonly ConfigWindow configWindow;

    public Plugin(IDalamudPluginInterface pluginInterface)
    {
        pluginInterface.Create<Svc>();

        Config = Svc.PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        Config.Migrate();

        context = new RetainerContext();
        queue = new TransferQueue(context);
        prices = new PriceQueue(context);
        sales = new SellQueue(context);
        universalis = new UniversalisClient();

        panel = new TransferWindow(context, queue, prices, sales, universalis);
        configWindow = new ConfigWindow();

        windows.AddWindow(panel);
        windows.AddWindow(configWindow);

        Svc.PluginInterface.UiBuilder.Draw += windows.Draw;
        Svc.PluginInterface.UiBuilder.OpenConfigUi += OpenConfig;
        Svc.PluginInterface.UiBuilder.OpenMainUi += OpenConfig;

        Svc.Framework.Update += OnFrameworkUpdate;

        // The panel lives and dies with the retainer window rather than being toggled by hand.
        Svc.AddonLifecycle.RegisterListener(AddonEvent.PostSetup, RetainerContext.InventoryAddons, OnRetainerAddon);
        Svc.AddonLifecycle.RegisterListener(AddonEvent.PreFinalize, RetainerContext.InventoryAddons, OnRetainerAddon);

        Svc.Commands.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Open the settings for Those Damn Retainers. "
                        + "Use \"/tdr <list name>\" to apply and run a saved list at the open retainer.",
        });

        Svc.Log.Information("Those Damn Retainers loaded.");
    }

    public void Dispose()
    {
        Svc.PluginInterface.UiBuilder.Draw -= windows.Draw;
        Svc.PluginInterface.UiBuilder.OpenConfigUi -= OpenConfig;
        Svc.PluginInterface.UiBuilder.OpenMainUi -= OpenConfig;

        Svc.Framework.Update -= OnFrameworkUpdate;

        Svc.AddonLifecycle.UnregisterListener(OnRetainerAddon);

        Svc.Commands.RemoveHandler(CommandName);

        windows.RemoveAllWindows();

        universalis.Dispose();

        Config.Save();
    }

    // ------------------------------------------------------------------ loop

    private void OnFrameworkUpdate(Dalamud.Plugin.Services.IFramework framework)
    {
        context.Tick();
        queue.Tick();
        prices.Tick();
        sales.Tick();
        universalis.Tick();
        Config.Tick();

        // The panel follows whichever retainer window is up - bags or sell list - not whether the
        // bags happen to be loaded this instant.
        panel.IsOpen = context.IsAddonOpen;
    }

    /// <summary>
    /// Fires on both open and close. A batch never survives the window it was started from, and
    /// each visit starts with a clean panel rather than the last retainer's leftovers.
    /// </summary>
    private void OnRetainerAddon(AddonEvent type, AddonArgs args)
    {
        queue.Stop();
        prices.Stop();
        sales.Stop();
        panel.Reset();
    }

    // ------------------------------------------------------------------ commands

    /// <summary>
    /// The panel is not something you open — it belongs to the retainer window. So both the
    /// installer's "open" button and the cog lead to the settings.
    /// </summary>
    private void OpenConfig() => configWindow.Toggle();

    private void OnCommand(string command, string args)
    {
        var trimmed = args.Trim();

        if (trimmed.Length == 0 || trimmed.Equals("config", StringComparison.OrdinalIgnoreCase)
                                || trimmed.Equals("settings", StringComparison.OrdinalIgnoreCase))
        {
            configWindow.Toggle();
            return;
        }

        RunList(trimmed);
    }

    /// <summary>Applies a saved list and starts it, provided a retainer is actually open.</summary>
    private void RunList(string name)
    {
        var preset = Config.Presets.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

        if (preset is null)
        {
            Svc.Chat.PrintError($"[TDR] No saved list called \"{name}\".");
            return;
        }

        if (!context.IsOpen)
        {
            Svc.Chat.PrintError("[TDR] Open a retainer's inventory first.");
            return;
        }

        if (queue.IsRunning)
        {
            Svc.Chat.PrintError("[TDR] Still busy with the last batch.");
            return;
        }

        var wish = BuildWish(preset);

        if (wish.Count == 0)
        {
            Svc.Chat.Print($"[TDR] Nothing to move for \"{preset.Name}\".");
            return;
        }

        queue.Start(preset.Direction, wish);
    }

    private static List<WishLine> BuildWish(Preset preset)
    {
        var source = InventoryScanner.Scan(Bags.SourceFor(preset.Direction));
        var destination = InventoryScanner.Scan(Bags.DestinationFor(preset.Direction));

        var wish = new List<WishLine>();

        foreach (var line in preset.Lines)
        {
            var wanted = preset.Mode == PresetMode.TopUp
                ? line.Amount - destination.TotalOf(line.ItemId, line.Hq)
                : line.Amount;

            var take = Math.Min(wanted, source.TotalOf(line.ItemId, line.Hq));
            if (take > 0) wish.Add(new WishLine(line.ItemId, line.Hq, take));
        }

        return wish;
    }
}
