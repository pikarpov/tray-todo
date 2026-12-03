using System;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace TrayTodo;

public sealed class TaskItem : INotifyPropertyChanged
{
    string _text = "";
    bool _done;

    public string Text
    {
        get => _text;
        set
        {
            if (_text == value) return;
            _text = value;
            Raise();
            Raise(nameof(IsEmpty));
        }
    }

    public bool Done
    {
        get => _done;
        set
        {
            if (_done == value) return;
            _done = value;
            Raise();
        }
    }

    public bool IsEmpty => string.IsNullOrWhiteSpace(_text);

    DateOnly? _since;

    /// <summary>For a task carried over from an earlier day: the day it was first on. Null for a task added today.</summary>
    public DateOnly? Since
    {
        get => _since;
        set
        {
            if (_since == value) return;
            _since = value;
            Raise();
            Raise(nameof(Carried));
        }
    }

    public bool Carried => _since != null;

    Repeat? _repeat;

    /// <summary>For a repeating task: on which days it comes back. Null for a one-off task.</summary>
    public Repeat? Repeat
    {
        get => _repeat;
        set
        {
            if (_repeat == value) return;
            _repeat = value;
            Raise();
            Raise(nameof(Repeats));
            Raise(nameof(RepeatText));
        }
    }

    public bool Repeats => _repeat != null;

    /// <summary>"Repeats Mon, Wed until Sat, Dec 20", for the repeat button's tooltip and screen readers.</summary>
    public string RepeatText => _repeat is { } r ? r.Sentence(CultureInfo.CurrentCulture) : "";

    bool _dragging;

    /// <summary>UI-only: this row is being dragged. Not saved.</summary>
    public bool IsDragging
    {
        get => _dragging;
        set
        {
            if (_dragging == value) return;
            _dragging = value;
            Raise();
        }
    }

    /// <summary>What a screen reader announces for the row.</summary>
    public override string ToString() =>
        IsEmpty ? "Add a task" : Text + (Done ? ", done" : "") + (Repeats ? ", r" + RepeatText[1..] : "");

    public event PropertyChangedEventHandler? PropertyChanged;

    void Raise([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
