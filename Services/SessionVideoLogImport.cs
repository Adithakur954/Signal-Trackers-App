using System.Data;
using System.Data.Common;
using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using CsvHelper;
using CsvHelper.Configuration;

namespace SignalTracker.Services;

internal static class SessionVideoLogImport
{
    internal sealed record Sample(string VideoId, string Source, double Elapsed, double? Mos,
        double? StallCount, double? StallSeconds, double? Dl, double? Ul, string Quality,
        string Timestamp, double? Stalled, double? Bitrate, double? DroppedFrames);
    private sealed record StreamRequest(string VideoId, bool HasItag, bool Sabr, string File);
    internal sealed record VideoImportData(string Summary, IReadOnlyList<Sample> Samples);

    public static bool IsVideoFile(string name) =>
        name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) &&
        (name.StartsWith("Video_", StringComparison.OrdinalIgnoreCase) ||
         name.StartsWith("VideoStreams_", StringComparison.OrdinalIgnoreCase) ||
         SocialVideoLogDetails.IsSocialFile(name));

    public static VideoImportData? Read(ZipArchive archive, CancellationToken ct = default, string? captureRegion = null)
    {
        var samples = new List<Sample>();
        var streams = new List<StreamRequest>();
        foreach (var entry in archive.Entries.Where(entry => IsVideoFile(entry.Name) &&
                     !SocialVideoLogDetails.IsSocialFile(entry.Name) && entry.Length > 0))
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
            var streamFile = entry.Name.StartsWith("VideoStreams_", StringComparison.OrdinalIgnoreCase);
            while (csv.Read())
            {
                ct.ThrowIfCancellationRequested();
                string Get(string name) => csv.TryGetField<string>(name, out var value) ? value?.Trim() ?? "" : "";
                var videoId = Get("video_id");
                if (string.IsNullOrWhiteSpace(videoId)) continue;
                if (streamFile)
                {
                    streams.Add(new StreamRequest(videoId, Get("has_itag") == "1" || Get("itag").Length > 0,
                        Get("sabr") == "1", entry.Name));
                    continue;
                }
                if (Number(Get("elapsed_s")) is not { } elapsed) continue;
                samples.Add(new Sample(videoId, Get("source"), elapsed,
                    Number(Get("video_mos_est")), Number(Get("stall_count")), Number(Get("stall_s")),
                    Number(Get("dl_mbps")), Number(Get("ul_mbps")), Get("quality"), Get("timestamp"),
                    Number(Get("stalled")), Number(Get("video_bitrate_kbps")), Number(Get("dropped_frames"))));
            }
        }

        if (samples.Count == 0) return null;
        var socialLogs = SocialVideoLogDetails.Read(archive, captureRegion, ct);
        var tests = samples.GroupBy(sample => (sample.VideoId, sample.Source))
            .Select(group =>
            {
                var rows = group.OrderBy(sample => sample.Timestamp, StringComparer.Ordinal)
                    .ThenBy(sample => sample.Elapsed).ToArray();
                var elapsed = rows.Max(sample => sample.Elapsed);
                var stallSeconds = rows.Max(sample => sample.StallSeconds);
                var recordedStallCount = rows.Max(sample => sample.StallCount);
                var social = socialLogs.Match(group.Key.Source, group.Key.VideoId,
                    rows[0].Timestamp, rows[0].Elapsed);
                var useSocialStalls = social?.StallMs != null &&
                    (!recordedStallCount.HasValue || social.StallCount >= recordedStallCount);
                var requests = streams.Where(stream => stream.VideoId == group.Key.VideoId).ToArray();
                return new
                {
                    summary_origin = "video_csv",
                    video_id = group.Key.VideoId,
                    source = group.Key.Source,
                    mos_est = social?.Mos ?? rows.LastOrDefault(sample => sample.Mos.HasValue)?.Mos,
                    mos_method = social?.Mos != null ? "Final recorded VIDEO_TEST_RESULT MOS estimate."
                        : "Final recorded video_mos_est from the uploaded video log.",
                    quality_reported = rows.Any(sample => sample.Quality.Length > 0),
                    quality = rows.LastOrDefault(sample => sample.Quality.Length > 0)?.Quality,
                    time_to_first_frame_ms = social?.FirstFrameMs,
                    played_ms = useSocialStalls ? social?.PlayedMs : null,
                    played_ms_method = useSocialStalls && social?.PlayedMs != null
                        ? "Observed test time minus measured first-frame and stall times." : null,
                    observed_elapsed_ms = social?.ObservedElapsedMs ?? elapsed * 1000,
                    stall_count = useSocialStalls ? social?.StallCount : recordedStallCount,
                    stall_ms = useSocialStalls ? social?.StallMs : stallSeconds * 1000,
                    longest_stall_ms = useSocialStalls ? social?.LongestStallMs : null,
                    stall_ratio = useSocialStalls && social?.StallRatio != null ? social.StallRatio
                        : elapsed > 0 && stallSeconds.HasValue ? stallSeconds / elapsed : null,
                    stalls = social?.Stalls,
                    stall_timestamp_basis = social?.StallTimestampBasis,
                    completed = social?.Completed,
                    completion_basis = social?.Completed == true ? "Final VIDEO_TEST_RESULT event recorded." : null,
                    duration_s = (double?)null,
                    loaded_fraction = (double?)null,
                    sample_count = rows.Length,
                    avg_dl_mbps = rows.Average(sample => sample.Dl),
                    max_dl_mbps = rows.Max(sample => sample.Dl),
                    avg_ul_mbps = rows.Average(sample => sample.Ul),
                    max_ul_mbps = rows.Max(sample => sample.Ul),
                    stream_probe = requests.Length == 0 ? null : new
                    {
                        requests = requests.Length,
                        requests_with_itag = requests.Count(request => request.HasItag),
                        sabr_requests = requests.Count(request => request.Sabr),
                        file = string.Join(",", requests.Select(request => request.File).Distinct())
                    }
                };
            }).ToArray();

        var summary = tests.Length == 1 ? JsonSerializer.Serialize(tests[0]) :
            JsonSerializer.Serialize(new { summary_origin = "video_csv", sample_count = samples.Count, tests });
        return new VideoImportData(summary, samples);
    }

    private static Dictionary<string, object?> SampleFields(Sample sample)
    {
        var fields = new Dictionary<string, object?>
        {
            ["video_timestamp"] = sample.Timestamp,
            ["video_id"] = sample.VideoId,
            ["video_source"] = sample.Source,
            ["video_elapsed_s"] = sample.Elapsed,
            ["video_mos_est"] = sample.Mos,
            ["video_stalled"] = sample.Stalled,
            ["video_stall_count"] = sample.StallCount,
            ["video_stall_s"] = sample.StallSeconds,
            ["video_dl_mbps"] = sample.Dl,
            ["video_ul_mbps"] = sample.Ul,
            ["video_quality"] = string.IsNullOrWhiteSpace(sample.Quality) ? null : sample.Quality,
            ["video_bitrate_kbps"] = sample.Bitrate,
            ["video_dropped_frames"] = sample.DroppedFrames
        };
        return fields.Where(pair => pair.Value != null).ToDictionary(pair => pair.Key, pair => pair.Value);
    }

    public static async Task<int> SaveNetworkSamplesAsync(DbConnection connection, DbTransaction? transaction,
        int sessionId, int userId, VideoImportData video, CancellationToken ct = default)
    {
        var samples = video.Samples
            .Select(sample => (Sample: sample, Time: DateTime.TryParse(sample.Timestamp,
                CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var time) ? time : (DateTime?)null))
            .Where(sample => sample.Time.HasValue)
            .OrderBy(sample => sample.Time).ThenBy(sample => sample.Sample.Elapsed).ToArray();
        if (samples.Length == 0) return 0;

        // Exported video times have second precision; network logs can have milliseconds.
        // Match to the closest recorded network timestamp within one second.
        var tolerance = TimeSpan.FromSeconds(1);
        var shouldClose = connection.State != ConnectionState.Open;
        if (shouldClose) await connection.OpenAsync(ct);
        try
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = @"
                SELECT n.id, n.timestamp FROM tbl_network_log n
                JOIN tbl_session s ON s.id = n.session_id
                JOIN tbl_user session_owner ON session_owner.id = s.user_id
                JOIN tbl_user actor ON actor.id = @userId
                WHERE n.session_id = @sessionId AND n.timestamp BETWEEN @from AND @to
                AND (actor.id = session_owner.id OR actor.m_user_type_id = 3
                    OR (actor.company_id > 0 AND actor.company_id = session_owner.company_id))
                ORDER BY n.timestamp, n.id";
            Add("@userId", userId);
            Add("@sessionId", sessionId);
            Add("@from", samples[0].Time!.Value - tolerance);
            Add("@to", samples[^1].Time!.Value + tolerance);
            var groups = new SortedDictionary<DateTime, List<int>>();
            using (var reader = await command.ExecuteReaderAsync(ct))
            {
                while (await reader.ReadAsync(ct))
                {
                    var timestamp = reader.GetDateTime(1);
                    if (!groups.TryGetValue(timestamp, out var ids))
                        groups[timestamp] = ids = new List<int>();
                    ids.Add(reader.GetInt32(0));
                }
            }
            if (groups.Count == 0) return 0;

            var times = groups.Keys.ToArray();
            var matched = new Dictionary<DateTime, List<Sample>>();
            foreach (var sample in samples)
            {
                var time = sample.Time!.Value;
                var index = Array.BinarySearch(times, time);
                if (index < 0)
                {
                    index = ~index;
                    if (index == times.Length || (index > 0 && time - times[index - 1] <= times[index] - time))
                        index--;
                }
                var nearest = times[index];
                if ((nearest - time).Duration() > tolerance) continue;
                if (!matched.TryGetValue(nearest, out var readings))
                    matched[nearest] = readings = new List<Sample>();
                readings.Add(sample.Sample);
            }

            var updates = matched.SelectMany(pair =>
            {
                var fields = SampleFields(pair.Value[^1]);
                fields["video_test_samples"] = pair.Value.Select(SampleFields).ToArray();
                return groups[pair.Key].Select(id => new { id, patch = fields });
            }).ToArray();

            command.Parameters.Clear();
            Add("@sessionId", sessionId);
            var payload = command.CreateParameter();
            payload.ParameterName = "@rows";
            command.Parameters.Add(payload);
            command.CommandText = @"
                UPDATE tbl_network_log n
                JOIN JSON_TABLE(@rows, '$[*]' COLUMNS (
                    id INT PATH '$.id', patch JSON PATH '$.patch')) AS v ON v.id = n.id
                SET n.extra_json = JSON_MERGE_PATCH(
                    CASE WHEN JSON_VALID(n.extra_json) THEN n.extra_json ELSE JSON_OBJECT() END,
                    v.patch)
                WHERE n.session_id = @sessionId
                AND CASE WHEN JSON_VALID(n.extra_json) THEN JSON_TYPE(n.extra_json) = 'OBJECT'
                         ELSE n.extra_json IS NULL OR TRIM(n.extra_json) = '' END";
            var updated = 0;
            foreach (var batch in updates.Chunk(500))
            {
                payload.Value = JsonSerializer.Serialize(batch);
                updated += await command.ExecuteNonQueryAsync(ct);
            }
            return updated;

            void Add(string name, object value)
            {
                var parameter = command.CreateParameter();
                parameter.ParameterName = name;
                parameter.Value = value;
                command.Parameters.Add(parameter);
            }
        }
        finally
        {
            if (shouldClose) await connection.CloseAsync();
        }
    }

    private static double? Number(string value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
        && double.IsFinite(number) && number >= 0 ? number : null;

    public static async Task<bool> SaveAsync(DbConnection connection, DbTransaction? transaction,
        int sessionId, int userId, string summary, CancellationToken ct = default)
    {
        var shouldClose = connection.State != ConnectionState.Open;
        if (shouldClose) await connection.OpenAsync(ct);
        try
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            const string accessScope = @"
                AND EXISTS (
                    SELECT 1 FROM tbl_user actor JOIN tbl_user session_owner ON session_owner.id = s.user_id
                    WHERE actor.id = @userId AND (actor.id = session_owner.id OR actor.m_user_type_id = 3
                        OR (actor.company_id > 0 AND actor.company_id = session_owner.company_id))
                )";
            command.CommandText = @"
                UPDATE tbl_session s
                SET s.extra_json = JSON_SET(
                    CASE WHEN JSON_VALID(s.extra_json) THEN s.extra_json ELSE JSON_OBJECT() END,
                    '$.video_summary', CAST(@summary AS JSON))
                WHERE s.id = @sessionId" + accessScope + @"
                AND CASE WHEN JSON_VALID(s.extra_json) THEN
                    JSON_TYPE(s.extra_json) = 'OBJECT' AND (
                        JSON_EXTRACT(s.extra_json, '$.video_summary') IS NULL
                        OR JSON_TYPE(JSON_EXTRACT(s.extra_json, '$.video_summary')) <> 'OBJECT'
                        OR JSON_LENGTH(JSON_EXTRACT(s.extra_json, '$.video_summary')) = 0
                        OR JSON_UNQUOTE(JSON_EXTRACT(s.extra_json, '$.video_summary.summary_origin')) = 'video_csv'
                    )
                    ELSE s.extra_json IS NULL OR TRIM(s.extra_json) = '' END";
            Add("@summary", summary);
            Add("@sessionId", sessionId);
            Add("@userId", userId);
            if (await command.ExecuteNonQueryAsync(ct) > 0)
                return true;

            // A prior upload or mobile-generated summary may already be present.
            command.CommandText = @"
                SELECT CASE WHEN JSON_VALID(s.extra_json) THEN
                    JSON_TYPE(JSON_EXTRACT(s.extra_json, '$.video_summary')) = 'OBJECT'
                    AND JSON_LENGTH(JSON_EXTRACT(s.extra_json, '$.video_summary')) > 0
                    ELSE FALSE END
                FROM tbl_session s WHERE s.id = @sessionId" + accessScope;
            var saved = await command.ExecuteScalarAsync(ct);
            return saved != null && saved != DBNull.Value && Convert.ToBoolean(saved, CultureInfo.InvariantCulture);
            void Add(string name, object value)
            {
                var parameter = command.CreateParameter();
                parameter.ParameterName = name;
                parameter.Value = value;
                command.Parameters.Add(parameter);
            }
        }
        finally
        {
            if (shouldClose) await connection.CloseAsync();
        }
    }
}
