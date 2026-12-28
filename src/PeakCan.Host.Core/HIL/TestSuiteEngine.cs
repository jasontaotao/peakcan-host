using System.Diagnostics;
using System.Globalization;
using System.Text;
using PeakCan.Host.Core.HIL.Contracts;
using PeakCan.Host.Core.HIL.Expressions;
using PeakCan.Host.Core.HIL.Setup;
using PeakCan.Host.Core.HIL.StepExecutor;
using PeakCan.HIL.Core.HIL;
using PeakCan.HIL.Core.HIL.Expressions;

namespace PeakCan.Host.Core.HIL;

/// <summary>
/// Test suite execution engine. Orchestrates TestCase execution lifecycle:
/// Suite Setup -> [Case Setup -> Steps -> Case Teardown] x N -> Suite Teardown.
///
/// v11 H1（§8.2）：删快路径，单解释器路径。所有 suite（含无控制流）统一走
/// <see cref="ExecuteStepListAsync"/> 递归解释器；非控制流 suite 递归退化为扁平循环。
/// <see cref="ExecuteLeafAsync"/> 是唯一叶执行路径（行为逐字保留原 for 循环体）。
/// </summary>
public sealed class TestSuiteEngine
{
    private readonly IFixtureResolver _fixtureResolver;
    private readonly IReadOnlyDictionary<TestCaseStepKind, IStepExecutor> _executors;
    private readonly ExpressionEvaluator _evaluator = new();
    // §3 dtcPresent(code) 预查注入：null（Cli/trace 场景）时 dtcPresent 不可用 → UNKNOWN_FUNCTION → 条件 Failed。
    private readonly Contracts.IUdsSession? _uds;

    /// <summary>Loop 步骤硬上限（LoopStep 无 MaxIterations 字段，用常量兜底防死循环，§8.3）。</summary>
    private const int MaxLoopIterations = 100_000;

    /// <summary>
    /// 项 2（2026-09-17）：当前作用通道的引用容器。每次 ExecuteAsync 新建一个实例，
    /// 传给 StepScopeFactory 的 currentChannelProvider（secoc 表达式按它解析统计）；
    /// ExecuteStepListAsync 在每步执行前设置 Current = 该步的 TargetChannel。
    /// 用引用容器而非裸字段：TestSuiteEngine 可并发跑多个 suite，不共享实例状态。
    /// </summary>
    private sealed class ChannelContext
    {
        public string? Current;
        public HilStepTimeline? Timeline;
        public Func<string?> Provider => () => Current;
    }

    /// <summary>
    /// 读取步骤声明的目标通道（TargetChannel）。带该属性的 StepParameters 类型返回其值，
    /// 其余（if/while/loop/assign/delay/comment 等）→ null（该步骤 secoc 表达式走默认通道）。
    /// 用反射读取（缓存 PropertyInfo）：避免在 host 侧枚举 16 个步骤类型，hil-core 零改动；
    /// 表达式求值是 step 级低频操作，反射开销可忽略。
    /// </summary>
    private static string? GetStepTargetChannel(TestCaseStep step)
    {
        var type = step.Parameters.GetType();
        if (!s_targetChannelProps.TryGetValue(type, out var prop))
        {
            prop = type.GetProperty("TargetChannel",
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            s_targetChannelProps.TryAdd(type, prop);
        }
        return prop?.GetValue(step.Parameters) as string;
    }

    private static FaultAction? GetFaultAction(TestCaseStep step) => step.Parameters is InjectFaultStep p
        ? new FaultAction(p.FaultType, p.Direction, p.TargetChannel)
        : null;

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, System.Reflection.PropertyInfo?>
        s_targetChannelProps = new();

    public TestSuiteEngine(IFixtureResolver fixtureResolver, IEnumerable<IStepExecutor> executors, Contracts.IUdsSession? uds = null)
    {
        _fixtureResolver = fixtureResolver;
        _executors = executors.ToDictionary(e => e.Kind);
        _uds = uds;
    }

    public async Task<TestSuiteResult> ExecuteAsync(
        TestSuite suite,
        Contracts.IAssertionContext ctx,
        TestSuiteConfig config,
        IProgress<TestProgress>? progress = null,
        Contracts.IHilFrameSinkFactory? sinkFactory = null,
        // B2-R1：帧统计注入（可空）。null 时 frameCount/frameSeen/elapsedMs 在求值器侧
        // 退化为 UNKNOWN_FUNCTION（Cli 场景可接受）；HilRunnerService 注入真实 collector。
        IFrameStatistics? frameStats = null,
        CancellationToken externalCt = default)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        if (suite.TimeoutMs > 0) linkedCts.CancelAfter(suite.TimeoutMs);
        var linkedCt = linkedCts.Token;

        var caseResults = new List<TestCaseResult>();
        var suiteStopwatch = Stopwatch.StartNew();

        // Empty suite: return early
        if (suite.Cases.Count == 0)
        {
            return new TestSuiteResult(suite.Name, 0, 0, 0, 0, 0,
                Array.Empty<string>(), Array.Empty<TestCaseResult>());
        }

        suiteStopwatch.Stop(); // Will be restarted properly below
        suiteStopwatch.Restart();

        // 项 2：每次 ExecuteAsync 新建当前通道容器（多 suite 并发不共享）。
        var channelCtx = new ChannelContext();

        // Suite Fixtures
        var suiteFixtures = ResolveFixtures(suite.SuiteFixtureKeys);
        var setupFailures = new List<string>();
        foreach (var fixture in suiteFixtures)
        {
            try { await fixture.SetupAsync(ctx, linkedCt); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                setupFailures.Add($"Setup failed: {ex.Message}");
            }
        }

        bool suiteSetupFailed = setupFailures.Count > 0 && !config.ContinueAfterSetupFailure;

        // Cases
        if (!suiteSetupFailed)
        {
            int caseIndex = 0;
            foreach (var caseModel in suite.Cases)
            {
                if (caseIndex > 0 && (externalCt.IsCancellationRequested || linkedCt.IsCancellationRequested))
                    break;

                // 用例级故障隔离：开始前清理残留故障（在 ResetPerCase 之前），
                // 结束后无论成功/失败/取消都必须清理；清理失败则中止整个 run。
                var before = TryClearFaults(ctx);
                if (before is not null)
                {
                    caseResults.Add(FailedCase(caseModel, before));
                    break;
                }

                TestCaseResult caseResult;
                string? after;
                try
                {
                    caseResult = await ExecuteCaseAsync(
                        caseModel, ctx, config, caseIndex,
                        sinkFactory, frameStats, suite.Parameters, linkedCt, externalCt,
                        channelCtx);
                }
                finally
                {
                    after = TryClearFaults(ctx);
                }

                if (after is not null)
                {
                    caseResults.Add(caseResult with
                    {
                        Passed = false,
                        FailureReason = $"Fault cleanup failed; aborting run: {after}"
                    });
                    break;
                }

                caseResults.Add(caseResult);

                progress?.Report(new TestProgress(caseIndex + 1, suite.Cases.Count, caseModel.Name));

                if (externalCt.IsCancellationRequested || linkedCt.IsCancellationRequested)
                    break;

                if (!caseResult.Passed && config.FailurePolicy == FailurePolicy.StopSuiteOnFailure)
                    break;

                caseIndex++;
            }
        }

        // Suite Teardown (always, reverse order)
        foreach (var fixture in suiteFixtures.Reverse())
        {
            try { await fixture.TeardownAsync(ctx, CancellationToken.None); }
            catch (Exception) { /* log, don't mask */ }
        }

        suiteStopwatch.Stop();

        return new TestSuiteResult(
            SuiteName: suite.Name,
            TotalCases: suite.Cases.Count,
            PassedCases: caseResults.Count(r => r.Passed),
            FailedCases: caseResults.Count(r => !r.Passed),
            SkippedCases: suite.Cases.Count - caseResults.Count,
            ElapsedMs: (int)suiteStopwatch.ElapsedMilliseconds,
            SetupFailures: setupFailures.AsReadOnly(),
            CaseResults: caseResults.AsReadOnly());
    }

