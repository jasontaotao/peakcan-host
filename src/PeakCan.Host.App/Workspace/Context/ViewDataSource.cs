namespace PeakCan.Host.App.Workspace.Context;

/// <summary>
/// 一个视图当前的数据来源。不是全局状态——同一时刻不同视图可以有不同来源。
/// <para>
/// <b><see cref="OfflineReadOnly"/> 只由 traceviewer 返回</b>：离线 ASC/BLF 分析，
/// 零总线写。写守卫本身属于 8b，不在本批实现。
/// </para>
/// </summary>
public enum ViewDataSource
{
    /// <summary>跟随实时采集流。</summary>
    Realtime,

    /// <summary>回放已录制的文件。</summary>
    Replay,

    /// <summary>只读查看离线文件，不写总线。traceviewer 是唯一返回者。</summary>
    OfflineReadOnly,

    /// <summary>
    /// 未知视图类型的占位：工作区文件由更新版本或未知插件写出，本构建没有对应视图。
    /// <b>没有数据来源</b>——顶部据此显示「—」，不得当成实时。
    /// </summary>
    Unknown,
}
