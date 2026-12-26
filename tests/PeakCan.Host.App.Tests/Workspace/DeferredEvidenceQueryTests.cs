using FluentAssertions;
using NSubstitute;
using PeakCan.Host.Analysis.Evidence;
using PeakCan.Host.App.Workspace.Context;
using PeakCan.Host.Core.Evidence;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class DeferredEvidenceQueryTests
{
    [Fact]
    public async Task Resolves_Inner_Lazily_Once_And_Delegates_Query()
    {
        var inner = Substitute.For<IEvidenceQuery>();
        var expected = new EvidenceQueryPage(
            [new EvidenceSummary(EvidenceKind.Frame, new("s", 1), 0, 0, null, null)], 1, false);
        inner.QueryAsync(Arg.Any<EvidenceQuery>(), Arg.Any<CancellationToken>())
            .Returns(expected);
        var resolveCount = 0;
        var deferred = new DeferredEvidenceQuery(() =>
        {
            resolveCount++;
            return inner;
        });

        resolveCount.Should().Be(0, "构造时不得解析真实实现（会触发 DI 构造循环）");

        var query = new EvidenceQuery(EvidenceKind.Frame);
        var first = await deferred.QueryAsync(query, default);
        var second = await deferred.QueryAsync(query, default);

        first.Should().BeSameAs(expected);
        second.Should().BeSameAs(expected);
        resolveCount.Should().Be(1);
        await inner.Received(2).QueryAsync(query, default);
    }
}
