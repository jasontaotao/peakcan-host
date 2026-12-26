using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.ViewModels.Uds;

namespace PeakCan.Host.App.Workspace.Controllers;

/// <summary>
/// 壳退出/关闭确认所需的领域风险事实。只读领域 VM 状态，不触发任何停止或保存动作。
/// </summary>
public sealed class ShellExitRiskService
{
    private readonly ShellDomainViewModels _domains;
    private readonly UdsViewModel _uds;

    public ShellExitRiskService(ShellDomainViewModels domains, UdsViewModel uds)
    {
        _domains = domains ?? throw new ArgumentNullException(nameof(domains));
        _uds = uds ?? throw new ArgumentNullException(nameof(uds));
    }

    public bool IsFlashing => _uds.Flash.IsFlashing;
    public bool HasUnsavedScript => _domains.Script.HasUnsavedChanges;
    public bool IsScriptRunning => _domains.Script.IsEngineRunning;
    public bool IsHilRunning => _domains.Hil.IsRunning;
    public bool IsHilTrialing => _domains.Hil.IsTrialing;
    public bool HasUnsavedEcuEditor => _domains.EcuEditor.HasUnsavedChanges;
    public bool HasUnsavedTransportEdits => _uds.Params.HasUnsavedEdits;
}
