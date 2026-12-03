using FluentAssertions;
using PeakCan.Host.App;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels;

/// <summary>
/// 第 7 批：工作区关闭确认理由的纯函数测试。
/// UDS 的既有判定仍由 <see cref="AppShellViewModelUdsCloseTests"/> 覆盖；
/// 本类只补 Script / ECU Editor 以及无风险路径。
/// </summary>
public sealed class WorkspaceClosePromptTests
{
    private static string? Reason(
        string? viewTypeId,
        bool scriptRunning = false,
        bool unsavedScript = false,
        bool unsavedEditor = false)
        => AppShell.ClosePromptReasonForView(
            viewTypeId,
            isScriptRunning: scriptRunning,
            hasUnsavedScript: unsavedScript,
            hasUnsavedEcuEditor: unsavedEditor,
            isUdsView: false,
            isLastLiveUds: false,
            isFlashing: false,
            hasUnsavedTransportEdits: false);

    [Fact]
    public void Script_Running_Explains_That_Closing_Requests_Stop()
    {
        Reason("script", scriptRunning: true).Should()
            .Contain("仍在运行").And.Contain("请求停止");
    }

    [Fact]
    public void Script_Unsaved_Explains_The_Draft_Tradeoff()
    {
        var reason = Reason("script", unsavedScript: true);

        reason.Should().Contain("未保存").And.Contain("草稿");
        reason.Should().NotContain("无法恢复",
            "草稿会保留，写无法恢复就是谎报");
    }

    [Fact]
    public void Script_Running_And_Unsaved_Are_Listed_Together()
    {
        var reason = Reason("script", scriptRunning: true, unsavedScript: true);

        reason.Should().Contain("仍在运行").And.Contain("未保存");
        reason!.Split('\n').Count(line => line.Contains('•')).Should().Be(2,
            "两个风险合并成一次确认，不弹两次");
    }

    [Fact]
    public void EcuEditor_Unsaved_Explains_Data_Loss()
    {
        Reason("ecu.editor", unsavedEditor: true).Should()
            .Contain("未保存").And.Contain("无法恢复");
    }

    [Fact]
    public void No_Risk_Returns_Null()
    {
        Reason("script").Should().BeNull();
        Reason("ecu.editor").Should().BeNull();
        Reason("hil").Should().BeNull();
    }
}
