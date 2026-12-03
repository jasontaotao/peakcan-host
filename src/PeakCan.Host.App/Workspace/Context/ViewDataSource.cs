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
}
