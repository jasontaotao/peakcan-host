namespace PeakCan.Host.App.Workspace.Context;

/// <summary>
/// 一个视图当前的数据来源。不是全局状态——同一时刻不同视图可以有不同来源。
/// <para>
/// <b><see cref="OfflineReadOnly"/> 在本批没有任何视图会返回它</b>——那是 3a-2 搁置的内容。
/// 枚举值先定义是因为它属于同一个概念域；但不得有任何代码路径返回它，否则就是给
/// 3a-2 造了个假实现（子 spec §11.3）。
/// </para>
/// </summary>
public enum ViewDataSource
{
    /// <summary>跟随实时采集流。</summary>
    Realtime,

    /// <summary>回放已录制的文件。</summary>
    Replay,

    /// <summary>只读查看离线文件，不写总线。<b>本批无任何代码路径返回它。</b></summary>
    OfflineReadOnly,
}
