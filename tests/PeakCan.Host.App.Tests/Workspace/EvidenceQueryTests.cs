using System.Linq;
using FluentAssertions;
using PeakCan.Host.Analysis.Evidence;
using PeakCan.Host.Core.DataSources;
using PeakCan.Host.Core.Evidence;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class EvidenceQueryTests
{
    [Fact]
    public void EvidenceQueryPaging_PagesAndClampsMaxResults()
    {
        var all = Enumerable.Range(0, 5)
            .Select(i => new EvidenceSummary(
                EvidenceKind.Frame, new DataSourceKey("replay", 1),
                0x51, (ulong)i, $"frame-{i}", null))
            .ToList();
        var query = new EvidenceQuery(
            EvidenceKind.Frame, new DataSourceKey("replay", 1), Offset: 1, MaxResults: 2);

        var page = EvidenceQueryPaging.Page(all, query);

        page.Items.Select(i => i.TimestampMicroseconds).Should().Equal(1UL, 2UL);
        page.TotalCount.Should().Be(5);
        page.HasMore.Should().BeTrue();
        EvidenceQueryPaging.MaxResultsFor(5000).Should().Be(1000, "MaxResults 上限钳制");
    }

    [Fact]
    public void EvidenceQueryPaging_FiltersByKindSourceChannelAndTime()
    {
        var source = new DataSourceKey("replay", 1);
        var otherSource = new DataSourceKey("replay", 2);
        EvidenceSummary[] all =
        [
            new(EvidenceKind.Frame, source, 0x51, 100, "f1", null),
            new(EvidenceKind.Signal, source, 0x51, 100, "s1", null),
            new(EvidenceKind.Frame, source, 0x52, 100, "f2", null),
            new(EvidenceKind.Frame, source, 0x51, 200, "f3", null),
            new(EvidenceKind.Frame, otherSource, 0x51, 100, "f4", null),
        ];
        var query = new EvidenceQuery(
            EvidenceKind.Frame,
            source,
            ChannelHandle: 0x51,
            FromMicroseconds: 100,
            ToMicroseconds: 150);

        var page = EvidenceQueryPaging.Page(all, query);

        page.Items.Should().ContainSingle(i => i.Label == "f1");
        page.TotalCount.Should().Be(1);
        page.HasMore.Should().BeFalse();
    }
}
