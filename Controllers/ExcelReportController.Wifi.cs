using System.Globalization;
using System.IO.Compression;
using CsvHelper;
using CsvHelper.Configuration;
using SignalTracker.Models;
using SignalTracker.Services;

namespace SignalTracker.Controllers;

public partial class ExcelReportController
{
    private static readonly string[] WifiImageHeaders =
        { "BAND", "WIFI_RSSI", "LINK_SPEED", "CHANNEL", "DL_THPT", "UL_THPT" };

    private static string[] GetPlotHeaders(List<WalkTestLogRow> rows) =>
        rows.Any(r => r.IsWifi)
            ? rows.Any(r => !r.IsWifi) ? ImageHeaders.Union(WifiImageHeaders).ToArray() : WifiImageHeaders
            : ImageHeaders;

    private static ZipArchiveEntry? FindWifiPlot(ZipArchive archive)
    {
        var entry = archive.Entries.FirstOrDefault(e => WifiPlotCsv.IsFile(e.FullName));
        if (entry != null) return entry;
        // Some exporters use the cellular plot filename for either capture type.
        entry = archive.Entries.FirstOrDefault(e => e.Name.Equals("image_plot.csv", StringComparison.OrdinalIgnoreCase));
        if (entry == null) return null;
        using var reader = new StreamReader(entry.Open());
        var headers = ParseCsvLine(reader.ReadLine() ?? "");
        return headers.Any(h => h.Trim().Equals("WiFi RSSI", StringComparison.OrdinalIgnoreCase)) ? entry : null;
    }

