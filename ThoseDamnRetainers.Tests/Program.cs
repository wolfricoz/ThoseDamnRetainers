using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ThoseDamnRetainers.Models;
using ThoseDamnRetainers.Services;

namespace ThoseDamnRetainers.Tests;

/// <summary>
/// Exercises the transfer planner — the part with genuinely fiddly rules, and the part that decides
/// what requests get sent to the game. No Dalamud, no FFXIV.
///
/// Run with: dotnet run --project ThoseDamnRetainers.Tests
/// </summary>
public static class Program
{
    private const uint Shard = 5u;      // stacks to 999
    private const uint Ore = 12u;       // stacks to 999
    private const uint Sword = 900u;    // stacks to 1
    private const uint FireShard = 2u;  // a crystal: fixed slot, stacks to 9999

    private static int failures;
    private static int checks;

    public static int Main()
    {
        Console.WriteLine("Those Damn Retainers - planner tests");
        Console.WriteLine("====================================");
        Console.WriteLine();

        WholeStackIntoEmptySlot();
        PartialStackSplitsFirst();
        MergesOntoAnExistingStack();
        DrainsSeveralSourceSlots();
        KeepsHighQualitySeparate();
        PrefersMergingOverBurningASlot();
        ReportsWhenThereIsNoRoom();
        ReportsWhenItCannotSplit();
        ReportsWhatIsSimplyNotThere();
        UnstackablesAlwaysNeedAFreeSlot();
        ConsolidateMergesAndKeepsOrder();
        SnapshotAnswersWhatTheExecutorAsks();
        CrystalsMoveAsAWholePile();
        CrystalSlotsAreNotSpareRoom();
        ReservedSlotsAreLeftAlone();
        PricingNeverGivesItAway();
        ListingsStayWithinWhatTheGameAllows();
        GuardsRefuseWhatTheGameWould();
        NothingReachesTheGameExceptThroughOneDoor();

        Console.WriteLine();
        Console.WriteLine(failures == 0
            ? $"All {checks} checks passed."
            : $"{failures} of {checks} checks FAILED.");

        return failures == 0 ? 1 - 1 : 1;
    }

    // ------------------------------------------------------------------ cases

    private static void WholeStackIntoEmptySlot()
    {
        Case("a whole stack goes across in one move");

        var retainer = New().Bag(Bag.RetainerPage1, 5, (Shard, false, 99)).Build();
        var bags = New().Bag(Bag.Inventory1, 5).Build();

        var operations = RunToCompletion(retainer, bags, [new WishLine(Shard, false, 99)]);

        Check("one operation", operations.Count == 1);
        Check("it is a move", operations[0].Kind == OperationKind.Move);
        Check("it carries the whole stack", operations[0].Amount == 99);
        Check("into the first free slot", operations[0].DstBag == Bag.Inventory1 && operations[0].DstSlot == 0);
    }

    private static void PartialStackSplitsFirst()
    {
        Case("asking for part of a stack peels it open first");

        var retainer = New().Bag(Bag.RetainerPage1, 5, (Shard, false, 99)).Build();
        var bags = New().Bag(Bag.Inventory1, 5).Build();

        var operations = RunToCompletion(retainer, bags, [new WishLine(Shard, false, 5)]);

        Check("two operations", operations.Count == 2);
        Check("the first is a split", operations[0].Kind == OperationKind.Split);
        Check("it peels off exactly what was asked", operations[0].Amount == 5);
        Check("the split stays inside the retainer", operations[0].SrcBag == Bag.RetainerPage1);
        Check("the second is a move", operations[1].Kind == OperationKind.Move);
        Check("of the peeled-off stack", operations[1].Amount == 5 && operations[1].SrcSlot == 1);
    }

    private static void MergesOntoAnExistingStack()
    {
        Case("a matching stack in the bags is topped up rather than a slot spent");

        var retainer = New().Bag(Bag.RetainerPage1, 5, (Shard, false, 50)).Build();
        var bags = New().Bag(Bag.Inventory1, 5, (Shard, false, 900)).Build();

        var operations = RunToCompletion(retainer, bags, [new WishLine(Shard, false, 50)]);

        Check("one operation", operations.Count == 1);
        Check("onto the stack that is already there", operations[0].DstSlot == 0);

        var (_, after) = TransferPlanner.Simulate(retainer, bags, operations[0]);
        Check("the stack grew instead of a new one appearing", after.TotalOf(Shard, false) == 950);
        Check("no extra slot was used", after.FreeSlotCount == 4);
    }

