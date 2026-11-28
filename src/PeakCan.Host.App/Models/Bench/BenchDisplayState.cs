namespace PeakCan.Host.App.Models.Bench;

/// <summary>
/// 卡片值区显示状态。判定自上而下短路，四态互斥且穷尽（spec §4.4）：
/// <list type="number">
/// <item>不可解码：显示「—」，不保留旧值；</item>
/// <item>从未有值：空轨道 + 「—」；</item>
/// <item>停更有历史值：冻结并灰显最后有效状态 + 「X.Xs 前未收到」；</item>
/// <item>正常：正常色。</item>
/// </list>
/// 由 VM 算好后传给控件，控件不自行解释 <c>IsStale</c> 之类的布尔组合。
/// </summary>
public enum BenchDisplayState
{
    Normal,
    Stale,
    NoData,
    Undecodable,
}
