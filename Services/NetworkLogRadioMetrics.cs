using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SignalTracker.Services;

/// <summary>Normalize captured radio measurements for plotting and API responses.
/// Generic/LTE/NR values stay separate; unavailable measurements are never fabricated.</summary>
public static class NetworkLogRadioMetrics
{
    private enum Kind { Cqi, Mcs, Bler, Power, Rank, Modulation }
    private sealed record Metric(string Key, Kind Kind, string[] Headers)
    {
        public string[] Names { get; } = new[] { Key }.Concat(Headers).Select(Normalize).Distinct().ToArray();
    }

    private static Metric M(string key, Kind kind, params string[] headers) => new(key, kind, headers);
    private static readonly Metric[] Metrics =
    [
        M("dl_cqi", Kind.Cqi, "DL CQI", "CQI"),
        M("ul_cqi", Kind.Cqi, "UL CQI"),
        M("nr_dl_cqi", Kind.Cqi, "NR CQI", "NR DL CQI", "nr_cqi"),
        M("nr_ul_cqi", Kind.Cqi, "NR UL CQI"),
        M("lte_dl_cqi", Kind.Cqi, "LTE CQI", "LTE DL CQI", "lte_cqi"),
        M("lte_ul_cqi", Kind.Cqi, "LTE UL CQI"),
        M("dl_mcs", Kind.Mcs, "DL MCS"), M("ul_mcs", Kind.Mcs, "UL MCS"),
        M("nr_dl_mcs", Kind.Mcs, "NR DL MCS", "NR MCS", "nr_mcs"),
        M("nr_ul_mcs", Kind.Mcs, "NR UL MCS"),
        M("lte_dl_mcs", Kind.Mcs, "LTE DL MCS"), M("lte_ul_mcs", Kind.Mcs, "LTE UL MCS"),
        // A generic BLER category does not establish a direction or a numeric percentage.
        M("dl_bler", Kind.Bler, "DL BLER", "DL BLER (%)"),
        M("ul_retx", Kind.Bler, "UL ReTx", "UL ReTx (%)"),
        M("ul_bler", Kind.Bler, "UL BLER", "UL BLER (%)"),
        M("nr_dl_bler", Kind.Bler, "NR DL BLER", "NR DL BLER (%)"),
        M("nr_ul_bler", Kind.Bler, "NR UL BLER", "NR UL BLER (%)"),
        M("nr_dl_bler_init", Kind.Bler, "NR DL BLER init", "NR DL BLER init (%)"),
        M("lte_dl_bler", Kind.Bler, "LTE DL BLER", "LTE DL BLER (%)"),
        M("lte_ul_bler", Kind.Bler, "LTE UL BLER", "LTE UL BLER (%)"),
        M("pusch_tx_dbm", Kind.Power, "PUSCH Tx (dBm)", "PUSCH Power (dBm)", "pusch_tx"),
        M("pucch_tx_dbm", Kind.Power, "PUCCH Tx (dBm)", "PUCCH Power (dBm)", "pucch_tx"),
        M("dl_rank", Kind.Rank, "RI", "DL Rank", "DL Rank Indicator"),
        M("ul_rank", Kind.Rank, "UL Rank", "UL Rank Indicator", "UL Layers"),
        M("nr_dl_rank", Kind.Rank, "NR DL Rank", "NR RI"),
        M("nr_ul_rank", Kind.Rank, "NR UL Rank", "NR UL Layers"),
        M("lte_dl_rank_max", Kind.Rank, "LTE DL Rank", "LTE RI"),
        M("lte_ul_rank", Kind.Rank, "LTE UL Rank", "LTE UL Layers"),
        M("dl_mod", Kind.Modulation, "DL Modulation", "dl_modulation"),
        M("ul_mod", Kind.Modulation, "UL Modulation", "ul_modulation"),
        M("nr_dl_mod", Kind.Modulation, "NR DL Modulation", "nr_dl_modulation"),
        M("nr_ul_mod", Kind.Modulation, "NR UL Modulation", "nr_ul_modulation"),
        M("lte_dl_mod", Kind.Modulation, "LTE DL Modulation", "lte_dl_modulation"),
        M("lte_ul_mod", Kind.Modulation, "LTE UL Modulation", "lte_ul_modulation")
    ];

    public static IReadOnlyList<string> CsvHeaders { get; } = Metrics
        .SelectMany(metric => new[] { metric.Key }.Concat(metric.Headers))
        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    private static readonly HashSet<string> MetricNames = Metrics.SelectMany(metric => metric.Names).ToHashSet(StringComparer.Ordinal);

    public static bool HasMetrics(JsonElement root) => root.ValueKind == JsonValueKind.Object
        && root.EnumerateObject().Any(property => MetricNames.Contains(Normalize(property.Name)));

