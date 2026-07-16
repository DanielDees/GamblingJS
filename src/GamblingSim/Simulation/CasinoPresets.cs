namespace GamblingSim.Simulation;

/// <summary>
/// A real-world table configuration the Settings card's Presets dropdown can apply:
/// casino rules (odds/payout/min/table max) plus a bank scale that keeps the default
/// 75-column sweep on the same bank/min-bet ratio as the classic defaults (10–380×),
/// just at real dollar values. The table max is informational — the simulation never
/// caps bets; it only drives the "casino best on grid" readout.
/// </summary>
public readonly record struct CasinoPreset(string Name, string Blurb,
    double WinOddsPct, double PayoutRate, double MinBet, double TableMaxBet,
    double StartBank, double BankIncrement)
{
    // The ComboBox's selection box (and UIA) render the item via ToString; the record's
    // default synthesized form would leak the whole parameter list into the UI.
    public override string ToString() => Name;
}

public static class CasinoPresets
{
    public static readonly CasinoPreset[] All =
    {
        new("European roulette — red/black",
            "Even-money outside bet on a single-zero wheel: 18/37 = 48.649% @ 1x (house edge 2.70%). " +
            "Typical $10 outside minimum, $1,000 outside maximum.",
            100.0 * 18 / 37, 1, 10, 1000, 100, 50),

        new("American roulette — red/black",
            "Even-money outside bet on a double-zero wheel: 18/38 = 47.368% @ 1x (house edge 5.26%). " +
            "Typical $10 outside minimum, $1,000 outside maximum.",
            100.0 * 18 / 38, 1, 10, 1000, 100, 50),
    };
}
