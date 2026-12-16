using Microsoft.AspNetCore.Mvc;
using MySqlConnector;
using SignalTracker.Security;
using SignalTracker.Services;
using static SignalTracker.Services.RfPlanningStorage;

namespace SignalTracker.Controllers;

[ApiController, PythonBridgeAuthorize, Route("api/PythonBridge/rf-planning")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class RfPlanningModelController(IConfiguration configuration, RfPlanningStorage storage) : ControllerBase
{
    [HttpGet("{runId}")]
    public async Task<IActionResult> GetRun(string runId, [FromQuery] string region, CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(runId, "N", out _) || CreateConnection(region) is not { } connection) return NotFound();
        await using var ownedConnection = connection;
        await connection.OpenAsync(cancellationToken);
        await storage.EnsureSchemaAsync(connection, cancellationToken);
        await using var header = Command(connection, null, """
            SELECT r.project_id, r.parameters_json, r.area_wkt, a.pattern
            FROM prediction_runs r LEFT JOIN antenna_patterns a ON a.id=r.antenna_pattern_id AND a.user_id=r.user_id
            WHERE r.id=@run;
            """, ("@run", runId));
        long projectId;
        string parameters, area;
        string? antenna;
        await using (var reader = await header.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken)) return NotFound();
            projectId = reader.GetInt64(0);
            parameters = reader.GetString(1);
            area = reader.GetString(2);
            antenna = reader.IsDBNull(3) ? null : reader.GetString(3);
        }
        await using var query = Command(connection, null, """
            SELECT v.id, v.metadata FROM prediction_run_clutter p
            JOIN clutter_dataset_versions v ON v.id=p.version_id
            JOIN prediction_runs r ON r.id=p.run_id AND r.user_id=v.user_id
            WHERE p.run_id=@run ORDER BY p.precedence;
            """, ("@run", runId));
        await using var layers = await query.ExecuteReaderAsync(cancellationToken);
        var clutter = new List<object>();
        while (await layers.ReadAsync(cancellationToken))
        {
            var versionId = layers.GetInt64(0);
            clutter.Add(new { versionId, metadata = RfPlanningController.ParseJson(layers.GetString(1)),
                rasterUrl = Url.Action(nameof(GetRaster), new { runId, versionId, region }) });
        }
        return Ok(new { id = runId, projectId, areaWkt = area, parameters = RfPlanningController.ParseJson(parameters),
            antenna = antenna == null ? (System.Text.Json.JsonElement?)null : RfPlanningController.ParseJson(antenna), clutter });
    }

    [HttpGet("{runId}/clutter/{versionId:long}")]
    [HttpHead("{runId}/clutter/{versionId:long}")]
    public async Task<IActionResult> GetRaster(string runId, long versionId, [FromQuery] string region,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(runId, "N", out _) || CreateConnection(region) is not { } connection) return NotFound();
        await using var ownedConnection = connection;
        await connection.OpenAsync(cancellationToken);
        await storage.EnsureSchemaAsync(connection, cancellationToken);
        await using var command = Command(connection, null, """
            SELECT v.raster_key FROM prediction_run_clutter p
            JOIN clutter_dataset_versions v ON v.id=p.version_id
            JOIN prediction_runs r ON r.id=p.run_id AND r.user_id=v.user_id
            WHERE p.run_id=@run AND p.version_id=@version;
            """, ("@run", runId), ("@version", versionId));
        if (await command.ExecuteScalarAsync(cancellationToken) is not string key) return NotFound();
        var path = storage.PathFor(connection, key);
        return System.IO.File.Exists(path)
            ? PhysicalFile(path, "image/tiff", enableRangeProcessing: true) : NotFound();
    }

    private MySqlConnection? CreateConnection(string region)
    {
        var connectionName = RegionAccess.Normalize(region) switch
        {
            "IN" => "MySqlConnection",
            "TW" => "MySqlConnection2",
            _ => null
        };
        if (connectionName == null || configuration.GetConnectionString(connectionName) is not { Length: > 0 } settings)
            return null;
        return new MySqlConnection(MySqlConnectionStringHelper.EnsureZeroDateTimeHandling(settings));
    }

    internal static string GetDatabaseRegion(MySqlConnection connection, IConfiguration configuration)
    {
        var taiwan = new MySqlConnectionStringBuilder(configuration.GetConnectionString("MySqlConnection2") ?? "");
        return string.Equals(connection.DataSource, taiwan.Server, StringComparison.OrdinalIgnoreCase) &&
            new MySqlConnectionStringBuilder(connection.ConnectionString).Port == taiwan.Port &&
            string.Equals(connection.Database, taiwan.Database, StringComparison.Ordinal) ? "TW" : "IN";
    }
}