    /// <summary>
    /// 清理上下文持有的全部故障规则。返回 null = 成功或上下文不支持故障注入；
    /// 返回非 null = 清理失败的中文原因（调用方必须中止 run，不得静默继续）。
    /// </summary>
    private static string? TryClearFaults(Contracts.IAssertionContext ctx)
    {
        if (ctx is not IFaultInjectionContext faultCtx)
            return null;
        try
        {
            faultCtx.ClearFaults(null);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return $"故障清理失败：{ex.Message}";
        }
    }

    private static TestCaseResult FailedCase(TestCase testCase, string reason)
        => new(
            TestCaseId: testCase.Id,
            TestCaseName: testCase.Name,
            Passed: false,
            FailureReason: $"Fault cleanup failed; aborting run: {reason}",
            ElapsedMs: 0,
            TotalSteps: 0,
            PassedSteps: 0,
            FailedSteps: 0,
            SkippedSteps: 0,
            CommentSteps: 0,
            StepResults: Array.Empty<StepResult>());

    // CA1068 例外：channelCtx 追加在两 CT 之后（实现细节透传，非 API 契约），
    // 项目无全局 disable 时用 pragma 局部压制（与仓库既有 CA 例外惯例一致）。
#pragma warning disable CA1068 // CancellationToken 参数应放在最后
    private async Task<TestCaseResult> ExecuteCaseAsync(
        TestCase testCase, Contracts.IAssertionContext ctx, TestSuiteConfig config, int caseIndex,
        Contracts.IHilFrameSinkFactory? sinkFactory, IFrameStatistics? frameStats,
        IReadOnlyDictionary<string, ParameterValue>? suiteParams, CancellationToken ct, CancellationToken externalCt,
        ChannelContext channelCtx)
    {
        // 清空步骤间变量，防止上一 case 拋留值污染（review M-1）：
        // case A 的 ReadDid 写入 did_0xF190，case B 的 AssertDidValue 若读到残留会产生假阳性
        (ctx as IStepVariableStore)?.Variables.Clear();
        // per-case SecOC 统计清零（spec Rev7）：secocRejected(id) 累计计数不得跨 case 泄漏，
        // 否则上一 case 的拒绝会让下一 case 的攻击断言假通过（同 M-1 变量污染同类问题）。
        // Rev9 结构化强制：若 context 透出 SecOC 统计却不实现 IPerCaseReset，复位会静默 no-op
        // 并重新引入假通过——此处直接 fail-loud，而非依赖 SecOcStatsReset 的事后兜底。
        if (ctx is ISecOcStatsSource { SecOcStats: not null } && ctx is not IPerCaseReset)
            throw new InvalidOperationException(
                $"Assertion context '{ctx.GetType().Name}' exposes SecOC statistics but does not implement " +
                "IPerCaseReset; per-case reset would be a silent no-op and re-introduce the attack-suite false-pass.");
        (ctx as IPerCaseReset)?.ResetPerCase();

        var stepResults = new List<StepResult>();
        var caseStopwatch = Stopwatch.StartNew();
        // async 方法不能用 ref，用可变 holder 传播 StopCase 失败原因到 case 级聚合
        var failure = new FailureCtx();

        // Merge global + case-specific fixtures
        var globalFixtures = ResolveFixtures(testCase.CaseFixtureKeys ?? Array.Empty<string>());
        var allFixtures = globalFixtures.ToList();

        // Case Setup
        foreach (var fixture in allFixtures)
        {
            try { await fixture.SetupAsync(ctx, ct); }
            catch (OperationCanceledException)
            {
                failure.Reason = externalCt.IsCancellationRequested ? "已取消" : "套件超时";
                break;
            }
            catch (Exception ex)
            {
                failure.Reason = $"Setup failed: {ex.Message}";
                break;
            }
        }

        // Case log sink: setup 成功之后挂载（P6），steps 之前
        Contracts.IHilFrameSink? sink = null;
        if (failure.Reason is null && ctx is Contracts.IHasFrameSink hasSink && sinkFactory is not null)
        {
            sink = sinkFactory.Create(testCase.Name, caseIndex);
            channelCtx.Timeline = sink?.Timeline;
            hasSink.SetFrameSink(sink);
        }

        // B2-R1：caseStart = frameStats?.Now ?? 0。frameStats=null 时 caseStart 无意义（FunctionRegistry=null）
        long caseStart = frameStats?.Now ?? 0;

        try
        {
            // Steps (only if setup succeeded) —— 移入 try；finally 负责 sink 拆除（P3）
            if (failure.Reason is null)
            {
                // 构造 StepScope（v11.1 Ruling 1：host 注入 core StepScope）。
                // ctx 不实现 IStepVariableStore 时 store=null → Variables 层为 null（${name} 退化为 Undefined，
                // 非控制流 suite 不用表达式，无影响）。
                // §3 dtcPresent 预查 set（case 级；_uds=null 时 null → dtcPresent 不可用 → UNKNOWN_FUNCTION）
                var dtcPresentSet = _uds is null ? null : new HashSet<uint>();
                // 项 2：resolver 经 ISecOcStatsSource 按通道名取统计；currentChannelProvider
                // 读 ChannelContext（每步执行前设置）——表达式自动跟随步骤 TargetChannel。
                var scope = StepScopeFactory.Create(
                    ctx, ctx as IStepVariableStore, frameStats, caseStart,
                    suiteParams: suiteParams, caseParams: testCase.Parameters,
                    dtcPresentSet: dtcPresentSet,
                    secocStatsResolver: (c, channel) => (c as Contracts.ISecOcStatsSource)?.SecOcStatsFor(channel),
                    currentChannelProvider: channelCtx.Provider);

                // v11 H1：单解释器路径。非控制流 suite 递归退化为扁平循环（顶层步骤列表，无嵌套 body）。
                await ExecuteStepListAsync(
                    testCase.Steps, scope, ctx,
                    containerStepIndex: null, pathPrefix: null,
                    config, stepResults, iteration: null,
                    frameStats, caseStart, failure, dtcPresentSet, ct,
                    channelCtx);
            }
            }
            catch (OperationCanceledException)
            {
                failure.Reason ??= externalCt.IsCancellationRequested ? "已取消" : "套件超时";
            }
        finally
        {
            // P3: 排空在途帧 → detach → Dispose，顺序不可颠倒
            if (ctx is Contracts.IHasFrameSink hasSink2 && sink is not null)
            {
                await hasSink2.WaitForFrameDrainAsync(CancellationToken.None);
                hasSink2.SetFrameSink(null);
            }
            channelCtx.Timeline?.Complete(stepResults);
            channelCtx.Timeline = null;
            sink?.Dispose();
        }

        // Case Teardown (always, reverse order) —— finally 之后保持不动
        for (int i = allFixtures.Count - 1; i >= 0; i--)
        {
            var fixture = allFixtures[i];
            try { await fixture.TeardownAsync(ctx, CancellationToken.None); }
            catch (Exception ex)
            {
                failure.Reason = (failure.Reason ?? "") + $"; Teardown failed: {ex.Message}";
            }
        }

        caseStopwatch.Stop();

        // Aggregate
        int passedSteps = stepResults.Count(r => r.Status == StepStatus.Passed);
        int failedSteps = stepResults.Count(r => r.Status == StepStatus.Failed);
        int skippedSteps = stepResults.Count(r => r.Status == StepStatus.Skipped);
        int commentSteps = stepResults.Count(r => r.Status == StepStatus.Comment);
        int totalExecutable = passedSteps + failedSteps + skippedSteps;

        bool passed = failure.Reason is null && stepResults.All(r => r.Status != StepStatus.Failed);

        return new TestCaseResult(
            TestCaseId: testCase.Id,
            TestCaseName: testCase.Name,
            Passed: passed,
            FailureReason: passed ? null : failure.Reason ?? $"Steps failed: {failedSteps}",
            ElapsedMs: (int)caseStopwatch.ElapsedMilliseconds,
            TotalSteps: totalExecutable,
            PassedSteps: passedSteps,
            FailedSteps: failedSteps,
            SkippedSteps: skippedSteps,
            CommentSteps: commentSteps,
            StepResults: stepResults.AsReadOnly());
    }

