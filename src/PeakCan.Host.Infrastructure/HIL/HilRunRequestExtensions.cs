using PeakCan.HIL.Core.HIL;
using PeakCan.Host.Infrastructure.Cli;
using PeakCan.Host.Core.HIL;

namespace PeakCan.Host.Infrastructure.HIL;

public static class HilRunRequestExtensions
{
    /// <summary>
    /// Convert a HilRunRequest to CLI args. Uses Mode to determine which path field is active.
    /// </summary>
    public static CliArgs ToCliArgs(this HilRunRequest r)
    {
        string? tracePath = null, hwChannel = null, ecuPath = null, matrixPath = null;
        switch (r.Mode)
        {
            case HilMode.TraceReplay: tracePath = r.TracePath; break;
            case HilMode.Hardware: hwChannel = r.HardwareChannel; break;
            case HilMode.VirtualEcu: ecuPath = r.EcuScriptPath; break;
            case HilMode.Matrix: matrixPath = r.MatrixPath; break;
        }

        return new CliArgs(
            DbcPath: r.DbcPath,
            SuitePath: r.SuitePath,
            TracePath: tracePath,
            OutputPath: null,
            Format: r.Format,
            HardwareChannel: hwChannel,
            UdsRequestId: r.UdsRequestId,
            UdsResponseId: r.UdsResponseId,
            EcuScriptPath: ecuPath,
            MatrixPath: matrixPath,
            GeneratorDir: r.GeneratorDir,
            HardwareChannels: r.HardwareChannels,
            SecOcConfigPath: r.SecOcConfigPath,
            SecOcStoreDir: r.SecOcStoreDir,
            SecOcEntropy: r.SecOcEntropy);
    }
}
