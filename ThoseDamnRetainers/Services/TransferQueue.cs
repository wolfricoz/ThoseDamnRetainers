using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Component.GUI;
using ThoseDamnRetainers.Models;

namespace ThoseDamnRetainers.Services;

/// <summary>
/// Carries out a batch, one request at a time.
///
/// Every move is a round trip to the server, so this never fires and forgets: it sends a request,
/// watches the containers until something visibly changes, waits out a short pause, and only then
/// works out the next step from whatever the bags now hold. That is slower than blasting the calls
/// out back to back, and it is the difference between a batch that lands and a client that thinks
/// it is holding items the server already took away.
///
/// Progress is measured by how much the receiving side has gained since the batch started, not by
/// counting requests. That way it stays correct no matter which slot the game chose to drop a split
/// stack into.
/// </summary>
public sealed class TransferQueue
{
    private readonly RetainerContext context;

    private readonly Dictionary<(uint ItemId, bool Hq), int> baseline = new();

    private List<WishLine> lines = [];

    private Operation? pending;
    private int pendingSourceStacks;
    private int pendingDestinationTotal;
    private long deadline;

    private long nextActionAt;
    private long waitingSince;

    /// <summary>
    /// Whether any request this batch sent was ever seen waiting on the server. If none was, the
    /// bags only changed on screen and everything is back the moment the retainer is reopened -
    /// which is worth saying out loud rather than reporting a batch that "worked".
    /// </summary>
    private bool sawServerRequest;
    private int emptyPlans;
    private int consecutiveTimeouts;
    private int operationsSent;
    private int operationsSinceProgress;
    private int movedAtLastCheck;

    /// <summary>A batch of any size is bounded by the slots in play; this only catches a runaway loop.</summary>
    private const int OperationCap = 2000;

    /// <summary>Splits make no progress on their own, so allow a generous run of them before giving up.</summary>
    private const int StallLimit = 30;

    /// <summary>
    /// How often to look again before believing the planner that there is nothing left to move.
    /// The client drops and refills the retainer's pages while the window is open, and a snapshot
    /// taken in one of those gaps looks exactly like an empty retainer.
    /// </summary>
    private const int EmptyPlanRetries = 4;

    /// <summary>How long to wait for the retainer's pages to come back before giving up on them.</summary>
    private const int LoadWaitMs = 15000;

    public TransferQueue(RetainerContext context) => this.context = context;

    public bool IsRunning { get; private set; }

    public TransferDirection Direction { get; private set; }

    /// <summary>Total items the batch set out to move.</summary>
    public int Wanted { get; private set; }

    /// <summary>Total items that have actually arrived on the other side.</summary>
    public int Moved { get; private set; }

    /// <summary>What is being carried right now, for the progress line.</summary>
    public string CurrentLabel { get; private set; } = string.Empty;

    /// <summary>How the last batch ended, shown under the buttons until the next one starts.</summary>
    public string LastReport { get; private set; } = string.Empty;

    public float Progress => Wanted <= 0 ? 0f : Math.Clamp((float)Moved / Wanted, 0f, 1f);

    // ------------------------------------------------------------------ control

    public void Start(TransferDirection direction, IReadOnlyList<WishLine> wish)
    {
        if (IsRunning) return;

        lines = TransferPlanner.Consolidate(wish);
        if (lines.Count == 0) return;

        if (!context.IsOpen)
        {
            LastReport = "No retainer inventory is open.";
            return;
        }

        Direction = direction;

        var destination = InventoryScanner.Scan(Bags.DestinationFor(direction));

        baseline.Clear();
        foreach (var line in lines)
            baseline[(line.ItemId, line.Hq)] = destination.TotalOf(line.ItemId, line.Hq);

        Wanted = lines.Sum(l => l.Amount);
        Moved = 0;
        movedAtLastCheck = 0;
        operationsSent = 0;
        operationsSinceProgress = 0;
        consecutiveTimeouts = 0;
        emptyPlans = 0;
        waitingSince = 0;
        sawServerRequest = false;
        pending = null;
        nextActionAt = 0;
        CurrentLabel = string.Empty;
        LastReport = string.Empty;
        IsRunning = true;

        Svc.Log.Information(
            $"TDR: starting a {direction} batch of {Wanted} item(s) across {lines.Count} line(s).");
    }

    public void Stop()
    {
        if (!IsRunning) return;
        Finish("stopped");
    }

    // ------------------------------------------------------------------ loop

