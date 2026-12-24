using NKS.WebDevConsole.Daemon.Data;

namespace NKS.WebDevConsole.Daemon.Tests;

public class MySqlOptionFileTests
{
    [Theory]
    [InlineData("plain", "\"plain\"")]
    [InlineData("a#b", "\"a#b\"")]
    [InlineData(@"a\nb", @"""a\\nb""")]
    [InlineData("a\"b", "\"a\\\"b\"")]
    [InlineData(" a b ", "\" a b \"")]
    public void Values_keep_their_characters(string value, string expected) =>
        Assert.Equal(expected, MySqlOptionFile.Quote(value));

    [Fact]
    public void A_line_break_cannot_add_an_option() =>
        Assert.Throws<InvalidOperationException>(() => MySqlOptionFile.Client("app", "x\nhost=evil.example", "127.0.0.1", 3306));
}
