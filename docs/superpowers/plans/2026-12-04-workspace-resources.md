# 工作区资源恢复与恢复事务（9b）实施计划

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 给 workspace 的 `resources[]`/`sessionBindings[]` 赋予真实语义：稳定源身份、locator 匹配、两阶段恢复（staging → 决策 → 零加载提交）、资源 overlay 与 SaveAs 路径重写，并迁移 Trace bundle 内部引用。

**Architecture:** 文档层新增独立的类型化解析器（不改 `WorkspaceDocument` 形状），校验在 `WorkspaceDocumentValidator` 内接入；纯逻辑（locator、状态/计划、bundle 引用迁移）与 I/O 分离；协调器通过新接缝 `IWorkspaceRecoveryHost` 驱动 staging/commit，生产实现落在 `AppShell` 侧并持有 Trace/Replay 会话；overlay 复用 9a 的 `_currentDocument` 底座与失败 pin，不另造平行投影。

**Tech Stack:** .NET 10 / C# / WPF / System.Text.Json.Nodes / xUnit + FluentAssertions + NSubstitute。

**Spec:** `docs/superpowers/specs/2026-12-03-workspace-resources-design.md`（9b，D3）。执行时先读本计划，再读该 spec 对应章节；spec 是权威，本计划是它的实施论证。9c 不在本计划范围。

## Global Constraints

- 只跑定向测试，不跑全量；测试命令统一为 `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~<类名>"`。测试不得弹真实对话框；UI prompt 一律用注入的 fake。
- 不 commit / push 到主仓库；只在当前 worktree 分支 `worktree-workspace-docking-spike` 上做任务级 commit。
- 禁止静默降级：异常要么处理，要么结构化上报；不得 `catch { }` 后继续。
- 不改 `.tmtrace`、DBC/ODX/A2L/ASC/BLF/MF4 的既有格式与加载语义；不复制资源内容进 workspace。
- `sharedEvidence`、`timeCursor`、`linkGroups`、`followOptions` 保持 9a 不透明透传；不得解释、生成或校验它们。
- 保存/打开失败必须零写盘或明确进入部分恢复；不得留下半提交集合。
- 中文注释用于业务语义；英文注释用于技术 API/协议字段。
- 每个任务结束前：`git status` 只包含本任务改动；提交信息用 `feat(workspace): ...` / `test(workspace): ...`。

## Review Focus

| # | 高风险输入/条件 | 合理预期 | 钉住它的测试 |
|---|---|---|---|
| 1 | 指纹字段缺失 vs 非 null 但畸形 | 缺失 → `Unresolved`；畸形 → `Corrupt`，两者不得互换 | `Fingerprint_Missing_Is_Unresolved` / `Fingerprint_Malformed_Is_Corrupt` |
| 2 | `bundleSourceId` 命中但指纹冲突 | 用户选择/unresolved，绝不 fallback 到指纹相同的另一个源 | `Replay_Locator_Matrix` 冲突行 |
| 3 | commit 阶段出现真实 load/unload | 零加载；只有纯集合 swap | `Commit_Stage_Performs_Zero_Load_Calls` |
| 4 | 部分恢复后保存 | 未恢复项原文逐字节保留，不得写成 live 默认值 | `PartialRestore_Save_Keeps_OriginalRefs`（真实二次 Load） |
| 5 | SaveAs 跨盘/UNC 与未知 kind | 跨盘写 `pathKind:absolute`；未知 kind 无合法路径时原文保留 + warning | 五个 SaveAs 用例 |

---

### Task 1: 资源/绑定类型化模型、指纹与文档校验

**Files:**
- Create: `src/PeakCan.Host.App/Workspace/Recovery/WorkspaceResourceDocument.cs`
- Create: `src/PeakCan.Host.App/Workspace/Recovery/WorkspaceFingerprint.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Layout/WorkspaceDocumentValidator.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceResourceDocumentTests.cs`

**Interfaces:**
- Produces:
  - `WorkspaceResourceKind`（`Dbc, Odx, A2l, Asc, Blf, Mf4, Tmtrace, ParameterSet, BenchCards, Unknown`）
  - `WorkspaceSourceDomain`（`TraceLive, TraceViewer, Replay, UdsOffline, Signal, Unknown`）
  - `WorkspaceResourceEntry(string Id, WorkspaceResourceKind Kind, string RawKind, string Path, string PathKind, string? Fingerprint, string? Role, IReadOnlyList<string> OwnerViews, JsonObject Raw)`
  - `WorkspaceSessionBinding(string? ResourceId, string ViewInstance, WorkspaceSourceDomain Domain, string RawDomain, string PersistedSourceId, string? BundleSourceId, string? SourceFingerprint, int? SourceIndexHint, string? SignalKey, string? DisplayName, string? Role, JsonObject Raw)`
  - `WorkspaceResourceParseResult(IReadOnlyList<WorkspaceResourceEntry> Resources, IReadOnlyList<WorkspaceSessionBinding> Bindings, IReadOnlyList<string> Errors, IReadOnlyList<string> Warnings)`
  - `WorkspaceResourceDocument.Parse(WorkspaceDocument document)` → `WorkspaceResourceParseResult`
  - `WorkspaceResourceEntry.ToJson()` / `WorkspaceSessionBinding.ToJson()`：以 `Raw` 深拷贝为底覆盖已知字段
  - `WorkspaceFingerprint.IsValid(string?)`、`WorkspaceFingerprint.Format(byte[])`
  - `IWorkspaceContentHasher.ComputeAsync(string path, CancellationToken ct)` → `Task<string?>`（文件不存在返回 null；读取失败抛 IO 异常）
  - `Sha256WorkspaceContentHasher`（流式 64KB）

- [ ] **Step 1: 写失败测试**

```csharp
// tests/PeakCan.Host.App.Tests/Workspace/WorkspaceResourceDocumentTests.cs
using System.Text.Json.Nodes;
using FluentAssertions;
using PeakCan.Host.App.Workspace.Layout;
using PeakCan.Host.App.Workspace.Recovery;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class WorkspaceResourceDocumentTests
{
    private static WorkspaceDocument Doc(JsonArray resources, JsonArray bindings, JsonArray? views = null)
        => new(1, "ws", null,
            views is null ? [] : [new WorkspaceViewEntry("trace", "trace", WorkspaceLifecycle.Visible, new JsonObject(), null)],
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
        string? resourceId = "r1", string view = "trace")
        => new()
        {
            ["resourceId"] = resourceId, ["viewInstance"] = view, ["sourceDomain"] = domain,
            ["persistedSourceId"] = src,
        };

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
    public void Binding_ResourceId_Required_For_File_Domains()
    {
        var missing = WorkspaceResourceDocument.Parse(Doc([Resource("r1")], [Binding(resourceId: null)]));
        missing.Errors.Should().ContainMatch("*resourceId*");

        var live = WorkspaceResourceDocument.Parse(Doc([], [Binding(domain: "TraceLive", resourceId: null)]));
        live.Errors.Should().BeEmpty("实时源没有可重放资源");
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
    [InlineData("src:11111111-1111-1111-1111-111111111111".ToUpperInvariant())]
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
}
```

- [ ] **Step 2: 运行确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceResourceDocumentTests"`
Expected: 编译失败（类型不存在）。

- [ ] **Step 3: 实现类型化解析与指纹**

`WorkspaceResourceDocument.cs` 关键内容：

```csharp
using System.Globalization;
using System.Text.Json.Nodes;
using PeakCan.Host.App.Workspace.Layout;

namespace PeakCan.Host.App.Workspace.Recovery;

public enum WorkspaceResourceKind { Dbc, Odx, A2l, Asc, Blf, Mf4, Tmtrace, ParameterSet, BenchCards, Unknown }

public enum WorkspaceSourceDomain { TraceLive, TraceViewer, Replay, UdsOffline, Signal, Unknown }

public sealed record WorkspaceResourceEntry(
    string Id, WorkspaceResourceKind Kind, string RawKind, string Path, string PathKind,
    string? Fingerprint, string? Role, IReadOnlyList<string> OwnerViews, JsonObject Raw)
{
    public JsonObject ToJson()
    {
        var json = (JsonObject)Raw.DeepClone();
        json["id"] = Id;
        json["kind"] = RawKind;
        if (!string.IsNullOrEmpty(Path)) json["path"] = Path;
        json["pathKind"] = PathKind;
        if (Fingerprint is null) json.Remove("fingerprint");
        else json["fingerprint"] = Fingerprint;
        if (Role is null) json.Remove("role"); else json["role"] = Role;
        json["ownerViews"] = new JsonArray(OwnerViews.Select(v => (JsonNode)JsonValue.Create(v)!).ToArray());
        return json;
    }
}

public sealed record WorkspaceSessionBinding(
    string? ResourceId, string ViewInstance, WorkspaceSourceDomain Domain, string RawDomain,
    string PersistedSourceId, string? BundleSourceId, string? SourceFingerprint,
    int? SourceIndexHint, string? SignalKey, string? DisplayName, string? Role, JsonObject Raw)
{
    public string Key => $"binding:{RawDomain}:{PersistedSourceId}";

    public JsonObject ToJson()
    {
        var json = (JsonObject)Raw.DeepClone();
        if (ResourceId is null) json.Remove("resourceId"); else json["resourceId"] = ResourceId;
        json["viewInstance"] = ViewInstance;
        json["sourceDomain"] = RawDomain;
        json["persistedSourceId"] = PersistedSourceId;
        if (BundleSourceId is null) json.Remove("bundleSourceId"); else json["bundleSourceId"] = BundleSourceId;
        if (SourceFingerprint is null) json.Remove("sourceFingerprint"); else json["sourceFingerprint"] = SourceFingerprint;
        if (SourceIndexHint is null) json.Remove("sourceIndexHint"); else json["sourceIndexHint"] = SourceIndexHint;
        if (SignalKey is null) json.Remove("signalKey"); else json["signalKey"] = SignalKey;
        if (DisplayName is null) json.Remove("displayName"); else json["displayName"] = DisplayName;
        if (Role is null) json.Remove("role"); else json["role"] = Role;
        return json;
    }
}

public sealed record WorkspaceResourceParseResult(
    IReadOnlyList<WorkspaceResourceEntry> Resources,
    IReadOnlyList<WorkspaceSessionBinding> Bindings,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Warnings)
{
    public static readonly WorkspaceResourceParseResult Empty =
        new([], [], [], []);
}

public static class WorkspaceResourceDocument
{
    private static readonly HashSet<string> KnownKinds = new(StringComparer.Ordinal)
    {
        "dbc", "odx", "a2l", "asc", "blf", "mf4", "tmtrace", "parameterSet", "benchCards",
    };

    private static readonly HashSet<string> KnownDomains = new(StringComparer.Ordinal)
    {
        "TraceLive", "TraceViewer", "Replay", "UdsOffline", "Signal", "Unknown",
    };

    public static WorkspaceResourceParseResult Parse(WorkspaceDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var errors = new List<string>();
        var warnings = new List<string>();
        var viewIds = new HashSet<string>(document.Views.Select(v => v.InstanceId), StringComparer.Ordinal);

        var resources = new List<WorkspaceResourceEntry>(document.Resources.Count);
        var resourceIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in document.Resources)
        {
            if (node is not JsonObject raw)
            {
                errors.Add("resources[] 每一项必须是对象");
                continue;
            }

            var id = ReadString(raw, "id");
            if (string.IsNullOrWhiteSpace(id))
                errors.Add("resources[].id 不能为空");
            else if (!resourceIds.Add(id))
                errors.Add($"资源 id '{id}' 重复；resources[].id 必须唯一");

            var rawKind = ReadString(raw, "kind") ?? "";
            var kind = KnownKinds.Contains(rawKind) ? ParseKind(rawKind) : WorkspaceResourceKind.Unknown;
            var path = ReadString(raw, "path") ?? "";
            var pathKind = ReadString(raw, "pathKind") ?? "relative";
            if (pathKind is not ("relative" or "absolute"))
                errors.Add($"资源 '{id}' 的 pathKind '{pathKind}' 必须是 relative|absolute");

            var fingerprint = ReadString(raw, "fingerprint");
            if (fingerprint is not null && !WorkspaceFingerprint.IsValid(fingerprint))
                errors.Add($"资源 '{id}' 的 fingerprint 非法：{fingerprint}");

            var role = ReadString(raw, "role");
            if (role is not null and not ("primary" or "secondary"))
                errors.Add($"资源 '{id}' 的 role '{role}' 必须是 primary|secondary");

            var ownerViews = ReadStringArray(raw, "ownerViews", errors, $"资源 '{id}' 的 ownerViews");
            foreach (var owner in ownerViews.Where(v => !viewIds.Contains(v)))
                errors.Add($"资源 '{id}' 的 ownerViews 引用不存在的视图 '{owner}'");

            resources.Add(new WorkspaceResourceEntry(
                id ?? "", kind, rawKind, path, pathKind, fingerprint, role, ownerViews, raw));
        }

        var bindings = new List<WorkspaceSessionBinding>(document.SessionBindings.Count);
        var bindingKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in document.SessionBindings)
        {
            if (node is not JsonObject raw)
            {
                errors.Add("sessionBindings[] 每一项必须是对象");
                continue;
            }

            var viewInstance = ReadString(raw, "viewInstance") ?? "";
            if (!viewIds.Contains(viewInstance))
                errors.Add($"binding 的 viewInstance '{viewInstance}' 不存在于 views[]");

            var resourceId = ReadString(raw, "resourceId");
            var rawDomain = ReadString(raw, "sourceDomain") ?? "";
            var domain = KnownDomains.Contains(rawDomain)
                ? Enum.Parse<WorkspaceSourceDomain>(rawDomain)
                : WorkspaceSourceDomain.Unknown;
            if (domain == WorkspaceSourceDomain.Unknown && rawDomain != "Unknown")
                warnings.Add($"未知 sourceDomain '{rawDomain}'；该绑定按 unresolved 保留原文");

            if (domain is WorkspaceSourceDomain.TraceViewer or WorkspaceSourceDomain.Replay
                or WorkspaceSourceDomain.UdsOffline)
            {
                if (string.IsNullOrWhiteSpace(resourceId))
                    errors.Add($"binding（{rawDomain}）的 resourceId 必须非空");
                else if (!resourceIds.Contains(resourceId))
                    errors.Add($"binding 的 resourceId '{resourceId}' 不存在于 resources[]");
            }
            else if (!string.IsNullOrWhiteSpace(resourceId) && !resourceIds.Contains(resourceId))
            {
                errors.Add($"binding 的 resourceId '{resourceId}' 不存在于 resources[]");
            }

            var persisted = ReadString(raw, "persistedSourceId") ?? "";
            if (!WorkspaceFingerprint.IsPersistedSourceId(persisted))
                errors.Add($"binding 的 persistedSourceId 非法：{persisted}");

            var sourceFp = ReadString(raw, "sourceFingerprint");
            if (sourceFp is not null && !WorkspaceFingerprint.IsValid(sourceFp))
                errors.Add($"binding（{persisted}）的 sourceFingerprint 非法：{sourceFp}");

            var hint = ReadNonNegativeInt(raw, "sourceIndexHint", errors, persisted);
            var role = ReadString(raw, "role");
            if (role is not null and not ("primary" or "secondary"))
                errors.Add($"binding（{persisted}）的 role '{role}' 必须是 primary|secondary");

            if (bindingKeys.Add($"{rawDomain}\u001f{persisted}") is false)
                errors.Add($"binding 重复：同域 '{rawDomain}' 的 persistedSourceId '{persisted}' 只能出现一次");

            bindings.Add(new WorkspaceSessionBinding(
                resourceId, viewInstance, domain, rawDomain, persisted,
                ReadString(raw, "bundleSourceId"), sourceFp, hint,
                ReadString(raw, "signalKey"), ReadString(raw, "displayName"), role, raw));
        }

        return new WorkspaceResourceParseResult(resources, bindings, errors, warnings);
    }

    private static WorkspaceResourceKind ParseKind(string raw) => raw switch
    {
        "dbc" => WorkspaceResourceKind.Dbc,
        "odx" => WorkspaceResourceKind.Odx,
        "a2l" => WorkspaceResourceKind.A2l,
        "asc" => WorkspaceResourceKind.Asc,
        "blf" => WorkspaceResourceKind.Blf,
        "mf4" => WorkspaceResourceKind.Mf4,
        "tmtrace" => WorkspaceResourceKind.Tmtrace,
        "parameterSet" => WorkspaceResourceKind.ParameterSet,
        "benchCards" => WorkspaceResourceKind.BenchCards,
        _ => WorkspaceResourceKind.Unknown,
    };

    private static string? ReadString(JsonObject obj, string name)
    {
        if (!obj.ContainsKey(name) || obj[name] is null) return null;
        return obj[name] is JsonValue v && v.TryGetValue<string>(out var s)
            ? s
            : throw new InvalidOperationException($"{name} 必须是字符串或 null");
    }

    private static IReadOnlyList<string> ReadStringArray(
        JsonObject obj, string name, List<string> errors, string label)
    {
        if (!obj.ContainsKey(name) || obj[name] is null) return [];
        if (obj[name] is not JsonArray array)
        {
            errors.Add($"{label} 必须是字符串数组");
            return [];
        }
        var result = new List<string>(array.Count);
        foreach (var item in array)
        {
            if (item is JsonValue v && v.TryGetValue<string>(out var s)) result.Add(s);
            else errors.Add($"{label} 的每一项必须是字符串");
        }
        return result;
    }

    private static int? ReadNonNegativeInt(
        JsonObject obj, string name, List<string> errors, string label)
    {
        if (!obj.ContainsKey(name) || obj[name] is null) return null;
        if (obj[name] is JsonValue v && v.TryGetValue<int>(out var i) && i >= 0) return i;
        errors.Add($"binding（{label}）的 sourceIndexHint 必须是非负整数或 null");
        return null;
    }
}
```

`WorkspaceFingerprint.cs`：

```csharp
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace PeakCan.Host.App.Workspace.Recovery;

public interface IWorkspaceContentHasher
{
    /// <summary>文件不存在返回 null；读取失败抛 IO 异常（调用方必须结构化上报）。</summary>
    Task<string?> ComputeAsync(string path, CancellationToken ct = default);
}

public static partial class WorkspaceFingerprint
{
    [GeneratedRegex("^sha256:[0-9a-f]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex FormatRegex();

    public static bool IsValid(string? value) => value is not null && FormatRegex().IsMatch(value);

    public static string Format(byte[] hash) => "sha256:" + Convert.ToHexString(hash).ToLowerInvariant();

    public static bool IsPersistedSourceId(string? value)
    {
        if (value is null || !value.StartsWith("src:", StringComparison.Ordinal)) return false;
        var body = value[4..];
        return Guid.TryParseExact(body, "D", out var guid)
               && string.Equals(guid.ToString("D"), body, StringComparison.Ordinal);
    }
}

public sealed class Sha256WorkspaceContentHasher : IWorkspaceContentHasher
{
    private const int ChunkSize = 64 * 1024;

    public async Task<string?> ComputeAsync(string path, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(path)) return null;
        if (!File.Exists(path)) return null;

        await using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read, ChunkSize, useAsync: true);
        using var sha = SHA256.Create();
        var hash = await sha.ComputeHashAsync(stream, ct).ConfigureAwait(false);
        return Format(hash);
    }

    public static string Format(byte[] hash) => WorkspaceFingerprint.Format(hash);
}
```

