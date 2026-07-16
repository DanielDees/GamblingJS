using System;
using System.Collections.Generic;
using System.Linq;

namespace GamblingSim.Simulation;

/// <summary>One roll's outcome, feeding the 2D history chart (mirrors the Chart.js point stream).</summary>
public readonly record struct RollPoint(string Label, bool IsWin, double Bank, double TakeHome, double NetProfit);

/// <summary>
/// Direct port of the web app's game.js Vue instance: a Martingale-style betting
/// simulator that sweeps (bet multiplier x start bank) and records average net
/// profit percent into a Z matrix for the 3D surface plot.
///
/// Not thread-safe by itself — callers synchronize via <see cref="Sync"/>.
/// The simulation loop and the UI snapshot timer both lock on it.
/// </summary>
public class CasinoEngine
{
    public readonly object Sync = new();

    // ---- Settings (mirror game.js data) ----
    public int History = 80;
    public bool ChartEnabled = false;
    public bool PlotEnabled = true;
    public bool RollOnlySafe = true;

    /// <summary>
    /// True for the main data-generation engine: completed cells are recorded into the
    /// Z matrix and the sweep advances. False for a report engine replaying one fixed
    /// strategy — episode stats just accumulate (and converge) forever.
    /// </summary>
    public bool SweepEnabled = true;

    public double CasinoPayoutRate = 1;
    public double CasinoWinOdds = 48.6;
    public double CasinoMinBet = 1;
    public double CasinoMaxBet = 25000;   // informational: never caps sim bets, only the "casino best on grid" readout

    public double PlayerStartBank = 10;
    public double PlayerMaxBank = 10;
    public double PlayerStartBankIncrement = 5;
    public double PlayerBetMultiIncrement = 0.01;
    public double PlayerBetMulti = 2.70;

    // The canonical sweep grid: the Z matrix cell (row, col) always means
    // (SweepMultiOrigin + row*multiInc, SweepBankOrigin + col*bankInc). The sweep drifts
    // PlayerBetMulti/PlayerStartBank as it advances; the origins only move when the USER
    // sets them, so live rows, turbo rows, imports, and hover labels all agree on axes.
    public double SweepMultiOrigin = 2.70;
    public double SweepBankOrigin = 10;

    public int PlotStartBankDataSetSize = 75;

    /// <summary>
    /// Target precision of each plot point: episodes run until the 95% confidence
    /// half-width of the cell's mean net % is at or below this (in % of start bank).
    /// Replaces the web app's fixed episodes-per-cell count.
    /// </summary>
    public double TargetErrorPct = 0.3;

    /// <summary>Don't trust the variance estimate before this many episodes (heavy-tailed outcomes).</summary>
    public const int CellEpisodeFloor = 256;

    /// <summary>Runaway guard: a cell is recorded at this many episodes even if the CI never tightens.</summary>
    public const int CellEpisodeCap = 5_000_000;

    // ---- Live state ----
    public double PlayerBank = 10;
    public double PlayerTakeHome = 0;
    public double PlayerCurrentBet = 0;
    public double PlayerHighestBet = 0;
    public double PlayerHighestPayout = 0;
    public double PlayerInvestment = 0;
    public int Wins = 0;
    public int TotalRolls = 0;

    /// <summary>Never reset — used for the rolls/sec throughput display.</summary>
    public long LifetimeRolls = 0;

    // Running stats over the current cell's completed episodes (Welford), replacing the
    // web app's ever-growing savedRolls/savedNetProfit arrays.
    public int CellEpisodes;
    public double CellNetMean;       // mean per-episode net profit, in $
    public double CellNetM2;         // Welford sum of squared deviations
    public long CellRollsSum;
    public int CellPositiveCount;

    /// <summary>Completed cells not yet consumed by the UI (leaderboard feed). Guarded by <see cref="Sync"/>.</summary>
    public readonly List<CellResult> PendingResults = new();

    /// <summary>Z data for the surface: rows = bet-multi steps, cols = start-bank steps.</summary>
    public readonly List<List<double>> PlotZData = new() { new List<double>() };

    /// <summary>Recent rolls for the 2D chart, capped at <see cref="History"/>.</summary>
    public readonly Queue<RollPoint> ChartPoints = new();

    /// <summary>Set when SaveDataPoint added to the Z matrix; UI clears it after redrawing the surface.</summary>
    public bool PlotDirty = false;

    private readonly Random _rng = new();

    // ---- Computed (mirror game.js computed) ----

