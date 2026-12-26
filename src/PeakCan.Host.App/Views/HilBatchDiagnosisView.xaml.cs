using System.Windows.Controls;
using PeakCan.Host.App.Views.Controls;

namespace PeakCan.Host.App.Views;

public partial class HilBatchDiagnosisView : UserControl
{
    public HilBatchDiagnosisView() => InitializeComponent();

    public Button Back => UiElementLookup.Require<Button>(this, "HilBatchDiagnosis.Back");
    public Button CancelExport => UiElementLookup.Require<Button>(this, "HilBatchDiagnosis.CancelExport");
    public Button ExportHtml => UiElementLookup.Require<Button>(this, "HilBatchDiagnosis.ExportHtml");
    public Button ExportZip => UiElementLookup.Require<Button>(this, "HilBatchDiagnosis.ExportZip");
}