`WorkspaceDocumentValidator.Validate` 在停靠树校验成功后、返回前插入：

```csharp
var resourceParse = WorkspaceResourceDocument.Parse(document);
if (resourceParse.Errors.Count > 0)
    return Error(WorkspaceLoadError.Corrupt, resourceParse.Errors[0]);
warnings.AddRange(resourceParse.Warnings);
```

注意 `WorkspaceDocumentValidator.cs` 需加 `using PeakCan.Host.App.Workspace.Recovery;`。

- [ ] **Step 4: 运行测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceResourceDocumentTests"`
Expected: PASS（全部用例）。

- [ ] **Step 5: 回归 9a 文档校验测试**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceDocumentTests"`
Expected: PASS（9a 的空保留区/透传用例不受影响）。

- [ ] **Step 6: Commit**

```bash
git add src/PeakCan.Host.App/Workspace/Recovery/WorkspaceResourceDocument.cs \
        src/PeakCan.Host.App/Workspace/Recovery/WorkspaceFingerprint.cs \
        src/PeakCan.Host.App/Workspace/Layout/WorkspaceDocumentValidator.cs \
        tests/PeakCan.Host.App.Tests/Workspace/WorkspaceResourceDocumentTests.cs
git commit -m "feat(workspace): type resource and session-binding documents with validation"
```

---

### Task 2: 稳定源身份与会话绑定分配

**Files:**
- Modify: `src/PeakCan.Host.App/Workspace/Layout/WorkspaceSession.cs`
- Create: `src/PeakCan.Host.App/Workspace/Recovery/WorkspaceBindingAssigner.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceSourceIdentityTests.cs`

**Interfaces:**
- Consumes: Task 1 的 `WorkspaceSessionBinding`、`WorkspaceSourceDomain`、`WorkspaceFingerprint.IsPersistedSourceId`。
- Produces:
  - `WorkspaceSession.NewPersistedSourceId()` → `string`（`src:<uuid-D-lowercase>`）
  - `WorkspaceLiveSource(WorkspaceSourceDomain Domain, string ViewInstance, string RuntimeSourceId, string? BundleSourceId, string? Fingerprint, int Index, string? DisplayName, string? SignalKey, string? Path)`
  - `WorkspaceBindingAssignment(IReadOnlyList<WorkspaceSessionBinding> Bindings, IReadOnlyDictionary<string, string> RuntimeSourceIds, IReadOnlyList<string> Warnings)`（`RuntimeSourceIds` 的键是 `binding.Key`）
  - `WorkspaceBindingAssigner.Assign(IReadOnlyList<WorkspaceSessionBinding> existing, IReadOnlyList<WorkspaceLiveSource> live, Func<string> allocateId, bool preferExisting = true)`：按 `(Domain, BundleSourceId→指纹→index)` 复用 persisted id；无法复用的 live 源分配新 id；不得按 DisplayName 匹配。

- [ ] **Step 1: 写失败测试**

```csharp
using FluentAssertions;
using PeakCan.Host.App.Workspace.Layout;
using PeakCan.Host.App.Workspace.Recovery;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class WorkspaceSourceIdentityTests
{
    [Fact]
    public void NewPersistedSourceId_Is_Valid_And_Unique()
    {
        var session = new WorkspaceSession();
        var a = session.NewPersistedSourceId();
        var b = session.NewPersistedSourceId();

        WorkspaceFingerprint.IsPersistedSourceId(a).Should().BeTrue(a);
        WorkspaceFingerprint.IsPersistedSourceId(b).Should().BeTrue(b);
        a.Should().NotBe(b);
        a.Should().StartWith("src:");
        a[4..].Should().Be(a[4..].ToLowerInvariant());
    }

    [Fact]
    public void Assign_Reuses_Existing_Id_When_BundleSourceId_And_Fingerprint_Match()
    {
        var existing = new[]
        {
            new WorkspaceSessionBinding(
                "r1", "trace.viewer", WorkspaceSourceDomain.TraceViewer, "TraceViewer",
                "src:11111111-1111-1111-1111-111111111111", "bundle-1",
                "sha256:" + new string('a', 64), 0, null, "engine.asc", null, new()),
        };
        var live = new[]
        {
            new WorkspaceLiveSource(WorkspaceSourceDomain.TraceViewer, "trace.viewer",
                "runtime-new", "bundle-1", "sha256:" + new string('a', 64), 0, "renamed.asc", null, null),
        };

        var result = WorkspaceBindingAssigner.Assign(existing, live, () => "src:should-not-be-used");

        result.Bindings.Single().PersistedSourceId.Should().Be(existing[0].PersistedSourceId);
        result.RuntimeSourceIds[result.Bindings.Single().Key].Should().Be("runtime-new");
    }

    [Fact]
    public void Assign_Allocates_Only_For_Unmatched_Sources_Never_By_DisplayName()
    {
        var existing = new[]
        {
            new WorkspaceSessionBinding(
                "r1", "trace.viewer", WorkspaceSourceDomain.TraceViewer, "TraceViewer",
                "src:11111111-1111-1111-1111-111111111111", "bundle-1",
                "sha256:" + new string('a', 64), 0, null, "same-name.asc", null, new()),
        };
        var live = new[]
        {
            new WorkspaceLiveSource(WorkspaceSourceDomain.TraceViewer, "trace.viewer",
                "runtime-1", "bundle-2", "sha256:" + new string('b', 64), 1, "same-name.asc", null, null),
        };
        var allocated = "src:22222222-2222-2222-2222-222222222222";

        var result = WorkspaceBindingAssigner.Assign(existing, live, () => allocated);

        result.Bindings.Single().PersistedSourceId.Should().Be(allocated);
        result.Bindings.Single().PersistedSourceId.Should().NotBe(existing[0].PersistedSourceId,
            "DisplayName 不参与身份");
    }

    [Fact]
    public void Assign_Does_Not_Reuse_Across_Domains()
    {
        var existing = new[]
        {
            new WorkspaceSessionBinding(
                "r1", "trace.viewer", WorkspaceSourceDomain.TraceViewer, "TraceViewer",
                "src:11111111-1111-1111-1111-111111111111", "bundle-1", null, 0, null, null, null, new()),
        };
        var live = new[]
        {
            new WorkspaceLiveSource(WorkspaceSourceDomain.Replay, "replay",
                "runtime-replay", "bundle-1", null, 0, null, null, null),
        };
        var allocated = "src:33333333-3333-3333-3333-333333333333";

        var result = WorkspaceBindingAssigner.Assign(existing, live, () => allocated);

        result.Bindings.Single().PersistedSourceId.Should().Be(allocated);
    }

    [Fact]
    public void SameName_Uds_Files_Get_Distinct_Ids()
    {
        var live = new[]
        {
            new WorkspaceLiveSource(WorkspaceSourceDomain.UdsOffline, "uds.logAnalysis",
                "runtime-a", null, "sha256:" + new string('a', 64), 0, "same.asc", null,
                @"C:\a\same.asc"),
            new WorkspaceLiveSource(WorkspaceSourceDomain.UdsOffline, "uds.logAnalysis",
                "runtime-b", null, "sha256:" + new string('b', 64), 1, "same.asc", null,
                @"C:\b\same.asc"),
        };
        var ids = new Queue<string>(
        [
            "src:44444444-4444-4444-4444-444444444444",
            "src:55555555-5555-5555-5555-555555555555",
        ]);

        var result = WorkspaceBindingAssigner.Assign([], live, () => ids.Dequeue());

        result.Bindings.Should().HaveCount(2);
        result.Bindings.Select(b => b.PersistedSourceId).Should().OnlyHaveUniqueItems(
            "同名文件不是同一身份，必须按文件指纹/路径分别分配");
    }
}
```

- [ ] **Step 2: 运行确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceSourceIdentityTests"`
Expected: 编译失败（`NewPersistedSourceId` / `WorkspaceBindingAssigner` 不存在）。

- [ ] **Step 3: 实现分配器与会话方法**

`WorkspaceSession.cs` 增加：

```csharp
/// <summary>
/// 分配 workspace 稳定源身份。格式固定 `src:<uuid-D-lowercase>`；
/// 只在首次绑定某个源时调用，之后必须复用已有值（spec §4.1）。
/// </summary>
public string NewPersistedSourceId() => "src:" + Guid.NewGuid().ToString("D");
```

`WorkspaceBindingAssigner.cs`：

```csharp
using PeakCan.Host.App.Workspace.Layout;

namespace PeakCan.Host.App.Workspace.Recovery;

public sealed record WorkspaceLiveSource(
    WorkspaceSourceDomain Domain, string ViewInstance, string RuntimeSourceId,
    string? BundleSourceId, string? Fingerprint, int Index, string? DisplayName,
    string? SignalKey, string? Path);

public sealed record WorkspaceBindingAssignment(
    IReadOnlyList<WorkspaceSessionBinding> Bindings,
    IReadOnlyDictionary<string, string> RuntimeSourceIds,
    IReadOnlyList<string> Warnings);

public static class WorkspaceBindingAssigner
{
    public static WorkspaceBindingAssignment Assign(
        IReadOnlyList<WorkspaceSessionBinding> existing,
        IReadOnlyList<WorkspaceLiveSource> live,
        Func<string> allocateId,
        bool preferExisting = true)
    {
        ArgumentNullException.ThrowIfNull(existing);
        ArgumentNullException.ThrowIfNull(live);
        ArgumentNullException.ThrowIfNull(allocateId);

        var warnings = new List<string>();
        var claimed = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<WorkspaceSessionBinding>(live.Count);

        foreach (var source in live)
        {
            WorkspaceSessionBinding? match = null;
            if (preferExisting)
            {
                match = existing.FirstOrDefault(b =>
                    b.Domain == source.Domain
                    && !claimed.Contains(b.Key)
                    && Matches(b, source));
            }

            var persistedId = match?.PersistedSourceId ?? allocateId();
            claimed.Add($"binding:{DomainName(source.Domain)}:{persistedId}");

            result.Add(new WorkspaceSessionBinding(
                match?.ResourceId,
                source.ViewInstance,
                source.Domain,
                DomainName(source.Domain),
                persistedId,
                source.BundleSourceId ?? match?.BundleSourceId,
                source.Fingerprint ?? match?.SourceFingerprint,
                source.Index,
                source.SignalKey ?? match?.SignalKey,
                source.DisplayName ?? match?.DisplayName,
                match?.Role,
                match?.Raw ?? new()));
        }

        if (result.Select(b => b.Key).Distinct(StringComparer.Ordinal).Count() != result.Count)
            warnings.Add("DuplicatePersistedSourceKey");

        var runtime = result.Zip(live)
            .ToDictionary(p => p.First.Key, p => p.Second.RuntimeSourceId, StringComparer.Ordinal);
        return new WorkspaceBindingAssignment(result, runtime, warnings);
    }

    private static bool Matches(WorkspaceSessionBinding binding, WorkspaceLiveSource source)
    {
        if (!string.IsNullOrEmpty(binding.BundleSourceId)
            && string.Equals(binding.BundleSourceId, source.BundleSourceId, StringComparison.Ordinal))
            return true;

        if (!string.IsNullOrEmpty(binding.SourceFingerprint)
            && string.Equals(binding.SourceFingerprint, source.Fingerprint, StringComparison.Ordinal))
            return true;

        return binding.SourceIndexHint == source.Index
               && !string.IsNullOrEmpty(binding.SourceFingerprint)
               && string.Equals(binding.SourceFingerprint, source.Fingerprint, StringComparison.Ordinal);
    }

    private static string DomainName(WorkspaceSourceDomain domain) => domain.ToString();
}
```

> 说明：`RuntimeSourceIds` 的键是 `binding.Key`（`binding:<domain>:<persistedSourceId>`），值为该 binding 对应的运行时 source id。`WorkspaceSessionBinding.Raw` 是有参构造的最后一个参数；新建 binding 时传 `new()`。

- [ ] **Step 4: 运行测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceSourceIdentityTests"`
Expected: PASS。

- [ ] **Step 5: Commit**

```bash
git add src/PeakCan.Host.App/Workspace/Layout/WorkspaceSession.cs \
        src/PeakCan.Host.App/Workspace/Recovery/WorkspaceBindingAssigner.cs \
        tests/PeakCan.Host.App.Tests/Workspace/WorkspaceSourceIdentityTests.cs
git commit -m "feat(workspace): allocate stable persisted source identities"
```

---

### Task 3: locator 匹配矩阵

**Files:**
- Create: `src/PeakCan.Host.App/Workspace/Recovery/WorkspaceSourceLocator.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceSourceLocatorTests.cs`

**Interfaces:**
- Consumes: Task 1 的 `WorkspaceSessionBinding`。
- Produces:
  - `WorkspaceLocatorCandidate(string RuntimeSourceId, string? BundleSourceId, string? Fingerprint, int Index)`
  - `WorkspaceLocatorOutcome { Matched, Choice, Unresolved }`
  - `WorkspaceLocatorResult(WorkspaceLocatorOutcome Outcome, string? RuntimeSourceId, IReadOnlyList<string> CandidateIds)`
  - `WorkspaceSourceLocator.Locate(WorkspaceSessionBinding binding, IReadOnlyList<WorkspaceLocatorCandidate> candidates)`

- [ ] **Step 1: 写表驱动失败测试**

```csharp
using FluentAssertions;
using PeakCan.Host.App.Workspace.Recovery;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class WorkspaceSourceLocatorTests
{
    private const string Fp1 = "sha256:" + "1111111111111111111111111111111111111111111111111111111111111111";
    private const string Fp2 = "sha256:" + "2222222222222222222222222222222222222222222222222222222222222222";

    private static WorkspaceSessionBinding Binding(
        string? bundleId = "A", string? fp = null, int? index = null)
        => new("r1", "trace.viewer", WorkspaceSourceDomain.Replay, "Replay",
            "src:11111111-1111-1111-1111-111111111111", bundleId, fp, index,
            null, null, null, new());

    private static WorkspaceLocatorCandidate Candidate(
        string id, string? bundleId, string? fp, int index = 0)
        => new(id, bundleId, fp, index);

    public static TheoryData<string, WorkspaceSessionBinding, WorkspaceLocatorCandidate[],
        WorkspaceLocatorOutcome, string?> Matrix => new()
    {
        { "id-unique", Binding("A", null), [Candidate("rA", "A", null)], WorkspaceLocatorOutcome.Matched, "rA" },
        { "id-then-fp", Binding("X", Fp1), [Candidate("rA", "A", Fp1), Candidate("rB", "X", Fp1)], WorkspaceLocatorOutcome.Matched, "rB" },
        { "id-conflict-no-fallback", Binding("X", Fp1), [Candidate("rP", "X", Fp2), Candidate("rB", "B", Fp1)], WorkspaceLocatorOutcome.Choice, null },
        { "id-ambiguous-both-fp", Binding("A", Fp1), [Candidate("rA", "A", Fp1), Candidate("rC", "A", Fp1)], WorkspaceLocatorOutcome.Choice, null },
        { "fp-only-unique", Binding(null, Fp1), [Candidate("rA", "A", Fp1), Candidate("rB", "B", Fp2)], WorkspaceLocatorOutcome.Matched, "rA" },
        { "fp-only-ambiguous", Binding(null, Fp1), [Candidate("rA", "A", Fp1), Candidate("rB", "B", Fp1)], WorkspaceLocatorOutcome.Choice, null },
        { "index-hint-match", Binding(null, Fp1, 1), [Candidate("rA", "A", Fp2, 0), Candidate("rB", "B", Fp1, 1)], WorkspaceLocatorOutcome.Matched, "rB" },
        { "index-hint-fp-mismatch", Binding(null, Fp1, 1), [Candidate("rA", "A", Fp1, 0), Candidate("rB", "B", Fp2, 1)], WorkspaceLocatorOutcome.Matched, "rA" },
        { "unresolved", Binding("Z", Fp2), [Candidate("rA", "A", Fp1)], WorkspaceLocatorOutcome.Unresolved, null },
    };

    [Theory]
    [MemberData(nameof(Matrix))]
    public void Locate_Matrix(
        string because, WorkspaceSessionBinding binding, WorkspaceLocatorCandidate[] candidates,
        WorkspaceLocatorOutcome expected, string? expectedId)
    {
        var result = WorkspaceSourceLocator.Locate(binding, candidates);

        result.Outcome.Should().Be(expected, because);
        result.RuntimeSourceId.Should().Be(expectedId, because);
        if (expected == WorkspaceLocatorOutcome.Choice)
            result.CandidateIds.Should().NotBeEmpty(because);
    }
}
```

> 矩阵解读（与 spec §4.4 对齐）：`index-hint-fp-mismatch` 行中 index1 的 fp 不匹配，但 step 2 指纹唯一命中 index0 的 rA —— 期望 Matched(rA)；这正是 spec“index 仅提示”的含义。`id-conflict-no-fallback` 行：ID=X 命中 rP 但指纹冲突，另一个候选 rB 指纹相同——必须 Choice/unresolved，**不得**返回 rB。

- [ ] **Step 2: 运行确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceSourceLocatorTests"`
Expected: 编译失败（类型不存在）。

- [ ] **Step 3: 实现 locator**