    // ─────────────────────────────────────────────────────────────────────
    //  v11 H1 单解释器路径：ExecuteStepListAsync（递归）+ ExecuteLeafAsync
    // ─────────────────────────────────────────────────────────────────────

    /// <summary>
    /// 递归解释器：遍历步骤列表，按 kind 分派。
    /// - 叶步骤（非控制流）→ <see cref="ExecuteLeafAsync"/>
    /// - Comment → 原样 StepResult
    /// - If/Repeat/Loop/Assign → 解释执行（body 递归）
    /// - StopCaseOnFailure：叶失败 → 跳过当前列表剩余兄弟（补 Skipped）+ break（§6.5 M2：
    ///   只中断当前列表，外层继续）
    /// </summary>
    /// <param name="containerStepIndex">当前列表所属容器的顶层 StepIndex（null=顶层列表，每步用自身 index）。</param>
    /// <param name="pathPrefix">父路径前缀（null=顶层，顶层叶 Path=null 向后兼容旧 JSON）。</param>
    /// <param name="iteration">外层循环当前次（null=非循环上下文）。</param>
    /// <param name="failure">可变失败追踪器（async 方法不能用 ref，用引用类型 holder 传播 StopCase 失败原因到 case 级聚合）。</param>
    private async Task ExecuteStepListAsync(
        IReadOnlyList<TestCaseStep> steps,
        StepScope scope,
        Contracts.IAssertionContext ctx,
        int? containerStepIndex,
        string? pathPrefix,
        TestSuiteConfig config,
        List<StepResult> stepResults,
        int? iteration,
        IFrameStatistics? frameStats,
        long caseStart,
        FailureCtx failure,
        // §3 dtcPresent 预查 set 透传（case 级，if/while 条件求值前引擎预查填 active DTC codes）
        HashSet<uint>? dtcPresentSet,
        CancellationToken ct,
        ChannelContext? channelCtx)
    {
        for (int i = 0; i < steps.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var step = steps[i];

            // 项 2：设置当前作用通道为该步的 TargetChannel（叶步骤有；容器步骤无 → null → 默认通道）。
            // secoc 表达式在该步的参数/条件求值时经 currentChannelProvider 读到它。
            if (channelCtx is not null)
                channelCtx.Current = GetStepTargetChannel(step);

            // ⑤ StepIndex/Path 填充规则：
            // - StepIndex = 外层透传的顶层 index（递归进 body 时不递增，body 内所有叶共享外层容器的 StepIndex）
            // - Path = 父 Path + "." + body 内序号（顶层叶 Path=null，向后兼容旧 JSON）
            int stepIndex = containerStepIndex ?? i;
            // pathSegment：当前步骤的路径段。顶层（pathPrefix=null）→ 顶层叶/容器的 recordedPath=null，
            // 但其 body 子步骤的 pathPrefix = i.ToString()（如顶层 index 1 的 If → body 子 Path="1.0"）
            string? recordedPath = pathPrefix is null ? null : $"{pathPrefix}.{i}";
            string? childPathPrefix = pathPrefix is null ? i.ToString(CultureInfo.InvariantCulture) : recordedPath;

            // ── Comment：原样记录（不计入通过/失败）──
            if (step.Kind == TestCaseStepKind.Comment)
            {
                stepResults.Add(new StepResult(stepIndex, step.Kind, step.Label, StepStatus.Comment,
                    $"Comment: {((CommentStep)step.Parameters).Text}", null, null, 0)
                { Path = recordedPath, Iteration = iteration });
                continue;
            }

            var boundary = channelCtx?.Timeline?.Begin((ctx as IHasFrameSink)?.GetStepHandle(channelCtx.Current));

            // ── Assign：求值 Expression → 写 Variables[Assign]（无 CAN I/O）──
            if (step.Kind == TestCaseStepKind.Assign)
            {
                var assignParams = (AssignStep)step.Parameters;
                var eval = _evaluator.Evaluate(assignParams.Expression, scope);
                StepResult assignResult;
                if (eval.IsSuccess)
                {
                    // 写入 IStepVariableStore.Variables（ctx 不实现时为 no-op）。
                    // Undefined 结果 ToObject 返回 null；Dictionary<string,object> 允许 null 值，
                    // 读回经 ConvertObjectToExpressionValue(null) → Undefined（§5.5 一等值）。
                    var assignValue = ToObject(eval.Value);
                    if (ctx is IStepVariableStore store)
                        store.Variables[assignParams.Assign] = assignValue!;
                    assignResult = new StepResult(stepIndex, step.Kind, step.Label, StepStatus.Passed,
                        $"Assigned {assignParams.Assign} = {eval.Value}",
                        ActualValue: eval.Value.ToString(), null, 0)
                    { Path = recordedPath, Iteration = iteration };
                }
                else
                {
                    assignResult = new StepResult(stepIndex, step.Kind, step.Label, StepStatus.Failed,
                        $"Assign expression error: {eval.Error.Message}", null, null, 0)
                    { Path = recordedPath, Iteration = iteration };
                }
                boundary?.End(assignResult);
                stepResults.Add(assignResult);
                // Assign 写入后刷新 scope.Variables，使后续 ${name} 引用能读到（§7 读穿透）
                scope = RefreshScope(scope, ctx);
                // Assign 失败 + StopCase → 跳过剩余兄弟
                if (!assignResult.Passed && config.FailurePolicy == FailurePolicy.StopCaseOnFailure)
                {
                    RecordStopCaseSkip(steps, i + 1, pathPrefix, containerStepIndex, iteration, stepResults, ct);
                    if (failure.Reason is null) failure.Reason = $"Step {stepIndex} failed: {assignResult.Message}";
                    break;
                }
                continue;
            }

            // ── If：求值 condition → true 走 Body / false 走 ElseBody（§5.5 undefined 语义）──
            if (step.Kind == TestCaseStepKind.If)
            {
                var ifParams = (IfStep)step.Parameters;
                // §3 dtcPresent 预查：if 条件含 dtcPresent → 预查 ReadDtcInformation(0xFF) 填 set
                string? dtcPrefillError = null;
                if (_uds is not null && dtcPresentSet is not null && ContainsDtcPresentCall(ifParams.Condition))
                    dtcPrefillError = await PrefillDtcPresentAsync(dtcPresentSet, ct);
                var (condOk, branchTrue, condWarning, condError) = dtcPrefillError is not null
                    ? (false, false, null, dtcPrefillError)
                    : EvaluateIfCondition(ifParams.Condition, scope);

                StepResult ifContainer;
                int childrenStart = stepResults.Count;
                // §6.5 M2：区分容器自身失败 vs body 子失败传播。
                // 容器自身失败（condition error / non-bool / parse error）→ 顶层 StopCase 该跳；
                // body 子失败传播（容器 Failed 因子步骤 Failed）→ 顶层 StopCase 不跳（If 之后继续）。
                bool containerOwnFailure = false;

                if (!condOk)
                {
                    // 条件求值错误（非 undefined 单引用）→ 容器自身失败
                    containerOwnFailure = true;
                    ifContainer = new StepResult(stepIndex, step.Kind, step.Label, StepStatus.Failed,
                        $"if condition error: {condError}", null, null, 0)
                    { Path = recordedPath, Iteration = iteration };
                    stepResults.Add(ifContainer);
                }
                else
                {
                    // 选择分支并递归执行 body
                    var body = branchTrue ? ifParams.Body : ifParams.ElseBody;
                    if (body is { Count: > 0 })
                    {
                        await ExecuteStepListAsync(body, scope, ctx,
                            containerStepIndex: stepIndex, pathPrefix: childPathPrefix,
                            config, stepResults, iteration, frameStats, caseStart, failure, dtcPresentSet, ct,
                            channelCtx);
                        // body 内 Assign/ReadDid 可能写入 Variables → 刷新 scope，使后续兄弟步骤可读
                        scope = RefreshScope(scope, ctx);
                    }
                    ifContainer = BuildContainerResult(stepIndex, step.Kind, step.Label,
                        stepResults, childrenStart, "if", recordedPath, iteration,
                        warning: condWarning);
                    stepResults.Insert(childrenStart, ifContainer);
                }

                boundary?.End(ifContainer);
                // 容器失败 + StopCase：
                // - containerOwnFailure（condition error）→ 跳过剩余兄弟（容器自身失败该跳）
                // - body 子失败传播 → 不跳过（§6.5 M2：If body 内失败 → If 之后继续，不上跳）
                if (!ifContainer.Passed && config.FailurePolicy == FailurePolicy.StopCaseOnFailure && containerOwnFailure)
                {
                    RecordStopCaseSkip(steps, i + 1, pathPrefix, containerStepIndex, iteration, stepResults, ct);
                    if (failure.Reason is null) failure.Reason = $"Step {stepIndex} failed: {ifContainer.Message}";
                    break;
                }
                continue;
            }

            // ── Repeat：Fixed（Count 次）/ While（guard，每迭代 ct 检查 + MaxIterations 守卫）──
            if (step.Kind == TestCaseStepKind.Repeat)
            {
                var rp = (RepeatStep)step.Parameters;
                int childrenStart = stepResults.Count;
                string? repeatError = null;

                // B.5: MaxIterations 改为 string，提前 parse 一次供 Fixed 和 While 分支共用
                int maxIter;
                if (!int.TryParse(rp.MaxIterations, NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out maxIter))
                    repeatError = $"Repeat MaxIterations invalid: '{rp.MaxIterations}'";
                else if (maxIter <= 0)
                    repeatError = $"Repeat MaxIterations must be > 0 (got {maxIter})";

                if (repeatError is null && rp.Mode == RepeatMode.Fixed)
                {
                    int count = 1;
                    var cEval = _evaluator.Evaluate(rp.Count ?? "1", scope);
                    if (!cEval.IsSuccess) repeatError = $"Repeat count error: {cEval.Error.Message}";
                    else if (!TryToInt(cEval.Value, out count)) repeatError = $"Repeat count not integer: {cEval.Value}";

                    if (repeatError is null)
                    {
                        if (count > maxIter)
                            repeatError = $"Repeat exceeded MaxIterations {maxIter} (requested {count})";
                        else
                        {
                            for (int k = 0; k < count; k++)
                            {
                                ct.ThrowIfCancellationRequested();
                                var iterScope = WithIndexVar(scope, rp.IndexVar, ExpressionValue.FromLong(k));
                                await ExecuteStepListAsync(rp.Body, iterScope, ctx,
                                    containerStepIndex: stepIndex, pathPrefix: childPathPrefix,
                                    config, stepResults, iteration: k, frameStats, caseStart, failure, dtcPresentSet, ct,
                                    channelCtx);
                                // body 内 Assign/ReadDid 写入 Variables → 刷新 scope，使下一迭代可读
                                scope = RefreshScope(scope, ctx);
                            }
                        }
                    }
                }
                else // While
                {
                    int k = 0;
                    while (k < maxIter)
                    {
                        ct.ThrowIfCancellationRequested();
                        var iterScope = WithIndexVar(scope, rp.IndexVar, ExpressionValue.FromLong(k));
                        // §3 dtcPresent 预查（每迭代，DTC 状态会变）；失败 → repeatError 退出
                        if (_uds is not null && dtcPresentSet is not null && ContainsDtcPresentCall(rp.Condition ?? "false"))
                        {
                            var dtcErr = await PrefillDtcPresentAsync(dtcPresentSet, ct);
                            if (dtcErr is not null)
                            {
                                repeatError = dtcErr;
                                break;
                            }
                        }
                        var guard = EvaluateWhileGuard(rp.Condition ?? "false", iterScope);
                        if (!guard.Success)
                        {
                            repeatError = guard.Error;  // §5.5：while 守卫 undefined → Failed
                            break;
                        }
                        if (!guard.Value) break;  // 条件 false → 退出循环
                        await ExecuteStepListAsync(rp.Body, iterScope, ctx,
                            containerStepIndex: stepIndex, pathPrefix: childPathPrefix,
                            config, stepResults, iteration: k, frameStats, caseStart, failure, dtcPresentSet, ct,
                            channelCtx);
                        // body 内 Assign/ReadDid 写入 Variables → 刷新 scope，使下一迭代 guard 可读
                        scope = RefreshScope(scope, ctx);
                        k++;
                    }
                    if (repeatError is null && k >= maxIter && maxIter > 0)
                        repeatError = $"Repeat while did not converge within MaxIterations {maxIter}";
                }

                var repeatContainer = BuildContainerResult(stepIndex, step.Kind, step.Label,
                    stepResults, childrenStart, "repeat", recordedPath, iteration,
                    error: repeatError);
                boundary?.End(repeatContainer);
                stepResults.Insert(childrenStart, repeatContainer);

                // §6.5 M2：区分容器自身失败（repeatError≠null：count error / MaxIterations / guard undefined）
                // vs body 子失败传播。容器自身失败 → 顶层 StopCase 该跳；body 子失败传播 → 不跳。
                bool repeatOwnFailure = repeatError is not null;
                if (!repeatContainer.Passed && config.FailurePolicy == FailurePolicy.StopCaseOnFailure && repeatOwnFailure)
                {
                    RecordStopCaseSkip(steps, i + 1, pathPrefix, containerStepIndex, iteration, stepResults, ct);
                    if (failure.Reason is null) failure.Reason = $"Step {stepIndex} failed: {repeatContainer.Message}";
                    break;
                }
                continue;
            }

            // ── Loop：From→To（含）按 Step 递增，IndexVar 绑定当前值 ──
            if (step.Kind == TestCaseStepKind.Loop)
            {
                var lp = (LoopStep)step.Parameters;
                int childrenStart = stepResults.Count;
                string? loopError = null;

                var fEval = _evaluator.Evaluate(lp.From, scope);
                var tEval = _evaluator.Evaluate(lp.To, scope);
                var sEval = _evaluator.Evaluate(lp.Step, scope);
                if (!fEval.IsSuccess) loopError = $"Loop from error: {fEval.Error.Message}";
                else if (!tEval.IsSuccess) loopError = $"Loop to error: {tEval.Error.Message}";
                else if (!sEval.IsSuccess) loopError = $"Loop step error: {sEval.Error.Message}";

                // 先声明（|| 短路时编译器无法证明已赋值，初始化 0 兜底）
                double fromVal = 0, toVal = 0, stepVal = 0;
                if (loopError is null
                    && (!TryToDouble(fEval.Value, out fromVal)
                        || !TryToDouble(tEval.Value, out toVal)
                        || !TryToDouble(sEval.Value, out stepVal)))
                {
                    loopError = "Loop from/to/step not numeric";
                }

                if (loopError is null)
                {
                    if (stepVal <= 0)
                        loopError = $"Loop step must be > 0 (got {stepVal})";
                    else
                    {
                        int k = 0;
                        for (double v = fromVal; v <= toVal + 1e-9 && loopError is null; v += stepVal)
                        {
                            ct.ThrowIfCancellationRequested();
                            if (k >= MaxLoopIterations)
                            {
                                loopError = $"Loop exceeded hard limit {MaxLoopIterations}";
                                break;
                            }
                            var iterScope = WithIndexVar(scope, lp.IndexVar, ExpressionValue.FromDouble(v));
                            await ExecuteStepListAsync(lp.Body, iterScope, ctx,
                                containerStepIndex: stepIndex, pathPrefix: childPathPrefix,
                                config, stepResults, iteration: k, frameStats, caseStart, failure, dtcPresentSet, ct,
                                channelCtx);
                            // body 内 Assign/ReadDid 写入 Variables → 刷新 scope，使下一迭代可读
                            scope = RefreshScope(scope, ctx);
                            k++;
                        }
                    }
                }

                var loopContainer = BuildContainerResult(stepIndex, step.Kind, step.Label,
                    stepResults, childrenStart, "loop", recordedPath, iteration,
                    error: loopError);
                boundary?.End(loopContainer);
                stepResults.Insert(childrenStart, loopContainer);

                // §6.5 M2：区分容器自身失败（loopError≠null：from/to/step error / non-numeric / step≤0 / 硬上限）
                // vs body 子失败传播。容器自身失败 → 顶层 StopCase 该跳；body 子失败传播 → 不跳。
                bool loopOwnFailure = loopError is not null;
                if (!loopContainer.Passed && config.FailurePolicy == FailurePolicy.StopCaseOnFailure && loopOwnFailure)
                {
                    RecordStopCaseSkip(steps, i + 1, pathPrefix, containerStepIndex, iteration, stepResults, ct);
                    if (failure.Reason is null) failure.Reason = $"Step {stepIndex} failed: {loopContainer.Message}";
                    break;
                }
                continue;
            }

            // ── B.5: ${name} 插值 ──
            // 叶步骤执行前，resolve 参数中的 ${name} → 替换为实际值字符串。
            // 引擎层统一处理，executor 只需 parse 字符串到目标类型。
            var (interpStep, interpError) = TryInterpolateStep(step, scope);
            if (interpError is not null)
            {
                stepResults.Add(new StepResult(stepIndex, step.Kind, step.Label,
                    StepStatus.Failed, $"Interpolation error: {interpError}", null, null, 0));
                boundary?.End(stepResults[^1]);
                if (config.FailurePolicy == FailurePolicy.StopCaseOnFailure)
                {
                    if (failure.Reason is null) failure.Reason = $"Step {stepIndex} interpolation failed: {interpError}";
                    RecordStopCaseSkip(steps, i + 1, pathPrefix, containerStepIndex, iteration, stepResults, ct);
                    break;
                }
                continue;
            }
            step = interpStep;

            // ── 叶步骤（executor 分派）── 逐字保留原 for 循环体（executed/负测试两分支/帧捕获）
            var result = await ExecuteLeafAsync(step, ctx, stepIndex, recordedPath, iteration, boundary, ct);
            stepResults.Add(result);
            // 叶步骤可能写入 Variables（如 ReadDid）→ 刷新 scope，使后续 ${name} 可读
            scope = RefreshScope(scope, ctx);

            // FailurePolicy: StopCaseOnFailure —— 列表级：叶失败 → 跳过当前列表剩余兄弟 + break
            // （§6.5 M2：只中断当前列表，外层继续；负测试提升后的 Passed 不触发）
            if (!result.Passed && config.FailurePolicy == FailurePolicy.StopCaseOnFailure)
            {
                if (failure.Reason is null) failure.Reason = $"Step {stepIndex} failed: {result.Message}";
                RecordStopCaseSkip(steps, i + 1, pathPrefix, containerStepIndex, iteration, stepResults, ct);
                break;
            }
        }
    }

