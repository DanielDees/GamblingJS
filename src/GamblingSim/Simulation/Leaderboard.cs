using System;
using System.Collections.Generic;
using System.Linq;

namespace GamblingSim.Simulation;

/// <summary>One completed plot cell: a strategy and its measured average net profit.</summary>
public readonly record struct CellResult(
    double BetMulti, double StartBank, double WinOdds, double PayoutRate,
    double NetPct, double CiHalfWidth, int Episodes);

/// <summary>
/// Session-only ranking of the best strategies measured so far. One entry per unique
/// (bet multi, start bank, win odds, payout) — a re-measurement replaces the old value
/// (keep-latest: with error-bar-driven accuracy the newest measurement is the most
/// trustworthy, and keeping the max would systematically favor lucky runs).
/// </summary>
public class Leaderboard
{
    private readonly Dictionary<(double, double, double, double), CellResult> _byMethod = new();

    public int Capacity = 10;

    /// <summary>Bumped on every report; the UI rebuilds its rows when this changes.</summary>
    public int Version { get; private set; }

    public void Report(CellResult r)
    {
        var key = (Math.Round(r.BetMulti, 3), Math.Round(r.StartBank, 2),
                   Math.Round(r.WinOdds, 2), Math.Round(r.PayoutRate, 2));
        _byMethod[key] = r;
        Version++;
    }

    public List<CellResult> Top()
        => _byMethod.Values.OrderByDescending(r => r.NetPct).Take(Math.Max(1, Capacity)).ToList();

    public void Clear()
    {
        _byMethod.Clear();
        Version++;
    }
}
