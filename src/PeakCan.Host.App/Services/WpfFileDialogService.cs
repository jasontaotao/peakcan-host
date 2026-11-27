using Microsoft.Win32;
using PeakCan.HIL.Core;

namespace PeakCan.Host.App.Services;

/// <summary>
/// WPF implementation of <see cref="IFileDialogService"/>. Pops the
/// appropriate file dialog (open or save) and returns the selected
/// path or null on cancellation.
/// </summary>
public sealed class WpfFileDialogService : IFileDialogService, ISaveDialogWithDefaultName
{
    public string? ShowOpenDialog(string filter)
    {
        var dlg = new OpenFileDialog { Filter = filter };
        return dlg.ShowDialog() == true ? dlg.FileName : null;
    }

    /// <summary>
    /// v3.5.0 MINOR: shows a <see cref="SaveFileDialog"/> with the
    /// supplied filter + default extension. <c>OverwritePrompt = true</c>
    /// is the WPF default and surfaces the system "file exists,
    /// overwrite?" confirmation.
    /// </summary>
    public string? ShowSaveDialog(string filter, string? defaultExt, string? initialDirectory)
        => ShowSaveDialog(filter, defaultExt, initialDirectory, defaultFileName: null);

    /// <summary>
    /// Same as the three-argument overload, plus a suggested file name shown in the dialog
    /// (e.g. a timestamped flash-report name). The extension is left to
    /// <see cref="SaveFileDialog.DefaultExt"/> / the selected filter so the operator can still
    /// switch between JSON and Markdown.
    /// </summary>
    public string? ShowSaveDialog(
        string filter, string? defaultExt, string? initialDirectory, string? defaultFileName)
    {
        var dlg = new SaveFileDialog
        {
            Filter = filter,
            DefaultExt = defaultExt ?? "",
            OverwritePrompt = true,
        };
        if (!string.IsNullOrWhiteSpace(defaultFileName))
            dlg.FileName = defaultFileName;
        if (!string.IsNullOrEmpty(initialDirectory))
            dlg.InitialDirectory = initialDirectory;
        return dlg.ShowDialog() == true ? dlg.FileName : null;
    }
}