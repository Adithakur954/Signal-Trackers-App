using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using SignalTracker.Models;

namespace SignalTracker.Services;

public sealed class NetworkLogOfflineRadioMetrics
{
    private const string BlerKey = "nr_ul_bler";
    private const string RetransmissionKey = "ul_retx";
    private readonly Dictionary<SampleKey, Readings> _samples = new();

    private readonly record struct SampleKey(DateTime Timestamp, float Lat, float Lon, string Pci, string Channel);

    internal readonly record struct Readings(double? Bler, double? Retransmission)
    {
        public bool HasValues => Bler.HasValue || Retransmission.HasValue;
    }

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
                var metrics = decoded?.RootElement ?? embedded;
                var value = new Readings(ReadPercent(metrics, BlerKey), ReadPercent(metrics, RetransmissionKey));
                if (!value.HasValues) continue;
                var key = new SampleKey(time, lat, lon, Field(row, "pci"), Field(row, "earfcn"));
                if (!_samples.TryAdd(key, value))
                {
                    var previous = _samples[key];
                    _samples[key] = new Readings(
                        previous.Bler == value.Bler ? value.Bler : null,
                        previous.Retransmission == value.Retransmission ? value.Retransmission : null);
                }
            }
            catch (JsonException)
            {
                // A malformed offline record does not invalidate the CSV or the remaining payload.
            }
        }
    }

    public void Apply(tbl_network_log row)
    {
        var offline = default(Readings);
        if (row.timestamp is { } time && row.lat is { } lat && row.lon is { } lon)
            offline = _samples.GetValueOrDefault(new SampleKey(time, lat, lon, row.pci?.Trim() ?? "", row.earfcn?.Trim() ?? ""));
        var captured = ReadStoredMetrics(row.extra_json);
        AddMissing(row, new Readings(captured.Bler ?? offline.Bler, captured.Retransmission ?? offline.Retransmission));
    }

    private static double? ReadPercent(JsonElement root, string name) =>
        double.TryParse(Field(root, name).TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
        && value is >= 0 and <= 100 ? value : null;

    internal static Readings ReadStoredMetrics(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return default;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return default;
            root.TryGetProperty("network_log_fields", out var captured);
            return new Readings(ReadPercent(root, BlerKey),
                ReadPercent(root, RetransmissionKey) ?? ReadPercent(captured, "UL ReTx (%)")
                    ?? ReadPercent(captured, RetransmissionKey) ?? ReadPercent(captured, "UL ReTx"));
        }
        catch (JsonException) { return default; }
    }

    private static string Field(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value)
            ? value.ToString().Trim() : "";

    internal static Readings AddMissing(tbl_network_log row, Readings readings)
    {
        if (!readings.HasValues) return default;
        try
        {
            var data = string.IsNullOrWhiteSpace(row.extra_json)
                ? new JsonObject() : JsonNode.Parse(row.extra_json) as JsonObject;
            if (data == null) return default;
            var added = new Readings(
                data[BlerKey] is null ? readings.Bler : null,
                data[RetransmissionKey] is null ? readings.Retransmission : null);
            if (added.Bler is { } bler) data[BlerKey] = bler;
            if (added.Retransmission is { } retx) data[RetransmissionKey] = retx;
            if (added.HasValues) row.extra_json = data.ToJsonString();
            return added;
        }
        catch (JsonException) { return default; }
    }
}