    /// <summary>
    /// 执行单个叶步骤（行为逐字保留原 for 循环体）。
    /// 负责：executor 解析 / ExecuteAsync / executed 标记 / 负测试两分支 A/B / FramesAroundFailure 捕获。
    /// 不负责：StopCase 跳过后续兄弟（列表级逻辑，在 <see cref="ExecuteStepListAsync"/>）。
    /// 返回自身的最终 StepResult（负测试 in-place 改自己经返回值带出，不改兄弟，§⑦）。
    /// </summary>
#pragma warning restore CA1068
    private async Task<StepResult> ExecuteLeafAsync(
        TestCaseStep step, Contracts.IAssertionContext ctx,
        int stepIndex, string? path, int? iteration, HilStepTimeline.Boundary? boundary, CancellationToken ct)
    {
        // executed 标记步骤是否真正经由执行器产生结果（review finding）：
        // 引擎合成的失败（No executor 配置错误 / Executor 抛异常）代表步骤从未执行，
        // 必须保持 Failed 让 case 失败，暴露真实问题；不能被负测试判定提升为 Passed
        bool executed = false;
        HilStepTraffic? traffic = null;
        StepResult result;
        if (!_executors.TryGetValue(step.Kind, out var executor))
        {
            result = new StepResult(stepIndex, step.Kind, step.Label, StepStatus.Failed,
                $"No executor for kind {step.Kind}", null, null, 0)
            { Path = path, Iteration = iteration, FaultAction = GetFaultAction(step) };
        }
        else
        {
            var stepSw = Stopwatch.StartNew();
            try
            {
                result = boundary.HasValue && executor is IMeasuredStepExecutor measured
                    ? await measured.ExecuteMeasuredAsync(step, ctx, value => traffic = value, ct)
                    : await executor.ExecuteAsync(step, ctx, ct);
                executed = true;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                result = new StepResult(stepIndex, step.Kind, step.Label, StepStatus.Failed,
                    $"Executor threw: {ex.Message}", null, null, 0)
                { Path = path, Iteration = iteration, FaultAction = GetFaultAction(step) };
            }
            stepSw.Stop();
            result = result with { StepIndex = stepIndex, ElapsedMs = (int)stepSw.ElapsedMilliseconds, Path = path, Iteration = iteration };
        }

        // ── 负测试判定（ExpectedVerdict 真值表，两分支都必须实现）──

        // 分支 A：预期 Fail + 实际 Failed + 步骤真正执行过 → 负测试通过，提升 Status 为 Passed。
        // 未执行的步骤（No executor / Executor 抛异常）不进入本分支，保持 Failed（executed==false）
        if (executed
            && step.ExpectedVerdict == ExpectedVerdict.Fail
            && result.Status == StepStatus.Failed)
        {
            result = result with
            {
                Status = StepStatus.Passed,
                WasNegatedTest = true,
                Message = $"Step {stepIndex} failed as expected (negated test): {result.Message}",
            };
        }
        // 分支 B：预期 Fail + 实际 Passed → 负测试未生效（如发错误请求却收到成功响应），
        // 必须判 Failed —— 否则核心场景"如果没返回 NRC 就是失败"会静默误判为通过
        else if (step.ExpectedVerdict == ExpectedVerdict.Fail)
        {
            result = result with
            {
                Status = StepStatus.Failed,
                Message = $"Step {stepIndex} expected failure but passed (negated test): {result.Message}",
            };
        }

        // 异常和部分执行器不回填通道，仍需按步骤声明定位，避免误拿默认通道的报文。
        if (string.IsNullOrEmpty(result.Channel) && GetStepTargetChannel(step) is { Length: > 0 } target)
            result = result with { Channel = target };
        if (result.Status == StepStatus.Failed && result.FramesAroundFailure is null && ctx is Contracts.IHasRecentFrames hasRecent)
        {
            result = result with
            {
                FramesAroundFailure = hasRecent.GetRecentFrames(result.Channel).ToList()
            };
        }

        if (boundary is { } span)
        {
            traffic ??= step.Parameters switch
            {
                AssertCycleTimeStep cycle => new(cycle.Id.Raw, cycle.Id.IsExtended),
                AssertFrameCountStep count => new(count.Id.Raw, count.Id.IsExtended),
                _ => null
            };
            span.End(result, result.WasNegatedTest ? null : traffic);
        }
        return result;
    }

