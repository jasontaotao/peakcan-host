using PeakCan.Host.Core.HIL;
using Xunit;

namespace PeakCan.Host.Core.Tests.HIL;

public sealed class HilCaseLogDirectoryTests
{
    [Fact]
    public void Blank_Configured_Directory_Uses_LocalAppData_Default()
    {
        var root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"localapp_{Guid.NewGuid():N}");

        var resolved = HilCaseLogDirectory.Resolve("   ", root);

        Assert.Equal(
            System.IO.Path.GetFullPath(System.IO.Path.Combine(root, "PeakCanHost", "hil-reports", "case-logs")),
            resolved);
    }

    [Fact]
    public void Configured_Relative_Directory_Is_Trimmed_And_Made_Absolute()
    {
        var resolved = HilCaseLogDirectory.Resolve("  logs  ");

        Assert.Equal(System.IO.Path.GetFullPath("logs"), resolved);
        Assert.True(System.IO.Path.IsPathFullyQualified(resolved));
    }
}
