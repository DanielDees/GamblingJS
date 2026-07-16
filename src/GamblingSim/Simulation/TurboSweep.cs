using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace GamblingSim.Simulation;

/// <summary>
/// Parallel parameter sweep over the canonical grid, farmed to ProcessorCount-1 workers.
///
/// ADDITIVE: it continues the current surface rather than recomputing it — the work
/// queue holds only the cells missing from the engine's Z matrix, up to Sweep Rows
/// (or, if the grid is already complete to that depth, another Sweep Rows beyond it).
/// Because the queue is row-major, finished work is always a contiguous prefix, so
/// cancelling keeps all completed progress.
///
/// Each cell runs episodes until the 95% CI half-width of its mean net % reaches the
/// engine's TargetErrorPct — the same stopping rule as the live sweep.
/// </summary>
public class TurboSweep
{
    public readonly int Rows;      // target row count of the surface after this run
    public readonly int Cols;
    public readonly Stopwatch Elapsed = Stopwatch.StartNew();

    /// <summary>Completed cells for the leaderboard, drained by the UI.</summary>
    public readonly ConcurrentQueue<CellResult> Results = new();

    private readonly double[][] _z;        // NaN until computed; prefilled with existing cells
    private readonly int[] _cells;         // row-major indices of the missing cells
    private readonly Task[] _workers;
    private readonly CancellationTokenSource _cts = new();

    private int _nextCell = -1;
    private int _cellsDone;
    private long _rolls;

    // Settings captured at start; edits during the run don't affect it.
    private readonly double _payoutRate, _winOdds, _minBet;
    private readonly double _multi0, _multiInc, _bank0, _bankInc;
    private readonly double _targetErrorPct;

    public double Multi0 => _multi0;
    public double MultiInc => _multiInc;
    public double Bank0 => _bank0;
    public double BankInc => _bankInc;

    public TurboSweep(CasinoEngine engine, int sweepRows)
    {
        sweepRows = Math.Max(1, sweepRows);
        Cols = engine.PlotStartBankDataSetSize;

        _payoutRate = engine.CasinoPayoutRate;
        _winOdds = engine.CasinoWinOdds;
        _minBet = engine.CasinoMinBet;
        _multi0 = engine.SweepMultiOrigin;
        _multiInc = engine.PlayerBetMultiIncrement;
        _bank0 = engine.SweepBankOrigin;
        _bankInc = engine.PlayerStartBankIncrement;
        _targetErrorPct = engine.TargetErrorPct;

        var existing = engine.PlotZData.Where(r => r.Count > 0).ToList();

        // Fill up to Sweep Rows; if the surface is already that deep, extend by another
        // Sweep Rows beyond the current depth (finishing any partial row on the way).
        int targetRows = existing.Count >= sweepRows ? existing.Count + sweepRows : sweepRows;

        Rows = targetRows;
        _cells = FindMissing(existing, targetRows).ToArray();

        _z = new double[Rows][];
        for (int r = 0; r < Rows; r++)
        {
            _z[r] = new double[Cols];
            Array.Fill(_z[r], double.NaN);
            if (r < existing.Count)
                for (int c = 0; c < Math.Min(existing[r].Count, Cols); c++)
                    _z[r][c] = existing[r][c];
        }

        int workerCount = Math.Max(1, Environment.ProcessorCount - 1); // leave headroom for the UI
        _workers = Enumerable.Range(0, workerCount)
            .Select(_ => Task.Run(WorkerLoop))
            .ToArray();
    }

    private List<int> FindMissing(List<List<double>> existing, int targetRows)
    {
        var missing = new List<int>();
        for (int r = 0; r < targetRows; r++)
        {
            int have = r < existing.Count ? Math.Min(existing[r].Count, Cols) : 0;
            for (int c = have; c < Cols; c++) missing.Add(r * Cols + c);
        }
        return missing;
    }

    public int CellsDone => Volatile.Read(ref _cellsDone);
    public int CellsTotal => _cells.Length;
    public long RollsSoFar => Interlocked.Read(ref _rolls);
    public bool IsFinished => _workers.All(w => w.IsCompleted);
    public bool WasCancelled => _cts.IsCancellationRequested;

    public void Cancel() => _cts.Cancel();

