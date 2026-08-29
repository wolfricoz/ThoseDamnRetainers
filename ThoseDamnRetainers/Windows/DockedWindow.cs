using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using FFXIVClientStructs.FFXIV.Component.GUI;
using ThoseDamnRetainers.Models;

namespace ThoseDamnRetainers.Windows;

/// <summary>
/// A window that clips onto a game addon instead of floating wherever it was last dragged.
///
/// The position is rewritten every frame from the addon's own screen rectangle, so the panel
/// follows the retainer window when it is dragged, and follows the game's UI scale so it still
/// lines up at anything other than 100%.
/// </summary>
public abstract unsafe class DockedWindow : Window
{
    protected DockedWindow(string name, ImGuiWindowFlags flags = ImGuiWindowFlags.None)
        : base(name, flags | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoResize)
    {
    }

    /// <summary>The addon to clip onto. False when it is gone, which also closes the panel.</summary>
    protected abstract bool TryGetAnchor(out AtkUnitBase* addon);

    public override void PreDraw()
    {
        if (!TryGetAnchor(out var addon) || addon == null) return;

        var config = Plugin.Config;
        var scale = config.FollowGameScale ? addon->Scale : 1f;
        if (scale <= 0f) scale = 1f;

        var anchorX = (float)addon->X;
        var anchorY = (float)addon->Y;
        var anchorWidth = addon->GetScaledWidth(true);
        var anchorHeight = addon->GetScaledHeight(true);

        var width = config.PanelWidth * scale;
        var gap = config.DockGap * scale;

        // Left and right run the full height of the retainer window; underneath it gets its own,
        // because matching a window's height below it would be absurd.
        var height = config.Side == DockSide.Below ? config.PanelHeight * scale : anchorHeight;

        var position = config.Side switch
        {
            DockSide.Left => new Vector2(anchorX - width - gap, anchorY),
            DockSide.Below => new Vector2(anchorX, anchorY + anchorHeight + gap),
            _ => new Vector2(anchorX + anchorWidth + gap, anchorY),
        };

        // Drag the retainer window against an edge of the screen and the panel would otherwise sit
        // off it entirely. Overlapping the game window slightly beats being invisible.
        var viewport = ImGui.GetMainViewport();
        var furthest = viewport.WorkPos + viewport.WorkSize - new Vector2(width, height);

        Position = Vector2.Clamp(position, viewport.WorkPos, Vector2.Max(viewport.WorkPos, furthest));

        PositionCondition = ImGuiCond.Always;

        Size = new Vector2(width, height);
        SizeCondition = ImGuiCond.Always;
    }
}
