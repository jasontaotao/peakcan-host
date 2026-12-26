using System.Collections.ObjectModel;
using System.ComponentModel;
using PeakCan.Host.App.ViewModels;

namespace PeakCan.Host.App.Services.Trace;

/// <summary>
/// v3.x (会话状态剥离 Task 1): Trace 会话级状态的唯一归属（session state home）。
/// 承载 4 组会话状态（<see cref="WatchedSignals"/> / <see cref="SignalGroups"/>
/// / <see cref="MasterSourceId"/> / <see cref="GlobalCanIdFilter"/>）+ 从
/// <c>.tmtrace</c> 文件恢复会话（<see cref="OpenSessionAsync"/>）+ 生成快照
/// （<see cref="BuildSnapshot"/>）。窗口级状态（viewport / scrubber / speed /
/// loop）留在 TraceViewerViewModel，本接口只暴露会话持久化边界。
/// <para>
/// 注册为 singleton（Task 2 起由 AppShellViewModel / TraceViewerViewModel
/// 消费；Task 3 起 VM 经 <see cref="PropertyChanged"/> 透传会话级状态变更）。
/// 继承 <see cref="INotifyPropertyChanged"/>，使 MasterSourceId /
/// GlobalCanIdFilter 的变更可被 VM 订阅转发。
/// </para>
/// </summary>
public interface ITraceSessionService : INotifyPropertyChanged
{
    /// <summary>watch 列表行（占位行由 BuildSnapshot 过滤，不进 bundle）。</summary>
    ObservableCollection<WatchedSignalRow> WatchedSignals { get; }
    /// <summary>
    /// S3-T1 (D2): XCP 关注集（对象名 + 类别）。与 <see cref="WatchedSignals"/>
    /// 同一持久化语义——随会话显式保存（BuildSnapshot / OpenSessionAsync），
    /// 不做逐变更自动落盘。
    /// </summary>
    ObservableCollection<XcpWatchRow> XcpWatchedObjects { get; }

    /// <summary>信号分组（v12 Step 7 持久化形状，与 watch 列表相互独立）。</summary>
    ObservableCollection<WatchedSignalGroup> SignalGroups { get; }

    /// <summary>master source 的 SourceId；null = 未设置。</summary>
    string? MasterSourceId { get; set; }

    /// <summary>全局 CAN-ID 过滤器文本（空串 = 不过滤）。</summary>
    string GlobalCanIdFilter { get; set; }

    /// <summary>
    /// Load a <c>.tmtrace</c> bundle and apply its session data to the
    /// registry. Returns the list of source .asc paths that did NOT
    /// resolve (missing / unloadable) — empty when every source loaded.
    /// </summary>
    Task<IReadOnlyList<string>> OpenSessionAsync(string path);

    /// <summary>
    /// Collect the current session state into a
    /// <see cref="TraceSessionBundleDto"/>. Path-reference only for
    /// .asc recordings; window-level playback state is replaced with
    /// defaults (this service does not own the transport cursor).
    /// </summary>
    TraceSessionBundleDto BuildSnapshot();

    /// <summary>True when the registry currently holds at least one source.</summary>
    bool HasContent { get; }

    /// <summary>当前 live registry 的源集合（staging 期间不变）。</summary>
    IReadOnlyList<TraceSource> Sources { get; }

    /// <summary>快照使用当前默认库的文件版本，供工作区保存原始日志的通道绑定。</summary>
    List<TraceChannelDbc>? CaptureChannelDbcs(TraceSource source) => null;

    /// <summary>
    /// 把 <paramref name="path"/> 的 bundle 加载到一个隔离的 staging registry /
    /// DBC 克隆中，并把 bundle 内部 source id 迁移为运行时 id。失败源记入
    /// <see cref="TraceSessionStaging.MissingPaths"/>，不抛；调用方必须先
    /// <see cref="CommitStaged"/> 或 <see cref="DiscardStaged"/>。
    /// </summary>
    Task<TraceSessionStaging> StageSessionAsync(string path, CancellationToken ct = default);

    /// <summary>
    /// Task 9b 最终修复：把一组原始 ASC/BLF 文件加载到与
    /// <see cref="StageSessionAsync"/> 相同的隔离 staging registry。用于工作区
    /// 直接恢复 raw 源（生产捕获记录的是 .asc/.blf，而不是 .tmtrace bundle）。
    /// 首个成功加载的运行时源成为 master；watch/group/XCP 为空；失败路径记入
    /// <see cref="TraceSessionStaging.MissingPaths"/> 而不抛。
    /// </summary>
    Task<TraceSessionStaging> StageSourcesAsync(
        IReadOnlyList<string> paths, CancellationToken ct = default);

    /// <summary>
    /// 返回从 bundle staging 提交的运行时源对应的 bundle 内 source id；
    /// 非 bundle 来源（raw 加载/当前会话直接加载）返回 null。
    /// live 捕获用它填充 <c>sessionBindings[].bundleSourceId</c>，避免同一源
    /// 每次保存都重新分配稳定身份。
    /// </summary>
    string? GetBundleSourceId(string runtimeSourceId);

    /// <summary>
    /// 零加载提交：把 staging 的源集合整体换入 live registry，并把迁移后的
    /// 会话状态写入本服务。不得在实现中调用 Load/Unload。
    /// </summary>
    void CommitStaged(TraceSessionStaging staging);

    /// <summary>丢弃一次 staging；未提交的隔离源在此释放。</summary>
    void DiscardStaged(TraceSessionStaging staging);

    /// <summary>
    /// Fired (on the caller's SynchronizationContext) after
    /// <see cref="OpenSessionAsync"/> has finished restoring the watch
    /// list + signal groups. Window-level consumers (a live
    /// TraceViewerViewModel) subscribe to re-run FrameCount / anchor
    /// refreshes against the just-restored rows — the watch list restore
    /// happens after the registry's last <c>SourcesChanged</c>-driven
    /// refresh, so without this event an open window sees stale rows.
    /// </summary>
    event Action? SessionRestored;
}

/// <summary>
/// S3-T1 (D2): XCP 关注集一行——被关注对象名 + 类别（如 MEASUREMENT /
/// CHARACTERISTIC）。不可变行类型；App 层自持形状，不引用 Core.Xcp 类型。
/// </summary>
/// <param name="Name">A2L 对象名（如 EngineRPM）。</param>
/// <param name="Category">A2L 对象类别（如 MEASUREMENT / CHARACTERISTIC）。</param>
public sealed record XcpWatchRow(string Name, string Category);
