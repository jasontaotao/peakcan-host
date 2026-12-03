using System.Windows.Controls;

namespace PeakCan.Host.App.Views;

/// <summary>
/// ECU 脚本 JSON 编辑器的工作区视图（第 7 批从独立窗口迁入）。
/// DataContext 由目录工厂注入 <see cref="ViewModels.EcuScriptEditorViewModel"/>；
/// 本类无业务逻辑。
/// </summary>
public partial class EcuScriptEditorView : UserControl
{
    public EcuScriptEditorView() => InitializeComponent();
}
