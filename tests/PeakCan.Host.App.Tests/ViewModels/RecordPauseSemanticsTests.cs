using System.IO;
using System.Linq;
using System.Xml.Linq;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.ViewModels;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels;

public sealed class RecordPauseSemanticsTests
{
    public RecordPauseSemanticsTests() => LeakedApplicationReset.CleanupLeakedApplication();

    private static XDocument Load(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PeakCan.Host.slnx")))
            dir = dir.Parent;
        return XDocument.Load(Path.Combine(dir!.FullName, relative));
    }

    [Fact]
    public void RecordHeader_ShowsStateAndSettings()
    {
        var doc = Load("src/PeakCan.Host.App/Views/RecordView.xaml");
        var text = doc.ToString();
        text.Should().Contain("录制设置");
        text.Should().Contain("{Binding RecordingStateText}");
        text.Should().Contain("{Binding IsArmed}");

        var vm = new RecordViewModel(
            new RecordService(NullLogger<RecordService>.Instance),
            NullLogger<RecordViewModel>.Instance);
        try
        {
            vm.RecordingStateText.Should().Be("待录");
        }
        finally
        {
            vm.Dispose();
        }
    }

    [Fact]
    public void CompactRecordingBar_ExposesStateAndStopInShellToolbar()
    {
        var doc = Load("src/PeakCan.Host.App/AppShell.xaml");
        var text = doc.ToString();
        text.Should().Contain("RecordingPanel.RecordingStateText");
        text.Should().Contain("RecordingPanel.StopCommand");
    }

    [Fact]
    public void PausedTrace_IncrementsSkippedAndResumeDoesNotBackfill()
    {
        var vm = new TraceViewModel();
        var channel = new ChannelId(0x51);
        CanFrame Frame(uint id) => new(
            new CanId(id, FrameFormat.Standard), new byte[] { 0x01 },
            FrameFlags.None, channel, Timestamp.FromMicroseconds(1));

        vm.IsPaused = true;
        vm.AppendBatchCore(new[] { Frame(0x100), Frame(0x101) });

        vm.Entries.Should().BeEmpty();
        vm.PausedSkippedCount.Should().Be(2);
        vm.StatusText.Should().Contain("暂停显示中");
        vm.StatusText.Should().Contain("跳过 2 帧");
        vm.StatusText.Should().Contain("不回填");
        vm.StatusText.Should().Contain("录制继续");

        vm.IsPaused = false;
        vm.AppendBatchCore(new[] { Frame(0x102) });

        vm.Entries.Should().HaveCount(1, "恢复后只显示后续新行，不回填暂停期间跳过的行");
        vm.PausedSkippedCount.Should().Be(2);
        vm.StatusText.Should().Contain("跳过 2 帧");
        vm.StatusText.Should().Contain("不回填");
    }

    [Fact]
    public void TraceView_PauseControlSaysPauseDisplay()
    {
        XNamespace ns = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var doc = Load("src/PeakCan.Host.App/Views/TraceView.xaml");
        var pause = doc.Descendants(ns + "CheckBox")
            .Single(c => (string?)c.Attribute("IsChecked") == "{Binding IsPaused}");
        ((string?)pause.Attribute("Content")).Should().Be("暂停显示");
        ((string?)pause.Attribute("ToolTip")).Should().Contain("不回填");
    }
}