    public int SafeBetCount
    {
        get
        {
            int max = 0;
            // Same termination as JS: with CurrentBet == 0 the product stays 0 until
            // pow() overflows to Infinity and 0*Infinity becomes NaN. Cap defensively.
            while (max < 2000 && PlayerCurrentBet * Math.Pow(PlayerBetMulti, max + 1) < PlayerBank) { max++; }
            return max;
        }
    }

    public string SafeBetOdds
    {
        get
        {
            double odds = Math.Pow(1 - (CasinoWinOdds / 100), SafeBetCount) * 100;
            return "~1/" + (100 / odds).ToString("F0") + " (" + odds.ToString("F4") + "%)";
        }
    }

    public double BetProfitabilityRatio
    {
        get
        {
            double investment = CasinoMinBet;
            double maxWinnings = CasinoMinBet * (CasinoPayoutRate + 1);
            for (int i = 1; i < 10; i++)
            {
                investment += Math.Pow(PlayerBetMulti, i);
                maxWinnings = Math.Pow(PlayerBetMulti, i) * (CasinoPayoutRate + 1);
            }
            return maxWinnings / investment;
        }
    }

    public double Payout => PlayerCurrentBet + (PlayerCurrentBet * CasinoPayoutRate);

    public string AvgProfit => Wins == 0
        ? "No wins yet"
        : ((PlayerBank + PlayerTakeHome - PlayerStartBank) / Wins).ToString("F2");

    public double WinRate => TotalRolls == 0 ? 0 : (double)Wins / TotalRolls * 100;

    public double SavedAverageRolls => CellEpisodes == 0 ? 0 : (double)CellRollsSum / CellEpisodes;

    public double SavedAverageNetProfit => CellEpisodes == 0 ? 0 : CellNetMean;

    public double SavedAverageNetProfitPercent => SavedAverageNetProfit / PlayerStartBank * 100;

    public int SavedDatasetSize => CellEpisodes;

    public double SavedDataPositiveRate => CellEpisodes == 0 ? 0 : (double)CellPositiveCount / CellEpisodes;

    /// <summary>95% CI half-width of the cell's mean net profit, in % of start bank.</summary>
    public double CurrentCiHalfWidth => CellEpisodes < 2
        ? double.PositiveInfinity
        : 1.96 * Math.Sqrt(CellNetM2 / ((double)CellEpisodes * (CellEpisodes - 1))) / PlayerStartBank * 100;

    // ---- Round logic (mirror game.js methods) ----

    private void Bet()
    {
        PlayerCurrentBet = Math.Max(CasinoMinBet, PlayerCurrentBet * PlayerBetMulti);
        PlayerCurrentBet = Math.Min(PlayerCurrentBet, PlayerBank);

        PlayerBank -= PlayerCurrentBet;
        PlayerInvestment += PlayerCurrentBet;

        PlayerHighestBet = Math.Max(PlayerCurrentBet, PlayerHighestBet);
    }

    private void Win()
    {
        PlayerBank += Payout;
        PlayerHighestPayout = Math.Max(Payout, PlayerHighestPayout);

        double overflow = Math.Max(PlayerBank - PlayerMaxBank, 0);
        PlayerTakeHome += overflow;
        PlayerBank -= overflow;

        PlayerCurrentBet = CasinoMinBet;
        PlayerInvestment = 0;

        Wins++;
    }

    private void Lose()
    {
        // The web app guards `this.bank < 0` (an always-undefined property); the intended
        // check is the player bank. Either way it is unreachable: Bet() clamps the bet to
        // the bank, so the bank never goes negative. Kept for 1:1 fidelity with intent.
        if (PlayerBank < 0)
        {
            double refill = PlayerStartBank - PlayerBank;
            PlayerBank += refill;
            PlayerTakeHome -= refill;
            PlayerCurrentBet = CasinoMinBet;
        }
    }

    private bool Roll()
    {
        TotalRolls++;
        LifetimeRolls++;

        bool won = _rng.NextDouble() * 100 < CasinoWinOdds;
        if (won) Win(); else Lose();
        return won;
    }

    public void PlayRound()
    {
        // Equivalent to `SafeBetCount < 1` (the count is >= 1 iff one more doubled bet still
        // fits in the bank) without the while/Math.Pow loop — this runs per round, and the
        // full count is only needed for the 30Hz Player-tab display.
        bool endRound = RollOnlySafe && !(PlayerCurrentBet * PlayerBetMulti < PlayerBank);

        if (!endRound)
        {
            Bet();
            double bet = PlayerCurrentBet;
            bool won = Roll();

            if (ChartEnabled)
            {
                string label = (won ? "Win Bet: " : "Lose Bet: ") + bet.ToString("F0");
                ChartPoints.Enqueue(new RollPoint(label, won, PlayerBank, PlayerTakeHome,
                    PlayerBank + PlayerTakeHome - PlayerStartBank));
                while (ChartPoints.Count > History) ChartPoints.Dequeue();
            }
        }
        else
        {
            // Episode over: fold its net into the cell's running mean/variance (Welford).
            double net = PlayerTakeHome + PlayerBank - PlayerStartBank;
            CellEpisodes++;
            double delta = net - CellNetMean;
            CellNetMean += delta / CellEpisodes;
            CellNetM2 += delta * (net - CellNetMean);
            CellRollsSum += TotalRolls;
            if (net >= 0) CellPositiveCount++;
            SoftReset();

            if (SweepEnabled && CellComplete())
            {
                SaveDataPoint();
                HardReset();
            }
        }
    }