```csharp
namespace PeakCan.Host.App.Workspace.Recovery;

public sealed record WorkspaceLocatorCandidate(
    string RuntimeSourceId, string? BundleSourceId, string? Fingerprint, int Index);

public enum WorkspaceLocatorOutcome { Matched, Choice, Unresolved }

public sealed record WorkspaceLocatorResult(
    WorkspaceLocatorOutcome Outcome, string? RuntimeSourceId, IReadOnlyList<string> CandidateIds);

public static class WorkspaceSourceLocator
{
    public static WorkspaceLocatorResult Locate(
        WorkspaceSessionBinding binding, IReadOnlyList<WorkspaceLocatorCandidate> candidates)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(candidates);

        if (!string.IsNullOrEmpty(binding.BundleSourceId))
        {
            var byId = candidates
                .Where(c => string.Equals(c.BundleSourceId, binding.BundleSourceId, StringComparison.Ordinal))
                .ToList();
            if (byId.Count > 0)
            {
                var compatible = byId
                    .Where(c => string.IsNullOrEmpty(binding.SourceFingerprint)
                                || string.Equals(c.Fingerprint, binding.SourceFingerprint, StringComparison.Ordinal))
                    .ToList();
                if (compatible.Count == 1)
                    return Matched(compatible[0]);
                // ID 命中但指纹冲突/多候选：一律用户选择，禁止 fallback 到指纹匹配的其它源。
                return Choice((compatible.Count > 1 ? compatible : byId).Select(c => c.RuntimeSourceId).ToList());
            }
        }

        if (!string.IsNullOrEmpty(binding.SourceFingerprint))
        {
            var byFp = candidates
                .Where(c => string.Equals(c.Fingerprint, binding.SourceFingerprint, StringComparison.Ordinal))
                .ToList();
            if (byFp.Count == 1) return Matched(byFp[0]);
            if (byFp.Count > 1) return Choice(byFp.Select(c => c.RuntimeSourceId).ToList());
        }

        if (binding.SourceIndexHint is { } hint && !string.IsNullOrEmpty(binding.SourceFingerprint))
        {
            var atIndex = candidates.FirstOrDefault(c => c.Index == hint
                && string.Equals(c.Fingerprint, binding.SourceFingerprint, StringComparison.Ordinal));
            if (atIndex is not null) return Matched(atIndex);
        }

        return new WorkspaceLocatorResult(WorkspaceLocatorOutcome.Unresolved, null, []);
    }

    private static WorkspaceLocatorResult Matched(WorkspaceLocatorCandidate candidate)
        => new(WorkspaceLocatorOutcome.Matched, candidate.RuntimeSourceId, [candidate.RuntimeSourceId]);

    private static WorkspaceLocatorResult Choice(IReadOnlyList<string> ids)
        => new(WorkspaceLocatorOutcome.Choice, null, ids);
}
```

- [ ] **Step 4: 运行测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceSourceLocatorTests"`
Expected: PASS。

- [ ] **Step 5: Commit**

```bash
git add src/PeakCan.Host.App/Workspace/Recovery/WorkspaceSourceLocator.cs \
        tests/PeakCan.Host.App.Tests/Workspace/WorkspaceSourceLocatorTests.cs
git commit -m "feat(workspace): implement deterministic source locator matrix"
```

---

### Task 4: 资源状态、恢复计划与用户决策

**Files:**
- Create: `src/PeakCan.Host.App/Workspace/Recovery/WorkspaceRestorePlanner.cs`
- Create: `src/PeakCan.Host.App/Workspace/Recovery/WorkspaceDecisionSet.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceResourcePlanTests.cs`

**Interfaces:**
- Consumes: Task 1 的 `WorkspaceResourceParseResult`/`WorkspaceResourceEntry`/`WorkspaceSessionBinding`，Task 2 的 `WorkspaceSession.NewPersistedSourceId`，Task 3 的 `WorkspaceSourceLocator`。
- Produces:
  - `WorkspaceResourceState { Ok, Missing, Changed, Unresolved, Unsupported }`
  - `WorkspaceResourceStatus(string ResourceId, WorkspaceResourceState State, string? ResolvedPath, string? ActualFingerprint, string? Detail)`
  - `WorkspaceBindingStatus(WorkspaceSessionBinding Binding, WorkspaceLocatorOutcome Outcome, string? RuntimeSourceId, IReadOnlyList<string> CandidateIds)`
  - `WorkspaceAffectedView(string ViewInstance, IReadOnlyList<string> ResourceIds, IReadOnlyList<string> BindingKeys)`
  - `WorkspaceRestorePlan(IReadOnlyList<WorkspaceResourceStatus> Resources, IReadOnlyList<WorkspaceBindingStatus> Bindings, IReadOnlyList<WorkspaceAffectedView> AffectedViews, IReadOnlyList<string> Warnings)` + `bool NeedsDecisions`
  - `WorkspaceDecisionKind { Relocate, UseNew, Skip, UseAsNew }`
  - `WorkspaceResourceDecision(string ResourceId, WorkspaceDecisionKind Kind, string? NewPath)`
  - `WorkspaceBindingDecision(string BindingKey, WorkspaceDecisionKind Kind, string? RuntimeSourceId)`
  - `WorkspaceDecisionSet(IReadOnlyList<WorkspaceResourceDecision> Resources, IReadOnlyList<WorkspaceBindingDecision> Bindings)`
  - `WorkspaceMigrationPlan(IReadOnlyList<WorkspaceBindingMigration> Bindings, IReadOnlyList<string> Warnings)`
  - `WorkspaceBindingMigration(string OldKey, WorkspaceSessionBinding Updated)`
  - `WorkspaceDecisionPlanner.Validate(plan, decisions, existingBindings, allocateId)` → `(WorkspaceMigrationPlan? Plan, IReadOnlyList<string> Errors)`

- [ ] **Step 1: 写失败测试**

```csharp
using System.IO;
using FluentAssertions;
using PeakCan.Host.App.Workspace.Recovery;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class WorkspaceResourcePlanTests : IDisposable
{
    private const string FpA = "sha256:" + "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string FpB = "sha256:" + "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string File(string name, string content = "payload")
    {
        var path = Path.Combine(_dir, name);
        System.IO.File.WriteAllText(path, content);
        return path;
    }

    private static WorkspaceResourceEntry Resource(string id, string path, string? fp, string kind = "asc")
        => new(id, kind == "asc" ? WorkspaceResourceKind.Asc : WorkspaceResourceKind.Unknown,
            kind, path, "relative", fp, null, [], new());

    private static WorkspaceSessionBinding Binding(string resourceId, string persisted, string? fp = FpA,
        WorkspaceSourceDomain domain = WorkspaceSourceDomain.TraceViewer, string? bundleId = "b1")
        => new(resourceId, "trace.viewer", domain, domain.ToString(), persisted, bundleId, fp, 0,
            null, null, null, new());

    [Fact]
    public async Task Plan_Classifies_Missing_Changed_Unresolved_Unsupported()
    {
        File("ok.asc");
        File("changed.asc", "different");
        var parse = new WorkspaceResourceParseResult(
            [
                Resource("ok", "ok.asc", FpA),
                Resource("missing", "gone.asc", FpA),
                Resource("changed", "changed.asc", FpA),
                Resource("nofp", "ok.asc", null),
                Resource("future", "future.bin", null, kind: "futureKind"),
            ], [], [], []);

        var plan = await WorkspaceRestorePlanner.PlanAsync(
            parse, Path.Combine(_dir, "ws.pcworkspace.json"),
            new Sha256WorkspaceContentHasher(),
            new Dictionary<string, IReadOnlyList<WorkspaceLocatorCandidate>>());

        plan.Resources.Single(r => r.ResourceId == "ok").State.Should().Be(WorkspaceResourceState.Ok);
        plan.Resources.Single(r => r.ResourceId == "missing").State.Should().Be(WorkspaceResourceState.Missing);
        plan.Resources.Single(r => r.ResourceId == "changed").State.Should().Be(WorkspaceResourceState.Changed);
        plan.Resources.Single(r => r.ResourceId == "nofp").State.Should().Be(WorkspaceResourceState.Unresolved);
        plan.Resources.Single(r => r.ResourceId == "future").State.Should().Be(WorkspaceResourceState.Unsupported);
    }

    [Fact]
    public async Task Plan_Does_Not_Auto_Switch_Primary_And_Builds_Impact_Edges()
    {
        File("ok.asc");
        var parse = new WorkspaceResourceParseResult(
            [Resource("r1", "ok.asc", FpA)],
            [Binding("r1", "src:11111111-1111-1111-1111-111111111111")], [], []);

        var plan = await WorkspaceRestorePlanner.PlanAsync(
            parse, Path.Combine(_dir, "ws.pcworkspace.json"), new Sha256WorkspaceContentHasher(),
            new Dictionary<string, IReadOnlyList<WorkspaceLocatorCandidate>>());

        plan.AffectedViews.Should().ContainSingle(v => v.ViewInstance == "trace.viewer");
        plan.AffectedViews.Single().ResourceIds.Should().Contain("r1");
        plan.Bindings.Single().Binding.PersistedSourceId.Should()
            .Be("src:11111111-1111-1111-1111-111111111111");
        plan.Warnings.Should().NotContain(w => w.Contains("auto", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Plan_Resolves_Relative_Path_Against_Workspace_Directory()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "nested"));
        System.IO.File.WriteAllText(Path.Combine(_dir, "nested", "x.asc"), "payload");
        var parse = new WorkspaceResourceParseResult(
            [Resource("r1", "nested/x.asc", FpA)], [], [], []);

        var plan = await WorkspaceRestorePlanner.PlanAsync(
            parse, Path.Combine(_dir, "ws.pcworkspace.json"), new Sha256WorkspaceContentHasher(),
            new Dictionary<string, IReadOnlyList<WorkspaceLocatorCandidate>>());

        plan.Resources.Single().State.Should().Be(WorkspaceResourceState.Ok);
        plan.Resources.Single().ResolvedPath.Should()
            .Be(Path.GetFullPath(Path.Combine(_dir, "nested", "x.asc")));
    }

    [Fact]
    public async Task Plan_Marks_Live_Domain_Unresolved_Without_Input()
    {
        var parse = new WorkspaceResourceParseResult(
            [], [Binding(null!, "src:11111111-1111-1111-1111-111111111111",
                domain: WorkspaceSourceDomain.TraceLive)], [], []);

        var plan = await WorkspaceRestorePlanner.PlanAsync(
            parse, Path.Combine(_dir, "ws.pcworkspace.json"), new Sha256WorkspaceContentHasher(),
            new Dictionary<string, IReadOnlyList<WorkspaceLocatorCandidate>>());

        plan.Bindings.Single().Outcome.Should().Be(WorkspaceLocatorOutcome.Unresolved);
        plan.NeedsDecisions.Should().BeTrue();
    }

    [Fact]
    public void Validate_UseAsNew_Creates_New_Identity_For_Every_Affected_Binding()
    {
        var parsed = new WorkspaceResourceParseResult(
            [Resource("r1", "ok.asc", FpA)],
            [Binding("r1", "src:11111111-1111-1111-1111-111111111111"),
             Binding("r1", "src:22222222-2222-2222-2222-222222222222")],
            [], []);
        var plan = WorkspaceRestorePlanner.Plan(parsed, _dir,
            new Dictionary<string, IReadOnlyList<WorkspaceLocatorCandidate>>());
        var decisions = new WorkspaceDecisionSet(
            [new WorkspaceResourceDecision("r1", WorkspaceDecisionKind.UseAsNew, null)], []);

        var allocated = 0;
        var (migration, errors) = WorkspaceDecisionPlanner.Validate(
            plan, decisions, parsed.Bindings, () => $"src:33333333-3333-3333-3333-{++allocated:D12}");

        errors.Should().BeEmpty();
        migration!.Bindings.Should().HaveCount(2);
        migration.Bindings.Select(b => b.Updated.PersistedSourceId).Should().OnlyHaveUniqueItems();
        migration.Bindings.Should().OnlyContain(b =>
            b.Updated.PersistedSourceId != "src:11111111-1111-1111-1111-111111111111"
            && b.Updated.PersistedSourceId != "src:22222222-2222-2222-2222-222222222222");
    }

    [Fact]
    public void Validate_UseAsNew_Fails_Atomically_When_A_Binding_Is_Missing()
    {
        var parsed = new WorkspaceResourceParseResult(
            [Resource("r1", "ok.asc", FpA)],
            [Binding("r1", "src:11111111-1111-1111-1111-111111111111")],
            [], []);
        var plan = WorkspaceRestorePlanner.Plan(parsed, _dir,
            new Dictionary<string, IReadOnlyList<WorkspaceLocatorCandidate>>());
        var decisions = new WorkspaceDecisionSet(
            [new WorkspaceResourceDecision("r1", WorkspaceDecisionKind.UseAsNew, null),
             new WorkspaceResourceDecision("ghost", WorkspaceDecisionKind.UseAsNew, null)], []);

        var (migration, errors) = WorkspaceDecisionPlanner.Validate(
            plan, decisions, parsed.Bindings, () => throw new InvalidOperationException("must not allocate"));

        migration.Should().BeNull();
        errors.Should().NotBeEmpty();
    }

    [Fact]
    public void Validate_Relocate_And_UseNew_Do_Not_Change_Identity()
    {
        var parsed = new WorkspaceResourceParseResult(
            [Resource("r1", "ok.asc", FpA)],
            [Binding("r1", "src:11111111-1111-1111-1111-111111111111")], [], []);
        var plan = WorkspaceRestorePlanner.Plan(parsed, _dir,
            new Dictionary<string, IReadOnlyList<WorkspaceLocatorCandidate>>());
        var decisions = new WorkspaceDecisionSet(
            [new WorkspaceResourceDecision("r1", WorkspaceDecisionKind.Relocate, "new.asc")], []);

        var (migration, errors) = WorkspaceDecisionPlanner.Validate(
            plan, decisions, parsed.Bindings, () => "src:must-not-allocate");

        errors.Should().BeEmpty();
        migration!.Bindings.Should().BeEmpty("Relocate 只更新 locator，persistedSourceId 不变");
    }
}
```

> 说明：`WorkspaceRestorePlanner.Plan`（同步重载）供已知哈希/纯内存场景使用；`PlanAsync` 内部先哈希再调用它。

- [ ] **Step 2: 运行确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceResourcePlanTests"`
Expected: 编译失败（类型不存在）。

- [ ] **Step 3: 实现 `WorkspaceRestorePlanner`**

```csharp
using System.IO;
using PeakCan.Host.App.Workspace.Layout;

namespace PeakCan.Host.App.Workspace.Recovery;

public enum WorkspaceResourceState { Ok, Missing, Changed, Unresolved, Unsupported }

public sealed record WorkspaceResourceStatus(
    string ResourceId, WorkspaceResourceState State, string? ResolvedPath,
    string? ActualFingerprint, string? Detail);

public sealed record WorkspaceBindingStatus(
    WorkspaceSessionBinding Binding, WorkspaceLocatorOutcome Outcome,
    string? RuntimeSourceId, IReadOnlyList<string> CandidateIds);

public sealed record WorkspaceAffectedView(
    string ViewInstance, IReadOnlyList<string> ResourceIds, IReadOnlyList<string> BindingKeys);

public sealed record WorkspaceRestorePlan(
    IReadOnlyList<WorkspaceResourceStatus> Resources,
    IReadOnlyList<WorkspaceBindingStatus> Bindings,
    IReadOnlyList<WorkspaceAffectedView> AffectedViews,
    IReadOnlyList<string> Warnings)
{
    public bool NeedsDecisions =>
        Resources.Any(r => r.State is WorkspaceResourceState.Missing or WorkspaceResourceState.Changed
                              or WorkspaceResourceState.Unresolved)
        || Bindings.Any(b => b.Outcome != WorkspaceLocatorOutcome.Matched);
}

public static class WorkspaceRestorePlanner
{
    public static async Task<WorkspaceRestorePlan> PlanAsync(
        WorkspaceResourceParseResult parsed, string workspacePath,
        IWorkspaceContentHasher hasher,
        IReadOnlyDictionary<string, IReadOnlyList<WorkspaceLocatorCandidate>> candidatesByBindingKey,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(parsed);
        ArgumentNullException.ThrowIfNull(hasher);

        var workspaceDir = Path.GetDirectoryName(Path.GetFullPath(workspacePath)) ?? ".";
        var statuses = new Dictionary<string, WorkspaceResourceStatus>(StringComparer.Ordinal);
        var warnings = new List<string>(parsed.Warnings);

        foreach (var resource in parsed.Resources)
        {
            ct.ThrowIfCancellationRequested();
            if (resource.Kind == WorkspaceResourceKind.Unknown)
            {
                statuses[resource.Id] = new(resource.Id, WorkspaceResourceState.Unsupported,
                    null, null, "unknown kind");
                continue;
            }

            if (string.IsNullOrWhiteSpace(resource.Path))
            {
                statuses[resource.Id] = new(resource.Id, WorkspaceResourceState.Unresolved,
                    null, null, "path missing");
                warnings.Add($"ResourcePathMissing:{resource.Id}");
                continue;
            }

            var resolved = resource.PathKind == "absolute"
                ? resource.Path
                : Path.GetFullPath(Path.Combine(workspaceDir, resource.Path));

            if (!File.Exists(resolved))
            {
                statuses[resource.Id] = new(resource.Id, WorkspaceResourceState.Missing,
                    resolved, null, "file not found");
                continue;
            }

            if (resource.Fingerprint is null)
            {
                statuses[resource.Id] = new(resource.Id, WorkspaceResourceState.Unresolved,
                    resolved, null, "fingerprint missing");
                continue;
            }

            string? actual = null;
            try { actual = await hasher.ComputeAsync(resolved, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                statuses[resource.Id] = new(resource.Id, WorkspaceResourceState.Missing,
                    resolved, null, ex.Message);
                continue;
            }

            if (actual is null)
            {
                statuses[resource.Id] = new(resource.Id, WorkspaceResourceState.Missing,
                    resolved, null, "unreadable");
                continue;
            }

            statuses[resource.Id] = string.Equals(actual, resource.Fingerprint, StringComparison.Ordinal)
                ? new(resource.Id, WorkspaceResourceState.Ok, resolved, actual, null)
                : new(resource.Id, WorkspaceResourceState.Changed, resolved, actual, "content changed");
        }

        var bindingStatuses = new List<WorkspaceBindingStatus>(parsed.Bindings.Count);
        foreach (var binding in parsed.Bindings)
        {
            ct.ThrowIfCancellationRequested();
            if (binding.Domain == WorkspaceSourceDomain.TraceLive)
            {
                bindingStatuses.Add(new(binding, WorkspaceLocatorOutcome.Unresolved, null, []));
                warnings.Add($"LiveSourceHasNoReplayInput:{binding.PersistedSourceId}");
                continue;
            }

            var candidates = candidatesByBindingKey.TryGetValue(binding.Key, out var list)
                ? list : [];
            var located = WorkspaceSourceLocator.Locate(binding, candidates);
            bindingStatuses.Add(new(binding, located.Outcome, located.RuntimeSourceId, located.CandidateIds));
        }

        var affected = parsed.Bindings
            .GroupBy(b => b.ViewInstance, StringComparer.Ordinal)
            .Select(g => new WorkspaceAffectedView(
                g.Key,
                g.Where(b => b.ResourceId is not null).Select(b => b.ResourceId!).Distinct(StringComparer.Ordinal).ToList(),
                g.Select(b => b.Key).ToList()))
            .ToList();

        return new WorkspaceRestorePlan(statuses.Values.ToList(), bindingStatuses, affected, warnings);
    }

    /// <summary>同步重载：调用方已拿到实际指纹（测试/内存场景）。</summary>
    public static WorkspaceRestorePlan Plan(
        WorkspaceResourceParseResult parsed, string workspaceDir,
        IReadOnlyDictionary<string, IReadOnlyList<WorkspaceLocatorCandidate>> candidatesByBindingKey)
    {
        var statuses = parsed.Resources.Select(r => r.Kind == WorkspaceResourceKind.Unknown
            ? new WorkspaceResourceStatus(r.Id, WorkspaceResourceState.Unsupported, null, null, "unknown kind")
            : new WorkspaceResourceStatus(r.Id, r.Fingerprint is null
                ? WorkspaceResourceState.Unresolved
                : WorkspaceResourceState.Ok,
                null, null, null)).ToList();

        var bindings = parsed.Bindings.Select(b =>
        {
            var candidates = candidatesByBindingKey.TryGetValue(b.Key, out var list) ? list : [];
            var located = b.Domain == WorkspaceSourceDomain.TraceLive
                ? new WorkspaceLocatorResult(WorkspaceLocatorOutcome.Unresolved, null, [])
                : WorkspaceSourceLocator.Locate(b, candidates);
            return new WorkspaceBindingStatus(b, located.Outcome, located.RuntimeSourceId, located.CandidateIds);
        }).ToList();

        return new WorkspaceRestorePlan(statuses, bindings, [], parsed.Warnings.ToList());
    }
}
```

