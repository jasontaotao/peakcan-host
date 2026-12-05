namespace PeakCan.Host.App.Workspace.Recovery;

/// <summary>
/// 进程级恢复门闩。关门单向、不复位：一旦启动解析出工作区文档，
/// 旧 Trace/Replay AutoSaver 在本进程内不得再提示或应用快照。
/// </summary>
public sealed class WorkspaceRestoreGate
{
    private volatile bool _closed;

    public bool IsClosed => _closed;

    public void Close() => _closed = true;
}
