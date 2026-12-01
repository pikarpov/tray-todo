using System;
using System.Collections.Generic;

namespace TrayTodo;

/// <summary>One day in the History view: its label and the tasks finished that day.</summary>
public sealed record HistoryDay(DateOnly Day, string Label, List<TaskItem> Items);
