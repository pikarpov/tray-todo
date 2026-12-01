using System.ComponentModel;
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

    public event PropertyChangedEventHandler? PropertyChanged;

    void Raise([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed record HistoryDay(System.DateOnly Day, string Label, System.Collections.Generic.List<TaskItem> Items);
