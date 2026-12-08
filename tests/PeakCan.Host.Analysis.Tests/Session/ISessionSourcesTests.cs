using FluentAssertions;
using PeakCan.Host.Analysis.Session;
using PeakCan.Host.Core.Replay;
using Xunit;

namespace PeakCan.Host.Analysis.Tests.Session;

/// <summary>
/// ISessionSources 契约测试：Analysis 层不得依赖 App 的
/// TraceSessionRegistry / TraceSessionService 类型，五个成员齐备即可实现。
/// </summary>
public sealed class ISessionSourcesTests
{
    [Fact]
    public void Contract_CanBeImplementedWithoutAppTypes()
    {
        ISessionSources sources = new FakeSources();
        sources.MasterSourceId.Should().Be("s1");
        sources.SourceIds.Should().Equal("s1");
        // R9：加载代数是 NM 缓存 key 的一部分，必须在契约里。
        sources.GetLoadVersion("s1").Should().Be(0);
        sources.GetService("s1").Should().BeNull();
        sources.GetFrames("s1").Should().BeEmpty();
    }

    private sealed class FakeSources : ISessionSources
    {
        public string? MasterSourceId => "s1";
        public IReadOnlyList<string> SourceIds => ["s1"];
        public int GetLoadVersion(string sourceId) => 0;
        public ITraceViewerService? GetService(string sourceId) => null;
        public IReadOnlyList<ReplayFrame> GetFrames(string sourceId) => [];
    }
}