    public void Tick()
    {
        if (!IsRunning) return;

        if (!Svc.ClientState.IsLoggedIn)
        {
            Finish("you logged out");
            return;
        }

        // Only the window actually going away ends a batch. The pages themselves drop out of memory
        // and come back while it is open, and mistaking that for "you walked off" is what killed
        // batches that used a longer pause: more time idle meant more chance of looking in a gap.
        if (!context.IsAddonOpen)
        {
            Finish("the retainer window closed");
            return;
        }

        if (!context.IsLoaded)
        {
            if (waitingSince == 0) waitingSince = Environment.TickCount64;
            else if (Environment.TickCount64 - waitingSince > LoadWaitMs)
                Finish("the retainer's pages never came back");

            return;
        }

        waitingSince = 0;

        // Zoning or a confirmation prompt: hold, do not abandon the batch.
        if (Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51]) return;
        if (IsPromptUp()) return;

        var now = Environment.TickCount64;

        // Reading every container is not free, and during the pause between two requests there is
        // by definition nothing to see. Only scan when there is a reason to look.
        if (pending is null && now < nextActionAt) return;

        var source = InventoryScanner.Scan(Bags.SourceFor(Direction));
        var destination = InventoryScanner.Scan(Bags.DestinationFor(Direction));

        RecountProgress(destination);

        if (pending is not null)
        {
            WaitForPending(source, destination, now);
            return;
        }

        var outstanding = Outstanding(destination);
        if (outstanding.Count == 0)
        {
            Finish(null);
            return;
        }

        if (operationsSent >= OperationCap)
        {
            Finish("it needed more steps than expected, so it stopped to be safe");
            return;
        }

        if (operationsSinceProgress >= StallLimit)
        {
            Finish("it stopped making progress");
            return;
        }

        var options = Plugin.Config.PlannerOptionsFor(Direction);

        var operation = TransferPlanner.Next(source, destination, outstanding, ItemNames.Limits.Instance, options);
        if (operation is null)
        {
            // Look again before concluding. A page that was momentarily unloaded is missing from the
            // snapshot entirely, which is indistinguishable from the items having been taken away.
            if (emptyPlans < EmptyPlanRetries)
            {
                emptyPlans++;
                nextActionAt = now + Math.Max(250, Plugin.Config.StepDelayMs);
                return;
            }

            var check = TransferPlanner.Check(source, destination, outstanding, ItemNames.Limits.Instance, options);
            Finish(Describe(check));
            return;
        }

        emptyPlans = 0;

