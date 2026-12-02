using TrayTodo;
using Xunit;

namespace TrayTodo.Tests;

public class SinceLabelTests
{
    static readonly DateOnly Today = new(2026, 12, 1); // a Tuesday

    [Theory]
    [InlineData(0, "")]
    [InlineData(1, "since yesterday")]
    [InlineData(3, "since Sat")]
    [InlineData(6, "since Wed")]
    [InlineData(12, "since Nov 19")]
    public void Labels(int daysAgo, string expected)
    {
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = new("en-US");
        try { Assert.Equal(expected, SinceConverter.Label(Today.AddDays(-daysAgo), Today)); }
        finally { System.Globalization.CultureInfo.CurrentCulture = culture; }
    }
}
