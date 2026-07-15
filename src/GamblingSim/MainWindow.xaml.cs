using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using GamblingSim.Simulation;
using GamblingSim.ViewModels;

namespace GamblingSim;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm = new();
    private bool _surfaceZoomed;

    // Last-built surface + its world transform, for translating mouse hits back
    // into (bet multi, start bank, value) hover labels.
    private double[][]? _lastZ;
    private PlotGrid _lastGrid;
    private double _meshXMid, _meshZMid, _meshYMid, _meshHeightScale, _meshZMin;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _vm;

        InitChartStyle();
        _vm.ChartSnapshot += UpdateChart;
        _vm.PlotSnapshot += UpdateSurface;
        _vm.PropertyChanged += OnVmPropertyChanged;
        UpdateVizLayout();

        Closing += (_, _) => _vm.Dispose();
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.ChartEnabled) or nameof(MainViewModel.PlotEnabled))
            UpdateVizLayout();
    }

    /// <summary>
    /// Give freed-up space to whatever is still visible: one enabled panel gets the
    /// full width; with both disabled the whole visualization row collapses and the
    /// text/tab section takes the window.
    /// </summary>
    private void UpdateVizLayout()
    {
        bool chart = _vm.ChartEnabled;
        bool plot = _vm.PlotEnabled;
        bool any = chart || plot;

        ChartCol.Width = chart ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        PlotCol.Width = plot ? new GridLength(1, GridUnitType.Star) : new GridLength(0);

        VizSplitter.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        if (any)
        {
            // Restore the split (the splitter may have left absolute heights behind).
            TabsRow.Height = new GridLength(520);
            TabsRow.MinHeight = 150;
            VizRow.Height = new GridLength(1, GridUnitType.Star);
        }
        else
        {
            TabsRow.Height = new GridLength(1, GridUnitType.Star);
            VizRow.Height = new GridLength(0);
        }
    }

    private void ResetView_Click(object sender, RoutedEventArgs e) => Viewport.ZoomExtents(400);

    /// <summary>Plotly-style hover: name the grid cell under the cursor.</summary>
    private void Viewport_MouseMove(object sender, MouseEventArgs e)
    {
        if (_lastZ == null) { HoverLabel.Text = ""; return; }

        Point3D? hit = Viewport.FindNearestPoint(e.GetPosition(Viewport));
        if (hit is not Point3D p) { HoverLabel.Text = ""; return; }

        int r = (int)Math.Round(p.X + _meshXMid);
        int c = (int)Math.Round(p.Z + _meshZMid);
        if (r < 0 || r >= _lastZ.Length || c < 0 || c >= _lastZ[r].Length || double.IsNaN(_lastZ[r][c]))
        {
            HoverLabel.Text = "";
            return;
        }

        double multi = _lastGrid.Multi0 + r * _lastGrid.MultiInc;
        double bank = _lastGrid.Bank0 + c * _lastGrid.BankInc;
        HoverLabel.Text = $"Bet Multi {multi:F2} · Start Bank {bank:F0} · Net {_lastZ[r][c]:+0.00;-0.00}%";
    }

    private void Viewport_MouseLeave(object sender, MouseEventArgs e) => HoverLabel.Text = "";

    // ---- 2D history chart (Chart.js line chart equivalent) ----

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

            // Win/loss markers on the bank line, green/red like the web chart's points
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

    // ---- 3D surface (Plotly surface plot equivalent) ----

    private void UpdateSurface(double[][] z, PlotGrid grid)
    {
        _lastZ = z;
        _lastGrid = grid;

        int rows = z.Length;
        if (rows == 0) { SurfaceVisual.Content = null; return; }

        // NaN cells (turbo cells still in flight) simply get no vertex.
        double zMin = double.MaxValue, zMax = double.MinValue;
        foreach (var row in z)
            foreach (var v in row)
            {
                if (double.IsNaN(v)) continue;
                if (v < zMin) zMin = v;
                if (v > zMax) zMax = v;
            }
        if (zMin == double.MaxValue) { SurfaceVisual.Content = null; return; }
        double zRange = Math.Max(zMax - zMin, 1e-9);

        // World scale: grid steps of 1 in X (bet multi) and Z (start bank); height normalized
        // so the tallest surface is comparable to the grid footprint. The mesh is centered at
        // the origin so turntable rotation pivots on the model's center, not a corner.
        int maxCols = z.Max(r => r.Length);
        double heightScale = Math.Max(rows, maxCols) * 0.5 / zRange;
        double xMid = (rows - 1) / 2.0;
        double zMid = (maxCols - 1) / 2.0;
        double yMid = zRange * heightScale / 2.0;

        _meshXMid = xMid; _meshZMid = zMid; _meshYMid = yMid;
        _meshHeightScale = heightScale; _meshZMin = zMin;

        var mesh = new MeshGeometry3D();
        var index = new Dictionary<(int r, int c), int>();

        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < z[r].Length; c++)
            {
                if (double.IsNaN(z[r][c])) continue;
                double t = (z[r][c] - zMin) / zRange;
                index[(r, c)] = mesh.Positions.Count;
                mesh.Positions.Add(new Point3D(r - xMid, (z[r][c] - zMin) * heightScale - yMid, c - zMid));
                // Texture V maps normalized value into the vertical gradient brush.
                mesh.TextureCoordinates.Add(new Point(0.5, 1 - t));
            }
        }

        for (int r = 0; r < rows - 1; r++)
        {
            for (int c = 0; c < maxCols - 1; c++)
            {
                if (!index.TryGetValue((r, c), out int i00)) continue;
                if (!index.TryGetValue((r, c + 1), out int i01)) continue;
                if (!index.TryGetValue((r + 1, c), out int i10)) continue;
                if (!index.TryGetValue((r + 1, c + 1), out int i11)) continue;

                mesh.TriangleIndices.Add(i00); mesh.TriangleIndices.Add(i10); mesh.TriangleIndices.Add(i11);
                mesh.TriangleIndices.Add(i00); mesh.TriangleIndices.Add(i11); mesh.TriangleIndices.Add(i01);
            }
        }

        var material = new DiffuseMaterial(BuildSurfaceBrush());
        var model = new GeometryModel3D(mesh, material) { BackMaterial = material };
        model.Freeze();
        SurfaceVisual.Content = model;

        if (!_surfaceZoomed && mesh.TriangleIndices.Count > 0)
        {
            Viewport.ZoomExtents();
            _surfaceZoomed = true;
        }
    }

    private static Brush BuildSurfaceBrush()
    {
        // Vertical gradient sampled via texture V coordinate: top = high Z, bottom = low Z.
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
            GradientStops =
            {
                new GradientStop(Color.FromRgb(0xF0, 0x30, 0x35), 0.00), // high: red
                new GradientStop(Color.FromRgb(0xF9, 0xC5, 0x2B), 0.25), // yellow
                new GradientStop(Color.FromRgb(0x21, 0xB2, 0x5A), 0.50), // green
                new GradientStop(Color.FromRgb(0x21, 0x8B, 0xBB), 0.75), // teal-blue
                new GradientStop(Color.FromRgb(0x27, 0x1E, 0x66), 1.00), // low: deep indigo
            }
        };
        brush.Freeze();
        return brush;
    }
}
