using System.Windows;
using FluentAssertions;
using PeakCan.Host.App.Tests.Collections;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels;

/// <summary>
/// Task 4：关闭窗口后 NM 的「无 Dispatcher」直跑分支必须被 <c>_disposed</c> 挡住。
/// <para>
/// 单独成类并加入 WPF 集合：该用例要求当前线程没有 <see cref="Application.Current"/>
/// （否则 OnNmProfileFilesChanged 会走 dispatcher 队列，而不是直跑分支）。
/// </para>
/// </summary>
[Collection(WpfAppTestCollection.Name)]
public sealed class TraceViewerNmDisposeGuardTests
{
    [Fact]
    public void Dispose_Stops_Nm_Direct_Branch()
    {
        LeakedApplicationReset.CleanupLeakedApplication();
        Application.Current.Should().BeNull("本用例必须在无 WPF Application 的线程运行");
        var vm = TraceViewerViewModelTests.NewVm();
        var before = vm.NmAnalysisRunCountForTest;

        vm.NmProfileFilesChangedForTest(Array.Empty<string>());
        vm.NmAnalysisRunCountForTest.Should().Be(before + 1,
            "未 Dispose 时无 Dispatcher 分支必须重算；先证明分支真的会跑");

        vm.Dispose();
        vm.NmProfileFilesChangedForTest(Array.Empty<string>());
        vm.NmAnalysisRunCountForTest.Should().Be(before + 1,
            "Dispose 后不得重新启动 NM 分析");
        vm.NmCtsForTest.Should().BeNull();
    }
}
