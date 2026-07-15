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

    /// <summary>Raised on the UI thread with the latest chart points (or empty when chart is off).</summary>
    public event Action<RollPoint[]>? ChartSnapshot;

    /// <summary>Raised on the UI thread when the Z matrix changed (new sweep cell, turbo progress, or CSV import).</summary>
    public event Action<double[][], PlotGrid>? PlotSnapshot;

    private PlotGrid EngineGridNoLock() => new(
        _engine.SweepMultiOrigin, _engine.PlayerBetMultiIncrement,
        _engine.SweepBankOrigin, _engine.PlayerStartBankIncrement);

    public ICommand RestartCommand { get; }
    public ICommand ExportCsvCommand { get; }
    public ICommand ImportCsvCommand { get; }
    public ICommand TurboCommand { get; }

    public MainViewModel()
    {
        RestartCommand = new RelayCommand(Restart);
        ExportCsvCommand = new RelayCommand(ExportCsv);
        ImportCsvCommand = new RelayCommand(ImportCsv);
        TurboCommand = new RelayCommand(ToggleTurbo);

        _snapshotTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _snapshotTimer.Tick += (_, _) => Snapshot();
        _snapshotTimer.Start();

        Task.Run(() => SimLoop(_cts.Token));
    }

    // ---- Simulation loop (replaces the web app's setTimeout(runTimer, autoRollRate)) ----

    private void SimLoop(CancellationToken ct)
    {
        var sw = new Stopwatch();
        while (!ct.IsCancellationRequested)
        {
            // While a turbo sweep runs it owns the sweep state; the live table waits.
            if (_livePaused)
            {
                try { Task.Delay(100, ct).Wait(ct); } catch (OperationCanceledException) { break; }
                continue;
            }

            int rollRate, batch;
            lock (_engine.Sync) { rollRate = _engine.RollRate; batch = _engine.RollsPerBatch; }

            // Web semantics: run a batch, then wait 1000/rollRate ms (500ms when rate is 0).
            double delayMs = rollRate > 0 ? 1000.0 / rollRate : 500;

            sw.Restart();
            lock (_engine.Sync)
            {
                for (int i = 0; i < batch; i++) _engine.PlayRound();
            }

            double remaining = delayMs - sw.Elapsed.TotalMilliseconds;
            if (remaining >= 1)
            {
                try { Task.Delay((int)remaining, ct).Wait(ct); } catch (OperationCanceledException) { break; }
            }
            // If we can't keep up with the requested rate, run flat out.
        }
    }

    // ---- UI snapshot ----

    private void Snapshot()
    {
        RollPoint[]? chartPoints = null;
        double[][]? plotZ = null;
        PlotGrid grid;

        lock (_engine.Sync)
        {
            grid = EngineGridNoLock();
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
        }

        if (chartPoints != null) ChartSnapshot?.Invoke(chartPoints);
        if (plotZ != null && PlotEnabled) PlotSnapshot?.Invoke(plotZ, grid);

        PollTurbo();
    }

    private void PollTurbo()
    {
        if (_turbo == null) return;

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
                PlotSnapshot?.Invoke(_turbo.CopyZ(),
                    new PlotGrid(_turbo.Multi0, _turbo.MultiInc, _turbo.Bank0, _turbo.BankInc));
            }
            return;
        }

        // Finished: merge a complete run, discard a cancelled one.
        var turbo = _turbo;
        _turbo = null;
        _livePaused = false;

        if (!turbo.WasCancelled && turbo.CellsDone == turbo.CellsTotal)
        {
            double secs = turbo.Elapsed.Elapsed.TotalSeconds;
            double[][] plotZ;
            PlotGrid grid;
            lock (_engine.Sync)
            {
                _engine.ReplacePlotData(turbo.ToPlotData());
                _engine.PlotDirty = false;
                plotZ = _engine.PlotZData.Select(r => r.ToArray()).ToArray();
                grid = EngineGridNoLock();
            }
            if (PlotEnabled) PlotSnapshot?.Invoke(plotZ, grid);
            TurboStatusText = $"Turbo complete: {turbo.Rows}×{turbo.Cols} cells, "
                + $"{turbo.RollsSoFar:N0} rolls in {secs:F1}s ({FormatRate(turbo.RollsSoFar / Math.Max(secs, 0.001))})";
        }
        else
        {
            TurboStatusText = "Turbo cancelled — partial results discarded";
        }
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
        lock (_engine.Sync) _turbo = new TurboSweep(_engine, TurboRows);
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
        PlotGrid grid;
        lock (_engine.Sync)
        {
            _engine.ResetSweep();
            _engine.PlotDirty = false;
            grid = EngineGridNoLock();
        }
        ChartSnapshot?.Invoke(Array.Empty<RollPoint>());
        PlotSnapshot?.Invoke(Array.Empty<double[]>(), grid);
    }

    private void ExportCsv()
    {
        string csv;
        lock (_engine.Sync) csv = PlotCsv.Export(_engine.PlotZData);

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
        double[][] plotZ;
        PlotGrid grid;
        lock (_engine.Sync)
        {
            _engine.ReplacePlotData(data);
            plotZ = _engine.PlotZData.Select(r => r.ToArray()).ToArray();
            _engine.PlotDirty = false;
            grid = EngineGridNoLock();
        }
        PlotSnapshot?.Invoke(plotZ, grid);
    }

    public void Dispose()
    {
        _snapshotTimer.Stop();
        _cts.Cancel();
    }

    // ---- Settings (two-way bound; proxied to the engine under its lock) ----

    private T ReadEngine<T>(Func<CasinoEngine, T> get) { lock (_engine.Sync) return get(_engine); }
    private void WriteEngine(Action<CasinoEngine> set, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    { lock (_engine.Sync) set(_engine); Raise(name); }

    public int History { get => ReadEngine(e => e.History); set => WriteEngine(e => e.History = Math.Clamp(value, 0, 1000)); }
    public bool ChartEnabled { get => ReadEngine(e => e.ChartEnabled); set => WriteEngine(e => e.ChartEnabled = value); }
    public bool PlotEnabled { get => ReadEngine(e => e.PlotEnabled); set => WriteEngine(e => e.PlotEnabled = value); }

    public int RollRate { get => ReadEngine(e => e.RollRate); set => WriteEngine(e => e.RollRate = Math.Clamp(value, 0, 1000)); }
    public int RollsPerBatch { get => ReadEngine(e => e.RollsPerBatch); set => WriteEngine(e => e.RollsPerBatch = Math.Clamp(value, 1, 1_000_000)); }
    public double MinBankPercent { get => ReadEngine(e => e.MinBankPercent); set => WriteEngine(e => e.MinBankPercent = value); }
    public bool RollOnlySafe { get => ReadEngine(e => e.RollOnlySafe); set => WriteEngine(e => e.RollOnlySafe = value); }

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
    public int PlotPointDataSetSize { get => ReadEngine(e => e.PlotPointDataSetSize); set => WriteEngine(e => e.PlotPointDataSetSize = Math.Max(1, value)); }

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

    private string _rollsPerSecondText = "warming up…"; public string RollsPerSecondText { get => _rollsPerSecondText; private set => Set(ref _rollsPerSecondText, value); }
    private string _sweepText = ""; public string SweepText { get => _sweepText; private set => Set(ref _sweepText, value); }
}
