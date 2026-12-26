using System.IO;
using FluentAssertions;
using OxyPlot.Series;
using PeakCan.Host.App.Tests.TestKit;
using PeakCan.Host.App.ViewModels;

namespace PeakCan.Host.App.Tests.ViewModels;

public sealed class SignalChartSampleBufferTests
{
    private static readonly SignalRowKey Key = TestSignalKeys.Key("M1", "State");

    private static SignalChartViewModel Chart()
    {
        var chart = new SignalChartViewModel();
        chart.AddSignal(Key, Key.Signal);
        return chart;
    }

    [Fact]
    public void Repeated_Timestamps_Use_Last_Value_And_Source_Frame()
    {
        var chart = Chart();
        chart.AppendSample(Key, 9, 0);
        chart.AppendSample(Key, 0, 0);
        chart.AppendSample(Key, 8, 1, new SignalSampleFrame(Key.Channel, 10, false, 1, Key.Message, Key.Signal));
        chart.AppendSample(Key, 2, 1, new SignalSampleFrame(Key.Channel, 11, false, 1, Key.Message, Key.Signal));
        chart.AppendSample(Key, 4, 2);
        chart.AppendSample(Key, 0, 2);
        chart.DrainBufferForTest();

        var series = (LineSeries)chart.PlotModel.Series.Single();
        series.Points.Select(p => p.Y).Should().Equal(0, 2, 0);
        chart.TryGetNearestFrame(Key, 0.000001, out var frame).Should().BeTrue();
        frame.FrameIdRaw.Should().Be(11);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    public void Pulse_Preserves_Both_Edges_Even_If_Last_Sample_Is_Much_Later(int idle, int active)
    {
        var chart = Chart();
        chart.AppendSample(Key, idle, 0);
        chart.AppendSample(Key, active, 125);
        chart.AppendSample(Key, idle, 250);
        chart.AppendSample(Key, idle, 30_000);
        chart.DrainBufferForTest();

        var series = (LineSeries)chart.PlotModel.Series.Single();
        series.Points.Select(p => p.X).Should().Equal(0, 0.000125, 0.000250, 0.03);
        series.Points.Select(p => p.Y).Should().Equal(idle, active, idle, idle);
    }

    [Fact]
    public void State_Change_Uses_First_New_Value_And_Resets_For_Next_Tick()
    {
        var chart = Chart();
        chart.AppendSample(Key, 0, 0);
        chart.AppendSample(Key, 1, 125);
        chart.AppendSample(Key, 1, 250);
        chart.AppendSample(Key, 1, 30_000);
        chart.DrainBufferForTest();
        chart.AppendSample(Key, 1, 40_000);
        chart.AppendSample(Key, 0, 50_000);
        chart.DrainBufferForTest();

        var series = (LineSeries)chart.PlotModel.Series.Single();
        series.Points.Select(p => p.X).Should().Equal(0, 0.000125, 0.03, 0.04, 0.05);
        series.Points.Select(p => p.Y).Should().Equal(0, 1, 1, 1, 0);
    }

    [Fact]
    public void Late_Frame_From_Previous_Batch_Cannot_Displace_Current_Peak()
    {
        var chart = Chart();
        chart.AppendSample(Key, 10, 100);
        chart.DrainBufferForTest();
        chart.AppendSample(Key, 200, 90);
        chart.AppendSample(Key, 0, 101);
        chart.AppendSample(Key, 150, 102);
        chart.AppendSample(Key, 20, 103);
        chart.AppendSample(Key, 30, 104);
        chart.DrainBufferForTest();
        chart.GetStatistics().Single().Max.Should().Be(150);
    }

    [Fact]
    public void Csv_Distinguishes_Samples_In_The_Same_Millisecond()
    {
        var chart = Chart();
        chart.AppendSample(Key, 0, 1_000_000);
        chart.AppendSample(Key, 1, 1_000_125);
        chart.AppendSample(Key, 0, 1_000_250);
        chart.DrainBufferForTest();
        var path = Path.GetTempFileName();
        try
        {
            chart.ExportToCsv(path);
            File.ReadAllLines(path).Skip(1).Should().Equal("0.000000,0", "0.000125,1", "0.000250,0");
        }
        finally
        {
            File.Delete(path);
        }
    }
}
