using System;
using System.Collections.Generic;

namespace ThoseDamnRetainers.Models;

/// <summary>A saved shopping list: the same set of items and amounts, reusable at any retainer.</summary>
[Serializable]
public sealed class Preset
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Name { get; set; } = "New list";

    public TransferDirection Direction { get; set; } = TransferDirection.Retrieve;

    /// <summary>
    /// <see cref="PresetMode.Exact"/> moves this many. <see cref="PresetMode.TopUp"/> moves however
    /// many it takes to end up holding this many — which is the one that makes a crafting run quick.
    /// </summary>
    public PresetMode Mode { get; set; } = PresetMode.Exact;

    public List<PresetLine> Lines { get; set; } = [];

    public Preset Copy() => new()
    {
        Id = Guid.NewGuid(),
        Name = Name + " (copy)",
        Direction = Direction,
        Mode = Mode,
        Lines = Lines.ConvertAll(l => new PresetLine { ItemId = l.ItemId, Hq = l.Hq, Amount = l.Amount }),
    };
}

[Serializable]
public sealed class PresetLine
{
    public uint ItemId { get; set; }

    public bool Hq { get; set; }

    public int Amount { get; set; } = 1;
}
