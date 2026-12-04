using System.IO;
using System.Text.Json.Nodes;
using FluentAssertions;
using PeakCan.Host.App.Workspace.Recovery;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class WorkspaceResourcePlanTests : IDisposable
{
    // brief 原文是 dummy 的 "sha256:aaa..."，但 PlanOk/相对路径用例都要求
    // File("ok.asc") 写入的 "payload" 被判为 Ok；因此这里必须是 "payload"
    // 的真实 SHA-256，否则测试与算法自相矛盾（见任务报告）。
    private const string FpA = "sha256:" + "239f59ed55e737c77147cf55ad0c1b030b6d7ee748a7426952f9b852d5a935e5";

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
        // 计划阶段只读：binding 不得被重写或自动换主源。
        plan.Bindings.Single().Binding.Should().BeSameAs(parse.Bindings.Single());
        plan.Bindings.Single().Binding.ResourceId.Should().Be("r1");
        plan.Bindings.Single().Binding.PersistedSourceId.Should()
            .Be("src:11111111-1111-1111-1111-111111111111");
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
    public async Task Plan_Marks_Empty_Path_Unresolved_With_Warning()
    {
        var parse = new WorkspaceResourceParseResult(
            [Resource("nopath", "", FpA)], [], [], []);

        var plan = await WorkspaceRestorePlanner.PlanAsync(
            parse, Path.Combine(_dir, "ws.pcworkspace.json"), new Sha256WorkspaceContentHasher(),
            new Dictionary<string, IReadOnlyList<WorkspaceLocatorCandidate>>());

        var status = plan.Resources.Single();
        status.State.Should().Be(WorkspaceResourceState.Unresolved);
        status.ResolvedPath.Should().BeNull();
        plan.Warnings.Should().Contain("ResourcePathMissing:nopath");
    }

    [Fact]
    public async Task Plan_Maps_Hash_Read_Failure_To_Missing_Without_Fingerprint()
    {
        File("unreadable.asc");
        var parse = new WorkspaceResourceParseResult(
            [Resource("r1", "unreadable.asc", FpA)], [], [], []);

        var plan = await WorkspaceRestorePlanner.PlanAsync(
            parse, Path.Combine(_dir, "ws.pcworkspace.json"), new ThrowingHasher(),
            new Dictionary<string, IReadOnlyList<WorkspaceLocatorCandidate>>());

        var status = plan.Resources.Single();
        status.State.Should().Be(WorkspaceResourceState.Missing);
        status.ActualFingerprint.Should().BeNull();
        status.Detail.Should().Be("hash failed");
    }

    [Fact]
    public async Task SameDbc_DifferentInput_DoesNotMatch()
    {
        // 硬编码内容 "same-dbc-new" 的 SHA-256：同时验证指纹计算精确性。
        const string actual =
            "sha256:c03b35e3562498e5a9dc5b190238b40be45a1fb754754f3a100fc6324642ef11";
        const string stale = "sha256:" + "1111111111111111111111111111111111111111111111111111111111111111";
        File("same.dbc", "same-dbc-new");
        var resource = new WorkspaceResourceEntry(
            "r1", WorkspaceResourceKind.Dbc, "dbc", "same.dbc", "relative",
            stale, null, [], new JsonObject());
        var binding = new WorkspaceSessionBinding(
            "r1", "trace.viewer", WorkspaceSourceDomain.TraceViewer, "TraceViewer",
            "src:11111111-1111-1111-1111-111111111111", "bundle-old", stale, 0,
            null, null, null, new JsonObject());
        var parse = new WorkspaceResourceParseResult([resource], [binding], [], []);
        var candidates = new Dictionary<string, IReadOnlyList<WorkspaceLocatorCandidate>>
        {
            [binding.Key] =
                [new WorkspaceLocatorCandidate("runtime-candidate", "bundle-new", actual, 0)],
        };

        var plan = await WorkspaceRestorePlanner.PlanAsync(
            parse, Path.Combine(_dir, "ws.pcworkspace.json"),
            new Sha256WorkspaceContentHasher(), candidates);

        // 同一路径、内容不同 → Changed；实际指纹必须精确等于内容 SHA-256。
        var status = plan.Resources.Single();
        status.State.Should().Be(WorkspaceResourceState.Changed);
        status.ActualFingerprint.Should().Be(actual);

        // bundleSourceId 不同且指纹不同 → 不得 Matched，不得返回候选 id。
        var located = plan.Bindings.Single();
        located.Outcome.Should().Be(WorkspaceLocatorOutcome.Unresolved);
        located.RuntimeSourceId.Should().BeNull();
        located.CandidateIds.Should().BeEmpty();

        // bundleSourceId 为空时同样不得因同路径/同名而匹配。
        var locatorless = binding with { BundleSourceId = null };
        var again = WorkspaceSourceLocator.Locate(locatorless, candidates[binding.Key]);
        again.Outcome.Should().NotBe(WorkspaceLocatorOutcome.Matched);
        again.RuntimeSourceId.Should().BeNull();
    }

    [Fact]
    public async Task Plan_Forces_Unknown_Source_Domain_Unresolved_Even_With_Matching_Candidate()
    {
        const string persisted = "src:11111111-1111-1111-1111-111111111111";
        var parse = new WorkspaceResourceParseResult(
            [], [Binding("r1", persisted, domain: WorkspaceSourceDomain.Unknown)], [], []);
        var candidates = new Dictionary<string, IReadOnlyList<WorkspaceLocatorCandidate>>
        {
            ["binding:Unknown:" + persisted] = [new WorkspaceLocatorCandidate("rA", "b1", FpA, 0)],
        };

        var plan = await WorkspaceRestorePlanner.PlanAsync(
            parse, Path.Combine(_dir, "ws.pcworkspace.json"), new Sha256WorkspaceContentHasher(),
            candidates);

        var status = plan.Bindings.Single();
        status.Outcome.Should().Be(WorkspaceLocatorOutcome.Unresolved);
        status.RuntimeSourceId.Should().BeNull();
        status.CandidateIds.Should().BeEmpty();
        plan.Warnings.Should().Contain(w => w.Contains("UnknownSourceDomain", StringComparison.Ordinal));
    }

    [Fact]
    public void Plan_Sync_Forces_Unknown_Source_Domain_Unresolved()
    {
        const string persisted = "src:22222222-2222-2222-2222-222222222222";
        var parsed = new WorkspaceResourceParseResult(
            [], [Binding(null!, persisted, domain: WorkspaceSourceDomain.Unknown)], [], []);
        var candidates = new Dictionary<string, IReadOnlyList<WorkspaceLocatorCandidate>>
        {
            ["binding:Unknown:" + persisted] = [new WorkspaceLocatorCandidate("rA", "b1", FpA, 0)],
        };

        var plan = WorkspaceRestorePlanner.Plan(parsed, _dir, candidates);

        plan.Bindings.Single().Outcome.Should().Be(WorkspaceLocatorOutcome.Unresolved);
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

    // 补充用例（brief 未列出）：已知资源但没有任何 binding 时，必须与其他
    // UseAsNew 资源一起在分配之前失败，不能先给排在前面的资源分配 id 再报错。
    [Fact]
    public void Validate_UseAsNew_Checks_Every_Resource_Before_Allocating()
    {
        var parsed = new WorkspaceResourceParseResult(
            [Resource("r1", "ok.asc", FpA), Resource("r2", "ok.asc", FpA)],
            [Binding("r1", "src:11111111-1111-1111-1111-111111111111")], [], []);
        var plan = WorkspaceRestorePlanner.Plan(parsed, _dir,
            new Dictionary<string, IReadOnlyList<WorkspaceLocatorCandidate>>());
        var decisions = new WorkspaceDecisionSet(
            [new WorkspaceResourceDecision("r1", WorkspaceDecisionKind.UseAsNew, null),
             new WorkspaceResourceDecision("r2", WorkspaceDecisionKind.UseAsNew, null)], []);

        var (migration, errors) = WorkspaceDecisionPlanner.Validate(
            plan, decisions, parsed.Bindings, () => throw new InvalidOperationException("must not allocate"));

        migration.Should().BeNull();
        errors.Should().Contain(e => e.Contains("r2", StringComparison.Ordinal));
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

    [Fact]
    public void Validate_UseAsNew_Preserves_Unknown_Binding_Fields()
    {
        var binding = Binding("r1", "src:11111111-1111-1111-1111-111111111111") with
        {
            Raw = new JsonObject { ["futureField"] = "keep-me" },
        };
        var parsed = new WorkspaceResourceParseResult(
            [Resource("r1", "ok.asc", FpA)], [binding], [], []);
        var plan = WorkspaceRestorePlanner.Plan(parsed, _dir,
            new Dictionary<string, IReadOnlyList<WorkspaceLocatorCandidate>>());
        var decisions = new WorkspaceDecisionSet(
            [new WorkspaceResourceDecision("r1", WorkspaceDecisionKind.UseAsNew, null)], []);

        var (migration, errors) = WorkspaceDecisionPlanner.Validate(
            plan, decisions, parsed.Bindings, () => "src:33333333-3333-3333-3333-333333333333");

        errors.Should().BeEmpty();
        var updated = migration!.Bindings.Single().Updated;
        updated.PersistedSourceId.Should().Be("src:33333333-3333-3333-3333-333333333333");
        updated.ToJson()["futureField"]!.GetValue<string>().Should().Be("keep-me");
        updated.Raw.Should().NotBeSameAs(binding.Raw,
            "迁移必须复制原始条目，不能与原 binding 共享可变 JSON");
    }

    /// <summary>模拟读取失败：planner 必须降级为 Missing，而不是抛出或写空指纹。</summary>
    private sealed class ThrowingHasher : IWorkspaceContentHasher
    {
        public Task<string?> ComputeAsync(string path, CancellationToken ct = default)
            => throw new IOException("hash failed");
    }
}
