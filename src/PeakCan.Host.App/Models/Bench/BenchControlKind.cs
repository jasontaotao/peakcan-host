using PeakCan.HIL.Core.Dbc;

namespace PeakCan.Host.App.Models.Bench;

/// <summary>
/// 控件形态。前四值可写（控制卡）；后三值只读（监视卡）。
/// 控制卡默认由 DBC 推导；监视卡默认不渲染图形控件（用大号读回值）。
/// 用户可在卡片右键菜单改为角色允许的任意形态（spec §3）。
/// </summary>
public enum BenchControlKind { Toggle, Enum, Slider, Numeric, Gauge, Bar, Trend }

public static class BenchControlKindResolver
{
    /// <summary>
    /// 形态与角色是否相容（phase2 §7.3）。
    /// <para>
    /// phase2 起 <c>Gauge</c>/<c>Bar</c> 对两种角色都允许：角色决定的是「可写性」，
    /// 不是「形态」。控制卡选 Gauge 渲染成 <c>BenchEditableGauge</c>（可拖拽设值，
    /// 带解锁保护），监视卡选 Gauge 渲染成只读的 <c>BenchGauge</c>。
    /// </para>
    /// <para>
    /// <c>Trend</c> 仍只给监视卡：控制卡的趋势没有设值入口，给它是死路。
    /// </para>
    /// </summary>
    public static bool IsAllowedFor(BenchCardRole role, BenchControlKind kind) => role switch
    {
        BenchCardRole.Ctrl => kind is BenchControlKind.Toggle or BenchControlKind.Enum
            or BenchControlKind.Slider or BenchControlKind.Numeric
            or BenchControlKind.Gauge or BenchControlKind.Bar,
        BenchCardRole.Mon => kind is BenchControlKind.Gauge or BenchControlKind.Bar
            or BenchControlKind.Trend,
        _ => false,
    };

    /// <summary>
    /// 图形控件需要可用量程。<c>[0|0]</c>、反向范围、非有限值都画不出正确仪表。
    /// 注意：这只关心范围；<see cref="IsSendable"/> 还看 Factor，两者口径不同，不可互换。
    /// </summary>
    public static bool HasUsableRange(Signal? signal)
        => signal is not null
           && double.IsFinite(signal.Min)
           && double.IsFinite(signal.Max)
           && signal.Min < signal.Max;

    /// <summary>
    /// 卡片的有效形态。判定自上而下短路（spec §3.2）：
    /// 1. signal 为 null（失配卡）→ Ctrl 走 Numeric，Mon 走 null；
    /// 2. 用户选择且角色相容 → 用户选择；
    /// 3. 控制卡 → DBC 推导值；
    /// 4. 监视卡 → null（大号读回值）。
    /// 返回 null 表示「不渲染图形控件，用大号读回值」。
    /// </summary>
    public static BenchControlKind? ResolveForCard(
        BenchCardRole role, Signal? signal,
        IReadOnlyDictionary<string, ValueTable>? tables, BenchControlKind? userChoice)
    {
        // 必须在内部短路：Resolve 收非空 Signal，传 null 会 NRE。
        if (signal is null)
        {
            return role switch
            {
                BenchCardRole.Ctrl => BenchControlKind.Numeric,
                _ => null,
            };
        }

        if (userChoice is { } choice && IsAllowedFor(role, choice))
            return choice;

        return role switch
        {
            BenchCardRole.Ctrl => ResolveUsable(signal, tables),
            _ => null,
        };
    }

    /// <summary>
    /// 控制卡的推导形态。反向范围（Min &gt; Max）只影响 Slider：WPF Slider 不允许
    /// Minimum &gt; Maximum。Toggle/Enum 不依赖上下限顺序，保留原形态；
    /// 可发送性由 <see cref="IsSendable"/> 统一拒绝，不在这里判。
    /// </summary>
    private static BenchControlKind ResolveUsable(
        Signal signal, IReadOnlyDictionary<string, ValueTable>? tables)
    {
        var kind = Resolve(signal, tables);
        return signal.Min > signal.Max && kind == BenchControlKind.Slider
            ? BenchControlKind.Numeric
            : kind;
    }

    /// <summary>
    /// 判定顺序固定：Length==1 → Toggle；VAL_ 表 ≤16 条 → Enum；
    /// Factor 含小数 → Slider；其余 Numeric。
    /// 调用方必须先挡掉 <see cref="Signal.IsMultiplexor"/>（不建卡）。
    /// </summary>
    public static BenchControlKind Resolve(Signal signal, IReadOnlyDictionary<string, ValueTable>? tables)
    {
        if (signal.Length == 1) return BenchControlKind.Toggle;

        if (signal.ValueTableName is { } name
            && tables is not null
            && tables.TryGetValue(name, out var table)
            && table.Entries.Count <= 16)
        {
            return BenchControlKind.Enum;
        }

        if (signal.Factor != Math.Truncate(signal.Factor))
        {
            // spec §6：Min == Max（范围退化成常量）时 Slider 无意义，退化为 Numeric。
            return signal.Min == signal.Max ? BenchControlKind.Numeric : BenchControlKind.Slider;
        }

        return BenchControlKind.Numeric;
    }

    /// <summary>
    /// 编码器会拒绝这类信号：DBC <c>Min &gt; Max</c>（<c>ParseSignalFlow</c> 不校验顺序）、
    /// <c>[0|0]</c> 未归一化（只能编码 0）、<c>Factor=0</c>（直接抛
    /// <c>DbcSignalConfigurationException</c>）。
    /// </summary>
    public static bool IsSendable(Signal signal, out string? reason)
    {
        // 反向范围：编码器对任何取值都会拒绝，先于 [0|0] 判定。
        if (signal.Min > signal.Max)
        {
            reason = "DBC 范围上下限写反（Min > Max）";
            return false;
        }
        if (signal.Min == 0 && signal.Max == 0)
        {
            reason = "未声明范围（DBC 写的是 [0|0]），只能发 0";
            return false;
        }
        if (signal.Factor == 0)
        {
            reason = "Factor=0，编码器无法换算";
            return false;
        }
        reason = null;
        return true;
    }

    /// <summary>
    /// 新卡初值：反馈值（夹到范围）→ 无反馈时 Enum 取 0 条目 / 最小 key、
    /// Toggle 取 0、Slider/Numeric 取 DBC 下限。
    /// DBC 可能写出 <c>Min &gt; Max</c> 的反向范围（<c>ParseSignalFlow</c> 不校验顺序），
    /// 这里先归一化上下界，避免 <see cref="Math.Clamp(double, double, double)"/> 抛异常。
    /// </summary>
    public static double InitialValue(
        Signal signal, BenchControlKind kind, double? feedback,
        IReadOnlyDictionary<string, ValueTable>? tables)
    {
        var lo = Math.Min(signal.Min, signal.Max);
        var hi = Math.Max(signal.Min, signal.Max);

        if (feedback is { } value && !double.IsNaN(value))
        {
            return Math.Clamp(value, lo, hi);
        }

        if (kind == BenchControlKind.Enum
            && signal.ValueTableName is { } name
            && tables is not null
            && tables.TryGetValue(name, out var table)
            && table.Entries.Count > 0)
        {
            if (table.Entries.ContainsKey(0)) return 0;
            return table.Entries.Keys.Min();
        }

        if (kind == BenchControlKind.Toggle) return 0;

        // 无反馈时按 spec §6 取 DBC 声明的下限；即使 Min > Max 也不夹取、不抛异常。
        return signal.Min;
    }
}
