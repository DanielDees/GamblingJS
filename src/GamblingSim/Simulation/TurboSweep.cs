using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace GamblingSim.Simulation;

/// <summary>
/// Parallel parameter sweep: every (bet multi x start bank) cell is an independent
/// Monte Carlo experiment, so cells are farmed out to ProcessorCount-1 workers, each
/// with a private RNG and a register-friendly local-variable copy of the round loop.
///
/// Episode semantics mirror CasinoEngine.PlayRound exactly. Each cell runs exactly
/// PlotPointDataSetSize episodes: that is what the live sweep's softlock rule works
/// out to as well — once the dataset reaches that size, the per-roll check fires
/// within the first roll or two of the next episode (whenever the young episode's
/// running win rate exceeds 50 + avg-net-profit-%), so the recorded value is the
/// average over exactly that many episodes.
///
/// The grid is the engine's canonical sweep grid (SweepMultiOrigin/SweepBankOrigin),
/// NOT the live-drifted PlayerBetMulti/PlayerStartBank, so turbo rows and live rows
/// land on the same axes.
/// </summary>
public class TurboSweep
{
    public readonly int Rows;
    public readonly int Cols;
    public readonly Stopwatch Elapsed = Stopwatch.StartNew();

    private readonly double[][] _z;                 // NaN until the cell completes
    private readonly Task[] _workers;
    private readonly CancellationTokenSource _cts = new();

    private int _nextCell = -1;
    private int _cellsDone;
    private long _rolls;

    // Settings captured at start; edits during the run don't affect it.
    private readonly double _payoutRate, _winOdds, _minBet;
    private readonly double _multi0, _multiInc, _bank0, _bankInc;
    private readonly int _episodesPerCell;

    public double Multi0 => _multi0;
    public double MultiInc => _multiInc;
    public double Bank0 => _bank0;
    public double BankInc => _bankInc;

    public TurboSweep(CasinoEngine engine, int rows)
    {
        Rows = Math.Max(1, rows);
        Cols = engine.PlotStartBankDataSetSize;

        _payoutRate = engine.CasinoPayoutRate;
        _winOdds = engine.CasinoWinOdds;
        _minBet = engine.CasinoMinBet;
        _multi0 = engine.SweepMultiOrigin;
        _multiInc = engine.PlayerBetMultiIncrement;
        _bank0 = engine.SweepBankOrigin;
        _bankInc = engine.PlayerStartBankIncrement;
        _episodesPerCell = engine.PlotPointDataSetSize;

        _z = new double[Rows][];
        for (int r = 0; r < Rows; r++)
        {
            _z[r] = new double[Cols];
            Array.Fill(_z[r], double.NaN);
        }

        int workerCount = Math.Max(1, Environment.ProcessorCount - 1); // leave headroom for the UI
        _workers = Enumerable.Range(0, workerCount)
            .Select(_ => Task.Run(WorkerLoop))
            .ToArray();
    }

    public int CellsDone => Volatile.Read(ref _cellsDone);
    public int CellsTotal => Rows * Cols;
    public long RollsSoFar => Interlocked.Read(ref _rolls);
    public bool IsFinished => _workers.All(w => w.IsCompleted);
    public bool WasCancelled => _cts.IsCancellationRequested;

    public void Cancel() => _cts.Cancel();

    /// <summary>Snapshot of the (possibly partial) surface; incomplete cells are NaN.</summary>
    public double[][] CopyZ() => _z.Select(row => (double[])row.Clone()).ToArray();

    /// <summary>Completed result for merging into the engine. Only valid when finished uncancelled.</summary>
    public System.Collections.Generic.List<System.Collections.Generic.List<double>> ToPlotData()
        => _z.Select(row => row.ToList()).ToList();

    private void WorkerLoop()
    {
        int seed;
        lock (_cts) seed = Random.Shared.Next();
        var rng = new Random(seed);
        var ct = _cts.Token;

        while (!ct.IsCancellationRequested)
        {
            int idx = Interlocked.Increment(ref _nextCell);
            if (idx >= Rows * Cols) break;

            int r = idx / Cols;
            int c = idx % Cols;
            double multi = _multi0 + r * _multiInc;
            double bank0 = _bank0 + c * _bankInc;

            long cellRolls = 0;
            double avgPct = RunCell(multi, bank0, rng, ref cellRolls, ct);
            Interlocked.Add(ref _rolls, cellRolls);

            if (double.IsNaN(avgPct)) break; // cancelled mid-cell

            _z[r][c] = avgPct;               // exclusive slot — no lock needed
            Interlocked.Increment(ref _cellsDone);
        }

        if (Volatile.Read(ref _cellsDone) == Rows * Cols) Elapsed.Stop();
    }

    /// <summary>
    /// Run exactly PlotPointDataSetSize episodes at one (multi, bank) coordinate and
    /// return the average net profit as % of the start bank — the same quantity the
    /// live sweep records (see the class remarks on why the counts match).
    /// The sweep locks max bank to start bank, exactly like the live engine's sweep.
    /// </summary>
    private double RunCell(double multi, double startBank, Random rng, ref long rolls, CancellationToken ct)
    {
        double sumNet = 0;

        for (int episode = 0; episode < _episodesPerCell; episode++)
        {
            if (ct.IsCancellationRequested) return double.NaN;

            // One episode == the live engine between softResets.
            double bank = startBank;
            double takeHome = 0;
            double bet = _minBet;   // post-softReset state (current bet = casino min bet)
            int wins = 0;
            int episodeRolls = 0;

            // endRound check, mirroring PlayRound: stop when the next raised bet
            // no longer fits in the bank.
            while (bet * multi < bank)
            {
                bet = Math.Max(_minBet, bet * multi);
                if (bet > bank) bet = bank;
                bank -= bet;
                episodeRolls++;

                if (rng.NextDouble() * 100 < _winOdds)
                {
                    // Win(): payout = bet + bet*rate; overflow above max bank goes to take-home.
                    bank += bet + bet * _payoutRate;
                    double overflow = bank - startBank; // max bank == start bank in the sweep
                    if (overflow > 0) { takeHome += overflow; bank -= overflow; }
                    bet = _minBet;
                    wins++;
                }
                // Lose(): nothing — the refill branch is unreachable (bet is clamped to bank).
            }

            rolls += episodeRolls;
            sumNet += takeHome + bank - startBank;
        }

        return (sumNet / _episodesPerCell) / startBank * 100;
    }
}
