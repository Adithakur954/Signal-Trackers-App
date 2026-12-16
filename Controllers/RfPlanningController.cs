using System.Globalization;
using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MySqlConnector;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using SignalTracker.Security;
using SignalTracker.Services;
using static SignalTracker.Services.RfPlanningStorage;

namespace SignalTracker.Controllers;

[ApiController, Authorize, Route("api/rf-planning")]
public sealed class RfPlanningController(IDbConnectionProvider provider, RfPlanningStorage storage,
    LicenseFeatureService license, IConfiguration configuration) : ControllerBase
{
    private int Owner => ResourceAccess.UserId(User);

    [HttpPost("clutter/imports")]
    [RequestSizeLimit(MaxUploadBytes + 1048576)]
    [RequestFormLimits(MultipartBodyLengthLimit = MaxUploadBytes)]
    public async Task<IActionResult> UploadClutter([FromForm] IFormFile file, [FromForm] long? datasetId,
        CancellationToken cancellationToken)
    {
        if (Owner == 0) return Unauthorized();
        if (file.Length is <= 0 or > MaxUploadBytes || !file.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            return BadRequest("Upload a clutter ZIP up to 1 GiB.");
        await using var connection = await OpenAsync(cancellationToken);
        if (datasetId.HasValue)
        {
            await using var check = Command(connection, null,
                "SELECT id FROM clutter_datasets WHERE id=@id AND user_id=@owner;",
                ("@id", datasetId.Value), ("@owner", Owner));
            if (await check.ExecuteScalarAsync(cancellationToken) == null) return NotFound();
        }
        await using var input = file.OpenReadStream();
        var id = await storage.QueueAsync(connection, Owner, datasetId, input, cancellationToken);
        return AcceptedAtAction(nameof(GetImport), new { id }, new { id, status = "queued" });
    }

    [HttpGet("clutter/imports/{id}")]
    public async Task<IActionResult> GetImport(string id, CancellationToken cancellationToken)
    {
        if (Owner == 0) return Unauthorized();
        if (!Guid.TryParseExact(id, "N", out _)) return NotFound();
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(connection, null, """
            SELECT status, message, result_json FROM clutter_imports WHERE id=@id AND user_id=@owner;
            """, ("@id", id), ("@owner", Owner));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return NotFound();
        return Ok(new { id, status = reader.GetString(0), message = reader.IsDBNull(1) ? null : reader.GetString(1),
            layers = reader.IsDBNull(2) ? (JsonElement?)null : ParseJson(reader.GetString(2)) });
    }

    [HttpGet("clutter/datasets")]
    public async Task<IActionResult> GetDatasets(CancellationToken cancellationToken)
    {
        if (Owner == 0) return Unauthorized();
        await using var connection = await OpenAsync(cancellationToken);
        var region = RfPlanningModelController.GetDatabaseRegion(connection, configuration);
        await using var command = Command(connection, null, """
            SELECT d.id, d.name, d.priority, v.id, v.source_name, v.resolution_m, v.metadata
            FROM clutter_datasets d JOIN clutter_dataset_versions v ON v.id=d.active_version_id
            WHERE d.user_id=@owner ORDER BY d.priority DESC, d.id;
            """, ("@owner", Owner));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var results = new List<object>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var datasetId = reader.GetInt64(0);
            results.Add(new { id = datasetId, name = reader.GetString(1), priority = reader.GetInt32(2),
                activeVersionId = reader.GetInt64(3), sourceName = reader.GetString(4),
                resolutionM = reader.GetDouble(5), metadata = ParseJson(reader.GetString(6)),
                mapUrl = Url.Action(nameof(GetDatasetMap), new { datasetId, region }),
                previewUrl = Url.Action(nameof(GetDatasetPreview), new { datasetId, region }) });
        }
        return Ok(results);
    }

    [HttpGet("clutter/datasets/{datasetId:long}/map")]
    public async Task<IActionResult> GetDatasetMap(long datasetId, CancellationToken cancellationToken)
    {
        if (Owner == 0) return Unauthorized();
        await using var connection = await OpenAsync(cancellationToken);
        var layer = await FindDatasetLayerAsync(connection, datasetId, cancellationToken);
        if (layer == null) return NotFound();
        var region = RfPlanningModelController.GetDatabaseRegion(connection, configuration);
        return Ok(new
        {
            datasetId,
            name = layer.Name,
            activeVersionId = layer.VersionId,
            bounds = layer.Metadata.GetProperty("bounds"),
            boundsCrs = "EPSG:4326",
            previewUrl = Url.Action(nameof(GetDatasetPreview), new { datasetId, region }),
            tileUrlTemplate = Url.Action(nameof(GetDatasetTile), new { datasetId, z = "ZOOM", x = "COL", y = "ROW", region })!
                .Replace("/ZOOM/COL/ROW.png", "/{z}/{x}/{y}.png", StringComparison.Ordinal)
        });
    }

    [HttpGet("clutter/datasets/{datasetId:long}/preview.png")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> GetDatasetPreview(long datasetId, CancellationToken cancellationToken)
    {
        if (Owner == 0) return Unauthorized();
        await using var connection = await OpenAsync(cancellationToken);
        var layer = await FindDatasetLayerAsync(connection, datasetId, cancellationToken);
        if (layer == null) return NotFound();
        var bounds = RasterBounds(layer.Metadata);
        const double world = 20037508.342789244;
        static double MercatorY(double latitude)
        {
            var radians = Math.Clamp(latitude, -85.05112878, 85.05112878) * Math.PI / 180;
            return 6378137 * Math.Asinh(Math.Tan(radians));
        }
        var south = MercatorY(bounds.MinY);
        var north = MercatorY(bounds.MaxY);
        if (south >= north) return UnprocessableEntity("This dataset is outside the Web Mercator map extent.");
        return await RenderClutterAsync(connection,
            [bounds.MinX * world / 180, south, bounds.MaxX * world / 180, north],
            [layer], [], preview: true, cancellationToken);
    }

    [HttpGet("clutter/datasets/{datasetId:long}/tiles/{z}/{x}/{y}.png")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> GetDatasetTile(long datasetId, int z, int x, int y, CancellationToken cancellationToken)
    {
        if (Owner == 0) return Unauthorized();
        if (!IsValidTile(z, x, y)) return NotFound();
        await using var connection = await OpenAsync(cancellationToken);
        var layer = await FindDatasetLayerAsync(connection, datasetId, cancellationToken);
        if (layer == null) return NotFound();
        var tile = TileBounds(z, x, y);
        if (!RasterBounds(layer.Metadata).Intersects(tile.Geographic)) return File(EmptyTile, "image/png");
        return await RenderClutterAsync(connection, tile.Mercator, [layer], [], preview: false, cancellationToken);
    }

    [HttpPatch("clutter/datasets/{id:long}")]
    public async Task<IActionResult> UpdateDataset(long id, DatasetSettings settings, CancellationToken cancellationToken)
    {
        if (Owner == 0) return Unauthorized();
        var name = settings.Name?.Trim();
        if (string.IsNullOrWhiteSpace(name) || name.Length > 200)
            return BadRequest("Provide a dataset name up to 200 characters.");
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(connection, null, """
            UPDATE clutter_datasets SET name=@name, priority=@priority WHERE id=@id AND user_id=@owner;
            """, ("@name", name), ("@priority", settings.Priority), ("@id", id), ("@owner", Owner));
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0 ? NoContent() : NotFound();
    }

    [HttpGet("projects/{projectId:long}/clutter")]
    public async Task<IActionResult> GetProjectClutter(long projectId, [FromQuery] string? bounds, CancellationToken cancellationToken)
    {
        if (Owner == 0) return Unauthorized();
        await using var connection = await OpenAsync(cancellationToken);
        if (!await CanAccessProjectAsync(connection, projectId, cancellationToken)) return NotFound();
        var area = await ReadAreaAsync(connection, projectId, bounds, cancellationToken);
        if (area == null) return BadRequest("Provide project bounds as west,south,east,north.");
        var layers = await MatchLayersAsync(connection, area, cancellationToken);
        var region = RfPlanningModelController.GetDatabaseRegion(connection, configuration);
        var tileUrlTemplate = Url.Action(nameof(GetClutterTile), new { projectId, z = "ZOOM", x = "COL", y = "ROW", bounds, region })!
            .Replace("/ZOOM/COL/ROW.png", "/{z}/{x}/{y}.png", StringComparison.Ordinal);
        return Ok(new { projectId, tileUrlTemplate, layers = layers.Select(layer => new
        {
            layer.VersionId, layer.DatasetId, layer.Name, layer.Priority, layer.Metadata
        }) });
    }

    [HttpGet("projects/{projectId:long}/clutter/tiles/{z}/{x}/{y}.png")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> GetClutterTile(long projectId, int z, int x, int y, [FromQuery] string? bounds,
        [FromQuery(Name = "class")] string[]? classes,
        CancellationToken cancellationToken)
    {
        if (Owner == 0) return Unauthorized();
        if (!IsValidTile(z, x, y)) return NotFound();
        if (classes is { Length: > 64 } || classes?.Any(name => string.IsNullOrWhiteSpace(name) || name.Length > 200) == true)
            return BadRequest("Invalid clutter class filter.");
        await using var connection = await OpenAsync(cancellationToken);
        if (!await CanAccessProjectAsync(connection, projectId, cancellationToken)) return NotFound();
        var area = await ReadAreaAsync(connection, projectId, bounds, cancellationToken);
        if (area == null) return BadRequest("Provide project bounds as west,south,east,north.");
        var tile = TileBounds(z, x, y);
        var intersection = area.Shape.Intersection(new GeometryFactory().ToGeometry(tile.Geographic));
        var layers = intersection.IsEmpty ? [] : await MatchLayersAsync(connection, new(intersection, area.Shapes), cancellationToken);
        if (layers.Count == 0)
            return File(EmptyTile, "image/png");
        return await RenderClutterAsync(connection, tile.Mercator, layers, area.Shapes, preview: false, cancellationToken, classes);
    }

    [HttpGet("projects/{projectId:long}/clutter/statistics")]
    public async Task<IActionResult> GetProjectClutterStatistics(long projectId, [FromQuery] string? bounds,
        CancellationToken cancellationToken)
    {
        if (Owner == 0) return Unauthorized();
        await using var connection = await OpenAsync(cancellationToken);
        if (!await CanAccessProjectAsync(connection, projectId, cancellationToken)) return NotFound();
        var area = await ReadAreaAsync(connection, projectId, bounds, cancellationToken);
        if (area == null) return BadRequest("Provide project bounds as west,south,east,north.");
        var layers = await MatchLayersAsync(connection, area, cancellationToken);
        var manifest = new
        {
            areas = area.Shapes,
            layers = layers.Select(layer => new
            {
                path = storage.PathFor(connection, layer.RasterKey),
                palette = layer.Metadata.GetProperty("palette"),
                categories = layer.Metadata.TryGetProperty("categories", out var categories)
                    ? categories : JsonSerializer.SerializeToElement(Array.Empty<string>()),
                resolutionM = layer.Metadata.GetProperty("resolutionM")
            }).ToList()
        };
        try { return Ok(await storage.GetStatisticsAsync(connection, manifest, cancellationToken)); }
        catch (InvalidDataException) { return StatusCode(503, "Clutter statistics are temporarily unavailable."); }
    }

    [HttpPost("antenna-patterns")]
    [RequestSizeLimit(2_200_000), RequestFormLimits(MultipartBodyLengthLimit = 2_100_000)]
    public async Task<IActionResult> UploadAntenna([FromForm] IFormFile file, [FromForm] string? name,
        CancellationToken cancellationToken)
    {
        if (Owner == 0) return Unauthorized();
        name = string.IsNullOrWhiteSpace(name) ? Path.GetFileNameWithoutExtension(file.FileName) : name.Trim();
        if (name.Length is 0 or > 200 || file.Length is <= 0 or > 2_000_000)
            return BadRequest("Provide a name and an antenna pattern file up to 2 MB.");
        var patterns = new List<(string Name, string Data)>();
        try
        {
            await using var input = file.OpenReadStream();
            if (file.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                using var archive = new ZipArchive(input, ZipArchiveMode.Read);
                var entries = archive.Entries.Where(entry => entry.Name.Length > 0).ToList();
                if (entries.Count is 0 or > 128 || entries.Any(entry => entry.Length > 2_000_000) ||
                    entries.Sum(entry => entry.Length) > 16_000_000)
                    return BadRequest("ZIP must contain 1–128 patterns and at most 16 MB of extracted data.");
                foreach (var entry in entries)
                {
                    using var reader = new StreamReader(entry.Open());
                    var buffer = new char[(int)entry.Length + 1];
                    var length = await reader.ReadBlockAsync(buffer, cancellationToken);
                    if (length == buffer.Length) throw new InvalidDataException();
                    var parts = entry.FullName.Replace('\\', '/').Split('/');
                    var model = parts.Length > 1 ? parts[^2] : null;
                    var label = string.Join(" / ", new[] { model, Path.GetFileNameWithoutExtension(entry.Name) }.Where(x => !string.IsNullOrWhiteSpace(x)));
                    if (label.Length is 0 or > 200) throw new InvalidDataException();
                    patterns.Add((label, ParseAntenna(new string(buffer, 0, length))));
                }
            }
            else
            {
                using var reader = new StreamReader(input);
                patterns.Add((name, ParseAntenna(await reader.ReadToEndAsync(cancellationToken))));
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or XmlException or FormatException)
        {
            return BadRequest("Upload valid PAP, MSI or JSON antenna patterns, individually or in a ZIP.");
        }
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var ids = new List<long>();
        foreach (var pattern in patterns.OrderBy(pattern => pattern.Data, StringComparer.Ordinal))
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(pattern.Data));
            await using var command = Command(connection, transaction, """
            INSERT INTO antenna_patterns (user_id, name, content_hash, pattern) VALUES (@owner, @name, @hash, @pattern)
            ON DUPLICATE KEY UPDATE id=LAST_INSERT_ID(id);
            """, ("@owner", Owner), ("@name", pattern.Name), ("@hash", hash), ("@pattern", pattern.Data));
            await command.ExecuteNonQueryAsync(cancellationToken);
            ids.Add(command.LastInsertedId);
        }
        await transaction.CommitAsync(cancellationToken);
        return Ok(new { id = ids.Count == 1 ? (long?)ids[0] : null, ids = ids.Distinct(), files = patterns.Count });
    }

    [HttpGet("antenna-patterns")]
    public async Task<IActionResult> GetAntennas(CancellationToken cancellationToken)
    {
        if (Owner == 0) return Unauthorized();
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(connection, null,
            "SELECT id, name FROM antenna_patterns WHERE user_id=@owner ORDER BY name, id;", ("@owner", Owner));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var results = new List<object>();
        while (await reader.ReadAsync(cancellationToken))
            results.Add(new { id = reader.GetInt64(0), name = reader.GetString(1) });
        return Ok(results);
    }

    [HttpGet("antenna-patterns/{id:long}")]
    public async Task<IActionResult> GetAntenna(long id, CancellationToken cancellationToken)
    {
        if (Owner == 0) return Unauthorized();
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(connection, null, """
            SELECT name, pattern FROM antenna_patterns WHERE id=@id AND user_id=@owner;
            """, ("@id", id), ("@owner", Owner));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? Ok(new { id, name = reader.GetString(0), pattern = ParseJson(reader.GetString(1)) }) : NotFound();
    }

    [HttpPost("projects/{projectId:long}/prediction-runs"), RequestSizeLimit(131072)]
    public async Task<IActionResult> PreparePrediction(long projectId, RunRequest request, CancellationToken cancellationToken)
    {
        if (Owner == 0) return Unauthorized();
        if (!ResourceAccess.IsSuperAdmin(User) &&
            !await license.HasFeatureAccessAsync(Owner, LicenseFeatureService.FeatureRunPrediction, ct: cancellationToken))
            return Forbid();
        if (request.Parameters.ValueKind is not (JsonValueKind.Object or JsonValueKind.Undefined))
            return BadRequest("Prediction parameters must be a JSON object.");
        await using var connection = await OpenAsync(cancellationToken);
        if (!await CanAccessProjectAsync(connection, projectId, cancellationToken)) return NotFound();
        var area = await ReadAreaAsync(connection, projectId, request.Bounds, cancellationToken);
        if (area == null) return BadRequest("Provide project bounds as west,south,east,north.");
        var layers = await MatchLayersAsync(connection, area, cancellationToken);
        var id = Guid.NewGuid().ToString("N");
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var run = Command(connection, transaction, """
            INSERT INTO prediction_runs (id, user_id, project_id, antenna_pattern_id, parameters_json, area_wkt)
            SELECT @id, @owner, @project, @antenna, @parameters, @area
            WHERE @antenna IS NULL OR EXISTS (
                SELECT 1 FROM antenna_patterns a WHERE a.id=@antenna AND a.user_id=@owner
            );
            """, ("@id", id), ("@owner", Owner), ("@project", projectId), ("@antenna", request.AntennaPatternId),
            ("@parameters", request.Parameters.ValueKind == JsonValueKind.Undefined ? "{}" : request.Parameters.GetRawText()),
            ("@area", area.Shape.AsText()));
        if (await run.ExecuteNonQueryAsync(cancellationToken) == 0) return NotFound("Antenna pattern was not found.");
        for (var precedence = 0; precedence < layers.Count; precedence++)
        {
            await using var pin = Command(connection, transaction, """
                INSERT INTO prediction_run_clutter (run_id, version_id, precedence)
                VALUES (@id, @version, @precedence);
                """, ("@id", id), ("@version", layers[precedence].VersionId), ("@precedence", precedence));
            await pin.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        var region = RfPlanningModelController.GetDatabaseRegion(connection, configuration);
        return Ok(new { id, projectId, request.AntennaPatternId, region, clutterVersionIds = layers.Select(layer => layer.VersionId) });
    }

    private async Task<MySqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new MySqlConnection(provider.GetConnectionString());
        try
        {
            await connection.OpenAsync(cancellationToken);
            await storage.EnsureSchemaAsync(connection, cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private async Task<bool> CanAccessProjectAsync(MySqlConnection connection, long projectId, CancellationToken cancellationToken)
    {
        await using var command = Command(connection, null, """
            SELECT id FROM tbl_project WHERE id=@project AND (@super OR company_id=@company) LIMIT 1;
            """, ("@project", projectId), ("@super", ResourceAccess.IsSuperAdmin(User)), ("@company", ResourceAccess.CompanyId(User)));
        return await command.ExecuteScalarAsync(cancellationToken) != null;
    }

    private static async Task<ProjectArea?> ReadAreaAsync(MySqlConnection connection, long projectId, string? bounds,
        CancellationToken cancellationToken)
    {
        var factory = new GeometryFactory();
        var readerWkt = new WKTReader();
        var areas = new List<Polygon>();
        await using var command = Command(connection, null, """
            SELECT ST_AsText(region, 'axis-order=long-lat') FROM map_regions
            WHERE tbl_project_id=@project AND status=1 AND region IS NOT NULL;
            """, ("@project", projectId));
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
                try { AddPolygons(readerWkt.Read(reader.GetString(0))); }
                catch (ParseException) { }
        if (areas.Count == 0 && TryBounds(bounds) is { } fallback)
            areas.Add((Polygon)factory.ToGeometry(fallback));
        if (areas.Count == 0)
        {
            await using var sites = Command(connection, null, """
                SELECT MIN(longitude), MAX(longitude), MIN(latitude), MAX(latitude) FROM site_prediction
                WHERE tbl_project_id=@project AND latitude BETWEEN -90 AND 90 AND longitude BETWEEN -180 AND 180;
                """, ("@project", projectId));
            await using var siteBounds = await sites.ExecuteReaderAsync(cancellationToken);
            if (await siteBounds.ReadAsync(cancellationToken) && !siteBounds.IsDBNull(0))
            {
                var envelope = new Envelope(siteBounds.GetDouble(0), siteBounds.GetDouble(1), siteBounds.GetDouble(2), siteBounds.GetDouble(3));
                envelope.ExpandBy(envelope.Width == 0 ? 0.001 : 0, envelope.Height == 0 ? 0.001 : 0);
                envelope = envelope.Intersection(new Envelope(-180, 180, -90, 90));
                if (envelope.Width > 0 && envelope.Height > 0)
                    areas.Add((Polygon)factory.ToGeometry(envelope));
            }
        }
        if (areas.Count == 0) return null;
        var shape = factory.CreateMultiPolygon(areas.ToArray()).Union();
        return new(shape, areas.Select(area => new
        {
            type = "Polygon",
            coordinates = Enumerable.Range(-1, area.NumInteriorRings + 1)
                .Select(index => (index < 0 ? area.ExteriorRing : area.GetInteriorRingN(index)).Coordinates
                    .Select(point => new[] { point.X, point.Y }))
        }).Cast<object>().ToList());

        void AddPolygons(Geometry geometry)
        {
            if (geometry.IsEmpty) return;
            if (geometry is Polygon polygon && polygon.IsValid) areas.Add(polygon);
            else if (geometry is MultiPolygon)
                for (var i = 0; i < geometry.NumGeometries; i++) AddPolygons(geometry.GetGeometryN(i));
        }
    }

    private async Task<List<Layer>> MatchLayersAsync(MySqlConnection connection, ProjectArea area,
        CancellationToken cancellationToken)
    {
        var factory = new GeometryFactory();
        var envelope = area.Shape.EnvelopeInternal.Intersection(new Envelope(-179.999999999, 180, -90, 90));
        if (envelope.IsNull) return [];
        await using var command = Command(connection, null, """
            SELECT v.id, d.id, d.name, d.priority, v.raster_key, v.metadata
            FROM clutter_dataset_versions v JOIN clutter_datasets d ON d.active_version_id=v.id
            WHERE v.user_id=@owner AND d.user_id=@owner
              AND MBRIntersects(v.coverage, ST_GeomFromText(@coverage, 4326, 'axis-order=long-lat'))
            ORDER BY d.priority DESC, d.id DESC;
            """, ("@owner", Owner), ("@coverage", factory.ToGeometry(envelope).AsText()));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var results = new List<Layer>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var metadata = ParseJson(reader.GetString(5));
            if (area.Shape.Intersects(factory.ToGeometry(RasterBounds(metadata))))
                results.Add(new(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetInt32(3), reader.GetString(4), metadata));
        }
        return results;
    }

    private async Task<Layer?> FindDatasetLayerAsync(MySqlConnection connection, long datasetId,
        CancellationToken cancellationToken)
    {
        await using var command = Command(connection, null, """
            SELECT v.id, d.id, d.name, d.priority, v.raster_key, v.metadata
            FROM clutter_datasets d JOIN clutter_dataset_versions v ON v.id=d.active_version_id
            WHERE d.id=@id AND d.user_id=@owner AND v.user_id=@owner;
            """, ("@id", datasetId), ("@owner", Owner));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new Layer(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetInt32(3),
                reader.GetString(4), ParseJson(reader.GetString(5))) : null;
    }

    private async Task<IActionResult> RenderClutterAsync(MySqlConnection connection, double[] bounds,
        IReadOnlyList<Layer> layers, IReadOnlyList<object> areas, bool preview, CancellationToken cancellationToken,
        string[]? classes = null)
    {
        var manifest = new
        {
            bounds, areas, preview, classes,
            layers = layers.Select(layer => new { path = storage.PathFor(connection, layer.RasterKey),
                palette = layer.Metadata.GetProperty("palette"),
                categories = layer.Metadata.TryGetProperty("categories", out var categories)
                    ? categories : JsonSerializer.SerializeToElement(Array.Empty<string>()) }).ToList()
        };
        try { return File(await storage.RenderAsync(connection, manifest, cancellationToken), "image/png"); }
        catch (InvalidDataException) { return StatusCode(503, "The clutter image is temporarily unavailable."); }
    }

    private static Envelope RasterBounds(JsonElement metadata)
    {
        var bounds = metadata.GetProperty("bounds");
        return new(bounds[0].GetDouble(), bounds[2].GetDouble(), bounds[1].GetDouble(), bounds[3].GetDouble());
    }

    private static bool IsValidTile(int z, int x, int y) =>
        z is >= 0 and <= 22 && x >= 0 && y >= 0 && x < (1 << z) && y < (1 << z);

    private static Envelope? TryBounds(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var parts = value.Split(',');
        var points = new double[4];
        if (parts.Length != 4 || !parts.Select((part, i) =>
            double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out points[i]) && double.IsFinite(points[i]))
            .All(valid => valid)) return null;
        return points[0] is >= -180 && points[2] is <= 180 && points[1] is >= -90 && points[3] is <= 90 &&
            points[0] < points[2] && points[1] < points[3] ? new Envelope(points[0], points[2], points[1], points[3]) : null;
    }

    private static (double[] Mercator, Envelope Geographic) TileBounds(int z, int x, int y)
    {
        const double world = 20037508.342789244;
        var span = 2 * world / (1 << z);
        var west = -world + x * span;
        var north = world - y * span;
        var east = west + span;
        var south = north - span;
        static double Latitude(double y) => Math.Atan(Math.Sinh(y / 6378137)) * 180 / Math.PI;
        return ([west, south, east, north], new Envelope(west / world * 180, east / world * 180, Latitude(south), Latitude(north)));
    }

    private static string ParseAntenna(string input)
    {
        if (input.TrimStart().StartsWith('<'))
            return ParsePap(input);
        var horizontal = new List<double[]>();
        var vertical = new List<double[]>();
        var metadata = new SortedDictionary<string, string>(StringComparer.Ordinal);
        if (input.TrimStart().StartsWith('{'))
        {
            var parsed = ParseJson(input);
            ReadPlane("horizontal", horizontal);
            ReadPlane("vertical", vertical);
            if (parsed.TryGetProperty("metadata", out var fields) && fields.ValueKind == JsonValueKind.Object)
                foreach (var field in fields.EnumerateObject())
                    metadata[field.Name] = field.Value.ToString();

            void ReadPlane(string name, List<double[]> points)
            {
                if (!parsed.TryGetProperty(name, out var plane) || plane.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException();
                foreach (var row in plane.EnumerateArray())
                {
                    if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() != 2 ||
                        row[0].ValueKind != JsonValueKind.Number || row[1].ValueKind != JsonValueKind.Number)
                        throw new InvalidDataException();
                    points.Add([row[0].GetDouble(), row[1].GetDouble()]);
                }
            }
        }
        else
        {
            List<double[]>? plane = null;
            var remaining = 0;
            foreach (var line in input.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var parts = line.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length != 2) continue;
                var label = parts[0].ToUpperInvariant();
                if (remaining == 0 && label is "HORIZONTAL" or "VERTICAL")
                {
                    plane = label == "HORIZONTAL" ? horizontal : vertical;
                    if (plane.Count != 0 || !int.TryParse(parts[1], out remaining) || remaining is <= 0 or > 3600)
                        throw new InvalidDataException();
                }
                else if (remaining > 0)
                {
                    if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var angle) ||
                        !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var loss))
                        throw new InvalidDataException();
                    plane!.Add([angle, loss]);
                    remaining--;
                }
                else metadata[label] = parts[1].Trim();
            }
            if (remaining != 0) throw new InvalidDataException();
        }
        foreach (var plane in new[] { horizontal, vertical })
        {
            if (plane.Count is 0 or > 3600 || plane.Any(point => !double.IsFinite(point[0]) ||
                !double.IsFinite(point[1]) || point[0] is < -360 or > 360))
                throw new InvalidDataException();
            plane.Sort((left, right) => left[0].CompareTo(right[0]));
            if (plane.Select(point => point[0]).Distinct().Count() != plane.Count) throw new InvalidDataException();
        }
        return JsonSerializer.Serialize(new { metadata, horizontal, vertical });
    }

    private static string ParsePap(string input)
    {
        using var reader = XmlReader.Create(new StringReader(input), new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 2_000_000
        });
        var root = XDocument.Load(reader).Root;
        if (root == null || root.Name.LocalName != "AntennaPatterns") throw new InvalidDataException();
        var ns = root.Name.Namespace;
        var horizontalPlanes = ReadPlanes("Horizontal", "Inclination");
        var verticalPlanes = ReadPlanes("Vertical", "Orientation");
        return JsonSerializer.Serialize(new
        {
            format = "pap", valueType = "relativeGainDb",
            horizontal = horizontalPlanes[0].points, vertical = verticalPlanes[0].points,
            horizontalPlanes = horizontalPlanes.Select(plane => new { inclinationDeg = plane.offset, plane.points }),
            verticalPlanes = verticalPlanes.Select(plane => new { orientationDeg = plane.offset, plane.points })
        });

        (double offset, double[][] points)[] ReadPlanes(string axis, string offsetName)
        {
            var elements = root.Element(ns + (axis + "Patterns"))?.Elements(ns + (axis + "Pattern")).ToArray();
            if (elements == null || elements.Length is 0 or > 64) throw new InvalidDataException();
            return elements.Select(element =>
            {
                double Number(string key) => ParseNumber(element.Element(ns + key)?.Value);
                var start = Number("StartAngle");
                var end = Number("EndAngle");
                var step = Number("Step");
                var offset = Number(offsetName);
                var gains = (element.Element(ns + "Gains")?.Value ?? "").Split(';', StringSplitOptions.TrimEntries);
                if (gains.Length is 0 or > 3600 || step <= 0 || start < -360 || end > 360 ||
                    Math.Abs(start + (gains.Length - 1) * step - end) > 0.000001)
                    throw new InvalidDataException();
                return (offset, gains.Select((gain, index) => new[] { start + index * step, ParseNumber(gain) }).ToArray());
            }).ToArray();
        }

        static double ParseNumber(string? value) =>
            double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number)
                ? number : throw new InvalidDataException();
    }

    internal static JsonElement ParseJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    public sealed record DatasetSettings(string Name, int Priority);
    public sealed record RunRequest(long? AntennaPatternId, string? Bounds, JsonElement Parameters);
    private sealed record ProjectArea(Geometry Shape, List<object> Shapes);
    private sealed record Layer(long VersionId, long DatasetId, string Name, int Priority, string RasterKey, JsonElement Metadata);
    private static readonly byte[] EmptyTile = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGNgYGBgAAAABQABpfZFQAAAAABJRU5ErkJggg==");
}
