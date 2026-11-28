using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.App.ViewModels.Uds.FlashPipeline;
using PeakCan.Host.Core.Uds.FlashPipeline;

namespace PeakCan.Host.App.Services;

/// <summary>主诊断取 Manual key 的结果。失败时 <see cref="Error"/> 可直接展示（不含 key 原文）。</summary>
public sealed record SecurityKeyResolution(bool Ok, byte[]? Key, string? Error)
{
    public static SecurityKeyResolution Fail(string error) => new(false, null, error);
    public static SecurityKeyResolution Success(byte[] key) => new(true, key, null);
}

/// <summary>
/// 从刷写 profile 的当前编辑态里解析主诊断要用的 Manual key。
/// <para>
/// 判定顺序固定：Kind+启用过滤 → level 过滤 → mode 组合 → 全部解码校验 → 比较 key。
/// level 不匹配的步骤必须**先被忽略**（即使它的 key 非法），否则会在无关等级上
/// 报出一个操作者无法理解的错误。
/// </para>
/// <para>
/// 安全约束：所有 <see cref="SecurityKeyResolution.Error"/> 文案只允许出现步骤序号和
/// 步骤种类名，绝不回显 key 字节或原文——这些文案会进日志与界面。
/// </para>
/// </summary>
public sealed class SecurityAccessKeyResolver
{
    /// <summary>无匹配配置时的固定文案（UI 与测试共用）。</summary>
    public const string NoMatchMessage = "未找到匹配的 SecurityAccess 配置";

    /// <summary>
    /// 解析 <paramref name="level"/> 对应的 Manual key。
    /// 无匹配、来源冲突、非 Manual 模式、key 非法/为空、同等级 key 不一致都返回失败结果。
    /// </summary>
    public SecurityKeyResolution Resolve(FlashProfile? profile, byte level)
    {
        if (profile?.Steps is not { } steps)
            return SecurityKeyResolution.Fail(NoMatchMessage);

        // 顺序不可换：先 Kind+IsEnabled，再 level。
        // 反过来的话，别的等级上一条坏 key 也会被算进候选并报错。
        var candidates = steps
            .Select((step, index) => (step, index))
            .Where(x => x.step.Kind == FlashStepKind.SecurityAccess && x.step.IsEnabled)
            .Select(x => (Step: x.step, Number: x.index + 1, Params: x.step.SecurityAccess))
            .Where(x => (x.Params?.Level ?? x.Step.SecurityLevel) == level)
            .ToList();

        if (candidates.Count == 0)
            return SecurityKeyResolution.Fail(NoMatchMessage);

        var modes = candidates
            .Select(x => x.Params?.Mode ?? x.Step.SecurityMode)
            .Distinct()
            .ToList();

        if (modes.Count > 1)
            return SecurityKeyResolution.Fail(
                $"同一 level 0x{level:X2} 配置来源冲突：步骤 {Describe(candidates)}");

        if (modes[0] != SecurityAccessMode.Manual)
            return SecurityKeyResolution.Fail(
                $"level 0x{level:X2} 仅配置 OEM DLL/Auto，主诊断暂不支持（步骤 {Describe(candidates)}）");

        // 全部候选都必须解码成功；任何一条非法都直接报错，不进入比较。
        // 解码失败沿用 ManualKeyHex 的固定文案（不含步骤号），保持与操作者
        // 在刷写面板看到的同一句话。
        var decoded = new List<(int Number, byte[] Key)>();
        foreach (var c in candidates)
        {
            var hex = c.Params?.ManualKeyHex ?? c.Step.ManualKeyHex;
            if (!ManualKeyHex.TryDecode(hex, out var bytes, out var error))
                return SecurityKeyResolution.Fail(error!);
            decoded.Add((c.Number, bytes));
        }

        var first = decoded[0];
        if (decoded.Any(d => !d.Key.AsSpan().SequenceEqual(first.Key)))
            return SecurityKeyResolution.Fail(
                $"同一 level 0x{level:X2} 存在 key 冲突：步骤 {string.Join("、", decoded.Select(d => d.Number))}");

        return SecurityKeyResolution.Success(first.Key);
    }

    // FlashStep 没有 Title 属性；用 UdsDisplayText.StepKind 得到步骤中文名（「安全访问」等）。
    private static string Describe(
        IEnumerable<(FlashStep Step, int Number, SecurityAccessParams? Params)> candidates)
        => string.Join("、", candidates.Select(c => $"{c.Number}「{UdsDisplayText.StepKind(c.Step.Kind)}」"));
}
