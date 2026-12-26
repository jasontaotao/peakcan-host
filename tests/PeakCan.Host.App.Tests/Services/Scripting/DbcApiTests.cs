using System.IO;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Scripting;
using PeakCan.Host.App.ViewModels;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;

namespace PeakCan.Host.App.Tests.Services.Scripting;

/// <summary>
/// v1.6.8 PATCH: verifies <see cref="DbcApi.Load"/> surfaces
/// <see cref="DbcService.LoadFailed"/> payload (ErrorCode + Message)
/// to ClearScript V8 callers, and distinguishes user-initiated
/// cancellation as <c>errorCode="Cancelled"</c>.
/// </summary>
public class DbcApiTests
{
    private static string WriteTempDbc(string content)
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            $"peakcan-dbcapi-test-{Guid.NewGuid():N}.dbc");
        File.WriteAllText(path, content);
        return path;
    }

    // Reflection helper: DbcApi.Load returns Task<object> wrapping an
    // anonymous type. Avoid dynamic dispatch (RuntimeBinderException on
    // missing property) by reading the 4 known fields via reflection.
    private static (bool Success, int MessageCount, string? ErrorCode, string? Error)
        Unload(object result)
    {
        var t = result.GetType();
        return (
            (bool)t.GetProperty("success")!.GetValue(result)!,
            (int)t.GetProperty("messageCount")!.GetValue(result)!,
            (string?)t.GetProperty("errorCode")?.GetValue(result),
            (string?)t.GetProperty("error")?.GetValue(result));
    }

    private const string OneMessageDbc = """
            VERSION ""
            NS_ :
            BS_ :
            BU_: ECU1
            BO_ 256 M0: 8 ECU1
            """;

    [Fact]
    public async Task Load_Valid_Dbc_Returns_Success_True_With_MessageCount()
    {
        // Arrange
        var path = WriteTempDbc(OneMessageDbc);
        try
        {
            var dbcService = new DbcService(NullLogger<DbcService>.Instance);
            var api = new DbcApi(NullLogger<DbcApi>.Instance, dbcService);

            // Act
            var r = Unload(await api.Load(path));

            // Assert
            r.Success.Should().BeTrue();
            r.MessageCount.Should().Be(1);
            r.ErrorCode.Should().BeNull();
            r.Error.Should().BeNull();
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Decode_Extended_Frame_Matches_Message_By_Raw_Id()
    {
        // Message.Id 带 IDE 位（0x80000100），frame.Id.Raw 是裸 0x100。
        // 只比数值会让扩展帧永远解不出报文明细。
        var path = WriteTempDbc("""
            VERSION ""
            BU_: ECU1
            BO_ 2147483904 ExtMsg: 8 ECU1
             SG_ Ext1 : 0|8@1+ (1,0) [0|255] "u" ECU1
            """);
        try
        {
            var dbcService = new DbcService(NullLogger<DbcService>.Instance);
            var api = new DbcApi(NullLogger<DbcApi>.Instance, dbcService);
            await api.Load(path);

            var frame = new CanFrame(
                new CanId(0x100, FrameFormat.Extended),
                new byte[] { 0x42 },
                FrameFlags.None,
                new ChannelId(0x51),
                Timestamp.FromMicroseconds(0));

            var decoded = api.Decode(frame);

            decoded.Should().NotBeNull();
            decoded!.GetType().GetProperty("message")!.GetValue(decoded)
                .Should().Be("ExtMsg");
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Load_Nonexistent_Path_Returns_Success_False_With_IoError_Code()
    {
        // Arrange — DbcService swallows IO failures and fires LoadFailed
        // with ErrorCode.IoError. DbcApi.Load must surface that.
        var dbcService = new DbcService(NullLogger<DbcService>.Instance);
        var api = new DbcApi(NullLogger<DbcApi>.Instance, dbcService);

        // Act
        var r = Unload(await api.Load("/this/path/does/not/exist/nope.dbc"));

        // Assert
        r.Success.Should().BeFalse();
        r.MessageCount.Should().Be(0);
        r.ErrorCode.Should().Be("IoError");
        r.Error.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task Load_File_Exceeding_MaxFileSize_Returns_Success_False_With_DbcFileTooLarge_Code()
    {
        // Arrange — DbcService with size cap below the file's actual size.
        // v1.6.7 PATCH wires ErrorCode.DbcFileTooLarge; this test
        // regression-checks that the code reaches the script surface.
        var padded = string.Concat(OneMessageDbc, new string(' ', 1000));
        var path = WriteTempDbc(padded);
        try
        {
            var dbcService = new DbcService(
                NullLogger<DbcService>.Instance,
                new DbcOptions(MaxFileSizeBytes: 512, MaxMessageCount: 0));
            var api = new DbcApi(NullLogger<DbcApi>.Instance, dbcService);

            // Act
            var r = Unload(await api.Load(path));

            // Assert
            r.Success.Should().BeFalse();
            r.MessageCount.Should().Be(0);
            r.ErrorCode.Should().Be("DbcFileTooLarge");
            r.Error.Should().Contain("exceeds MaxFileSizeBytes 512");
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Load_Empty_Path_Returns_Success_False_With_EmptyPath_Code()
    {
        // The empty-path branch in Load returns a synthetic errorCode
        // without going through LoadFailed. Exercises the early-return
        // path with the new errorCode field.
        var dbcService = new DbcService(NullLogger<DbcService>.Instance);
        var api = new DbcApi(NullLogger<DbcApi>.Instance, dbcService);

        var r = Unload(await api.Load(""));

        r.Success.Should().BeFalse();
        r.MessageCount.Should().Be(0);
        r.ErrorCode.Should().Be("EmptyPath");
        r.Error.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task Load_After_Failure_Clears_Stale_Error_On_Next_Success()
    {
        // Arrange — first load fails (nonexistent path → IoError in
        // _lastLoadError). Second load succeeds (valid DBC). D4:
        // OnDbcLoaded handler clears _lastLoadError, so the second
        // load's return must show errorCode=null.
        var path = WriteTempDbc(OneMessageDbc);
        try
        {
            var dbcService = new DbcService(NullLogger<DbcService>.Instance);
            var api = new DbcApi(NullLogger<DbcApi>.Instance, dbcService);

            // Act — first: failure
            var r1 = Unload(await api.Load("/this/path/does/not/exist/nope.dbc"));
            // Act — second: success
            var r2 = Unload(await api.Load(path));

            // Assert
            r1.Success.Should().BeFalse();
            r1.ErrorCode.Should().Be("IoError");
            r2.Success.Should().BeTrue();
            r2.MessageCount.Should().Be(1);
            r2.ErrorCode.Should().BeNull("OnDbcLoaded must clear _lastLoadError on success (D4)");
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Load_After_FakeDbcService_Silent_Cancel_Returns_Cancelled_Code()
    {
        // Arrange — FakeDbcService.LoadAsync returns Task.CompletedTask
        // (no DbcLoaded, no LoadFailed fire). Mirrors the silent-cancel
        // branch in DbcService.cs:162-165 catch (OperationCanceledException).
        var fakeSvc = new FakeDbcService();
        var api = new DbcApi(NullLogger<DbcApi>.Instance, fakeSvc);

        // Act
        var r = Unload(await api.Load("/some/path"));

        // Assert
        r.Success.Should().BeFalse();
        r.MessageCount.Should().Be(0);
        r.ErrorCode.Should().Be("Cancelled");
        r.Error.Should().Be("Load was cancelled");
    }

    /// <summary>
    /// v1.7.2 PATCH Item 2: verify that <see cref="DbcApi.Load"/> honors
    /// a <see cref="CancellationToken"/> supplied by the caller. Real
    /// <see cref="DbcService"/> + pre-cancelled token exercises the
    /// production silent-cancel branch at <c>DbcService.cs:162-165</c>
    /// (catch (OperationCanceledException) { }) combined with
    /// <c>DbcApi.Load</c>'s post-load check at <c>DbcApi.cs:125-131</c>
    /// (returns <c>errorCode="Cancelled"</c> when no
    /// <c>DbcLoaded</c> / <c>LoadFailed</c> fired).
    /// <para>
    /// Closes the v1.6.8 PATCH carry-over: <c>DbcApi.Load</c> previously
    /// lacked a CT parameter so script-initiated DBC loads could not
    /// be cancelled by the host. <c>DbcService.LoadAsync</c> already
    /// accepted CT — the gap was at the <c>DbcApi</c> script-facing
    /// boundary.
    /// </para>
    /// </summary>
    [Fact]
    public async Task Load_With_CancelledToken_Returns_Cancelled_Code()
    {
        // Arrange — real DbcService + pre-cancelled CTS. The
        // LoadAsync call throws OperationCanceledException at the
        // first CT check inside ReadDbcBytesAsync (DbcService.cs:116),
        // which is caught silently by DbcService.cs:162-165.
        var dbcService = new DbcService(NullLogger<DbcService>.Instance);
        var api = new DbcApi(NullLogger<DbcApi>.Instance, dbcService);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // Act
        var r = Unload(await api.Load("/any/path", cts.Token));

        // Assert
        r.Success.Should().BeFalse();
        r.MessageCount.Should().Be(0);
        r.ErrorCode.Should().Be("Cancelled");
        r.Error.Should().Be("Load was cancelled");
    }

    /// <summary>
    /// Test double for <see cref="DbcService"/>: overrides
    /// <see cref="DbcService.LoadAsync"/> to silently complete without
    /// firing <see cref="DbcService.DbcLoaded"/> or
    /// <see cref="DbcService.LoadFailed"/>. Mirrors the silent-cancel
    /// branch in <c>DbcService.cs:162-165</c>
    /// (<c>catch (OperationCanceledException) { }</c>) so Test 6 can
    /// exercise the "Cancelled" code path in
    /// <see cref="DbcApi.Load"/> without a real cancellation token.
    /// <para>
    /// Same pattern as
    /// <c>AppShellViewModelTests.cs:54-59</c> — each test file owns its
    /// own private nested <c>FakeDbcService</c> per established convention.
    /// </para>
    /// </summary>
    private sealed class FakeDbcService : DbcService
    {
        public FakeDbcService()
            : base(NullLogger<DbcService>.Instance)
        {
        }

        public override Task LoadAsync(string path, CancellationToken ct = default)
            => Task.CompletedTask;
    }

    // ===== v1.6.10 PATCH Item 1: RED tests =====
    // Both tests use reflection to read private volatile fields after
    // Dispose. Mirrors the v1.6.4 PATCH reflection-based regression
    // pattern (the fields are not observable through any public API).
    // Production DbcApi.Dispose() currently does NOT clear
    // _currentDocument or _lastLoadError, so both tests must FAIL
    // until the GREEN step (Task 3) adds Volatile.Write(ref
    // _currentDocument, null) + _lastLoadError = null.

    [Fact]
    public void Dispose_Clears_LastLoadError_After_Failure()
    {
        // Arrange — populate _lastLoadError directly via reflection on
        // the private OnLoadFailed handler. Cleaner than depending on a
        // real IO failure (FakeDbcService silently completes → would set
        // "Cancelled" code without populating the field we care about).
        var fakeSvc = new FakeDbcService();
        var api = new DbcApi(NullLogger<DbcApi>.Instance, fakeSvc);
        var onLoadFailed = typeof(DbcApi).GetMethod(
            "OnLoadFailed",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        onLoadFailed!.Invoke(api, new object?[] { new Error(ErrorCode.IoError, "test failure") });

        // Sanity — field is populated pre-Dispose (otherwise the test
        // would be meaningless).
        var lastLoadErrorField = typeof(DbcApi).GetField(
            "_lastLoadError",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        lastLoadErrorField!.GetValue(api).Should().NotBeNull(
            "Arrange: OnLoadFailed must populate _lastLoadError via Volatile.Write");

        // Act
        api.Dispose();

        // Assert — _lastLoadError field cleared by Dispose
        lastLoadErrorField.GetValue(api).Should().BeNull(
            "Dispose must clear _lastLoadError to mirror OnDbcLoaded's success-side clearing (v1.6.8 PATCH DbcApi.cs:228)");
    }

    [Fact]
    public void Dispose_Clears_CurrentDocument_After_Success()
    {
        // Arrange — populate _currentDocument directly via reflection on
        // the private OnDbcLoaded handler. Cleaner than going through a
        // real DbcService.LoadAsync (would require a real .dbc file,
        // LogDbcLoadedViaScript side effects, etc.).
        var fakeSvc = new FakeDbcService();
        var api = new DbcApi(NullLogger<DbcApi>.Instance, fakeSvc);
        var syntheticDoc = new DbcDocument(
            Version: "",
            Nodes: Array.Empty<Node>(),
            Messages: Array.Empty<Message>(),
            MessagesById: new Dictionary<uint, Message>(),
            ValueTables: new Dictionary<string, ValueTable>());
        var onDbcLoaded = typeof(DbcApi).GetMethod(
            "OnDbcLoaded",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        onDbcLoaded!.Invoke(api, new object?[] { syntheticDoc });

        var currentDocumentField = typeof(DbcApi).GetField(
            "_currentDocument",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        currentDocumentField!.GetValue(api).Should().NotBeNull(
            "Arrange: OnDbcLoaded must populate _currentDocument via Volatile.Write");

        // Act
        api.Dispose();

        // Assert — _currentDocument field cleared by Dispose
        currentDocumentField.GetValue(api).Should().BeNull(
            "Dispose must clear _currentDocument (defensive state cleanup; mirrors v1.6.8 PATCH D4 success-side clearing)");
    }

    // ===== 2026-09-06 设计层 MEDIUM（DbcService 事件退订纪律）守护 =====
    // DbcService 契约（见 DbcService 类文档）：可释放订阅者 Dispose 必须
    // 退订 DbcLoaded + LoadFailed 两个事件。本测试直接断言事件委托字段在
    // Dispose 后为 null（委托字段为 public event 的底层存储，反射可读），
    // 防止未来 Dispose 实现漂移漏掉任一 `-=`。
    [Fact]
    public void Dispose_Unsubscribes_Both_Events()
    {
        var fakeSvc = new FakeDbcService();
        var api = new DbcApi(NullLogger<DbcApi>.Instance, fakeSvc);

        static System.Reflection.FieldInfo? EventField(Type type, string name)
            => type.GetEvent(name)!.DeclaringType!.GetField(
                name,
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Public);

        // Sanity：ctor 订阅后两个字段都非空。
        EventField(typeof(DbcService), nameof(DbcService.DbcLoaded))!
            .GetValue(fakeSvc).Should().NotBeNull("ctor subscribes DbcLoaded");
        EventField(typeof(DbcService), nameof(DbcService.LoadFailed))!
            .GetValue(fakeSvc).Should().NotBeNull("ctor subscribes LoadFailed");

        // Act
        api.Dispose();

        // Assert：Dispose 后两个事件都必须退订（委托字段为 null）。
        EventField(typeof(DbcService), nameof(DbcService.DbcLoaded))!
            .GetValue(fakeSvc).Should().BeNull("Dispose must unsubscribe DbcLoaded");
        EventField(typeof(DbcService), nameof(DbcService.LoadFailed))!
            .GetValue(fakeSvc).Should().BeNull("Dispose must unsubscribe LoadFailed");
    }

    private const string OneSignalDbc = """
            VERSION ""
            BU_: ECU1
            BO_ 256 M0: 8 ECU1
             SG_ Speed : 0|8@1+ (1,0) [0|255] "km/h" ECU1
            """;

    private static CanFrame FrameOn(ushort channel, byte value)
        => new(new CanId(0x100, FrameFormat.Standard), new[] { value }, FrameFlags.None,
               new ChannelId(channel), Timestamp.FromMicroseconds(0));

    private static object? Prop(object result, string name)
        => result.GetType().GetProperty(name)!.GetValue(result);

    [Fact]
    public async Task Decode_Returns_Channel_And_Label_And_Caches_Per_Channel()
    {
        var path = WriteTempDbc(OneSignalDbc);
        try
        {
            var dbcService = new DbcService(NullLogger<DbcService>.Instance);
            var api = new DbcApi(NullLogger<DbcApi>.Instance, dbcService);
            await api.Load(path);

            var decoded = api.Decode(FrameOn(0x51, 0x10));
            Prop(decoded!, "channel").Should().Be((ushort)0x51);
            Prop(decoded!, "channelLabel").Should().Be("ch81");

            api.Decode(FrameOn(0x52, 0x20));

            var ch51 = api.GetSignal("M0", "Speed", "ch81");
            var ch52 = api.GetSignal("M0", "Speed", "ch82");
            Prop(ch51!, "value").Should().Be(16.0);
            Prop(ch52!, "value").Should().Be(32.0);
            Prop(ch52!, "channel").Should().Be((ushort)0x52);
            Prop(ch52!, "channelLabel").Should().Be("ch82");
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task GetSignal_TwoArg_Returns_Most_Recent_Channel_Value()
    {
        var path = WriteTempDbc(OneSignalDbc);
        try
        {
            var dbcService = new DbcService(NullLogger<DbcService>.Instance);
            var api = new DbcApi(NullLogger<DbcApi>.Instance, dbcService);
            await api.Load(path);
            api.Decode(FrameOn(0x51, 0x10));
            api.Decode(FrameOn(0x52, 0x20));

            var latest = api.GetSignal("M0", "Speed");

            Prop(latest!, "value").Should().Be(32.0);
            Prop(latest!, "channel").Should().Be((ushort)0x52);
            Prop(latest!, "channelLabel").Should().Be("ch82");
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("81")]
    [InlineData("ch81")]
    [InlineData("0x51")]
    public async Task GetSignal_ThirdArg_Accepts_Channel_Formats(string channelText)
    {
        var path = WriteTempDbc(OneSignalDbc);
        try
        {
            var dbcService = new DbcService(NullLogger<DbcService>.Instance);
            var api = new DbcApi(NullLogger<DbcApi>.Instance, dbcService);
            await api.Load(path);
            api.Decode(FrameOn(0x51, 0x10));
            api.Decode(FrameOn(0x52, 0x20));

            var hit = api.GetSignal("M0", "Speed", channelText);

            Prop(hit!, "value").Should().Be(16.0);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task GetSignal_ThirdArg_Accepts_Connection_Name()
    {
        var path = WriteTempDbc(OneSignalDbc);
        try
        {
            var dbcService = new DbcService(NullLogger<DbcService>.Instance);
            var channels = new ConnectedChannelsSource();
            channels.Publish(new[]
            {
                new HilViewModel.ConnectedChannel(0x51, BaudRate.Can1Mbps, false, "USB1"),
                new HilViewModel.ConnectedChannel(0x52, BaudRate.Can1Mbps, false, "USB2"),
            });
            var api = new DbcApi(NullLogger<DbcApi>.Instance, dbcService, new ChannelLabelResolver(channels));
            await api.Load(path);
            api.Decode(FrameOn(0x51, 0x10));
            api.Decode(FrameOn(0x52, 0x20));

            var hit = api.GetSignal("M0", "Speed", "USB2");

            Prop(hit!, "value").Should().Be(32.0);
            Prop(hit!, "channelLabel").Should().Be("USB2");
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task GetSignal_Unknown_Or_Invalid_Channel_Returns_Null()
    {
        var path = WriteTempDbc(OneSignalDbc);
        try
        {
            var dbcService = new DbcService(NullLogger<DbcService>.Instance);
            var api = new DbcApi(NullLogger<DbcApi>.Instance, dbcService);
            await api.Load(path);
            api.Decode(FrameOn(0x51, 0x10));

            api.GetSignal("M0", "Speed", "ch99999").Should().BeNull();
            api.GetSignal("M0", "Speed", "not-a-channel").Should().BeNull();
            api.GetSignal("M0", "Speed", "ch9").Should().BeNull("合法但没收到过帧的通道");
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task GetSignal_Duplicate_Connection_Names_Returns_Null()
    {
        var path = WriteTempDbc(OneSignalDbc);
        try
        {
            var dbcService = new DbcService(NullLogger<DbcService>.Instance);
            var channels = new ConnectedChannelsSource();
            channels.Publish(new[]
            {
                new HilViewModel.ConnectedChannel(0x51, BaudRate.Can1Mbps, false, "USB1"),
                new HilViewModel.ConnectedChannel(0x52, BaudRate.Can1Mbps, false, "usb1"),
            });
            var api = new DbcApi(NullLogger<DbcApi>.Instance, dbcService, new ChannelLabelResolver(channels));
            await api.Load(path);
            api.Decode(FrameOn(0x51, 0x10));

            api.GetSignal("M0", "Speed", "USB1").Should().BeNull("重名连接无法唯一解析");
        }
        finally { File.Delete(path); }
    }
}
