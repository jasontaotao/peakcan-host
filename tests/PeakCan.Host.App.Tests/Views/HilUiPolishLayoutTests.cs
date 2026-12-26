using System.IO;
using FluentAssertions;
using Xunit;

namespace PeakCan.Host.App.Tests.Views;

public sealed class HilUiPolishLayoutTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PeakCan.Host.slnx")))
            dir = dir.Parent!;
        return dir!.FullName;
    }

    private static string View(string name) => Path.Combine(
        RepoRoot(), "src", "PeakCan.Host.App", "Views", name);

    [Fact]
    public void Hil_subpages_share_the_same_context_header()
    {
        var names = new[]
        {
            "HilIssuesView.xaml",
            "HilIssuePreviewView.xaml",
            "HilCiView.xaml",
            "HilRegressionView.xaml",
            "HilStabilityView.xaml",
            "HilBatchDiagnosisView.xaml",
            "HilFailureTrendsView.xaml",
            "HilFailureReviewView.xaml",
            "HilTimingReviewView.xaml",
            "HilStabilityRoundsView.xaml",
        };

        foreach (var name in names)
            File.ReadAllText(View(name)).Should().Contain("controls:HilContextHeader", name);
    }

    [Fact]
    public void Issue_editor_has_a_resizable_split_and_explicit_dirty_actions()
    {
        var xaml = File.ReadAllText(View("HilIssuesView.xaml"));

        xaml.Should().Contain("GridSplitter");
        xaml.Should().Contain("有未保存的修改");
        xaml.Should().Contain("Command=\"{Binding ResetEditorCommand}\"");
        xaml.Should().Contain("Command=\"{Binding SaveCommand}\"");
    }

    [Fact]
    public void Batch_preview_explains_why_a_row_can_or_cannot_be_written()
    {
        var xaml = File.ReadAllText(View("HilIssuePreviewView.xaml"));

        xaml.Should().Contain("{Binding IncludeHint}");
        xaml.Should().Contain("勾选可写入项");
        xaml.Should().Contain("Content=\"{Binding Preview.ApplyLabel}\"");
    }

    [Fact]
    public void Hil_tables_expose_sorting_and_use_semantic_theme_colors()
    {
        var names = Directory.GetFiles(Path.Combine(RepoRoot(), "src", "PeakCan.Host.App", "Views"),
            "Hil*.xaml", SearchOption.TopDirectoryOnly);

        foreach (var path in names)
        {
            var xaml = File.ReadAllText(path);
            xaml.Should().NotContain("#10527896", path);
            xaml.Should().NotContain("#BA650B", path);
        }

        File.ReadAllText(View("HilIssuesView.xaml")).Should().Contain("CanUserSortColumns=\"True\"");
        File.ReadAllText(View("HilCiView.xaml")).Should().Contain("CanUserSortColumns=\"True\"");
        File.ReadAllText(View("HilBatchDiagnosisView.xaml")).Should().Contain("CanUserSortColumns=\"True\"");
    }
}
