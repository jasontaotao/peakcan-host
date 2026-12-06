namespace PeakCan.Host.App.Workspace.Recovery;

/// <summary>
/// 9e：把已完成的 UDS 离线分析投影成工作区 live 源。
/// 没有可捕获报告时返回 null——不得用空路径/文件名伪造身份。
/// </summary>
public interface IUdsOfflineLiveSourceProvider
{
    WorkspaceLiveSource? CreateLiveSource();
}
