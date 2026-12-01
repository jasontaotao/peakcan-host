using System.IO;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.ViewModels;
using PeakCan.HIL.Core;
using Xunit;

namespace PeakCan.Host.App.Tests.Views;

/// <summary>
/// 2c §3.6 / §9.1#24：真正移除实例时，帧接收、发布者、DbcLoaded 事件全部退订，
/// 实例可回收。Hide 不触发这些——隐藏的实例还能唤回。
/// </summary>
public sealed class TraceMultiInstanceTests
{
    private static CanFrame Frame(uint id)
        => new(new CanId(id, FrameFormat.Standard), new byte[] { 0x01 },
               FrameFlags.None, new ChannelId(0x51),
               Timestamp.FromMicroseconds(1_000_000UL));

    [Fact]
    public async Task Removed_Instance_Stops_Receiving_Frames()
    {
        var vm = new TraceViewModel();
        var hub = new TraceInstanceHub();
        hub.Register(vm);

        hub.Unregister(vm);
        await hub.AppendBatchAsync(new[] { Frame(0x100) });

        vm.Entries.Should().BeEmpty("移除后实例不得继续收帧（否则旧实例继续占内存）");
    }

    /// <summary>
    /// 2c §3.6：原先 <c>BindDbc</c> 只有 <c>+=</c> 没有 <c>-=</c>，真正 Remove 后旧 VM 被
    /// <c>DbcService.DbcLoaded</c> 一直持有，无法回收，且 DBC 重新加载时会去刷新一个
    /// 已不在工作区的实例。
    /// </summary>
    [Fact]
    public async Task DetachDbc_Stops_Reacting_To_Dbc_Reloads()
    {
        var dbc = new DbcService(NullLogger<DbcService>.Instance);
        var vm = new TraceViewModel(dbc);

        vm.DetachDbc();

        // DbcLoaded 只由真实解析成功触发（DbcService 没有 raise 接缝），
        // 所以写一个最小 DBC 文件走一次真实加载。
        var path = Path.Combine(Path.GetTempPath(), $"detach-{Guid.NewGuid():N}.dbc");
        await File.WriteAllTextAsync(path,
            "VERSION \"\"\nNS_ :\nBS_ :\nBU_: ECU1\nBO_ 256 M1: 8 ECU1\n" +
            " SG_ S1 : 0|8@1+ (1,0) [0|255] \"u\" ECU1\n");
        try
        {
            await dbc.LoadAsync(path, CancellationToken.None);

            vm.DbcMessageNames.Should().BeEmpty("退订后 DBC 重新加载不得再刷新已移除的实例");
        }
        finally { File.Delete(path); }
    }
}
