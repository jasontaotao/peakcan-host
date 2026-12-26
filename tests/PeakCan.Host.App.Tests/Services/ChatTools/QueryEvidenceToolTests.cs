using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.Host.Analysis.Evidence;
using PeakCan.Host.Core.DataSources;
using PeakCan.Host.Core.Evidence;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.ChatTools;

public sealed class QueryEvidenceToolTests
{
    [Fact]
    public async Task Maps_All_Arguments_And_Serializes_Page()
    {
        var query = Substitute.For<IEvidenceQuery>();
        EvidenceQuery? captured = null;
        query.QueryAsync(Arg.Do<EvidenceQuery>(q => captured = q), Arg.Any<CancellationToken>())
            .Returns(new EvidenceQueryPage(
                [
                    new EvidenceSummary(
                        EvidenceKind.Frame,
                        new DataSourceKey("src-1", 3),
                        2,
                        150,
                        "0x123",
                        null),
                ],
                TotalCount: 5,
                HasMore: true));

        var tool = new QueryEvidenceTool(query, NullLogger<QueryEvidenceTool>.Instance);
        var result = await tool.ExecuteAsync(
            """{"kind":"frame","source_id":"src-1","revision":3,"channel_handle":2,"from_microseconds":100,"to_microseconds":200,"offset":5,"max_results":10}""",
            CancellationToken.None);

        captured.Should().Be(new EvidenceQuery(
            EvidenceKind.Frame,
            new DataSourceKey("src-1", 3),
            2,
            100,
            200,
            5,
            10));

        var json = JsonNode.Parse(result)!.AsObject();
        json["total_count"]!.GetValue<int>().Should().Be(5);
        json["has_more"]!.GetValue<bool>().Should().BeTrue();

        var item = json["items"]!.AsArray().Single()!.AsObject();
        item["kind"]!.GetValue<string>().Should().Be("frame");
        item["source_id"]!.GetValue<string>().Should().Be("src-1");
        item["revision"]!.GetValue<long>().Should().Be(3);
        item["channel_handle"]!.GetValue<ushort>().Should().Be(2);
        item["timestamp_microseconds"]!.GetValue<ulong>().Should().Be(150);
        item["label"]!.GetValue<string>().Should().Be("0x123");
        item.ContainsKey("detail").Should().BeTrue();
        item["detail"].Should().BeNull();
    }

    [Fact]
    public async Task Defaults_Offset_And_MaxResults_And_Allows_Omitted_Source()
    {
        var query = Substitute.For<IEvidenceQuery>();
        EvidenceQuery? captured = null;
        query.QueryAsync(Arg.Do<EvidenceQuery>(q => captured = q), Arg.Any<CancellationToken>())
            .Returns(new EvidenceQueryPage([], 0, false));

        var tool = new QueryEvidenceTool(query, NullLogger<QueryEvidenceTool>.Instance);
        var result = await tool.ExecuteAsync(
            """{"kind":"signal"}""", CancellationToken.None);

        captured.Should().Be(new EvidenceQuery(
            EvidenceKind.Signal,
            null,
            null,
            null,
            null,
            0,
            200));

        var json = JsonNode.Parse(result)!.AsObject();
        json["items"]!.AsArray().Should().BeEmpty();
        json["total_count"]!.GetValue<int>().Should().Be(0);
        json["has_more"]!.GetValue<bool>().Should().BeFalse();
    }

    [Theory]
    [InlineData("""{"kind":"frame","source_id":"src-1"}""")]
    [InlineData("""{"kind":"frame","revision":1}""")]
    public async Task Partial_Source_Filter_Returns_Error(string args)
    {
        var query = Substitute.For<IEvidenceQuery>();
        var tool = new QueryEvidenceTool(query, NullLogger<QueryEvidenceTool>.Instance);

        var json = JsonNode.Parse(await tool.ExecuteAsync(args, CancellationToken.None))!;

        json["error"].Should().NotBeNull();
        await query.DidNotReceiveWithAnyArgs().QueryAsync(default!, default);
    }

    [Theory]
    [InlineData("""{"kind":"bogus"}""")]
    [InlineData("""{"kind":"frame","offset":-1}""")]
    [InlineData("""{"kind":"frame","max_results":0}""")]
    [InlineData("""{"kind":"frame","from_microseconds":20,"to_microseconds":10}""")]
    [InlineData("""{"kind":"frame","channel_handle":70000}""")]
    [InlineData("""{"kind":"frame","revision":-1,"source_id":"s"}""")]
    public async Task Invalid_Arguments_Return_Error(string args)
    {
        var query = Substitute.For<IEvidenceQuery>();
        var tool = new QueryEvidenceTool(query, NullLogger<QueryEvidenceTool>.Instance);

        var json = JsonNode.Parse(await tool.ExecuteAsync(args, CancellationToken.None))!;

        json["error"].Should().NotBeNull();
        await query.DidNotReceiveWithAnyArgs().QueryAsync(default!, default);
    }

    [Fact]
    public void Definition_Declares_QueryEvidence_Tool()
    {
        var query = Substitute.For<IEvidenceQuery>();
        var tool = new QueryEvidenceTool(query, NullLogger<QueryEvidenceTool>.Instance);

        tool.Name.Should().Be("query_evidence");
        tool.Definition.Name.Should().Be("query_evidence");
        tool.Definition.Parameters["required"]!.AsArray()
            .Select(n => n!.GetValue<string>()).Should().Contain("kind");
    }
}