- [ ] **Step 4: 实现决策计划**

```csharp
namespace PeakCan.Host.App.Workspace.Recovery;

public enum WorkspaceDecisionKind { Relocate, UseNew, Skip, UseAsNew }

public sealed record WorkspaceResourceDecision(
    string ResourceId, WorkspaceDecisionKind Kind, string? NewPath);

public sealed record WorkspaceBindingDecision(
    string BindingKey, WorkspaceDecisionKind Kind, string? RuntimeSourceId);

public sealed record WorkspaceDecisionSet(
    IReadOnlyList<WorkspaceResourceDecision> Resources,
    IReadOnlyList<WorkspaceBindingDecision> Bindings)
{
    public static readonly WorkspaceDecisionSet Empty = new([], []);
}

public sealed record WorkspaceBindingMigration(string OldKey, WorkspaceSessionBinding Updated);

public sealed record WorkspaceMigrationPlan(
    IReadOnlyList<WorkspaceBindingMigration> Bindings, IReadOnlyList<string> Warnings);

public static class WorkspaceDecisionPlanner
{
    /// <summary>
    /// 校验决策并生成迁移计划。UseAsNew 是 all-or-nothing：只要有一个决策指向
    /// 不存在的资源/绑定，整个计划失败，不得部分应用（spec §5.2）。
    /// </summary>
    public static (WorkspaceMigrationPlan? Plan, IReadOnlyList<string> Errors) Validate(
        WorkspaceRestorePlan plan, WorkspaceDecisionSet decisions,
        IReadOnlyList<WorkspaceSessionBinding> existingBindings, Func<string> allocateId)
    {
        var errors = new List<string>();
        var byResource = plan.Resources.ToDictionary(r => r.ResourceId, StringComparer.Ordinal);
        var bindingsByKey = existingBindings.ToDictionary(b => b.Key, StringComparer.Ordinal);

        var useAsNew = new HashSet<string>(StringComparer.Ordinal);
        foreach (var decision in decisions.Resources)
        {
            if (!byResource.ContainsKey(decision.ResourceId))
            {
                errors.Add($"decision references unknown resource '{decision.ResourceId}'");
                continue;
            }
            switch (decision.Kind)
            {
                case WorkspaceDecisionKind.Relocate:
                case WorkspaceDecisionKind.UseNew:
                    if (string.IsNullOrWhiteSpace(decision.NewPath))
                        errors.Add($"resource '{decision.ResourceId}' requires NewPath");
                    break;
                case WorkspaceDecisionKind.UseAsNew:
                    useAsNew.Add(decision.ResourceId);
                    break;
                case WorkspaceDecisionKind.Skip:
                    break;
            }
        }

        foreach (var decision in decisions.Bindings)
        {
            if (!bindingsByKey.ContainsKey(decision.BindingKey))
                errors.Add($"decision references unknown binding '{decision.BindingKey}'");
        }

        if (errors.Count > 0) return (null, errors);

        var migrations = new List<WorkspaceBindingMigration>();
        foreach (var binding in existingBindings)
        {
            if (binding.ResourceId is null || !useAsNew.Contains(binding.ResourceId))
                continue;

            migrations.Add(new WorkspaceBindingMigration(binding.Key, binding with
            {
                PersistedSourceId = allocateId(),
                Raw = new(),
            }));
        }

        // UseAsNew 必须覆盖该资源的全部 binding；上面的循环按资源收集，
        // 这里复核没有漏项（防止绑定表在决策后变化）。
        foreach (var resourceId in useAsNew)
        {
            if (!existingBindings.Any(b => b.ResourceId == resourceId))
                errors.Add($"resource '{resourceId}' has no binding to migrate");
        }

        if (errors.Count > 0) return (null, errors);
        return (new WorkspaceMigrationPlan(migrations, []), []);
    }
}
```

- [ ] **Step 5: 运行测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceResourcePlanTests"`
Expected: PASS。

- [ ] **Step 6: Commit**

```bash
git add src/PeakCan.Host.App/Workspace/Recovery/WorkspaceRestorePlanner.cs \
        src/PeakCan.Host.App/Workspace/Recovery/WorkspaceDecisionSet.cs \
        tests/PeakCan.Host.App.Tests/Workspace/WorkspaceResourcePlanTests.cs
git commit -m "feat(workspace): plan resource status, impact edges and decisions"
```

---

### Task 5: Trace bundle 内部引用迁移

**Files:**
- Create: `src/PeakCan.Host.App/Workspace/Recovery/TraceBundleReferenceMigration.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/TraceBundleReferenceMigrationTests.cs`

**Interfaces:**
- Consumes: `TraceSessionBundleDto`（`Services/Trace/TraceSessionBundle.cs`）、`WatchedSignalRow.SignalKey` 格式 `{idHex}.{signalName}[.{sourceId}]`、`TraceChartSeries.BuildEffectiveKey`。
- Produces:
  - `TraceBundleReferenceMigrationResult(string? MasterSourceId, IReadOnlyList<BundleWatchedSignalDto> WatchedSignals, IReadOnlyList<BundleGroupDto> Groups, IReadOnlyList<string> Warnings)`
  - `TraceBundleReferenceMigration.Migrate(TraceSessionBundleDto dto, IReadOnlyDictionary<string, string> bundleToRuntime)`

- [ ] **Step 1: 写失败测试**

```csharp
using FluentAssertions;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.Workspace.Recovery;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class TraceBundleReferenceMigrationTests
{
    [Fact]
    public void Migrates_Master_Watch_And_Group_Keys_By_SourceId_Map()
    {
        var dto = new TraceSessionBundleDto
        {
            Playback = new BundlePlaybackDto { MasterSourceId = "bundle-master" },
            WatchedSignals =
            [
                new BundleWatchedSignalDto { CanIdHex = "0x100", SignalName = "RPM", SourceId = "bundle-master" },
                new BundleWatchedSignalDto { CanIdHex = "0x101", SignalName = "Temp", SourceId = "bundle-other" },
                new BundleWatchedSignalDto { CanIdHex = "0x102", SignalName = "All", SourceId = null },
            ],
            Groups =
            [
                new BundleGroupDto
                {
                    Id = "g1",
                    SignalKeys = ["0x100.RPM.bundle-master", "0x101.Temp.bundle-other", "0x102.All"],
                },
            ],
        };
        var map = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["bundle-master"] = "runtime-master",
            ["bundle-other"] = "runtime-other",
        };

        var result = TraceBundleReferenceMigration.Migrate(dto, map);

        result.MasterSourceId.Should().Be("runtime-master");
        result.WatchedSignals[0].SourceId.Should().Be("runtime-master");
        result.WatchedSignals[1].SourceId.Should().Be("runtime-other");
        result.WatchedSignals[2].SourceId.Should().BeNull("无 SourceId 的行表示跨源，不得臆造");
        result.Groups.Single().SignalKeys.Should().Equal(
            "0x100.RPM.runtime-master", "0x101.Temp.runtime-other", "0x102.All");
        result.Warnings.Should().BeEmpty();
    }

    [Fact]
    public void Does_Not_Fall_Back_To_DisplayName_And_Warns_On_Missing_Map()
    {
        var dto = new TraceSessionBundleDto
        {
            Playback = new BundlePlaybackDto { MasterSourceId = "gone" },
            WatchedSignals =
            [
                new BundleWatchedSignalDto
                {
                    CanIdHex = "0x100", SignalName = "RPM", SourceId = "gone",
                    Alias = "same-name",
                },
            ],
            Groups = [new BundleGroupDto { Id = "g1", SignalKeys = ["0x100.RPM.gone"] }],
        };

        var result = TraceBundleReferenceMigration.Migrate(
            dto, new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["other"] = "runtime-other",
            });

        result.MasterSourceId.Should().BeNull("映射缺失不得猜");
        result.WatchedSignals.Single().SourceId.Should().Be("gone", "原文保留以便下次重试");
        result.Groups.Single().SignalKeys.Should().Equal("0x100.RPM.gone");
        result.Warnings.Should().Contain("BundleSourceIdNotMigrated:gone");
    }

    [Fact]
    public void Builds_Series_Keys_Without_Stale_Runtime_Id()
    {
        var dto = new TraceSessionBundleDto
        {
            WatchedSignals =
            [
                new BundleWatchedSignalDto
                {
                    CanIdHex = "0x100", MessageName = "EngineData", SignalName = "RPM",
                    SourceId = "bundle-master",
                },
            ],
        };
        var result = TraceBundleReferenceMigration.Migrate(
            dto, new Dictionary<string, string>(StringComparer.Ordinal) { ["bundle-master"] = "runtime-master" });

        var row = result.WatchedSignals.Single();
        var signalKey = $"{row.CanIdHex}.{row.SignalName}.{row.SourceId}";
        var effective = PeakCan.Host.App.ViewModels.TraceChartSeries.BuildEffectiveKey(
            row.SourceId!, row.MessageName, signalKey);
        effective.Should().Be("runtime-master.EngineData|0x100.RPM.runtime-master");
        effective.Should().NotContain("bundle-master");
    }
}
```

- [ ] **Step 2: 运行确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TraceBundleReferenceMigrationTests"`
Expected: 编译失败（类型不存在）。

- [ ] **Step 3: 实现迁移纯函数**

```csharp
using PeakCan.Host.App.Services.Trace;

namespace PeakCan.Host.App.Workspace.Recovery;

public sealed record TraceBundleReferenceMigrationResult(
    string? MasterSourceId,
    IReadOnlyList<BundleWatchedSignalDto> WatchedSignals,
    IReadOnlyList<BundleGroupDto> Groups,
    IReadOnlyList<string> Warnings);

/// <summary>
/// 把 bundle 内部 id 重写为运行时 id（spec §7）。只按 source id 映射；
/// DisplayName 永远不参与，映射缺失时保留原文并告警，便于下次恢复重试。
/// </summary>
public static class TraceBundleReferenceMigration
{
    public static TraceBundleReferenceMigrationResult Migrate(
        TraceSessionBundleDto dto, IReadOnlyDictionary<string, string> bundleToRuntime)
    {
        ArgumentNullException.ThrowIfNull(dto);
        ArgumentNullException.ThrowIfNull(bundleToRuntime);
        var warnings = new List<string>();

        string? MigrateId(string? id, bool nullWhenMissing)
        {
            if (string.IsNullOrEmpty(id)) return null;
            if (bundleToRuntime.TryGetValue(id, out var runtime)) return runtime;
            warnings.Add($"BundleSourceIdNotMigrated:{id}");
            return nullWhenMissing ? null : id;
        }

        var watched = new List<BundleWatchedSignalDto>(dto.WatchedSignals.Count);
        foreach (var row in dto.WatchedSignals)
        {
            watched.Add(new BundleWatchedSignalDto
            {
                CanIdHex = row.CanIdHex,
                MessageName = row.MessageName,
                SignalName = row.SignalName,
                Unit = row.Unit,
                SourceId = row.SourceId is null ? null : MigrateId(row.SourceId, nullWhenMissing: false),
                Alias = row.Alias,
            });
        }

        var groups = new List<BundleGroupDto>(dto.Groups.Count);
        foreach (var group in dto.Groups)
        {
            var keys = group.SignalKeys.Select(key => MigrateSignalKey(key, bundleToRuntime)).ToList();
            groups.Add(new BundleGroupDto
            {
                Id = group.Id, Name = group.Name, Notes = group.Notes, SignalKeys = keys,
            });
        }

        var master = string.IsNullOrEmpty(dto.Playback?.MasterSourceId)
            ? null
            : MigrateId(dto.Playback.MasterSourceId, nullWhenMissing: true);

        return new TraceBundleReferenceMigrationResult(master, watched, groups, warnings);
    }

    private static string MigrateSignalKey(
        string key, IReadOnlyDictionary<string, string> bundleToRuntime)
    {
        foreach (var (oldId, runtimeId) in bundleToRuntime)
        {
            var suffix = "." + oldId;
            if (key.EndsWith(suffix, StringComparison.Ordinal))
                return key[..^suffix.Length] + "." + runtimeId;
        }
        return key;
    }
}
```

> 注意：`BundleGroupDto.SignalKeys` 是 `List<string>`，构造时可直接赋 `List<string>`。迁移只改后缀完整匹配的旧 id；不解析、不猜测。

- [ ] **Step 4: 运行测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TraceBundleReferenceMigrationTests"`
Expected: PASS。

- [ ] **Step 5: Commit**

```bash
git add src/PeakCan.Host.App/Workspace/Recovery/TraceBundleReferenceMigration.cs \
        tests/PeakCan.Host.App.Tests/Workspace/TraceBundleReferenceMigrationTests.cs
git commit -m "feat(workspace): migrate trace bundle internal source references"
```

---

### Task 6: Trace/Replay staging 与零加载提交

**Files:**
- Modify: `src/PeakCan.Host.App/Services/Trace/ITraceSessionRegistry.cs`
- Modify: `src/PeakCan.Host.App/Services/Trace/TraceSessionRegistry.cs`
- Modify: `src/PeakCan.Host.App/Services/Trace/ITraceSessionService.cs`
- Modify: `src/PeakCan.Host.App/Services/Trace/TraceSessionService.cs`
- Modify: `src/PeakCan.Host.App/Services/DbcService.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/ReplayViewModel.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/ReplayViewModel.PlaybackEvents.partial.cs`
- Create: `src/PeakCan.Host.App/Workspace/Recovery/WorkspaceRecoveryHost.cs`
- Create: `src/PeakCan.Host.App/Workspace/Recovery/WorkspaceStagedSession.cs`
- Modify: `src/PeakCan.Host.App/Composition/AppHostBuilder/ViewModelsBatch2Flow.cs`（DI 装配）
- Modify: `src/PeakCan.Host.App/Composition/AppHostBuilder/AppServicesFlow.cs`（Replay staging 工厂）
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceStagingTests.cs`

**Interfaces:**
- Produces:
  - `ITraceSessionRegistry.CreateStagingRegistry()` → `ITraceSessionRegistry`（隔离实例）
  - `ITraceSessionRegistry.ReplaceAll(IReadOnlyList<(ITraceViewerService Service, TraceSource Meta)> entries)` → `IReadOnlyList<ITraceViewerService>`（旧 service，调用方 Dispose）
  - `ITraceSessionRegistry.DetachAll()` → `IReadOnlyList<(ITraceViewerService Service, TraceSource Meta)>`
  - `ITraceSessionRegistry.DisposeAllSources()`
  - `ITraceSessionService.Sources` → `IReadOnlyList<TraceSource>`
  - `ITraceSessionService.StageSessionAsync(string path, CancellationToken)` → `Task<TraceSessionStaging>`
  - `ITraceSessionService.CommitStaged(TraceSessionStaging)` / `DiscardStaged(TraceSessionStaging)`
  - `DbcService.CreateStagingClone()`（internal）、`DbcService.AdoptForWorkspace(DbcDocument?)`（internal）
  - `ReplayViewModel.StageReplayAsync(string path, CancellationToken)` / `CommitStaged(ReplayStaging)` / `DiscardStaged(ReplayStaging)`（internal）
  - `IWorkspaceRecoveryHost` + `WorkspaceRecoveryHost`（生产实现）
  - `WorkspaceStagedSession`（实现 `IDisposable`，`Warnings`、`Bindings`）

- [ ] **Step 1: 写失败测试**

```csharp
using System.IO;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.Workspace.Recovery;
using ScottPlot;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class WorkspaceStagingTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string Asc(string name)
    {
        var source = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Can", "Logging.asc");
        var target = Path.Combine(_dir, name);
        File.Copy(source, target, overwrite: true);
        return target;
    }

    private (TraceSessionService Service, TraceSessionLibrary Library, string BundlePath) MakeService()
    {
        var bundlePath = Path.Combine(_dir, $"bundle-{Guid.NewGuid():N}.tmtrace");
        var library = new TraceSessionLibrary(bundlePath, NullLogger<TraceSessionLibrary>.Instance);
        var liveRegistry = new TraceSessionRegistry(
            Substitute.For<ITracePalette>(), NullLoggerFactory.Instance);
        var dbc = new DbcService(NullLogger<DbcService>.Instance);
        var service = new TraceSessionService(
            liveRegistry, library, dbc,
            Substitute.For<PeakCan.Host.Core.Services.IAscLocator>(),
            Substitute.For<PeakCan.Host.Core.Services.IAscContentHasher>(),
            new TraceSessionSnapshotBuilder(
                Substitute.For<PeakCan.Host.Core.Services.IAscContentHasher>()),
            NullLogger<TraceSessionService>.Instance);
        return (service, library, bundlePath);
    }

    private static TraceSessionBundleDto Bundle(string sourcePath, string bundleSourceId = "bundle-A")
        => new()
        {
            Sources =
            [
                new BundleSourceDto
                {
                    SourceId = bundleSourceId, Path = sourcePath, DisplayName = "Logging",
                },
            ],
            Playback = new BundlePlaybackDto { MasterSourceId = bundleSourceId },
            WatchedSignals =
            [
                new BundleWatchedSignalDto
                {
                    CanIdHex = "0x100", SignalName = "Sig", SourceId = bundleSourceId,
                },
            ],
            Groups =
            [
                new BundleGroupDto { Id = "g1", SignalKeys = { $"0x100.Sig.{bundleSourceId}" } },
            ],
        };

    [Fact]
    public async Task Staging_And_Commit_Migrate_Ids_And_Keep_Live_Untouched_Until_Commit()
    {
        var asc = Asc("a.asc");
        var (service, library, bundlePath) = MakeService();
        library.Save(Bundle(asc), bundlePath);

        var staging = await service.StageSessionAsync(bundlePath);

        service.Sources.Should().BeEmpty("staging 期间 live 会话不变");
        staging.MigratedMasterSourceId.Should().NotBeNull();
        staging.WatchedSignals.Single().SourceId.Should().Be(staging.MigratedMasterSourceId);
        staging.SignalGroups.Single().SignalKeys.Single().Should()
            .EndWith("." + staging.MigratedMasterSourceId);

        service.CommitStaged(staging);

        service.Sources.Should().ContainSingle();
        service.MasterSourceId.Should().Be(staging.MigratedMasterSourceId);
        service.WatchedSignals.Single().SourceId.Should().Be(staging.MigratedMasterSourceId);
    }

    [Fact]
    public async Task Commit_Stage_Performs_Zero_Load_Calls()
    {
        var asc = Asc("a.asc");
        var (service, library, bundlePath) = MakeService();
        library.Save(Bundle(asc), bundlePath);

        var spy = new SpyRegistry(new TraceSessionRegistry(
            Substitute.For<ITracePalette>(), NullLoggerFactory.Instance));
        service.StagingRegistryFactory = () => spy;

        var staging = await service.StageSessionAsync(bundlePath);
        spy.LoadCount.Should().BeGreaterThan(0, "staging 阶段必须真实加载，证明 spy 有效");

        spy.ResetCounts();
        service.CommitStaged(staging);

        spy.LoadCount.Should().Be(0);
        spy.UnloadCount.Should().Be(0);
    }

    private sealed class SpyRegistry(ITraceSessionRegistry inner) : ITraceSessionRegistry
    {
        public int LoadCount { get; private set; }
        public int UnloadCount { get; private set; }
        public void ResetCounts() { LoadCount = 0; UnloadCount = 0; }

        public IReadOnlyList<TraceSource> Sources => inner.Sources;
        public event Action? SourcesChanged { add => inner.SourcesChanged += value; remove => inner.SourcesChanged -= value; }
        public async Task<TraceSource> LoadAsync(string path, CancellationToken ct = default)
        { LoadCount++; return await inner.LoadAsync(path, ct); }
        public async Task UnloadAsync(string sourceId) { UnloadCount++; await inner.UnloadAsync(sourceId); }
        public IReadOnlyList<PeakCan.Host.Core.Replay.ReplayFrame> GetFrames(string sourceId) => inner.GetFrames(sourceId);
        public ITraceViewerService? GetService(string sourceId) => inner.GetService(sourceId);
        public ITraceSessionRegistry CreateStagingRegistry() => inner.CreateStagingRegistry();
        public IReadOnlyList<ITraceViewerService> ReplaceAll(
            IReadOnlyList<(ITraceViewerService Service, TraceSource Meta)> entries) => inner.ReplaceAll(entries);
        public IReadOnlyList<(ITraceViewerService Service, TraceSource Meta)> DetachAll() => inner.DetachAll();
        public void DisposeAllSources() => inner.DisposeAllSources();
    }

    [Fact]
    public async Task StagingLoadFailure_LeavesCurrentSessionUnchanged()
    {
        var asc = Asc("a.asc");
        var missing = Path.Combine(_dir, "gone.asc");
        var (service, library, bundlePath) = MakeService();
        var dto = Bundle(asc);
        dto.Sources.Add(new BundleSourceDto { SourceId = "bundle-B", Path = missing });
        dto.WatchedSignals.Add(new BundleWatchedSignalDto
        { CanIdHex = "0x101", SignalName = "Other", SourceId = "bundle-B" });
        library.Save(dto, bundlePath);

        // 不抛：staging 把缺失源记入 MissingPaths，不假装成功。
        var staging = await service.StageSessionAsync(bundlePath);

        staging.MissingPaths.Should().Contain(missing);
        service.Sources.Should().BeEmpty();
    }

    [Fact]
    public void Staging_Registry_Is_Not_Singleton()
    {
        var live = new TraceSessionRegistry(Substitute.For<ITracePalette>(), NullLoggerFactory.Instance);
        var a = live.CreateStagingRegistry();
        var b = live.CreateStagingRegistry();

        a.Should().NotBeSameAs(b);
        a.Should().NotBeSameAs(live);
        b.Should().NotBeSameAs(live);
    }
}
```

- [ ] **Step 2: 运行确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceStagingTests"`
Expected: 编译失败（staging API 不存在）。

