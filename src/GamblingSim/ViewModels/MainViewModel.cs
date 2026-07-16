using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Windows.Threading;
using GamblingSim.Simulation;
using Microsoft.Win32;

namespace GamblingSim.ViewModels;

/// <summary>Axis definition of a Z matrix: cell (row, col) = (Multi0 + row*MultiInc, Bank0 + col*BankInc).</summary>
public readonly record struct PlotGrid(double Multi0, double MultiInc, double Bank0, double BankInc);

/// <summary>One preformatted leaderboard line (carrying its raw result for report generation).</summary>
public record LeaderboardRow(string Rank, string BetMulti, string StartBank, string Casino, string NetPct, string Ci, CellResult Result);

/// <summary>
/// Owns the engine, runs the simulation loop on a background thread, and snapshots
/// engine state onto bindable properties ~30x/sec. The web app did simulation,
/// reactivity, and chart redraws all on one thread; here only rendering touches the UI.
/// </summary>
public class MainViewModel : ViewModelBase, IDisposable
{
    private readonly CasinoEngine _engine = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly DispatcherTimer _snapshotTimer;

    private long _lastLifetimeRolls;
    private DateTime _lastRateSample = DateTime.UtcNow;

    private TurboSweep? _turbo;
    private volatile bool _livePaused;
    private volatile bool _mathViewPause;   // analytic views need no fresh data
    private int _lastTurboCells;

    // .NET monitors are not fair: the unthrottled sim loop re-acquires the engine lock
    // fast enough to starve the UI thread indefinitely. UI-side lock takers register
    // here and the sim loop yields until they're served.
    private int _uiWaiters;

    private void EngineLocked(Action action)
    {
        Interlocked.Increment(ref _uiWaiters);
        try { lock (_engine.Sync) action(); }
        finally { Interlocked.Decrement(ref _uiWaiters); }
    }

    private readonly Leaderboard _leaderboard = new();
    private int _lastLeaderboardVersion = -1;

    public System.Collections.ObjectModel.ObservableCollection<LeaderboardRow> LeaderboardEntries { get; } = new();

    /// <summary>Raised on the UI thread when the Z matrix changed (new sweep cell, turbo progress, or CSV import).</summary>
    public event Action<double[][], PlotGrid>? PlotSnapshot;

    private PlotGrid EngineGridNoLock() => new(
        _engine.SweepMultiOrigin, _engine.PlayerBetMultiIncrement,
        _engine.SweepBankOrigin, _engine.PlayerStartBankIncrement);

    /// <summary>
    /// Display-side history window for the 3D surface: only the most recent rows are
    /// shown (0 = auto: as many rows as the surface is wide, keeping it square-ish).
    /// The window is anchored to the newest row that actually HAS data — a running turbo
    /// pre-sizes the matrix with NaN rows, and trimming to the tail of those would blank
    /// the display. The grid origin shifts with the trim so hover labels stay correct.
    /// </summary>
    private void PushPlot(double[][] z, PlotGrid grid)
    {
        _lastRawZ = z;
        _lastRawGrid = grid;

        int keep = PlotHistoryRows;
        if (keep <= 0) keep = Math.Max(1, z.Length == 0 ? 1 : z.Max(r => r.Length));

        int lastDataRow = -1;
        for (int r = z.Length - 1; r >= 0; r--)
        {
            if (z[r].Any(double.IsFinite)) { lastDataRow = r; break; }
        }

        if (lastDataRow >= 0)
        {
            int end = lastDataRow + 1;             // exclusive
            int start = Math.Max(0, end - keep);
            if (start > 0 || end < z.Length)
            {
                z = z[start..end];
                grid = grid with { Multi0 = grid.Multi0 + start * grid.MultiInc };
            }
        }

        if (_surfaceView != 0)
        {
            var mz = ApplyModelView(z, ref grid);
            if (mz == null) return;   // analytic surface unchanged — skip an identical mesh rebuild
            z = mz;
        }
        PlotSnapshot?.Invoke(z, grid);
    }

