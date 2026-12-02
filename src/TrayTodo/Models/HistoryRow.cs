using System;

namespace TrayTodo;

/// <summary>
/// One row of the History view. History is a single flat list of date headers and tasks so the
/// list can virtualize: only rows on screen get UI elements, however long the history grows.
/// </summary>
public abstract record HistoryRow;

/// <summary>A day, e.g. "Yesterday · Mon, Nov 30", with how many tasks were finished on it; click to show or hide them.</summary>
public sealed record HistoryHeader(DateOnly Day, string Label, int Done, bool Expanded) : HistoryRow
{
    public string Count => $"{Done} done";

    /// <summary>What a screen reader announces for the row.</summary>
    public string Spoken => $"{Label}, {Count}, {(Expanded ? "expanded" : "collapsed")}";

    public override string ToString() => Spoken;
}

/// <summary>A task finished on <paramref name="Day"/>.</summary>
public sealed record HistoryEntry(DateOnly Day, TaskItem Item) : HistoryRow
{
    public override string ToString() => Item.Text;
}
