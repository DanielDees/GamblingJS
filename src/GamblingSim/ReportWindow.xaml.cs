using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using GamblingSim.Simulation;
using GamblingSim.ViewModels;

namespace GamblingSim;

/// <summary>
/// The watchable half of the app: replays report-config strategies with the 2D chart
/// and the live stat cards, on its own engine, independent of the main data window.
/// </summary>
public partial class ReportWindow : Window
{
    private readonly ReportViewModel _vm;

    public ReportWindow(ReportConfig config, string? configPath)
    {
        InitializeComponent();
        _vm = new ReportViewModel(config, configPath);
        DataContext = _vm;

        InitChartStyle();
        _vm.ChartSnapshot += UpdateChart;
        Closing += (_, _) => _vm.Dispose();
    }

    private void InitChartStyle()
    {
        var plt = Chart2D.Plot;
        plt.FigureBackground.Color = ScottPlot.Color.FromHex("#25252E");
        plt.DataBackground.Color = ScottPlot.Color.FromHex("#1B1B21");
        plt.Axes.Color(ScottPlot.Color.FromHex("#9A9AA8"));
        plt.Grid.MajorLineColor = ScottPlot.Color.FromHex("#33333F");
        plt.Legend.BackgroundColor = ScottPlot.Color.FromHex("#25252E");
        plt.Legend.FontColor = ScottPlot.Color.FromHex("#E4E4EC");
        plt.Legend.OutlineColor = ScottPlot.Color.FromHex("#34343F");
        plt.ShowLegend(ScottPlot.Alignment.UpperLeft);
    }

    private void UpdateChart(RollPoint[] points)
    {
        var plt = Chart2D.Plot;
        plt.Clear();

        if (points.Length > 0)
        {
            double[] xs = Enumerable.Range(0, points.Length).Select(i => (double)i).ToArray();

            var bank = plt.Add.Scatter(xs, points.Select(p => p.Bank).ToArray());
            bank.LegendText = "Bank";
            bank.Color = ScottPlot.Color.FromHex("#E4E4EC");
            bank.LineWidth = 2;
            bank.MarkerSize = 0;

            var takeHome = plt.Add.Scatter(xs, points.Select(p => p.TakeHome).ToArray());
            takeHome.LegendText = "Take Home";
            takeHome.Color = ScottPlot.Color.FromHex("#5588BB");
            takeHome.LineWidth = 2;
            takeHome.MarkerSize = 0;

            var netProfit = plt.Add.Scatter(xs, points.Select(p => p.NetProfit).ToArray());
            netProfit.LegendText = "Net Profit";
            netProfit.Color = ScottPlot.Color.FromHex("#BBBB33");
            netProfit.LineWidth = 2;
            netProfit.MarkerSize = 0;

            AddMarkers(plt, points, wins: true, "#44BB55");
            AddMarkers(plt, points, wins: false, "#BB2222");

            plt.Axes.AutoScale();
        }

        Chart2D.Refresh();
    }

    private static void AddMarkers(ScottPlot.Plot plt, RollPoint[] points, bool wins, string hex)
    {
        var xs = new List<double>();
        var ys = new List<double>();
        for (int i = 0; i < points.Length; i++)
        {
            if (points[i].IsWin != wins) continue;
            xs.Add(i);
            ys.Add(points[i].Bank);
        }
        if (xs.Count == 0) return;

        var markers = plt.Add.Markers(xs.ToArray(), ys.ToArray());
        markers.Color = ScottPlot.Color.FromHex(hex);
        markers.MarkerSize = 7;
    }
}
