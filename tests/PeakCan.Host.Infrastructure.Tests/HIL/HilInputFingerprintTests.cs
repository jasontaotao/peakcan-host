using System.IO;
using PeakCan.HIL.Core.HIL;
using PeakCan.Host.Core.HIL;
using PeakCan.Host.Infrastructure.HIL;
using Xunit;

namespace PeakCan.Host.Infrastructure.Tests.HIL;

public sealed class HilInputFingerprintTests
{
    [Fact]
    public async Task Snapshot_Without_Fault_Switch_Has_Stable_Identity()
    {
        var folder = Directory.CreateTempSubdirectory("hil-fingerprint-");
        try
        {
            var dbc = Path.Combine(folder.FullName, "a.dbc");
            var suite = Path.Combine(folder.FullName, "a.suite.json");
            await File.WriteAllTextAsync(dbc, "VERSION \"\"");
            await File.WriteAllTextAsync(suite, """{"cases":[]}""");
            var request = new HilRunRequest(DbcPath: dbc, SuitePath: suite, Mode: HilMode.TraceReplay);

            var first = await HilInputFingerprint.CaptureAsync(request, default);
            var second = await HilInputFingerprint.CaptureAsync(request, default);

            Assert.Equal(first.Value, second.Value);
            Assert.False(string.IsNullOrWhiteSpace(first.Value));
            Assert.Null(typeof(HilRunRequest).GetProperty("EnableFaultInjection"));
        }
        finally
        {
            folder.Delete(true);
        }
    }
}
