using System;

namespace TrayTodo;

/// <summary>
/// One row of the History view. History is a single flat list of date headers and tasks so the
/// list can virtualize: only rows on screen get UI elements, however long the history grows.
/// </summary>
public abstract record HistoryRow;

/// <summary>A date heading, e.g. "Yesterday · Mon, Nov 30".</summary>
public sealed record HistoryHeader(string Label, bool First) : HistoryRow
{
    public override string ToString() => Label; // what a screen reader announces for the row
}

/// <summary>A task finished on <paramref name="Day"/>.</summary>
public sealed record HistoryEntry(DateOnly Day, TaskItem Item) : HistoryRow
{
    public override string ToString() => Item.Text;
}
