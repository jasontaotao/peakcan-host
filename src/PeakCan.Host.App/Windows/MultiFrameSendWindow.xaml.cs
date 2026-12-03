using System.Windows;
using PeakCan.Host.App.ViewModels;

namespace PeakCan.Host.App.Windows;

/// <summary>
/// v2.1.0 MINOR: non-modal window for composing and sending a
/// sequence of CAN frames. Hosts a <see cref="MultiFrameSendViewModel"/>;
/// DataGrid + toolbar + mode/run row are bound declaratively in
/// the .xaml. All behavior lives in the VM; this class is just
/// code-behind glue + window close.
/// </summary>
public partial class MultiFrameSendWindow : Window
{
    public MultiFrameSendWindow(MultiFrameSendViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        InitializeComponent();
        DataContext = viewModel;
    }
}