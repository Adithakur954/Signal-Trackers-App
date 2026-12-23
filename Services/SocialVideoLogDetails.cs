using System.Globalization;
using System.IO.Compression;
using System.Text.RegularExpressions;
using CsvHelper;
using CsvHelper.Configuration;

namespace SignalTracker.Services;

internal sealed class SocialVideoLogDetails
{
    private sealed record SocialRow(string Source, DateTime Timestamp, double Elapsed, string Event, double? EventAt);
    private sealed record FinalResult(string Timestamp, string Detail);
    private sealed record FirstFrameKpi(string Source, DateTime Timestamp, double Value);
    private readonly List<SocialRow> _rows = new();
    private readonly List<FinalResult> _results = new();
    private readonly List<FirstFrameKpi> _kpis = new();
    private readonly string? _captureRegion;

    internal sealed record Details(double? Mos, double? FirstFrameMs, double? PlayedMs,
        double? StallMs, int? StallCount, double? LongestStallMs, double? StallRatio,
        bool? Completed, object[][]? Stalls, string? StallTimestampBasis, double? ObservedElapsedMs);

    public static bool IsSocialFile(string name) =>
        name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) &&
        (name.StartsWith("SocialVideo_", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("social_", StringComparison.OrdinalIgnoreCase));

    private SocialVideoLogDetails(string? captureRegion) => _captureRegion = captureRegion;

    public static SocialVideoLogDetails Read(ZipArchive archive, string? captureRegion, CancellationToken ct)
    {
        var details = new SocialVideoLogDetails(captureRegion);
        foreach (var entry in archive.Entries.Where(e => e.Length > 0 && (IsSocialFile(e.Name)
                     || (e.Name.StartsWith("Event_", StringComparison.OrdinalIgnoreCase) &&
                         e.Name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)))))
        {
            using var reader = new StreamReader(entry.Open());
            using var csv = new CsvReader(reader, new CsvConfiguration(CultureInfo.InvariantCulture)
            {
                HeaderValidated = null,
                MissingFieldFound = null,
                BadDataFound = null,
                PrepareHeaderForMatch = args => args.Header.Trim().ToLowerInvariant()
            });
            if (!csv.Read() || !csv.ReadHeader()) continue;
            while (csv.Read())
            {
                ct.ThrowIfCancellationRequested();
                string Get(string name) => csv.TryGetField<string>(name, out var value) ? value?.Trim() ?? "" : "";
                if (entry.Name.StartsWith("SocialVideo_", StringComparison.OrdinalIgnoreCase))
                {
                    if (ReadTime(Get("timestamp")) is { } timestamp && Number(Get("elapsed_ms")) is { } elapsed)
                        details._rows.Add(new SocialRow(Get("source"), timestamp, elapsed,
                            Get("event"), Number(Get("event_at_ms"))));
                }
                else if (entry.Name.StartsWith("social_", StringComparison.OrdinalIgnoreCase))
                {
                    if (Get("kpi").Equals("reel_first_frame", StringComparison.OrdinalIgnoreCase)
                        && Get("measured").Equals("yes", StringComparison.OrdinalIgnoreCase)
                        && ReadTime(Get("timestamp")) is { } timestamp && Number(Get("value_ms")) is { } value)
                        details._kpis.Add(new FirstFrameKpi(Get("app"), timestamp, value));
                }
                else if (Get("event").Equals("VIDEO_TEST_RESULT", StringComparison.OrdinalIgnoreCase))
                {
                    details._results.Add(new FinalResult(Get("timestamp"), Get("detail")));
                }
            }
        }
        return details;
    }

    public Details? Match(string source, string videoId, string firstTimestamp, double firstElapsedSeconds)
    {
        if (ReadTime(firstTimestamp) is not { } first) return null;
        var estimatedStart = first.AddSeconds(-firstElapsedSeconds);
        // Each elapsed reset starts a separate social-video test.
        var runs = new List<List<SocialRow>>();
        foreach (var row in _rows.Where(row => row.Source.Equals(source, StringComparison.OrdinalIgnoreCase))
                     .OrderBy(row => row.Timestamp))
        {
            if (runs.Count == 0 || row.Elapsed < runs[^1][^1].Elapsed)
                runs.Add(new List<SocialRow>());
            runs[^1].Add(row);
        }
        var run = runs.OrderBy(rows => Math.Abs((rows[0].Timestamp.AddMilliseconds(-rows[0].Elapsed) - estimatedStart).TotalSeconds))
            .FirstOrDefault();
        if (run == null) return null;
        var start = run[0].Timestamp.AddMilliseconds(-run[0].Elapsed);
        if (Math.Abs((start - estimatedStart).TotalSeconds) > 3) return null;

        var last = run[^1];
        var final = _results.Where(result => result.Detail.StartsWith(source + ":", StringComparison.OrdinalIgnoreCase)
                && result.Detail.Contains(videoId, StringComparison.Ordinal))
            .Select(result => (Result: result, Time: ResolveFinalTime(result.Timestamp, last.Timestamp)))
            .Where(result => result.Time.HasValue && result.Time.Value >= start &&
                Math.Abs((result.Time.Value - last.Timestamp).TotalSeconds) <= 3)
            .OrderBy(result => Math.Abs((result.Time!.Value - last.Timestamp).TotalMilliseconds))
            .FirstOrDefault();

        var frame = run.FirstOrDefault(row => row.Event.Equals("FIRST_FRAME", StringComparison.OrdinalIgnoreCase)
            && row.EventAt.HasValue)?.EventAt;
        if (!frame.HasValue)
            frame = _kpis.Where(kpi => kpi.Source.Equals(source, StringComparison.OrdinalIgnoreCase)
                    && kpi.Timestamp >= start && kpi.Timestamp <= last.Timestamp.AddSeconds(3))
                .Select(kpi => (double?)kpi.Value).FirstOrDefault();

        var stalls = new List<(double Start, double Duration)>();
        double? stallStart = null;
        foreach (var row in run.Where(row => row.EventAt.HasValue).OrderBy(row => row.EventAt))
        {
            if (row.Event.Equals("STALL_START", StringComparison.OrdinalIgnoreCase))
                stallStart = row.EventAt;
            else if (row.Event.Equals("STALL_END", StringComparison.OrdinalIgnoreCase)
                && stallStart.HasValue && row.EventAt >= stallStart)
            {
                stalls.Add((stallStart.Value, row.EventAt!.Value - stallStart.Value));
                stallStart = null;
            }
        }

        var finalElapsed = final.Time.HasValue ? (final.Time.Value - start).TotalMilliseconds : last.Elapsed;
        var completeStallTimeline = !stallStart.HasValue;
        var stallMs = completeStallTimeline ? stalls.Sum(stall => stall.Duration) : (double?)null;
        var played = frame.HasValue && stallMs.HasValue
            ? Math.Max(0, finalElapsed - frame.Value - stallMs.Value) : (double?)null;
        var ratio = played.HasValue && stallMs.HasValue && played.Value + stallMs.Value > 0
            ? Math.Round(stallMs.Value / (played.Value + stallMs.Value), 2) : (double?)null;

        var offset = _captureRegion?.Trim().ToUpperInvariant() switch
        {
            "TW" or "TWN" or "TAIWAN" => TimeSpan.FromHours(8),
            "IN" or "IND" or "INDIA" => TimeSpan.FromHours(5.5),
            _ => (TimeSpan?)null
        };
        object StallTime(double elapsed)
        {
            var local = DateTime.SpecifyKind(start.AddMilliseconds(elapsed), DateTimeKind.Unspecified);
            return offset.HasValue
                ? new DateTimeOffset(local, offset.Value).ToUnixTimeMilliseconds()
                : local.ToString("yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture);
        }

        var mosMatch = final.Result == null ? null
            : Regex.Match(final.Result.Detail, @"\bMOS\s+([0-9]+(?:\.[0-9]+)?)", RegexOptions.IgnoreCase);
        var mos = mosMatch?.Success == true ? Number(mosMatch.Groups[1].Value) : null;
        return new Details(mos, frame, played, stallMs,
            completeStallTimeline ? stalls.Count : null,
            completeStallTimeline ? stalls.Select(stall => stall.Duration).DefaultIfEmpty(0).Max() : null,
            ratio, final.Result == null ? null : true,
            stalls.Select(stall => new object[] { StallTime(stall.Start), stall.Duration }).ToArray(),
            offset.HasValue ? $"upload_region:{_captureRegion}" : "export_local_time", finalElapsed);
    }

    private static DateTime? ResolveFinalTime(string value, DateTime reference)
    {
        if (TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out var time))
            return new[] { reference.Date.AddDays(-1) + time, reference.Date + time, reference.Date.AddDays(1) + time }
                .OrderBy(candidate => Math.Abs((candidate - reference).TotalMilliseconds)).First();
        return ReadTime(value);
    }

    private static DateTime? ReadTime(string value) =>
        DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var timestamp)
            ? timestamp : null;

    private static double? Number(string value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
        && double.IsFinite(number) && number >= 0 ? number : null;
}
