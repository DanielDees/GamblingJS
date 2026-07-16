using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Input;
using System.Windows.Threading;
using GamblingSim.Simulation;
using Microsoft.Win32;

namespace GamblingSim.ViewModels;

/// <summary>One selectable strategy line in the report window.</summary>
public record ReportStrategyRow(ReportStrategy Strategy, string Label);

/// <summary>
/// Drives one report window: replays a single strategy from a report config at a
/// watchable pace on its OWN CasinoEngine (SweepEnabled=false, chart on). Everything
/// runs on a DispatcherTimer on the UI thread — at replay speeds there is nothing to
/// parallelize, and each report window is fully independent of the main data engine.
/// </summary>
public class ReportViewModel : ViewModelBase, IDisposable
{
    private readonly CasinoEngine _engine = new() { SweepEnabled = false, ChartEnabled = true };
    private readonly DispatcherTimer _timer;
    private double _rollDebt;

    public event Action<RollPoint[]>? ChartSnapshot;

    public ObservableCollection<ReportStrategyRow> Strategies { get; } = new();
    public ICommand ImportCommand { get; }

    public ReportViewModel(ReportConfig config, string? configPath)
    {
        ImportCommand = new RelayCommand(ImportJson);
        LoadConfig(config, configPath);

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
    }

    private void LoadConfig(ReportConfig config, string? path)
    {
        ConfigPathText = path ?? "(unsaved config)";
        Strategies.Clear();
        foreach (var s in config.Strategies)
            Strategies.Add(new ReportStrategyRow(s,
                $"multi {s.BetMulti:F2} · bank {s.StartBank:F0} · win {s.WinOdds:F1}% · pay {s.PayoutRate:F1}x · {s.NetPct:+0.00;-0.00}%"));
        SelectedStrategy = Strategies.FirstOrDefault();
    }

    private ReportStrategyRow? _selected;
    public ReportStrategyRow? SelectedStrategy
    {
        get => _selected;
        set
        {
            if (!Set(ref _selected, value) || value == null) return;
            var s = value.Strategy;
            _engine.PlayerBetMulti = s.BetMulti;
            _engine.PlayerStartBank = s.StartBank;
            _engine.PlayerMaxBank = s.StartBank;   // the sweep measures with max locked to start
            _engine.CasinoWinOdds = s.WinOdds;
            _engine.CasinoPayoutRate = s.PayoutRate;
            _engine.CasinoMinBet = s.MinBet;
            _engine.HardReset();
            ExpectedText = $"{s.NetPct:+0.00;-0.00}% ±{s.CiHalfWidth:F2} @ {s.Episodes:N0} eps";
            ChartSnapshot?.Invoke(Array.Empty<RollPoint>());
        }
    }

    private void Tick()
    {
        if (SelectedStrategy == null) return;

        // Pace: RollsPerSecond spread across ticks, carrying fractional rolls forward.
        _rollDebt += RollsPerSecond * _timer.Interval.TotalSeconds;
        int n = (int)_rollDebt;
        _rollDebt -= n;
        for (int i = 0; i < n; i++) _engine.PlayRound();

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

        ObservedText = _engine.CellEpisodes < 2
            ? "collecting…"
            : $"{_engine.SavedAverageNetProfitPercent:+0.00;-0.00}% "
              + $"±{(double.IsFinite(_engine.CurrentCiHalfWidth) ? _engine.CurrentCiHalfWidth : 99):0.00} "
              + $"@ {_engine.CellEpisodes:N0} eps";

        ChartSnapshot?.Invoke(_engine.ChartPoints.ToArray());
    }

    private void ImportJson()
    {
        var dialog = new OpenFileDialog
        {
            Filter = "Report configs (*.json)|*.json",
            InitialDirectory = System.IO.Directory.Exists(ReportIo.ReportsDir) ? ReportIo.ReportsDir : ""
        };
        if (dialog.ShowDialog() != true) return;
        LoadConfig(ReportIo.Load(dialog.FileName), dialog.FileName);
    }

    public void Dispose() => _timer.Stop();

    // ---- Settings ----

    private double _rollsPerSecond = 240;
    public double RollsPerSecond { get => _rollsPerSecond; set => Set(ref _rollsPerSecond, Math.Clamp(value, 1, 100000)); }

    public int History { get => _engine.History; set { _engine.History = Math.Clamp(value, 10, 5000); Raise(); } }

    // ---- Display ----

    private string _configPathText = ""; public string ConfigPathText { get => _configPathText; private set => Set(ref _configPathText, value); }
    private string _expectedText = "—"; public string ExpectedText { get => _expectedText; private set => Set(ref _expectedText, value); }
    private string _observedText = "collecting…"; public string ObservedText { get => _observedText; private set => Set(ref _observedText, value); }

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
}
