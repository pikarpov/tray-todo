using TrayTodo;
using Xunit;

namespace TrayTodo.Tests;

public class LinksTests
{
    [Theory]
    [InlineData("see https://example.com/a?b=1 now", 8, "https://example.com/a?b=1")]
    [InlineData("see https://example.com/a?b=1 now", 3, null)]          // the space before it
    [InlineData("(docs at https://x.org/p_(1)).", 12, "https://x.org/p_(1)")] // keeps its own brackets, drops the rest
    [InlineData("go to www.example.com.", 8, "https://www.example.com")]
    [InlineData("http://a.b, then", 0, "http://a.b")]
    [InlineData("ftp://files.example.com", 3, null)]                      // web links only
    [InlineData("just https:// here", 7, null)]
    [InlineData("no link", 2, null)]
    [InlineData("https://a.b", 99, null)]
    public void Finds_the_link_under_a_character(string text, int index, string? expected) =>
        Assert.Equal(expected, Links.At(text, index));
}