    private static void DrainsSeveralSourceSlots()
    {
        Case("an amount spanning several stacks takes whole ones first, then the remainder");

        var retainer = New().Bag(Bag.RetainerPage1, 5, (Shard, false, 99), (Shard, false, 99)).Build();
        var bags = New().Bag(Bag.Inventory1, 5).Build();

        var operations = RunToCompletion(retainer, bags, [new WishLine(Shard, false, 150)]);

        Check("three operations", operations.Count == 3);
        Check("the first move takes a full stack", operations[0].Kind == OperationKind.Move && operations[0].Amount == 99);
        Check("then the remainder is split off", operations[1].Kind == OperationKind.Split && operations[1].Amount == 51);
        Check("and carried across", operations[2].Kind == OperationKind.Move && operations[2].Amount == 51);
        Check("150 in total", operations.Where(o => o.Kind == OperationKind.Move).Sum(o => o.Amount) == 150);
    }

    private static void KeepsHighQualitySeparate()
    {
        Case("high quality and normal are never mixed up");

        var retainer = New()
            .Bag(Bag.RetainerPage1, 5, (Ore, false, 20), (Ore, true, 20))
            .Build();

        var bags = New().Bag(Bag.Inventory1, 5).Build();

        var operations = RunToCompletion(retainer, bags, [new WishLine(Ore, true, 20)]);

        Check("one operation", operations.Count == 1);
        Check("it takes the high quality slot", operations[0].SrcSlot == 1);
        Check("and is marked as such", operations[0].Hq);

        var check = TransferPlanner.Check(retainer, bags, [new WishLine(Ore, true, 40)], Limits());
        Check("asking for more HQ than exists falls short", check.Shortfalls.Count == 1);
        Check("by exactly the missing 20", check.Shortfalls[0].Missing == 20);
        Check("because there are no more", check.Shortfalls[0].Reason == ShortfallReason.NotInStock);
    }

    private static void PrefersMergingOverBurningASlot()
    {
        Case("a second stack lands on the first rather than taking another slot");

        // The bags hold 990 of 999, so the first stack cannot take a whole 99 - but the stack this
        // very batch just created can.
        var retainer = New().Bag(Bag.RetainerPage1, 5, (Shard, false, 99), (Shard, false, 99)).Build();
        var bags = New().Bag(Bag.Inventory1, 2, (Shard, false, 990)).Build();

        var operations = RunToCompletion(retainer, bags, [new WishLine(Shard, false, 198)]);

        Check("two operations", operations.Count == 2);
        Check("the first fills the empty slot", operations[0].DstSlot == 1);
        Check("the second merges into it", operations[1].DstSlot == 1);

        var (_, after) = Replay(retainer, bags, operations);
        Check("all 198 arrived", after.TotalOf(Shard, false) == 990 + 198);
        Check("and the bags are full", after.FreeSlotCount == 0);
    }

    private static void ReportsWhenThereIsNoRoom()
    {
        Case("a batch that will not fit is refused up front");

        var retainer = New().Bag(Bag.RetainerPage1, 5, (Shard, false, 99)).Build();
        var bags = New().Bag(Bag.Inventory1, 2, (Ore, false, 999), (Ore, false, 999)).Build();

        var check = TransferPlanner.Check(retainer, bags, [new WishLine(Shard, false, 99)], Limits());

        Check("nothing is planned", check.Operations == 0);
        Check("it is not ok", !check.Ok);
        Check("the whole 99 falls short", check.Shortfalls.Single().Missing == 99);
        Check("because there is no room", check.Shortfalls.Single().Reason == ShortfallReason.NoRoom);
    }

