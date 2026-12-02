using System;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace TrayTodo;

/// <summary>
/// Shows the web links in a task in the accent color, like links anywhere else. A TextBox can only
/// color all of its text, so this element, lying over the text box in the same grid cell, draws
/// each link's characters again in the accent color exactly over the originals. Takes no input;
/// part of the row, so drag snapshots include it. Finished tasks keep their muted look.
/// </summary>
public sealed class LinkHighlight : FrameworkElement
{
    public static readonly DependencyProperty BoxProperty = DependencyProperty.Register(
        nameof(Box), typeof(TextBox), typeof(LinkHighlight), new PropertyMetadata(null, OnBoxChanged));

    public TextBox? Box
    {
        get => (TextBox?)GetValue(BoxProperty);
        set => SetValue(BoxProperty, value);
    }

    public LinkHighlight()
    {
        IsHitTestVisible = false;
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is TaskItem old) old.PropertyChanged -= OnItemChanged;
            if (e.NewValue is TaskItem item) item.PropertyChanged += OnItemChanged;
            InvalidateVisual();
        };
    }

    static void OnBoxChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var self = (LinkHighlight)d;
        if (e.OldValue is TextBox old) { old.TextChanged -= self.Refresh; old.SizeChanged -= self.Refresh; }
        if (e.NewValue is TextBox box) { box.TextChanged += self.Refresh; box.SizeChanged += self.Refresh; }
        self.InvalidateVisual();
    }

    void OnItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TaskItem.Done)) Refresh(sender, e);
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
        if (Box is not { } box || !box.IsArrangeValid || DataContext is TaskItem { Done: true }) return;
        var ranges = Links.Ranges(box.Text);
        if (ranges.Count == 0) return;
        if (TryFindResource("Accent") is not Brush brush) return;
        var offset = box.TranslatePoint(new Point(0, 0), this);
        var typeface = new Typeface(box.FontFamily, box.FontStyle, box.FontWeight, box.FontStretch);
        var dip = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        foreach (var (start, length) in ranges)
        {
            // One run per visual line the link covers (a long link wraps).
            var runStart = start;
            Rect? first = null;
            for (var i = start; i <= start + length; i++)
            {
                var at = i < start + length ? box.GetRectFromCharacterIndex(i) : Rect.Empty;
                if (first is { } f && (at.IsEmpty || Math.Abs(at.Top - f.Top) >= 1))
                {
                    Draw(dc, box.Text[runStart..i], f, offset, typeface, box.FontSize, brush, dip);
                    first = null;
                }
                if (!at.IsEmpty && first == null) { first = at; runStart = i; }
            }
        }
    }

    void Draw(DrawingContext dc, string text, Rect first, Point offset, Typeface typeface, double size, Brush brush, double dip)
    {
        text = text.TrimEnd(); // a wrapped line's trailing space draws nothing
        if (text.Length == 0) return;
        var ft = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, size, brush, dip);
        dc.DrawText(ft, new Point(first.Left + offset.X, first.Top + offset.Y));
        _drawn = true;
    }
}
