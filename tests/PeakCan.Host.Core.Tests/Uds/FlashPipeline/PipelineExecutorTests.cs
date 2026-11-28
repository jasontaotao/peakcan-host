using System.Collections.Generic;
using FluentAssertions;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core.Uds.FlashPipeline;
using PeakCan.HIL.Core.Uds.IsoTp;
using Xunit;
using PeakCan.Host.Core.Uds.IsoTp;

namespace PeakCan.Host.Core.Tests.Uds.FlashPipeline;

/// <summary>
/// Phase 1 C4 Task 2.1–2.3: <see cref="PipelineExecutor"/> walks the enabled
/// flashing-pipeline steps and dispatches each onto a <see cref="UdsClient"/> method.
/// These tests use a recording/substituent-driven <see cref="RecordingUdsClient"/> that
/// overrides the 7 virtual executor-facing methods to capture call order + arguments and
/// let fast positive responses back without touching the wire. The executor uses
/// <see cref="RequestDownloadAsync"/>'s return as the TransferData chunk size — per the
/// codebase contract (TransferFlow.cs returns the ECU's maxNumberOfBlockLength) — so each
/// test configures a fixed block length.
/// </summary>
public sealed class PipelineExecutorTests
{
    // The ISO 14229 Programming sessionType byte (§10.2): 0x03.
    private const byte ProgrammingSession = 0x03;

    /// <summary>
    /// <see cref="RecordingUdsClient"/> inherits <see cref="UdsClient"/> (built on a no-op
    /// IsoTpLayer so no wire calls escape) and overrides every executor-facing virtual
    /// method to record the call + return a configurable positive response. The recorded
    /// log lets tests assert dispatch order + arguments without mock frameworks.
    /// </summary>
    private sealed class RecordingUdsClient : UdsClient
    {
        public RecordingUdsClient() : base(
            new IsoTpLayer(new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { }),
            new UdsTimer())
        {
        }

        public enum Op
        {
            SessionControl,
            SecurityAccess2Arg,
            SecurityAccess3Arg,
            RoutineControl,
            RequestDownload,
            TransferData,
            RequestTransferExit,
            EcuReset,
            TesterPresent,
            CommunicationControl,
            ClearDiagnosticInformation,
        }

        public int RoutineControlCallCount { get; private set; }

        public sealed record Call(Op Op, object? Arg1 = null, object? Arg2 = null, object? Arg3 = null);

        public readonly List<Call> Calls = new();

        // Configurable: RequestDownload returns this as maxNumberOfBlockLength (chunk size).
        public int DownloadBlockLength { get; set; } = 8;

        // Configurable: whether each call throws (used by failure-path tests).
        public Exception? ThrowOnNext { get; set; }

        // Configurable: TransferData-only failure (used by block-sequence wrap tests).
        // Checked before MaybeThrow so it can persist across repeated calls if needed.
        public Exception? ThrowOnTransferData { get; set; }

        public override Task<DiagnosticSessionResponse> DiagnosticSessionControlAsync(byte sessionType, CancellationToken ct = default)
        {
            Calls.Add(new Call(Op.SessionControl, sessionType));
            MaybeThrow();
            return Task.FromResult(new DiagnosticSessionResponse { SessionType = sessionType, P2 = 50, P2Star = 5000 });
        }

        public override Task<byte[]> SecurityAccessAsync(byte level, byte[]? key = null, CancellationToken ct = default)
        {
            // 3-arg entry (key != null path = Manual). Record arg shape.
            Calls.Add(new Call(Op.SecurityAccess3Arg, level, key));
            MaybeThrow();
            return Task.FromResult(Array.Empty<byte>());
        }

        public override Task<byte[]> SecurityAccessAsync(byte requestLevel, CancellationToken ct = default)
        {
            // 2-arg entry (DLL/Auto path, no manual key).
            Calls.Add(new Call(Op.SecurityAccess2Arg, requestLevel));
            MaybeThrow();
            return Task.FromResult(Array.Empty<byte>());
        }

        /// <summary>Task 9: Manual 统一入口调用次数。</summary>
        public int UnlockWithManualKeyCalls { get; private set; }

        public override Task<byte[]> UnlockWithManualKeyAsync(byte level, byte[] key, CancellationToken ct = default)
        {
            // Manual 统一入口：记录 level + key，证明执行器走的是新的两帧握手路径。
            UnlockWithManualKeyCalls++;
            Calls.Add(new Call(Op.SecurityAccess3Arg, level, key));
            MaybeThrow();
            return Task.FromResult(Array.Empty<byte>());
        }

        public override Task<byte[]> RoutineControlAsync(byte routineControlType, ushort routineId, byte[]? data = null, CancellationToken ct = default)
        {
            // RoutineControlAsync (Erase / Verify dispatch). TransferFlow.cs declares this
            // virtual, so the executor's Erase/Verify path can run wire-free here.
            Calls.Add(new Call(Op.RoutineControl, routineControlType, routineId));
            RoutineControlCallCount++;
            MaybeThrow();
            return Task.FromResult(Array.Empty<byte>());
        }

        public override Task<int> RequestDownloadAsync(uint address, uint length, CancellationToken ct = default)
        {
            Calls.Add(new Call(Op.RequestDownload, address, length));
            MaybeThrow();
            return Task.FromResult(DownloadBlockLength);
        }

