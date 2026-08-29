using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using FFXIVClientStructs.FFXIV.Component.GUI;
using ThoseDamnRetainers.Models;
using ThoseDamnRetainers.Services;

namespace ThoseDamnRetainers.Windows;

/// <summary>
/// The panel that clips onto the retainer inventory window: what is in there, what is in your
/// bags, how many of each you want moved, and a button that does the carrying.
/// </summary>
public sealed unsafe class TransferWindow : DockedWindow
{
    /// <summary>How often the containers are re-read. Every frame would be wasteful and jittery.</summary>
    private const int RefreshMs = 250;

    private readonly RetainerContext context;
    private readonly TransferQueue queue;
    private readonly MarketTab market;
    private readonly SellTab sell;

    private readonly SideState retrieve = new(TransferDirection.Retrieve);
    private readonly SideState deposit = new(TransferDirection.Deposit);

    private long lastRefresh;
    private TransferDirection? tabToSelect;
    private bool selectListsTab;
    private bool selectMarketTab;
    private bool wasMarketScreen;
    private bool queueWasRunning;

    private string recipeSearch = string.Empty;
    private IReadOnlyList<Recipes.Entry> recipeResults = [];
    private Recipes.Entry? recipeChosen;
    private int recipeCrafts = 1;

    public TransferWindow(
        RetainerContext context,
        TransferQueue queue,
        PriceQueue prices,
        SellQueue sales,
        UniversalisClient universalis)
        : base("Those Damn Retainers###TdrPanel")
    {
        this.context = context;
        this.queue = queue;

        market = new MarketTab(prices, universalis);
        sell = new SellTab(sales, universalis);

        // The panel belongs to the retainer window: it appears and disappears with it, so a close
        // button that would be undone on the very next frame would only be confusing.
        RespectCloseHotkey = false;
        ShowCloseButton = false;
    }

    /// <summary>One direction's worth of state: what is on each side, and what was typed in.</summary>
    private sealed class SideState(TransferDirection direction)
    {
        public TransferDirection Direction { get; } = direction;

        public InventorySnapshot Source = InventorySnapshot.Empty;

        public InventorySnapshot Destination = InventorySnapshot.Empty;

        public IReadOnlyList<ItemHolding> Holdings = [];

        /// <summary>
        /// What the receiving side already holds, per item. Precomputed on refresh: totalling it
        /// per row per frame would mean walking every slot hundreds of times a second.
        /// </summary>
        public Dictionary<(uint ItemId, bool Hq), int> AlreadyHeld = new();

        public readonly Dictionary<(uint ItemId, bool Hq), int> Amounts = new();

        public Feasibility Check = Feasibility.Nothing;

        public bool CheckDirty = true;

        public string Filter = string.Empty;

        /// <summary>Row id of the item category being shown, or 0 for all of them.</summary>
        public uint Category;

        /// <summary>The categories actually present on this side, rebuilt on every refresh.</summary>
        public IReadOnlyList<(uint Id, string Name)> Categories = [];

        /// <summary>Set when a saved list asked for more than is lying there. Belongs to this tab.</summary>
        public string ApplyNote = string.Empty;

        public string Label => Direction == TransferDirection.Retrieve ? "Retrieve" : "Stow";
    }

    // ------------------------------------------------------------------ lifecycle

    protected override bool TryGetAnchor(out AtkUnitBase* addon) => context.TryGetAddon(out addon);

    public override bool DrawConditions() => context.IsAddonOpen && !Svc.GameGui.GameUiHidden;

    /// <summary>Called when the retainer window goes away, so a new visit starts clean.</summary>
    public void Reset()
    {
        if (!Plugin.Config.RememberAmounts)
        {
            retrieve.Amounts.Clear();
            deposit.Amounts.Clear();
        }

        retrieve.CheckDirty = true;
        deposit.CheckDirty = true;
        retrieve.ApplyNote = string.Empty;
        deposit.ApplyNote = string.Empty;
        market.Reset();
        sell.Reset();
        lastRefresh = 0;
    }

