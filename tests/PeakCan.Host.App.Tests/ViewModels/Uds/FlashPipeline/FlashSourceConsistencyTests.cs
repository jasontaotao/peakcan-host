using System.IO;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.ViewModels.Uds.FlashPipeline;
using PeakCan.Host.Core.Uds.FlashPipeline;
using System.Windows;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.Uds.FlashPipeline;

public sealed class FlashSourceConsistencyTests
{
    [Fact]
    public void Fingerprint_Changes_When_Source_Bytes_Change()
    {
        var path = Path.Combine(Path.GetTempPath(), $"flashfingerprint_{Guid.NewGuid():N}.bin");
        File.WriteAllBytes(path, [1, 2, 3]);
        try
        {
            var first = SourceFileFingerprint.TryCapture(path);
            File.WriteAllBytes(path, [1, 2, 4]);
            var second = SourceFileFingerprint.TryCapture(path);

            first.Should().NotBeNull();
            second.Should().NotBeNull();
            first!.Matches(second).Should().BeFalse();
            first.ShortHash.Should().HaveLength(12);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Fingerprint_Detects_Content_Change_When_Metadata_Is_Unchanged()
    {
        var path = Path.Combine(Path.GetTempPath(), $"flashfingerprint_cache_{Guid.NewGuid():N}.bin");
        File.WriteAllBytes(path, [1, 2, 3]);
        try
        {
            var first = SourceFileFingerprint.TryCapture(path);
            var originalWriteTime = File.GetLastWriteTimeUtc(path);
            File.WriteAllBytes(path, [1, 2, 4]);
            File.SetLastWriteTimeUtc(path, originalWriteTime);
            var second = SourceFileFingerprint.TryCapture(path);

            first.Should().NotBeNull();
            second.Should().NotBeNull();
            first!.Matches(second).Should().BeFalse();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void FirmwareInventory_Marks_Source_As_Changed()
    {
        var path = Path.Combine(Path.GetTempPath(), $"flashinventory_{Guid.NewGuid():N}.bin");
        File.WriteAllBytes(path, [1, 2, 3]);
        try
        {
            var file = FirmwareFileParser.ParseRawBinary(path);
            new FirmwareInventoryItem(file).IsSourceStale.Should().BeFalse();

            File.WriteAllBytes(path, [1, 2, 4]);
            var refreshed = new FirmwareInventoryItem(file);

            refreshed.IsSourceStale.Should().BeTrue();
            refreshed.StatusText.Should().Contain("变更");
            refreshed.MetadataText.Should().Contain("SHA-256");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ReloadFirmwareCommand_Reparses_Source_And_Preserves_Raw_Address()
    {
        var path = Path.Combine(Path.GetTempPath(), $"flashreload_{Guid.NewGuid():N}.bin");
        File.WriteAllBytes(path, [1, 2, 3]);
        try
        {
            var vm = new FlashPanelViewModel(
                new NoopFactory(),
                NullLogger<FlashPanelViewModel>.Instance)
            {
                CurrentProfile = FlashProfile.CreateDefault(),
            };
            var parsed = FirmwareFileParser.ParseRawBinary(path);
            var original = parsed with
            {
                Segments = new[]
                {
                    parsed.Segments[0] with { StartAddress = 0x0800_0000 },
                },
            };
            vm.CurrentProfile.FirmwareFiles.Add(original);
            vm.SelectedFirmwareFile = original;

            File.WriteAllBytes(path, [1, 2, 4, 5]);
            vm.ReloadFirmwareFileCommand.CanExecute(null).Should().BeTrue();
            vm.ReloadFirmwareFileCommand.Execute(null);

            var reloaded = vm.CurrentProfile.FirmwareFiles.Should().ContainSingle().Which;
            reloaded.Segments[0].StartAddress.Should().Be(0x0800_0000);
            reloaded.Segments[0].Data.Should().Equal(1, 2, 4, 5);
            new FirmwareInventoryItem(reloaded).IsSourceStale.Should().BeFalse();
            vm.SelectedFirmwareFile.Should().BeSameAs(reloaded);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ReloadFlashDriverCommand_Replaces_Loaded_Snapshot()
    {
        var path = Path.Combine(Path.GetTempPath(), $"flashdriverreload_{Guid.NewGuid():N}.bin");
        File.WriteAllBytes(path, [9, 8, 7]);
        try
        {
            var vm = new FlashPanelViewModel(
                new NoopFactory(),
                NullLogger<FlashPanelViewModel>.Instance)
            {
                CurrentProfile = FlashProfile.CreateDefault(),
            };
            var parsed = FirmwareFileParser.ParseRawBinary(path);
            vm.CurrentProfile.FlashDriver = new FlashDriver(path, [9, 8, 7])
            {
                Segments = parsed.Segments,
                SourceFingerprint = parsed.SourceFingerprint,
            };
            vm.RefreshFlashDriverInventoryStateCommand.Execute(null);

            File.WriteAllBytes(path, [9, 8, 6, 5]);
            vm.ReloadFlashDriverCommand.CanExecute(null).Should().BeTrue();
            vm.ReloadFlashDriverCommand.Execute(null);

            vm.CurrentProfile.FlashDriver!.Data.Should().Equal(9, 8, 6, 5);
            vm.CurrentProfile.FlashDriver.SourceFingerprint.Should().NotBeNull();
            vm.FlashDriverInventory!.IsSourceStale.Should().BeFalse();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ReloadFirmwareCommand_Rejects_Raw_Address_Overflow()
    {
        var path = Path.Combine(Path.GetTempPath(), $"flashreload_overflow_{Guid.NewGuid():N}.bin");
        File.WriteAllBytes(path, [1, 2]);
        try
        {
            var vm = new FlashPanelViewModel(
                new NoopFactory(),
                NullLogger<FlashPanelViewModel>.Instance)
            {
                CurrentProfile = FlashProfile.CreateDefault(),
            };
            var parsed = FirmwareFileParser.ParseRawBinary(path);
            var original = parsed with
            {
                Segments = new[] { parsed.Segments[0] with { StartAddress = uint.MaxValue - 1 } },
            };
            vm.CurrentProfile.FirmwareFiles.Add(original);
            vm.SelectedFirmwareFile = original;

            File.WriteAllBytes(path, [1, 2, 3, 4]);
            vm.ReloadFirmwareFileCommand.Execute(null);

            vm.Status.Should().Be(FlashStatus.Failed);
            vm.StatusMessage.Should().Contain("地址");
            vm.CurrentProfile.FirmwareFiles.Should().ContainSingle().Which.Should().BeSameAs(original);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ReloadAllFirmwareFilesCommand_Reparses_All_And_Preserves_Order()
    {
        var firstPath = Path.Combine(Path.GetTempPath(), $"flashreload_all_a_{Guid.NewGuid():N}.bin");
        var secondPath = Path.Combine(Path.GetTempPath(), $"flashreload_all_b_{Guid.NewGuid():N}.bin");
        File.WriteAllBytes(firstPath, [1, 2]);
        File.WriteAllBytes(secondPath, [3, 4]);
        try
        {
            var vm = new FlashPanelViewModel(
                new NoopFactory(),
                NullLogger<FlashPanelViewModel>.Instance)
            {
                CurrentProfile = FlashProfile.CreateDefault(),
            };
            var firstParsed = FirmwareFileParser.ParseRawBinary(firstPath);
            var first = firstParsed with
            {
                Segments = new[]
                {
                    firstParsed.Segments[0] with { StartAddress = 0x1000 },
                },
            };
            var secondParsed = FirmwareFileParser.ParseRawBinary(secondPath);
            var second = secondParsed with
            {
                Segments = new[]
                {
                    secondParsed.Segments[0] with { StartAddress = 0x2000 },
                },
            };
            vm.CurrentProfile.FirmwareFiles.Add(first);
            vm.CurrentProfile.FirmwareFiles.Add(second);
            vm.SelectedFirmwareFile = second;

            File.WriteAllBytes(firstPath, [1, 2, 5]);
            File.WriteAllBytes(secondPath, [3, 4, 6]);
            vm.ReloadAllFirmwareFilesCommand.CanExecute(null).Should().BeTrue();
            vm.ReloadAllFirmwareFilesCommand.Execute(null);

            var files = vm.CurrentProfile.FirmwareFiles;
            files.Should().HaveCount(2);
            files[0].Path.Should().Be(firstPath);
            files[0].Segments[0].StartAddress.Should().Be(0x1000);
            files[0].Segments[0].Data.Should().Equal(1, 2, 5);
            files[1].Path.Should().Be(secondPath);
            files[1].Segments[0].StartAddress.Should().Be(0x2000);
            files[1].Segments[0].Data.Should().Equal(3, 4, 6);
            vm.SelectedFirmwareFile.Should().BeSameAs(files[1]);
            vm.Status.Should().Be(FlashStatus.Idle);
            vm.StatusMessage.Should().Contain("2/2");
        }
        finally
        {
            File.Delete(firstPath);
            File.Delete(secondPath);
        }
    }

    [Fact]
    public void ReloadAllFirmwareFilesCommand_Keeps_Old_Snapshot_When_One_File_Fails()
    {
        var validPath = Path.Combine(Path.GetTempPath(), $"flashreload_partial_a_{Guid.NewGuid():N}.bin");
        var missingPath = Path.Combine(Path.GetTempPath(), $"flashreload_partial_b_{Guid.NewGuid():N}.bin");
        File.WriteAllBytes(validPath, [1, 2]);
        File.WriteAllBytes(missingPath, [3, 4]);
        try
        {
            var vm = new FlashPanelViewModel(
                new NoopFactory(),
                NullLogger<FlashPanelViewModel>.Instance)
            {
                CurrentProfile = FlashProfile.CreateDefault(),
            };
            var valid = FirmwareFileParser.ParseRawBinary(validPath);
            var missing = FirmwareFileParser.ParseRawBinary(missingPath);
            vm.CurrentProfile.FirmwareFiles.Add(valid);
            vm.CurrentProfile.FirmwareFiles.Add(missing);
            File.WriteAllBytes(validPath, [1, 2, 5]);
            File.Delete(missingPath);

            vm.ReloadAllFirmwareFilesCommand.Execute(null);

            vm.CurrentProfile.FirmwareFiles[0].Segments[0].Data.Should().Equal(1, 2, 5);
            vm.CurrentProfile.FirmwareFiles[1].Should().BeSameAs(missing);
            vm.Status.Should().Be(FlashStatus.Idle);
            vm.StatusMessage.Should().Contain("1/2").And.Contain("1 个失败");
        }
        finally
        {
            File.Delete(validPath);
            File.Delete(missingPath);
        }
    }

    [Fact]
    public void CheckConfiguration_Reports_Changed_Profile_Source()
    {
        var path = Path.Combine(Path.GetTempPath(), $"flashpreflight_{Guid.NewGuid():N}.bin");
        File.WriteAllBytes(path, [1, 2, 3]);
        try
        {
            var vm = new FlashPanelViewModel(
                new NoopFactory(),
                NullLogger<FlashPanelViewModel>.Instance)
            {
                CurrentProfile = FlashProfile.CreateDefault(),
            };
            foreach (var step in vm.CurrentProfile.Steps.Where(step =>
                         step.Kind is not (FlashStepKind.SecurityAccess or FlashStepKind.DownloadTransfer)))
                step.IsEnabled = false;
            vm.CurrentProfile.Steps.Single(step => step.Kind == FlashStepKind.SecurityAccess)
                .SecurityAccess!.ManualKeyHex = "AABBCCDD";
            var firmware = FirmwareFileParser.ParseRawBinary(path);
            vm.CurrentProfile.FirmwareFiles.Add(firmware);
            vm.CurrentProfile.Steps.Single(step => step.Kind == FlashStepKind.DownloadTransfer)
                .Download!.SegmentIndex = 0;

            vm.CheckConfigurationCommand.Execute(null);
            vm.PreflightIssues.Should().NotContain(issue => issue.Message.Contains("已变更"));

            File.WriteAllBytes(path, [1, 2, 4]);
            vm.CheckConfigurationCommand.Execute(null);

            vm.PreflightIssues.Should().Contain(issue =>
                issue.Severity == PreflightSeverity.Warning
                && issue.Message.Contains("已变更")
                && issue.ResourceKind == PreflightResourceKind.Firmware
                && issue.ResourcePath == path);

            var sourceIssue = vm.PreflightIssues.Single(issue => issue.Message.Contains("已变更"));
            vm.SelectedPreflightIssue = sourceIssue;
            vm.SelectedFirmwareFile.Should().BeSameAs(firmware);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ReloadFirmwareCommand_Shows_Impact_Before_Replacement()
    {
        var path = Path.Combine(Path.GetTempPath(), $"flashreload_preview_{Guid.NewGuid():N}.bin");
        File.WriteAllBytes(path, [1, 2, 3]);
        var prompt = new CapturingPrompt(confirm: false);
        try
        {
            var vm = new FlashPanelViewModel(
                new NoopFactory(),
                NullLogger<FlashPanelViewModel>.Instance,
                messageBoxPrompt: prompt)
            {
                CurrentProfile = FlashProfile.CreateDefault(),
            };
            var original = FirmwareFileParser.ParseRawBinary(path);
            vm.CurrentProfile.FirmwareFiles.Add(original);
            vm.SelectedFirmwareFile = original;
            File.WriteAllBytes(path, [1, 2, 3, 4]);

            vm.ReloadFirmwareFileCommand.Execute(null);

            vm.CurrentProfile.FirmwareFiles.Should().ContainSingle().Which.Should().BeSameAs(original);
            vm.StatusMessage.Should().Contain("已取消");
            prompt.Message.Should().Contain("旧版本").And.Contain("新版本")
                .And.Contain("载荷 3").And.Contain("载荷 4")
                .And.Contain("SHA-256");
            vm.SourceReloadPreviewText.Should().Contain("载荷 3").And.Contain("载荷 4");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Start_Stops_When_Source_Changes_During_Confirmation()
    {
        var path = Path.Combine(Path.GetTempPath(), $"flashconfirm_{Guid.NewGuid():N}.bin");
        File.WriteAllBytes(path, [1, 2, 3]);
        try
        {
            var vm = new FlashPanelViewModel(
                new NoopFactory(),
                NullLogger<FlashPanelViewModel>.Instance,
                messageBoxPrompt: new MutatingPrompt(path))
            {
                CurrentProfile = FlashProfile.CreateDefault(),
            };
            foreach (var step in vm.CurrentProfile.Steps.Where(step =>
                         step.Kind is not (FlashStepKind.SecurityAccess or FlashStepKind.DownloadTransfer)))
                step.IsEnabled = false;
            vm.CurrentProfile.Steps.Single(step => step.Kind == FlashStepKind.SecurityAccess)
                .SecurityAccess!.ManualKeyHex = "AABBCCDD";
            vm.CurrentProfile.FirmwareFiles.Add(FirmwareFileParser.ParseRawBinary(path));
            vm.CurrentProfile.Steps.Single(step => step.Kind == FlashStepKind.DownloadTransfer)
                .Download!.SegmentIndex = 0;

            await vm.StartAsync();

            vm.StatusMessage.Should().Contain("确认期间源文件发生变化");
            vm.IsFlashing.Should().BeFalse();
        }
        finally
        {
            File.Delete(path);
        }
    }

    private sealed class NoopFactory : ISecondaryFlashStackFactory
    {
        public ISecondaryFlashStack Build(
            FlashStepSnapshot securityStep,
            PeakCan.HIL.Core.Uds.IsoTp.CanIdConfig programmingCanId)
            => throw new InvalidOperationException("The consistency test must not build a stack.");
    }

    private sealed class MutatingPrompt(string path) : IMessageBoxPrompt
    {
        public Task<MessageBoxResult> ShowAsync(string title, string message, Window? owner)
            => Task.FromResult(MessageBoxResult.No);

        public Task<MessageBoxResult> ShowInformationAsync(string title, string message, Window? owner)
            => Task.FromResult(MessageBoxResult.OK);

        public bool Confirm(string title, string message, Window? owner)
        {
            File.WriteAllBytes(path, [1, 2, 4]);
            return true;
        }
    }

    private sealed class CapturingPrompt(bool confirm) : IMessageBoxPrompt
    {
        public string Message { get; private set; } = string.Empty;

        public Task<MessageBoxResult> ShowAsync(string title, string message, Window? owner)
            => Task.FromResult(MessageBoxResult.No);

        public Task<MessageBoxResult> ShowInformationAsync(string title, string message, Window? owner)
            => Task.FromResult(MessageBoxResult.OK);

        public bool Confirm(string title, string message, Window? owner)
        {
            Message = message;
            return confirm;
        }
    }
}