        Send(operation, source, destination, now);
    }

    private void Send(Operation operation, InventorySnapshot source, InventorySnapshot destination, long now)
    {
        CurrentLabel = operation.Kind == OperationKind.Split
            ? $"Splitting {operation.Amount}x {ItemNames.NameOf(operation.ItemId, operation.Hq)}"
            : $"Moving {operation.Amount}x {ItemNames.NameOf(operation.ItemId, operation.Hq)}";

        pendingSourceStacks = source.StackCountIn(operation.SrcBag, operation.ItemId, operation.Hq);
        pendingDestinationTotal = destination.TotalOf(operation.ItemId, operation.Hq);
        deadline = now + Plugin.Config.StepTimeoutMs;

        var outcome = InventoryScanner.Execute(operation);
        if (!outcome.Sent)
        {
            Finish(outcome.Refusal);
            return;
        }

        pending = operation;
        operationsSent++;

        // Counted per request, not per frame: a split legitimately moves nothing, and the pause
        // between requests must not be mistaken for a stall.
        operationsSinceProgress++;
    }

    /// <summary>
    /// Has the request we sent actually taken effect? This looks for the specific change that
    /// request should cause rather than for any change at all — a venture returning or another
    /// plugin tidying a bag must not be mistaken for our own move landing.
    /// </summary>
    private bool HasLanded(Operation operation, InventorySnapshot source, InventorySnapshot destination)
    {
        if (operation.Kind == OperationKind.Split)
        {
            // The total does not change, but one more stack of it appears. The game picks where,
            // so accept it landing on either side.
            return source.StackCountIn(operation.SrcBag, operation.ItemId, operation.Hq) != pendingSourceStacks
                || destination.TotalOf(operation.ItemId, operation.Hq) != pendingDestinationTotal;
        }

        // A whole-slot move always empties the slot it came from: the planner never asks for a
        // move that only partly fits.
        return source.SlotAt(operation.SrcBag, operation.SrcSlot) is not { } origin
            || !origin.Holds(operation.ItemId, operation.Hq);
    }

    private void WaitForPending(InventorySnapshot source, InventorySnapshot destination, long now)
    {
        // Checked before the slot itself: the request is only in flight for a moment, and once the
        // server answers it is gone again.
        if (InventoryScanner.PendingRequests() > 0) sawServerRequest = true;

        if (HasLanded(pending!, source, destination))
        {
            // A batch only ever adds to the receiving side. If the total for this item went down,
            // the game did something other than what was asked - a swap where a merge was expected,
            // say - and carrying on would shuffle items around blindly.
            if (destination.TotalOf(pending!.ItemId, pending.Hq) < pendingDestinationTotal)
            {
                Finish("the game moved the stacks the other way, so it stopped rather than guess");
                return;
            }

            pending = null;
            consecutiveTimeouts = 0;
            nextActionAt = now + Plugin.Config.StepDelayMs;
            return;
        }

        if (now < deadline) return;

        Svc.Log.Warning($"TDR: no response to {pending!.Kind} of item {pending.ItemId}; retrying from live state.");

        pending = null;
        consecutiveTimeouts++;
        nextActionAt = now + Plugin.Config.StepDelayMs;

        if (consecutiveTimeouts >= 3)
            Finish("the game stopped responding to the requests");
    }

    // ------------------------------------------------------------------ bookkeeping

    /// <summary>What is still owed per line, measured against what the far side has gained.</summary>
    private List<WishLine> Outstanding(InventorySnapshot destination)
    {
        var result = new List<WishLine>();

        foreach (var line in lines)
        {
            var remaining = line.Amount - Gained(destination, line);
            if (remaining > 0) result.Add(line with { Amount = remaining });
        }

        return result;
    }

    private int Gained(InventorySnapshot destination, WishLine line)
    {
        var start = baseline.GetValueOrDefault((line.ItemId, line.Hq));
        return Math.Max(0, destination.TotalOf(line.ItemId, line.Hq) - start);
    }

    private void RecountProgress(InventorySnapshot destination)
    {
        Moved = lines.Sum(line => Math.Min(line.Amount, Gained(destination, line)));

        if (Moved <= movedAtLastCheck) return;

        movedAtLastCheck = Moved;
        operationsSinceProgress = 0;
    }

    private void Finish(string? reason)
    {
        IsRunning = false;
        pending = null;
        CurrentLabel = string.Empty;

        var summary = Moved >= Wanted
            ? $"Moved all {Wanted} item(s)."
            : $"Moved {Moved} of {Wanted} item(s)";

        if (Moved < Wanted)
            summary += reason is null ? "." : $" — {reason}.";
        else if (reason is not null)
            summary += $" ({reason})";

        // The failure that looks like success: the bags rearranged on screen, nothing reached the
        // server, and it will all be back as it was when the retainer is next opened.
        if (operationsSent > 0 && !sawServerRequest)
        {
            summary += " WARNING: the game never sent these to the server, so they will not stick. "
                     + "Close and reopen the retainer to see the real contents.";

            Svc.Log.Error("TDR: no inventory request was ever seen in flight - moves were client-side only.");
        }

        LastReport = summary;

        Svc.Log.Information("TDR: " + summary);

        if (Plugin.Config.ReportToChat)
            Svc.Chat.Print("[TDR] " + summary);
    }

    private static string Describe(Feasibility check)
    {
        if (check.Shortfalls.Count == 0) return "nothing left to move";

        var parts = check.Shortfalls
            .Take(3)
            .Select(s => $"{s.Missing}x {ItemNames.NameOf(s.ItemId, s.Hq)} ({Reason(s.Reason)})");

        var text = string.Join(", ", parts);
        if (check.Shortfalls.Count > 3) text += $" and {check.Shortfalls.Count - 3} more";

        return text;
    }

    public static string Reason(ShortfallReason reason) => reason switch
    {
        ShortfallReason.NotInStock => "not there any more",
        ShortfallReason.NoRoom => "no room on the other side",
        ShortfallReason.CannotSplit => "no free slot to split into",
        ShortfallReason.WholeStackOnly => "crystals move as a whole pile",
        _ => "unavailable",
    };

    private static unsafe bool IsPromptUp()
    {
        var prompt = Svc.GameGui.GetAddonByName<AtkUnitBase>("SelectYesno");
        return prompt != null && prompt->IsVisible;
    }
}