    // ------------------------------------------------------------------ drawing

    public override void Draw()
    {
        Refresh();
        ClearAmountsIfBatchCompleted();
        FollowTheScreen();
        DrawHeader();

        using var tabs = ImRaii.TabBar("##tdrTabs");
        if (!tabs) return;

        DrawTransferTab(retrieve);
        DrawTransferTab(deposit);
        DrawSellTab();
        DrawMarketTab();
        DrawListsTab();
    }

    private void DrawSellTab()
    {
        using var tab = ImRaii.TabItem("Sell###tdrTabSell");
        if (!tab) return;

        sell.Draw();
    }

    private void DrawMarketTab()
    {
        var flags = selectMarketTab ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None;
        selectMarketTab = false;

        using var tab = ImRaii.TabItem("Market###tdrTabMarket", flags);
        if (!tab) return;

        market.Draw();
    }

    /// <summary>
    /// Opening the sell list is a clear statement of intent, so the panel switches to the Market tab
    /// rather than leaving you on a transfer tab that cannot do anything from there.
    /// </summary>
    private void FollowTheScreen()
    {
        var onMarket = context.IsMarketScreen;

        if (onMarket && !wasMarketScreen) selectMarketTab = true;

        wasMarketScreen = onMarket;
    }

    private void DrawHeader()
    {
        var name = string.IsNullOrWhiteSpace(context.RetainerName) ? "Retainer" : context.RetainerName;
        ImGui.TextUnformatted(name);

        // Only meaningful once the bags are readable; on the sell list they would both read zero.
        if (context.IsLoaded)
        {
            // Kept short so a long retainer name still has room next to it.
            var counts = $"{retrieve.Destination.FreeSlotCount} / {retrieve.Source.FreeSlotCount} free";
            ImGui.SameLine();
            ImGui.SetCursorPosX(ImGui.GetWindowWidth() - ImGui.CalcTextSize(counts).X - ImGui.GetStyle().WindowPadding.X);
            ImGui.TextDisabled(counts);

            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Free slots: your bags / this retainer");
        }

        if (queue.IsRunning)
        {
            ImGui.ProgressBar(queue.Progress, new Vector2(-1, ImGui.GetTextLineHeight() * 1.2f),
                $"{queue.Moved} / {queue.Wanted}");

            using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey))
                ImGui.TextUnformatted(queue.CurrentLabel);