    private static bool IsWifiCapture(ZipArchive archive)
    {
        var entry = archive.Entries.FirstOrDefault(e => e.Name.Equals("session_params.txt", StringComparison.OrdinalIgnoreCase));
        if (entry == null) return false;
        using var reader = new StreamReader(entry.Open());
        while (reader.ReadLine() is string line)
        {
            var pair = line.Split('=', 2);
            if (pair.Length == 2 && pair[0].Trim().Equals("capture_type", StringComparison.OrdinalIgnoreCase))
                return pair[1].Trim().Equals("WIFI", StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    private static string WifiBandName(string? band) =>
        string.IsNullOrWhiteSpace(band) || band == "@" ? "Wi-Fi (Unknown Band)" : band.Trim();

    private static bool HasUsableWifiBand(WalkTestLogRow row)
    {
        if (!row.IsWifi) return true;
        var band = row.Band?.Trim();
        return !string.IsNullOrEmpty(band) && band != "@"
            && !band.Equals("Unknown", StringComparison.OrdinalIgnoreCase)
            && !band.Equals("Unknown Band", StringComparison.OrdinalIgnoreCase)
            && !band.Equals("Wi-Fi (Unknown Band)", StringComparison.OrdinalIgnoreCase);
    }

    private static List<WalkTestLogRow> ExtractWifiRows(ZipArchive archive, ZipArchiveEntry entry, long sessionId)
    {
        var rows = new List<WalkTestLogRow>();
        var thresholds = ExtractThresholdConfigFromZip(archive);
        using var reader = new StreamReader(entry.Open());
        using var csv = new CsvReader(reader, new CsvConfiguration(CultureInfo.InvariantCulture)
        {
            HeaderValidated = null, MissingFieldFound = null, BadDataFound = null,
            TrimOptions = TrimOptions.Trim, IgnoreBlankLines = true
        });
        if (!csv.Read() || !csv.ReadHeader()) return rows;
        var headers = (csv.HeaderRecord ?? Array.Empty<string>()).Select((h, i) => (h: h.Trim().Trim('\uFEFF'), i))
            .GroupBy(x => x.h, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().i, StringComparer.OrdinalIgnoreCase);
        string? Raw(string name) => headers.TryGetValue(name, out var i) ? csv.GetField(i)?.Trim() : null;
        string? Value(string name)
        {
            var raw = Raw(name);
            return string.IsNullOrWhiteSpace(raw) || raw == "@" ? null : raw.Split('@')[0].Trim();
        }
        while (csv.Read())
        {
            var rawTime = Raw("timestamp");
            if (!DateTime.TryParse(rawTime, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var time)) continue;
            var colors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (column, metric) in new[] { ("Band", "BAND"), ("WiFi RSSI", "WIFI_RSSI"),
                         ("Link Speed", "LINK_SPEED"), ("Channel", "CHANNEL"), ("DL THPT", "DL_THPT"), ("UL THPT", "UL_THPT") })
            {
                var raw = Raw(column);
                if (raw?.Split('@') is { Length: > 1 } parts && !string.IsNullOrWhiteSpace(parts[1]))
                    colors[metric] = NormalizeColorHex(parts[1]);
            }
            var band = Value("Band");
            rows.Add(new WalkTestLogRow
            {
                Id = rows.Count + 1, SessionId = checked((int)sessionId), Timestamp = time,
                IsWifi = true, Network = "WiFi", IndoorOutdoor = "Indoor", Primary = "Yes",
                X = ParseFloatSafe(Value("x")), Y = ParseFloatSafe(Value("y")),
                Lat = ParseFloatSafe(Value("lat")), Lon = ParseFloatSafe(Value("lon")),
                Band = band, BandSheetName = WifiBandName(band),
                WifiRssi = ParseFloatSafe(Value("WiFi RSSI")), WifiLinkSpeed = ParseFloatSafe(Value("Link Speed")),
                WifiChannel = Value("Channel"), WifiSsid = Value("ssid"), WifiBssid = Value("bssid"),
                Provider = Value("ssid"), DlTpt = Value("DL THPT"), UlTpt = Value("UL THPT"),
                MetricColors = colors.Count == 0 ? null : colors, WifiThresholds = thresholds
            });
        }
        return rows;
    }

    private static void PopulateWifiReportFields(WalkTestLogRow row)
    {
        var network = (row.Network ?? "").Replace("-", "").Replace(" ", "");
        if (!network.Equals("WIFI", StringComparison.OrdinalIgnoreCase)) return;
        var wifi = new WifiNetworkLogFields();
        WifiScanInfoParser.Apply(wifi, row.WifiPrimaryCellInfo);
        row.IsWifi = true;
        row.WifiRssi = wifi.wifi_rssi_dbm ?? row.WifiRssi;
        row.WifiLinkSpeed = wifi.wifi_link_speed_mbps;
        row.WifiChannel = wifi.wifi_channel?.ToString(CultureInfo.InvariantCulture) ?? row.WifiChannel;
        row.WifiSsid = wifi.wifi_ssid;
        row.WifiBssid = wifi.wifi_bssid;
        row.Band = wifi.wifi_band ?? row.Band;
        row.BandSheetName = WifiBandName(row.Band);
        row.X = (float?)wifi.wifi_plot_x;
        row.Y = (float?)wifi.wifi_plot_y;
    }

    private static List<WalkTestLogRow> SelectReportCaptureRows(List<WalkTestLogRow> rows)
    {
        // Match ZIP detection for saved sessions: Wi-Fi plot readings take precedence
        // over the companion cellular diagnostics, without affecting other sessions.
        var wifiSessions = rows.Where(r => r.IsWifi).Select(r => r.SessionId).ToHashSet();
        return rows.Where(r => HasUsableWifiBand(r) && (r.IsWifi || !wifiSessions.Contains(r.SessionId))).ToList();
    }

    private static List<LegendStatRow> CalculateWifiLegendStatistics(
        List<WalkTestLogRow> rows, string header, ReportThresholdConfig thresholds, bool filterByImageName)
    {
        var target = filterByImageName ? rows.Where(r => RowHasImageName(r)).ToList() : rows;
        if (target.Count == 0) target = rows;
        var ranges = header switch
        {
            "BAND" => thresholds.WifiBand, "WIFI_RSSI" => thresholds.WifiRssi,
            "LINK_SPEED" => thresholds.WifiLinkSpeed, "CHANNEL" => thresholds.WifiChannel,
            _ => thresholds.GetRangesForHeader(header)
        };
        var result = ranges.Select(r => new LegendStatRow { Range = r }).ToList();
        var extras = new Dictionary<(string Value, string Color), LegendStatRow>();
        foreach (var row in target)
        {
            var raw = header switch
            {
                "BAND" => row.Band, "WIFI_RSSI" => row.WifiRssi?.ToString(CultureInfo.InvariantCulture),
                "LINK_SPEED" => row.WifiLinkSpeed?.ToString(CultureInfo.InvariantCulture), "CHANNEL" => row.WifiChannel,
                "DL_THPT" => row.DlTpt, "UL_THPT" => row.UlTpt, _ => null
            };
            var numeric = header == "BAND" ? null : ParseDoubleSafe(raw);
            LegendStatRow? match = null;
            if (header == "BAND")
                match = result.FirstOrDefault(r =>
                    (r.Range.Label?.Equals(raw, StringComparison.OrdinalIgnoreCase) ?? false) ||
                    (r.Range.ValueMatch?.Equals(raw?.Replace(" GHz", "", StringComparison.OrdinalIgnoreCase), StringComparison.OrdinalIgnoreCase) ?? false) ||
                    (r.Range.ValueMatch == "2" && raw?.Equals("2.4 GHz", StringComparison.OrdinalIgnoreCase) == true));
            else if (numeric.HasValue)
                match = result.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r.Range.ValueMatch)
                    ? ParseDoubleSafe(r.Range.ValueMatch) == numeric : r.Range.Contains(numeric.Value)) ??
                    result.FirstOrDefault(r => string.IsNullOrWhiteSpace(r.Range.ValueMatch) && r.Range.ContainsInclusive(numeric.Value));
            if (match != null) { match.Count++; continue; }
            var missing = string.IsNullOrWhiteSpace(raw);
            var color = missing ? "#000000" : GetHexColorFromRows(new List<WalkTestLogRow> { row }, header) ?? "#888888";
            var display = missing ? "No Data" : ranges.Count == 0 ? raw! : $"Out of Range: {raw}";
            var key = (display, color);
            if (!extras.TryGetValue(key, out var extra))
            {
                extra = new LegendStatRow { Range = new ThresholdRange(display, numeric ?? 0, numeric ?? 0, color)
                    { ValueMatch = display, Label = display } };
                extras[key] = extra;
                result.Add(extra);
            }
            extra.Count++;
        }
        foreach (var item in result) item.Percentage = target.Count == 0 ? 0 : item.Count * 100.0 / target.Count;
        return result;
    }
}
