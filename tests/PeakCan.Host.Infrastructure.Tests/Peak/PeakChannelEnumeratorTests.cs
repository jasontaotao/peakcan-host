using FluentAssertions;
using Peak.Can.Basic.BackwardCompatibility;
using PeakCan.Host.Infrastructure.Peak;
using Xunit;

namespace PeakCan.Host.Infrastructure.Tests.Peak;

public class PeakChannelEnumeratorTests
{
    [Theory]
    [InlineData(PCANBasic.PCAN_CHANNEL_AVAILABLE, true)]
    [InlineData(PCANBasic.PCAN_CHANNEL_PCANVIEW, true)]
    [InlineData(PCANBasic.PCAN_CHANNEL_OCCUPIED, true)]
    [InlineData(PCANBasic.PCAN_CHANNEL_UNAVAILABLE, false)]
    public void ShouldInclude_KeepsOccupiedChannels_SoOwnConnectedChannelStaysVisible(
        uint condition, bool expected)
    {
        // 回归：PEAK 对「本进程已初始化的通道」也报 OCCUPIED；过滤掉它会导致
        // 连接成功后重开连接设置枚举为空（通道下拉框空白 + 提示未检测到通道）。
        PeakChannelEnumerator.ShouldInclude(condition).Should().Be(expected);
    }
}
