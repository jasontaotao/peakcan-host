using CommunityToolkit.Mvvm.ComponentModel;

namespace PeakCan.Host.App.ViewModels;

/// <summary>
/// 未知视图占位的 ViewModel：只向用户说明「这个视图来自更新版本或未知插件，
/// 保存时条目会原样保留」，不提供任何数据或操作入口。
/// </summary>
public sealed partial class WorkspaceUnknownViewModel : ObservableObject
{
    public WorkspaceUnknownViewModel(string instanceId, string typeId)
    {
        InstanceId = instanceId;
        TypeId = typeId;
    }

    /// <summary>工作区文件里的实例 ID（同一类型可能有多个实例）。</summary>
    public string InstanceId { get; }

    /// <summary>工作区文件里的视图类型 ID；本构建没有对应实现。</summary>
    public string TypeId { get; }

    /// <summary>占位说明。关闭后再保存会从工作区移除该条目；不关闭才会随工作区保留。</summary>
    public string Message =>
        "该工作区由更新版本或未知插件创建；本版本无法显示其内容，但保存工作区时会原样保留该视图条目。";
}
