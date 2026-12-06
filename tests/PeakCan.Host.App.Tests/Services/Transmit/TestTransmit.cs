using System.IO;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Transmit;
using PeakCan.Host.App.Tests.Services;
using PeakCan.Host.App.ViewModels;

namespace PeakCan.Host.App.Tests.Services.Transmit;

/// <summary>AppShell 等测试只需要一个可用的统一发送 VM，不关心发送细节。</summary>
internal static class TestTransmit
{
    public static TransmitViewModel CreateVm(TransmitExecutor? executor = null) => new(
        executor ?? TestExecutor.Create(new RecordingSend(), new FakeTimerFactory()),
        new TransmitLibrary(Path.Combine(Path.GetTempPath(), "pk-" + Guid.NewGuid().ToString("N") + ".json")),
        new DbcService(NullLogger<DbcService>.Instance),
        NullLogger<TransmitViewModel>.Instance);
}