    private static void ReportsWhenItCannotSplit()
    {
        Case("a part-stack out of a full retainer page is refused, not fudged");

        var retainer = New().Bag(Bag.RetainerPage1, 2, (Shard, false, 99), (Ore, false, 99)).Build();
        var bags = New().Bag(Bag.Inventory1, 5).Build();

        var check = TransferPlanner.Check(retainer, bags, [new WishLine(Shard, false, 5)], Limits());

        Check("nothing is planned", check.Operations == 0);
        Check("5 fall short", check.Shortfalls.Single().Missing == 5);
        Check("because there is nowhere to split into", check.Shortfalls.Single().Reason == ShortfallReason.CannotSplit);

        // One free slot in the same page is all it takes.
        var roomier = New().Bag(Bag.RetainerPage1, 3, (Shard, false, 99), (Ore, false, 99)).Build();
        var ok = TransferPlanner.Check(roomier, bags, [new WishLine(Shard, false, 5)], Limits());

        Check("with a free slot it plans fine", ok.Ok);
        Check("as a split and a move", ok.Operations == 2);
    }

    private static void ReportsWhatIsSimplyNotThere()
    {
        Case("asking for more than is lying there reports the difference");

        var retainer = New().Bag(Bag.RetainerPage1, 5, (Shard, false, 30)).Build();
        var bags = New().Bag(Bag.Inventory1, 5).Build();

        var check = TransferPlanner.Check(retainer, bags, [new WishLine(Shard, false, 100)], Limits());

        Check("the 30 that exist are still planned", check.Operations == 1);
        Check("30 counted as moved", check.ItemsMoved == 30);
        Check("70 short", check.Shortfalls.Single().Missing == 70);
        Check("because they are not there", check.Shortfalls.Single().Reason == ShortfallReason.NotInStock);
    }

    private static void UnstackablesAlwaysNeedAFreeSlot()
    {
        Case("gear never merges, so it always costs a slot");

        var retainer = New().Bag(Bag.RetainerPage1, 5, (Sword, false, 1)).Build();
        var bags = New().Bag(Bag.Inventory1, 2, (Sword, false, 1)).Build();

        var operations = RunToCompletion(retainer, bags, [new WishLine(Sword, false, 1)]);

        Check("one operation", operations.Count == 1);
        Check("into the empty slot, not onto the one already held", operations[0].DstSlot == 1);

        var full = New().Bag(Bag.Inventory1, 1, (Sword, false, 1)).Build();
        var check = TransferPlanner.Check(retainer, full, [new WishLine(Sword, false, 1)], Limits());

        Check("with no free slot it is refused", check.Shortfalls.Single().Reason == ShortfallReason.NoRoom);
    }

    private static void ConsolidateMergesAndKeepsOrder()
    {
        Case("duplicate lines are added up and empty ones dropped");

        var lines = TransferPlanner.Consolidate([
            new WishLine(Ore, false, 10),
            new WishLine(Shard, false, 0),
            new WishLine(Ore, false, 5),
            new WishLine(Ore, true, 3),
        ]);

        Check("two lines survive", lines.Count == 2);
        Check("the first is the one typed first", lines[0].ItemId == Ore && !lines[0].Hq);
        Check("with the amounts added", lines[0].Amount == 15);
        Check("HQ stays its own line", lines[1].Hq && lines[1].Amount == 3);
    }

    /// <summary>
    /// These two are how the executor decides a request has actually landed, so they are worth
    /// pinning down even though they look trivial.
    /// </summary>
    private static void SnapshotAnswersWhatTheExecutorAsks()
    {
        Case("a snapshot can be asked about one slot and about stack counts");

        var bags = New().Bag(Bag.Inventory1, 4, (Shard, false, 99), (Shard, true, 5), (Ore, false, 1)).Build();

        Check("a filled slot comes back", bags.SlotAt(Bag.Inventory1, 0)?.Quantity == 99);
        Check("an empty one comes back empty", bags.SlotAt(Bag.Inventory1, 3)?.IsEmpty == true);
        Check("a slot past the end is null", bags.SlotAt(Bag.Inventory1, 9) is null);
        Check("a container not in the snapshot is null", bags.SlotAt(Bag.RetainerPage1, 0) is null);

        Check("stacks are counted per item", bags.StackCountIn(Bag.Inventory1, Shard, false) == 1);
        Check("high quality counts separately", bags.StackCountIn(Bag.Inventory1, Shard, true) == 1);
        Check("an absent item counts zero", bags.StackCountIn(Bag.Inventory1, Sword, false) == 0);
        Check("an absent container counts zero", bags.StackCountIn(Bag.RetainerPage1, Shard, false) == 0);

        // What a split looks like from the executor's side: the total is unchanged, but there is
        // one stack more than before.
        var split = TransferPlanner.Simulate(bags, New().Bag(Bag.Inventory2, 4).Build(),
            Operation.Split(Shard, false, bags.SlotAt(Bag.Inventory1, 0)!.Value, 20)).Source;

        Check("the total is untouched by a split", split.TotalOf(Shard, false) == 99);
        Check("but there is one stack more", split.StackCountIn(Bag.Inventory1, Shard, false) == 2);
    }