    // ─────────────────────────────────────────────────────────────────────
    //  辅助：条件求值 / 容器聚合 / scope 刷新 / StopCase 跳过填充
    // ─────────────────────────────────────────────────────────────────────

    /// <summary>
    /// if 条件求值（§5.5）：
    /// - 单引用（VariableRef / SourceRef）undefined → falsy（走 else）+ warning（不 Failed）
    /// - compound 表达式遇 undefined → ExpressionError → Failed
    /// - 非 bool 结果 → Failed
    /// </summary>
    private (bool Success, bool Value, string? Warning, string? Error) EvaluateIfCondition(string condition, StepScope scope)
    {
        var parse = _evaluator.Parse(condition);
        if (parse.IsError)
            return (false, false, null, $"parse error: {parse.Error!.Message}");

        bool isSingleRef = parse.Ast is VariableRef or SourceRef;

        var eval = _evaluator.Evaluate(parse.Ast!, scope);
        if (eval.IsSuccess)
        {
            if (eval.Value.Kind == ExpressionValue.ValueKind.Bool)
                return (true, eval.Value.AsBool, null, null);
            if (eval.Value.Kind == ExpressionValue.ValueKind.Undefined && isSingleRef)
                return (true, false, "if condition reference undefined — treated as false (§5.5)", null);
            return (false, false, null, $"condition evaluated to non-boolean {eval.Value.Kind}");
        }
        return (false, false, null, eval.Error.Message);
    }

