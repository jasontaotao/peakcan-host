using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using FluentAssertions;
using PeakCan.Host.Core.Uds.FlashPipeline;
using PeakCan.HIL.Core.Uds.IsoTp;

namespace PeakCan.Host.Core.Tests.Uds.FlashPipeline;

public class FlashRunContextTests
{
    private static CanIdConfig Programming() => new()
    {
        RequestId = 0x714,
        ResponseId = 0x760,
        FunctionalId = 0x7DF,
    };

    [Fact]
    public void Create_DeepCopiesSegmentBytes()
    {
        var raw = new byte[] { 1, 2, 3 };
        var files = new[] { new FirmwareImageFile("a.hex",
            new[] { new FirmwareImageSegment(0x0800_0000, ImmutableArray.Create(raw)) }) };

        var ctx = FlashRunContext.Create(Guid.NewGuid(),
            Array.Empty<FlashStepSnapshot>(), files, null,
            new Dictionary<int, FirmwareImage>(), Programming(), autoResetOnFailure: true);

        raw[0] = 0xAA;
        ctx.Segments[0].Data[0].Should().Be(1);
    }

    [Fact]
    public void Create_FlattensSegmentsInFileOrder()
    {
        var files = new[]
        {
            new FirmwareImageFile("a.hex", new[]
            {
                new FirmwareImageSegment(0x100, ImmutableArray.Create<byte>(1)),
                new FirmwareImageSegment(0x200, ImmutableArray.Create<byte>(2)),
            }),
            new FirmwareImageFile("b.hex", new[]
            {
                new FirmwareImageSegment(0x300, ImmutableArray.Create<byte>(3)),
            }),
        };

        var ctx = FlashRunContext.Create(Guid.NewGuid(), Array.Empty<FlashStepSnapshot>(),
            files, null, new Dictionary<int, FirmwareImage>(), Programming(), true);

        ctx.Segments.Select(s => s.StartAddress).Should().Equal(0x100u, 0x200u, 0x300u);
    }

    [Fact]
    public void Create_SnapshotsStepList()
    {
        var steps = new List<FlashStepSnapshot> { new() { Kind = FlashStepKind.EcuReset, IsEnabled = true } };
        var ctx = FlashRunContext.Create(Guid.NewGuid(), steps, Array.Empty<FirmwareImageFile>(),
            null, new Dictionary<int, FirmwareImage>(), Programming(), true);

        steps.Clear();
        ctx.Steps.Should().ContainSingle();
    }

    // 简报里的 DeepCopiesSegmentBytes 用例无法真正验证复制：ImmutableArray.Create(raw)
    // 本身已拷贝，浅传引用也照样绿。下面几条覆盖 byte[] 路径与冻结转换，去掉复制会变红。
    [Fact]
    public void Create_DeepCopiesFirmwareByStepData()
    {
        var data = new byte[] { 7, 8 };
        var map = new Dictionary<int, FirmwareImage>
        {
            [0] = new FirmwareImage { Data = data, Length = (uint)data.Length },
        };

        var ctx = FlashRunContext.Create(Guid.NewGuid(), Array.Empty<FlashStepSnapshot>(),
            Array.Empty<FirmwareImageFile>(), null, map, Programming(), true);

        data[0] = 0xFF;

        ctx.FirmwareByStep[0].Data[0].Should().Be(7);
        ctx.FirmwareByStep[0].Length.Should().Be(2u);
    }

    [Fact]
    public void Create_SnapshotsFirmwareFileList()
    {
        var files = new List<FirmwareImageFile>
        {
            new("a.hex", new[] { new FirmwareImageSegment(0x100, ImmutableArray.Create<byte>(1)) }),
        };

        var ctx = FlashRunContext.Create(Guid.NewGuid(), Array.Empty<FlashStepSnapshot>(),
            files, null, new Dictionary<int, FirmwareImage>(), Programming(), true);

        files.Clear();

        ctx.FirmwareFiles.Should().ContainSingle();
        ctx.Segments.Should().ContainSingle();
    }

    [Fact]
    public void Create_FreezesDriverRawDataAndSegments()
    {
        var driver = new FlashDriverImage("driver.hex", ImmutableArray.Create<byte>(1, 2, 3), new[]
        {
            new FirmwareImageSegment(0x1000, ImmutableArray.Create<byte>(1, 2)),
            new FirmwareImageSegment(0x2000, ImmutableArray.Create<byte>(3)),
        });

        var ctx = FlashRunContext.Create(Guid.NewGuid(), Array.Empty<FlashStepSnapshot>(),
            Array.Empty<FirmwareImageFile>(), driver, new Dictionary<int, FirmwareImage>(),
            Programming(), true);

        ctx.FlashDriver.Should().NotBeNull();
        ctx.FlashDriver!.Path.Should().Be("driver.hex");
        ctx.FlashDriver.Segments.Select(s => s.StartAddress).Should().Equal(0x1000u, 0x2000u);
        // Data 保留原始文件字节，不是各段拼接的结果。
        ctx.FlashDriver.Data.Should().Equal(1, 2, 3);
    }

    [Fact]
    public void Create_DeepCopiesRawDriverData()
    {
        var raw = new byte[] { 0xAA, 0xBB };
        var driver = new FlashDriverImage("driver.bin", ImmutableArray.Create(raw),
            Array.Empty<FirmwareImageSegment>());

        var ctx = FlashRunContext.Create(Guid.NewGuid(), Array.Empty<FlashStepSnapshot>(),
            Array.Empty<FirmwareImageFile>(), driver, new Dictionary<int, FirmwareImage>(),
            Programming(), true);

        raw[0] = 0x00;

        // raw 驱动（Segments 为空，执行器回退到 Data）必须保住原始字节。
        ctx.FlashDriver.Should().NotBeNull();
        ctx.FlashDriver!.Segments.Should().BeEmpty();
        ctx.FlashDriver.Data.Should().Equal(0xAA, 0xBB);
    }
}
