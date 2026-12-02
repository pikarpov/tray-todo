using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;

namespace TrayTodo;

/// <summary>Text that is only decoration (icon glyphs, a placeholder that repeats the field's name): hidden from screen readers.</summary>
public sealed class DecorativeText : TextBlock
{
    protected override AutomationPeer? OnCreateAutomationPeer() => null;
}

/// <summary>The "more above / below" arrow: reported off-screen while its hint is faded out, so screen readers skip it.</summary>
public sealed class HintButton : Button
{
    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    sealed class Peer(HintButton owner) : ButtonAutomationPeer(owner)
    {
        protected override bool IsOffscreenCore() =>
            VisualTreeHelper.GetParent(Owner) is UIElement { IsHitTestVisible: false } || base.IsOffscreenCore();
    }
}