    /// <summary>
    /// Analytic: the closed-form surface over the same window — a full rectangle with no
    /// holes, rendered even before any simulation exists. Residual: simulated − model per
    /// measured cell; NaN where there's no data or the model is only approximate.
    /// </summary>
    private double[][]? ApplyModelView(double[][] z, ref PlotGrid grid)
    {
        double minBet = 0, odds = 0, payout = 0;
        int cols = 0;
        EngineLocked(() =>
        {
            minBet = _engine.CasinoMinBet;
            odds = _engine.CasinoWinOdds;
            payout = _engine.CasinoPayoutRate;
            cols = _engine.PlotStartBankDataSetSize;
        });
        ModelParams = (minBet, odds, payout);

        if (_surfaceView is 1 or 2)
        {
            int rows = Math.Max(z.Length, _plotHistoryRows > 0 ? _plotHistoryRows : cols);

            // Screen-density decimation: past ~1.5 samples per viewport pixel, extra
            // vertices are invisible — sample the formula at a stride instead, so huge
            // grids render at bounded mesh cost. Increments scale with the stride, which
            // keeps hover labels exact at the sampled coordinates.
            int budget = Math.Max(300, SurfacePixelBudget);
            int strideR = Math.Max(1, (rows + budget - 1) / budget);
            int strideC = Math.Max(1, (cols + budget - 1) / budget);
            int rowsS = (rows + strideR - 1) / strideR;
            int colsS = (cols + strideC - 1) / strideC;
            var dGrid = grid with { MultiInc = grid.MultiInc * strideR, BankInc = grid.BankInc * strideC };

            var key = (rowsS, colsS, dGrid, minBet, odds, payout);
            if (key == _analyticKey) return null;   // identical to what's already on screen
            _analyticKey = key;

            grid = dGrid;
            return AnalyticModel.Surface(rowsS, colsS,
                dGrid.Multi0, dGrid.MultiInc, dGrid.Bank0, dGrid.BankInc, minBet, odds, payout);
        }

        var g = grid;   // lambdas can't capture the ref parameter (residual never rewrites it)
        var rz = new double[z.Length][];
        Parallel.For(0, z.Length, r =>
        {
            var row = new double[z[r].Length];
            double multi = g.Multi0 + r * g.MultiInc;
            for (int c = 0; c < row.Length; c++)
            {
                double v = z[r][c];
                if (!double.IsFinite(v)) { row[c] = double.NaN; continue; }
                var m = AnalyticModel.Evaluate(multi, g.Bank0 + c * g.BankInc, minBet, odds, payout);
                row[c] = m.Exact ? v - m.NetPct : double.NaN;
            }
            rz[r] = row;
        });
        return rz;
    }

    public ICommand RestartCommand { get; }
    public ICommand ExportCsvCommand { get; }
    public ICommand ImportCsvCommand { get; }
    public ICommand ErrorUpCommand { get; }
    public ICommand ErrorDownCommand { get; }
    public ICommand GenerateReportCommand { get; }
    public ICommand ReportAllCommand { get; }
    public ICommand TurboCommand { get; }
    public ICommand ValidateModelCommand { get; }

    public MainViewModel()
    {
        RestartCommand = new RelayCommand(Restart);
        ExportCsvCommand = new RelayCommand(ExportCsv);
        ImportCsvCommand = new RelayCommand(ImportCsv);
        ErrorUpCommand = new RelayCommand(() => TargetErrorPct += 0.05);
        ErrorDownCommand = new RelayCommand(() => TargetErrorPct -= 0.05);
        GenerateReportCommand = new RelayCommandP(GenerateReport);
        ReportAllCommand = new RelayCommand(() => GenerateReport(null));
        TurboCommand = new RelayCommand(ToggleTurbo);
        ValidateModelCommand = new RelayCommand(ValidateModel);

        _snapshotTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _snapshotTimer.Tick += (_, _) => Snapshot();
        _snapshotTimer.Start();

        Task.Run(() => SimLoop(_cts.Token));
    }

    // ---- Simulation loop (replaces the web app's setTimeout(runTimer, autoRollRate)) ----

    private void SimLoop(CancellationToken ct)
    {
        // Unthrottled: the web app's roll-rate pacing only existed so the sim wouldn't
        // freeze the browser tab. Hold the lock for ~4ms batches so the 30Hz snapshot
        // timer can slip in between.
        var sw = new Stopwatch();
        while (!ct.IsCancellationRequested)
        {
            // While a turbo sweep runs it owns the sweep state; the live table waits.
            // Analytic views pause the sim too — a math render needs no new samples.
            if (_livePaused || _mathViewPause)
            {
                try { Task.Delay(100, ct).Wait(ct); } catch (OperationCanceledException) { break; }
                continue;
            }

            sw.Restart();
            lock (_engine.Sync)
            {
                do
                {
                    for (int i = 0; i < 512; i++) _engine.PlayRound();
                } while (sw.ElapsedMilliseconds < 4 && Volatile.Read(ref _uiWaiters) == 0);
            }
            while (Volatile.Read(ref _uiWaiters) > 0) Thread.Yield();
            Thread.Yield();
        }
    }

