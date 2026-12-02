using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace TrayTodo;

/// <summary>
/// Underlines the web links in a task's text box in the accent color, so they read as clickable
/// (a TextBox can't style part of its text). Lies over the text box in the same grid cell and
/// takes no input. Part of the row, so drag snapshots include it.
/// </summary>
public sealed class LinkUnderlines : FrameworkElement
{
    public static readonly DependencyProperty BoxProperty = DependencyProperty.Register(
        nameof(Box), typeof(TextBox), typeof(LinkUnderlines), new PropertyMetadata(null, OnBoxChanged));

    public TextBox? Box
    {
        get => (TextBox?)GetValue(BoxProperty);
        set => SetValue(BoxProperty, value);
    }

    public LinkUnderlines() => IsHitTestVisible = false;

    static void OnBoxChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var self = (LinkUnderlines)d;
        if (e.OldValue is TextBox old) { old.TextChanged -= self.Refresh; old.SizeChanged -= self.Refresh; }
        if (e.NewValue is TextBox box) { box.TextChanged += self.Refresh; box.SizeChanged += self.Refresh; }
        self.InvalidateVisual();
    }

    bool _drawn; // last render drew something (so a text with no links left needs one more clear)

    void Refresh(object? sender, EventArgs e)
    {
        if (Box is not { } box || (!_drawn && !Links.MayContain(box.Text))) return; // the common case: no work
        // Character positions are only right once the text box has laid out the new text.
        Dispatcher.InvokeAsync(InvalidateVisual, DispatcherPriority.Loaded);
    }

    protected override void OnRender(DrawingContext dc)
    {
        _drawn = false;
        if (Box is not { } box || !box.IsArrangeValid) return;
        var ranges = Links.Ranges(box.Text);
        if (ranges.Count == 0) return;
        if (TryFindResource("Accent") is not Brush brush) return;
        var offset = box.TranslatePoint(new Point(0, 0), this);
        var pen = new Pen(brush, 1);
        var drop = Math.Round(box.FontSize * 0.2); // from the line box's bottom up to just under the baseline

        foreach (var (start, length) in ranges)
        {
            // One stroke per visual line the link covers.
            Rect? line = null;
            for (var i = start; i < start + length; i++)
            {
                var a = box.GetRectFromCharacterIndex(i);
                var b = box.GetRectFromCharacterIndex(i, trailingEdge: true);
                if (a.IsEmpty || b.IsEmpty) continue;
                var ch = new Rect(new Point(Math.Min(a.Left, b.Left), a.Top), new Point(Math.Max(a.Left, b.Left), a.Bottom));
                if (line is { } l && Math.Abs(l.Top - ch.Top) < 1) line = Rect.Union(l, ch);
                else
                {
                    if (line is { } done) Stroke(dc, pen, done, offset, drop);
                    line = ch;
                }
            }
            if (line is { } last) Stroke(dc, pen, last, offset, drop);
        }
    }

    void Stroke(DrawingContext dc, Pen pen, Rect line, Point offset, double drop)
    {
        var y = Math.Round(line.Bottom + offset.Y - drop) + 0.5; // crisp 1px line
        dc.DrawLine(pen, new Point(line.Left + offset.X, y), new Point(line.Right + offset.X, y));
        _drawn = true;
    }
}