- [ ] **Step 3: 扩展 registry 接口与实现**

`ITraceSessionRegistry.cs` 增加：

```csharp
/// <summary>
/// Create an isolated registry for staged loading. Never returns the live registry;
/// the caller owns disposal of the returned instance's sources.
/// </summary>
ITraceSessionRegistry CreateStagingRegistry();

/// <summary>
/// Atomically replace the live source set. Returns the old services; the caller
/// must dispose them after the swap. Must not perform any load/unload.
/// </summary>
IReadOnlyList<ITraceViewerService> ReplaceAll(
    IReadOnlyList<(ITraceViewerService Service, TraceSource Meta)> entries);

/// <summary>Detach all entries without disposing them (staging commit path).</summary>
IReadOnlyList<(ITraceViewerService Service, TraceSource Meta)> DetachAll();

/// <summary>Dispose every source still held by this registry (staging discard path).</summary>
void DisposeAllSources();
```

`TraceSessionRegistry.cs` 实现：

```csharp
public ITraceSessionRegistry CreateStagingRegistry()
    => new TraceSessionRegistry(_palette, _loggerFactory, _options, _secOcVerdicts);

public IReadOnlyList<ITraceViewerService> ReplaceAll(
    IReadOnlyList<(ITraceViewerService Service, TraceSource Meta)> entries)
{
    var old = _sources.Values.Select(e => e.Service).ToList();
    _sources.Clear();
    foreach (var (service, meta) in entries)
        _sources[meta.SourceId] = new Entry(service, meta);
    SourcesChanged?.Invoke();
    return old;
}

public IReadOnlyList<(ITraceViewerService Service, TraceSource Meta)> DetachAll()
{
    var entries = _sources.Values.Select(e => (e.Service, e.Meta)).ToList();
    _sources.Clear();
    return entries;
}

public void DisposeAllSources()
{
    foreach (var entry in _sources.Values)
        (entry.Service as IDisposable)?.Dispose();
    _sources.Clear();
}
```

- [ ] **Step 4: DbcService staging 接缝**

`DbcService.cs` 增加：

```csharp
/// <summary>Isolated clone for staged loading; shares options/logger only, not Current.</summary>
internal DbcService CreateStagingClone() => new(_logger, _options);

/// <summary>Commit a staged document without loading. Fires DbcLoaded for UI refresh.</summary>
internal void AdoptForWorkspace(DbcDocument? document)
{
    Current = document;
    if (document is not null) DbcLoaded?.Invoke(document);
}
```

- [ ] **Step 5: TraceSessionService staging API**

`ITraceSessionService` 增加：

```csharp
IReadOnlyList<TraceSource> Sources { get; }
Task<TraceSessionStaging> StageSessionAsync(string path, CancellationToken ct = default);
void CommitStaged(TraceSessionStaging staging);
void DiscardStaged(TraceSessionStaging staging);
```

`TraceSessionStaging`（新文件或同文件底部）：

```csharp
/// <summary>
/// 一次 staged Trace 会话。持有独立 registry/DBC 与迁移后的会话集合；
/// Commit 前不得触碰 live 会话。Dispose 只释放尚未 detach 的源。
/// </summary>
public sealed class TraceSessionStaging : IDisposable
{
    internal ITraceSessionRegistry Registry { get; init; } = null!;
    internal DbcService Dbc { get; init; } = null!;
    internal List<string> MissingPaths { get; } = [];
    internal List<string> Warnings { get; } = [];
    internal Dictionary<string, string> BundleToRuntimeSourceIds { get; } = new(StringComparer.Ordinal);
    internal string? MigratedMasterSourceId { get; set; }
    internal List<WatchedSignalRow> WatchedSignals { get; init; } = [];
    internal List<WatchedSignalGroup> SignalGroups { get; init; } = [];
    internal List<XcpWatchRow> XcpWatch { get; init; } = [];
    internal string GlobalCanIdFilter { get; init; } = "";
    internal bool Committed { get; private set; }
    internal bool Detached { get; private set; }

    internal void MarkCommitted() => Committed = true;
    internal void MarkDetached() => Detached = true;

    public void Dispose()
    {
        if (!Committed && !Detached) Registry.DisposeAllSources();
    }
}
```

`TraceSessionService` 实现（关键代码）：

```csharp
internal Func<ITraceSessionRegistry>? StagingRegistryFactory { get; set; }
internal Action? AfterCommitSourcesForTest { get; set; }

public IReadOnlyList<TraceSource> Sources => _registry.Sources;

public async Task<TraceSessionStaging> StageSessionAsync(
    string path, CancellationToken ct = default)
{
    var dto = await Task.Run(() => _library.Load(path), ct).ConfigureAwait(true);
    if (dto is null)
        throw new InvalidOperationException($"trace bundle 无法读取：{path}");

    var stagingRegistry = StagingRegistryFactory?.Invoke()
                          ?? _registry.CreateStagingRegistry();
    if (stagingRegistry is null)
        throw new InvalidOperationException(
            "staging registry factory 未配置；禁止把 staging 写进 live registry");

    var staging = new TraceSessionStaging
    {
        Registry = stagingRegistry,
        Dbc = _dbcService.CreateStagingClone(),
        GlobalCanIdFilter = dto.GlobalCanIdFilter ?? "",
    };

    try
    {
        foreach (var bs in dto.Sources)
        {
            ct.ThrowIfCancellationRequested();
            var loadPath = bs.Path;
            if (!string.IsNullOrEmpty(bs.Path) && !File.Exists(bs.Path)
                && !string.IsNullOrEmpty(bs.ContentHash))
            {
                var relocated = await _locator.LocateAsync(bs.ContentHash, ct).ConfigureAwait(true);
                if (!string.IsNullOrEmpty(relocated) && File.Exists(relocated))
                    loadPath = relocated;
            }

            try
            {
                var loaded = await stagingRegistry.LoadAsync(loadPath, ct).ConfigureAwait(true);
                loaded.CanIdFilter = bs.CanIdFilter;
                if (!string.IsNullOrEmpty(bs.DisplayName)
                    && bs.DisplayName != Path.GetFileNameWithoutExtension(bs.Path))
                    loaded.DisplayName = bs.DisplayName;
                if (!(bs.ColorA == 0 && bs.ColorR == 0 && bs.ColorG == 0 && bs.ColorB == 0))
                    loaded.Color = new Color(bs.ColorR, bs.ColorG, bs.ColorB, bs.ColorA);
                staging.BundleToRuntimeSourceIds[bs.SourceId] = loaded.SourceId;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException
                or ReplayException)
            {
                staging.MissingPaths.Add(bs.Path);
                staging.Warnings.Add($"BundleSourceMissing:{bs.Path}");
                LogSourceMissing(_logger, bs.Path, ex);
            }
        }

        if (!string.IsNullOrEmpty(dto.DbcPath) && File.Exists(dto.DbcPath))
        {
            try { await staging.Dbc.LoadAsync(dto.DbcPath, ct).ConfigureAwait(true); }
            catch (Exception ex)
            {
                staging.Warnings.Add($"BundleDbcLoadFailed:{dto.DbcPath}");
                LogBundleDbcLoadFailedInline(_logger, dto.DbcPath, ex);
            }
        }

        var migrated = TraceBundleReferenceMigration.Migrate(
            dto, staging.BundleToRuntimeSourceIds);
        staging.Warnings.AddRange(migrated.Warnings);

        foreach (var w in migrated.WatchedSignals)
            staging.WatchedSignals.Add(new WatchedSignalRow(
                w.CanIdHex, w.MessageName, w.SignalName, w.Unit, w.SourceId)
            { Alias = w.Alias });
        foreach (var g in migrated.Groups)
            staging.SignalGroups.Add(new WatchedSignalGroup(g.Id, g.Name, g.Notes, g.SignalKeys));
        foreach (var w in dto.XcpWatch ?? [])
            staging.XcpWatch.Add(new XcpWatchRow(w.Name, w.Category));

        staging.MigratedMasterSourceId = migrated.MasterSourceId;
        return staging;
    }
    catch
    {
        staging.Dispose();
        throw;
    }
}

public void CommitStaged(TraceSessionStaging staging)
{
    ArgumentNullException.ThrowIfNull(staging);
    if (staging.Committed)
        throw new InvalidOperationException("staging 已提交；禁止重复提交");

    var entries = staging.Registry.DetachAll();
    staging.MarkDetached();
    IReadOnlyList<ITraceViewerService> old = Array.Empty<ITraceViewerService>();
    try
    {
        old = _registry.ReplaceAll(entries);   // 纯集合 swap，无 load/unload
        _dbcService.AdoptForWorkspace(staging.Dbc.Current);
        AfterCommitSourcesForTest?.Invoke();   // 故障注入点：swap 后、状态提交前

        MasterSourceId = staging.MigratedMasterSourceId;
        GlobalCanIdFilter = staging.GlobalCanIdFilter;
        WatchedSignals.Clear();
        foreach (var row in staging.WatchedSignals) WatchedSignals.Add(row);
        SignalGroups.Clear();
        foreach (var group in staging.SignalGroups) SignalGroups.Add(group);
        XcpWatchedObjects.Clear();
        foreach (var row in staging.XcpWatch) XcpWatchedObjects.Add(row);
        staging.MarkCommitted();
        SessionRestored?.Invoke();
    }
    finally
    {
        foreach (var service in old) (service as IDisposable)?.Dispose();
    }
}

public void DiscardStaged(TraceSessionStaging staging) => staging?.Dispose();
```

> `TraceSessionStaging` 上的 `XcpWatchedObjects` 属性名要与 staging 类一致；实现时用 `List<XcpWatchRow>`。

- [ ] **Step 6: ReplayViewModel staging**

`ReplayViewModel.cs`：
- `private readonly IReplayService _service;` → `private IReplayService _service;`
- 增加 `internal Func<IReplayService>? StagingServiceFactory { get; set; }`
- 增加：

```csharp
public sealed class ReplayStaging : IDisposable
{
    internal ReplayStaging(IReplayService service, TraceSessionBundleDto dto, string loadPath)
    { Service = service; Dto = dto; LoadPath = loadPath; }
    internal IReplayService Service { get; }
    internal TraceSessionBundleDto Dto { get; }
    internal string LoadPath { get; }
    internal List<string> Warnings { get; } = [];
    internal bool Committed { get; set; }
    public void Dispose() { if (!Committed) (Service as IDisposable)?.Dispose(); }
}
```

```csharp
internal async Task<ReplayStaging> StageReplayAsync(
    string bundlePath, CancellationToken ct = default)
{
    var dto = await Task.Run(() => _library.Load(bundlePath), ct).ConfigureAwait(true)
              ?? throw new InvalidOperationException($"trace bundle 无法读取：{bundlePath}");
    var factory = StagingServiceFactory
                  ?? throw new InvalidOperationException(
                      "Replay staging factory 未配置；禁止复用 live IReplayService 加载");
    var service = factory();
    var source = dto.Sources.FirstOrDefault()
                 ?? throw new InvalidOperationException("bundle 没有可恢复的源");

    var loadPath = source.Path;
    if (!string.IsNullOrEmpty(source.Path) && !File.Exists(source.Path)
        && !string.IsNullOrEmpty(source.ContentHash))
    {
        var relocated = await _ascLocator.LocateAsync(source.ContentHash, ct).ConfigureAwait(true);
        if (!string.IsNullOrEmpty(relocated) && File.Exists(relocated)) loadPath = relocated;
    }
    await service.LoadAsync(loadPath, ct).ConfigureAwait(true);
    return new ReplayStaging(service, dto, loadPath);
}

internal void CommitStaged(ReplayStaging staging)
{
    ArgumentNullException.ThrowIfNull(staging);
    _service.Stop();
    _service.LoopRewound -= OnLoopRewound;
    _service.FrameEmitted -= OnFrameEmitted;
    _service.PlaybackEnded -= OnPlaybackEnded;
    _service = staging.Service;
    _service.FrameEmitted += OnFrameEmitted;
    _service.PlaybackEnded += OnPlaybackEnded;
    _service.LoopRewound += OnLoopRewound;
    LoadedFilePath = staging.LoadPath;
    TotalDuration = _service.TotalDuration;
    ScrubberMaxValue = TotalDuration;
    CurrentTimestamp = 0.0;
    IsLoaded = true;
    staging.Committed = true;
}

internal void DiscardStaged(ReplayStaging staging)
{
    staging?.Dispose();
}
```

> `../ViewModels/ReplayViewModel.cs` 中 `Loop` 等字段的初始化只在构造时做一次；swap 后如需同步，调用 `_loop = _service.Loop;` 并触发属性通知。计划要求实现时保留 `OnPropertyChanged(nameof(Loop))`。

- [ ] **Step 7: WorkspaceRecoveryHost 接缝与生产实现**

`WorkspaceRecoveryHost.cs`：