    /// <summary>Snapshot of the (possibly partial) surface; incomplete cells are NaN.</summary>
    public double[][] CopyZ() => _z.Select(row => (double[])row.Clone()).ToArray();

    /// <summary>
    /// The surface as engine plot data: the contiguous row-major prefix up to the first
    /// unfinished cell (so a cancelled run merges everything completed so far).
    /// </summary>
    public List<List<double>> ToPlotData()
    {
        var rows = new List<List<double>>();
        foreach (var srcRow in _z)
        {
            var row = new List<double>();
            foreach (var v in srcRow)
            {
                if (double.IsNaN(v)) { if (row.Count > 0) rows.Add(row); return rows; }
                row.Add(v);
            }
            rows.Add(row);
        }
        return rows;
    }

    private void WorkerLoop()
    {
        int seed;
        lock (_cts) seed = Random.Shared.Next();
        var rng = new Random(seed);
        var ct = _cts.Token;

        while (!ct.IsCancellationRequested)
        {
            int i = Interlocked.Increment(ref _nextCell);
            if (i >= _cells.Length) break;

            int idx = _cells[i];
            int r = idx / Cols;
            int c = idx % Cols;
            double multi = _multi0 + r * _multiInc;
            double bank0 = _bank0 + c * _bankInc;

            long cellRolls = 0;
            double avgPct = RunCell(multi, bank0, rng, ref cellRolls, ct, out double ci, out int episodes);
            Interlocked.Add(ref _rolls, cellRolls);

            if (double.IsNaN(avgPct)) break; // cancelled mid-cell

            _z[r][c] = avgPct;               // exclusive slot — no lock needed
            if (cellRolls > 0)               // never-bets cell: not a leaderboard-worthy result
                Results.Enqueue(new CellResult(multi, bank0, _winOdds, _payoutRate, avgPct, ci, episodes));
            Interlocked.Increment(ref _cellsDone);
        }

        if (Volatile.Read(ref _cellsDone) == _cells.Length) Elapsed.Stop();
    }

    /// <summary>
    /// Run episodes at one (multi, bank) coordinate until the 95% CI half-width of the
    /// mean net % reaches the target (same floor/cadence/cap as CasinoEngine.CellComplete).
    /// The sweep locks max bank to start bank, exactly like the live engine's sweep.
    /// </summary>
    private double RunCell(double multi, double startBank, Random rng, ref long rolls,
        CancellationToken ct, out double ci, out int episodes)
    {
        int n = 0;
        double mean = 0, m2 = 0;
        ci = double.PositiveInfinity;

        while (true)
        {
            if (ct.IsCancellationRequested) { episodes = n; return double.NaN; }

            // One episode == the live engine between softResets.
            double bank = startBank;
            double takeHome = 0;
            double bet = _minBet;   // post-softReset state (current bet = casino min bet)

            // endRound check, mirroring PlayRound: stop when the next raised bet
            // no longer fits in the bank.
            while (bet * multi < bank)
            {
                bet = Math.Max(_minBet, bet * multi);
                if (bet > bank) bet = bank;
                bank -= bet;
                rolls++;

                if (rng.NextDouble() * 100 < _winOdds)
                {
                    // Win(): payout = bet + bet*rate; overflow above max bank goes to take-home.
                    bank += bet + bet * _payoutRate;
                    double overflow = bank - startBank; // max bank == start bank in the sweep
                    if (overflow > 0) { takeHome += overflow; bank -= overflow; }
                    bet = _minBet;
                }
                // Lose(): nothing — the refill branch is unreachable (bet is clamped to bank).
            }

            double net = takeHome + bank - startBank;
            n++;
            double delta = net - mean;
            mean += delta / n;
            m2 += delta * (net - mean);

            if (n >= CasinoEngine.CellEpisodeCap
                || (n >= CasinoEngine.CellEpisodeFloor && (n & 63) == 0
                    && (ci = 1.96 * Math.Sqrt(m2 / ((double)n * (n - 1))) / startBank * 100) <= _targetErrorPct))
            {
                episodes = n;
                if (double.IsPositiveInfinity(ci) && n >= 2)
                    ci = 1.96 * Math.Sqrt(m2 / ((double)n * (n - 1))) / startBank * 100;
                return mean / startBank * 100;
            }
        }
    }
}
