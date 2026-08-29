using System;
using System.Collections.Generic;
using System.Linq;
using ThoseDamnRetainers.Models;

namespace ThoseDamnRetainers.Services;

/// <summary>
/// Puts stacks out of the retainer's bags up for sale, one at a time.
///
/// This is the most expensive thing in the plugin to get wrong — a listing carries both an item and
/// a price, and a price pulled from a crowd-sourced aggregator is a number nobody at Square Enix has
/// vouched for. So the first listing of a batch goes up alone and everything stops until you have
/// looked at it, exactly as repricing does.
/// </summary>
public sealed class SellQueue
{
    public enum Phase
    {
        Idle,

        /// <summary>One listing created; waiting for you to confirm it looks right.</summary>
        AwaitingProof,

        Running,
    }

    private readonly RetainerContext context;

    private List<SellOrder> orders = [];
    private int index;

    private SellOrder? pending;
    private ushort pendingSaleSlot;
    private long deadline;
    private long nextActionAt;

    public SellQueue(RetainerContext context) => this.context = context;

    public Phase State { get; private set; } = Phase.Idle;

    public bool IsBusy => State != Phase.Idle;

    public int Done { get; private set; }

    public int Total => orders.Count;

    public string LastReport { get; private set; } = string.Empty;

    public SellOrder? Probe { get; private set; }

    public float Progress => Total <= 0 ? 0f : Math.Clamp((float)Done / Total, 0f, 1f);

    // ------------------------------------------------------------------ control

    public void Start(IReadOnlyList<SellOrder> wanted)
    {
        if (IsBusy) return;

        orders = wanted.Where(o => o.Quantity > 0 && o.UnitPrice > 0).ToList();
        if (orders.Count == 0) return;

        if (!context.IsAddonOpen || !MarketService.IsLoaded())
        {
            LastReport = "The retainer's listings are not open.";
            return;
        }

        index = 0;
        Done = 0;
        Probe = null;
        pending = null;
        nextActionAt = 0;
        LastReport = string.Empty;
        State = Phase.Running;

        Svc.Log.Information($"TDR: listing {orders.Count} stack(s) for sale.");
    }

    public void Stop()
    {
        if (!IsBusy) return;
        Finish("stopped");
    }

    public void ConfirmProbeWorked()
    {
        if (State != Phase.AwaitingProof) return;

        Plugin.Config.MarketListingProven = true;
        Plugin.Config.Save();

        State = Phase.Running;
        nextActionAt = Environment.TickCount64 + Plugin.Config.NextPriceDelay();
    }

    public void RejectProbe()
    {
        if (State != Phase.AwaitingProof) return;

        Plugin.Config.MarketListingProven = false;
        Plugin.Config.Save();

        Finish("that listing did not come out right, so nothing else was put up");
    }

    // ------------------------------------------------------------------ loop

    public void Tick()
    {
        if (State == Phase.Idle) return;

        if (!Svc.ClientState.IsLoggedIn)
        {
            Finish("you logged out");
            return;
        }

        if (!context.IsAddonOpen)
        {
            Finish("the retainer window closed");
            return;
        }

        if (State == Phase.AwaitingProof) return;

        if (!MarketService.IsLoaded() || !context.IsLoaded) return;

        var now = Environment.TickCount64;

        if (pending is { } waiting)
        {
            VerifyPending(waiting, now);
            return;
        }

        if (now < nextActionAt) return;

        if (index >= orders.Count)
        {
            Finish(null);
            return;
        }

        Send(orders[index], now);
    }

    private void Send(SellOrder order, long now)
    {
        // The stack may have been moved or sold since the preview was drawn. Listing whatever
        // happens to be in that slot now is the mistake worth avoiding.
        var source = InventoryScanner.Scan([order.Bag]);
        var slot = source.SlotAt(order.Bag, order.Slot);

        if (slot is not { } held || !held.Holds(order.ItemId, order.Hq) || held.Quantity < order.Quantity)
        {
            Svc.Log.Warning($"TDR: {ItemNames.NameOf(order.ItemId, order.Hq)} is no longer where it was; skipping it.");
            index++;
            return;
        }

        if (MarketService.FirstFreeSaleSlot() is not { } saleSlot)
        {
            Finish("the retainer has no free sale slots left");
            return;
        }

        var outcome = MarketService.List(order, saleSlot);
        if (!outcome.Sent)
        {
            Finish(outcome.Refusal);
            return;
        }

        pending = order;
        pendingSaleSlot = saleSlot;
        deadline = now + Plugin.Config.StepTimeoutMs;
    }

    private void VerifyPending(SellOrder order, long now)
    {
        var (itemId, hq) = MarketService.ItemAt(pendingSaleSlot);

        if (itemId == order.ItemId && hq == order.Hq)
        {
            pending = null;
            index++;
            Done++;

            if (Done == 1 && !Plugin.Config.MarketListingProven)
            {
                Probe = order;
                State = Phase.AwaitingProof;
                return;
            }

            nextActionAt = now + Plugin.Config.NextPriceDelay();
            return;
        }

        if (now < deadline) return;

        pending = null;
        Finish($"{ItemNames.NameOf(order.ItemId, order.Hq)} would not go up for sale");
    }

    private void Finish(string? reason)
    {
        State = Phase.Idle;
        pending = null;
        Probe = null;

        var summary = Done >= Total && Total > 0
            ? $"Listed all {Total} stack(s)."
            : $"Listed {Done} of {Total} stack(s)";

        if (Done < Total)
            summary += reason is null ? "." : $" - {reason}.";
        else if (reason is not null)
            summary += $" ({reason})";

        LastReport = summary;

        Svc.Log.Information("TDR: " + summary);

        if (Plugin.Config.ReportToChat)
            Svc.Chat.Print("[TDR] " + summary);
    }
}