```csharp
using System.IO;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Workspace.Layout;

namespace PeakCan.Host.App.Workspace.Recovery;

public sealed record WorkspaceRecoveryInspection(
    IReadOnlyDictionary<string, IReadOnlyList<WorkspaceLocatorCandidate>> CandidatesByBindingKey,
    IReadOnlyDictionary<string, TraceSessionBundleDto> BundlesByResourceId,
    IReadOnlyDictionary<string, string> BundlePathsByResourceId);

public interface IWorkspaceRecoveryHost
{
    Task<WorkspaceRecoveryInspection> InspectAsync(
        WorkspaceResourceParseResult parsed, string workspacePath, CancellationToken ct);
    Task<WorkspaceStagedSession> StageAsync(
        WorkspaceRecoveryInspection inspection, WorkspaceRestorePlan plan,
        WorkspaceDecisionSet decisions, CancellationToken ct);
    void Commit(WorkspaceStagedSession staged);
    void Discard(WorkspaceStagedSession staged);
    Task<IReadOnlyList<WorkspaceLiveSource>> CaptureLiveSourcesAsync(CancellationToken ct);
}

/// <summary>生产实现：持有 Trace 会话服务、Replay VM 与 bundle library。</summary>
public sealed class WorkspaceRecoveryHost : IWorkspaceRecoveryHost
{
    private readonly ITraceSessionService _trace;
    private readonly ReplayViewModel _replay;
    private readonly TraceSessionLibrary _library;
    private readonly IWorkspaceContentHasher _hasher;

    public WorkspaceRecoveryHost(
        ITraceSessionService trace, ReplayViewModel replay,
        TraceSessionLibrary library, IWorkspaceContentHasher hasher) { ... }

    public async Task<WorkspaceRecoveryInspection> InspectAsync(
        WorkspaceResourceParseResult parsed, string workspacePath, CancellationToken ct)
    {
        var candidates = new Dictionary<string, IReadOnlyList<WorkspaceLocatorCandidate>>(StringComparer.Ordinal);
        var bundles = new Dictionary<string, TraceSessionBundleDto>(StringComparer.Ordinal);
        var paths = new Dictionary<string, string>(StringComparer.Ordinal);
        var dir = Path.GetDirectoryName(Path.GetFullPath(workspacePath)) ?? ".";

        foreach (var resource in parsed.Resources
                     .Where(r => r.Kind == WorkspaceResourceKind.Tmtrace))
        {
            var path = resource.PathKind == "absolute"
                ? resource.Path : Path.GetFullPath(Path.Combine(dir, resource.Path));
            if (!File.Exists(path)) continue;
            var dto = await Task.Run(() => _library.Load(path), ct).ConfigureAwait(true);
            if (dto is null) continue;
            bundles[resource.Id] = dto;
            paths[resource.Id] = path;
            for (var i = 0; i < dto.Sources.Count; i++)
            {
                var s = dto.Sources[i];
                var candidate = new WorkspaceLocatorCandidate(
                    s.SourceId, s.SourceId,
                    string.IsNullOrEmpty(s.ContentHash) ? null : "sha256:" + s.ContentHash, i);
                foreach (var binding in parsed.Bindings.Where(b => b.ResourceId == resource.Id))
                {
                    if (!candidates.TryGetValue(binding.Key, out var list))
                        candidates[binding.Key] = list = new List<WorkspaceLocatorCandidate>();
                    ((List<WorkspaceLocatorCandidate>)list).Add(candidate);
                }
            }
        }

        return new WorkspaceRecoveryInspection(candidates, bundles, paths);
    }

    public async Task<WorkspaceStagedSession> StageAsync(
        WorkspaceRecoveryInspection inspection, WorkspaceRestorePlan plan,
        WorkspaceDecisionSet decisions, CancellationToken ct)
    {
        var warnings = new List<string>();
        TraceSessionStaging? traceStaging = null;
        ReplayStaging? replayStaging = null;

        // TraceViewer 绑定：同一资源的多个 binding 共享一个 bundle staging。
        foreach (var group in plan.Bindings
                     .Where(b => b.Binding.Domain == WorkspaceSourceDomain.TraceViewer
                              && b.Binding.ResourceId is not null)
                     .GroupBy(b => b.Binding.ResourceId!, StringComparer.Ordinal))
        {
            if (!inspection.BundlePathsByResourceId.TryGetValue(group.Key, out var bundlePath))
            {
                warnings.Add($"BundleMissing:{group.Key}");
                continue;
            }
            traceStaging = await _trace.StageSessionAsync(bundlePath, ct).ConfigureAwait(true);
            warnings.AddRange(traceStaging.Warnings);
            if (traceStaging.MissingPaths.Count > 0)
                warnings.AddRange(traceStaging.MissingPaths.Select(p => $"SourceMissing:{p}"));
        }

        // Replay 绑定：单源 bundle。
        var replayBinding = plan.Bindings.FirstOrDefault(
            b => b.Binding.Domain == WorkspaceSourceDomain.Replay
                 && b.Binding.ResourceId is not null);
        if (replayBinding?.Binding.ResourceId is { } replayResourceId
            && inspection.BundlePathsByResourceId.TryGetValue(replayResourceId, out var replayPath))
        {
            replayStaging = await _replay.StageReplayAsync(replayPath, ct).ConfigureAwait(true);
            warnings.AddRange(replayStaging.Warnings);
        }

        return new WorkspaceStagedSession(traceStaging, replayStaging, warnings);
    }

    public void Commit(WorkspaceStagedSession staged)
    {
        if (staged.Trace is not null) _trace.CommitStaged(staged.Trace);
        if (staged.Replay is not null) _replay.CommitStaged(staged.Replay);
    }

    public void Discard(WorkspaceStagedSession staged) => staged?.Dispose();

    public async Task<IReadOnlyList<WorkspaceLiveSource>> CaptureLiveSourcesAsync(
        CancellationToken ct)
    {
        var result = new List<WorkspaceLiveSource>();
        var index = 0;
        foreach (var source in _trace.Sources)
        {
            string? fingerprint = null;
            if (!string.IsNullOrEmpty(source.Path) && File.Exists(source.Path))
                fingerprint = await _hasher.ComputeAsync(source.Path, ct).ConfigureAwait(false);
            result.Add(new WorkspaceLiveSource(
                WorkspaceSourceDomain.TraceViewer, "traceviewer",
                source.SourceId, null, fingerprint, index++, source.DisplayName, null, source.Path));
        }
        if (_replay.LoadedFilePath is { } replayPath)
        {
            string? fingerprint = File.Exists(replayPath)
                ? await _hasher.ComputeAsync(replayPath, ct).ConfigureAwait(false)
                : null;
            result.Add(new WorkspaceLiveSource(
                WorkspaceSourceDomain.Replay, "replay", "replay",
                null, fingerprint, index, Path.GetFileNameWithoutExtension(replayPath), null, replayPath));
        }
        return result;
    }
}
```

`WorkspaceStagedSession.cs`：

```csharp
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.ViewModels;

namespace PeakCan.Host.App.Workspace.Recovery;

/// <summary>一次恢复操作的 staging 容器。Commit 前不得触碰 live 会话。</summary>
public sealed class WorkspaceStagedSession : IDisposable
{
    internal WorkspaceStagedSession(
        TraceSessionStaging? trace, ReplayStaging? replay, IReadOnlyList<string> warnings)
    {
        Trace = trace; Replay = replay; Warnings = warnings;
    }
    internal TraceSessionStaging? Trace { get; }
    internal ReplayStaging? Replay { get; }
    public IReadOnlyList<string> Warnings { get; }
    public void Dispose()
    {
        Trace?.Dispose();
        Replay?.Dispose();
    }
}
```

> `ReplayStaging` 若声明在 `ReplayViewModel` 内，需要提升为命名空间级 `public sealed class ReplayStaging`，否则 host 无法引用。计划要求把它放在 `ReplayViewModel.Loader.partial.cs` 同文件的命名空间级。

- [ ] **Step 8: DI 装配**

`ViewModelsBatch2Flow.cs` 在 `ITraceSessionService` 注册前加：

```csharp
services.AddSingleton<Func<PeakCan.Host.App.Services.Trace.ITraceSessionRegistry>>(sp =>
    () => new PeakCan.Host.App.Services.Trace.TraceSessionRegistry(
        sp.GetRequiredService<PeakCan.Host.App.Services.Trace.ITracePalette>(),
        sp.GetRequiredService<ILoggerFactory>(),
        sp.GetRequiredService<ReplayOptions>()));
```

`AppServicesFlow.cs` `AddSingleton<IReplayService, ReplayService>()` 旁加：

```csharp
services.AddSingleton<Func<IReplayService>>(sp =>
    () => ActivatorUtilities.CreateInstance<ReplayService>(sp));
```

`TraceSessionService` 构造注入 `Func<ITraceSessionRegistry>? stagingRegistryFactory = null`，并把它赋给 `StagingRegistryFactory`（更名 `StagingRegistryFactory`，不再带 ForTest；测试可设）。**执行时以重命名后的属性为准。**

`WindowAndHostedServicesFlow.cs` 在 AppShell 工厂中保留 `WorkspaceRecoveryHost = new WorkspaceRecoveryHost(...)` 的引用，通过 `WorkspaceRuntimeServices` 增加字段 `IWorkspaceRecoveryHost RecoveryHost` 注入协调器（Task 7 使用）。此处只需完成 DI 注册与构造；Task 7 接线。

- [ ] **Step 9: 运行测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceStagingTests"`
Expected: PASS。

再跑既有 Trace 会话回归：

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TraceSessionServiceTests|FullyQualifiedName~TraceSessionRegistryTests|FullyQualifiedName~ReplayViewModel"`
Expected: PASS（接口新增成员已由 NSubstitute 自动满足；真实 registry 已实现）。

- [ ] **Step 10: Commit**

```bash
git add src/PeakCan.Host.App/Services/Trace/ITraceSessionRegistry.cs \
        src/PeakCan.Host.App/Services/Trace/TraceSessionRegistry.cs \
        src/PeakCan.Host.App/Services/Trace/ITraceSessionService.cs \
        src/PeakCan.Host.App/Services/Trace/TraceSessionService.cs \
        src/PeakCan.Host.App/Services/DbcService.cs \
        src/PeakCan.Host.App/ViewModels/ReplayViewModel.cs \
        src/PeakCan.Host.App/ViewModels/ReplayViewModel.PlaybackEvents.partial.cs \
        src/PeakCan.Host.App/Workspace/Recovery/WorkspaceRecoveryHost.cs \
        src/PeakCan.Host.App/Workspace/Recovery/WorkspaceStagedSession.cs \
        src/PeakCan.Host.App/Composition/AppHostBuilder/ViewModelsBatch2Flow.cs \
        src/PeakCan.Host.App/Composition/AppHostBuilder/AppServicesFlow.cs \
        tests/PeakCan.Host.App.Tests/Workspace/WorkspaceStagingTests.cs
git commit -m "feat(workspace): stage trace and replay sessions with zero-load commit"
```

---

### Task 7: 协调器两阶段恢复、AwaitingResourceChoices 与 overlay

**Files:**
- Modify: `src/PeakCan.Host.App/Workspace/Layout/WorkspaceCoordinator.cs`
- Create: `src/PeakCan.Host.App/Workspace/Recovery/WorkspaceRestoreOverlay.cs`
- Create: `src/PeakCan.Host.App/Workspace/Recovery/WorkspaceLiveProjection.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Recovery/WorkspaceRecoveryHost.cs`（`StageAsync` 支持重新 staging）
- Modify: `src/PeakCan.Host.App/Workspace/Layout/WorkspaceSession.cs`（无；确认不必改）
- Modify: `src/PeakCan.Host.App/Composition/AppHostBuilder/WindowAndHostedServicesFlow.cs`（注入协调器）
- Modify: `src/PeakCan.Host.App/AppShell.Workspace.cs`（`WorkspaceSaveAsResult`/异步保存调用）
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceCoordinatorTests.cs`（追加用例）
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceResourceOverlayTests.cs`

**Interfaces:**
- Produces:
  - `WorkspaceOperation` 增加 `AwaitingResourceChoices`
  - `IWorkspaceResourceChoicePrompt.Ask(WorkspaceRestorePlan plan, Window? owner)` → `WorkspaceResourceChoiceResult(IReadOnlyList<WorkspaceResourceDecision> Resources, IReadOnlyList<WorkspaceBindingDecision> Bindings, bool Cancelled)`
  - `WorkspaceCoordinator` 构造末尾增加可选参数 `IWorkspaceRecoveryHost? recoveryHost = null, IWorkspaceResourceChoicePrompt? choicePrompt = null, IWorkspaceContentHasher? contentHasher = null`
  - `WorkspaceCoordinator.SaveCoreAsync()`、`SaveAsync(Func<string?> choosePath)`、`SaveAsCoreAsync(string newPath)`
  - `WorkspaceRestoreOverlay`（internal）

- [ ] **Step 1: 写 overlay 二次 Load 测试（先失败）**

```csharp
// tests/PeakCan.Host.App.Tests/Workspace/WorkspaceResourceOverlayTests.cs
using System.IO;
using System.Text.Json.Nodes;
using FluentAssertions;
using PeakCan.Host.App.Workspace.Layout;
using PeakCan.Host.App.Workspace.Recovery;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class WorkspaceResourceOverlayTests
{
    [Fact]
    public void Overlay_Keeps_Original_And_Applies_Live_Per_Item()
    {
        var original = new JsonObject { ["id"] = "r1", ["kind"] = "asc", ["path"] = "old.asc" };
        var binding = new JsonObject
        {
            ["resourceId"] = "r1", ["viewInstance"] = "traceviewer",
            ["sourceDomain"] = "TraceViewer",
            ["persistedSourceId"] = "src:11111111-1111-1111-1111-111111111111",
        };
        var overlay = new WorkspaceRestoreOverlay();
        overlay.CaptureOriginal(new WorkspaceResourceParseResult(
            [new WorkspaceResourceEntry("r1", WorkspaceResourceKind.Asc, "asc", "old.asc",
                "relative", null, null, [], (JsonObject)original.DeepClone())],
            [new WorkspaceSessionBinding("r1", "traceviewer", WorkspaceSourceDomain.TraceViewer,
                "TraceViewer", "src:11111111-1111-1111-1111-111111111111",
                null, null, null, null, null, null, (JsonObject)binding.DeepClone())],
            [], []));

        overlay.MarkLive("resource:r1", JsonNode.Parse(
            """{"id":"r1","kind":"asc","path":"new.asc","pathKind":"relative"}""")!);
        overlay.MarkLive("binding:TraceViewer:src:11111111-1111-1111-1111-111111111111",
            JsonNode.Parse(
                """{"resourceId":"r1","viewInstance":"traceviewer","sourceDomain":"TraceViewer","persistedSourceId":"src:11111111-1111-1111-1111-111111111111","bundleSourceId":"live"}""")!);

        var resources = overlay.ApplyResourcesCore(new JsonArray((JsonObject)original.DeepClone()));
        var bindings = overlay.ApplyBindingsCore(new JsonArray((JsonObject)binding.DeepClone()));

        resources.Single()!["path"]!.GetValue<string>().Should().Be("new.asc");
        bindings.Single()!["bundleSourceId"]!.GetValue<string>().Should().Be("live");
    }

    [Fact]
    public void Overlay_Does_Not_Apply_Live_To_Unrestored_Item()
    {
        var original = new JsonObject { ["id"] = "r1", ["kind"] = "asc", ["path"] = "old.asc" };
        var overlay = new WorkspaceRestoreOverlay();
        overlay.CaptureOriginal(new WorkspaceResourceParseResult(
            [new WorkspaceResourceEntry("r1", WorkspaceResourceKind.Asc, "asc", "old.asc",
                "relative", null, null, [], (JsonObject)original.DeepClone())],
            [], [], []));

        var resources = overlay.ApplyResourcesCore(new JsonArray((JsonObject)original.DeepClone()));

        resources.Single()!.DeepEquals(original).Should().BeTrue();
    }
}
```

- [ ] **Step 2: 运行确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceResourceOverlayTests"`
Expected: 编译失败（`WorkspaceRestoreOverlay` 不存在）。

- [ ] **Step 3: 实现 overlay**

```csharp
using System.Text.Json.Nodes;
using PeakCan.Host.App.Workspace.Layout;

namespace PeakCan.Host.App.Workspace.Recovery;

/// <summary>
/// 部分恢复的保存投影（spec §6）：以原始文档为底座，按 key 用 Live 项覆盖；
/// 未恢复项保持 Original，绝不把默认值写成 live。
/// </summary>
internal sealed class WorkspaceRestoreOverlay
{
    private readonly Dictionary<string, JsonNode> _original = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsonNode> _live = new(StringComparer.Ordinal);

    public bool HasEntries => _original.Count > 0 || _live.Count > 0;

    public void CaptureOriginal(WorkspaceResourceParseResult parsed)
    {
        foreach (var resource in parsed.Resources)
            _original["resource:" + resource.Id] = resource.Raw.DeepClone();
        foreach (var binding in parsed.Bindings)
            _original[binding.Key] = binding.Raw.DeepClone();
    }

    public void MarkLive(string key, JsonNode node)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(node);
        _live[key] = node.DeepClone();
    }

    public JsonArray ApplyBindingsCore(JsonArray original)
    {
        var result = new JsonArray();
        foreach (var item in original)
        {
            if (item is not JsonObject obj)
            {
                result.Add(item?.DeepClone());
                continue;
            }

            var key = BindingKey(obj);
            if (key is not null && _live.TryGetValue(key, out var live))
                result.Add(live.DeepClone());
            else if (key is not null && _original.TryGetValue(key, out var originalNode))
                result.Add(originalNode.DeepClone());
            else
                result.Add(obj.DeepClone());
        }

        foreach (var (key, node) in _live)
        {
            if (!key.StartsWith("binding:", StringComparison.Ordinal)) continue;
            if (result.Any(item => item is JsonObject o && BindingKey(o) == key)) continue;
            result.Add(node.DeepClone());
        }

        // 未恢复项：projection 不会生成它们，必须从原始底座补回，绝不能静默丢弃。
        foreach (var (key, node) in _original)
        {
            if (!key.StartsWith("binding:", StringComparison.Ordinal)) continue;
            if (result.Any(item => item is JsonObject o && BindingKey(o) == key)) continue;
            result.Add(node.DeepClone());
        }
        return result;
    }

    public JsonArray ApplyResourcesCore(JsonArray original)
    {
        var result = new JsonArray();
        foreach (var item in original)
        {
            var id = (item as JsonObject)?["id"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
            var key = id is null ? null : "resource:" + id;
            if (key is not null && _live.TryGetValue(key, out var live))
                result.Add(live.DeepClone());
            else if (key is not null && _original.TryGetValue(key, out var originalNode))
                result.Add(originalNode.DeepClone());
            else
                result.Add(item?.DeepClone());
        }

        foreach (var (key, node) in _live)
        {
            if (!key.StartsWith("resource:", StringComparison.Ordinal)) continue;
            var id = key["resource:".Length..];
            if (result.Any(item => (item as JsonObject)?["id"] is JsonValue v
                    && v.TryGetValue<string>(out var s) && s == id)) continue;
            result.Add(node.DeepClone());
        }

        // 未恢复项：projection 不会生成它们，必须从原始底座补回。
        foreach (var (key, node) in _original)
        {
            if (!key.StartsWith("resource:", StringComparison.Ordinal)) continue;
            var id = key["resource:".Length..];
            if (result.Any(item => (item as JsonObject)?["id"] is JsonValue v
                    && v.TryGetValue<string>(out var s) && s == id)) continue;
            result.Add(node.DeepClone());
        }
        return result;
    }

    public void Clear() { _original.Clear(); _live.Clear(); }

    private static string? BindingKey(JsonObject obj)
    {
        var domain = obj["sourceDomain"] is JsonValue d && d.TryGetValue<string>(out var ds) ? ds : null;
        var id = obj["persistedSourceId"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        return domain is null || id is null ? null : $"binding:{domain}:{id}";
    }
}
```

- [ ] **Step 4: 协调器状态与 OpenAsync 集成**

`WorkspaceCoordinator` 增加字段并在构造末尾赋值：

```csharp
private readonly IWorkspaceRecoveryHost? _recoveryHost;
private readonly IWorkspaceResourceChoicePrompt? _choicePrompt;
private readonly IWorkspaceContentHasher? _contentHasher;
// 构造函数末尾：
_recoveryHost = recoveryHost;
_choicePrompt = choicePrompt;
_contentHasher = contentHasher;
```

