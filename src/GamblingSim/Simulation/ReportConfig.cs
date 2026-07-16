using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace GamblingSim.Simulation;

/// <summary>One strategy in a report config, with its measured reference values.</summary>
public record ReportStrategy(
    double BetMulti, double StartBank, double WinOdds, double PayoutRate, double MinBet,
    double NetPct, double CiHalfWidth, int Episodes);

/// <summary>A generated report: a set of strategies to replay in the report window.</summary>
public record ReportConfig(string Generated, List<ReportStrategy> Strategies);

public static class ReportIo
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static string ReportsDir
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "GamblingSim", "reports");

    public static ReportConfig FromResults(IEnumerable<CellResult> results, double minBet)
    {
        var strategies = new List<ReportStrategy>();
        foreach (var r in results)
            strategies.Add(new ReportStrategy(
                r.BetMulti, r.StartBank, r.WinOdds, r.PayoutRate, minBet,
                r.NetPct, r.CiHalfWidth, r.Episodes));
        return new ReportConfig(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss"), strategies);
    }

    /// <summary>Write the config into the reports folder; returns the file path.</summary>
    public static string Save(ReportConfig config)
    {
        Directory.CreateDirectory(ReportsDir);
        string path = Path.Combine(ReportsDir,
            "report_" + DateTimeOffset.Now.ToString("yyyyMMdd_HHmmss_fff") + ".json");
        File.WriteAllText(path, JsonSerializer.Serialize(config, Options));
        return path;
    }

    public static ReportConfig Load(string path)
        => JsonSerializer.Deserialize<ReportConfig>(File.ReadAllText(path), Options)
           ?? new ReportConfig("", new List<ReportStrategy>());
}