    // ---- UI snapshot ----

    private void Snapshot()
    {
        double[][]? plotZ = null;
        CellResult[]? newResults = null;
        PlotGrid grid = default;
        (int Rows, int Cols, double Multi0, double MultiInc, double Bank0, double BankInc,
            double MinBet, double Odds, double Payout, double MaxBet) modelKey = default;
        bool sampleTick = false;

        EngineLocked(() =>
        {
            grid = EngineGridNoLock();

            if (_engine.PendingResults.Count > 0)
            {
                newResults = _engine.PendingResults.ToArray();
                _engine.PendingResults.Clear();
            }

            double ciHw = _engine.CurrentCiHalfWidth;
            CiReadoutText = _engine.CellEpisodes < 2
                ? "collecting…"
                : $"±{ciHw:F2}% @ {_engine.CellEpisodes:N0} eps";
            int row = _engine.PlotZData.Count;
            int col = _engine.PlotZData[^1].Count;
            SweepText = $"Sweep: bet-multi row {row} · start-bank col {col}/{_engine.PlotStartBankDataSetSize}";

            // The sweep mutates these settings as it advances; keep the inputs in sync.
            Raise(nameof(PlayerStartBank));
            Raise(nameof(PlayerMaxBank));
            Raise(nameof(PlayerBetMulti));

            if (_engine.PlotDirty)
            {
                plotZ = _engine.PlotZData.Select(r => r.ToArray()).ToArray();
                _engine.PlotDirty = false;
            }

            var now = DateTime.UtcNow;
            double secs = (now - _lastRateSample).TotalSeconds;
            if (secs >= 1)
            {
                double rate = (_engine.LifetimeRolls - _lastLifetimeRolls) / secs;
                RollsPerSecondText = _mathViewPause && _turbo == null
                                   ? "sim paused — math view"
                                   : rate >= 1_000_000 ? (rate / 1_000_000).ToString("F2") + "M rolls/s"
                                   : rate >= 1_000 ? (rate / 1_000).ToString("F1") + "K rolls/s"
                                   : rate.ToString("F0") + " rolls/s";
                _lastLifetimeRolls = _engine.LifetimeRolls;
                _lastRateSample = now;

                sampleTick = true;
                int cols = _engine.PlotStartBankDataSetSize;
                int rows = Math.Max(_engine.PlotZData.Count,
                    Math.Min(_plotHistoryRows > 0 ? _plotHistoryRows : cols, 5000));
                modelKey = (rows, cols,
                    _engine.SweepMultiOrigin, _engine.PlayerBetMultiIncrement,
                    _engine.SweepBankOrigin, _engine.PlayerStartBankIncrement,
                    _engine.CasinoMinBet, _engine.CasinoWinOdds, _engine.CasinoPayoutRate,
                    _engine.CasinoMaxBet);
            }
        });

        if (sampleTick && modelKey != _lastModelKey)
        {
            _lastModelKey = modelKey;
            ModelParams = (modelKey.MinBet, modelKey.Odds, modelKey.Payout);
            var key = modelKey;
            Task.Run(() =>   // the optimum scan can cover millions of cells; keep it off the UI thread
            {
                double edgePct = AnalyticModel.HouseEdgePerWagered(key.Odds, key.Payout) * 100;
                var best = AnalyticModel.Optimum(key.Rows, key.Cols, key.Multi0, key.MultiInc,
                    key.Bank0, key.BankInc, key.MinBet, key.Odds, key.Payout);
                string edgeLine = edgePct > 0
                    ? $"House edge {edgePct:F2}% of every $ wagered — every strategy is EV-negative; the crests only approach 0."
                    : edgePct < 0
                    ? $"PLAYER edge {(-edgePct):F2}% of every $ wagered — every strategy is EV-positive."
                    : "Fair game (zero edge): every strategy nets 0 in expectation.";
                ModelReadoutText = double.IsFinite(best.NetPct)
                    ? edgeLine + $"\nModel best on this grid: multi {best.Multi:F2} · bank {best.Bank:F0} → {best.NetPct:+0.00;-0.00}%"
                    : edgeLine;

                // The same optimum with the table's max bet enforced in the ladder — the
                // real-casino ceiling next to the uncapped sandbox (the sim never caps bets).
                var capped = AnalyticModel.Optimum(key.Rows, key.Cols, key.Multi0, key.MultiInc,
                    key.Bank0, key.BankInc, key.MinBet, key.Odds, key.Payout, key.MaxBet);
                string capLabel = $"Casino best on this grid (table max ${key.MaxBet:N0}): ";
                CasinoBestText = !double.IsFinite(capped.NetPct)
                    ? capLabel + "no strategy places a bet under this cap."
                    : capLabel + $"multi {capped.Multi:F2} · bank {capped.Bank:F0} → {capped.NetPct:+0.00;-0.00}%"
                        + (capped == best ? " (cap never binds here)" : "");
            });
        }

        if (plotZ != null && PlotEnabled) PushPlot(plotZ, grid);

        if (newResults != null)
            foreach (var r in newResults) _leaderboard.Report(r);

        PollTurbo();
        RefreshLeaderboard();
    }

