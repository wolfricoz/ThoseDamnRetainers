using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using ThoseDamnRetainers.Models;
using ThoseDamnRetainers.Services;

namespace ThoseDamnRetainers.Windows;

public sealed class ConfigWindow : Window
{
    public ConfigWindow() : base("Those Damn Retainers - settings###TdrConfig")
    {
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(380, 260),
            MaximumSize = new Vector2(900, 900),
        };
    }

    public override void Draw()
    {
        var config = Plugin.Config;

        ImGui.TextDisabled("Where the panel sits");
        ImGui.Separator();

        var side = (int)config.Side;
        if (ImGui.Combo("Dock to the", ref side, "Right of the retainer window\0Left of it\0Underneath it\0"))
        {
            config.Side = (DockSide)side;
            config.MarkDirty();
        }

        var gap = config.DockGap;
        if (ImGui.SliderFloat("Gap", ref gap, 0f, 60f, "%.0f px"))
        {
            config.DockGap = gap;
            config.MarkDirty();
        }

        var width = config.PanelWidth;
        if (ImGui.SliderFloat("Width", ref width, 240f, 900f, "%.0f px"))
        {
            config.PanelWidth = width;
            config.MarkDirty();
        }

        if (config.Side == DockSide.Below)
        {
            var height = config.PanelHeight;
            if (ImGui.SliderFloat("Height", ref height, 160f, 900f, "%.0f px"))
            {
                config.PanelHeight = height;
                config.MarkDirty();
            }
        }

        var follow = config.FollowGameScale;
        if (ImGui.Checkbox("Match the game's UI scale", ref follow))
        {
            config.FollowGameScale = follow;
            config.MarkDirty();
        }

        ImGui.Spacing();
        ImGui.TextDisabled("Moving items");
        ImGui.Separator();

        var delay = config.StepDelayMs;
        if (ImGui.SliderInt("Pause between moves", ref delay, 25, 3000, "%d ms"))
        {
            config.StepDelayMs = Math.Clamp(delay, 25, 3000);
            config.MarkDirty();
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("How long to wait after one move has visibly landed before sending the "
                           + "next. Every move is a round trip to the server, so lower is faster but "
                           + "pushes harder; if a batch starts stalling, raise this first.\n\n"
                           + "Ctrl+click the slider to type an exact number.");

        var timeout = config.StepTimeoutMs;
        if (ImGui.SliderInt("Give up on a move after", ref timeout, 1000, 10000, "%d ms"))
        {
            config.StepTimeoutMs = timeout;
            config.MarkDirty();
        }

        var keepFree = config.KeepFreeSlots;
        if (ImGui.SliderInt("Keep free in my bags", ref keepFree, 0, 20, "%d slots"))
        {
            config.KeepFreeSlots = Math.Clamp(keepFree, 0, 20);
            config.MarkDirty();
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Retrieving stops short rather than filling these last slots, so you are "
                           + "never left with nowhere to put a quest reward. Topping up a stack that "
                           + "is already in your bags costs no slot and is always allowed.\n\n"
                           + "Does not apply when stowing.");

        var report = config.ReportToChat;
        if (ImGui.Checkbox("Report the result in chat", ref report))
        {
            config.ReportToChat = report;
            config.MarkDirty();
        }

        var remember = config.RememberAmounts;
        if (ImGui.Checkbox("Keep typed amounts when the retainer closes", ref remember))
        {
            config.RememberAmounts = remember;
            config.MarkDirty();
        }

        ImGui.Spacing();
        ImGui.TextDisabled("Pricing");
        ImGui.Separator();

        var scope = (int)config.Scope;
        if (ImGui.Combo("Compare against", ref scope, "My own world\0The whole data centre\0"))
        {
            config.Scope = (PriceScope)scope;
            config.MarkDirty();
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Buyers can travel, so the data centre is the truer competition - but it "
                           + "usually pushes prices lower.");

        var rule = (int)config.Rule;
        if (ImGui.Combo("Price at", ref rule,
                "Exactly the cheapest listing\0A fixed amount under it\0A percentage under it\0"))
        {
            config.Rule = (PricingRule)rule;
            config.MarkDirty();
        }

        if (config.Rule == PricingRule.UndercutGil)
        {
            var gil = config.UndercutGil;
            if (ImGui.InputInt("Gil under", ref gil))
            {
                config.UndercutGil = Math.Clamp(gil, 0, 1_000_000);
                config.MarkDirty();
            }
        }
        else if (config.Rule == PricingRule.UndercutPercent)
        {
            var percent = config.UndercutPercent;
            if (ImGui.SliderFloat("Percent under", ref percent, 0f, 50f, "%.1f%%"))
            {
                config.UndercutPercent = Math.Clamp(percent, 0f, 99f);
                config.MarkDirty();
            }
        }

        var floor = config.MinimumPrice;
        if (ImGui.InputInt("Never below", ref floor))
        {
            config.MinimumPrice = Math.Clamp(floor, 1, 999_999_999);
            config.MarkDirty();
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("A floor under every computed price. Market data is uploaded by other "
                           + "players and can be stale or distorted; this stops a bad number turning "
                           + "a valuable stack into pocket change.");

        var stale = config.StalePriceHours;
        if (ImGui.SliderInt("Call prices stale after", ref stale, 1, 168, "%d h"))
        {
            config.StalePriceHours = Math.Clamp(stale, 1, 720);
            config.MarkDirty();
        }

        ImGui.Spacing();
        ImGui.TextWrapped("Prices come from universalis.app, which other players' clients upload to. "
                        + "Your own retainers are left out of the comparison so a run of undercutting "
                        + "never chases its own tail.");

        ImGui.Spacing();
        ImGui.TextDisabled("Repricing");
        ImGui.Separator();

        var low = config.PriceDelayMinMs;
        if (ImGui.SliderInt("Shortest pause", ref low, 50, 3000, "%d ms"))
        {
            config.PriceDelayMinMs = Math.Clamp(low, 50, 3000);
            config.PriceDelayMaxMs = Math.Max(config.PriceDelayMaxMs, config.PriceDelayMinMs);
            config.MarkDirty();
        }

        var high = config.PriceDelayMaxMs;
        if (ImGui.SliderInt("Longest pause", ref high, 50, 3000, "%d ms"))
        {
            config.PriceDelayMaxMs = Math.Clamp(high, config.PriceDelayMinMs, 3000);
            config.MarkDirty();
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Each price change waits a random amount between these two before the "
                           + "next goes out, so a long run does not land on the same interval every "
                           + "time. Set both to the same number for a fixed pause.");

        if (config.MarketPricingProven || config.MarketListingProven)
        {
            ImGui.Spacing();
            if (ImGui.Button("Ask me again on the next batch"))
            {
                config.MarketPricingProven = false;
                config.MarketListingProven = false;
                config.Save();
            }

            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Goes back to doing one listing and stopping, for both repricing and "
                               + "putting things up for sale, so you can check it took before the "
                               + "rest is sent.");
        }

        ImGui.Spacing();
        ImGui.TextDisabled("Not handled here");
        ImGui.Separator();
        ImGui.TextWrapped("Gil, items listed on the market board, and gear the retainer is wearing "
                        + "are left alone on purpose - they need a different game function, or would "
                        + "have to be pulled off sale first.");

        ImGui.Spacing();
        ImGui.TextWrapped("Crystals and shards do move, but only as a whole pile: they sit in one "
                        + "fixed slot per type, and the game will not split those.");

        ImGui.Spacing();
        if (ImGui.Button("Save now")) config.Save();
    }
}