            ImGui.SameLine();
            ImGui.SetCursorPosX(ImGui.GetWindowWidth() - 60f * ImGuiHelpers.GlobalScale);
            if (ImGui.SmallButton("Stop")) queue.Stop();
        }
        else if (!string.IsNullOrEmpty(queue.LastReport))
        {
            // Wrapped, because a report naming several shortfalls runs well past the panel width.
            using var colour = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey);
            ImGui.TextWrapped(queue.LastReport);
        }

        ImGui.Separator();
    }

    private void DrawTransferTab(SideState side)
    {
        var flags = ImGuiTabItemFlags.None;
        if (tabToSelect == side.Direction)
        {
            flags = ImGuiTabItemFlags.SetSelected;
            tabToSelect = null;
        }

        using var tab = ImRaii.TabItem($"{side.Label}###tdrTab{side.Direction}", flags);
        if (!tab) return;

        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint($"##filter{side.Direction}", "Search", ref side.Filter, 64);

        DrawFilterRow(side);

        // Reserve exactly what the footer is about to draw, so the buttons can never be pushed out
        // of reach by a long list of shortfalls.
        var check = Evaluate(side);
        var textLines = 1;
        if (check.HasWork && !check.Ok) textLines++;
        if (!string.IsNullOrEmpty(side.ApplyNote)) textLines++;

        var footer = ImGui.GetFrameHeightWithSpacing() + ImGui.GetTextLineHeightWithSpacing() * textLines;

        using (var list = ImRaii.Child($"##list{side.Direction}", new Vector2(0, -footer), true))
        {
            if (list) DrawHoldings(side);
        }

        DrawFooter(side, check);
    }

    /// <summary>
    /// The category picker and the two bulk buttons. Together with the search box these turn
    /// "type forty numbers" into "narrow it down, take the lot".
    /// </summary>
    private void DrawFilterRow(SideState side)
    {
        var current = side.Categories.FirstOrDefault(c => c.Id == side.Category).Name;
        if (string.IsNullOrEmpty(current)) current = "All categories";

        var buttons = 132f * ImGuiHelpers.GlobalScale;
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - buttons);

        using (var combo = ImRaii.Combo($"##category{side.Direction}", current))
        {
            if (combo)
            {
                if (ImGui.Selectable("All categories", side.Category == 0)) side.Category = 0;

                foreach (var (id, name) in side.Categories)
                    if (ImGui.Selectable(name, side.Category == id))
                        side.Category = id;
            }
        }

        var shown = Filtered(side).ToList();

        ImGui.SameLine();
        using (ImRaii.Disabled(queue.IsRunning || shown.Count == 0))
        {
            if (ImGui.Button("All shown"))
            {
                foreach (var holding in shown)
                    SetAmount(side, (holding.ItemId, holding.Hq), holding.Total);
            }

            if (ImGui.IsItemHovered())
                ImGui.SetTooltip($"Take everything the filters are showing ({shown.Count} item(s)).");

            ImGui.SameLine();
            if (ImGui.Button("None"))
            {
                foreach (var holding in shown)
                    SetAmount(side, (holding.ItemId, holding.Hq), 0);
            }
        }
    }

    private void DrawHoldings(SideState side)
    {
        if (!context.IsLoaded)
        {
            ImGui.TextWrapped("The retainer's bags are not open. Moving items needs the bag window; "
                            + "prices can be changed from the Market tab either way.");
            return;
        }

        if (!side.Source.HasAnyBag)
        {
            ImGui.TextDisabled("Waiting for the game to load these bags...");
            return;
        }

        var rows = Filtered(side).ToList();
        if (rows.Count == 0)
        {
            ImGui.TextDisabled(side.Filter.Length > 0 ? "Nothing matches that." : "Nothing in here.");
            return;
        }

        using var table = ImRaii.Table($"##items{side.Direction}", 5,
            ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.NoSavedSettings);

        if (!table) return;

        var here = side.Direction == TransferDirection.Retrieve ? "Bags" : "Retainer";
        var there = side.Direction == TransferDirection.Retrieve ? "Retainer" : "Bags";

        ImGui.TableSetupColumn("##icon", ImGuiTableColumnFlags.WidthFixed, ImGui.GetTextLineHeight() * 1.3f);
        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn(there, ImGuiTableColumnFlags.WidthFixed, 44f * ImGuiHelpers.GlobalScale);
        ImGui.TableSetupColumn(here, ImGuiTableColumnFlags.WidthFixed, 44f * ImGuiHelpers.GlobalScale);
        ImGui.TableSetupColumn(side.Label, ImGuiTableColumnFlags.WidthFixed, 104f * ImGuiHelpers.GlobalScale);
        ImGui.TableHeadersRow();

        foreach (var holding in rows)
        {
            using var id = ImRaii.PushId((int)holding.ItemId + (holding.Hq ? 1 << 24 : 0));

            ImGui.TableNextRow();

            ImGui.TableNextColumn();
            DrawIcon(holding.ItemId, holding.Hq);

            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(ItemNames.NameOf(holding.ItemId, holding.Hq));
            if (ImGui.IsItemHovered() && holding.Stacks > 1)
                ImGui.SetTooltip($"{holding.Stacks} stacks");

            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(holding.Total.ToString("N0"));

            // What is already on the receiving side - the number you actually need to decide how
            // many more to fetch.
            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            var already = side.AlreadyHeld.GetValueOrDefault((holding.ItemId, holding.Hq));
            if (already > 0) ImGui.TextDisabled(already.ToString("N0"));
            else ImGui.TextDisabled("-");

            ImGui.TableNextColumn();
            DrawAmountCell(side, holding);
        }
    }

    private void DrawAmountCell(SideState side, ItemHolding holding)
    {
        var key = (holding.ItemId, holding.Hq);

        // Crystals cannot be split out of their fixed slot, so the only honest control is a switch.
        if (holding.FixedSlot)
        {
            var taking = side.Amounts.GetValueOrDefault(key) >= holding.Total;
            if (ImGui.Checkbox("All##crystal", ref taking))
                SetAmount(side, key, taking ? holding.Total : 0);

            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Crystals sit in one fixed slot per type, which the game will not "
                               + "split. It is the whole pile or nothing.");

            return;
        }

        var value = Math.Clamp(side.Amounts.GetValueOrDefault(key), 0, holding.Total);

        ImGui.SetNextItemWidth(62f * ImGuiHelpers.GlobalScale);
        if (ImGui.InputInt("##amount", ref value, 0, 0))
            SetAmount(side, key, Math.Clamp(value, 0, holding.Total));

        ImGui.SameLine(0, 4f * ImGuiHelpers.GlobalScale);
        if (ImGui.SmallButton("All"))
            SetAmount(side, key, holding.Total);
    }

    private void DrawFooter(SideState side, Feasibility check)
    {
        if (!check.HasWork)
        {
            ImGui.TextDisabled("Nothing picked yet.");
        }
        else
        {
            ImGui.TextUnformatted($"{check.ItemsMoved:N0} item(s) in {check.Operations} step(s)");

            if (!check.Ok)
            {
                using var colour = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudOrange);
                var first = check.Shortfalls[0];
                var text = $"{first.Missing:N0}x {ItemNames.NameOf(first.ItemId, first.Hq)} "
                         + $"- {TransferQueue.Reason(first.Reason)}";

                if (check.Shortfalls.Count > 1) text += $" (+{check.Shortfalls.Count - 1} more)";

                ImGui.TextUnformatted(text);

                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(string.Join("\n", check.Shortfalls.Select(s =>
                        $"{s.Missing:N0}x {ItemNames.NameOf(s.ItemId, s.Hq)} - {TransferQueue.Reason(s.Reason)}")));
            }
        }

        if (!string.IsNullOrEmpty(side.ApplyNote))
        {
            using var colour = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey);
            ImGui.TextUnformatted(side.ApplyNote);
        }

        using (ImRaii.Disabled(queue.IsRunning || !check.HasWork))
        {
            if (ImGui.Button("OK"))
            {
                side.ApplyNote = string.Empty;
                queue.Start(side.Direction, WishOf(side));
            }
        }

        ImGui.SameLine();
        using (ImRaii.Disabled(side.Amounts.Values.All(v => v <= 0)))
        {
            if (ImGui.Button("Clear"))
            {
                side.Amounts.Clear();
                side.CheckDirty = true;
                side.ApplyNote = string.Empty;
            }

            ImGui.SameLine();
            if (ImGui.Button("Save as list")) SaveAsList(side);
        }
    }

    // ------------------------------------------------------------------ saved lists

    private void DrawListsTab()
    {
        var flags = selectListsTab ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None;
        selectListsTab = false;

        using var tab = ImRaii.TabItem("Lists###tdrTabLists", flags);
        if (!tab) return;

        DrawRecipeBuilder();

        var presets = Plugin.Config.Presets;

        if (presets.Count == 0)
        {
            ImGui.TextWrapped("No saved lists yet. Type some amounts on one of the other tabs and "
                            + "press \"Save as list\".");
            return;
        }

        using var scroll = ImRaii.Child("##lists", new Vector2(0, 0), false);
        if (!scroll) return;

        // Deleting and duplicating both change this list, so they are deferred until the loop is
        // over rather than mutating what is being iterated.
        Preset? remove = null;
        Preset? duplicate = null;

        foreach (var preset in presets)
        {
            using var id = ImRaii.PushId(preset.Id.ToString());

            var summary = $"{preset.Name}  ({(preset.Direction == TransferDirection.Retrieve ? "retrieve" : "stow")}, "
                        + $"{preset.Lines.Count} item(s), {(preset.Mode == PresetMode.TopUp ? "top up to" : "exactly")})";

            if (!ImGui.CollapsingHeader($"{summary}###header")) continue;

            DrawPresetBody(preset, ref remove, ref duplicate);
        }

        if (duplicate is not null)
        {
            presets.Add(duplicate.Copy());
            Plugin.Config.Save();
        }

        if (remove is null) return;

        presets.Remove(remove);
        Plugin.Config.Save();
    }

    /// <summary>
    /// Pick a craft, say how many, and get its materials as a retrieve list. Only one level deep on
    /// purpose: it asks for the recipe's own ingredients, not for the ingredients of those, because
    /// you may well already have the intermediates sitting there.
    /// </summary>
    private void DrawRecipeBuilder()
    {
        if (!ImGui.CollapsingHeader("Build a list from a recipe###tdrRecipe")) return;

        using var id = ImRaii.PushId("recipe");

        ImGui.SetNextItemWidth(-1);
        if (ImGui.InputTextWithHint("##search", "Search a craftable item", ref recipeSearch, 64))
        {
            recipeResults = Recipes.Search(recipeSearch);
            recipeChosen = null;
        }

        if (recipeChosen is null)
        {
            DrawRecipeResults();
            return;
        }

        DrawChosenRecipe(recipeChosen);
    }

    private void DrawRecipeResults()
    {
        if (recipeResults.Count == 0)
        {
            ImGui.TextDisabled(recipeSearch.Trim().Length < 2
                ? "Type at least two letters."
                : "No recipe matches that.");
            return;
        }

        using var list = ImRaii.Child("##results", new Vector2(0, 130f * ImGuiHelpers.GlobalScale), true);
        if (!list) return;

        foreach (var recipe in recipeResults)
        {
            if (ImGui.Selectable($"{recipe.ResultName}##{recipe.RecipeId}"))
            {
                recipeChosen = recipe;
                recipeCrafts = 1;
            }

            if (recipe.Job.Length == 0) continue;

            ImGui.SameLine();
            ImGui.TextDisabled(recipe.Job);
        }
    }

    private void DrawChosenRecipe(Recipes.Entry recipe)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(recipe.ResultName);

        if (recipe.Job.Length > 0)
        {
            ImGui.SameLine();
            ImGui.TextDisabled(recipe.Job);
        }

        ImGui.SameLine();
        if (ImGui.SmallButton("Change")) recipeChosen = null;

        ImGui.SetNextItemWidth(90f * ImGuiHelpers.GlobalScale);
        if (ImGui.InputInt("crafts", ref recipeCrafts, 1, 5))
            recipeCrafts = Math.Clamp(recipeCrafts, 1, 999);

        ImGui.SameLine();
        ImGui.TextDisabled($"yields {recipe.Yield * recipeCrafts}");

        var needed = Recipes.For(recipe, recipeCrafts);

        using (var table = ImRaii.Table("##ingredients", 5,
                   ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.NoSavedSettings))
        {
            if (table)
            {
                var slim = 46f * ImGuiHelpers.GlobalScale;
                ImGui.TableSetupColumn("##icon", ImGuiTableColumnFlags.WidthFixed, ImGui.GetTextLineHeight() * 1.3f);
                ImGui.TableSetupColumn("Material", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("Need", ImGuiTableColumnFlags.WidthFixed, slim);
                ImGui.TableSetupColumn("Have", ImGuiTableColumnFlags.WidthFixed, slim);
                ImGui.TableSetupColumn("There", ImGuiTableColumnFlags.WidthFixed, slim);
                ImGui.TableHeadersRow();

                foreach (var ingredient in needed)
                {
                    ImGui.TableNextRow();

                    ImGui.TableNextColumn();
                    DrawIcon(ingredient.ItemId, false);

                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(ItemNames.NameOf(ingredient.ItemId, false));

                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(ingredient.Amount.ToString("N0"));

                    var inBags = retrieve.Destination.TotalOf(ingredient.ItemId, false);
                    var inRetainer = retrieve.Source.TotalOf(ingredient.ItemId, false);

                    // Short by this much even after emptying the retainer: worth seeing before you
                    // walk off thinking the run is covered.
                    var covered = inBags + inRetainer >= ingredient.Amount;

                    ImGui.TableNextColumn();
                    ImGui.TextDisabled(inBags.ToString("N0"));

                    ImGui.TableNextColumn();
                    using var colour = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudOrange, !covered);
                    ImGui.TextUnformatted(inRetainer.ToString("N0"));
                }
            }
        }

        using (ImRaii.Disabled(queue.IsRunning))
        {
            if (ImGui.Button("Fill the Retrieve tab")) ApplyPreset(AsPreset(recipe, needed), run: false);
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Fetches only what you are short of, since the amounts are treated as "
                           + "\"top me up to this many\".");

        ImGui.SameLine();
        if (ImGui.Button("Save as list"))
        {
            Plugin.Config.Presets.Add(AsPreset(recipe, needed));
            Plugin.Config.Save();
        }

        ImGui.Separator();
    }

    private Preset AsPreset(Recipes.Entry recipe, IReadOnlyList<Recipes.Ingredient> needed) => new()
    {
        Name = recipeCrafts > 1 ? $"{recipe.ResultName} x{recipeCrafts}" : recipe.ResultName,
        Direction = TransferDirection.Retrieve,

        // Top up rather than exact: a crafting run wants you to end up holding the materials, not
        // to fetch another full set of what is already in your bags.
        Mode = PresetMode.TopUp,
        Lines = needed
            .Select(i => new PresetLine { ItemId = i.ItemId, Hq = false, Amount = i.Amount })
            .ToList(),
    };

    private void DrawPresetBody(Preset preset, ref Preset? remove, ref Preset? duplicate)
    {
        ImGui.SetNextItemWidth(-1);
        var name = preset.Name;
        if (ImGui.InputText("##name", ref name, 64))
        {
            preset.Name = name;
            Plugin.Config.MarkDirty();
        }

        var mode = (int)preset.Mode;
        ImGui.SetNextItemWidth(-1);
        if (ImGui.Combo("##mode", ref mode, "Move exactly this many\0Top me up to this many\0"))
        {
            preset.Mode = (PresetMode)mode;
            Plugin.Config.MarkDirty();
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(preset.Direction == TransferDirection.Retrieve
                ? "\"Top up\" only fetches what you are short of in your bags."
                : "\"Top up\" only stows what the retainer is short of.");

        PresetLine? removeLine = null;

        using (var table = ImRaii.Table("##lines", 4,
                   ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.NoSavedSettings))
        {
            if (table)
            {
                ImGui.TableSetupColumn("##icon", ImGuiTableColumnFlags.WidthFixed, ImGui.GetTextLineHeight() * 1.3f);
                ImGui.TableSetupColumn("##name", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("##amount", ImGuiTableColumnFlags.WidthFixed, 62f * ImGuiHelpers.GlobalScale);
                ImGui.TableSetupColumn("##remove", ImGuiTableColumnFlags.WidthFixed, 24f * ImGuiHelpers.GlobalScale);

                foreach (var line in preset.Lines)
                {
                    using var lineId = ImRaii.PushId((int)line.ItemId + (line.Hq ? 1 << 24 : 0));

                    ImGui.TableNextRow();

                    ImGui.TableNextColumn();
                    DrawIcon(line.ItemId, line.Hq);

                    ImGui.TableNextColumn();
                    ImGui.AlignTextToFramePadding();
                    ImGui.TextUnformatted(ItemNames.NameOf(line.ItemId, line.Hq));

                    ImGui.TableNextColumn();
                    var amount = line.Amount;
                    ImGui.SetNextItemWidth(-1);
                    if (ImGui.InputInt("##amount", ref amount, 0, 0))
                    {
                        line.Amount = Math.Max(1, amount);
                        Plugin.Config.MarkDirty();
                    }

                    ImGui.TableNextColumn();
                    if (ImGui.SmallButton("x")) removeLine = line;
                }
            }
        }

        if (removeLine is not null)
        {
            preset.Lines.Remove(removeLine);
            Plugin.Config.Save();
        }

        if (ImGui.Button("Apply"))
            ApplyPreset(preset, run: false);

        ImGui.SameLine();
        using (ImRaii.Disabled(queue.IsRunning))
        {
            if (ImGui.Button("Apply and run")) ApplyPreset(preset, run: true);
        }

        ImGui.SameLine();
        if (ImGui.Button("Duplicate")) duplicate = preset;

        ImGui.SameLine();
        if (ImGui.Button("Delete") && ImGui.GetIO().KeyCtrl) remove = preset;

        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Hold Ctrl and click to delete this list.");

        ImGui.Separator();
    }

    /// <summary>
    /// Fills in the amounts for a saved list, clamped to what is actually lying there, and says so
    /// when the list asked for more than that.
    /// </summary>
    private void ApplyPreset(Preset preset, bool run)
    {
        var side = preset.Direction == TransferDirection.Retrieve ? retrieve : deposit;

        Refresh(force: true);

        side.Amounts.Clear();
        var short_ = new List<string>();

        foreach (var line in preset.Lines)
        {
            var wanted = preset.Mode == PresetMode.TopUp
                ? line.Amount - side.Destination.TotalOf(line.ItemId, line.Hq)
                : line.Amount;

            if (wanted <= 0) continue;

            var available = side.Source.TotalOf(line.ItemId, line.Hq);
            var take = Math.Min(wanted, available);

            if (take > 0) side.Amounts[(line.ItemId, line.Hq)] = take;
            if (take < wanted) short_.Add($"{wanted - take}x {ItemNames.NameOf(line.ItemId, line.Hq)}");
        }

        side.CheckDirty = true;
        tabToSelect = preset.Direction;

        side.ApplyNote = short_.Count == 0
            ? string.Empty
            : $"Short: {string.Join(", ", short_.Take(3))}{(short_.Count > 3 ? $" (+{short_.Count - 3})" : "")}";

        if (!run) return;

        var wish = WishOf(side);
        if (wish.Count > 0) queue.Start(side.Direction, wish);
    }

    private void SaveAsList(SideState side)
    {
        var lines = side.Amounts
            .Where(kv => kv.Value > 0)
            .Select(kv => new PresetLine { ItemId = kv.Key.ItemId, Hq = kv.Key.Hq, Amount = kv.Value })
            .ToList();

        if (lines.Count == 0) return;

        Plugin.Config.Presets.Add(new Preset
        {
            Name = $"{side.Label} list {Plugin.Config.Presets.Count + 1}",
            Direction = side.Direction,
            Lines = lines,
        });

        Plugin.Config.Save();
        selectListsTab = true;
    }

    // ------------------------------------------------------------------ state

    /// <summary>
    /// A finished batch leaves its amounts behind, one stray click away from being run twice. So a
    /// batch that got everything across clears them — but one that fell short keeps them, because
    /// then they are exactly what you want to retry once you have made room.
    /// </summary>
    private void ClearAmountsIfBatchCompleted()
    {
        var running = queue.IsRunning;
        var justFinished = queueWasRunning && !running;
        queueWasRunning = running;

        if (!justFinished || queue.Moved < queue.Wanted) return;

        var side = queue.Direction == TransferDirection.Retrieve ? retrieve : deposit;
        side.Amounts.Clear();
        side.CheckDirty = true;
    }

    private void Refresh(bool force = false)
    {
        var now = Environment.TickCount64;
        if (!force && now - lastRefresh < RefreshMs) return;
        lastRefresh = now;

        var player = InventoryScanner.Scan(Bags.Player);
        var retainerBags = InventoryScanner.Scan(Bags.Retainer);

        var playerTotals = Totals(player);
        var retainerTotals = Totals(retainerBags);

        retrieve.Source = retainerBags;
        retrieve.Destination = player;
        retrieve.Holdings = ByName(retainerBags.Rollup());
        retrieve.AlreadyHeld = playerTotals;
        retrieve.Categories = CategoriesOf(retrieve.Holdings);

        deposit.Source = player;
        deposit.Destination = retainerBags;
        deposit.Holdings = ByName(player.Rollup());
        deposit.AlreadyHeld = retainerTotals;
        deposit.Categories = CategoriesOf(deposit.Holdings);

        retrieve.CheckDirty = true;
        deposit.CheckDirty = true;
    }

    /// <summary>
    /// Alphabetical, and sorted once per refresh rather than per frame. Ordering by quantity would
    /// mean rows jumping around under the cursor as a batch runs.
    /// </summary>
    private static Dictionary<(uint ItemId, bool Hq), int> Totals(InventorySnapshot snapshot) =>
        snapshot.Rollup().ToDictionary(h => (h.ItemId, h.Hq), h => h.Total);

    private static IReadOnlyList<ItemHolding> ByName(IEnumerable<ItemHolding> holdings) =>
        holdings
            .OrderBy(h => ItemNames.Get(h.ItemId).Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(h => h.Hq)
            .ToList();

    private static void SetAmount(SideState side, (uint ItemId, bool Hq) key, int amount)
    {
        if (amount <= 0) side.Amounts.Remove(key);
        else side.Amounts[key] = amount;

        side.CheckDirty = true;
    }

    private static List<WishLine> WishOf(SideState side) =>
        side.Amounts
            .Where(kv => kv.Value > 0)
            .Select(kv => new WishLine(kv.Key.ItemId, kv.Key.Hq, kv.Value))
            .ToList();

    private static Feasibility Evaluate(SideState side)
    {
        if (!side.CheckDirty) return side.Check;

        side.Check = TransferPlanner.Check(
            side.Source,
            side.Destination,
            WishOf(side),
            ItemNames.Limits.Instance,
            Plugin.Config.PlannerOptionsFor(side.Direction));
        side.CheckDirty = false;

        return side.Check;
    }

    private static IEnumerable<ItemHolding> Filtered(SideState side)
    {
        var rows = side.Holdings.AsEnumerable();

        if (side.Category != 0)
            rows = rows.Where(h => ItemNames.Get(h.ItemId).CategoryId == side.Category);

        if (side.Filter.Length > 0)
            rows = rows.Where(h =>
                ItemNames.Get(h.ItemId).Name.Contains(side.Filter, StringComparison.OrdinalIgnoreCase));

        return rows;
    }

    /// <summary>The categories present in a set of holdings, named and in alphabetical order.</summary>
    private static IReadOnlyList<(uint Id, string Name)> CategoriesOf(IEnumerable<ItemHolding> holdings) =>
        holdings
            .Select(h => ItemNames.Get(h.ItemId))
            .Where(e => e.CategoryId != 0 && e.Category.Length > 0)
            .DistinctBy(e => e.CategoryId)
            .OrderBy(e => e.Category, StringComparer.OrdinalIgnoreCase)
            .Select(e => (e.CategoryId, e.Category))
            .ToList();

    private static void DrawIcon(uint itemId, bool hq)
    {
        var size = new Vector2(ImGui.GetTextLineHeight() * 1.2f);
        var entry = ItemNames.Get(itemId);

        if (entry.Icon == 0)
        {
            ImGui.Dummy(size);
            return;
        }

        var wrap = Svc.Textures.GetFromGameIcon(new GameIconLookup(entry.Icon, hq)).GetWrapOrEmpty();
        ImGui.Image(wrap.Handle, size);
    }
}
