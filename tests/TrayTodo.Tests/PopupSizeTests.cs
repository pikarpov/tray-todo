using TrayTodo;
using Xunit;

namespace TrayTodo.Tests;

public class PopupSizeTests
{
    [Theory]
    [InlineData(1032, 1.0, 480)]  // 1920x1080 at 100%: full height
    [InlineData(1008, 2.0, 480)]  // 1920x1080 at 200%: 504 DIPs of room, still fits
    [InlineData(612, 1.5, 408)]   // 1280x720 at 150%: shrinks to the room there is
    [InlineData(1032, 2.5, 412)]  // 1920x1080 at 250%
    [InlineData(250, 2.0, 200)]   // absurdly little room: keep a usable minimum
    public void Popup_fits_above_the_taskbar(int availablePx, double scale, double expected) =>
        Assert.Equal(expected, MainWindow.FitHeight(availablePx, scale));

    [Fact]
    public void Larger_text_makes_it_taller_when_there_is_room() =>
        Assert.Equal(600, MainWindow.FitHeight(1032, 1.0, max: 600));
}