`WorkspaceOperation` 加 `AwaitingResourceChoices`。

`IWorkspaceResourceChoicePrompt`：

```csharp
public sealed record WorkspaceResourceChoiceResult(
    IReadOnlyList<WorkspaceResourceDecision> Resources,
    IReadOnlyList<WorkspaceBindingDecision> Bindings,
    bool Cancelled)
{
    public static WorkspaceResourceChoiceResult Cancel() => new([], [], true);
}

public interface IWorkspaceResourceChoicePrompt
{
    /// <summary>展示资源状态并收集决策；取消返回 Cancelled=true。</summary>
    WorkspaceResourceChoiceResult Ask(WorkspaceRestorePlan plan, Window? owner);
}
```

`OpenAsync` 在 `TryConfirmSwitch` 之前插入：

```csharp
WorkspaceResourceParseResult? resourceParse = null;
WorkspaceRecoveryInspection? inspection = null;
WorkspaceRestorePlan? restorePlan = null;
WorkspaceStagedSession? staged = null;
WorkspaceDecisionSet decisions = WorkspaceDecisionSet.Empty;

if (load.Document.Resources.Count > 0 || load.Document.SessionBindings.Count > 0)
{
    resourceParse = WorkspaceResourceDocument.Parse(load.Document);
    if (resourceParse.Errors.Count > 0)
        return FailedOpen(WorkspaceLoadError.Corrupt, resourceParse.Errors[0], load.Warnings);
    if (_recoveryHost is null)
        return FailedOpen(WorkspaceLoadError.IoError,
            "工作区包含资源/绑定，但恢复宿主未配置", load.Warnings);
    if (_contentHasher is null)
        return FailedOpen(WorkspaceLoadError.IoError,
            "工作区包含资源/绑定，但内容哈希器未配置", load.Warnings);

    try
    {
        inspection = await _recoveryHost.InspectAsync(resourceParse, path, token.LinkedToken)
            .ConfigureAwait(true);
        restorePlan = await WorkspaceRestorePlanner.PlanAsync(
            resourceParse, path, _contentHasher, inspection.CandidatesByBindingKey,
            token.LinkedToken).ConfigureAwait(true);
        staged = await _recoveryHost.StageAsync(
            inspection, restorePlan, decisions, token.LinkedToken).ConfigureAwait(true);
    }
    catch (OperationCanceledException) { return CancelledOpen(load.Warnings); }
    catch (Exception ex)
    {
        _logger.LogWarning(ex, "workspace staging failed");
        return FailedOpen(WorkspaceLoadError.IoError, $"恢复预检失败：{ex.Message}", load.Warnings);
    }
}
```

风险确认后：

```csharp
if (restorePlan is { NeedsDecisions: true })
{
    State = WorkspaceOperation.AwaitingResourceChoices;
    var choice = _choicePrompt?.Ask(restorePlan, owner)
                 ?? WorkspaceResourceChoiceResult.Cancel();
    if (choice.Cancelled)
    {
        staged?.Dispose();
        return CancelledOpen(load.Warnings);
    }

    decisions = new WorkspaceDecisionSet(choice.Resources, choice.Bindings);
    var (migration, errors) = WorkspaceDecisionPlanner.Validate(
        restorePlan, decisions, resourceParse!.Bindings, _session.NewPersistedSourceId);
    if (errors.Count > 0)
    {
        staged?.Dispose();
        return FailedOpen(WorkspaceLoadError.Corrupt, errors[0], load.Warnings);
    }

    if (migration is not null)
    {
        // UseAsNew：旧 staging 针对旧身份构造，必须按新决策重新 staging（仍在 teardown 之前）。
        staged?.Dispose();
        staged = await _recoveryHost.StageAsync(inspection!, restorePlan, decisions, token.LinkedToken)
            .ConfigureAwait(true);
    }
    else if (decisions.Resources.Count > 0 || decisions.Bindings.Count > 0)
    {
        // Relocate/UseNew/Skip 只影响 staging 的路径选择；重新 staging 保证决策生效。
        staged?.Dispose();
        staged = await _recoveryHost.StageAsync(inspection!, restorePlan, decisions, token.LinkedToken)
            .ConfigureAwait(true);
    }
    State = WorkspaceOperation.Preparing;
}
```

> 说明：所有“重新 staging”都发生在 teardown 之前，符合 spec §5.4 的阶段顺序；commit 阶段仍然零加载。若 `_choicePrompt` 为 null 而 plan 需要决策 → 取消（结构化，不静默跳过）。

Teardown 之后：

```csharp
if (staged is not null)
{
    try
    {
        _recoveryHost!.Commit(staged);
    }
    catch (Exception ex)
    {
        // commit 中 swap 后失败：新源可能已生效，只能诚实进入部分恢复。
        _logger.LogError(ex, "workspace commit failed");
        warnings.Add("CommitFailed");
        staged = null; // 不再 Dispose；新源已由 live 会话持有
        partial = true;
    }
}
```

> 协调器在 commit 失败时不得 Dispose staging（可能已 detach）；`WorkspaceStagedSession.Dispose` 内部已按 Trace staging 的 Detached 标记保护。保留 `staged = null` 只是防止后续误用。

overlay 捕获与保存：

```csharp
private WorkspaceRestoreOverlay _overlay = new();

// Open 成功/部分恢复后：只捕获原始底座；Live 项由保存投影在 Save 时生成。
if (resourceParse is not null)
    _overlay.CaptureOriginal(resourceParse);
```

`WorkspaceStagedSession` 增加 `Bindings`（host 在 StageAsync 返回迁移后的 binding 列表）。计划要求 Task 6 的 `WorkspaceStagedSession` 构造增加 `IReadOnlyList<WorkspaceSessionBinding> Bindings`。

保存时应用 overlay：

```csharp
private WorkspaceDocument ApplyOverlay(WorkspaceDocument document)
{
    if (!_overlay.HasEntries) return document;
    return document with
    {
        Resources = _overlay.ApplyResourcesCore(document.Resources),
        SessionBindings = _overlay.ApplyBindingsCore(document.SessionBindings),
    };
}
```

`WorkspaceLiveProjection.cs`（新文件）负责把 live 源投影成 `resources[]` + `sessionBindings[]`：

```csharp
using System.Text.Json.Nodes;
using PeakCan.Host.App.Workspace.Layout;

namespace PeakCan.Host.App.Workspace.Recovery;

public sealed record WorkspaceLiveProjectionResult(
    JsonArray Resources, JsonArray Bindings,
    IReadOnlyDictionary<string, JsonNode> LiveOverlay);

public static class WorkspaceLiveProjection
{
    public static WorkspaceLiveProjectionResult Project(
        WorkspaceResourceParseResult original,
        IReadOnlyList<WorkspaceLiveSource> live,
        string workspacePath,
        Func<string> allocateSourceId,
        Func<string> allocateResourceId)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(workspacePath)) ?? ".";
        var resources = new JsonArray();
        var bindings = new JsonArray();
        var overlay = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
        var resourceIdByPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // 1. 资源按规范化路径去重；已有条目复用 id，新路径分配新 id。
        foreach (var source in live.Where(s => !string.IsNullOrWhiteSpace(s.Path)))
        {
            var absolute = Path.GetFullPath(source.Path!);
            if (resourceIdByPath.ContainsKey(absolute)) continue;

            var existing = original.Resources.FirstOrDefault(r =>
                string.Equals(Resolve(r, dir), absolute, StringComparison.OrdinalIgnoreCase));
            var id = existing?.Id ?? allocateResourceId();
            resourceIdByPath[absolute] = id;

            var pathKind = "relative";
            var stored = Path.GetRelativePath(dir, absolute);
            if (!string.Equals(
                    Path.GetPathRoot(absolute), Path.GetPathRoot(dir), StringComparison.OrdinalIgnoreCase))
            {
                pathKind = "absolute";
                stored = absolute;
            }

            var resource = existing?.ToJson() ?? new JsonObject();
            resource["id"] = id;
            resource["kind"] = existing?.RawKind ?? KindFromExtension(absolute);
            resource["path"] = stored;
            resource["pathKind"] = pathKind;
            if (source.Fingerprint is null) resource.Remove("fingerprint");
            else resource["fingerprint"] = source.Fingerprint;

            resources.Add(resource);
            overlay["resource:" + id] = resource.DeepClone();
        }

        // 2. binding：按域 + locator 复用稳定 id；新源分配新 id。
        var assignment = WorkspaceBindingAssigner.Assign(
            original.Bindings, live, allocateSourceId);
        foreach (var binding in assignment.Bindings)
        {
            var resourceId = binding.ResourceId;
            if (binding.ResourceId is null)
            {
                var source = live.First(s =>
                    assignment.RuntimeSourceIds[binding.Key] == s.RuntimeSourceId);
                if (source.Path is { } path
                    && resourceIdByPath.TryGetValue(Path.GetFullPath(path), out var mapped))
                    resourceId = mapped;
            }

            var updated = binding with { ResourceId = resourceId };
            var json = updated.ToJson();
            bindings.Add(json);
            overlay[updated.Key] = json.DeepClone();
        }

        return new WorkspaceLiveProjectionResult(resources, bindings, overlay);
    }

    private static string Resolve(WorkspaceResourceEntry resource, string dir)
        => resource.PathKind == "absolute"
            ? Path.GetFullPath(resource.Path)
            : Path.GetFullPath(Path.Combine(dir, resource.Path));

    private static string KindFromExtension(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".dbc" => "dbc",
        ".odx" => "odx",
        ".a2l" => "a2l",
        ".asc" => "asc",
        ".blf" => "blf",
        ".mf4" => "mf4",
        ".tmtrace" => "tmtrace",
        _ => "unknown",
    };
}
```

> `binding.Key` 在 `with { ResourceId = ... }` 后保持不变（key 只由 domain + persisted id 组成），因此 `overlay[updated.Key]` 与原始 key 对齐。`ResourceId` 为 null 且找不到路径的 live 源（如实时源）仍保留 null，符合 §3.2 的域规则。

`BuildDocument` 末尾 `var document = WorkspaceDocumentMerger.Merge(...)` 后改为 `return ApplyOverlay(document);`。保存成功后：

```csharp
_overlay.Clear();
_currentDocument = ParseSaved(document, path);
```

`SaveCoreAsync`：

```csharp
private IReadOnlyList<WorkspaceLiveSource> _liveSources = [];
private JsonArray? _capturedResources;
private JsonArray? _capturedBindings;
private bool _hasCapturedProjection;

private async Task CaptureLiveProjectionAsync(CancellationToken ct)
{
    if (_recoveryHost is null || _session.CurrentPath is not { } workspacePath) return;

    _liveSources = await _recoveryHost.CaptureLiveSourcesAsync(ct).ConfigureAwait(true);
    var parsed = _currentDocument is null
        ? WorkspaceResourceParseResult.Empty
        : WorkspaceResourceDocument.Parse(_currentDocument);
    var projection = WorkspaceLiveProjection.Project(
        parsed, _liveSources, workspacePath, _session.NewPersistedSourceId,
        () => "resource:" + Guid.NewGuid().ToString("D"));
    _overlay.CaptureOriginal(parsed);
    foreach (var (key, node) in projection.LiveOverlay)
        _overlay.MarkLive(key, node);
    _capturedResources = projection.Resources;
    _capturedBindings = projection.Bindings;
    _hasCapturedProjection = true;
}

public async Task<WorkspaceSaveResult> SaveCoreAsync(
    WorkspaceOperationToken? closingToken = null, CancellationToken ct = default)
{
    if (State is not WorkspaceOperation.Idle
        && (State != WorkspaceOperation.Closing || closingToken is null))
        return BusySave();
    if (closingToken?.IsCancelled == true)
        return new WorkspaceSaveResult(false, null, "cancelled", []);

    var previous = State;
    State = WorkspaceOperation.Saving;
    try
    {
        await CaptureLiveProjectionAsync(ct).ConfigureAwait(true);
        return SaveCoreCore(closingToken);
    }
    finally { State = previous; }
}
```

`SaveCore` 重构为：原主体（State 检查之后的部分）提取到 `private WorkspaceSaveResult SaveCoreCore(WorkspaceOperationToken?)`；`SaveCore` 保留 State 门并调用它。`SaveAsCoreAsync(string newPath)` 用同样结构调用 `SaveAsCoreCore(newPath)`。

`SaveAsync` / `SaveAsAsync`：

```csharp
public async Task<WorkspaceSaveResult> SaveAsync(
    Func<string?> choosePath, CancellationToken ct = default)
{
    var path = _session.CurrentPath ?? choosePath();
    if (string.IsNullOrWhiteSpace(path))
        return new WorkspaceSaveResult(false, null, "cancelled", []);

    if (_session.CurrentPath is null)
    {
        var saveAs = await SaveAsCoreAsync(path, ct).ConfigureAwait(true);
        return new WorkspaceSaveResult(
            saveAs.Ok, saveAs.Error, saveAs.Message, saveAs.Warnings);
    }

    return await SaveCoreAsync(ct: ct).ConfigureAwait(true);
}

public Task<WorkspaceSaveAsResult> SaveAsAsync(string newPath, CancellationToken ct = default)
    => SaveAsCoreAsync(newPath, ct);
```

`BuildDocument` 中在 `WorkspaceDocumentMerger.Merge(...)` 之后：

```csharp
if (_hasCapturedProjection)
{
    document = document with
    {
        Resources = (JsonArray)_capturedResources!.DeepClone(),
        SessionBindings = (JsonArray)_capturedBindings!.DeepClone(),
    };
}
return ApplyOverlay(document);
```

保存成功后重置捕获状态（`SaveCore` 内 `_session.MarkSaved` 附近）：

```csharp
_capturedResources = null;
_capturedBindings = null;
_hasCapturedProjection = false;
_overlay.Clear();
```

> 同步 `SaveCore`（9a 测试与退出收尾）不发起新的 live 捕获，沿用当前 overlay；`_hasCapturedProjection` 为 false 时保留文档原有 resources/bindings。这样 9a 的同步保存行为完全不变。

`SaveAsync` 与 `SaveAsCoreAsync` 类似，`SaveAsCore` 同步版本保留供 9a 测试。

- [ ] **Step 5: 协调器测试（追加到 WorkspaceCoordinatorTests）**

新增用例：

```csharp
[Fact]
public async Task AwaitingResourceChoices_Does_Not_Mark_Dirty_Or_Advance_Revision()
{
    var (coordinator, _, session, _) = NewCoordinator();
    coordinator.SetStateForTest(WorkspaceOperation.AwaitingResourceChoices);
    var revision = session.Revision;

    coordinator.MarkLayoutDirty();

    session.Revision.Should().Be(revision);
    session.IsDirty.Should().BeFalse();
}

[Fact]
public async Task Open_With_Resources_Requires_RecoveryHost()
{
    var document = WorkspaceTestData.DocumentWithState("""{"zoom":1}""") with
    {
        Resources = new JsonArray(new JsonObject { ["id"] = "r1", ["kind"] = "asc", ["path"] = "a.asc" }),
    };
    var (coordinator, _, _, path) = NewCoordinator(document);

    var result = await coordinator.OpenAsync(path, null);

    result.Ok.Should().BeFalse();
    result.Message.Should().Contain("恢复宿主未配置");
}
```

`Commit_Post_Swap_State_Failure_Enters_PartialRestore` 与 `Ordinary_Save_Does_Not_Modify_Resource_Files`：

```csharp
[Fact]
public async Task Commit_Post_Swap_State_Failure_Enters_PartialRestore()
{
    var dir = Directory.CreateTempSubdirectory();
    var path = Path.Combine(dir.FullName, "ws.pcworkspace.json");
    var store = new WorkspaceStore(new WorkspaceFileStore());
    var document = WorkspaceTestData.DocumentWithState("""{"zoom":1}""") with
    {
        Resources = new JsonArray(new JsonObject
        {
            ["id"] = "r1", ["kind"] = "asc", ["path"] = "a.asc", ["pathKind"] = "relative",
        }),
        SessionBindings = new JsonArray(new JsonObject
        {
            ["resourceId"] = "r1", ["viewInstance"] = "traceviewer",
            ["sourceDomain"] = "TraceViewer",
            ["persistedSourceId"] = "src:11111111-1111-1111-1111-111111111111",
        }),
    };
    store.Save(document, path);
    var before = File.ReadAllBytes(path);

    var shell = new TestWorkspaceShellAdapter();
    var session = new WorkspaceSession();
    var host = new FailingHost { FailOnCommit = true };
    var coordinator = new WorkspaceCoordinator(
        store, new ImmediateLoader(store), new WorkspaceViewRegistry(),
        new WorkspaceViewStateCodecRegistry(), session, shell, new AlwaysSavePrompt(),
        new RecordingRecent(), NullLogger<WorkspaceCoordinator>.Instance,
        host, new SkipAllChoicePrompt(), new Sha256WorkspaceContentHasher());

    var result = await coordinator.OpenAsync(path, null);

    result.Ok.Should().BeFalse();
    result.Message.Should().Contain("部分恢复");
    session.IsDirty.Should().BeTrue();
    session.CurrentPath.Should().BeNull();
    coordinator.CurrentDocument.Should().NotBeNull();
    coordinator.IsPartialRestore.Should().BeTrue();
    File.ReadAllBytes(path).Should().Equal(before, "打开失败不得改写原工作区文件");
}

[Fact]
public void Ordinary_Save_Does_Not_Modify_Resource_Files()
{
    var (coordinator, _, session, path) = NewCoordinator();
    var resource = Path.Combine(Path.GetDirectoryName(path)!, "a.dbc");
    File.WriteAllText(resource, "payload");
    var before = File.ReadAllBytes(resource);
    var document = WorkspaceTestData.DocumentWithState("""{"zoom":1}""") with
    {
        Resources = new JsonArray(new JsonObject
        {
            ["id"] = "r1", ["kind"] = "dbc", ["path"] = "a.dbc", ["pathKind"] = "relative",
        }),
    };
    coordinator.SetCurrentDocumentForTest(document, path);
    session.SetWorkspace(path);

    var result = coordinator.SaveCore();

    result.Ok.Should().BeTrue(result.Message);
    File.ReadAllBytes(resource).Should().Equal(before);
}

private sealed class FailingHost : IWorkspaceRecoveryHost
{
    public bool FailOnCommit { get; set; }
    public Task<WorkspaceRecoveryInspection> InspectAsync(
        WorkspaceResourceParseResult parsed, string workspacePath, CancellationToken ct)
        => Task.FromResult(new WorkspaceRecoveryInspection(
            new Dictionary<string, IReadOnlyList<WorkspaceLocatorCandidate>>(),
            new Dictionary<string, TraceSessionBundleDto>(),
            new Dictionary<string, string>()));
    public Task<WorkspaceStagedSession> StageAsync(
        WorkspaceRecoveryInspection inspection, WorkspaceRestorePlan plan,
        WorkspaceDecisionSet decisions, CancellationToken ct)
        => Task.FromResult(new WorkspaceStagedSession(null, null, []));
    public void Commit(WorkspaceStagedSession staged)
    {
        if (FailOnCommit) throw new InvalidOperationException("post-swap boom");
    }
    public void Discard(WorkspaceStagedSession staged) { }
    public Task<IReadOnlyList<WorkspaceLiveSource>> CaptureLiveSourcesAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlyList<WorkspaceLiveSource>>([]);
}

private sealed class SkipAllChoicePrompt : IWorkspaceResourceChoicePrompt
{
    public WorkspaceResourceChoiceResult Ask(WorkspaceRestorePlan plan, Window? owner)
        => new([], [], false);
}
```

