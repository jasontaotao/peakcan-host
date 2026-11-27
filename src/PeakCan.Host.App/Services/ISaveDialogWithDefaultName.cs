namespace PeakCan.Host.App.Services;

/// <summary>
/// 可选的保存对话框扩展：调用方额外提供一个默认文件名（例如含时间戳的报告名）。
/// 基础 <see cref="PeakCan.HIL.Core.IFileDialogService"/> 定义在共享的 PeakCan.HIL.Core
/// 程序集里，不因本功能改动；实现方按需实现本接口，调用方按能力检测、缺失时回退到
/// 三参重载。
/// </summary>
public interface ISaveDialogWithDefaultName
{
    string? ShowSaveDialog(
        string filter,
        string? defaultExt,
        string? initialDirectory,
        string? defaultFileName);
}
