using NKS.WebDevConsole.Daemon.Data;

namespace NKS.WebDevConsole.Daemon.Tests;

public sealed class QueryValueTests
{
    [Fact]
    public void Repeated_column_names_are_numbered_so_no_value_is_lost()
    {
        Assert.Equal(["id", "total", "id (2)", "name", "id (3)"],
            DatabaseEndpoints.UniqueColumnNames(["id", "total", "id", "name", "id"]));
        Assert.Equal(["id", "id (3)", "id (2)"], DatabaseEndpoints.UniqueColumnNames(["id", "id", "id (2)"]));
    }

    [Theory]
    [InlineData(36 * 3600, "36:00:00")]
    [InlineData(-(838 * 3600 + 59 * 60 + 59), "-838:59:59")]
    [InlineData(65, "00:01:05")]
    [InlineData(1.5, "00:00:01.5")]
    public void Time_values_keep_hours_sign_and_fraction(double seconds, string expected)
    {
        Assert.Equal(expected, MySqlDriver.NormalizeValue(TimeSpan.FromSeconds(seconds)));
    }

    [Fact]
    public void Numbers_a_browser_cannot_hold_exactly_go_as_text()
    {
        Assert.Equal(9007199254740992L, MySqlDriver.NormalizeValue(9007199254740992L));
        Assert.Equal("9007199254740993", MySqlDriver.NormalizeValue(9007199254740993L));
        Assert.Equal("-9223372036854775808", MySqlDriver.NormalizeValue(long.MinValue));
        Assert.Equal("18446744073709551615", MySqlDriver.NormalizeValue(ulong.MaxValue));
        Assert.Equal(7UL, MySqlDriver.NormalizeValue(7UL));
    }
}