- [ ] **Step 6: 运行测试**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceCoordinatorTests|FullyQualifiedName~WorkspaceResourceOverlayTests"`
Expected: PASS。

- [ ] **Step 7: Commit**

```bash
git add src/PeakCan.Host.App/Workspace/Layout/WorkspaceCoordinator.cs \
        src/PeakCan.Host.App/Workspace/Recovery/WorkspaceRestoreOverlay.cs \
        src/PeakCan.Host.App/Workspace/Recovery/WorkspaceStagedSession.cs \
        src/PeakCan.Host.App/Workspace/Recovery/WorkspaceRecoveryHost.cs \
        src/PeakCan.Host.App/AppShell.Workspace.cs \
        src/PeakCan.Host.App/Composition/AppHostBuilder/WindowAndHostedServicesFlow.cs \
        tests/PeakCan.Host.App.Tests/Workspace/WorkspaceCoordinatorTests.cs \
        tests/PeakCan.Host.App.Tests/Workspace/WorkspaceResourceOverlayTests.cs
git commit -m "feat(workspace): integrate staged restore, choices state and save overlay"
```

---

### Task 8: SaveAs 资源路径重写

**Files:**
- Modify: `src/PeakCan.Host.App/Workspace/Layout/WorkspaceStore.cs`
- Modify: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceStoreTests.cs`（更新 9a 的 `ReservedResourcesNotRebased` 断言）
- Test: 新增用例写入 `WorkspaceStoreTests.cs`

**Interfaces:**
- Consumes: Task 1 的 `WorkspaceResourceDocument.Parse`（用于未知 kind 判定）。
- Produces: `WorkspaceStore.SaveAs` 重写 `resources[].path`，不再发 `ReservedResourcesNotRebased`；新增 warning `UnknownResourcePathNotRebased`。

- [ ] **Step 1: 先更新 9a 的失败测试**

在 `WorkspaceStoreTests.cs` 中找到断言 `ReservedResourcesNotRebased` 的用例，改为断言重写结果（具体用例名执行时用 `Grep` 定位）。新增：

```csharp
[Fact]
public void SaveAs_Rewrites_Relative_Resource_Paths()
{
    var dir = Directory.CreateTempSubdirectory();
    var oldPath = Path.Combine(dir.FullName, "old.pcworkspace.json");
    var newDir = Directory.CreateDirectory(Path.Combine(dir.FullName, "nested")).FullName;
    var newPath = Path.Combine(newDir, "new.pcworkspace.json");
    var target = Path.Combine(dir.FullName, "data", "a.asc");
    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
    File.WriteAllText(target, "payload");

    var document = DocumentBuilder.WithResources(
        new JsonObject { ["id"] = "r1", ["kind"] = "asc", ["path"] = "data/a.asc", ["pathKind"] = "relative" });
    var store = new WorkspaceStore(new WorkspaceFileStore());

    var result = store.SaveAs(document, oldPath, newPath);

    result.Ok.Should().BeTrue(result.Message);
    var saved = store.Load(newPath).Document!;
    var path = saved.Resources.Single()!["path"]!.GetValue<string>();
    path.Should().Be("../data/a.asc".Replace('/', Path.DirectorySeparatorChar));
    Path.GetFullPath(Path.Combine(newDir, path)).Should().Be(Path.GetFullPath(target));
    result.Warnings.Should().NotContain("ReservedResourcesNotRebased");
}

[Fact]
public void RebaseResourcePath_CrossDrive_Becomes_Absolute()
{
    var (path, kind) = WorkspaceStore.RebaseResourcePath(
        @"C:\data\a.asc", "relative", @"C:\ws", @"D:\ws");

    kind.Should().Be("absolute");
    path.Should().Be(@"C:\data\a.asc");
}

[Fact]
public void RebaseResourcePath_SameDrive_Stays_Relative()
{
    var (path, kind) = WorkspaceStore.RebaseResourcePath(
        @"C:\data\a.asc", "relative", @"C:\ws", @"C:\ws\nested");

    kind.Should().Be("relative");
    path.Should().Be(Path.Combine("..", "data", "a.asc"));
}

[Fact]
public void SaveAs_UnknownKind_Without_Valid_Path_Keeps_Raw_And_Warns()
{
    var dir = Directory.CreateTempSubdirectory();
    var oldPath = Path.Combine(dir.FullName, "old.pcworkspace.json");
    var newPath = Path.Combine(dir.FullName, "new.pcworkspace.json");
    var raw = new JsonObject { ["id"] = "r1", ["kind"] = "futureKind", ["payload"] = 7 };
    var document = DocumentBuilder.WithResources(raw);

    var result = new WorkspaceStore(new WorkspaceFileStore()).SaveAs(document, oldPath, newPath);

    result.Ok.Should().BeTrue(result.Message);
    result.Warnings.Should().Contain("UnknownResourcePathNotRebased");
    var saved = new WorkspaceStore(new WorkspaceFileStore()).Load(newPath).Document!;
    saved.Resources.Single()!.DeepEquals(raw).Should().BeTrue();
}
```

> `DocumentBuilder.WithResources` 是本计划要求新增的测试辅助（可放在 `WorkspaceStoreTests` 文件内私有类），构造最小合法 `WorkspaceDocument`：`views=[]`、`dockTree` 空、`resources` 指定。执行时按真实构造签名补齐参数。

- [ ] **Step 2: 运行确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceStoreTests"`
Expected: 新用例 FAIL（路径未重写 / warning 仍是旧值）。

- [ ] **Step 3: 实现路径重写**

`WorkspaceStore.SaveAs` 改为：

```csharp
public WorkspaceSaveAsResult SaveAs(WorkspaceDocument document, string oldPath, string newPath)
{
    var warnings = new List<string>();
    var rebased = RebaseResources(document, oldPath, newPath, warnings);
    var copy = (rebased ?? document) with { OriginPath = newPath };
    var saved = Save(copy, newPath);
    if (!saved.Ok)
        return new WorkspaceSaveAsResult(false, saved.Error, saved.Message, saved.Warnings, null);

    warnings.AddRange(saved.Warnings);
    return new WorkspaceSaveAsResult(true, null, null, warnings, copy);
}

private static WorkspaceDocument? RebaseResources(
    WorkspaceDocument document, string oldPath, string newPath, List<string> warnings)
{
    if (document.Resources.Count == 0) return null;

    var oldDir = Path.GetDirectoryName(Path.GetFullPath(oldPath)) ?? ".";
    var newDir = Path.GetDirectoryName(Path.GetFullPath(newPath)) ?? ".";
    var result = new JsonArray();

    foreach (var node in document.Resources)
    {
        if (node is not JsonObject resource)
        {
            result.Add(node?.DeepClone());
            continue;
        }

        var kind = resource["kind"] is JsonValue kv && kv.TryGetValue<string>(out var k) ? k : null;
        var path = resource["path"] is JsonValue pv && pv.TryGetValue<string>(out var p) ? p : null;
        var pathKind = resource["pathKind"] is JsonValue pk && pk.TryGetValue<string>(out var pkv)
            ? pkv : "relative";

        if (string.IsNullOrWhiteSpace(path)
            || pathKind is not ("relative" or "absolute"))
        {
            result.Add(resource.DeepClone());
            warnings.Add("UnknownResourcePathNotRebased");
            continue;
        }

        var (rebasedPath, rebasedKind) = RebaseResourcePath(path, pathKind, oldDir, newDir);
        var rewritten = resource.DeepClone();
        rewritten["path"] = rebasedPath;
        rewritten["pathKind"] = rebasedKind;
        result.Add(rewritten);
    }

    return document with { Resources = result };
}

/// <summary>
/// 相对路径重写的唯一算法：同卷 → relative（相对于新目录），跨卷/UNC → absolute。
/// 绝对路径原样保留。未知 kind 也走同一规则（只要它带可信 path/pathKind）。
/// </summary>
internal static (string Path, string PathKind) RebaseResourcePath(
    string path, string pathKind, string oldDir, string newDir)
{
    if (pathKind == "absolute") return (path, "absolute");

    var absolute = Path.GetFullPath(Path.Combine(oldDir, path));
    return IsSameVolume(absolute, newDir)
        ? (Path.GetRelativePath(newDir, absolute), "relative")
        : (absolute, "absolute");
}

private static bool IsSameVolume(string absolutePath, string directory)
{
    var a = Path.GetPathRoot(Path.GetFullPath(absolutePath)) ?? "";
    var b = Path.GetPathRoot(Path.GetFullPath(directory)) ?? "";
    return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
```

> 已知 kind 与未知 kind 走同一路径规则：有合法 `path/pathKind` 就重写；没有则原文 + warning。绝对路径原样保留（spec §6“绝对路径不变”）。

- [ ] **Step 4: 运行测试**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceStoreTests|FullyQualifiedName~WorkspaceCoordinatorTests"`
Expected: PASS（含 9a 更新后的用例）。

- [ ] **Step 5: Commit**

```bash
git add src/PeakCan.Host.App/Workspace/Layout/WorkspaceStore.cs \
        tests/PeakCan.Host.App.Tests/Workspace/WorkspaceStoreTests.cs
git commit -m "feat(workspace): rebase resource paths on SaveAs"
```

---

### Task 9: 资源恢复 UX、接线与验收收尾

**Files:**
- Create: `src/PeakCan.Host.App/Views/Workspace/WorkspaceResourceChoiceDialog.xaml` + `.xaml.cs`
- Create: `src/PeakCan.Host.App/Views/Workspace/WpfWorkspaceResourceChoicePrompt.cs`
- Modify: `src/PeakCan.Host.App/AppShell.Workspace.cs`（构造 prompt、SaveAsync 调用）
- Modify: `src/PeakCan.Host.App/Workspace/Layout/WorkspaceCoordinator.cs`（`SharedEvidenceNotMigrated` warning）
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceResourceChoiceTests.cs`

**Interfaces:**
- Produces: `WpfWorkspaceResourceChoicePrompt : IWorkspaceResourceChoicePrompt`；测试用 `FakeWorkspaceResourceChoicePrompt`。
- Consumes: Task 4 的 `WorkspaceRestorePlan`/决策类型。

- [ ] **Step 1: 写 prompt 与 warning 测试**

```csharp
using FluentAssertions;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Workspace.Recovery;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class WorkspaceResourceChoiceTests
{
    [Fact]
    public void FakePrompt_Returns_Decisions_And_Cancel_Is_Structured()
    {
        var plan = new WorkspaceRestorePlan(
            [new WorkspaceResourceStatus("r1", WorkspaceResourceState.Missing, null, null, null)],
            [], [], []);
        var prompt = new FakeWorkspaceResourceChoicePrompt(
            new WorkspaceResourceChoiceResult(
                [new WorkspaceResourceDecision("r1", WorkspaceDecisionKind.Relocate, "x.asc")],
                [], false));

        var result = prompt.Ask(plan, null);

        result.Cancelled.Should().BeFalse();
        result.Resources.Single().Kind.Should().Be(WorkspaceDecisionKind.Relocate);
    }

    private sealed class FakeWorkspaceResourceChoicePrompt(WorkspaceResourceChoiceResult result)
        : IWorkspaceResourceChoicePrompt
    {
        public WorkspaceResourceChoiceResult Ask(WorkspaceRestorePlan plan, System.Windows.Window? owner)
            => result;
    }
}
```

- [ ] **Step 2: 运行确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceResourceChoiceTests"`
Expected: 编译失败（prompt/result 未接线）。

- [ ] **Step 3: 实现最小 WPF prompt**

`WorkspaceResourceChoiceDialog`：一个 `ListView` 列出 `plan.Resources`（id/state/detail）与 `plan.Bindings`（domain/persisted/outcome），每行按钮“跳过”；底部“重新定位…”“使用新文件…”“作为新源”“取消”。文件对话框用 `IWorkspaceFileDialog`？9a 的 UI 层有 `IFileDialogService`。为最小实现，对话框只返回 `Skip`/`UseAsNew`/`Cancel`（Relocate/UseNew 的路径选择用 `Microsoft.Win32.OpenFileDialog` 在 prompt 内直接调，属于 UI 层，允许）。计划要求实现时：

```csharp
public sealed class WpfWorkspaceResourceChoicePrompt : IWorkspaceResourceChoicePrompt
{
    public WorkspaceResourceChoiceResult Ask(WorkspaceRestorePlan plan, Window? owner)
    {
        var dialog = new WorkspaceResourceChoiceDialog(plan) { Owner = owner };
        if (dialog.ShowDialog() != true) return WorkspaceResourceChoiceResult.Cancel();
        return new WorkspaceResourceChoiceResult(
            dialog.ResourceDecisions, dialog.BindingDecisions, false);
    }
}
```

对话框内部持有每行的 `SelectedDecision`（ComboBox: 跳过/作为新源/重新定位），点击“应用”时收集；Relocate 弹 `OpenFileDialog` 更新路径。

- [ ] **Step 4: 接线 AppShell**

`AppShell.Workspace.cs`：
- `InitializeWorkspace` 构造 `WorkspaceRecoveryHost`（需要 `ITraceSessionService`、`ReplayViewModel`、`TraceSessionLibrary`、`Sha256WorkspaceContentHasher`）。这些依赖如何进入 AppShell？`WorkspaceRuntimeServices` 增加字段 `IWorkspaceRecoveryHost? RecoveryHost`、`IWorkspaceResourceChoicePrompt? ChoicePrompt`、`IWorkspaceContentHasher? ContentHasher`，由组合根注入。AppShell 把它们传给协调器：

```csharp
WorkspaceCoordinator = new WorkspaceCoordinator(
    ..., runtime.RecoveryHost, runtime.ChoicePrompt ?? new WpfWorkspaceResourceChoicePrompt(),
    runtime.ContentHasher);
```

- `DispatchWorkspaceCommandAsync` 的 Save/SaveAs 改为 `await coordinator.SaveAsync(...)` / `await coordinator.SaveAsCoreAsync(...)`。

- `WorkspaceRuntimeServices` 记录扩展，组合根 `WindowAndHostedServicesFlow` 构造 `WorkspaceRecoveryHost`：
```csharp
var recoveryHost = new WorkspaceRecoveryHost(
    sp.GetRequiredService<ITraceSessionService>(),
    sp.GetRequiredService<ReplayViewModel>(),
    sp.GetRequiredService<TraceSessionLibrary>(),
    new Sha256WorkspaceContentHasher());
```
> `TraceSessionLibrary` 在 DI 中是否注册为可从 `sp` 解析？执行时检查；若注册为具体路径参数，按现有注册构造（`TraceSessionLibrary` 构造需要默认路径 + logger）。`ReplayViewModel` 是单例注册（`AppHostBuilder`），可从 `sp` 解析。

- `SharedEvidenceNotMigrated`：在协调器应用 UseAsNew 迁移时：
```csharp
if (migration is not null && _currentDocument?.SharedEvidence is not null)
    warnings.Add("SharedEvidenceNotMigrated");
```

- [ ] **Step 5: 运行定向测试**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceResourceChoiceTests|FullyQualifiedName~WorkspaceCoordinatorTests|FullyQualifiedName~WorkspaceCommandTests"`
Expected: PASS。

- [ ] **Step 6: 反向验证（按 spec §8.5 逐行执行并记录）**

对每一行：先确认目标测试绿；做最小破坏；跑目标测试确认变红；还原并确认绿。**还原必须用唯一锚点**（避免子串撞车）。记录到 `.superpowers/sdd/2026-12-04-workspace-resources/reverse-verification.md`，每行包含：破坏锚点（file:line + 原文）、命令、红色断言、还原后结果。

| # | 破坏点 | 目标测试 |
|---|---|---|
| 1 | locator ID 冲突分支改为 fallback 指纹 | `WorkspaceSourceLocatorTests.Locate_Matrix`（`id-conflict-no-fallback` 行） |
| 2 | `CommitStaged` 中插入一次 `_registry.LoadAsync` | `WorkspaceStagingTests.Commit_Stage_Performs_Zero_Load_Calls` |
| 3 | `ReplaceAll` 不回滚 / 注入 swap 后异常 | `WorkspaceCoordinatorTests.Commit_Post_Swap_State_Failure_Enters_PartialRestore` |
| 4 | overlay 强制 `Origin=Live` | `WorkspaceResourceOverlayTests.Overlay_Does_Not_Apply_Live_To_Unrestored_Item` 与二次 Load 用例 |
| 5 | SaveAs 保留原路径 / 未知 kind 走原文 | 五个 SaveAs 用例 |
| 6 | `MarkLayoutDirty` 不忽略 `AwaitingResourceChoices` | `AwaitingResourceChoices_Does_Not_Mark_Dirty_Or_Advance_Revision` |
| 7 | `WorkspaceSession.NewPersistedSourceId` 每次返回新 GUID（不复用） | `WorkspaceSourceIdentityTests.Assign_Reuses_Existing_Id_When_BundleSourceId_And_Fingerprint_Match` |

- [ ] **Step 7: 验收核对**

逐条对照 9b spec §8.1–§8.4 的测试清单，勾选已实现项；未实现项必须写明原因与归属（例如 UDS/Signal 只做定位不接管加载）。把核对结果写入 `.superpowers/sdd/2026-12-04-workspace-resources/acceptance.md`，明确“9b 通过 ≠ §8 完整”。

- [ ] **Step 8: Commit**

```bash
git add src/PeakCan.Host.App/Views/Workspace/ \
        src/PeakCan.Host.App/AppShell.Workspace.cs \
        src/PeakCan.Host.App/Workspace/Layout/WorkspaceCoordinator.cs \
        src/PeakCan.Host.App/Composition/AppHostBuilder/WindowAndHostedServicesFlow.cs \
        tests/PeakCan.Host.App.Tests/Workspace/WorkspaceResourceChoiceTests.cs
git commit -m "feat(workspace): wire resource recovery UX and acceptance checks"
```

---

