namespace ThoseDamnRetainers.Models;

/// <summary>
/// The inventory containers this plugin touches. The values mirror FFXIVClientStructs'
/// <c>InventoryType</c> exactly, so the game layer can cast straight across — keeping our own
/// copy is what lets the planner and its tests stay free of any game reference.
/// </summary>
public enum Bag : uint
{
    Inventory1 = 0,
    Inventory2 = 1,
    Inventory3 = 2,
    Inventory4 = 3,

    /// <summary>Shards, crystals and clusters. One fixed slot per type — see <see cref="Bags.IsFixedSlot"/>.</summary>
    Crystals = 2001,

    RetainerPage1 = 10000,
    RetainerPage2 = 10001,
    RetainerPage3 = 10002,
    RetainerPage4 = 10003,
    RetainerPage5 = 10004,
    RetainerPage6 = 10005,
    RetainerPage7 = 10006,

    RetainerCrystals = 12001,
}

public static class Bags
{
    /// <summary>Your own four bags, plus the crystal pouch.</summary>
    public static readonly Bag[] Player =
    [
        Bag.Inventory1, Bag.Inventory2, Bag.Inventory3, Bag.Inventory4, Bag.Crystals,
    ];

    /// <summary>The retainer's seven pages and its crystals. Market listings and worn gear are left alone.</summary>
    public static readonly Bag[] Retainer =
    [
        Bag.RetainerPage1, Bag.RetainerPage2, Bag.RetainerPage3, Bag.RetainerPage4,
        Bag.RetainerPage5, Bag.RetainerPage6, Bag.RetainerPage7, Bag.RetainerCrystals,
    ];

    /// <summary>
    /// The containers that must be loaded before the panel means anything. Crystals are left out:
    /// a retainer with none of them may never load that container, and waiting on it forever would
    /// keep the panel shut.
    /// </summary>
    public static readonly Bag[] RetainerPages =
    [
        Bag.RetainerPage1, Bag.RetainerPage2, Bag.RetainerPage3, Bag.RetainerPage4,
        Bag.RetainerPage5, Bag.RetainerPage6, Bag.RetainerPage7,
    ];

    public static Bag[] SourceFor(TransferDirection direction) =>
        direction == TransferDirection.Retrieve ? Retainer : Player;

    public static Bag[] DestinationFor(TransferDirection direction) =>
        direction == TransferDirection.Retrieve ? Player : Retainer;

    /// <summary>
    /// Crystal containers hold one slot per crystal type, always in the same place. Nothing else can
    /// be put in them, a stack there cannot be split, and an empty one is not a free slot — so they
    /// are kept out of every count and every search for somewhere to put things.
    /// </summary>
    public static bool IsFixedSlot(Bag bag) => bag is Bag.Crystals or Bag.RetainerCrystals;

    /// <summary>The container on the other side that a fixed slot corresponds to.</summary>
    public static Bag Mirror(Bag bag) => bag switch
    {
        Bag.Crystals => Bag.RetainerCrystals,
        Bag.RetainerCrystals => Bag.Crystals,
        _ => bag,
    };
}

public enum TransferDirection
{
    /// <summary>Retainer to your bags.</summary>
    Retrieve,

    /// <summary>Your bags to the retainer.</summary>
    Deposit,
}

public enum PresetMode
{
    /// <summary>Move exactly this many.</summary>
    Exact,

    /// <summary>Move however many it takes to end up holding this many.</summary>
    TopUp,
}

public enum OperationKind
{
    /// <summary>Move a whole slot across, either into an empty slot or merged onto a matching stack.</summary>
    Move,

    /// <summary>
    /// Peel an amount off a stack. The game's split only works inside one container and picks the
    /// landing slot itself, so this is always followed by a <see cref="Move"/> of the new stack.
    /// </summary>
    Split,
}

public enum ShortfallReason
{
    /// <summary>Fewer of these are lying there than were asked for.</summary>
    NotInStock,

    /// <summary>The receiving side has no slot that can take them.</summary>
    NoRoom,

    /// <summary>A part-stack was wanted, but the container holding it has no free slot to split into.</summary>
    CannotSplit,

    /// <summary>Crystals move as a whole pile or not at all: their container cannot be split.</summary>
    WholeStackOnly,
}

public enum DockSide
{
    Right,
    Left,
    Below,
}
