using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace GamblingSim.Simulation;

/// <summary>
/// CSV round-trip for the surface data. Same schema as the web app's exportCSV
/// ("Bet Multi,Start Bank,Average Net Profit" with 1-based grid indices), so files
/// move freely between the JS app and this one.
/// </summary>
public static class PlotCsv
{
    public static string Export(List<List<double>> plotZData)
    {
        var sb = new StringBuilder("Bet Multi,Start Bank,Average Net Profit\n");
        for (int betMulti = 0; betMulti < plotZData.Count; betMulti++)
        {
            for (int startBank = 0; startBank < plotZData[betMulti].Count; startBank++)
            {
                sb.Append(betMulti + 1).Append(',')
                  .Append(startBank + 1).Append(',')
                  .Append(plotZData[betMulti][startBank].ToString("R", CultureInfo.InvariantCulture))
                  .Append('\n');
            }
        }
        return sb.ToString();
    }

    public static List<List<double>> Parse(string content)
    {
        var rows = new List<List<double>>();
        foreach (var line in content.Split('\n'))
        {
            var parts = line.Trim().Split(',');
            if (parts.Length != 3) continue;
            if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int betMulti)) continue; // skips header
            if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int startBank)) continue;
            if (!double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double z)) continue;
            if (betMulti < 1 || startBank < 1) continue;

            while (rows.Count < betMulti) rows.Add(new List<double>());
            var row = rows[betMulti - 1];
            while (row.Count < startBank) row.Add(0);
            row[startBank - 1] = z;
        }
        return rows;
    }
}