        public override Task TransferDataAsync(byte blockSequenceCounter, byte[] data, CancellationToken ct = default)
        {
            Calls.Add(new Call(Op.TransferData, blockSequenceCounter, data.Length));
            if (ThrowOnTransferData is { } ex) throw ex;
            MaybeThrow();
            return Task.CompletedTask;
        }

        public override Task RequestTransferExitAsync(CancellationToken ct = default)
        {
            Calls.Add(new Call(Op.RequestTransferExit));
            MaybeThrow();
            return Task.CompletedTask;
        }

        // Configurable: failure of a step-initiated EcuReset (the FIRST EcuReset call of a run).
        public Exception? ThrowOnEcuReset { get; set; }

        // Configurable: failure of the auto-reset safety net (every EcuReset call after the first).
        public Exception? ThrowOnAutoReset { get; set; }

        // Optional: runs while the step's EcuReset call is in flight, so a test can cancel mid-step.
        public Action? OnEcuResetCall { get; set; }

        // Optional: artificial latency on the auto-reset call, so tests can order timestamps.
        public TimeSpan AutoResetDelay { get; set; }

        // When the auto-reset safety net started (used to prove step timing was sampled before it).
        public DateTimeOffset? FirstAutoResetAt { get; private set; }

        // Auto-reset safety-net attempts (EcuReset calls after the first). The fake cannot see
        // why the executor calls it, so "not the first EcuReset of this run" is the proxy for
        // "this is the safety-net reset".
        public int AutoResetAttempts { get; private set; }

        private int _ecuResetCalls;

        public override async Task<byte> EcuResetAsync(byte resetType, CancellationToken ct = default)
        {
            Calls.Add(new Call(Op.EcuReset, resetType));
            OnEcuResetCall?.Invoke();
            ct.ThrowIfCancellationRequested();

            if (++_ecuResetCalls == 1)
            {
                if (ThrowOnEcuReset is { } stepEx) throw stepEx;
            }
            else
            {
                AutoResetAttempts++;
                FirstAutoResetAt ??= DateTimeOffset.UtcNow;
                if (AutoResetDelay > TimeSpan.Zero)
                    await Task.Delay(AutoResetDelay, ct).ConfigureAwait(false);
                if (ThrowOnAutoReset is { } autoEx) throw autoEx;
            }
            MaybeThrow();
            return 0;
        }

        // Phase 2: TesterPresent with suppress support (keep-alive loop).
        public override Task TesterPresentAsync(bool suppressPosResponse, CancellationToken ct = default)
        {
            Calls.Add(new Call(Op.TesterPresent, suppressPosResponse));
            MaybeThrow();
            return Task.CompletedTask;
        }

        // Phase 2: CommunicationControl (0x28).
        public override Task CommunicationControlAsync(CommunicationSubFunction subFunc, CancellationToken ct = default)
        {
            Calls.Add(new Call(Op.CommunicationControl, (byte)subFunc));
            MaybeThrow();
            return Task.CompletedTask;
        }

        // Phase 2: DTCControl step is clear-only via 0x14 (ClearDiagnosticInformation).
        public override Task ClearDiagnosticInformationAsync(uint groupOfDtc = 0xFFFFFF, CancellationToken ct = default)
        {
            Calls.Add(new Call(Op.ClearDiagnosticInformation, groupOfDtc));
            MaybeThrow();
            return Task.CompletedTask;
        }

        private void MaybeThrow()
        {
            if (ThrowOnNext is { } ex)
            {
                ThrowOnNext = null;
                throw ex;
            }
        }
    }

    private static FlashStepSnapshot Step(FlashStepKind kind, ushort routineId = 0, uint memoryAddress = 0) => new()
    {
        Kind = kind,
        IsEnabled = true,
        RoutineId = routineId,
        MemoryAddress = memoryAddress,
    };

    [Fact]
    public async Task SessionControl_Step_Calls_DiagnosticSessionControl_With_0x03()
    {
        var client = new RecordingUdsClient();

        await PipelineExecutor.ExecuteAsync(client, new[] { Step(FlashStepKind.SessionControl) },
            firmware: null, progress: null, ct: default);

        client.Calls.Should().ContainSingle(c => c.Op == RecordingUdsClient.Op.SessionControl
            && (byte)c.Arg1! == ProgrammingSession);
    }

    [Fact]
    public async Task EcuReset_Step_Calls_EcuReset_With_Configured_ResetType()
    {
        var client = new RecordingUdsClient();
        var step = Step(FlashStepKind.EcuReset) with { ResetType = EcuResetType.KeyOffOn };

        await PipelineExecutor.ExecuteAsync(client, new[] { step }, firmware: null, progress: null, ct: default);

        client.Calls.Should().ContainSingle(c => c.Op == RecordingUdsClient.Op.EcuReset
            && (byte)c.Arg1! == (byte)EcuResetType.KeyOffOn);
    }