    /// <summary>
    /// Error-bar stopping rule: the cell is done when its mean is pinned down to
    /// ±TargetErrorPct at 95% confidence (checked every 64 episodes past the floor),
    /// or the episode cap is hit.
    /// </summary>
    private bool CellComplete()
    {
        if (CellEpisodes >= CellEpisodeCap) return true;
        if (CellEpisodes < CellEpisodeFloor || (CellEpisodes & 63) != 0) return false;
        return CurrentCiHalfWidth <= TargetErrorPct;
    }

    /// <summary>
    /// Record the finished cell's avg net profit % into the Z matrix and advance the sweep:
    /// next start bank along the row; on a full row, new bet-multi row and reset the bank.
    /// </summary>
    private void SaveDataPoint()
    {
        int y = PlotZData.Count - 1;
        PlotZData[y].Add(SavedAverageNetProfitPercent);

        // Record the strategy for the leaderboard before the sweep advances the params —
        // unless the cell never placed a bet (high multi vs. small bank ends every episode
        // on the spot); its 0.00% is a non-result that would flood the board.
        if (CellRollsSum > 0)
            PendingResults.Add(new CellResult(
                PlayerBetMulti, PlayerStartBank, CasinoWinOdds, CasinoPayoutRate,
                SavedAverageNetProfitPercent, CurrentCiHalfWidth, CellEpisodes));

        PlayerStartBank += PlayerStartBankIncrement;
        PlayerMaxBank += PlayerStartBankIncrement;

        if (PlotZData[y].Count >= PlotStartBankDataSetSize)
        {
            PlotZData.Add(new List<double>());
            PlayerBetMulti += PlayerBetMultiIncrement;
            // The web app reset to the bare increment here, which made every row after the
            // first sample a shifted bank range. Rows must stay on the canonical grid.
            PlayerStartBank = SweepBankOrigin;
            PlayerMaxBank = SweepBankOrigin;
        }

        PlotDirty = true;
    }

    public void SoftReset()
    {
        PlayerCurrentBet = CasinoMinBet;
        PlayerTakeHome = 0;
        PlayerBank = PlayerStartBank;
        Wins = 0;
        TotalRolls = 0;
        PlayerHighestBet = 0;
        PlayerInvestment = 0;
        // The web app's softReset always clears the chart (it shows the current episode only)
        // but retains the plot data. Same here.
        ChartPoints.Clear();
    }

    /// <summary>Soft reset + clear the cell's episode statistics. The Z matrix survives.</summary>
    public void HardReset()
    {
        SoftReset();
        CellEpisodes = 0;
        CellNetMean = 0;
        CellNetM2 = 0;
        CellRollsSum = 0;
        CellPositiveCount = 0;
    }

    public void ClearChart() => ChartPoints.Clear();

    /// <summary>
    /// Replace the Z matrix (CSV import or a completed turbo run) and re-seat the sweep on
    /// the next fresh row of the canonical grid, so live collection continues seamlessly.
    /// </summary>
    public void ReplacePlotData(List<List<double>> data)
    {
        PlotZData.Clear();
        PlotZData.AddRange(data.Where(r => r.Count > 0));
        int rows = PlotZData.Count;
        PlotZData.Add(new List<double>()); // the row the live sweep fills next

        PlayerBetMulti = SweepMultiOrigin + rows * PlayerBetMultiIncrement;
        PlayerStartBank = SweepBankOrigin;
        PlayerMaxBank = SweepBankOrigin;

        HardReset();
        PlotDirty = true;
    }

    /// <summary>Full restart: sweep back to the grid origin, surface and datasets cleared.</summary>
    public void ResetSweep()
    {
        PlayerBetMulti = SweepMultiOrigin;
        PlayerStartBank = SweepBankOrigin;
        PlayerMaxBank = SweepBankOrigin;
        PlotZData.Clear();
        PlotZData.Add(new List<double>());
        HardReset();
        PlotDirty = true;
    }
}
