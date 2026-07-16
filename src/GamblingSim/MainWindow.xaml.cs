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

        _vm.PlotSnapshot += UpdateSurface;
        _vm.PropertyChanged += OnVmPropertyChanged;
        UpdateVizLayout();

        // Keep the analytic sampler's per-axis budget matched to what's actually visible.
        Viewport.SizeChanged += (_, _) => UpdateSurfaceBudget();
        Loaded += (_, _) => UpdateSurfaceBudget();

        Closing += (_, _) => _vm.Dispose();
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.PlotEnabled))
            UpdateVizLayout();
    }

    /// <summary>With the heatmap hidden, the visualization row collapses and the tabs fill the window.</summary>
    private void UpdateVizLayout()
    {
        bool plot = _vm.PlotEnabled;

        VizSplitter.Visibility = plot ? Visibility.Visible : Visibility.Collapsed;
        if (plot)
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

    /// <summary>~1.5 analytic samples per device pixel of the viewport's larger dimension.</summary>
    private void UpdateSurfaceBudget()
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        double dim = Math.Max(Viewport.ActualWidth * dpi.DpiScaleX, Viewport.ActualHeight * dpi.DpiScaleY);
        if (dim > 0) _vm.SurfacePixelBudget = (int)Math.Ceiling(dim * 1.5);
    }

    /// <summary>Plotly-style hover: name the grid cell under the cursor.</summary>
    private void Viewport_MouseMove(object sender, MouseEventArgs e)
    {
        // Analytic (Fast): no hover — FindNearestPoint hit-tests the whole mesh per
        // mouse move, which is the expensive part on very large renders.
        if (_vm.SurfaceView == 2) { HoverLabel.Text = ""; return; }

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
        string cell = $"Bet Multi {multi:F2} · Start Bank {bank:F0}";
        double v = _lastZ[r][c];

        if (_vm.SurfaceView == 0)
        {
            HoverLabel.Text = $"{cell} · Net {v:+0.00;-0.00}%";
        }
        else
        {
            // Analytic/Residual: also name the ladder depth K — the wave band this cell sits in.
            var mp = _vm.ModelParams;
            int depth = AnalyticModel.Evaluate(multi, bank, mp.MinBet, mp.WinOdds, mp.Payout).LadderDepth;
            HoverLabel.Text = _vm.SurfaceView == 1
                ? $"{cell} · Model {v:+0.00;-0.00}% · depth {depth}"
                : $"{cell} · Sim−Model {v:+0.00;-0.00}% · depth {depth}";
        }
    }

    // (SurfaceView indices: 0 Simulated · 1 Analytic · 2 Analytic Fast · 3 Residual.)

    private void Viewport_MouseLeave(object sender, MouseEventArgs e) => HoverLabel.Text = "";

    // ---- 3D surface (Plotly surface plot equivalent) ----
    // (The 2D chart and its ScottPlot rendering live in ReportWindow now.)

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

        // Flat vertex-index array instead of a Dictionary — the hashing dominated mesh
        // build time on large (analytic-size) renders.
        var mesh = new MeshGeometry3D();
        var index = new int[rows * maxCols];
        Array.Fill(index, -1);

        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < z[r].Length; c++)
            {
                if (double.IsNaN(z[r][c])) continue;
                double t = (z[r][c] - zMin) / zRange;
                index[r * maxCols + c] = mesh.Positions.Count;
                mesh.Positions.Add(new Point3D(r - xMid, (z[r][c] - zMin) * heightScale - yMid, c - zMid));
                // Texture V maps normalized value into the vertical gradient brush.
                mesh.TextureCoordinates.Add(new Point(0.5, 1 - t));
            }
        }

        for (int r = 0; r < rows - 1; r++)
        {
            for (int c = 0; c < maxCols - 1; c++)
            {
                int i00 = index[r * maxCols + c];
                int i01 = index[r * maxCols + c + 1];
                int i10 = index[(r + 1) * maxCols + c];
                int i11 = index[(r + 1) * maxCols + c + 1];
                if (i00 < 0 || i01 < 0 || i10 < 0 || i11 < 0) continue;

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
