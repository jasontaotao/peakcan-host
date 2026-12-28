using PeakCan.HIL.Core.HIL;

namespace PeakCan.Host.App.ViewModels;

internal static class HilStatusText
{
    public static string Mode(HilMode mode) => mode switch
    {
        HilMode.TraceReplay => "离线回放",
        HilMode.Hardware => "硬件在环",
        HilMode.VirtualEcu => "虚拟 ECU",
        HilMode.Matrix => "多 ECU 矩阵",
        _ => mode.ToString(),
    };

    public static string Step(TestCaseStepKind kind, StepStatus status)
    {
        if (kind is TestCaseStepKind.InjectFault or TestCaseStepKind.ClearFault)
            return status switch
            {
                StepStatus.Passed => "已执行",
                StepStatus.Failed => "执行失败",
                StepStatus.Skipped => "未执行",
                _ => "说明",
            };
        return status switch
        {
            StepStatus.Passed => "通过",
            StepStatus.Failed => "失败",
            StepStatus.Skipped => "跳过",
            StepStatus.Comment => "注释",
            _ => status.ToString(),
        };
    }
}
