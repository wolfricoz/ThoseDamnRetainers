using System;
using System.Collections.Generic;
using Dalamud.Configuration;
using ThoseDamnRetainers.Models;

namespace ThoseDamnRetainers.Services;

/// <summary>
/// Preferences and saved lists.
///
/// Saving is debounced for the same reason as in Those Damn Bartenders: sliders and text fields
/// report a change every frame, so the UI calls <see cref="MarkDirty"/> and <see cref="Tick"/>
/// writes once things settle.
/// </summary>
[Serializable]
public class Configuration : IPluginConfiguration
{
    public const int CurrentVersion = 1;

    private const int DebounceMs = 800;

    private bool dirty;
    private long dirtyAtTick;

    public int Version { get; set; } = CurrentVersion;

    // ---------------------------------------------------------------- docking

    /// <summary>Which side of the retainer window the panel sits on.</summary>
    public DockSide Side { get; set; } = DockSide.Right;

    /// <summary>Space between the game window and the panel, in screen pixels.</summary>
    public float DockGap { get; set; } = 8f;

    /// <summary>Panel width in screen pixels, before the game's UI scale is applied.</summary>
    public float PanelWidth { get; set; } = 420f;

    /// <summary>
    /// Panel height, used only when docked underneath. On the left or right it simply matches the
    /// retainer window, which is what makes it look attached rather than merely nearby.
    /// </summary>
    public float PanelHeight { get; set; } = 320f;

    /// <summary>Match the game's UI scale, so the panel keeps lining up at anything but 100%.</summary>
    public bool FollowGameScale { get; set; } = true;

    // ---------------------------------------------------------------- transfers

    /// <summary>
    /// Pause between one request landing and the next going out. Every move is a round trip to the
    /// server; going too fast is how a client ends up showing items it no longer has.
    /// </summary>
    public int StepDelayMs { get; set; } = 400;

    /// <summary>How long to wait for a request to visibly land before counting it as failed.</summary>
    public int StepTimeoutMs { get; set; } = 3000;

    /// <summary>
    /// Slots to leave empty in your own bags when retrieving. Off by default; set it and a batch
    /// will stop short rather than fill your last slot.
    /// </summary>
    public int KeepFreeSlots { get; set; }

    /// <summary>Print a line in chat when a batch finishes.</summary>
    public bool ReportToChat { get; set; } = true;

    /// <summary>Keep the amounts typed in when the retainer window closes and reopens.</summary>
    public bool RememberAmounts { get; set; }

    // ---------------------------------------------------------------- market

    /// <summary>
    /// Set once you have watched a repriced listing actually change in game. Until then every batch
    /// sends one change and stops, so an assumption that turns out to be wrong costs one listing.
    /// </summary>
    public bool MarketPricingProven { get; set; }

    /// <summary>
    /// Shortest and longest pause between two price changes. Repricing goes through a different
    /// game function than moving items, so it gets its own pacing — and a range rather than a fixed
    /// number, so a long run does not land on the exact same interval every time.
    /// </summary>
    public int PriceDelayMinMs { get; set; } = 400;

    public int PriceDelayMaxMs { get; set; } = 500;

    /// <summary>As <see cref="MarketPricingProven"/>, but for putting items up for sale.</summary>
    public bool MarketListingProven { get; set; }

    // ---------------------------------------------------------------- pricing

    public PricingRule Rule { get; set; } = PricingRule.UndercutGil;

    /// <summary>Gil to go under the cheapest listing when <see cref="PricingRule.UndercutGil"/> is used.</summary>
    public int UndercutGil { get; set; } = 1;

    /// <summary>Percentage to go under when <see cref="PricingRule.UndercutPercent"/> is used.</summary>
    public float UndercutPercent { get; set; } = 5f;

    public PriceScope Scope { get; set; } = PriceScope.HomeWorld;

    /// <summary>
    /// Refuse to price anything below this. A crowd-sourced number that has gone stale, or a market
    /// somebody has crashed, should not quietly turn a valuable stack into pocket change.
    /// </summary>
    public int MinimumPrice { get; set; } = 1;

    /// <summary>Warn when the cheapest listing was last reported longer ago than this.</summary>
    public int StalePriceHours { get; set; } = 24;

    /// <summary>Applies the configured rule to a lowest-listing price.</summary>
    public uint PriceFrom(uint lowest)
    {
        var price = Pricing.Apply(lowest, Rule, UndercutGil, UndercutPercent);
        return price == 0 ? 0u : Math.Max(price, (uint)Math.Max(1, MinimumPrice));
    }

    /// <summary>A pause to wait before sending the next price change.</summary>
    public int NextPriceDelay()
    {
        var low = Math.Clamp(PriceDelayMinMs, 50, 5000);
        var high = Math.Clamp(PriceDelayMaxMs, low, 5000);

        return low == high ? low : Random.Shared.Next(low, high + 1);
    }

    // ---------------------------------------------------------------- lists

    public List<Preset> Presets { get; set; } = [];

    /// <summary>
    /// The slot reserve only makes sense for your own bags, so it applies when retrieving and not
    /// when stowing — nobody is worried about a retainer being too full to accept a quest reward.
    /// </summary>
    public PlannerOptions PlannerOptionsFor(TransferDirection direction) =>
        direction == TransferDirection.Retrieve && KeepFreeSlots > 0
            ? new PlannerOptions { ReserveDestinationSlots = KeepFreeSlots }
            : PlannerOptions.Default;

    // ---------------------------------------------------------------- persistence

    public void MarkDirty()
    {
        dirty = true;
        dirtyAtTick = Environment.TickCount64;
    }

    /// <summary>Called every frame. Writes once the debounce window has elapsed.</summary>
    public void Tick()
    {
        if (!dirty) return;
        if (Environment.TickCount64 - dirtyAtTick < DebounceMs) return;
        Save();
    }

    /// <summary>Writes immediately. Use for list edits and shutdown.</summary>
    public void Save()
    {
        dirty = false;

        try
        {
            Svc.PluginInterface.SavePluginConfig(this);
        }
        catch (Exception ex)
        {
            Svc.Log.Error(ex, "TDR: failed to save the configuration.");
            dirty = true; // retry on the next tick rather than losing the change
        }
    }

    public void Migrate()
    {
        StepDelayMs = Math.Clamp(StepDelayMs, 25, 3000);
        StepTimeoutMs = Math.Clamp(StepTimeoutMs, 1000, 10000);
        DockGap = Math.Clamp(DockGap, 0f, 200f);
        PanelWidth = Math.Clamp(PanelWidth, 240f, 900f);
        PanelHeight = Math.Clamp(PanelHeight, 160f, 1200f);
        KeepFreeSlots = Math.Clamp(KeepFreeSlots, 0, 100);
        PriceDelayMinMs = Math.Clamp(PriceDelayMinMs, 50, 5000);
        PriceDelayMaxMs = Math.Clamp(PriceDelayMaxMs, PriceDelayMinMs, 5000);
        UndercutGil = Math.Clamp(UndercutGil, 0, 1_000_000);
        UndercutPercent = Math.Clamp(UndercutPercent, 0f, 99f);
        MinimumPrice = Math.Clamp(MinimumPrice, 1, 999_999_999);
        StalePriceHours = Math.Clamp(StalePriceHours, 1, 720);

        Presets ??= [];
        foreach (var preset in Presets)
            preset.Lines ??= [];

        Version = CurrentVersion;
    }
}
