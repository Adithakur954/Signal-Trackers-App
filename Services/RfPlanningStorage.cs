using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MySqlConnector;
using NetTopologySuite.Geometries;

namespace SignalTracker.Services;

public sealed partial class RfPlanningStorage(IConfiguration configuration, IWebHostEnvironment environment,
    ILogger<RfPlanningStorage> logger)
{
    public const long MaxUploadBytes = 1L << 30;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly SemaphoreSlim _renderSlots = new(4);
    private readonly SemaphoreSlim _statisticsSlots = new(1);
    private readonly SemaphoreSlim _schemaLock = new(1);
    private readonly HashSet<string> _initialized = [];

    public async Task EnsureSchemaAsync(MySqlConnection connection, CancellationToken cancellationToken)
    {
        var scope = GetScope(connection);
        await _schemaLock.WaitAsync(cancellationToken);
        try
        {
            if (_initialized.Contains(scope))
                return;
            await using var stream = typeof(RfPlanningStorage).Assembly
                .GetManifestResourceStream("SignalTracker.RfPlanningLibrary.sql")!;
            using var reader = new StreamReader(stream);
            await using var command = Command(connection, null, await reader.ReadToEndAsync(cancellationToken));
            await command.ExecuteNonQueryAsync(cancellationToken);
            _initialized.Add(scope);
        }
        finally { _schemaLock.Release(); }
    }

    internal static MySqlCommand Command(MySqlConnection connection, MySqlTransaction? transaction, string sql,
        params (string Name, object? Value)[] parameters)
    {
        var command = new MySqlCommand(sql, connection, transaction);
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    public async Task<string> QueueAsync(MySqlConnection connection, int owner, long? datasetId, Stream input,
        CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid().ToString("N");
        var path = PathFor(connection, id + ".zip");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var staged = false;
        try
        {
            await using (var destination = File.Create(path))
                await input.CopyToAsync(destination, cancellationToken);
            staged = true;
            await using var command = Command(connection, null, """
                INSERT INTO clutter_imports (id, user_id, target_dataset_id)
                VALUES (@id, @owner, @dataset);
                """, ("@id", id), ("@owner", owner), ("@dataset", datasetId));
            await command.ExecuteNonQueryAsync(cancellationToken);
            return id;
        }
        finally
        {
            if (!staged)
                File.Delete(path);
        }
    }

    public string PathFor(MySqlConnection connection, string key)
    {
        if (!StorageKey().IsMatch(key))
            throw new InvalidOperationException("Invalid RF planning storage key.");
        var root = Path.GetFullPath(configuration["RfPlanning:StoragePath"] ??
            Path.Combine(environment.ContentRootPath, "App_Data", "rf-planning"), environment.ContentRootPath);
        var webRoot = Path.GetFullPath(environment.WebRootPath ?? Path.Combine(environment.ContentRootPath, "wwwroot"));
        var relative = Path.GetRelativePath(webRoot, root);
        if (relative == "." || (!Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
            throw new InvalidOperationException("RF planning storage must be outside the web root.");
        return Path.Combine(root, GetScope(connection), key);
    }

    private static string GetScope(MySqlConnection connection) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{connection.DataSource.ToUpperInvariant()}:{new MySqlConnectionStringBuilder(connection.ConnectionString).Port}:{connection.Database}")))[..24];

    internal async Task RunPendingAsync(MySqlConnection connection, CancellationToken cancellationToken)
    {
        await using var table = Command(connection, null, """
            SELECT COUNT(*) FROM information_schema.tables
            WHERE table_schema = DATABASE() AND table_name = 'clutter_imports';
            """);
        if (Convert.ToInt32(await table.ExecuteScalarAsync(cancellationToken)) == 0)
            return;

        var lockName = "rf-clutter-" + GetScope(connection);
        await using var acquire = Command(connection, null, "SELECT GET_LOCK(@key, 0);", ("@key", lockName));
        if (Convert.ToInt32(await acquire.ExecuteScalarAsync(cancellationToken)) != 1)
            return;
        try
        {
            await using var pending = Command(connection, null, """
                SELECT id, user_id, target_dataset_id FROM clutter_imports
                WHERE status IN ('queued', 'processing') ORDER BY created_at, id LIMIT 1;
                """);
            ImportJob job;
            await using (var reader = await pending.ExecuteReaderAsync(cancellationToken))
            {
                if (!await reader.ReadAsync(cancellationToken))
                    return;
                job = new(reader.GetString(0), reader.GetInt32(1), reader.IsDBNull(2) ? null : reader.GetInt64(2));
            }
            await SetJobAsync(connection, job.Id, "processing", null, cancellationToken);
            try { await ImportAsync(connection, job, cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                logger.LogWarning("Clutter import {JobId} failed ({ErrorType}).", job.Id, ex.GetType().Name);
                var message = ex is InvalidDataException ? ex.Message : "Import failed. Verify the raster worker and storage configuration.";
                await SetJobAsync(connection, job.Id, "failed", message[..Math.Min(message.Length, 500)], cancellationToken);
            }
        }
        finally
        {
            await using var release = Command(connection, null, "SELECT RELEASE_LOCK(@key);", ("@key", lockName));
            await release.ExecuteScalarAsync(CancellationToken.None);
        }
    }

    private static async Task SetJobAsync(MySqlConnection connection, string id, string status, string? message,
        CancellationToken cancellationToken)
    {
        await using var command = Command(connection, null, """
            UPDATE clutter_imports SET status=@status, message=@message WHERE id=@id;
            """, ("@id", id), ("@status", status), ("@message", message));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task ImportAsync(MySqlConnection connection, ImportJob job, CancellationToken cancellationToken)
    {
        var originalKey = job.Id + ".zip";
        using var archive = ZipFile.OpenRead(PathFor(connection, originalKey));
        if (archive.Entries.Count > 5000)
            throw new InvalidDataException("The archive contains too many files.");
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries.Where(entry => entry.Name.Length > 0))
        {
            if (!entries.TryAdd(entry.FullName.Replace('\\', '/'), entry))
                throw new InvalidDataException("The archive contains duplicate entry paths.");
        }
        var layers = await ReadLayersAsync(entries, cancellationToken);
        if (layers.Count is 0 or > 32 || (job.TargetDatasetId.HasValue && layers.Count != 1))
            throw new InvalidDataException("Upload 1–32 classified raster pairs. Updating a dataset requires exactly one pair.");
        if (layers.Sum(layer => layer.Raster.Length) > 2 * MaxUploadBytes)
            throw new InvalidDataException("Classified grids exceed the total expanded size limit.");

        var converted = new List<ConvertedLayer>();
        var published = false;
        var publicationStarted = false;
        try
        {
            foreach (var (source, georeference) in layers)
            {
                var key = Guid.NewGuid().ToString("N");
                var sourcePath = PathFor(connection, key + ".grc");
                var rasterKey = key + ".tif";
                try
                {
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    hash.AppendData(Encoding.UTF8.GetBytes(georeference + "\n"));
                    await using (var input = source.Open())
                    await using (var file = File.Create(sourcePath))
                    {
                        var buffer = new byte[131072];
                        long total = 0;
                        int read;
                        while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
                        {
                            total += read;
                            if (total > MaxUploadBytes)
                                throw new InvalidDataException("A clutter raster exceeds the supported file size.");
                            hash.AppendData(buffer.AsSpan(0, read));
                            await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                        }
                    }
                    var metadata = await RunRasterAsync(["import", sourcePath, PathFor(connection, rasterKey)], cancellationToken);
                    var info = JsonSerializer.Deserialize<RasterInfo>(metadata, JsonOptions)
                        ?? throw new InvalidDataException("The raster has no usable geometry.");
                    var bounds = new Envelope(Math.Max(info.Bounds[0], -179.999999999), info.Bounds[2], info.Bounds[1], info.Bounds[3]);
                    converted.Add(new(source.Name, rasterKey, hash.GetHashAndReset(), source.Length, info.ResolutionM,
                        new GeometryFactory().ToGeometry(bounds).AsText(), metadata));
                }
                catch
                {
                    File.Delete(PathFor(connection, rasterKey));
                    File.Delete(PathFor(connection, rasterKey) + ".aux.xml");
                    throw;
                }
                finally { File.Delete(sourcePath); }
            }
            archive.Dispose();
            publicationStarted = true;
            await PublishAsync(connection, job, originalKey, converted, cancellationToken);
            published = true;
        }
        finally
        {
            // A connection failure during commit can leave the outcome unknown. Keep
            // files in that case so committed version references remain readable.
            if (!published && !publicationStarted)
                foreach (var layer in converted)
                    File.Delete(PathFor(connection, layer.RasterKey));
        }
    }

    private static async Task<List<(ZipArchiveEntry Raster, string Georeference)>> ReadLayersAsync(
        Dictionary<string, ZipArchiveEntry> entries, CancellationToken cancellationToken)
    {
        var layers = new List<(ZipArchiveEntry, string)>();
        foreach (var (path, entry) in entries.Where(pair => pair.Key.EndsWith(".tab", StringComparison.OrdinalIgnoreCase)))
        {
            if (entry.Length > 65536)
                continue;
            using var reader = new StreamReader(entry.Open(), Encoding.Latin1);
            var tab = await reader.ReadToEndAsync(cancellationToken);
            var reference = TabRaster().Match(tab);
            if (!reference.Success)
                continue;
            var folder = path[..(path.LastIndexOf('/') + 1)];
            if (!entries.TryGetValue(folder + reference.Groups[1].Value, out var raster))
                throw new InvalidDataException("A TAB file references a missing classified raster.");
            var georeference = string.Join("\n", tab.Split('\n')
                .Select(line => line.Trim()).Where(line => line.StartsWith('(') ||
                    line.StartsWith("CoordSys", StringComparison.OrdinalIgnoreCase)));
            layers.Add((raster, georeference));
        }
        return layers;
    }

    private async Task PublishAsync(MySqlConnection connection, ImportJob job, string originalKey,
        List<ConvertedLayer> layers, CancellationToken cancellationToken)
    {
        var results = new List<object>();
        var duplicates = new List<string>();
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        foreach (var layer in layers)
        {
            var datasetId = job.TargetDatasetId;
            if (datasetId.HasValue)
            {
                await using var target = Command(connection, transaction, """
                    SELECT id FROM clutter_datasets WHERE id=@id AND user_id=@owner FOR UPDATE;
                    """, ("@id", datasetId), ("@owner", job.Owner));
                if (await target.ExecuteScalarAsync(cancellationToken) == null)
                    throw new InvalidDataException("The dataset being updated is unavailable.");
            }

            await using var duplicate = Command(connection, transaction, """
                SELECT dataset_id, id FROM clutter_dataset_versions WHERE user_id=@owner AND content_hash=@hash;
                """, ("@owner", job.Owner), ("@hash", layer.Hash));
            await using (var existing = await duplicate.ExecuteReaderAsync(cancellationToken))
            {
                if (await existing.ReadAsync(cancellationToken))
                {
                    var existingDatasetId = existing.GetInt64(0);
                    if (datasetId.HasValue && datasetId.Value != existingDatasetId)
                        throw new InvalidDataException("This raster already belongs to another saved dataset.");
                    results.Add(new { datasetId = existingDatasetId, versionId = existing.GetInt64(1), duplicate = true });
                    duplicates.Add(layer.RasterKey);
                    continue;
                }
            }
            if (!datasetId.HasValue)
            {
                var name = Path.GetFileNameWithoutExtension(layer.SourceName);
                await using var dataset = Command(connection, transaction, """
                    INSERT INTO clutter_datasets (user_id, name) VALUES (@owner, @name);
                    """, ("@owner", job.Owner), ("@name", name[..Math.Min(name.Length, 200)]));
                await dataset.ExecuteNonQueryAsync(cancellationToken);
                datasetId = dataset.LastInsertedId;
            }
            await using var version = Command(connection, transaction, """
                INSERT INTO clutter_dataset_versions
                    (dataset_id, user_id, content_hash, original_key, raster_key, source_name, size_bytes, resolution_m, metadata, coverage)
                VALUES (@dataset, @owner, @hash, @original, @raster, @name, @size, @resolution, @metadata,
                    ST_GeomFromText(@coverage, 4326, 'axis-order=long-lat'));
                """, ("@dataset", datasetId), ("@owner", job.Owner), ("@hash", layer.Hash), ("@original", originalKey),
                ("@raster", layer.RasterKey), ("@name", layer.SourceName[..Math.Min(layer.SourceName.Length, 255)]),
                ("@size", layer.Size), ("@resolution", layer.Resolution), ("@metadata", layer.Metadata), ("@coverage", layer.Coverage));
            await version.ExecuteNonQueryAsync(cancellationToken);
            var versionId = version.LastInsertedId;
            await using var activate = Command(connection, transaction, """
                UPDATE clutter_datasets SET active_version_id=@version WHERE id=@dataset AND user_id=@owner;
                """, ("@version", versionId), ("@dataset", datasetId), ("@owner", job.Owner));
            await activate.ExecuteNonQueryAsync(cancellationToken);
            results.Add(new { datasetId, versionId, duplicate = false });
        }
        await using var complete = Command(connection, transaction, """
            UPDATE clutter_imports SET status='ready', result_json=@result WHERE id=@id;
            """, ("@id", job.Id), ("@result", JsonSerializer.Serialize(results, JsonOptions)));
        await complete.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        foreach (var key in duplicates)
            TryDelete(PathFor(connection, key));
        if (duplicates.Count == layers.Count)
            TryDelete(PathFor(connection, originalKey));
    }

    public async Task<byte[]> RenderAsync(MySqlConnection connection, object manifest, CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid().ToString("N");
        var manifestPath = PathFor(connection, id + ".json");
        var output = PathFor(connection, id + ".png");
        await _renderSlots.WaitAsync(cancellationToken);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(manifestPath)!);
            await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(manifest, JsonOptions), cancellationToken);
            await RunRasterAsync(["tile", manifestPath, output], cancellationToken);
            return await File.ReadAllBytesAsync(output, cancellationToken);
        }
        finally
        {
            TryDelete(manifestPath);
            TryDelete(output);
            _renderSlots.Release();
        }
    }

    public async Task<JsonElement> GetStatisticsAsync(MySqlConnection connection, object manifest,
        CancellationToken cancellationToken)
    {
        var manifestPath = PathFor(connection, Guid.NewGuid().ToString("N") + ".json");
        await _statisticsSlots.WaitAsync(cancellationToken);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(manifestPath)!);
            await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(manifest, JsonOptions), cancellationToken);
            var output = await RunRasterAsync(["statistics", manifestPath], cancellationToken);
            return JsonSerializer.Deserialize<JsonElement>(output, JsonOptions);
        }
        finally
        {
            TryDelete(manifestPath);
            _statisticsSlots.Release();
        }
    }

    private void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { logger.LogWarning("RF planning temporary file cleanup failed."); }
        catch (UnauthorizedAccessException) { logger.LogWarning("RF planning temporary file cleanup failed."); }
    }

    private async Task<string> RunRasterAsync(string[] arguments, CancellationToken cancellationToken)
    {
        var script = Path.Combine(environment.ContentRootPath, "scripts", "rf_planning_rasters.py");
        var startInfo = new ProcessStartInfo(configuration["RfPlanning:PythonExecutable"] ??
            (OperatingSystem.IsWindows() ? "python" : "python3"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add(script);
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start the raster worker.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(arguments[0] == "import" ? TimeSpan.FromMinutes(15) : TimeSpan.FromSeconds(30));
        var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
        var errors = process.StandardError.ReadToEndAsync(deadline.Token);
        try
        {
            await process.WaitForExitAsync(deadline.Token);
            if (process.ExitCode != 0)
            {
                var error = await errors;
                logger.LogWarning("GDAL worker failed with exit code {ExitCode}: {Error}", process.ExitCode,
                    error[..Math.Min(1000, error.Length)]);
                throw new InvalidDataException("The raster worker could not process the classified grid.");
            }
            return await output;
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            throw;
        }
    }

    [GeneratedRegex(@"\A[0-9a-f]{32}\.(?:zip|grc|tif|json|png)\z", RegexOptions.CultureInvariant)]
    private static partial Regex StorageKey();

    [GeneratedRegex("^\\s*File\\s+\"([^\\\"/\\\\]+\\.grc)\"\\s*$", RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex TabRaster();

    private sealed record ImportJob(string Id, int Owner, long? TargetDatasetId);
    private sealed record ConvertedLayer(string SourceName, string RasterKey, byte[] Hash, long Size,
        double Resolution, string Coverage, string Metadata);
    private sealed record RasterInfo(double[] Bounds, double ResolutionM);
}

public sealed class RfPlanningImportWorker(IConfiguration configuration, RfPlanningStorage storage,
    ILogger<RfPlanningImportWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        do
        {
            await Task.WhenAll(PollAsync("MySqlConnection", stoppingToken), PollAsync("MySqlConnection2", stoppingToken));
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task PollAsync(string database, CancellationToken cancellationToken)
    {
        var settings = configuration.GetConnectionString(database);
        if (string.IsNullOrWhiteSpace(settings))
            return;
        try
        {
            await using var connection = new MySqlConnection(MySqlConnectionStringHelper.EnsureZeroDateTimeHandling(settings));
            await connection.OpenAsync(cancellationToken);
            await storage.RunPendingAsync(connection, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            logger.LogWarning("RF planning import check failed for {Database} ({ErrorType}).", database, ex.GetType().Name);
        }
    }
}
