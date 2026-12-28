using System.Text.Json.Nodes;
using FluentAssertions;
using PeakCan.Host.App.Workspace.Layout;
using PeakCan.Host.App.Workspace.Recovery;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class WorkspaceResourceDocumentTests
{
    // 所有绑定样例的 viewInstance 都指向 "trace"；文档固定提供该视图，
    // 否则 Parse 的 viewInstance 存在性校验会让“应无错误”的用例必然失败。
    private static WorkspaceDocument Doc(JsonArray resources, JsonArray bindings)
        => new(1, "ws", null,
            [new WorkspaceViewEntry("trace", "trace", WorkspaceLifecycle.Visible, new JsonObject(), null)],
            new WorkspaceDockTree(null, null, [], null), null,
            resources, bindings, null, null, new JsonArray(), new JsonObject(), null, null);

    private static JsonObject Resource(string id, string kind = "dbc", string path = "a.dbc",
        string? fingerprint = null, string pathKind = "relative")
    {
        var o = new JsonObject
        {
            ["id"] = id, ["kind"] = kind, ["path"] = path, ["pathKind"] = pathKind,
            ["futureField"] = "keep-me",
        };
        if (fingerprint is not null) o["fingerprint"] = fingerprint;
        return o;
    }

    private static JsonObject Binding(string domain = "TraceViewer", string src = "src:11111111-1111-1111-1111-111111111111",
        string? resourceId = "r1", string view = "trace", string? sourceFingerprint = null)
    {
        var binding = new JsonObject
        {
            ["resourceId"] = resourceId, ["viewInstance"] = view, ["sourceDomain"] = domain,
            ["persistedSourceId"] = src,
        };
        if (sourceFingerprint is not null) binding["sourceFingerprint"] = sourceFingerprint;
        return binding;
    }

    private const string GoodFp = "sha256:" + "a1b2c3d4e5f60718293a4b5c6d7e8f90112233445566778899aabbccddeeff00";

    [Fact]
    public void Unknown_Kind_Is_Kept_Not_Corrupt()
    {
        var result = WorkspaceResourceDocument.Parse(Doc(
            [Resource("r1", kind: "futureKind")], []));

        result.Errors.Should().BeEmpty();
        result.Resources.Single().Kind.Should().Be(WorkspaceResourceKind.Unknown);
        result.Resources.Single().RawKind.Should().Be("futureKind");
        result.Resources.Single().Raw["futureField"]!.GetValue<string>().Should().Be("keep-me");
    }

    [Fact]
    public void Fingerprint_Missing_Is_Allowed_At_Parse()
    {
        var result = WorkspaceResourceDocument.Parse(Doc([Resource("r1")], []));
        result.Errors.Should().BeEmpty();
        result.Resources.Single().Fingerprint.Should().BeNull();
    }

    [Fact]
    public void Fingerprint_WellFormed_Is_Kept()
    {
        var result = WorkspaceResourceDocument.Parse(Doc(
            [Resource("r1", fingerprint: GoodFp)], []));
        result.Errors.Should().BeEmpty();
        result.Resources.Single().Fingerprint.Should().Be(GoodFp);
    }

    [Fact]
    public void Fingerprint_Trailing_Newline_Is_Corrupt()
    {
        // .NET 的 $ 会匹配结尾换行；格式校验必须用 \A...\z 锚定，
        // 否则 "sha256:<64hex>\n" 会被误判合法。
        var result = WorkspaceResourceDocument.Parse(Doc(
            [Resource("r1", fingerprint: GoodFp + "\n")], []));
        result.Errors.Should().ContainMatch("*fingerprint*");
    }

    [Theory]
    [InlineData("md5:abc")]
    [InlineData("sha256:XYZ")]
    [InlineData("sha256:a1b2")]
    [InlineData("sha256:" + "A1B2C3D4E5F60718293A4B5C6D7E8F90112233445566778899AABBCCDDEEFF00")]
    public void Fingerprint_Malformed_Is_Corrupt(string fingerprint)
    {
        var result = WorkspaceResourceDocument.Parse(Doc([Resource("r1", fingerprint: fingerprint)], []));
        result.Errors.Should().ContainMatch("*fingerprint*");
    }

    [Fact]
    public void Duplicate_Resource_Id_Is_Corrupt()
    {
        var result = WorkspaceResourceDocument.Parse(Doc(
            [Resource("r1"), Resource("r1", path: "b.dbc")], []));
        result.Errors.Should().ContainMatch("*重复*");
    }

    [Fact]
    public void Missing_Resource_Id_Is_Corrupt()
    {
        var r = Resource("r1");
        r.Remove("id");
        var result = WorkspaceResourceDocument.Parse(Doc([r], []));
        result.Errors.Should().ContainMatch("*id*");
    }

    [Fact]
    public void Absolute_PathKind_Requires_Fully_Qualified_Path()
    {
        var result = WorkspaceResourceDocument.Parse(Doc(
            [Resource("r1", path: "relative/a.dbc", pathKind: "absolute")], []));
        result.Errors.Should().ContainMatch("*path*");
    }

    [Fact]
    public void Absolute_PathKind_Accepts_Fully_Qualified_Path()
    {
        var result = WorkspaceResourceDocument.Parse(Doc(
            [Resource("r1", path: @"C:\logs\a.dbc", pathKind: "absolute")], []));
        result.Errors.Should().BeEmpty();
    }

    [Fact]
    public void Binding_ResourceId_Required_For_File_Domains()
    {
        var missing = WorkspaceResourceDocument.Parse(Doc([Resource("r1")], [Binding(resourceId: null)]));
        missing.Errors.Should().ContainMatch("*resourceId*");

        var live = WorkspaceResourceDocument.Parse(Doc([], [Binding(domain: "TraceLive", resourceId: null)]));
        live.Errors.Should().BeEmpty("实时源没有可重放资源");
    }

    [Fact]
    public void Stale_Binding_ResourceId_Is_Remapped_By_Unique_Source_Fingerprint()
    {
        var result = WorkspaceResourceDocument.Parse(Doc(
            [Resource("r-new", fingerprint: GoodFp)],
            [Binding(resourceId: "r-stale", sourceFingerprint: GoodFp)]));

        result.Errors.Should().BeEmpty("内容指纹唯一命中现有资源时必须自动重新关联");
        result.Bindings.Single().ResourceId.Should().Be("r-new");
        result.Warnings.Should().ContainMatch("*重新关联*");
    }

    [Fact]
    public void Stale_Binding_ResourceId_Without_Fingerprint_Match_Is_Still_Corrupt()
    {
        var result = WorkspaceResourceDocument.Parse(Doc(
            [Resource("r-new", fingerprint: GoodFp)],
            [Binding(resourceId: "r-stale", sourceFingerprint: "sha256:" + new string('b', 64))]));

        result.Errors.Should().ContainMatch("*resourceId*");
        result.Errors.Should().ContainMatch("*trace*");
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void Relaxed_Domain_Blank_ResourceId_Is_Normalized_To_Null(string blank)
    {
        // 宽松域的空白 resourceId 不能泄漏进类型化模型（下游以 ResourceId is not null 判定）。
        var relaxed = WorkspaceResourceDocument.Parse(Doc(
            [], [Binding(domain: "TraceLive", resourceId: blank)]));
        relaxed.Errors.Should().BeEmpty();
        relaxed.Bindings.Single().ResourceId.Should().BeNull();

        // 严格域的空白 resourceId 仍是错误。
        var strict = WorkspaceResourceDocument.Parse(Doc(
            [Resource("r1")], [Binding(resourceId: blank)]));
        strict.Errors.Should().ContainMatch("*resourceId*");
    }

    [Fact]
    public void Duplicate_PersistedSourceKey_Is_Corrupt_But_Other_Domain_Is_Isolated()
    {
        var dup = WorkspaceResourceDocument.Parse(Doc(
            [Resource("r1")], [Binding(), Binding()]));
        dup.Errors.Should().ContainMatch("*重复*");

        var cross = WorkspaceResourceDocument.Parse(Doc(
            [Resource("r1")],
            [Binding(domain: "TraceViewer"), Binding(domain: "Replay")]));
        cross.Errors.Should().BeEmpty("不同域相同字符串合法且独立");
        cross.Bindings.Should().HaveCount(2);
    }

    [Theory]
    [InlineData("11111111-1111-1111-1111-111111111111")]
    [InlineData("src:11111111-1111-1111-1111-11111111111Z")]
    [InlineData("SRC:11111111-1111-1111-1111-111111111111")]
    public void PersistedSourceId_Must_Be_Src_Guid_D_Lowercase(string value)
    {
        var result = WorkspaceResourceDocument.Parse(Doc(
            [Resource("r1")], [Binding(src: value)]));
        result.Errors.Should().ContainMatch("*persistedSourceId*");
    }

    [Fact]
    public void SourceIndexHint_Must_Be_NonNegative_Integer()
    {
        var b = Binding();
        b["sourceIndexHint"] = -1;
        var result = WorkspaceResourceDocument.Parse(Doc([Resource("r1")], [b]));
        result.Errors.Should().ContainMatch("*sourceIndexHint*");
    }

    [Fact]
    public void OwnerViews_Must_Reference_Existing_View()
    {
        var r = Resource("r1");
        r["ownerViews"] = new JsonArray("ghost");
        var result = WorkspaceResourceDocument.Parse(Doc([r], []));
        result.Errors.Should().ContainMatch("*ownerViews*");
    }

    [Fact]
    public void Unknown_Domain_Is_Kept_As_Unknown_With_Warning()
    {
        var result = WorkspaceResourceDocument.Parse(Doc(
            [Resource("r1")], [Binding(domain: "quantum")]));
        result.Errors.Should().BeEmpty();
        result.Bindings.Single().Domain.Should().Be(WorkspaceSourceDomain.Unknown);
        result.Warnings.Should().ContainMatch("*quantum*");
    }

    [Fact]
    public void ToJson_Preserves_Unknown_Fields_And_Overwrites_Known()
    {
        var parsed = WorkspaceResourceDocument.Parse(Doc([Resource("r1")], [])).Resources.Single();
        var json = parsed.ToJson();
        json["id"]!.GetValue<string>().Should().Be("r1");
        json["futureField"]!.GetValue<string>().Should().Be("keep-me");
        json["kind"]!.GetValue<string>().Should().Be("dbc");
    }

    [Fact]
    public void Resource_ToJson_Overwrites_Known_Fields_From_Typed_Values()
    {
        // 反证用例：Raw 的已知字段与类型化值不同，纯 DeepClone 不能通过。
        var raw = new JsonObject
        {
            ["id"] = "old", ["kind"] = "asc", ["path"] = "old.asc", ["pathKind"] = "absolute",
            ["fingerprint"] = GoodFp, ["role"] = "secondary", ["ownerViews"] = new JsonArray("oldView"),
            ["futureField"] = "keep-me",
        };
        var entry = new WorkspaceResourceEntry(
            "r1", WorkspaceResourceKind.Dbc, "dbc", "typed.dbc", "relative",
            null, "primary", ["trace"], raw);

        var json = entry.ToJson();

        json["id"]!.GetValue<string>().Should().Be("r1");
        json["kind"]!.GetValue<string>().Should().Be("dbc");
        json["path"]!.GetValue<string>().Should().Be("typed.dbc");
        json["pathKind"]!.GetValue<string>().Should().Be("relative");
        json["fingerprint"].Should().BeNull("类型化 null 必须覆盖原始指纹");
        json["role"]!.GetValue<string>().Should().Be("primary");
        json["ownerViews"]!.AsArray().Select(x => x!.GetValue<string>()).Should().Equal("trace");
        json["futureField"]!.GetValue<string>().Should().Be("keep-me");
        raw["path"]!.GetValue<string>().Should().Be("old.asc", "ToJson 不得修改 Raw");
    }

    [Fact]
    public void Binding_ToJson_Overwrites_Known_Fields_From_Typed_Values()
    {
        const string src = "src:11111111-1111-1111-1111-111111111111";
        var raw = new JsonObject
        {
            ["resourceId"] = "old", ["viewInstance"] = "oldView", ["sourceDomain"] = "Signal",
            ["persistedSourceId"] = src, ["displayName"] = "old-name", ["bundleSourceId"] = "old-bundle",
            ["futureField"] = "keep-me",
        };
        var binding = new WorkspaceSessionBinding(
            null, "trace", WorkspaceSourceDomain.TraceLive, "TraceLive", src,
            null, null, null, "sig:1", "typed-name", null, raw);

        var json = binding.ToJson();

        json["resourceId"].Should().BeNull("类型化 null 必须覆盖原始 resourceId");
        json["viewInstance"]!.GetValue<string>().Should().Be("trace");
        json["sourceDomain"]!.GetValue<string>().Should().Be("TraceLive");
        json["persistedSourceId"]!.GetValue<string>().Should().Be(src);
        json["bundleSourceId"].Should().BeNull("类型化 null 必须覆盖原始 bundleSourceId");
        json["signalKey"]!.GetValue<string>().Should().Be("sig:1");
        json["displayName"]!.GetValue<string>().Should().Be("typed-name");
        json["futureField"]!.GetValue<string>().Should().Be("keep-me");
        raw["viewInstance"]!.GetValue<string>().Should().Be("oldView", "ToJson 不得修改 Raw");
    }

    [Fact]
    public void Validator_Maps_Resource_Errors_To_Corrupt()
    {
        var envelope = new JsonObject
        {
            ["format"] = "peakcan-workspace", ["schemaVersion"] = 1, ["name"] = "ws",
            ["views"] = new JsonArray(),
            ["dockTree"] = new JsonObject(),
            ["resources"] = new JsonArray(Resource("r1", fingerprint: "md5:abc")),
            ["sessionBindings"] = new JsonArray(),
        };
        var result = WorkspaceDocumentValidator.Validate(envelope.ToJsonString(), null);
        result.Error.Should().Be(WorkspaceLoadError.Corrupt);
        result.Message.Should().Contain("fingerprint");
    }

    [Fact]
    public void Validator_Maps_NonString_Resource_Field_To_Corrupt_Not_Throw()
    {
        // Parse 对“字段存在但类型错误”抛 InvalidOperationException；
        // 校验器契约要求异常不得逃逸到启动路径，必须结构化归 Corrupt。
        var envelope = new JsonObject
        {
            ["format"] = "peakcan-workspace", ["schemaVersion"] = 1, ["name"] = "ws",
            ["views"] = new JsonArray(),
            ["dockTree"] = new JsonObject(),
            ["resources"] = new JsonArray(
                new JsonObject { ["id"] = 42, ["kind"] = "dbc", ["path"] = "a.dbc" }),
            ["sessionBindings"] = new JsonArray(),
        };

        var result = WorkspaceDocumentValidator.Validate(envelope.ToJsonString(), null);

        result.Error.Should().Be(WorkspaceLoadError.Corrupt);
        result.Message.Should().Contain("id");
    }
}