    [Fact]
    public async Task SecurityAccess_Manual_Decodes_Hex_And_Unlocks_With_Seed_Then_Key()
    {
        var client = new RecordingUdsClient();
        var step = Step(FlashStepKind.SecurityAccess) with
        {
            SecurityMode = SecurityAccessMode.Manual,
            SecurityLevel = 0x01,
            ManualKeyHex = "DEADBEEF",
        };

        await PipelineExecutor.ExecuteAsync(client, new[] { step }, firmware: null, progress: null, ct: default);

        var secCall = client.Calls.Should().ContainSingle(c => c.Op == RecordingUdsClient.Op.SecurityAccess3Arg).Subject;
        (secCall.Arg1 as byte?).Should().Be(0x01);
        (secCall.Arg2 as byte[]).Should().Equal(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF });
    }

    [Fact]
    public async Task SecurityAccess_Manual_Goes_Through_UnlockWithManualKeyAsync()
    {
        // Task 9: Manual 不再是「只发 SendKey」——必须走统一的两帧握手入口。
        var client = new RecordingUdsClient();
        var step = Step(FlashStepKind.SecurityAccess) with
        {
            SecurityMode = SecurityAccessMode.Manual,
            SecurityLevel = 0x03,
            ManualKeyHex = "AABB",
        };

        await PipelineExecutor.ExecuteAsync(client, new[] { step }, firmware: null, progress: null, ct: default);

        client.UnlockWithManualKeyCalls.Should().Be(1,
            "Manual 必须走 UnlockWithManualKeyAsync（RequestSeed → SendKey）");
        client.Calls.Should().NotContain(c => c.Op == RecordingUdsClient.Op.SecurityAccess2Arg,
            "Manual 不得走需要注入算法的二参数重载");
    }

    [Fact]
    public async Task SecurityAccess_Dll_Calls_2Arg_Overload()
    {
        var client = new RecordingUdsClient();
        var step = Step(FlashStepKind.SecurityAccess) with
        {
            SecurityMode = SecurityAccessMode.Dll,
            SecurityLevel = 0x0B,
        };

        await PipelineExecutor.ExecuteAsync(client, new[] { step }, firmware: null, progress: null, ct: default);

        var secCall = client.Calls.Should().ContainSingle(c => c.Op == RecordingUdsClient.Op.SecurityAccess2Arg).Subject;
        (secCall.Arg1 as byte?).Should().Be(0x0B);
    }

    [Fact]
    public async Task SecurityAccess_Auto_Throws_NotImplemented()
    {
        var client = new RecordingUdsClient();
        var step = Step(FlashStepKind.SecurityAccess) with { SecurityMode = SecurityAccessMode.Auto };

        var act = async () => await PipelineExecutor.ExecuteAsync(client, new[] { step },
            firmware: null, progress: null, ct: default);

        await act.Should().ThrowAsync<NotImplementedException>();
    }

    [Fact]
    public async Task SecurityAccess_Manual_Invalid_Hex_Throws_Before_Wire()
    {
        // PipelineExecutor must reject a malformed hex string BEFORE calling the UDS stack,
        // otherwise a garbage SendKey would hit the ECU and NRC 0x35 (invalidKey) with no
        // hint that the input was bad locally.
        var client = new RecordingUdsClient();
        var step = Step(FlashStepKind.SecurityAccess) with
        {
            SecurityMode = SecurityAccessMode.Manual,
            ManualKeyHex = "ZZ-not-hex-ZZ",
        };

        var act = async () => await PipelineExecutor.ExecuteAsync(client, new[] { step },
            firmware: null, progress: null, ct: default);

        var ex = await act.Should().ThrowAsync<ArgumentException>();
        ex.Which.Message.Should().NotContain("ZZ-not-hex-ZZ",
            "the operator's key must never appear in exception text: it reaches logs and reports");
        client.Calls.Should().NotContain(c => c.Op == RecordingUdsClient.Op.SecurityAccess3Arg,
            "no wire call may escape when the hex is rejected locally");
        client.UnlockWithManualKeyCalls.Should().Be(0,
            "invalid hex must be rejected before the unified unlock entry is reached");
    }

    [Fact]
    public async Task DownloadTransfer_Chunks_By_BlockLength_And_Increments_BlockCounter()
    {
        // H-1 fix: maxNumberOfBlockLength includes the blockSequenceCounter byte.
        // DownloadBlockLength=4 -> dataPerBlock=3 -> 10 bytes chunks into 3,3,3,1 = 4 calls.
        var client = new RecordingUdsClient { DownloadBlockLength = 4 };
        var firmware = FirmwareFileParser.Parse(new byte[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9 });
        var step = Step(FlashStepKind.DownloadTransfer) with { MemoryAddress = 0x0800_0000 };

        await PipelineExecutor.ExecuteAsync(client, new[] { step }, firmware, progress: null, ct: default);

        var transferCalls = client.Calls.Where(c => c.Op == RecordingUdsClient.Op.TransferData).ToList();
        transferCalls.Should().HaveCount(4);
        // Block sequence counter starts at 1 and increments each block.
        (transferCalls[0].Arg1 as byte?).Should().Be(1);
        (transferCalls[1].Arg1 as byte?).Should().Be(2);
        (transferCalls[2].Arg1 as byte?).Should().Be(3);
        (transferCalls[3].Arg1 as byte?).Should().Be(4);
        // Chunk sizes: 3, 3, 3, 1 (dataPerBlock = blockLength - 1 = 3).
        (transferCalls[0].Arg2 as int?).Should().Be(3);
        (transferCalls[1].Arg2 as int?).Should().Be(3);
        (transferCalls[2].Arg2 as int?).Should().Be(3);
        (transferCalls[3].Arg2 as int?).Should().Be(1);

        client.Calls.Should().ContainSingle(c => c.Op == RecordingUdsClient.Op.RequestTransferExit,
            "the sequence MUST end with RequestTransferExit to close the transfer handshake");
    }

    [Fact]
    public async Task DownloadTransfer_BlockCounter_Wraps_After_255_To_One()
    {
        // ISO 14229-1 §10.6.3.4: the blockSequenceCounter rolls over to 1 after 255, not 0.
        // H-1 fix: DownloadBlockLength=2 -> dataPerBlock=1 -> 256 blocks over a 256-byte image.
        var client = new RecordingUdsClient { DownloadBlockLength = 2 };
        var firmwareBytes = new byte[256];
        for (int i = 0; i < 256; i++) firmwareBytes[i] = (byte)i;
        var firmware = FirmwareFileParser.Parse(firmwareBytes);
        var step = Step(FlashStepKind.DownloadTransfer) with { MemoryAddress = 0x0800_0000 };

        await PipelineExecutor.ExecuteAsync(client, new[] { step }, firmware, progress: null, ct: default);

        var transferCalls = client.Calls.Where(c => c.Op == RecordingUdsClient.Op.TransferData).ToList();
        transferCalls.Should().HaveCount(256);
        (transferCalls[254].Arg1 as byte?).Should().Be(255, "255th block is the last before wrap");
        (transferCalls[255].Arg1 as byte?).Should().Be(1, "256th block wraps to 1 per ISO 14229 rollover");
    }

    [Fact]
    public async Task DownloadTransfer_Rejects_BlockLength_Of_One()
    {
        // H-1 fix: blockLength=1 means only the blockSequenceCounter fits, no data payload.
        // Must throw rather than infinite-loop on chunkSize=0.
        var client = new RecordingUdsClient { DownloadBlockLength = 1 };
        var firmware = FirmwareFileParser.Parse(new byte[] { 0xAA, 0xBB });
        var step = Step(FlashStepKind.DownloadTransfer) with { MemoryAddress = 0x0800_0000 };

        var act = async () => await PipelineExecutor.ExecuteAsync(client, new[] { step },
            firmware, progress: null, ct: default);

        await act.Should().ThrowAsync<UdsException>();
    }

    [Fact]
    public async Task DownloadTransfer_Step_Without_Firmware_Throws()
    {
        var client = new RecordingUdsClient();
        var step = Step(FlashStepKind.DownloadTransfer) with { MemoryAddress = 0x0800_0000 };

        var act = async () => await PipelineExecutor.ExecuteAsync(client, new[] { step },
            firmware: null, progress: null, ct: default);

        await act.Should().ThrowAsync<InvalidOperationException>();
        client.Calls.Should().NotContain(c => c.Op == RecordingUdsClient.Op.RequestDownload);
    }

    [Fact]
    public async Task DownloadTransfer_Sequence_Mismatch_Is_Wrapped_With_Address_And_Block()
    {
        // TransferData BSC echo mismatch must surface with the failing address and block
        // number so the operator can tell which chunk the ECU rejected.
        var client = new RecordingUdsClient
        {
            DownloadBlockLength = 4,
            ThrowOnTransferData = new UdsTransferDataSequenceException(1, 2, [0x02]),
        };
        var firmware = FirmwareFileParser.Parse(new byte[] { 0, 1, 2, 3, 4 });
        var step = Step(FlashStepKind.DownloadTransfer) with { MemoryAddress = 0x0800_0000 };

        var act = async () => await PipelineExecutor.ExecuteAsync(
            client, new[] { step }, firmware, progress: null, ct: default);

        var ex = await act.Should().ThrowAsync<UdsException>();
        ex.Which.Message.Should().Contain("0x08000000");
        ex.Which.Message.Should().Contain("block 1");
        ex.Which.InnerException.Should().BeOfType<UdsTransferDataSequenceException>();
    }

    // ---- FlashDriverDownload (C-2 fix: uses Segments not Data) ----

    [Fact]
    public async Task FlashDriverDownload_Uses_Segments_Not_RawData_C2()
    {
        // C-2 fix: ExecuteFlashDriverDownloadAsync must use driver.Segments (parsed payload)
        // not driver.Data (raw file bytes). For a HEX/S19 file, Data is text lines while
        // Segments is the binary payload. Downloading raw text to ECU RAM would be garbage.
        var client = new RecordingUdsClient { DownloadBlockLength = 16 };

        // Simulate a parsed flash driver with 2 segments at different addresses.
        var seg1Data = new byte[] { 0x01, 0x02, 0x03 };
        var seg2Data = new byte[] { 0x04, 0x05 };
        var driver = new FlashDriver("driver.hex", new byte[] { 0x3A, 0x30, 0x33, 0x30, 0x30, 0x30, 0x30, 0x30, 0x30, 0x30, 0x31, 0x30, 0x32, 0x30, 0x33, 0x46, 0x41 })
        {
            Segments = new[]
            {
                new Segment(0x1000_0000u, seg1Data),
                new Segment(0x2000_0000u, seg2Data),
            }
        };

        var step = new FlashStepSnapshot
        {
            Kind = FlashStepKind.FlashDriverDownload,
            IsEnabled = true,
            FlashDriverDownload = new FlashDriverDownloadSnapshot(),
        };

        await PipelineExecutor.ExecuteAsync(client, new[] { step },
            firmware: null, progress: null, ct: default,
            profileFlashDriver: driver);

        // C-2: Should download each segment to its own address (not a single raw dump).
        var downloadCalls = client.Calls.Where(c => c.Op == RecordingUdsClient.Op.RequestDownload).ToList();
        downloadCalls.Should().HaveCount(2, "one RequestDownload per segment");
        ((uint)downloadCalls[0].Arg1!).Should().Be(0x1000_0000u, "first segment address from Segments, not hardcoded");
        ((uint)downloadCalls[1].Arg1!).Should().Be(0x2000_0000u, "second segment address");

        // Total TransferData bytes should be 5 (3 + 2 from segments), NOT the raw file length.
        var transferCalls = client.Calls.Where(c => c.Op == RecordingUdsClient.Op.TransferData).ToList();
        var totalTransferred = transferCalls.Sum(c => (int)c.Arg2!);
        totalTransferred.Should().Be(5, "payload from Segments, not raw file bytes");

        // Two segments -> two RequestTransferExit calls (one per segment handshake).
        client.Calls.Count(c => c.Op == RecordingUdsClient.Op.RequestTransferExit).Should().Be(2);
    }

    [Fact]
    public async Task FlashDriverDownload_No_Driver_Skips_Silently()
    {
        // FlashDriverDownload step with no driver loaded -> silent skip (no-op, no throw).
        var client = new RecordingUdsClient();
        var step = new FlashStepSnapshot
        {
            Kind = FlashStepKind.FlashDriverDownload,
            IsEnabled = true,
            FlashDriverDownload = new FlashDriverDownloadSnapshot(),
        };

        await PipelineExecutor.ExecuteAsync(client, new[] { step },
            firmware: null, progress: null, ct: default,
            profileFlashDriver: null);

        client.Calls.Should().NotContain(c => c.Op == RecordingUdsClient.Op.RequestDownload);
    }

    [Fact]
    public async Task FlashDriverDownload_Sequence_Mismatch_Is_Wrapped_With_Segment_Address_And_Block()
    {
        // Same wrap rule for the driver download path, with segment + global progress context.
        var client = new RecordingUdsClient
        {
            DownloadBlockLength = 4,
            ThrowOnTransferData = new UdsTransferDataSequenceException(1, 2, [0x02]),
        };
        var driver = new FlashDriver("driver.hex", Array.Empty<byte>())
        {
            Segments = new[] { new Segment(0x1000_0000u, new byte[] { 1, 2, 3, 4, 5 }) },
        };
        var step = new FlashStepSnapshot
        {
            Kind = FlashStepKind.FlashDriverDownload,
            IsEnabled = true,
            FlashDriverDownload = new FlashDriverDownloadSnapshot(),
        };

        var act = async () => await PipelineExecutor.ExecuteAsync(client, new[] { step },
            firmware: null, progress: null, ct: default, profileFlashDriver: driver);

        var ex = await act.Should().ThrowAsync<UdsException>();
        ex.Which.Message.Should().Contain("FlashDriver segment 0");
        ex.Which.Message.Should().Contain("0x10000000");
        ex.Which.Message.Should().Contain("block 1");
        ex.Which.Message.Should().Contain("total 0 bytes");
        ex.Which.InnerException.Should().BeOfType<UdsTransferDataSequenceException>();
    }

    // ---- per-step firmware resolver (Phase 1.1) ----

    [Fact]
    public async Task PerStepResolver_Two_DownloadTransfer_Steps_Each_Get_Own_Firmware()
    {
        // Two DownloadTransfer steps with different firmware content — the resolver must
        // return the correct image per step index (not the same image for both).
        var client = new RecordingUdsClient { DownloadBlockLength = 8 };
        var fwA = FirmwareFileParser.Parse(new byte[] { 0xAA, 0xBB });
        var fwB = FirmwareFileParser.Parse(new byte[] { 0xCC, 0xDD, 0xEE });
        var stepA = Step(FlashStepKind.DownloadTransfer) with { MemoryAddress = 0x1000 };
        var stepB = Step(FlashStepKind.DownloadTransfer) with { MemoryAddress = 0x2000 };

        // Resolver keyed by step index
        var firmwareByIndex = new Dictionary<int, FirmwareImage>
        {
            [0] = fwA,
            [1] = fwB,
        };

        await PipelineExecutor.ExecuteAsync(client, new[] { stepA, stepB },
            (step, index) => firmwareByIndex.TryGetValue(index, out var fw) ? fw : null,
            null, progress: null, ct: default);

        var downloadCalls = client.Calls.Where(c => c.Op == RecordingUdsClient.Op.RequestDownload).ToList();
        downloadCalls.Should().HaveCount(2);
        // First download: address 0x1000, length 2 (fwA)
        ((uint)downloadCalls[0].Arg1!).Should().Be(0x1000u);
        ((uint)downloadCalls[0].Arg2!).Should().Be(2u);
        // Second download: address 0x2000, length 3 (fwB)
        ((uint)downloadCalls[1].Arg1!).Should().Be(0x2000u);
        ((uint)downloadCalls[1].Arg2!).Should().Be(3u);
    }

    [Fact]
    public async Task PerStepResolver_Missing_Firmware_For_Step_Throws()
    {
        var client = new RecordingUdsClient();
        var step = Step(FlashStepKind.DownloadTransfer) with { MemoryAddress = 0x1000 };

        // Resolver returns null for the step — must throw InvalidOperationException
        var act = async () => await PipelineExecutor.ExecuteAsync(client, new[] { step },
            (step, index) => null, null, progress: null, ct: default);

        await act.Should().ThrowAsync<InvalidOperationException>();
        client.Calls.Should().NotContain(c => c.Op == RecordingUdsClient.Op.RequestDownload);
    }

    [Fact]
    public async Task Legacy_SingleFirmware_Overload_Still_Works_For_Backward_Compat()
    {
        // The original single-firmware overload must still function (delegates to resolver).
        var client = new RecordingUdsClient { DownloadBlockLength = 8 };
        var firmware = FirmwareFileParser.Parse(new byte[] { 0xAA, 0xBB, 0xCC });
        var step = Step(FlashStepKind.DownloadTransfer) with { MemoryAddress = 0x0800_0000 };

        await PipelineExecutor.ExecuteAsync(client, new[] { step }, firmware, progress: null, ct: default);

        var downloadCalls = client.Calls.Where(c => c.Op == RecordingUdsClient.Op.RequestDownload).ToList();
        downloadCalls.Should().HaveCount(1);
        ((uint)downloadCalls[0].Arg2!).Should().Be(3u, "legacy overload passes firmware through");
    }

    [Fact]
    public async Task Failure_With_AutoReset_Triggers_EcuReset_Then_ReThrows_Main()
    {
        var client = new RecordingUdsClient();
        client.ThrowOnNext = new UdsException("ECU rejected Erase");
        var step = Step(FlashStepKind.Erase, routineId: 0xFF00) with { AutoResetOnFailure = true };

        var act = async () => await PipelineExecutor.ExecuteAsync(client, new[] { step },
            firmware: null, progress: null, ct: default);

        // The original exception must still bubble so the UI shows WHY it failed —
        // auto-reset is a safety net, NOT an error handler that swallows root cause.
        (await act.Invoking(a => a()).Should().ThrowAsync<UdsException>()).WithMessage("ECU rejected Erase");
        client.Calls.Should().ContainSingle(c => c.Op == RecordingUdsClient.Op.EcuReset
            && (byte)c.Arg1! == 0x01, "AutoReset must fire EcuReset(0x01) on failure");
    }

    [Fact]
    public async Task Failure_Without_AutoReset_Does_Not_Trigger_EcuReset()
    {
        var client = new RecordingUdsClient();
        client.ThrowOnNext = new UdsException("boom");
        var step = Step(FlashStepKind.Erase, routineId: 0xFF00) with { AutoResetOnFailure = false };

        var act = async () => await PipelineExecutor.ExecuteAsync(client, new[] { step },
            firmware: null, progress: null, ct: default);

        await act.Should().ThrowAsync<UdsException>();
        client.Calls.Should().NotContain(c => c.Op == RecordingUdsClient.Op.EcuReset,
            "AutoResetOnFailure=false must NOT trigger the safety-net reset");
    }

    [Fact]
    public async Task Cancellation_Stops_And_Reports_Cancelled()
    {
        var client = new RecordingUdsClient();
        using var cts = new CancellationTokenSource();
        cts.Cancel(); // pre-cancelled
        var step = Step(FlashStepKind.SessionControl);

        var act = async () => await PipelineExecutor.ExecuteAsync(client, new[] { step },
            firmware: null, progress: null, ct: cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Full_Default_Sequence_Dispatches_In_Order()
    {
        var client = new RecordingUdsClient { DownloadBlockLength = 16 };
        var firmware = FirmwareFileParser.Parse(new byte[32]);
        var steps = new[]
        {
            Step(FlashStepKind.SessionControl),
            Step(FlashStepKind.SecurityAccess) with { SecurityMode = SecurityAccessMode.Dll, SecurityLevel = 0x01 },
            Step(FlashStepKind.Erase, routineId: 0xFF00),
            Step(FlashStepKind.DownloadTransfer) with { MemoryAddress = 0x0800_0000 },
            Step(FlashStepKind.Verify, routineId: 0x0204),
            Step(FlashStepKind.EcuReset),
        };

        await PipelineExecutor.ExecuteAsync(client, steps, firmware, progress: null, ct: default);

        var opOrder = client.Calls.Select(c => c.Op.ToString()).ToArray();
        // Expected envelope: SessionControl, SecurityAccess(2arg), [Erase — see note],
        // RequestDownload, TransferData*, RequestTransferExit, [Verify — see note], EcuReset.
        opOrder.Should().StartWith(nameof(RecordingUdsClient.Op.SessionControl),
            "session control is always first on the programming path");
        // The download→exit handshake must be contiguous and precede EcuReset.
        var dlIdx = Array.IndexOf(opOrder, nameof(RecordingUdsClient.Op.RequestDownload));
        var exitIdx = Array.IndexOf(opOrder, nameof(RecordingUdsClient.Op.RequestTransferExit));
        var resetIdx = Array.IndexOf(opOrder, nameof(RecordingUdsClient.Op.EcuReset));
        dlIdx.Should().BeLessThan(exitIdx);
        exitIdx.Should().BeLessThan(resetIdx,
            "RequestTransferExit must close the transfer BEFORE EcuReset boots the new image");
    }

    [Fact]
    public async Task Null_Client_Throws()
    {
        var act = async () => await PipelineExecutor.ExecuteAsync(null!, Array.Empty<FlashStepSnapshot>(),
            firmware: null, progress: null, ct: default);
        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task Null_Steps_Throws()
    {
        var act = async () => await PipelineExecutor.ExecuteAsync(new RecordingUdsClient(), null!,
            firmware: null, progress: null, ct: default);
        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    // ---- PreCheck (Phase 2 gap-fix) ----

    [Fact]
    public async Task PreCheckStep_With_RoutineId_Sends_RoutineControl_0x31()
    {
        // PreCheck 调度 RoutineControl(StartRoutine=0x01, routineId, data:null) — ISO 14229-1 §10.5
        var client = new RecordingUdsClient();
        var snapshot = new FlashStepSnapshot
        {
            Kind = FlashStepKind.PreCheck,
            IsEnabled = true,
            PreCheck = new PreCheckSnapshot(0xFF01),
        };

        await PipelineExecutor.ExecuteAsync(client, new[] { snapshot },
            firmware: null, progress: null, ct: default);

        var routineCall = client.Calls.Should().ContainSingle(c => c.Op == RecordingUdsClient.Op.RoutineControl).Subject;
        (routineCall.Arg1 as byte?).Should().Be(PipelineExecutor.StartRoutine, "PreCheck 必须以 StartRoutine(0x01) 子函数启动例程");
        (routineCall.Arg2 as ushort?).Should().Be(0xFF01, "routineId 来自 PreCheckSnapshot");
    }

    // ---- DtcControl (Phase 2 correctness: clear-only via 0x14) ----

    [Fact]
    public async Task DtcControlStep_Sends_ClearDiagnosticInformation_With_Group()
    {
        // 刷写后清除 DTC 只走 service 0x14，不得再发 0x19 子功能混合帧。
        var client = new RecordingUdsClient();
        var snapshot = new FlashStepSnapshot
        {
            Kind = FlashStepKind.DtcControl,
            IsEnabled = true,
            DtcControl = new DtcControlSnapshot(0x00FF00),
        };

        await PipelineExecutor.ExecuteAsync(client, new[] { snapshot },
            firmware: null, progress: null, ct: default);

        var call = client.Calls.Should().ContainSingle(c => c.Op == RecordingUdsClient.Op.ClearDiagnosticInformation).Subject;
        (call.Arg1 as uint?).Should().Be(0x00FF00u);
    }

    // ---- Task 6: structured per-step results from ExecuteDetailedAsync ----

    [Fact]
    public async Task ExecuteDetailed_Records_Step_Timing_And_Success()
    {
        var client = new RecordingUdsClient();
        var steps = new[] { Step(FlashStepKind.EcuReset) };

        var summary = await PipelineExecutor.ExecuteDetailedAsync(client, steps,
            (_, _) => null, null, progress: null, ct: default);

        summary.Outcome.Should().Be(FlashRunOutcome.Success);
        summary.Exception.Should().BeNull();
        summary.AutoReset.Attempted.Should().BeFalse("a successful run never attempts the safety net");
        summary.Steps.Should().ContainSingle();
        var s = summary.Steps[0];
        s.StepIndex.Should().Be(1, "step indexes are 1-based in reports");
        s.Kind.Should().Be(FlashStepKind.EcuReset);
        s.Outcome.Should().Be(FlashRunOutcome.Success);
        s.EndedAt.Should().BeOnOrAfter(s.StartedAt);
        s.Failure.Should().BeNull();
    }

    [Fact]
    public async Task ExecuteDetailed_Nrc_Failure_Returns_Structured_Failure()
    {
        var client = new RecordingUdsClient
        {
            ThrowOnEcuReset = new UdsNegativeResponseException(0x11, UdsNegativeResponseCode.ConditionsNotCorrect),
        };
        var steps = new[] { Step(FlashStepKind.EcuReset) };

        var summary = await PipelineExecutor.ExecuteDetailedAsync(client, steps,
            (_, _) => null, null, progress: null, ct: default);

        summary.Outcome.Should().Be(FlashRunOutcome.Failed);
        var failure = summary.Steps.Single(s => s.Outcome == FlashRunOutcome.Failed).Failure!;
        failure.StepIndex.Should().Be(1);
        failure.Service.Should().Be(0x11);
        failure.Nrc.Should().Be((byte)0x22);

        // The summary exception is the structured wrapper; ExecuteAsync unwraps it so the
        // legacy contract still surfaces the original UDS exception to callers.
        var stepEx = summary.Exception.Should().BeOfType<FlashStepException>().Subject;
        stepEx.InnerException.Should().BeOfType<UdsNegativeResponseException>();
        stepEx.Nrc.Should().Be((byte)0x22);
    }

    [Fact]
    public async Task ExecuteDetailed_Nrc_Failure_Uses_The_Response_ServiceId()
    {
        // DownloadTransfer's kind maps to 0x36, but the rejected request was 0x34
        // (RequestDownload). The structured Service must come from the response, not the map.
        var client = new RecordingUdsClient
        {
            DownloadBlockLength = 16,
            ThrowOnNext = new UdsNegativeResponseException(0x34, UdsNegativeResponseCode.ConditionsNotCorrect),
        };
        var firmware = FirmwareFileParser.Parse(new byte[] { 0, 1, 2, 3 });
        var steps = new[] { Step(FlashStepKind.DownloadTransfer) with { MemoryAddress = 0x0800_0000 } };

        var summary = await PipelineExecutor.ExecuteDetailedAsync(client, steps,
            (_, _) => firmware, null, progress: null, ct: default);

        var failure = summary.Steps.Single(s => s.Failure is not null).Failure!;
        failure.Service.Should().Be(0x34);
        failure.Nrc.Should().Be((byte)0x22);
    }

    [Fact]
    public async Task ExecuteDetailed_Timeout_Is_Classified_From_Type_Not_Message()
    {
        // A timeout that never says the word "timeout" must still classify as Timeout.
        var client = new RecordingUdsClient { ThrowOnEcuReset = new UdsTimeoutException("nothing came back") };
        var steps = new[] { Step(FlashStepKind.EcuReset) };

        var summary = await PipelineExecutor.ExecuteDetailedAsync(client, steps,
            (_, _) => null, null, progress: null, ct: default);

        summary.Outcome.Should().Be(FlashRunOutcome.Timeout);
    }

    [Fact]
    public async Task ExecuteDetailed_AutoReset_Failure_Is_Recorded_Not_Swallowed()
    {
        var client = new RecordingUdsClient
        {
            ThrowOnEcuReset = new InvalidOperationException("step boom"),
            ThrowOnAutoReset = new IOException("reset boom"),
        };
        var steps = new[] { Step(FlashStepKind.EcuReset) };

        var summary = await PipelineExecutor.ExecuteDetailedAsync(client, steps,
            (_, _) => null, null, profileAutoResetOnFailure: true, progress: null, ct: default);

        summary.AutoReset.Attempted.Should().BeTrue();
        summary.AutoReset.Succeeded.Should().BeFalse();
        summary.AutoReset.Error.Should().Contain("reset boom");
        client.AutoResetAttempts.Should().Be(1);

        // 原始失败不得被复位失败覆盖。
        summary.Exception.Should().BeOfType<FlashStepException>()
            .Which.InnerException.Should().BeOfType<InvalidOperationException>()
            .Which.Message.Should().Be("step boom");
    }

    [Fact]
    public async Task ExecuteDetailed_Cancelled_Mid_Step_Returns_Cancelled_Summary()
    {
        var client = new RecordingUdsClient();
        using var cts = new CancellationTokenSource();
        client.OnEcuResetCall = cts.Cancel;  // cancel while the step body is running
        var steps = new[] { Step(FlashStepKind.EcuReset) };

        var summary = await PipelineExecutor.ExecuteDetailedAsync(client, steps,
            (_, _) => null, null, progress: null, ct: cts.Token);

        summary.Outcome.Should().Be(FlashRunOutcome.Cancelled);
        summary.Steps.Should().ContainSingle().Which.Outcome.Should().Be(FlashRunOutcome.Cancelled);
        summary.AutoReset.Attempted.Should().BeFalse("cancellation is operator intent, not a failure");
        summary.Exception.Should().BeNull();
    }

    [Fact]
    public async Task ExecuteDetailed_PreCancelled_Token_Returns_Cancelled_Summary_Without_Steps()
    {
        var client = new RecordingUdsClient();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var steps = new[] { Step(FlashStepKind.SessionControl) };

        var summary = await PipelineExecutor.ExecuteDetailedAsync(client, steps,
            (_, _) => null, null, progress: null, ct: cts.Token);

        summary.Outcome.Should().Be(FlashRunOutcome.Cancelled);
        summary.Steps.Should().BeEmpty("the first step never started");
        summary.AutoReset.Attempted.Should().BeFalse();
        summary.Exception.Should().BeNull();
        client.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task ExecuteDetailed_Failed_Step_EndedAt_Is_Sampled_Before_AutoReset()
    {
        // A slow safety-net reset must not inflate the failed step's measured duration.
        var client = new RecordingUdsClient
        {
            ThrowOnEcuReset = new InvalidOperationException("step boom"),
            AutoResetDelay = TimeSpan.FromMilliseconds(25),
        };
        var steps = new[] { Step(FlashStepKind.EcuReset) };

        var summary = await PipelineExecutor.ExecuteDetailedAsync(client, steps,
            (_, _) => null, null, progress: null, ct: default);

        var failed = summary.Steps.Single();
        failed.Outcome.Should().Be(FlashRunOutcome.Failed);
        client.FirstAutoResetAt.Should().NotBeNull();
        failed.EndedAt.Should().BeOnOrBefore(client.FirstAutoResetAt!.Value,
            "EndedAt must be sampled when the exception surfaced, before the safety-net reset");
    }
}