    private static void CrystalsMoveAsAWholePile()
    {
        Case("crystals go across whole, into the matching slot on the other side");

        var retainer = New().At(Bag.RetainerCrystals, 18, (3, FireShard, false, 500)).Build();
        var bags = New().Bag(Bag.Inventory1, 5).At(Bag.Crystals, 18).Build();

        var operations = RunToCompletion(retainer, bags, [new WishLine(FireShard, false, 500)]);

        Check("one operation", operations.Count == 1);
        Check("it is a move", operations[0].Kind == OperationKind.Move);
        Check("of the whole pile", operations[0].Amount == 500);
        Check("into the crystal pouch", operations[0].DstBag == Bag.Crystals);
        Check("at the same slot", operations[0].DstSlot == 3);

        var partial = TransferPlanner.Check(retainer, bags, [new WishLine(FireShard, false, 200)], Limits());

        Check("asking for part of it plans nothing", partial.Operations == 0);
        Check("and says why", partial.Shortfalls.Single().Reason == ShortfallReason.WholeStackOnly);

        // Already holding some: it tops the pile up, it does not need an empty slot.
        var some = New().Bag(Bag.Inventory1, 5).At(Bag.Crystals, 18, (3, FireShard, false, 900)).Build();
        var onto = RunToCompletion(retainer, some, [new WishLine(FireShard, false, 500)]);

        Check("merging onto a pile you already have works", onto.Count == 1);
        Check("still at the same slot", onto[0].DstSlot == 3);
    }

    private static void CrystalSlotsAreNotSpareRoom()
    {
        Case("an empty crystal slot is not somewhere to put a sword");

        var retainer = New().Bag(Bag.RetainerPage1, 5, (Sword, false, 1)).Build();

        // Bags are full; the crystal pouch has seventeen empty slots that must not tempt anyone.
        var bags = New().Bag(Bag.Inventory1, 1, (Ore, false, 1)).At(Bag.Crystals, 18, (0, FireShard, false, 10)).Build();

        Check("empty crystal slots are not counted as free", bags.FreeSlotCount == 0);

        var check = TransferPlanner.Check(retainer, bags, [new WishLine(Sword, false, 1)], Limits());

        Check("nothing is planned", check.Operations == 0);
        Check("because there is genuinely no room", check.Shortfalls.Single().Reason == ShortfallReason.NoRoom);
    }

    private static void ReservedSlotsAreLeftAlone()
    {
        Case("a reserve of free slots is not spent");

        var retainer = New()
            .Bag(Bag.RetainerPage1, 5, (Sword, false, 1), (Sword, false, 1), (Sword, false, 1), (Sword, false, 1))
            .Build();

        var bags = New().Bag(Bag.Inventory1, 5).Build();
        var reserve = new PlannerOptions { ReserveDestinationSlots = 3 };

        var check = TransferPlanner.Check(retainer, bags, [new WishLine(Sword, false, 4)], Limits(), reserve);

        Check("only the slots above the reserve are used", check.Operations == 2);
        Check("two got across", check.ItemsMoved == 2);
        Check("three slots are still free", check.FreeDestinationSlots == 3);
        Check("the rest is reported as no room", check.Shortfalls.Single().Reason == ShortfallReason.NoRoom);

        // Topping up a stack already there costs no slot, so the reserve does not block it.
        var stacked = New().Bag(Bag.RetainerPage1, 5, (Shard, false, 50)).Build();
        var holding = New().Bag(Bag.Inventory1, 5, (Shard, false, 900)).Build();
        var strict = new PlannerOptions { ReserveDestinationSlots = 99 };

        var merge = TransferPlanner.Check(stacked, holding, [new WishLine(Shard, false, 50)], Limits(), strict);

        Check("merging is allowed however tight the reserve", merge.Ok);
        Check("in a single operation", merge.Operations == 1);
    }

