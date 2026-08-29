using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using ThoseDamnRetainers.Models;
using ThoseDamnRetainers.Services;

namespace ThoseDamnRetainers.Windows;

/// <summary>
/// Everything the retainer has up for sale, gathered per item so a row of ten identical listings
/// can be repriced in one go instead of ten trips through the sell dialog.
/// </summary>
public sealed class MarketTab
{
    private const int RefreshMs = 250;

    private readonly PriceQueue queue;
    private readonly UniversalisClient prices;

    private readonly Dictionary<(uint ItemId, bool Hq), int> targets = new();

    private IReadOnlyList<MarketGroup> groups = [];
    private long lastRefresh;
    private bool loaded;
    private string filter = string.Empty;

    private int seenDone;
    private bool wasBusy;

    public MarketTab(PriceQueue queue, UniversalisClient prices)
    {
        this.queue = queue;
        this.prices = prices;
    }

    public void Reset()
    {
        targets.Clear();
        lastRefresh = 0;
        filter = string.Empty;
        seenDone = 0;
        wasBusy = false;
    }

    public void Draw()
    {
        FollowTheQueue();
        Refresh();

        if (queue.State == PriceQueue.Phase.AwaitingProof)
        {
            DrawProofPrompt();
            return;
        }

        if (!loaded)
        {
            ImGui.TextWrapped("Waiting for the retainer's market listings to load. If nothing appears, "
                            + "open the retainer's sell list once so the game sends them.");
            return;
        }

        if (groups.Count == 0)
        {
            ImGui.TextDisabled("This retainer has nothing up for sale.");
            return;
        }

        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##marketFilter", "Search", ref filter, 64);

        DrawLookupRow();

        var changes = PendingChanges();
        var footer = ImGui.GetFrameHeightWithSpacing() + ImGui.GetTextLineHeightWithSpacing() * 2f;

        using (var list = ImRaii.Child("##marketList", new Vector2(0, -footer), true))
        {
            if (list) DrawGroups();
        }

        DrawFooter(changes);
    }

    // ------------------------------------------------------------------ pieces

