using System;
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

/// <summary>One preformatted leaderboard line.</summary>
public record LeaderboardRow(string Rank, string BetMulti, string StartBank, string Casino, string NetPct, string Ci);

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

    /// <summary>Raised on the UI thread with the latest chart points (or empty when chart is off).</summary>
    public event Action<RollPoint[]>? ChartSnapshot;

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
        PlotSnapshot?.Invoke(z, grid);
    }

    public ICommand RestartCommand { get; }
    public ICommand ExportCsvCommand { get; }
    public ICommand ImportCsvCommand { get; }
    public ICommand ErrorUpCommand { get; }
    public ICommand ErrorDownCommand { get; }
    public ICommand TurboCommand { get; }

    public MainViewModel()
    {
        RestartCommand = new RelayCommand(Restart);
        ExportCsvCommand = new RelayCommand(ExportCsv);
        ImportCsvCommand = new RelayCommand(ImportCsv);
        ErrorUpCommand = new RelayCommand(() => TargetErrorPct += 0.05);
        ErrorDownCommand = new RelayCommand(() => TargetErrorPct -= 0.05);
        TurboCommand = new RelayCommand(ToggleTurbo);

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
            if (_livePaused)
            {
                try { Task.Delay(100, ct).Wait(ct); } catch (OperationCanceledException) { break; }
                continue;
            }

            // Watch mode: with the chart on, full speed is meaningless (the chart clears
            // every episode) and the per-roll chart bookkeeping allocates inside the lock
            // hard enough to stall the UI in GC. Drop to a human-watchable pace instead.
            bool watch;
            lock (_engine.Sync) watch = _engine.ChartEnabled;
            if (watch)
            {
                lock (_engine.Sync)
                {
                    for (int i = 0; i < 8; i++) _engine.PlayRound();
                }
                try { Task.Delay(33, ct).Wait(ct); } catch (OperationCanceledException) { break; }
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
        RollPoint[]? chartPoints = null;
        double[][]? plotZ = null;
        CellResult[]? newResults = null;
        PlotGrid grid = default;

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
            Wins = _engine.Wins;
            TotalRolls = _engine.TotalRolls;
            WinRateText = _engine.WinRate.ToString("F2") + "%";
            AvgProfitText = _engine.AvgProfit;
            HighestBetText = _engine.PlayerHighestBet.ToString("F2");
            HighestPayoutText = _engine.PlayerHighestPayout.ToString("F2");

            BankText = _engine.PlayerBank.ToString("F2");
            TakeHomeText = _engine.PlayerTakeHome.ToString("F2");
            SafeBetsText = _engine.SafeBetCount.ToString();
            BustOddsText = _engine.SafeBetOdds;
            BetText = _engine.PlayerCurrentBet.ToString("F2") + " (Payout: " + _engine.Payout.ToString("F2") + ")";
            ProfitRatioText = _engine.BetProfitabilityRatio.ToString("F3");
            InvestmentText = _engine.PlayerInvestment.ToString("F2");

            SavedDatasetSize = _engine.SavedDatasetSize;
            SavedPositiveRateText = _engine.SavedDataPositiveRate.ToString("F2");
            SavedAvgRollsText = _engine.SavedAverageRolls.ToString("F2");
            SavedAvgNetProfitText = _engine.SavedAverageNetProfit.ToString("F2");
            SavedAvgNetProfitPctText = _engine.SavedAverageNetProfitPercent.ToString("F2") + "%";

            int row = _engine.PlotZData.Count;
            int col = _engine.PlotZData[^1].Count;
            SweepText = $"Sweep: bet-multi row {row} · start-bank col {col}/{_engine.PlotStartBankDataSetSize}";

            // The sweep mutates these settings as it advances; keep the inputs in sync.
            Raise(nameof(PlayerStartBank));
            Raise(nameof(PlayerMaxBank));
            Raise(nameof(PlayerBetMulti));

            if (ChartEnabled) chartPoints = _engine.ChartPoints.ToArray();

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
                RollsPerSecondText = rate >= 1_000_000 ? (rate / 1_000_000).ToString("F2") + "M rolls/s"
                                   : rate >= 1_000 ? (rate / 1_000).ToString("F1") + "K rolls/s"
                                   : rate.ToString("F0") + " rolls/s";
                _lastLifetimeRolls = _engine.LifetimeRolls;
                _lastRateSample = now;
            }
        });

        if (chartPoints != null) ChartSnapshot?.Invoke(chartPoints);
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
                double.IsFinite(r.CiHalfWidth) ? $"±{r.CiHalfWidth:F2}" : "±?");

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
            _leaderboard.Report(result);

        if (!_turbo.IsFinished)
        {
            double secs = Math.Max(_turbo.Elapsed.Elapsed.TotalSeconds, 0.001);
            long rolls = _turbo.RollsSoFar;
            double rate = rolls / secs;
            int done = _turbo.CellsDone;
            double eta = done > 0 ? secs / done * (_turbo.CellsTotal - done) : 0;
            TurboStatusText = $"TURBO {done}/{_turbo.CellsTotal} cells · {FormatRate(rate)} · ETA {eta:F0}s";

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
            _leaderboard.Report(result);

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
    public int TurboRows { get => _turboRows; set => Set(ref _turboRows, Math.Clamp(value, 1, 1000)); }

    private string _turboStatusText = "idle";
    public string TurboStatusText { get => _turboStatusText; private set => Set(ref _turboStatusText, value); }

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
        ChartSnapshot?.Invoke(Array.Empty<RollPoint>());
        PlotSnapshot?.Invoke(Array.Empty<double[]>(), grid);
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

    public int History { get => ReadEngine(e => e.History); set => WriteEngine(e => e.History = Math.Clamp(value, 0, 1000)); }
    public bool ChartEnabled { get => ReadEngine(e => e.ChartEnabled); set => WriteEngine(e => e.ChartEnabled = value); }
    public bool PlotEnabled { get => ReadEngine(e => e.PlotEnabled); set => WriteEngine(e => e.PlotEnabled = value); }

    public bool RollOnlySafe { get => ReadEngine(e => e.RollOnlySafe); set => WriteEngine(e => e.RollOnlySafe = value); }

    public double TargetErrorPct
    {
        get => ReadEngine(e => e.TargetErrorPct);
        set => WriteEngine(e => e.TargetErrorPct = Math.Clamp(Math.Round(value, 2), 0.05, 5.0));
    }

    private bool _showLegacy;
    public bool ShowLegacy { get => _showLegacy; set => Set(ref _showLegacy, value); }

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

    // User edits to start bank / bet multi also move the canonical sweep-grid origin;
    // the sweep's own advancement never does.
    public double PlayerStartBank { get => ReadEngine(e => e.PlayerStartBank); set => WriteEngine(e => { e.PlayerStartBank = value; e.SweepBankOrigin = value; }); }
    public double PlayerMaxBank { get => ReadEngine(e => e.PlayerMaxBank); set => WriteEngine(e => e.PlayerMaxBank = value); }
    public double PlayerBetMulti { get => ReadEngine(e => e.PlayerBetMulti); set => WriteEngine(e => { e.PlayerBetMulti = value; e.SweepMultiOrigin = value; }); }
    public double PlayerStartBankIncrement { get => ReadEngine(e => e.PlayerStartBankIncrement); set => WriteEngine(e => e.PlayerStartBankIncrement = value); }
    public double PlayerBetMultiIncrement { get => ReadEngine(e => e.PlayerBetMultiIncrement); set => WriteEngine(e => e.PlayerBetMultiIncrement = value); }

    public int PlotStartBankDataSetSize { get => ReadEngine(e => e.PlotStartBankDataSetSize); set => WriteEngine(e => e.PlotStartBankDataSetSize = Math.Max(2, value)); }

    // ---- Read-only stats (set by Snapshot) ----

    private int _wins; public int Wins { get => _wins; private set => Set(ref _wins, value); }
    private int _totalRolls; public int TotalRolls { get => _totalRolls; private set => Set(ref _totalRolls, value); }
    private string _winRateText = "0.00%"; public string WinRateText { get => _winRateText; private set => Set(ref _winRateText, value); }
    private string _avgProfitText = ""; public string AvgProfitText { get => _avgProfitText; private set => Set(ref _avgProfitText, value); }
    private string _highestBetText = ""; public string HighestBetText { get => _highestBetText; private set => Set(ref _highestBetText, value); }
    private string _highestPayoutText = ""; public string HighestPayoutText { get => _highestPayoutText; private set => Set(ref _highestPayoutText, value); }

    private string _bankText = ""; public string BankText { get => _bankText; private set => Set(ref _bankText, value); }
    private string _takeHomeText = ""; public string TakeHomeText { get => _takeHomeText; private set => Set(ref _takeHomeText, value); }
    private string _safeBetsText = ""; public string SafeBetsText { get => _safeBetsText; private set => Set(ref _safeBetsText, value); }
    private string _bustOddsText = ""; public string BustOddsText { get => _bustOddsText; private set => Set(ref _bustOddsText, value); }
    private string _betText = ""; public string BetText { get => _betText; private set => Set(ref _betText, value); }
    private string _profitRatioText = ""; public string ProfitRatioText { get => _profitRatioText; private set => Set(ref _profitRatioText, value); }
    private string _investmentText = ""; public string InvestmentText { get => _investmentText; private set => Set(ref _investmentText, value); }

    private int _savedDatasetSize; public int SavedDatasetSize { get => _savedDatasetSize; private set => Set(ref _savedDatasetSize, value); }
    private string _savedPositiveRateText = ""; public string SavedPositiveRateText { get => _savedPositiveRateText; private set => Set(ref _savedPositiveRateText, value); }
    private string _savedAvgRollsText = ""; public string SavedAvgRollsText { get => _savedAvgRollsText; private set => Set(ref _savedAvgRollsText, value); }
    private string _savedAvgNetProfitText = ""; public string SavedAvgNetProfitText { get => _savedAvgNetProfitText; private set => Set(ref _savedAvgNetProfitText, value); }
    private string _savedAvgNetProfitPctText = ""; public string SavedAvgNetProfitPctText { get => _savedAvgNetProfitPctText; private set => Set(ref _savedAvgNetProfitPctText, value); }
    private string _ciReadoutText = "collecting…"; public string CiReadoutText { get => _ciReadoutText; private set => Set(ref _ciReadoutText, value); }

    private string _rollsPerSecondText = "warming up…"; public string RollsPerSecondText { get => _rollsPerSecondText; private set => Set(ref _rollsPerSecondText, value); }
    private string _sweepText = ""; public string SweepText { get => _sweepText; private set => Set(ref _sweepText, value); }
}