    /// <summary>
    /// while/repeat 守卫求值（§5.5）：
    /// - undefined（单引用或运算）→ Failed（消息点名缺失引用并开药方）
    /// - 非 bool → Failed
    /// </summary>
    private (bool Success, bool Value, string? Error) EvaluateWhileGuard(string condition, StepScope scope)
    {
        var parse = _evaluator.Parse(condition);
        if (parse.IsError)
            return (false, false, $"guard parse error: {parse.Error!.Message}");

        var eval = _evaluator.Evaluate(parse.Ast!, scope);
        if (eval.IsSuccess)
        {
            if (eval.Value.Kind == ExpressionValue.ValueKind.Bool)
                return (true, eval.Value.AsBool, null);
            if (eval.Value.Kind == ExpressionValue.ValueKind.Undefined)
                return (false, false, "while guard undefined: reference not initialized; add AssignStep(assign=<var>, expression=0) before the loop to initialize (§5.5)");
            return (false, false, $"guard evaluated to non-boolean {eval.Value.Kind}");
        }
        return (false, false, $"guard error: {eval.Error.Message}");
    }

    // ── §3 dtcPresent(code) 预查注入（方案 B）──────────────────────────
    // 引擎在 if/while 条件求值前 async 预查 ReadDtcInformation(0xFF)，active DTC codes
    // 填入 case 级 set，求值器侧 dtcPresent(code) 同步读 set（registry 已挂 composite）。

