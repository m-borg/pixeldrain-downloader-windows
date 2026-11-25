using System.Globalization;
using System.Text.RegularExpressions;

namespace PixeldrainDownloader.Core.Services;

public sealed record Aria2ProgressSample
{
    public long? DownloadedBytes { get; init; }
    public long? TotalBytes { get; init; }
    public double? Percent { get; init; }
    public int? Connections { get; init; }
    public double? SpeedMBps { get; init; }
    public string? Eta { get; init; }
}

public static class Aria2OutputParser
{
    private static readonly Regex SpeedRegex = new(
        @"DL:([0-9.,]+)(GiB|MiB|KiB|G|M|K|B)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ProgressRegex = new(
        @"([0-9.,]+(?:GiB|MiB|KiB|B))/([0-9.,]+(?:GiB|MiB|KiB|B))\((\d+(?:\.\d+)?)%\)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ConnectionsRegex = new(
        @"CN:(\d+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex EtaRegex = new(
        @"ETA:([0-9a-zA-Z]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ByteSizeRegex = new(
        @"^([0-9.,]+)(GiB|MiB|KiB|B)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static Aria2ProgressSample? ParseLine(string line)
    {
        if (string.IsNullOrEmpty(line))
        {
            return null;
        }

        if (!line.Contains("DL:", StringComparison.Ordinal)
            && !(line.Contains("%)", StringComparison.Ordinal) && line.Contains('/', StringComparison.Ordinal)))
        {
            return null;
        }

        double? speedMBps = null;
        var speedMatch = SpeedRegex.Match(line);
        if (speedMatch.Success)
        {
            var numberText = speedMatch.Groups[1].Value.Replace(',', '.');
            var unit = speedMatch.Groups[2].Value.ToUpperInvariant();
            if (double.TryParse(numberText, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
            {
                speedMBps = unit switch
                {
                    "G" or "GIB" => value * 1024.0,
                    "M" or "MIB" => value,
                    "K" or "KIB" => value / 1024.0,
                    "B" => value / 1_048_576.0,
                    _ => null
                };
            }
        }

        long? downloadedBytes = null;
        long? totalBytes = null;
        double? percent = null;
        var progressMatch = ProgressRegex.Match(line);
        if (progressMatch.Success)
        {
            downloadedBytes = ParseByteSize(progressMatch.Groups[1].Value);
            totalBytes = ParseByteSize(progressMatch.Groups[2].Value);
            if (double.TryParse(progressMatch.Groups[3].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var pct))
            {
                percent = pct;
            }
        }

        int? connections = null;
        var cnMatch = ConnectionsRegex.Match(line);
        if (cnMatch.Success && int.TryParse(cnMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var cn))
        {
            connections = cn;
        }

        string? eta = null;
        var etaMatch = EtaRegex.Match(line);
        if (etaMatch.Success)
        {
            eta = etaMatch.Groups[1].Value;
        }

        return new Aria2ProgressSample
        {
            DownloadedBytes = downloadedBytes,
            TotalBytes = totalBytes,
            Percent = percent,
            Connections = connections,
            SpeedMBps = speedMBps,
            Eta = eta
        };
    }

    public static long? ParseByteSize(string token)
    {
        var match = ByteSizeRegex.Match(token);
        if (!match.Success) return null;

        var numberText = match.Groups[1].Value.Replace(',', '.');
        if (!double.TryParse(numberText, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
        {
            return null;
        }

        return match.Groups[2].Value.ToUpperInvariant() switch
        {
            "GIB" => (long)(value * 1_073_741_824.0),
            "MIB" => (long)(value * 1_048_576.0),
            "KIB" => (long)(value * 1024.0),
            "B" => (long)value,
            _ => null
        };
    }
}
