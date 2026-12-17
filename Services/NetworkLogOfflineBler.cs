using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using SignalTracker.Models;

namespace SignalTracker.Services;

public sealed class NetworkLogOfflineBler
{
    public const string Metric = "nr_ul_bler";
    private readonly Dictionary<SampleKey, double?> _samples = new();

    private readonly record struct SampleKey(DateTime Timestamp, float Lat, float Lon, string Pci, string Channel);

    public static bool IsPayloadFile(string name) =>
        name.StartsWith("NetworkLogOfflinePayload_", StringComparison.OrdinalIgnoreCase)
        && name.EndsWith(".ndjson", StringComparison.OrdinalIgnoreCase);

    public void Read(TextReader reader, CancellationToken cancellationToken = default)
    {
        while (reader.ReadLine() is { } line)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var record = JsonDocument.Parse(line);
                var row = record.RootElement;
                if (!DateTime.TryParse(Field(row, "timestamp"), CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var time)
                    || !float.TryParse(Field(row, "lat"), NumberStyles.Float, CultureInfo.InvariantCulture, out var lat)
                    || !float.TryParse(Field(row, "lon"), NumberStyles.Float, CultureInfo.InvariantCulture, out var lon)
                    || !row.TryGetProperty("extra_json", out var embedded))
                    continue;

                using var decoded = embedded.ValueKind == JsonValueKind.String
                    ? JsonDocument.Parse(embedded.GetString() ?? "") : null;
                var value = ReadMetric(decoded?.RootElement ?? embedded);
                if (!value.HasValue) continue;
                var key = new SampleKey(time, lat, lon, Field(row, "pci"), Field(row, "earfcn"));
                if (!_samples.TryAdd(key, value) && _samples[key] != value)
                    _samples[key] = null;
            }
            catch (JsonException)
            {
                // A malformed offline record does not invalidate the CSV or the remaining payload.
            }
        }
    }

    public double? Find(tbl_network_log row)
    {
        if (string.Equals(row.primary?.Trim(), "No", StringComparison.OrdinalIgnoreCase)
            || row.timestamp is not { } time || row.lat is not { } lat || row.lon is not { } lon)
            return null;
        return _samples.GetValueOrDefault(new SampleKey(time, lat, lon, row.pci?.Trim() ?? "", row.earfcn?.Trim() ?? ""));
    }

    public static double? ReadMetric(JsonElement root) =>
        double.TryParse(Field(root, Metric), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
        && value is >= 0 and <= 100 ? value : null;

    internal static double? ReadStoredMetric(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            return ReadMetric(doc.RootElement);
        }
        catch (JsonException) { return null; }
    }

    private static string Field(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value)
            ? value.ToString().Trim() : "";

    public static bool TryAddMetric(tbl_network_log row, double value)
    {
        try
        {
            var data = string.IsNullOrWhiteSpace(row.extra_json)
                ? new JsonObject() : JsonNode.Parse(row.extra_json) as JsonObject;
            if (data == null || data[Metric] is not null) return false;
            data[Metric] = value;
            row.extra_json = data.ToJsonString();
            return true;
        }
        catch (JsonException)
        {
            // Preserve historical data when its extra JSON cannot be parsed.
            return false;
        }
    }
}