    public bool LeaderboardEmpty => LeaderboardEntries.Count == 0;

    private DateTime _lastLeaderboardRefresh = DateTime.MinValue;

    /// <summary>
    /// Update the bound rows in place, and no more than ~3x/sec. A full Clear+re-add at
    /// 30Hz while turbo streams hundreds of results/sec churns the UI Automation tree
    /// hard enough that accessibility clients (screen readers, UIA tests) get
    /// ElementNotAvailable errors walking it mid-rebuild.
    /// </summary>
    private void RefreshLeaderboard()
    {
        if (_leaderboard.Version == _lastLeaderboardVersion) return;

        var now = DateTime.UtcNow;
        if ((now - _lastLeaderboardRefresh).TotalMilliseconds < 300) return;
        _lastLeaderboardRefresh = now;
        _lastLeaderboardVersion = _leaderboard.Version;
        bool wasEmpty = LeaderboardEmpty;

        var top = _leaderboard.Top();
        for (int i = 0; i < top.Count; i++)
        {
            var r = top[i];
            var row = new LeaderboardRow(
                (i + 1).ToString(),
                r.BetMulti.ToString("F2"),
                r.StartBank.ToString("F0"),
                $"{r.WinOdds:F1}% / {r.PayoutRate:F1}x",
                $"{r.NetPct:+0.00;-0.00}%",
                double.IsFinite(r.CiHalfWidth) ? $"±{r.CiHalfWidth:F2}" : "±?",
                r);

            if (i < LeaderboardEntries.Count)
            {
                if (LeaderboardEntries[i] != row) LeaderboardEntries[i] = row;
            }
            else
            {
                LeaderboardEntries.Add(row);
            }
        }
        while (LeaderboardEntries.Count > top.Count)
            LeaderboardEntries.RemoveAt(LeaderboardEntries.Count - 1);

        if (wasEmpty != LeaderboardEmpty) Raise(nameof(LeaderboardEmpty));
    }