    private static void PricingNeverGivesItAway()
    {
        Case("the pricing rules never produce a giveaway");

        Check("matching leaves it alone", Pricing.Apply(1000, PricingRule.MatchLowest, 1, 5f) == 1000);
        Check("a gil undercut takes exactly that off", Pricing.Apply(1000, PricingRule.UndercutGil, 1, 5f) == 999);
        Check("a bigger undercut works too", Pricing.Apply(1000, PricingRule.UndercutGil, 250, 5f) == 750);
        Check("a percentage rounds down", Pricing.Apply(1000, PricingRule.UndercutPercent, 1, 5f) == 950);

        // The cases that would cost real money.
        Check("undercutting past zero floors at 1", Pricing.Apply(50, PricingRule.UndercutGil, 500, 5f) == 1);
        Check("a 1 gil listing cannot go to 0", Pricing.Apply(1, PricingRule.UndercutGil, 1, 5f) == 1);
        Check("99% off still leaves something", Pricing.Apply(100, PricingRule.UndercutPercent, 1, 99f) == 1);
        Check("a nonsensical percentage is clamped", Pricing.Apply(1000, PricingRule.UndercutPercent, 1, 500f) == 10);
        Check("a negative undercut is ignored", Pricing.Apply(1000, PricingRule.UndercutGil, -50, 5f) == 1000);

        Check("no known price means no price", Pricing.Apply(0, PricingRule.UndercutGil, 1, 5f) == 0);
    }

    /// <summary>
    /// The market board takes at most ninety-nine per listing, crystals excepted. The game function
    /// this plugin calls does not enforce that, so these rules are the only thing standing between a
    /// large stack and a listing no player could have created by hand.
    /// </summary>
    private static void ListingsStayWithinWhatTheGameAllows()
    {
        Case("a listing never holds more than the market board allows");

        Check("a 99 stack lists whole", MarketLimits.MaxListing(99) == 99);
        Check("a 999 stack is capped at 99", MarketLimits.MaxListing(999) == 99);
        Check("a single item is still 1", MarketLimits.MaxListing(1) == 1);
        Check("a nonsense stack size is treated as 1", MarketLimits.MaxListing(0) == 1);

        Check("crystals are the exception", MarketLimits.MaxListing(9999) == 9999);
        Check("and are told apart by stack size", MarketLimits.IsCrystal(9999));
        Check("a 999 material is not a crystal", !MarketLimits.IsCrystal(999));

        Check("asking for 500 of a 999 stack gives 99", MarketLimits.Clamp(500, 999) == 99);
        Check("asking for 50 of a 999 stack gives 50", MarketLimits.Clamp(50, 999) == 50);
        Check("asking for 5000 crystals is allowed", MarketLimits.Clamp(5000, 9999) == 5000);
        Check("asking for more crystals than stack caps", MarketLimits.Clamp(20000, 9999) == 9999);
        Check("a negative amount comes back as nothing", MarketLimits.Clamp(-5, 999) == 0);
    }

