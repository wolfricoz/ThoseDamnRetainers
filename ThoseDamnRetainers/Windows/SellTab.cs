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
/// Pick stacks out of the retainer's bags and put them up for sale at whatever undercuts the
/// competition. Anything the market board will not take is shown greyed out with the reason, rather
/// than quietly left off the list.
/// </summary>
public sealed class SellTab
{
    private const int RefreshMs = 500;

    private readonly SellQueue queue;
    private readonly UniversalisClient prices;

    private readonly HashSet<(Bag Bag, ushort Slot)> picked = [];

    /// <summary>How many of each picked stack to list. Defaults to the most one listing may hold.</summary>
    private readonly Dictionary<(Bag Bag, ushort Slot), int> quantities = new();

    private IReadOnlyList<SellCandidate> candidates = [];
    private long lastRefresh;
    private string filter = string.Empty;
    private bool showUnsellable;
    private int seenDone;
    private bool wasBusy;

    public SellTab(SellQueue queue, UniversalisClient prices)
    {
        this.queue = queue;
        this.prices = prices;
    }

    public void Reset()
    {
        picked.Clear();
        quantities.Clear();
        filter = string.Empty;
        lastRefresh = 0;
        seenDone = 0;
        wasBusy = false;
    }

    public void Draw()
    {
        FollowTheQueue();
        Refresh();

        if (queue.State == SellQueue.Phase.AwaitingProof)
        {
            DrawProofPrompt();
            return;
        }

        if (!MarketService.IsLoaded())
        {
            ImGui.TextWrapped("Waiting for the retainer's sale slots to load. Open the retainer's sell "
                            + "list once if nothing appears.");
            return;
        }

        DrawControls();

        var orders = BuildOrders();
        var footer = ImGui.GetFrameHeightWithSpacing() + ImGui.GetTextLineHeightWithSpacing() * 3f;

        using (var list = ImRaii.Child("##sellList", new Vector2(0, -footer), true))
        {
            if (list) DrawCandidates();
        }

        DrawFooter(orders);
    }

    // ------------------------------------------------------------------ pieces