    private void PollTurbo()
    {
        if (_turbo == null) return;

        while (_turbo.Results.TryDequeue(out var result))
        {
            _leaderboard.Report(result);
            if (_validating) AccumulateValidation(result);
        }

        if (!_turbo.IsFinished)
        {
            double secs = Math.Max(_turbo.Elapsed.Elapsed.TotalSeconds, 0.001);
            long rolls = _turbo.RollsSoFar;
            double rate = rolls / secs;
            int done = _turbo.CellsDone;
            double eta = done > 0 ? secs / done * (_turbo.CellsTotal - done) : 0;
            TurboStatusText = $"TURBO {done}/{_turbo.CellsTotal} cells · {FormatRate(rate)} · ETA {eta:F0}s";

            if (_validating && _valCount > 0)
                ValidationText = $"comparing… {_valCount:N0} cells · {100.0 * _valCover195 / _valCount:F1}% within ±1.96σ";

            // Push the growing surface (incomplete cells are NaN; the mesh skips them).
            if (done != _lastTurboCells && PlotEnabled)
            {
                _lastTurboCells = done;
                PushPlot(_turbo.CopyZ(),
                    new PlotGrid(_turbo.Multi0, _turbo.MultiInc, _turbo.Bank0, _turbo.BankInc));
            }
            return;
        }

        // Finished (or stopped): merge everything completed — turbo is additive now.
        var turbo = _turbo;
        _turbo = null;
        _livePaused = false;

        while (turbo.Results.TryDequeue(out var result))
        {
            _leaderboard.Report(result);
            if (_validating) AccumulateValidation(result);
        }

        double elapsed = turbo.Elapsed.Elapsed.TotalSeconds;
        double[][] plotZ = Array.Empty<double[]>();
        PlotGrid grid = default;
        EngineLocked(() =>
        {
            _engine.ReplacePlotData(turbo.ToPlotData());
            _engine.PlotDirty = false;
            plotZ = _engine.PlotZData.Select(r => r.ToArray()).ToArray();
            grid = EngineGridNoLock();
        });
        if (PlotEnabled) PushPlot(plotZ, grid);

        string work = $"{turbo.CellsDone:N0}/{turbo.CellsTotal:N0} cells, {turbo.RollsSoFar:N0} rolls "
            + $"in {elapsed:F1}s ({FormatRate(turbo.RollsSoFar / Math.Max(elapsed, 0.001))})";
        TurboStatusText = turbo.WasCancelled
            ? $"Turbo stopped — progress kept: {work}"
            : $"Turbo complete to {turbo.Rows} rows: {work}";

        if (_validating) FinishValidation(turbo.WasCancelled);

        Raise(nameof(TurboRunning));
        Raise(nameof(TurboButtonText));
    }

    private static string FormatRate(double rate)
        => rate >= 1_000_000 ? (rate / 1_000_000).ToString("F1") + "M rolls/s"
         : rate >= 1_000 ? (rate / 1_000).ToString("F1") + "K rolls/s"
         : rate.ToString("F0") + " rolls/s";

    private void ToggleTurbo()
    {
        if (_turbo != null)
        {
            _turbo.Cancel();
            return; // PollTurbo finalizes once the workers exit
        }

        _lastTurboCells = 0;
        _livePaused = true;
        EngineLocked(() => _turbo = new TurboSweep(_engine, TurboRows));
        TurboStatusText = "TURBO starting…";
        Raise(nameof(TurboRunning));
        Raise(nameof(TurboButtonText));
    }

    public bool TurboRunning => _turbo != null;
    public string TurboButtonText => _turbo != null ? "Stop Turbo Sweep" : "Start Turbo Sweep";

    private int _turboRows = 50;
    public int TurboRows { get => _turboRows; set => Set(ref _turboRows, Math.Clamp(value, 1, 10000)); }

    private string _turboStatusText = "idle";
    public string TurboStatusText { get => _turboStatusText; private set => Set(ref _turboStatusText, value); }

    // ---- Analytic model (the closed form behind the surface; see AnalyticModel) ----

    private double[][]? _lastRawZ;
    private PlotGrid _lastRawGrid;
    private (int, int, PlotGrid, double, double, double) _analyticKey;
    private (int Rows, int Cols, double Multi0, double MultiInc, double Bank0, double BankInc,
        double MinBet, double Odds, double Payout, double MaxBet) _lastModelKey;

    /// <summary>0 = Simulated · 1 = Analytic · 2 = Analytic (Fast, no hover) · 3 = Residual (sim − model).</summary>
    private int _surfaceView;
    public int SurfaceView
    {
        get => _surfaceView;
        set
        {
            if (!Set(ref _surfaceView, Math.Clamp(value, 0, 3))) return;

            // A math render needs no fresh data — stop burning a core on the live sweep.
            // (Residual keeps it running: it exists to compare against incoming cells.)
            _mathViewPause = _surfaceView is 1 or 2;

            if (!PlotEnabled) return;

            // Re-render the last surface through the new lens; the analytic view needs no data.
            _analyticKey = default;   // force the analytic rebuild after a round trip through other views
            if (_lastRawZ != null) PushPlot(_lastRawZ, _lastRawGrid);
            else
            {
                PlotGrid grid = default;
                EngineLocked(() => grid = EngineGridNoLock());
                PushPlot(Array.Empty<double[]>(), grid);
            }
        }
    }

