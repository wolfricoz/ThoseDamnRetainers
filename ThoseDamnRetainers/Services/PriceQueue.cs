using System;
using System.Collections.Generic;
using System.Linq;
using ThoseDamnRetainers.Models;

namespace ThoseDamnRetainers.Services;

/// <summary>
/// Reprices market listings one at a time.
///
/// Two things make this more cautious than moving items around. The game function behind it has not
/// been proven to be the whole story — reading a price back may only tell us the client accepted it,
/// not that the server did — and a wrong number on the market board is real gil. So the very first
/// change of a batch is sent on its own and then everything stops, until you have looked at the
/// listing in game and said it took. After that the rest goes through in one run, and the plugin
/// remembers you confirmed it.
/// </summary>
public sealed class PriceQueue
{
    public enum Phase
    {
        Idle,

        /// <summary>One change sent; waiting for you to confirm it actually landed in game.</summary>
        AwaitingProof,

        Running,
    }

    private readonly RetainerContext context;

    private List<PriceChange> changes = [];
    private int index;

    private PriceChange? pending;
    private long deadline;
    private long nextActionAt;

    public PriceQueue(RetainerContext context) => this.context = context;

    public Phase State { get; private set; } = Phase.Idle;

    public bool IsBusy => State != Phase.Idle;

    public int Done { get; private set; }

    public int Total => changes.Count;

    public string LastReport { get; private set; } = string.Empty;

    /// <summary>The change that was sent as a probe, so the window can name it while asking.</summary>
    public PriceChange? Probe { get; private set; }

    public float Progress => Total <= 0 ? 0f : Math.Clamp((float)Done / Total, 0f, 1f);

    // ------------------------------------------------------------------ control

    public void Start(IReadOnlyList<PriceChange> wanted)
    {
        if (IsBusy) return;

        changes = wanted.Where(c => c.IsChange).ToList();
        if (changes.Count == 0) return;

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

        Svc.Log.Information($"TDR: repricing {changes.Count} listing(s).");
    }

    public void Stop()
    {
        if (!IsBusy) return;
        Finish("stopped");
    }

    /// <summary>
    /// Called when you have looked at the probe listing in game and it shows the new price. From
    /// here on the mechanism is trusted and batches run straight through.
    /// </summary>
    public void ConfirmProbeWorked()
    {
        if (State != Phase.AwaitingProof) return;

        Plugin.Config.MarketPricingProven = true;
        Plugin.Config.Save();

        State = Phase.Running;
        nextActionAt = Environment.TickCount64 + Plugin.Config.NextPriceDelay();
    }

    /// <summary>Called when the probe did not take. Nothing further is sent.</summary>
    public void RejectProbe()
    {
        if (State != Phase.AwaitingProof) return;

        Plugin.Config.MarketPricingProven = false;
        Plugin.Config.Save();

        Finish("the price did not stick, so nothing else was touched");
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

        // Waiting on you, not on the game.
        if (State == Phase.AwaitingProof) return;

        if (!MarketService.IsLoaded()) return;

        var now = Environment.TickCount64;

        if (pending is { } waiting)
        {
            VerifyPending(waiting, now);
            return;
        }

        if (now < nextActionAt) return;

        if (index >= changes.Count)
        {
            Finish(null);
            return;
        }

        Send(changes[index], now);
    }

    private void Send(PriceChange change, long now)
    {
        // The listing may have sold or been taken down since the preview was drawn. Writing a price
        // onto whatever happens to be in that slot now is exactly the mistake worth avoiding.
        var (itemId, hq) = MarketService.ItemAt(change.Slot);

        if (itemId != change.ItemId || hq != change.Hq)
        {
            Svc.Log.Warning($"TDR: slot {change.Slot} no longer holds the expected listing; skipping it.");
            index++;
            return;
        }

        var outcome = MarketService.SetPrice(change.Slot, change.To);
        if (!outcome.Sent)
        {
            Finish(outcome.Refusal);
            return;
        }

        pending = change;
        deadline = now + Plugin.Config.StepTimeoutMs;
    }

    private void VerifyPending(PriceChange change, long now)
    {
        if (MarketService.PriceAt(change.Slot) == change.To)
        {
            pending = null;
            index++;
            Done++;

            // First one of a batch, and we have never seen this work: stop and ask.
            if (Done == 1 && !Plugin.Config.MarketPricingProven)
            {
                Probe = change;
                State = Phase.AwaitingProof;
                return;
            }

            nextActionAt = now + Plugin.Config.NextPriceDelay();
            return;
        }

        if (now < deadline) return;

        pending = null;
        Finish($"{ItemNames.NameOf(change.ItemId, change.Hq)} would not take the new price");
    }

    private void Finish(string? reason)
    {
        State = Phase.Idle;
        pending = null;
        Probe = null;

        var summary = Done >= Total && Total > 0
            ? $"Repriced all {Total} listing(s)."
            : $"Repriced {Done} of {Total} listing(s)";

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