    private void DrawControls()
    {
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##sellFilter", "Search", ref filter, 64);

        using (ImRaii.Disabled(queue.IsBusy || prices.IsFetching))
        {
            if (ImGui.Button("Fetch prices")) FetchPrices();
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Looks up the cheapest listing for everything shown, from universalis.app.\n"
                           + "Your own retainers' listings are left out of that comparison.");

        ImGui.SameLine();
        if (ImGui.Button("Select all priced")) SelectAllPriced();

        ImGui.SameLine();
        if (ImGui.Button("None")) picked.Clear();

        ImGui.SameLine();
        ImGui.Checkbox("Show unsellable", ref showUnsellable);

        if (prices.IsFetching)
        {
            using var colour = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey);
            ImGui.TextUnformatted("Looking up prices...");
        }
        else if (!string.IsNullOrEmpty(prices.LastError))
        {
            using var colour = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudOrange);
            ImGui.TextWrapped($"Price lookup failed: {prices.LastError}");
        }
    }

    private void DrawCandidates()
    {
        var rows = Filtered().ToList();

        if (rows.Count == 0)
        {
            ImGui.TextDisabled(filter.Length > 0 ? "Nothing matches that." : "Nothing here to sell.");
            return;
        }

        using var table = ImRaii.Table("##sellItems", 7,
            ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.NoSavedSettings);

        if (!table) return;

        var money = 84f * ImGuiHelpers.GlobalScale;
        ImGui.TableSetupColumn("##pick", ImGuiTableColumnFlags.WidthFixed, ImGui.GetFrameHeight());
        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Have", ImGuiTableColumnFlags.WidthFixed, 44f * ImGuiHelpers.GlobalScale);
        ImGui.TableSetupColumn("List", ImGuiTableColumnFlags.WidthFixed, 62f * ImGuiHelpers.GlobalScale);
        ImGui.TableSetupColumn("Lowest", ImGuiTableColumnFlags.WidthFixed, money);
        ImGui.TableSetupColumn("Yours", ImGuiTableColumnFlags.WidthFixed, money);
        ImGui.TableSetupColumn("Age", ImGuiTableColumnFlags.WidthFixed, 52f * ImGuiHelpers.GlobalScale);
        ImGui.TableHeadersRow();

        foreach (var candidate in rows)
        {
            using var id = ImRaii.PushId($"{(uint)candidate.Bag}-{candidate.Slot}");

            ImGui.TableNextRow();
            ImGui.TableNextColumn();

            var key = (candidate.Bag, candidate.Slot);
            var price = prices.PriceOf(candidate.ItemId, candidate.Hq);
            var target = price is { HasPrice: true } p ? Plugin.Config.PriceFrom(p.Lowest) : 0u;

            using (ImRaii.Disabled(!candidate.CanSell || target == 0))
            {
                var on = picked.Contains(key);
                if (ImGui.Checkbox("##pick", ref on))
                {
                    if (on) picked.Add(key);
                    else picked.Remove(key);
                }
            }

            ImGui.TableNextColumn();
            using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey, !candidate.CanSell))
                ImGui.TextUnformatted(ItemNames.NameOf(candidate.ItemId, candidate.Hq));

            if (!candidate.CanSell && ImGui.IsItemHovered())
                ImGui.SetTooltip(Sellability.Explain(candidate.Refusal));

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(candidate.Quantity.ToString("N0"));

            ImGui.TableNextColumn();
            DrawQuantityCell(candidate);

            ImGui.TableNextColumn();
            if (!candidate.CanSell) ImGui.TextDisabled(Sellability.Explain(candidate.Refusal));
            else if (price is { HasPrice: true } known) ImGui.TextUnformatted(known.Lowest.ToString("N0"));
            else ImGui.TextDisabled(price is null ? "?" : "none listed");

            ImGui.TableNextColumn();
            if (target > 0) ImGui.TextUnformatted(target.ToString("N0"));
            else ImGui.TextDisabled("-");

            ImGui.TableNextColumn();
            DrawAge(price);
        }
    }

    /// <summary>
    /// How many of this stack go up. Capped at what one listing may hold, so a stack of several
    /// hundred cannot become a single impossible listing.
    /// </summary>
    private void DrawQuantityCell(SellCandidate candidate)
    {
        if (!candidate.CanSell)
        {
            ImGui.TextDisabled("-");
            return;
        }

        var key = (candidate.Bag, candidate.Slot);
        var cap = ListingCap(candidate);
        var value = quantities.TryGetValue(key, out var chosen) ? Math.Clamp(chosen, 1, cap) : cap;

        ImGui.SetNextItemWidth(-1);
        if (ImGui.InputInt("##qty", ref value, 0, 0))
            quantities[key] = Math.Clamp(value, 1, cap);

        if (!ImGui.IsItemHovered()) return;

        ImGui.SetTooltip(candidate.Quantity > cap
            ? $"One listing holds at most {cap}. The other {candidate.Quantity - cap} stay in the bags."
            : $"Up to {cap} in one listing.");
    }

    /// <summary>The most of this item that may go into a single listing.</summary>
    private static int ListingCap(SellCandidate candidate) =>
        Math.Min(candidate.Quantity, MarketLimits.MaxListing(ItemNames.Get(candidate.ItemId).MaxStack));

    private static void DrawAge(MarketPrice? price)
    {
        if (price is not { HasPrice: true } known)
        {
            ImGui.TextDisabled("-");
            return;
        }

        var hours = known.Age.TotalHours;
        var stale = hours > Plugin.Config.StalePriceHours;

        using var colour = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudOrange, stale);

        ImGui.TextUnformatted(hours < 1
            ? $"{Math.Max(1, (int)known.Age.TotalMinutes)}m"
            : hours < 48
                ? $"{(int)hours}h"
                : $"{(int)(hours / 24)}d");

        if (stale && ImGui.IsItemHovered())
            ImGui.SetTooltip("Nobody has reported this item's prices recently, so this number may be "
                           + "well out of date. Worth checking before you list.");
    }

    private void DrawFooter(IReadOnlyList<SellOrder> orders)
    {
        if (queue.IsBusy)
        {
            ImGui.ProgressBar(queue.Progress, new Vector2(-1, ImGui.GetTextLineHeight() * 1.2f),
                $"{queue.Done} / {queue.Total}");

            if (ImGui.Button("Stop")) queue.Stop();
            return;
        }

        var free = MarketService.FreeSaleSlots();

        if (orders.Count == 0)
        {
            ImGui.TextDisabled($"Nothing picked. {free} sale slot(s) free.");
        }
        else
        {
            var total = orders.Sum(o => o.Total);
            ImGui.TextUnformatted($"{orders.Count} listing(s), {total:N0} gil if it all sells.");

            var partial = orders.Count(o =>
                candidates.Any(c => c.Bag == o.Bag && c.Slot == o.Slot && c.Quantity > o.Quantity));

            if (partial > 0)
            {
                using var colour = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey);
                ImGui.TextUnformatted($"{partial} stack(s) are bigger than one listing may hold; "
                                    + "the remainder stays put.");
            }

            if (orders.Count > free)
            {
                using var colour = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudOrange);
                ImGui.TextUnformatted($"Only {free} sale slot(s) free - the rest will not fit.");
            }
        }

        if (!string.IsNullOrEmpty(queue.LastReport))
        {
            using var colour = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey);
            ImGui.TextWrapped(queue.LastReport);
        }
        else if (!Plugin.Config.MarketListingProven && orders.Count > 0)
        {
            using var colour = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudOrange);
            ImGui.TextWrapped("First run: one stack goes up, then it stops so you can check it.");
        }

        using (ImRaii.Disabled(orders.Count == 0 || free == 0))
        {
            if (ImGui.Button("Put up for sale")) queue.Start(orders.Take(free).ToList());
        }
    }

    private void DrawProofPrompt()
    {
        using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudOrange))
            ImGui.TextWrapped("One stack has been put up for sale. Nothing else will be listed until "
                            + "you say it came out right.");

        ImGui.Spacing();

        if (queue.Probe is { } order)
        {
            ImGui.TextWrapped($"{order.Quantity}x {ItemNames.NameOf(order.ItemId, order.Hq)} "
                            + $"at {order.UnitPrice:N0} gil each.");
        }

        ImGui.Spacing();
        ImGui.TextWrapped("Check the retainer's sell list. Is the item there, with that price?");

        ImGui.Spacing();

        if (ImGui.Button("Yes, carry on")) queue.ConfirmProbeWorked();

        ImGui.SameLine();
        if (ImGui.Button("No, stop")) queue.RejectProbe();
    }

    // ------------------------------------------------------------------ state

    private void FetchPrices()
    {
        var ids = Filtered()
            .Where(c => c.CanSell)
            .Select(c => c.ItemId)
            .Distinct()
            .ToList();

        prices.Fetch(ids, Worlds.ScopeName(Plugin.Config.Scope), Worlds.OwnRetainers());
    }

    private void SelectAllPriced()
    {
        foreach (var candidate in Filtered())
        {
            if (!candidate.CanSell) continue;

            var price = prices.PriceOf(candidate.ItemId, candidate.Hq);
            if (price is not { HasPrice: true } known) continue;
            if (Plugin.Config.PriceFrom(known.Lowest) == 0) continue;

            picked.Add((candidate.Bag, candidate.Slot));
        }
    }

    private void FollowTheQueue()
    {
        if (queue.Done != seenDone)
        {
            seenDone = queue.Done;
            lastRefresh = 0;
        }

        if (wasBusy && !queue.IsBusy)
        {
            picked.Clear();
            quantities.Clear();
            lastRefresh = 0;
        }

        wasBusy = queue.IsBusy;
    }

    private void Refresh()
    {
        var now = Environment.TickCount64;
        if (now - lastRefresh < RefreshMs) return;
        lastRefresh = now;

        var snapshot = InventoryScanner.Scan(Bags.RetainerPages);

        candidates = snapshot.FilledSlots
            .Select(s => new SellCandidate(s.Bag, s.Slot, s.ItemId, s.Hq, s.Quantity, Sellability.Check(s.ItemId)))
            .OrderBy(c => c.CanSell ? 0 : 1)
            .ThenBy(c => ItemNames.Get(c.ItemId).Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Anything picked that has since moved or sold must not stay ticked.
        picked.RemoveWhere(k => candidates.All(c => c.Bag != k.Bag || c.Slot != k.Slot));

        foreach (var key in quantities.Keys.ToList())
            if (!picked.Contains(key)) quantities.Remove(key);
    }

    private IEnumerable<SellCandidate> Filtered()
    {
        var rows = candidates.AsEnumerable();

        if (!showUnsellable) rows = rows.Where(c => c.CanSell);

        if (filter.Length > 0)
            rows = rows.Where(c =>
                ItemNames.Get(c.ItemId).Name.Contains(filter, StringComparison.OrdinalIgnoreCase));

        return rows;
    }

    private List<SellOrder> BuildOrders()
    {
        var orders = new List<SellOrder>();

        foreach (var candidate in candidates)
        {
            if (!candidate.CanSell) continue;
            if (!picked.Contains((candidate.Bag, candidate.Slot))) continue;

            var price = prices.PriceOf(candidate.ItemId, candidate.Hq);
            if (price is not { HasPrice: true } known) continue;

            var target = Plugin.Config.PriceFrom(known.Lowest);
            if (target == 0) continue;

            var cap = ListingCap(candidate);
            var quantity = quantities.TryGetValue((candidate.Bag, candidate.Slot), out var chosen)
                ? Math.Clamp(chosen, 1, cap)
                : cap;

            if (quantity <= 0) continue;

            orders.Add(new SellOrder(
                candidate.Bag,
                candidate.Slot,
                candidate.ItemId,
                candidate.Hq,
                quantity,
                target));
        }

        return orders;
    }
}
