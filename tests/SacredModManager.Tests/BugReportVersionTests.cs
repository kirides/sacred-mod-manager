using SacredModManager.Core.App;
using Xunit;

namespace SacredModManager.Tests;

public class BugReportVersionTests
{
    [Theory]
    [InlineData("1.2", "1.2", "1.2", "1.2")]
    [InlineData("1.2", "1.3", "1.3", "1.2 (from x.dll; version file says 1.3; manager installed 1.3)")]
    [InlineData(null, "1.3", "1.2", "1.3 (manager installed 1.2)")]
    [InlineData(null, null, "1.2", "1.2")]
    [InlineData(null, null, "", "not found")]
    public void TheDllCountsAndDisagreementsAreNamed(string? dll, string? file, string? managed, string expected)
        => Assert.Equal(expected, BugReport.DescribeVersion("x.dll", dll, file, managed));
}
