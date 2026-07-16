using System;
using System.Threading.Tasks;

namespace GamblingSim.Simulation;

/// <summary>One cell's closed-form evaluation: expected net %, the ladder depth K, and
/// whether the renewal argument held exactly (see <see cref="AnalyticModel"/>).</summary>
public readonly record struct ModelResult(double NetPct, int LadderDepth, bool Exact);

/// <summary>
/// Closed-form expected net % for a sweep cell — the math behind the surface.
///
/// With RollOnlySafe and max bank locked to start bank, each episode is a renewal
/// process: after every win the overflow skim pins the bank back to exactly the start
/// bank and the bet resets, so cycles are i.i.d. A cycle either wins at ladder rung i
/// (probability (1-p)^(i-1)·p, profit πᵢ = R·betᵢ − lossesBefore, skimmed to take-home)
/// or busts after K straight losses (probability q = (1-p)^K), where K is the maximum
/// ladder depth the bank affords. The episode is a geometric number of winning cycles
/// followed by one bust:
///
///     E[net] = (1/q) · Σᵢ₌₁..K (1-p)^(i-1)·p·πᵢ  −  L_K
///
/// The waves on the heatmap are the constant-K bands; the cliffs are where K increments.
///
/// EXACT whenever every πᵢ ≥ 0 (true for multi ≥ 2 at payout rate 1): a win must fully
/// restore the bank for the renewal argument. Cells where some πᵢ < 0 are flagged
/// Exact=false — there the bank leaks downward through "winning" cycles and this value
/// is only an upper-bound approximation.
/// </summary>
public static class AnalyticModel
{
    /// <summary>Degenerate-settings guard (multi ≈ 1 ladders); real sweeps have K ≤ ~15.</summary>
    private const int MaxLadderDepth = 2048;

    public static ModelResult Evaluate(double multi, double startBank, double minBet,
        double winOddsPct, double payoutRate, double maxBet = double.PositiveInfinity)
    {
        double p = winOddsPct / 100.0;
        double lossOdds = 1 - p;

        // Walk the all-lose ladder with the SAME float operations as the simulator's
        // episode loop (TurboSweep.RunCell / CasinoEngine.PlayRound), so a cell on a
        // K boundary can never disagree with the sim about its depth by rounding.
        double bank = startBank;
        double bet = minBet;
        bool exact = true;

        double winTermSum = 0;   // Σ (1-p)^(i-1) · p · πᵢ
        double streakOdds = 1;   // (1-p)^(i-1)
        int k = 0;

        // The table-max condition models a real casino refusing the next raise — the
        // episode ends there just like the bank-based RollOnlySafe stop. Uncapped
        // callers (the whole simulated/analytic surface) pass +∞ and are unaffected.
        while (bet * multi < bank && bet * multi <= maxBet)
        {
            bet = Math.Max(minBet, bet * multi);
            if (bet > bank) { bet = bank; exact = false; }   // clamp binds only when multi < 1; renewal breaks
            double lossesBefore = startBank - bank;   // L_{i-1}
            bank -= bet;
            k++;

            double profit = payoutRate * bet - lossesBefore;   // πᵢ
            if (profit < 0) exact = false;
            winTermSum += streakOdds * p * profit;
            streakOdds *= lossOdds;

            if (k >= MaxLadderDepth) { exact = false; break; }
        }

        if (k == 0) return new ModelResult(0, 0, true);   // never bets: matches the sim's 0% cells

        double bustOdds = streakOdds;                     // q = (1-p)^K
        if (bustOdds <= 0)                                // p = 100%: the episode never ends
            return new ModelResult(double.PositiveInfinity, k, false);

        double lossAtBust = startBank - bank;             // L_K
        double expectedNet = winTermSum / bustOdds - lossAtBust;
        return new ModelResult(expectedNet / startBank * 100.0, k, exact);
    }

    /// <summary>The full surface on the canonical grid; instant at any size.</summary>
    public static double[][] Surface(int rows, int cols, double multi0, double multiInc,
        double bank0, double bankInc, double minBet, double winOddsPct, double payoutRate,
        double maxBet = double.PositiveInfinity)
    {
        var z = new double[rows][];
        Parallel.For(0, rows, r =>
        {
            var row = new double[cols];
            double multi = multi0 + r * multiInc;
            for (int c = 0; c < cols; c++)
                row[c] = Evaluate(multi, bank0 + c * bankInc, minBet, winOddsPct, payoutRate, maxBet).NetPct;
            z[r] = row;
        });
        return z;
    }

    /// <summary>Best cell on a grid, straight from the formula (no simulation).</summary>
    public static (double Multi, double Bank, double NetPct) Optimum(int rows, int cols,
        double multi0, double multiInc, double bank0, double bankInc,
        double minBet, double winOddsPct, double payoutRate,
        double maxBet = double.PositiveInfinity)
    {
        var rowBest = new (double Multi, double Bank, double Net)[Math.Max(rows, 1)];
        Parallel.For(0, rows, r =>
        {
            double multi = multi0 + r * multiInc;
            (double Multi, double Bank, double Net) best = (multi, bank0, double.NegativeInfinity);
            for (int c = 0; c < cols; c++)
            {
                double bank = bank0 + c * bankInc;
                var m = Evaluate(multi, bank, minBet, winOddsPct, payoutRate, maxBet);
                if (m.LadderDepth > 0 && m.NetPct > best.Net)
                    best = (multi, bank, m.NetPct);
            }
            rowBest[r] = best;
        });

        var top = (Multi: multi0, Bank: bank0, Net: double.NegativeInfinity);
        for (int r = 0; r < rows; r++)
            if (rowBest[r].Net > top.Net) top = rowBest[r];
        return top;
    }

    /// <summary>
    /// Expected loss per dollar wagered: 1 − p(1+R). Every bet has this edge, so by
    /// linearity E[net] = −edge · E[total wagered] — no strategy on a positive-edge
    /// casino is ever EV-positive; the crests only approach 0 from below.
    /// </summary>
    public static double HouseEdgePerWagered(double winOddsPct, double payoutRate)
        => 1 - (winOddsPct / 100.0) * (1 + payoutRate);
}