    /// <summary>Resolve source headers to normalized numbers/labels for API consumers.
    /// A supplied but blank/invalid header gets JSON null. An absent header creates no invented reading.</summary>
    public static void WriteTo(IDictionary<string, object?> destination, IReadOnlyDictionary<string, string?>? source)
    {
        if (source == null) return;
        var fields = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var pair in source)
        {
            var key = Normalize(pair.Key);
            if (!fields.TryGetValue(key, out var previous) || Missing(previous)) fields[key] = pair.Value;
        }
        foreach (var metric in Metrics)
        {
            if (!metric.Names.Any(fields.ContainsKey)) continue;
            destination[metric.Key] = Resolve(metric, fields);
        }
    }

    /// <summary>Use the same names and types for API reads, including historical captured headers.
    /// An explicit canonical null from a validated import must not be filled from invalid raw data.</summary>
    public static void NormalizeApiFields(IDictionary<string, JsonElement> fields)
    {
        var source = new Dictionary<string, string?>(StringComparer.Ordinal);
        var names = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var pair in fields)
        {
            var key = Normalize(pair.Key);
            if (!names.TryGetValue(key, out var keys)) names[key] = keys = new();
            keys.Add(pair.Key);
            if (!source.TryGetValue(key, out var previous) || Missing(previous)) source[key] = Scalar(pair.Value);
        }
        foreach (var metric in Metrics)
        {
            if (!metric.Names.Any(source.ContainsKey)) continue;
            object? value = fields.TryGetValue(metric.Key, out var canonical)
                ? Parse(metric.Kind, Scalar(canonical)) : Resolve(metric, source);
            // Keep the existing pusch_tx string contract; expose a separate typed dBm field.
            if (metric.Key != "pusch_tx_dbm")
                foreach (var name in metric.Names)
                    if (names.TryGetValue(name, out var keys))
                        foreach (var key in keys)
                            if (!key.Equals(metric.Key, StringComparison.OrdinalIgnoreCase)) fields.Remove(key);
            fields[metric.Key] = JsonSerializer.SerializeToElement(value);
        }
    }

    public static float? ParseCqi(string? value) => Parse(Kind.Cqi, value) is double number ? (float)number : null;

    public static float? ParseRsrp(string? value, NumberStyles styles = NumberStyles.Any)
    {
        // Both network tables store RSRP as FLOAT(5,2). Modem no-reading values exceed this range.
        return double.TryParse(value, styles, CultureInfo.InvariantCulture, out var number)
            && number is >= -999.99 and <= 999.99
            ? (float)number
            : null;
    }

    private static object? Resolve(Metric metric, IReadOnlyDictionary<string, string?> fields)
    {
        foreach (var name in metric.Names)
            if (fields.TryGetValue(name, out var raw) && Parse(metric.Kind, raw) is { } value) return value;
        return null;
    }

    private static object? Parse(Kind kind, string? raw)
    {
        if (Missing(raw)) return null;
        var text = raw!.Trim();
        if (kind == Kind.Modulation)
        {
            var label = Regex.Replace(text, @"[\s_-]", "").ToUpperInvariant();
            var qam = Regex.Match(label, @"^(?:QAM(?<n>16|64|256|1024)|(?<n>16|64|256|1024)QAM)$");
            if (qam.Success) return qam.Groups["n"].Value + "QAM";
            if (label is "QPSK" or "BPSK") return label;
            // An undocumented modem enum, including zero, is not a modulation label.
            return null;
        }
        text = kind switch
        {
            Kind.Power => Regex.Replace(text, @"\s*dBm(?:\s*\((?:est(?:imated)?|measured)\))?\s*$", "", RegexOptions.IgnoreCase),
            Kind.Bler => Regex.Replace(text, @"\s*%\s*$", ""),
            _ => text
        };
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            || !double.IsFinite(number) || number is 2147483647d or 9223372036854775807d) return null;
        return kind switch
        {
            Kind.Cqi when number < 0 || number > 15 || number != Math.Truncate(number) => null,
            Kind.Mcs when number < 0 || number > 31 || number != Math.Truncate(number) => null,
            Kind.Bler when number < 0 || number > 100 => null,
            Kind.Rank when number < 1 || number > 8 || number != Math.Truncate(number) => null,
            _ => number
        };
    }

    private static string? Scalar(JsonElement value) => value.ValueKind is JsonValueKind.String or JsonValueKind.Number
        ? value.ToString() : null;
    private static bool Missing(string? raw) => string.IsNullOrWhiteSpace(raw)
        || raw.Trim().ToUpperInvariant() is "NULL" or "NA" or "N/A" or "NIL" or "UNKNOWN" or "NOT AVAILABLE" or "-" or "--" or "@";
    private static string Normalize(string name)
    {
        var text = new StringBuilder(name.Length);
        foreach (var ch in name) if (char.IsLetterOrDigit(ch)) text.Append(char.ToLowerInvariant(ch));
        return text.ToString();
    }
}