    /// <summary>
    /// 检测条件表达式是否含 dtcPresent 调用（决定是否触发预查，避免无谓 UDS I/O）。
    /// Parse 失败（语法错）→ false（不预查，让 EvaluateIfCondition/EvaluateWhileGuard 报 parse error）。
    /// </summary>
    private bool ContainsDtcPresentCall(string condition)
    {
        var pr = _evaluator.Parse(condition);
        if (pr.IsError) return false;
        return AstContainsDtcPresent(pr.Ast!);
    }

    private static bool AstContainsDtcPresent(AstNode node) => node switch
    {
        FunctionCall f => f.Name == "dtcPresent" || f.Arguments.Any(AstContainsDtcPresent),
        UnaryOp u => AstContainsDtcPresent(u.Operand),
        BinaryOp b => AstContainsDtcPresent(b.Left) || AstContainsDtcPresent(b.Right),
        _ => false,
    };

    /// <summary>
    /// 预查 ReadDtcInformation(0xFF) → active DTC codes（bit0 testFailed / bit2 confirmedDTC，
    /// 对齐 AssertDtcStepExecutor）填 set。成功返 null；UDS 失败返 error（调用方接通 condition Failed 通道）。
    /// </summary>
    private async Task<string?> PrefillDtcPresentAsync(HashSet<uint> set, CancellationToken ct)
    {
        try
        {
            var dtcs = await _uds!.ReadDtcInformation(0xFF, ct);
            set.Clear();
            foreach (var d in dtcs)
            {
                if ((d.Status & 0x01) != 0 || (d.Status & 0x04) != 0)
                    set.Add(d.Code);
            }
            return null;
        }
        catch (Contracts.UdsSessionException ex)
        {
            return ex.Message;
        }
    }

    /// <summary>
    /// 构造容器 StepResult（§6.5：容器不产生独立判定，聚合子步骤状态）。
    /// 子步骤已在 [childrenStart, stepResults.Count) 范围内（容器自身尚未插入）。
    /// </summary>
    private static StepResult BuildContainerResult(
        int stepIndex, TestCaseStepKind kind, string? label,
        List<StepResult> stepResults, int childrenStart, string summaryPrefix,
        string? path, int? iteration, string? warning = null, string? error = null)
    {
        var children = stepResults.Skip(childrenStart).ToList();
        bool anyFailed = children.Any(c => c.Status == StepStatus.Failed);
        int passedCount = children.Count(c => c.Status == StepStatus.Passed);
        var status = (error is not null || anyFailed) ? StepStatus.Failed : StepStatus.Passed;
        var msg = $"{summaryPrefix}: {passedCount}/{children.Count} steps passed";
        if (error is not null) msg += $"; {error}";
        else if (warning is not null) msg += $"; {warning}";
        return new StepResult(stepIndex, kind, label, status, msg, null, null, 0)
        { Path = path, Iteration = iteration };
    }

    /// <summary>
    /// StopCase 跳过：为当前列表 [from, steps.Count) 的兄弟补 Skipped StepResult。
    /// ⑤ StepIndex/Path/Iteration 与正常步骤同规则（共享容器 StepIndex、Path=父前缀.序号、Iteration 继承）。
    /// </summary>
    private static void RecordStopCaseSkip(
        IReadOnlyList<TestCaseStep> steps, int fromIndex,
        string? pathPrefix, int? containerStepIndexParam,
        int? iteration, List<StepResult> stepResults, CancellationToken ct)
    {
        for (int j = fromIndex; j < steps.Count; j++)
        {
            ct.ThrowIfCancellationRequested();
            var sib = steps[j];
            int sibStepIndex = containerStepIndexParam ?? j;
            string? sibPath = pathPrefix is null ? null : $"{pathPrefix}.{j}";
            stepResults.Add(new StepResult(sibStepIndex, sib.Kind, sib.Label, StepStatus.Skipped,
                "Skipped due to previous failure", null, null, 0)
            { Path = sibPath, Iteration = iteration, FaultAction = GetFaultAction(sib) });
        }
    }