    /// <summary>Casino-parameter snapshot so hover-label model lookups don't need the engine lock.</summary>
    public (double MinBet, double WinOdds, double Payout) ModelParams { get; private set; } = (1, 48.6, 1);

    /// <summary>
    /// Analytic-view sample budget per axis: ~1.5× the viewport's larger dimension in
    /// device pixels (kept current by the window on resize). More samples than this are
    /// sub-pixel and only cost mesh weight.
    /// </summary>
    public int SurfacePixelBudget { get; set; } = 1200;

    private string _modelReadoutText = "…";
    public string ModelReadoutText { get => _modelReadoutText; private set => Set(ref _modelReadoutText, value); }

    private string _casinoBestText = "…";
    public string CasinoBestText { get => _casinoBestText; private set => Set(ref _casinoBestText, value); }

    private string _validationText = "Not yet run.";
    public string ValidationText { get => _validationText; private set => Set(ref _validationText, value); }

    // ---- Model validation: backtest the closed form against freshly simulated cells.
    // Each turbo cell arrives with a 95% CI; if the model is exact, its z-score
    // (sim − model) / SE is standard normal, so ~95% of cells must land within ±1.96σ. ----

    private bool _validating;
    private double _valMinBet;
    private int _valCount, _valFinite, _valCover195, _valCover3, _valNonExact;
    private double _valSumZ, _valMaxAbsZ;
    private readonly List<(double Multi, double Bank, double Sim, double Model, double Z)> _valOutliers = new();

    private void ValidateModel()
    {
        if (_turbo != null) return;   // a sweep is already running

        _validating = true;
        _valCount = _valFinite = _valCover195 = _valCover3 = _valNonExact = 0;
        _valSumZ = _valMaxAbsZ = 0;
        _valOutliers.Clear();

        _lastTurboCells = 0;
        _livePaused = true;
        EngineLocked(() =>
        {
            _valMinBet = _engine.CasinoMinBet;
            _turbo = new TurboSweep(_engine, TurboRows);
        });
        TurboStatusText = "TURBO starting…";
        ValidationText = "comparing…";
        Raise(nameof(TurboRunning));
        Raise(nameof(TurboButtonText));
    }

    private void AccumulateValidation(in CellResult r)
    {
        var m = AnalyticModel.Evaluate(r.BetMulti, r.StartBank, _valMinBet, r.WinOdds, r.PayoutRate);
        if (!m.Exact) { _valNonExact++; return; }

        double se = r.CiHalfWidth / 1.96;
        double z = se > 0 ? (r.NetPct - m.NetPct) / se
                 : Math.Abs(r.NetPct - m.NetPct) < 1e-9 ? 0 : double.PositiveInfinity;

        _valCount++;
        double abs = Math.Abs(z);
        if (double.IsFinite(z)) { _valFinite++; _valSumZ += z; }
        if (abs <= 1.96) _valCover195++;
        if (abs <= 3) _valCover3++;
        if (abs > _valMaxAbsZ) _valMaxAbsZ = abs;
        if (abs > 1.96 && _valOutliers.Count < 100_000)
            _valOutliers.Add((r.BetMulti, r.StartBank, r.NetPct, m.NetPct, z));
    }

    private void FinishValidation(bool cancelled)
    {
        _validating = false;
        string prefix = cancelled ? "Validation (stopped early)" : "Validation";
        if (_valCount == 0)
        {
            ValidationText = prefix + ": no cells compared — the sweep produced no new cells.";
            return;
        }

        double cover = 100.0 * _valCover195 / _valCount;
        double cover3 = 100.0 * _valCover3 / _valCount;
        double meanZ = _valFinite > 0 ? _valSumZ / _valFinite : 0;

        string csvName = "";
        try { csvName = WriteValidationCsv(); } catch { /* the stats above still display */ }

        ValidationText =
            $"{prefix}: {_valCount:N0} cells\n"
            + $"{cover:F1}% within ±1.96σ (expect ≈95) · {cover3:F2}% within ±3σ (expect ≈99.7)\n"
            + $"mean z {meanZ:+0.000;-0.000} (expect ≈0) · max |z| {_valMaxAbsZ:F1}"
            + (_valNonExact > 0 ? $" · {_valNonExact:N0} outside the exact domain (skipped)" : "")
            + (csvName.Length > 0 ? $"\nCSV: {csvName}" : "");
    }