    private static void GuardsRefuseWhatTheGameWould()
    {
        Case("the guards refuse anything the game's own interface would");

        // Containers nobody should be reaching into.
        Check("an untouchable container is refused",
            Guards.Move((Bag)1000, 0, Bag.Inventory1, 0, 25, 25).Refused);
        Check("a slot past the end is refused",
            Guards.Move(Bag.RetainerPage1, 99, Bag.Inventory1, 0, 25, 25).Refused);
        Check("a slot onto itself is refused",
            Guards.Move(Bag.Inventory1, 3, Bag.Inventory1, 3, 25, 25).Refused);
        Check("an ordinary move is allowed",
            Guards.Move(Bag.RetainerPage1, 3, Bag.Inventory1, 0, 25, 25).Allowed);

        // Splits.
        Check("splitting the whole stack is refused", Guards.Split(Bag.RetainerPage1, 0, 99, 25, 99).Refused);
        Check("splitting more than is there is refused", Guards.Split(Bag.RetainerPage1, 0, 200, 25, 99).Refused);
        Check("splitting nothing is refused", Guards.Split(Bag.RetainerPage1, 0, 0, 25, 99).Refused);
        Check("splitting a crystal pouch is refused", Guards.Split(Bag.Crystals, 0, 5, 18, 999).Refused);
        Check("an ordinary split is allowed", Guards.Split(Bag.RetainerPage1, 0, 5, 25, 99).Allowed);

        // Listings: the one that started all this.
        var big = Guards.Listing(Bag.RetainerPage1, 0, 999, 999, 999, 1000, 0, 25);
        Check("listing 999 is allowed but trimmed", big.Allowed && big.Amount == 99);

        var crystals = Guards.Listing(Bag.RetainerPage1, 0, 5000, 9999, 9999, 1000, 0, 25);
        Check("crystals keep their larger amount", crystals.Allowed && crystals.Amount == 5000);

        Check("a price of zero is refused",
            Guards.Listing(Bag.RetainerPage1, 0, 1, 1, 99, 0, 0, 25).Refused);
        Check("an absurd price is refused",
            Guards.Listing(Bag.RetainerPage1, 0, 1, 1, 99, Guards.MaxUnitPrice + 1, 0, 25).Refused);
        Check("listing more than is held is refused",
            Guards.Listing(Bag.RetainerPage1, 0, 50, 10, 99, 1000, 0, 25).Refused);
        Check("listing from an empty slot is refused",
            Guards.Listing(Bag.RetainerPage1, 0, 1, 0, 99, 1000, 0, 25).Refused);
        Check("a sale slot past twenty is refused",
            Guards.Listing(Bag.RetainerPage1, 0, 1, 1, 99, 1000, 20, 25).Refused);

        // Repricing.
        Check("repricing an empty slot is refused", Guards.Reprice(0, 1000, 0).Refused);
        Check("repricing to zero is refused", Guards.Reprice(0, 0, 5057).Refused);
        Check("an ordinary reprice is allowed", Guards.Reprice(0, 1000, 5057).Allowed);
    }

    /// <summary>
    /// The rules above only help if everything goes through them. This walks the plugin's own source
    /// and fails if any file other than the gateway so much as mentions one of the game functions
    /// that changes something. It is the check that makes the others impossible to forget.
    /// </summary>
    private static void NothingReachesTheGameExceptThroughOneDoor()
    {
        Case("no code reaches the game except through the one gateway");

        var root = FindSolutionRoot();
        if (root is null)
        {
            Check("the plugin sources were found", false);
            return;
        }

        // Anything that changes game state. Reads are not listed: they cannot create a bad state.
        // Anything that changes game state. Reads are left out: they cannot create a bad state.
        // Plain strings rather than a pattern: a pattern that is subtly wrong matches nothing and
        // turns this whole check into a green light that means nothing. That happened once already.
        string[] mutators =
        [
            "MoveItemSlot",
            "SplitItem",
            "MoveToRetainerMarket",
            "MoveFromRetainerMarketToPlayerInventory",
            "MoveFromRetainerMarketToRetainerInventory",
            "SetRetainerMarketPrice",
            "DiscardItem",
        ];

        const string gateway = "GameActions.cs";

        var offenders = new List<string>();
        var scanned = 0;

        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "ThoseDamnRetainers"), "*.cs",
                     SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")) continue;
            if (file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")) continue;
            if (Path.GetFileName(file) == gateway) continue;

            scanned++;

            foreach (var line in File.ReadAllLines(file))
            {
                var trimmed = line.TrimStart();

                // A comment explaining why the gateway exists is not a call.
                if (trimmed.StartsWith("//") || trimmed.StartsWith("*")) continue;

                foreach (var mutator in mutators)
                    if (trimmed.Contains(mutator, StringComparison.Ordinal))
                        offenders.Add($"{Path.GetFileName(file)}: {mutator}");
            }
        }