    /// <summary>
    /// Fills every target price from what the competition is asking, using the same rule the Sell
    /// tab uses. Nothing is sent by this - it only types the numbers in for you.
    /// </summary>
    private void DrawLookupRow()
    {
        using (ImRaii.Disabled(queue.IsBusy || prices.IsFetching || groups.Count == 0))
        {
            if (ImGui.Button("Fetch lowest prices"))
                prices.Fetch(groups.Select(g => g.ItemId).Distinct().ToList(),
                    Worlds.ScopeName(Plugin.Config.Scope),
                    Worlds.OwnRetainers());
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Looks up the cheapest listing for everything here and fills the target "
                           + "prices in. Your own retainers are left out of the comparison, and "
                           + "nothing is sent until you press Apply.");

        ImGui.SameLine();
        using (ImRaii.Disabled(queue.IsBusy || prices.IsFetching))
        {
            if (ImGui.Button("Use them")) ApplyFetchedPrices();
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Copies the fetched prices into the boxes below, following your pricing rule.");

        if (prices.IsFetching)
        {
            ImGui.SameLine();
            using var colour = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey);
            ImGui.TextUnformatted("looking up...");
        }
        else if (!string.IsNullOrEmpty(prices.LastError))
        {
            using var colour = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudOrange);
            ImGui.TextWrapped($"Price lookup failed: {prices.LastError}");
        }
    }

    private void ApplyFetchedPrices()
    {
        foreach (var group in groups)
        {
            var price = prices.PriceOf(group.ItemId, group.Hq);
            if (price is not { HasPrice: true } known) continue;

            var target = Plugin.Config.PriceFrom(known.Lowest);
            if (target == 0) continue;

            targets[(group.ItemId, group.Hq)] = (int)target;
        }
    }

    private void DrawGroups()
    {
        foreach (var group in Filtered())
        {
            using var id = ImRaii.PushId((int)group.ItemId + (group.Hq ? 1 << 24 : 0));

            var name = ItemNames.NameOf(group.ItemId, group.Hq);
            var header = group.Count > 1 ? $"{name}  x{group.Count} listings" : name;

            if (!ImGui.CollapsingHeader($"{header}###group")) continue;

            DrawPriceControl(group);
            DrawListings(group);

            ImGui.Spacing();
        }
    }

    private void DrawPriceControl(MarketGroup group)
    {
        var key = (group.ItemId, group.Hq);

        // Default the box to what is already there, so opening a group and pressing apply is a
        // no-op rather than a surprise.
        if (!targets.TryGetValue(key, out var target))
        {
            target = (int)group.LowestPrice;
            targets[key] = target;
        }

        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("Price each");

        ImGui.SameLine();
        ImGui.SetNextItemWidth(120f * ImGuiHelpers.GlobalScale);

        if (ImGui.InputInt("##target", ref target, 0, 0))
            targets[key] = Math.Clamp(target, 1, 999_999_999);

        ImGui.SameLine();
        if (ImGui.SmallButton("Match lowest")) targets[key] = (int)group.LowestPrice;

        if (group.Mixed)
        {
            ImGui.SameLine();
            using var colour = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey);
            ImGui.TextUnformatted($"currently {group.LowestPrice:N0} - {group.HighestPrice:N0}");
        }

        if (prices.PriceOf(group.ItemId, group.Hq) is { HasPrice: true } competition)
        {
            var stale = competition.Age.TotalHours > Plugin.Config.StalePriceHours;

            using var colour = ImRaii.PushColor(ImGuiCol.Text,
                stale ? ImGuiColors.DalamudOrange : ImGuiColors.DalamudGrey);

            ImGui.TextUnformatted($"cheapest elsewhere: {competition.Lowest:N0}"
                                + $" ({Ago(competition.Age)} ago)");
        }
    }

    private void DrawListings(MarketGroup group)
    {
        var target = (uint)targets.GetValueOrDefault((group.ItemId, group.Hq), (int)group.LowestPrice);

        using var table = ImRaii.Table("##listings", 4,
            ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.NoSavedSettings);

        if (!table) return;

        var money = 92f * ImGuiHelpers.GlobalScale;
        ImGui.TableSetupColumn("Qty", ImGuiTableColumnFlags.WidthFixed, 40f * ImGuiHelpers.GlobalScale);
        ImGui.TableSetupColumn("Now", ImGuiTableColumnFlags.WidthFixed, money);
        ImGui.TableSetupColumn("After", ImGuiTableColumnFlags.WidthFixed, money);
        ImGui.TableSetupColumn("Total", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableHeadersRow();

        foreach (var listing in group.Listings)
        {
            ImGui.TableNextRow();

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(listing.Quantity.ToString("N0"));

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(listing.UnitPrice.ToString("N0"));

            ImGui.TableNextColumn();
            var changing = listing.UnitPrice != target;
            using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.HealerGreen, changing))
                ImGui.TextUnformatted(changing ? target.ToString("N0") : "-");

            ImGui.TableNextColumn();
            ImGui.TextDisabled(((long)target * listing.Quantity).ToString("N0"));
        }
    }

    private void DrawFooter(IReadOnlyList<PriceChange> changes)
    {
        if (queue.IsBusy)
        {
            ImGui.ProgressBar(queue.Progress, new Vector2(-1, ImGui.GetTextLineHeight() * 1.2f),
                $"{queue.Done} / {queue.Total}");

            if (ImGui.Button("Stop")) queue.Stop();
            return;
        }

        if (changes.Count == 0)
        {
            ImGui.TextDisabled("No prices changed.");
        }
        else
        {
            var items = changes.Select(c => (c.ItemId, c.Hq)).Distinct().Count();
            ImGui.TextUnformatted($"{changes.Count} listing(s) across {items} item(s) would change.");
        }

        if (!string.IsNullOrEmpty(queue.LastReport))
        {
            using var colour = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey);
            ImGui.TextWrapped(queue.LastReport);
        }
        else if (!Plugin.Config.MarketPricingProven && changes.Count > 0)
        {
            using var colour = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudOrange);
            ImGui.TextWrapped("First run: one listing will be changed, then it stops so you can check it.");
        }

        using (ImRaii.Disabled(changes.Count == 0))
        {
            if (ImGui.Button("Apply prices")) queue.Start(changes);
        }

        ImGui.SameLine();
        if (ImGui.Button("Reset")) targets.Clear();

        ImGui.SameLine();
        if (ImGui.Button("Re-read")) Refresh(force: true);

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Read the listings again, in case the game has not pushed an update yet.");
    }

    private void DrawProofPrompt()
    {
        var probe = queue.Probe;

        using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudOrange))
            ImGui.TextWrapped("One listing has been repriced. Nothing else will be sent until you say "
                            + "it worked.");

        ImGui.Spacing();

        if (probe is { } change)
        {
            ImGui.TextWrapped($"{ItemNames.NameOf(change.ItemId, change.Hq)}: "
                            + $"{change.From:N0} to {change.To:N0} gil each.");
        }

        ImGui.Spacing();
        ImGui.TextWrapped("Open the retainer's sell list and look at that listing. Does it show the new "
                        + "price?");

        ImGui.Spacing();

        if (ImGui.Button("Yes, carry on")) queue.ConfirmProbeWorked();

        ImGui.SameLine();
        if (ImGui.Button("No, stop")) queue.RejectProbe();
    }

    // ------------------------------------------------------------------ state

    private void Refresh(bool force = false)
    {
        var now = Environment.TickCount64;
        if (!force && now - lastRefresh < RefreshMs) return;
        lastRefresh = now;

        loaded = MarketService.IsLoaded();
        groups = loaded ? MarketService.Group(MarketService.Read()) : [];
    }

    /// <summary>
    /// Re-reads the moment a price actually changes instead of waiting out the refresh interval,
    /// so the "Now" column keeps up with the batch rather than trailing it.
    ///
    /// When a batch finishes, the typed prices are dropped: they have become what is already there,
    /// and leaving them in the boxes would keep drawing a change that is no longer pending.
    /// </summary>
    private void FollowTheQueue()
    {
        if (queue.Done != seenDone)
        {
            seenDone = queue.Done;
            lastRefresh = 0;
        }

        if (wasBusy && !queue.IsBusy)
        {
            targets.Clear();
            lastRefresh = 0;
        }

        wasBusy = queue.IsBusy;
    }

    private static string Ago(TimeSpan age) =>
        age.TotalHours < 1
            ? $"{Math.Max(1, (int)age.TotalMinutes)}m"
            : age.TotalHours < 48
                ? $"{(int)age.TotalHours}h"
                : $"{(int)(age.TotalHours / 24)}d";

    private IEnumerable<MarketGroup> Filtered()
    {
        if (filter.Length == 0) return groups;

        return groups.Where(g =>
            ItemNames.Get(g.ItemId).Name.Contains(filter, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Every listing whose price would actually move, worked out before anything is sent.</summary>
    private List<PriceChange> PendingChanges()
    {
        var changes = new List<PriceChange>();

        foreach (var group in groups)
        {
            if (!targets.TryGetValue((group.ItemId, group.Hq), out var target)) continue;
            if (target <= 0) continue;

            foreach (var listing in group.Listings)
            {
                if (listing.UnitPrice == (uint)target) continue;

                changes.Add(new PriceChange(listing.Slot, group.ItemId, group.Hq, listing.UnitPrice, (uint)target));
            }
        }

        return changes;
    }
}
