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
}