        // A scan that reached nothing, or a matcher that matches nothing, would both pass in silence
        // - which is the exact failure this check exists to prevent.
        Check("the plugin's sources were actually read", scanned > 10);
        Check("the matcher itself still bites", mutators.Any("SetRetainerMarketPrice(0, 1);".Contains));

        Check($"only {gateway} talks to the game", offenders.Count == 0);

        foreach (var offender in offenders.Distinct())
            Console.WriteLine($"         {offender}");
    }
    private static string? FindSolutionRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "ThoseDamnRetainers.sln"))) return directory.FullName;
            directory = directory.Parent;
        }

        return null;
    }

    // ------------------------------------------------------------------ harness

    private static void Case(string name)
    {
        Console.WriteLine();
        Console.WriteLine(name);
    }

    private static void Check(string what, bool ok)
    {
        checks++;
        if (!ok) failures++;
        Console.WriteLine($"  [{(ok ? "ok  " : "FAIL")}] {what}");
    }

    /// <summary>
    /// Drives the planner the way the executor does — one operation at a time, re-deciding from the
    /// state each one leaves behind.
    /// </summary>
    private static List<Operation> RunToCompletion(
        InventorySnapshot source,
        InventorySnapshot destination,
        List<WishLine> wish,
        PlannerOptions? options = null)
    {
        var lines = TransferPlanner.Consolidate(wish);
        var remaining = lines.Select(l => l.Amount).ToArray();
        var operations = new List<Operation>();

        while (operations.Count < 200)
        {
            var outstanding = new List<WishLine>();
            for (var i = 0; i < lines.Count; i++)
                if (remaining[i] > 0)
                    outstanding.Add(lines[i] with { Amount = remaining[i] });

            if (outstanding.Count == 0) break;

            var operation = TransferPlanner.Next(source, destination, outstanding, Limits(), options);
            if (operation is null) break;

            (source, destination) = TransferPlanner.Simulate(source, destination, operation);
            operations.Add(operation);

            if (operation.Kind != OperationKind.Move) continue;

            for (var i = 0; i < lines.Count; i++)
            {
                if (lines[i].ItemId != operation.ItemId || lines[i].Hq != operation.Hq) continue;
                remaining[i] -= operation.Amount;
                break;
            }
        }

        return operations;
    }

    private static (InventorySnapshot Source, InventorySnapshot Destination) Replay(
        InventorySnapshot source,
        InventorySnapshot destination,
        IEnumerable<Operation> operations)
    {
        foreach (var operation in operations)
            (source, destination) = TransferPlanner.Simulate(source, destination, operation);

        return (source, destination);
    }

    private static Builder New() => new();

    private static IStackLimits Limits() => new TestLimits();

    private sealed class TestLimits : IStackLimits
    {
        private static readonly Dictionary<uint, int> Sizes = new()
        {
            [Shard] = 999,
            [Ore] = 999,
            [Sword] = 1,
            [FireShard] = 9999,
        };

        public int MaxStack(uint itemId) => Sizes.GetValueOrDefault(itemId, 999);
    }

    private sealed class Builder
    {
        private readonly List<BagSnapshot> bags = [];

        public Builder Bag(Bag bag, int size, params (uint Item, bool Hq, int Quantity)[] items)
        {
            var slots = new SlotSnapshot[size];

            for (var i = 0; i < size; i++)
                slots[i] = i < items.Length
                    ? new SlotSnapshot(bag, (ushort)i, items[i].Item, items[i].Hq, items[i].Quantity)
                    : SlotSnapshot.Empty(bag, (ushort)i);

            bags.Add(new BagSnapshot(bag, slots));
            return this;
        }

        /// <summary>Places items at explicit slot indices, which is what crystal pouches need.</summary>
        public Builder At(Bag bag, int size, params (ushort Slot, uint Item, bool Hq, int Quantity)[] items)
        {
            var slots = new SlotSnapshot[size];

            for (var i = 0; i < size; i++)
                slots[i] = SlotSnapshot.Empty(bag, (ushort)i);

            foreach (var (slot, item, hq, quantity) in items)
                slots[slot] = new SlotSnapshot(bag, slot, item, hq, quantity);

            bags.Add(new BagSnapshot(bag, slots));
            return this;
        }

        public InventorySnapshot Build() => new(bags);
    }
}
