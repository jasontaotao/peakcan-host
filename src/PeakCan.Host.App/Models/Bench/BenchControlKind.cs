using PeakCan.HIL.Core.Dbc;

namespace PeakCan.Host.App.Models.Bench;

/// <summary>控件形态。唯一权威是 DBC 信号定义，用户不可改（spec §6）。</summary>
public enum BenchControlKind { Toggle, Enum, Slider, Numeric }

public static class BenchControlKindResolver
{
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