    /// <summary>循环 IndexVar 绑定：压栈当前绑定，原 LoopIndexVar 降为 OuterLoopIndexVar（innermost wins，§7）。</summary>
    private static StepScope WithIndexVar(StepScope scope, string? indexVar, ExpressionValue value)
    {
        if (indexVar is null) return scope;
        var binding = new Dictionary<string, ExpressionValue>(1) { [indexVar] = value };
        return scope with { LoopIndexVar = binding, OuterLoopIndexVar = scope.LoopIndexVar };
    }

    /// <summary>ExpressionValue → object（写入 IStepVariableStore.Variables；与 HostDidValueResolver.ConvertObjectToExpressionValue 互逆）。</summary>
    private static object? ToObject(ExpressionValue v) => v.Kind switch
    {
        ExpressionValue.ValueKind.Double => v.AsDouble,
        ExpressionValue.ValueKind.Long => v.AsLong,
        ExpressionValue.ValueKind.Bool => v.AsBool,
        ExpressionValue.ValueKind.String => v.AsString,
        ExpressionValue.ValueKind.Bytes => v.AsBytes,
        _ => null,  // Undefined
    };

    /// <summary>ExpressionValue → double（Loop from/to/step）。</summary>
    private static bool TryToDouble(ExpressionValue v, out double result)
    {
        if (v.Kind == ExpressionValue.ValueKind.Double) { result = v.AsDouble; return true; }
        if (v.Kind == ExpressionValue.ValueKind.Long) { result = v.AsLong; return true; }
        result = 0; return false;
    }

    /// <summary>ExpressionValue → int（Repeat Count）。</summary>
    private static bool TryToInt(ExpressionValue v, out int result)
    {
        if (v.Kind == ExpressionValue.ValueKind.Long && v.AsLong >= 0 && v.AsLong <= int.MaxValue)
        { result = (int)v.AsLong; return true; }
        if (v.Kind == ExpressionValue.ValueKind.Double && v.AsDouble >= 0 && v.AsDouble <= int.MaxValue && v.AsDouble == Math.Truncate(v.AsDouble))
        { result = (int)v.AsDouble; return true; }
        result = 0; return false;
    }

    // ─────────────────────────────────────────────────────────────
    //  B.5: ${name} 插值（叶步骤执行前）
    // ─────────────────────────────────────────────────────────────

    /// <summary>
    /// B.5: 检查 step 参数是否含 ${name} 插值表达式，若有则 resolve 并返回新 step。
    /// 无插值时原样返回（fast path）。resolve 失败时返回 Error（StepResult Failed）。
    /// </summary>
    private (TestCaseStep Step, string? Error) TryInterpolateStep(TestCaseStep step, StepScope scope)
    {
        // Fast path: export to dict, check if any string value contains ${
        var dict = StepParametersExporter.FromParameters(step.Parameters);
        bool hasInterpolation = false;
        foreach (var kvp in dict)
        {
            if (kvp.Value is string s && s.Contains("${"))
            { hasInterpolation = true; break; }
        }
        if (!hasInterpolation) return (step, null);

        // Resolve ${name} in all string values
        var resolved = new Dictionary<string, object>(dict);
        foreach (var key in resolved.Keys.ToArray())
        {
            if (resolved[key] is string s && s.Contains("${"))
            {
                var (ok, resolvedStr, error) = InterpolateString(s, scope);
                if (!ok) return (step, error);
                resolved[key] = resolvedStr;
            }
        }

        // Re-create StepParameters from resolved dict
        var newParams = StepParametersFactory.Create(step.Kind, resolved);
        return (TestCaseStep.Create(newParams, step.Label, step.ExpectedVerdict), null);
    }

    /// <summary>
    /// 解析字符串中的 ${expr} 模式，用 scope 求值后替换。
    /// expr 走 ExpressionEvaluator（支持 param./did./signal./var 引用 + 运算）。
    /// L4 安全：${expr} 求值结果中的 `${` 不会重解析（spec v11 L4："已解析值不重解析"）。
    /// 多个 ${expr} 在同字符串中按顺序替换（独立求值，互不干扰）。
    /// </summary>
    private (bool Ok, string Value, string? Error) InterpolateString(string s, StepScope scope)
    {
        var result = new StringBuilder(s.Length + 16);
        int i = 0;
        while (i < s.Length)
        {
            if (i + 1 < s.Length && s[i] == '$' && s[i + 1] == '{')
            {
                int end = s.IndexOf('}', i + 2);
                if (end < 0) return (false, s, $"unmatched ${{ in: {s}");
                var expr = s[(i + 2)..end];
                var eval = _evaluator.Evaluate(expr, scope);
                if (!eval.IsSuccess)
                    return (false, s, $"'${{{expr}}}' → {eval.Error.Message}");
                var val = eval.Value;
                if (val.Kind == ExpressionValue.ValueKind.Undefined)
                    return (false, s, $"'${{{expr}}}' resolved to undefined — initialize variable or check param name");
                result.Append(ToInterpolationString(val));
                i = end + 1;
            }
            else
            {
                result.Append(s[i]);
                i++;
            }
        }
        return (true, result.ToString(), null);
    }

    /// <summary>ExpressionValue → 可被 executor parse 的字符串（InvariantCulture）。</summary>
    private static string ToInterpolationString(ExpressionValue v) => v.Kind switch
    {
        ExpressionValue.ValueKind.Double => v.AsDouble.ToString(CultureInfo.InvariantCulture),
        ExpressionValue.ValueKind.Long => v.AsLong.ToString(CultureInfo.InvariantCulture),
        ExpressionValue.ValueKind.Bool => v.AsBool ? "true" : "false",
        ExpressionValue.ValueKind.String => v.AsString,
        ExpressionValue.ValueKind.Bytes => Convert.ToHexString(v.AsBytes),
        _ => throw new InvalidOperationException("Cannot interpolate undefined value"),
    };

    /// <summary>从 IStepVariableStore 重建 scope.Variables 快照，使 ${name} 读到 Assign/ReadDid 的最新写入（§7 读穿透）。</summary>
    private static StepScope RefreshScope(StepScope scope, Contracts.IAssertionContext ctx)
        => ctx is IStepVariableStore store
            ? scope with { Variables = StepScopeFactory.RefreshVariables(store) }
            : scope;

    /// <summary>
    /// 可变失败原因 holder。async 方法不能用 ref 参数，用引用类型实例
    /// 在递归 ExecuteStepListAsync 间共享 StopCase 失败原因，传播到 case 级聚合。
    /// 只记录首次失败（guard: if Reason is null）。
    /// </summary>
    private sealed class FailureCtx
    {
        public string? Reason;
    }

    private IReadOnlyList<ITestFixture> ResolveFixtures(IEnumerable<string> keys)
        => keys.Select(key => _fixtureResolver.Resolve(key)).ToList();
}
