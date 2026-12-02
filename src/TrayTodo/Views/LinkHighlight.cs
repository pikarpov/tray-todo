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
/// each link's characters again in the accent color exactly over the originals, on a patch of the
/// row's own background that hides them (one set of glyph edges, so the text stays as crisp as the
/// rest). Takes no input; part of the row, so drag snapshots include it. Finished tasks keep their
/// muted look, and a selection shows the plain text so its highlight isn't covered.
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
        // The patch under a link must match what's behind it, which changes on hover, focus and theme.
        Loaded += (_, _) => WatchBackgrounds(true);
        Unloaded += (_, _) => WatchBackgrounds(false);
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
        if (e.OldValue is TextBox old) { old.TextChanged -= self.Refresh; old.SizeChanged -= self.Refresh; old.SelectionChanged -= self.Refresh; }
        if (e.NewValue is TextBox box) { box.TextChanged += self.Refresh; box.SizeChanged += self.Refresh; box.SelectionChanged += self.Refresh; }
        self.InvalidateVisual();
    }

    void OnItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TaskItem.Done)) Refresh(sender, e);
    }

    static readonly DependencyPropertyDescriptor BorderBackground = DependencyPropertyDescriptor.FromProperty(Border.BackgroundProperty, typeof(Border));
    static readonly DependencyPropertyDescriptor PanelBackground = DependencyPropertyDescriptor.FromProperty(Panel.BackgroundProperty, typeof(Panel));
    static readonly DependencyPropertyDescriptor ControlBackground = DependencyPropertyDescriptor.FromProperty(Control.BackgroundProperty, typeof(Control));

    void WatchBackgrounds(bool on)
    {
        for (DependencyObject? e = VisualTreeHelper.GetParent(this); e != null; e = VisualTreeHelper.GetParent(e))
        {
            var d = e switch { Border => BorderBackground, Panel => PanelBackground, Control => ControlBackground, _ => null };
            if (d == null) continue;
            if (on) d.AddValueChanged(e, OnBackgroundChanged); else d.RemoveValueChanged(e, OnBackgroundChanged);
        }
    }

    void OnBackgroundChanged(object? sender, EventArgs e) { if (_drawn) InvalidateVisual(); }

    /// <summary>The solid color showing behind this element: the nearest ancestor background that isn't transparent.</summary>
    Brush? BackgroundBehind()
    {
        for (DependencyObject? e = VisualTreeHelper.GetParent(this); e != null; e = VisualTreeHelper.GetParent(e))
        {
            var brush = e switch { Border b => b.Background, Panel p => p.Background, Control c => c.Background, _ => null };
            if (brush is SolidColorBrush { Color.A: 255 }) return brush;
            if (brush != null && brush is not SolidColorBrush { Color.A: 0 }) return null; // not a plain color: leave the text alone
        }
        return null;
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
        if (Box is not { } box || !box.IsArrangeValid || box.SelectionLength > 0 || DataContext is TaskItem { Done: true }) return;
        var ranges = Links.Ranges(box.Text);
        if (ranges.Count == 0) return;
        if (TryFindResource("Accent") is not Brush brush || BackgroundBehind() is not { } background) return;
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
                    var last = box.GetRectFromCharacterIndex(i - 1, trailingEdge: true);
                    Draw(dc, box.Text[runStart..i], f, last.Right, offset, typeface, box.FontSize, brush, background, dip);
                    first = null;
                }
                if (!at.IsEmpty && first == null) { first = at; runStart = i; }
            }
        }
    }

    void Draw(DrawingContext dc, string text, Rect first, double right, Point offset, Typeface typeface, double size,
        Brush brush, Brush background, double dip)
    {
        text = text.TrimEnd(); // a wrapped line's trailing space draws nothing
        if (text.Length == 0) return;
        // Hide the original glyphs (a pixel of slack each side for their antialiased edges), then
        // draw the link on that solid ground.
        var patch = new Rect(first.Left + offset.X - 1, first.Top + offset.Y, Math.Max(0, right - first.Left) + 2, first.Height);
        dc.DrawRectangle(background, null, patch);
        var ft = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, size, brush, dip);
        dc.DrawText(ft, new Point(first.Left + offset.X, first.Top + offset.Y));
        _drawn = true;
    }
}
