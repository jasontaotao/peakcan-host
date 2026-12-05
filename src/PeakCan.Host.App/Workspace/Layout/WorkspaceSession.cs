namespace PeakCan.Host.App.Workspace.Layout;

/// <summary>
/// 工作区身份与脏标记的纯内存会话（spec §4.2）。
/// <see cref="Revision"/> 单调递增，供保存流程比较「捕获之后用户是否又编辑」；
/// 恢复工作区的期间忽略 <see cref="MarkDirty"/>，否则刚打开就会被误报为未保存。
/// </summary>
public sealed class WorkspaceSession
{
    /// <summary>当前工作区文件路径；无标题 / 部分切换后为 null。</summary>
    public string? CurrentPath { get; private set; }

    /// <summary>内存布局是否与最后一次成功保存不一致。</summary>
    public bool IsDirty { get; private set; }

    /// <summary>编辑代数。只由真实变化推进；保存动作本身不是变化来源。</summary>
    public long Revision { get; private set; }

    /// <summary>
    /// 恢复作用域深度。启动路径的外层作用域必须覆盖 Commit 与 codec 重放，
    /// 而 RestoreDocument 内部也有自己的作用域，因此这里使用可嵌套计数：
    /// 只有最外层结束后才真正退出恢复态。
    /// </summary>
    private int _restoreDepth;

    /// <summary>恢复流程进行中（可嵌套）。此期间工作区模型尚未装配完成，不能置脏。</summary>
    public bool IsRestoring => _restoreDepth > 0;

    public void BeginRestore() => _restoreDepth++;

    public void EndRestore()
    {
        if (_restoreDepth > 0) _restoreDepth--;
    }

    /// <summary>记录一次真实变化。恢复期间直接忽略，不推进代数。</summary>
    public void MarkDirty()
    {
        if (IsRestoring) return;
        Revision++;
        IsDirty = true;
    }

    /// <summary>
    /// 保存成功后调用。<paramref name="captureRevision"/> 是捕获时的代数；
    /// 只有代数未变才能清 dirty，保存期间用户再编辑则必须保持脏。
    /// </summary>
    public void MarkSaved(long captureRevision)
    {
        if (Revision == captureRevision) IsDirty = false;
    }

    /// <summary>绑定到已有工作区文件（打开 / 另存成功后）。文件身份接管，脏标记归零。</summary>
    public void SetWorkspace(string path)
    {
        CurrentPath = path;
        IsDirty = false;
    }

    /// <summary>
    /// 破坏性切换的第一阶段：旧文件身份已被拆除，不能继续声称它。
    /// 此时置脏并推进代数，确保后续保存不会误用旧路径的捕获代数。
    /// </summary>
    public void BeginPartialSwitch()
    {
        CurrentPath = null;
        IsDirty = true;
        Revision++;
    }

    /// <summary>进入无标题工作区；是否需要提示保存由调用方决定。</summary>
    public void SetUntitled(bool dirty = false)
    {
        CurrentPath = null;
        IsDirty = dirty;
        Revision++;
    }

    /// <summary>
    /// 分配 workspace 稳定源身份。格式固定 `src:<uuid-D-lowercase>`；
    /// 只在首次绑定某个源时调用，之后必须复用已有值（spec §4.1）。
    /// </summary>
    public string NewPersistedSourceId() => "src:" + Guid.NewGuid().ToString("D");
}