    /// <summary>Summary line + the worst 1000 disagreeing cells, into the reports folder.</summary>
    private string WriteValidationCsv()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("# GamblingSim model validation - simulated cells vs the closed-form expectation");
        sb.AppendLine($"# cells,{_valCount},within1.96sigma%,{100.0 * _valCover195 / _valCount:F2}"
            + $",within3sigma%,{100.0 * _valCover3 / _valCount:F2}"
            + $",meanZ,{(_valFinite > 0 ? _valSumZ / _valFinite : 0):F4},maxAbsZ,{_valMaxAbsZ:F2}"
            + $",nonExactSkipped,{_valNonExact}");
        sb.AppendLine("Bet Multi,Start Bank,Simulated Net %,Model Net %,z");
        foreach (var o in _valOutliers.OrderByDescending(o => Math.Abs(o.Z)).Take(1000))
            sb.AppendLine($"{o.Multi:F3},{o.Bank:F2},{o.Sim:F4},{o.Model:F4},{o.Z:F2}");

        Directory.CreateDirectory(ReportIo.ReportsDir);
        string name = "model_validation_" + DateTimeOffset.Now.ToString("yyyyMMdd_HHmmss") + ".csv";
        File.WriteAllText(Path.Combine(ReportIo.ReportsDir, name), sb.ToString());
        return name;
    }

    // ---- Commands ----

    private void Restart()
    {
        PlotGrid grid = default;
        EngineLocked(() =>
        {
            _engine.ResetSweep();
            _engine.PendingResults.Clear();
            _engine.PlotDirty = false;
            grid = EngineGridNoLock();
        });
        _leaderboard.Clear();
        RefreshLeaderboard();
        PushPlot(Array.Empty<double[]>(), grid);
    }

    /// <summary>
    /// Export strategies to a report config JSON (one row, or the whole board when the
    /// parameter is null) and open an independent report window replaying them.
    /// </summary>
    private void GenerateReport(object? param)
    {
        var results = param is LeaderboardRow row
            ? new List<CellResult> { row.Result }
            : _leaderboard.Top();
        if (results.Count == 0) return;

        double minBet = ReadEngine(e => e.CasinoMinBet);
        var config = ReportIo.FromResults(results, minBet);
        string path = ReportIo.Save(config);
        new ReportWindow(config, path).Show();
    }

    private void ExportCsv()
    {
        string csv = "";
        EngineLocked(() => csv = PlotCsv.Export(_engine.PlotZData));

        var dialog = new SaveFileDialog
        {
            Filter = "CSV files (*.csv)|*.csv",
            FileName = "plot_data_" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + ".csv"
        };
        if (dialog.ShowDialog() == true)
            File.WriteAllText(dialog.FileName, csv);
    }

    private void ImportCsv()
    {
        var dialog = new OpenFileDialog { Filter = "CSV files (*.csv)|*.csv" };
        if (dialog.ShowDialog() != true) return;

        var data = PlotCsv.Parse(File.ReadAllText(dialog.FileName));
        double[][] plotZ = Array.Empty<double[]>();
        PlotGrid grid = default;
        EngineLocked(() =>
        {
            _engine.ReplacePlotData(data);
            plotZ = _engine.PlotZData.Select(r => r.ToArray()).ToArray();
            _engine.PlotDirty = false;
            grid = EngineGridNoLock();
        });
        PushPlot(plotZ, grid);
    }

    public void Dispose()
    {
        _snapshotTimer.Stop();
        _cts.Cancel();
    }

    // ---- Settings (two-way bound; proxied to the engine under its lock) ----

    private T ReadEngine<T>(Func<CasinoEngine, T> get)
    {
        T result = default!;
        EngineLocked(() => result = get(_engine));
        return result;
    }

    private void WriteEngine(Action<CasinoEngine> set, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    { EngineLocked(() => set(_engine)); Raise(name); }

    public bool PlotEnabled { get => ReadEngine(e => e.PlotEnabled); set => WriteEngine(e => e.PlotEnabled = value); }

    public bool RollOnlySafe { get => ReadEngine(e => e.RollOnlySafe); set => WriteEngine(e => e.RollOnlySafe = value); }

    public double TargetErrorPct
    {
        get => ReadEngine(e => e.TargetErrorPct);
        set => WriteEngine(e => e.TargetErrorPct = Math.Clamp(Math.Round(value, 2), 0.05, 5.0));
    }

    private int _plotHistoryRows;
    /// <summary>Rows of the surface to display; 0 = auto (match the width, stay square).</summary>
    public int PlotHistoryRows { get => _plotHistoryRows; set => Set(ref _plotHistoryRows, Math.Clamp(value, 0, 100000)); }

    public int LeaderboardSize
    {
        get => _leaderboard.Capacity;
        set
        {
            _leaderboard.Capacity = Math.Clamp(value, 1, 100);
            Raise();
            _lastLeaderboardVersion = -1; // force a rebuild at the next snapshot
        }
    }

    public double CasinoPayoutRate { get => ReadEngine(e => e.CasinoPayoutRate); set => WriteEngine(e => e.CasinoPayoutRate = value); }
    public double CasinoWinOdds { get => ReadEngine(e => e.CasinoWinOdds); set => WriteEngine(e => e.CasinoWinOdds = Math.Clamp(value, 0, 100)); }
    public double CasinoMinBet { get => ReadEngine(e => e.CasinoMinBet); set => WriteEngine(e => e.CasinoMinBet = value); }

    /// <summary>Informational only: never enforced by the simulation — it drives the
    /// "casino best on grid" readout so the real-table ceiling stays visible.</summary>
    public double CasinoMaxBet { get => ReadEngine(e => e.CasinoMaxBet); set => WriteEngine(e => e.CasinoMaxBet = value); }

    // ---- Real-world presets (Settings card dropdown) ----

    public CasinoPreset[] Presets => CasinoPresets.All;

    private int _presetIndex = -1;
    public int PresetIndex
    {
        get => _presetIndex;
        set
        {
            if (!Set(ref _presetIndex, value)) return;
            if (value >= 0 && value < CasinoPresets.All.Length)
                ApplyPreset(CasinoPresets.All[value]);
        }
    }

    /// <summary>
    /// Fill the casino + player config with the preset's real-table values, then restart
    /// the sweep — the existing surface/leaderboard are meaningless under different odds.
    /// Assignments go through the public setters so origins re-seat and the UI refreshes.
    /// </summary>
    private void ApplyPreset(CasinoPreset p)
    {
        CasinoWinOdds = p.WinOddsPct;
        CasinoPayoutRate = p.PayoutRate;
        CasinoMinBet = p.MinBet;
        CasinoMaxBet = p.TableMaxBet;
        PlayerStartBank = p.StartBank;          // also re-seats SweepBankOrigin
        PlayerMaxBank = p.StartBank;
        PlayerStartBankIncrement = p.BankIncrement;
        Restart();
    }

    // User edits to start bank / bet multi also move the canonical sweep-grid origin;
    // the sweep's own advancement never does.
    public double PlayerStartBank { get => ReadEngine(e => e.PlayerStartBank); set => WriteEngine(e => { e.PlayerStartBank = value; e.SweepBankOrigin = value; }); }
    public double PlayerMaxBank { get => ReadEngine(e => e.PlayerMaxBank); set => WriteEngine(e => e.PlayerMaxBank = value); }
    public double PlayerBetMulti { get => ReadEngine(e => e.PlayerBetMulti); set => WriteEngine(e => { e.PlayerBetMulti = value; e.SweepMultiOrigin = value; }); }
    public double PlayerStartBankIncrement { get => ReadEngine(e => e.PlayerStartBankIncrement); set => WriteEngine(e => e.PlayerStartBankIncrement = value); }
    public double PlayerBetMultiIncrement { get => ReadEngine(e => e.PlayerBetMultiIncrement); set => WriteEngine(e => e.PlayerBetMultiIncrement = value); }

    public int PlotStartBankDataSetSize { get => ReadEngine(e => e.PlotStartBankDataSetSize); set => WriteEngine(e => e.PlotStartBankDataSetSize = Math.Max(2, value)); }

    // ---- Read-only stats (set by Snapshot) ----

    private string _ciReadoutText = "collecting…"; public string CiReadoutText { get => _ciReadoutText; private set => Set(ref _ciReadoutText, value); }

    private string _rollsPerSecondText = "warming up…"; public string RollsPerSecondText { get => _rollsPerSecondText; private set => Set(ref _rollsPerSecondText, value); }
    private string _sweepText = ""; public string SweepText { get => _sweepText; private set => Set(ref _sweepText, value); }
}
