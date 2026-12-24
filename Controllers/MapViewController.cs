using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;     // for Regex
using System.Collections.Concurrent;
using System.Security.Cryptography;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

using Newtonsoft.Json;

using SignalTracker.Helper;
using SignalTracker.Models;
using SignalTracker.Security;

using System.Data;          // ConnectionState, DbType, etc.
using System.Data.Common;   // DbCommand, DbConnection

using TempPoint = SignalTracker.Models.TempPlainDto;
using System.Diagnostics;
using MySqlConnector;
using System.Linq;
using SignalTracker.Services;
using Microsoft.EntityFrameworkCore.Storage;

namespace SignalTracker.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    [Authorize]
    public partial class MapViewController : BaseController
    {
        private const int DiagnosticCallAnalysisVersion = 12;
        private readonly IWebHostEnvironment _env;
        private readonly IHttpContextAccessor _httpContextAccessor;
        private readonly ApplicationDbContext db;
        private readonly CommonFunction cf;
        private readonly RedisService _redis;
        private readonly UserScopeService _userScope;
        private readonly IDbConnectionProvider _connectionProvider;
        private readonly NetworkLogDataService _networkLogData;
        private readonly IConfiguration _configuration;
        private const int MapViewCacheTtlSeconds = 300;
        private static volatile bool SessionHotspotTableEnsured;
        private static volatile bool HotspotTableEnsured;
        private static readonly VersionedNetworkLogCache NetworkLogPages = new(100000);
        private static readonly VersionedNetworkLogCache NetworkLogSummaries = new(256);
        private static readonly string[] MapViewCacheInvalidationPatterns =
        {
            "mapview:*",
            "projectpolygons:*",
            "availablepolygons:*",
            "networklog:v2:*",
            "networklog:v3:*",
            "networklog:v8:*",
            "networklog:v9:*",
            "networklog:v14:*",
            "networklog:v15:*",
            "networklog:v16:*",
            "networklog:v17:*",
            "networklog:v18:*",
            "networklog:v19:*",
            "networklog:v27:*",
            "networklog:v28:*",
            "networklog:v29:*",
            "networklog:v30:*",
            "networklog:v31:*",
            "networklog:v32:*",
            "networklog:v33:*",
            "networklog:v34:*",
            "networklog:v35:*",
            "networklog:v37:*",
            "networklog:v38:*",
            "networklog:v39:*",
            "networklog:v40:*",
            "networklog:v41:*",
            "networklog:v42:*",
            "networklog:v43:*",
            "networklog:v44:*",
            "networklog:v45:*",
            "networklog:v46:*",
            "latlon:dist:*",
            "n78_simple_kpi:*",
            "n78_neighbours:*",
            "handover_target_observations:*",
            "daterangelog:*"
        };

        public MapViewController(ApplicationDbContext context, IHttpContextAccessor httpContextAccessor, IWebHostEnvironment env, RedisService redis, UserScopeService userScope, IDbConnectionProvider connectionProvider, NetworkLogDataService networkLogData, IConfiguration configuration)
        {
            db = context;
            _httpContextAccessor = httpContextAccessor;
            _env = env;
            cf = new CommonFunction(context, httpContextAccessor);
            _redis = redis;
            _userScope = userScope;
            _connectionProvider = connectionProvider;
            _networkLogData = networkLogData;
            _configuration = configuration;
        }

        private string BuildMapViewCacheKey(string endpoint, params object?[] parts)
        {
            var tokens = parts.Select(NormalizeCacheKeyPart);
            return $"mapview:{GetProjectListCacheScope()}:{NormalizeCacheKeyPart(endpoint)}:{string.Join(":", tokens)}";
        }

        private async Task<IActionResult?> EnsureSessionDiagnosticDataAsync(List<int> sessionIds, CancellationToken cancellationToken)
        {
            if (sessionIds.Count != 1 || sessionIds[0] <= 0)
                return null;

            var importer = new L3EventController(
                db,
                _httpContextAccessor,
                _env,
                _redis,
                _userScope,
                _connectionProvider,
                _networkLogData,
                _configuration)
            {
                ControllerContext = ControllerContext
            };
            var result = await importer.ImportSessionDiagnosticData(
                sessionIds[0],
                null,
                "Automatic L3/Event import",
                cancellationToken);

            // Existing data is a normal read outcome, not an error for this endpoint.
            if (result is ConflictObjectResult)
                return null;
            if (result is ObjectResult objectResult && objectResult.StatusCode is >= 200 and < 300)
                return null;
            return result;
        }

        private static string BuildSessionIdsCachePart(List<int> sessionIds)
        {
            if (sessionIds.Count == 0)
                return "all";

            var joined = string.Join("-", sessionIds);
            if (joined.Length <= 160)
                return joined;

            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(joined)))
                .ToLowerInvariant();
            return $"{sessionIds.Count}-{hash[..20]}";
        }

        private string GetProjectListCacheScope()
        {
            string? country = null;

            if (HttpContext.Request.Query.TryGetValue("country_code", out var queryCountry))
            {
                country = queryCountry.ToString();
            }

            if (string.IsNullOrWhiteSpace(country) &&
                HttpContext.Request.Headers.TryGetValue("x-country-code", out var headerCountry))
            {
                country = headerCountry.ToString();
            }

            if (string.IsNullOrWhiteSpace(country))
            {
                country = User.FindFirst("country_code")?.Value;
            }

            if (string.IsNullOrWhiteSpace(country) && HttpContext.Session != null)
            {
                country = HttpContext.Session.GetString("country_code");
            }

            return NormalizeCacheKeyPart(string.IsNullOrWhiteSpace(country) ? "IN" : country);
        }

        private static string NormalizeCacheKeyPart(object? value)
        {
            if (value == null)
                return "null";

            if (value is DateTime dt)
                return dt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

            if (value is DateTimeOffset dto)
                return dto.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

            if (value is bool b)
                return b ? "1" : "0";

            if (value is System.Collections.IEnumerable enumerable && value is not string)
            {
                var items = new List<string>();
                foreach (var item in enumerable)
                {
                    items.Add(NormalizeCacheKeyPart(item));
                }

                return items.Count == 0
                    ? "empty"
                    : string.Join(",", items.OrderBy(x => x, StringComparer.Ordinal));
            }

            var text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
            if (string.IsNullOrWhiteSpace(text))
                return "empty";

            return Regex.Replace(text.Trim().ToLowerInvariant(), @"[^a-z0-9_\-\.]+", "_");
        }

        private async Task<T?> TryGetMapViewCacheAsync<T>(string cacheKey) where T : class
        {
            if (_redis?.IsConnected != true)
                return null;

            try
            {
                return await _redis.GetObjectAsync<T>(cacheKey);
            }
            catch
            {
                return null;
            }
        }

        private async Task SetMapViewCacheAsync<T>(string cacheKey, T value, int ttlSeconds = MapViewCacheTtlSeconds) where T : class
        {
            if (_redis?.IsConnected != true)
                return;

            try
            {
                await _redis.SetObjectAsync(cacheKey, value, ttlSeconds);
            }
            catch
            {
                // Best effort only.
            }
        }

        private async Task InvalidateMapViewCachesAsync()
        {
            NetworkLogPages.Invalidate();
            NetworkLogSummaries.Invalidate();
            if (_redis?.IsConnected != true)
                return;

            foreach (var pattern in MapViewCacheInvalidationPatterns)
            {
                try
                {
                    await _redis.DeleteByPatternAsync(pattern);
                }
                catch
                {
                    // Best effort only.
                }
            }
        }

        private static List<T> SliceCachedPage<T>(IReadOnlyList<T> rows, int limit, int offset)
        {
            if (rows.Count == 0)
                return new List<T>();

            var safeOffset = Math.Max(offset, 0);
            if (safeOffset >= rows.Count)
                return new List<T>();

            var safeLimit = Math.Max(limit, 1);
            return rows.Skip(safeOffset).Take(safeLimit).ToList();
        }

        private sealed class CompareSitePredictionCacheRow
        {
            public Dictionary<string, object?> baseline { get; set; } = new(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, object?> optimized { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        }

    
        private static class TechClassifier
        {
            private static readonly HashSet<int> LteTddBands = new HashSet<int>
            { 33,34,35,36,37,38,39,40,41,42,43,44,45,46,47,48 };
            private static readonly HashSet<int> NrCommonBands = new HashSet<int>
            { 1,3,5,7,8,20,28,38,40,41,77,78,79 };
            private static readonly HashSet<int> NrExclusiveBands = new HashSet<int>
            { 77,78,79,257,258,260,261 };

            private static readonly Regex RxNumber = new Regex(@"(?<![A-Za-z])(\d{1,3})(?![A-Za-z])", RegexOptions.Compiled);
            private static readonly Regex RxNR = new Regex(@"\bn\d{1,3}\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
            private static readonly Regex RxLTE = new Regex(@"\b(LTE|4G|B\d{1,3}|Band\s*\d{1,3})\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
            private static readonly Regex RxENDC = new Regex(@"\b(EN-?DC|ENDC)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
            private static readonly Regex RxSA = new Regex(@"\bSA\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
            private static readonly Regex RxNSA = new Regex(@"\bNSA\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
            private static readonly Regex Rx5GHint = new Regex(@"\b(5G|NR|NRARFCN|NSA|EN-?DC|ENDC|N\d{1,3})\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

            public sealed class Result
            {
                public string Generation { get; set; } = "Unknown"; // 2G/3G/4G/5G/Unknown
                public string Radio { get; set; } = "Unknown";      // GSM/WCDMA/LTE/NR/Unknown
                public string Mode { get; set; } = "Unknown";       // FDD/TDD/SA/NSA/Unknown
                public bool Is5G => string.Equals(Generation, "5G", StringComparison.OrdinalIgnoreCase);
                public bool Is4G => string.Equals(Generation, "4G", StringComparison.OrdinalIgnoreCase);
                public bool IsNsa => string.Equals(Mode, "NSA", StringComparison.OrdinalIgnoreCase);
            }

            public static (bool isNr, int? bandNum) ParseBand(string? bandRaw)
            {
                if (string.IsNullOrWhiteSpace(bandRaw)) return (false, null);
                var s = bandRaw.Trim();

                var mNR = RxNR.Match(s);
                if (mNR.Success)
                {
                    if (int.TryParse(mNR.Value.Trim().TrimStart('n','N'), out var n))
                        return (true, n);
                }

                if (RxLTE.IsMatch(s))
                {
                    var m = RxNumber.Match(s);
                    if (m.Success && int.TryParse(m.Groups[1].Value, out var b))
                        return (false, b);
                }

                if (int.TryParse(s, out var justNum))
                    return (false, justNum);

                return (false, null);
            }

            public static Result Classify(string? bandRaw, string? network, string? primaryCellInfo, string? neighborsInfo)
            {
                var (isNr, bandNum) = ParseBand(bandRaw);
                network ??= string.Empty;
                primaryCellInfo ??= string.Empty;
                neighborsInfo ??= string.Empty;
                bool hasLteHint = network.Contains("LTE", StringComparison.OrdinalIgnoreCase)
                    || network.Contains("4G", StringComparison.OrdinalIgnoreCase);
                bool looksLikeNrNumericBand = !isNr
                    && !hasLteHint
                    && !string.IsNullOrWhiteSpace(bandRaw)
                    && int.TryParse(bandRaw.Trim(), out var bandAsNum)
                    && NrCommonBands.Contains(bandAsNum);
                bool isNrExclusiveBand = bandNum.HasValue && NrExclusiveBands.Contains(bandNum.Value);

                bool has5GHint =
                    isNr ||
                    isNrExclusiveBand ||
                    looksLikeNrNumericBand ||
                    network.Contains("5G", StringComparison.OrdinalIgnoreCase) ||
                    network.Contains("NR", StringComparison.OrdinalIgnoreCase) ||
                    network.Contains("NSA", StringComparison.OrdinalIgnoreCase) ||
                    network.Contains("SA", StringComparison.OrdinalIgnoreCase) ||
                    network.Contains("ENDC", StringComparison.OrdinalIgnoreCase) ||
                    Rx5GHint.IsMatch(primaryCellInfo) ||
                    Rx5GHint.IsMatch(neighborsInfo);

                // 5G?
                if (has5GHint)
                {
                    bool hintNSA =
                        RxNSA.IsMatch(network) ||
                        RxNSA.IsMatch(primaryCellInfo) || RxNSA.IsMatch(neighborsInfo) ||
                        RxENDC.IsMatch(primaryCellInfo) || RxENDC.IsMatch(neighborsInfo) ||
                        primaryCellInfo.Contains("LTE", StringComparison.OrdinalIgnoreCase) ||
                        neighborsInfo.Contains("LTE", StringComparison.OrdinalIgnoreCase);

                    return new Result
                    {
                        Generation = "5G",
                        Radio = "NR",
                        Mode = hintNSA ? "NSA" : (RxSA.IsMatch(network) ? "SA" : "SA") // default SA
                    };
                }

                // 4G/LTE?
                if (RxLTE.IsMatch(bandRaw ?? string.Empty)
                    || network.Contains("LTE", StringComparison.OrdinalIgnoreCase)
                    || network.Contains("4G", StringComparison.OrdinalIgnoreCase))
                {
                    var mode = (bandNum.HasValue && LteTddBands.Contains(bandNum.Value)) ? "TDD" : "FDD";
                    return new Result { Generation = "4G", Radio = "LTE", Mode = mode };
                }

                // 3G?
                if (network.Contains("WCDMA", StringComparison.OrdinalIgnoreCase)
                 || network.Contains("HSPA", StringComparison.OrdinalIgnoreCase)
                 || network.Contains("UMTS", StringComparison.OrdinalIgnoreCase)
                 || network.Contains("3G", StringComparison.OrdinalIgnoreCase))
                    return new Result { Generation = "3G", Radio = "WCDMA", Mode = "Unknown" };

                // 2G?
                if (network.Contains("GSM", StringComparison.OrdinalIgnoreCase)
                 || network.Contains("EDGE", StringComparison.OrdinalIgnoreCase)
                 || network.Contains("2G", StringComparison.OrdinalIgnoreCase))
                    return new Result { Generation = "2G", Radio = "GSM", Mode = "Unknown" };

                return new Result();
            }

            internal static object Classify(string? band, string? network, string? primary_cell_info_1)
            {
                throw new NotImplementedException();
            }
        }

        

        public class UserModel
        {
            public string name { get; set; } = string.Empty;
                public string mobile { get; set; } = string.Empty;
                public string make { get; set; } = string.Empty;
                public string model { get; set; } = string.Empty;
                public string os { get; set; } = string.Empty;
            public string operator_name { get; set; } = string.Empty;
            public string? device_id { get; set; }
            public string? gcm_id { get; set; }
            public int? company_id { get; set; }
        }

        [HttpPost, AllowAnonymous, PublicApiKey, Route("user_signup")]
        [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("PublicApi")]
        public async Task<JsonResult> user_signup([FromBody] UserModel model)
        {
            var message = new ReturnAPIResponse();
            try
            {
                if (model == null)
                {
                    message.Status = 0; message.Message = "Invalid request.";
                    return Json(message);
                }

                if (!string.IsNullOrEmpty(model.device_id))
                {
                    var existingByDevice = await db.tbl_user.AsNoTracking()
                        .FirstOrDefaultAsync(u => u.device_id == model.device_id);
                    if (existingByDevice != null)
                    {
                        message.Status = 1;
                        message.Message = "This device is already registered as - " + existingByDevice.name;
                        message.Data = new { userid = existingByDevice.id };
                        return Json(message);
                    }
                }

                var existingUser = await db.tbl_user.AsNoTracking()
                    .FirstOrDefaultAsync(u => u.mobile == model.mobile && u.make == model.make);
                if (existingUser != null)
                {
                    message.Status = 1;
                    message.Message = "User already exists.";
                    message.Data = new { userid = existingUser.id };
                    return Json(message);
                }

                var newUser = new tbl_user
                {
                    name = model.name,
                    mobile = model.mobile,
                    make = model.make,
                    model = model.model,
                    os = model.os,
                    operator_name = model.operator_name,
                    device_id = model.device_id,
                    gcm_id = model.gcm_id,
                    company_id = model.company_id
                };

                db.tbl_user.Add(newUser);
                await db.SaveChangesAsync();
                await new ThresholdDefaultsService(db).EnsureForUserAsync(newUser.id);

                message.Status = 1;
                message.Message = "User saved successfully.";
                message.Data = new { userid = newUser.id };
            }
            catch (Exception ex)
            {
                message.Status = 0; message.Message = "Error: " + SafeException.Get(ex);
            }
            return Json(message);
        }

        public class SessionStartModel
        {
            public int userid { get; set; }
            public string start_time { get; set; } = string.Empty;
            public string type { get; set; } = "Drive";
            public string? notes { get; set; }
        }

        [HttpPost, AllowAnonymous, PublicApiKey, Route("start_session")]
        [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("PublicApi")]
        public async Task<JsonResult> start_session([FromBody] SessionStartModel model)
        {
            var message = new ReturnAPIResponse();
            try
            {
                var ci = CultureInfo.InvariantCulture;
                var newSess = new tbl_session
                {
                    user_id = model.userid,
                    start_time = DateTime.TryParse(model.start_time, ci, DateTimeStyles.RoundtripKind, out var ts) ? ts : (DateTime?)null,
                    type = model.type,
                    notes = model.notes
                };
                db.tbl_session.Add(newSess);
                await db.SaveChangesAsync();
                await InvalidateMapViewCachesAsync();

                message.Status = 1; message.Message = "Session Started.";
                message.Data = new { sessionid = newSess.id };
            }
            catch (Exception ex) { message.Status = 0; message.Message = "Error: " + SafeException.Get(ex); }
            return Json(message);
        }

        public class SessionEndModel
        {
            public int sessionid { get; set; }
            public string end_time { get; set; } = string.Empty;
            public string start_lat { get; set; } = "0";
            public string start_lon { get; set; } = "0";
            public string end_lat { get; set; } = "0";
            public string end_lon { get; set; } = "0";
            public float distance { get; set; }
            public int capture_frequency { get; set; }
            public string? start_address { get; set; }
            public string? end_address { get; set; }
        }

        [HttpPost, AllowAnonymous, PublicApiKey, Route("end_session")]
        [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("PublicApi")]
        public async Task<JsonResult> end_session([FromBody] SessionEndModel model)
        {
            var message = new ReturnAPIResponse();
            try
            {
                var existingSession = await db.tbl_session.FirstOrDefaultAsync(u => u.id == model.sessionid);
                if (existingSession == null)
                {
                    message.Status = 0; message.Message = "Session not found."; return Json(message);
                }

                var ci = CultureInfo.InvariantCulture;
                existingSession.start_lat = float.TryParse(model.start_lat, NumberStyles.Float, ci, out var latVal) ? latVal : (float?)null;
                existingSession.start_lon = float.TryParse(model.start_lon, NumberStyles.Float, ci, out var lonVal) ? lonVal : (float?)null;
                existingSession.end_lat = float.TryParse(model.end_lat, NumberStyles.Float, ci, out var latVal1) ? latVal1 : (float?)null;
                existingSession.end_lon = float.TryParse(model.end_lon, NumberStyles.Float, ci, out var lonVal1) ? lonVal1 : (float?)null;
                existingSession.end_time = DateTime.TryParse(model.end_time, ci, DateTimeStyles.RoundtripKind, out var ts) ? ts : (DateTime?)null;
                existingSession.start_address = model.start_address;
                existingSession.end_address = model.end_address;
                existingSession.capture_frequency = model.capture_frequency;
                existingSession.distance = model.distance;

                await db.SaveChangesAsync();
                await InvalidateMapViewCachesAsync();
                message.Status = 1; message.Message = "Session Ended.";
            }
            catch (Exception ex) { message.Status = 0; message.Message = "Error: " + SafeException.Get(ex); }
            return Json(message);
        }

        // =========================================================
        // ================== Polygons: list/save ==================
        // =========================================================

        [HttpGet, Route("GetProjectPolygons")]
public async Task<IActionResult> GetProjectPolygons(
    [FromQuery] int projectId,
    [FromQuery] int? company_id = null) // <--- Added Parameter
{
    var totalStopwatch = System.Diagnostics.Stopwatch.StartNew();
    
    // =========================================================
    // 1. SMART SECURITY: RESOLVE COMPANY ID
    // =========================================================
    bool isSuperAdmin = _userScope.IsSuperAdmin(User);
    int targetCompanyId = GetTargetCompanyId(company_id);

    if (!isSuperAdmin && targetCompanyId == 0)
        return StatusCode(StatusCodes.Status403Forbidden, new { Status = 0, Message = "Unable to resolve company context.", Code = "INVALID_COMPANY_CONTEXT" });

    try
    {
        // =========================================================
        // 2. VALIDATE PROJECT OWNERSHIP (SECURITY CHECK)
        // =========================================================
        // If regular admin, we MUST verify this project belongs to their company.
        if (targetCompanyId > 0)
        {
            // Assuming a table 'tbl_project' exists with 'company_id'
            // We use raw SQL for speed and to avoid Entity Framework setup issues if the model isn't ready.
            bool hasAccess = await CheckProjectAccessAsync(projectId, targetCompanyId);
            
            if (!hasAccess)
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { Status = 0, Message = "Project does not belong to your company.", Code = "PROJECT_FORBIDDEN" });
            }
        }

        // ========================================
        //  BUILD CACHE KEY
        // ========================================
        string cacheKey = $"projectpolygons:{GetProjectListCacheScope()}:{projectId}";

        // ========================================
        //  TRY GET FROM CACHE
        // ========================================
        if (_redis != null && _redis.IsConnected)
        {
            try
            {
                var cacheStopwatch = System.Diagnostics.Stopwatch.StartNew();
                var cached = await _redis.GetObjectAsync<ProjectPolygonsResponse>(cacheKey);
                cacheStopwatch.Stop();

                if (cached != null)
                {
                    totalStopwatch.Stop();
                    Response.Headers["X-Cache"] = "HIT";
                    Response.Headers["X-Total-Ms"] = totalStopwatch.ElapsedMilliseconds.ToString();
                    return Ok(cached.data);
                }
            }
            catch (Exception)
            {
                Console.WriteLine("Redis error: operation failed (see server logs)");
            }
        }

        // ========================================
        //  FETCH FROM DATABASE
        // ========================================
        var dbStopwatch = System.Diagnostics.Stopwatch.StartNew();
        var rows = new List<ProjectPolygonItem>();
        
        var conn = db.Database.GetDbConnection();
        bool shouldClose = false;
        
        try
        {
            if (conn.State != System.Data.ConnectionState.Open)
            {
                await conn.OpenAsync();
                shouldClose = true;
            }

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                SELECT id, name, ST_AsText(region) AS wkt, area
                FROM map_regions
                WHERE status = 1
                  AND tbl_project_id = @pid;";
            
            AddParam(cmd, "@pid", projectId);

            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                rows.Add(new ProjectPolygonItem
                {
                    id = r.GetFieldValue<int>(0),
                    name = r.IsDBNull(1) ? null : r.GetString(1),
                    wkt = r.IsDBNull(2) ? null : r.GetString(2),
                    area = r.IsDBNull(3) ? (double?)null : Convert.ToDouble(r.GetValue(3))
                });
            }
        }
        finally
        {
            if (shouldClose && conn.State == System.Data.ConnectionState.Open)
                await conn.CloseAsync();
        }

        dbStopwatch.Stop();

        // ========================================
        //  BUILD RESPONSE & CACHE IT
        // ========================================
        var response = new ProjectPolygonsResponse
        {
            data = rows
        };

        if (_redis != null && _redis.IsConnected)
        {
            try
            {
                // Cache for 10 minutes
                await _redis.SetObjectAsync(cacheKey, response, ttlSeconds: 600);
            }
            catch (Exception)
            {
                Console.WriteLine("Failed to cache: operation failed (see server logs)");
            }
        }

        totalStopwatch.Stop();
        
        Response.Headers["X-Cache"] = "MISS";
        Response.Headers["X-Row-Count"] = rows.Count.ToString();
        Response.Headers["X-Total-Ms"] = totalStopwatch.ElapsedMilliseconds.ToString();

        return Ok(rows);
    }
    catch (Exception)
    {
        totalStopwatch.Stop();
        Console.WriteLine("Stack trace available in server logs.");
        return StatusCode(500, new { status = 0, message = "An internal server error occurred." });
    }
}

// =========================================================
// HELPERS & DTOs (Place these at the bottom of the class)
// =========================================================

private async Task<bool> CheckProjectAccessAsync(int projectId, int companyId)
{
    var conn = db.Database.GetDbConnection();
    bool shouldClose = false;
    try
    {
        if (conn.State != System.Data.ConnectionState.Open) { await conn.OpenAsync(); shouldClose = true; }
        await using var cmd = conn.CreateCommand();
        
        // CHECK: Does this project exist AND belong to the company?
        cmd.CommandText = "SELECT COUNT(1) FROM tbl_project WHERE id = @pid AND company_id = @cid";
        AddParam(cmd, "@pid", projectId);
        AddParam(cmd, "@cid", companyId);

        var result = await cmd.ExecuteScalarAsync();
        return (result != null && Convert.ToInt32(result) > 0);
    }
    catch
    {
        // If tbl_project doesn't exist or error, assume strict fail
        return false;
    }
    finally
    {
        if (shouldClose && conn.State == System.Data.ConnectionState.Open) await conn.CloseAsync();
    }
}



public class ProjectPolygonsResponse
{
    public List<ProjectPolygonItem> data { get; set; } = new();
}

public class ProjectPolygonItem
{
    public int id { get; set; }
    public string? name { get; set; }
    public string? wkt { get; set; }
    public double? area { get; set; }
}
// ========================================
//  RESPONSE DTO FOR CACHING
// ========================================


        // --------- DTOs for saving polygons ---------
        public class SavePolygonRequest
        {
            public int? ProjectId { get; set; }
            public string Name { get; set; } = default!;
            public string? Wkt { get; set; }
            public string? GeoJson { get; set; }
            public List<List<double>>? Coordinates { get; set; } // [[lon,lat], ...]
            public List<int> LogIds { get; set; } = new List<int>();
            public double? Area { get; set; }
        }
        public class GeoJson
        {
            [JsonProperty("type")] public string Type { get; set; } = string.Empty;
            [JsonProperty("features")] public List<Feature> Features { get; set; } = new();
        }
        public class Feature
        {
            [JsonProperty("type")] public string Type { get; set; } = string.Empty;
            [JsonProperty("geometry")] public Geometry Geometry { get; set; } = new();
            [JsonProperty("properties")] public Dictionary<string, object> Properties { get; set; } = new();
        }
        public class Geometry
        {
            [JsonProperty("type")] public string Type { get; set; } = string.Empty;
            [JsonProperty("coordinates")] public List<List<List<double>>> Coordinates { get; set; } = new();
        }

        [HttpPost, Route("SavePolygonWithLogs"), Consumes("application/json")]
        public async Task<IActionResult> SavePolygonWithLogs([FromBody] SavePolygonRequest dto)
        {
            if (dto == null || string.IsNullOrWhiteSpace(dto.Name))
                return BadRequest(new { Status = 0, Message = "Invalid payload: Name is required." });

            if (!dto.ProjectId.HasValue || dto.ProjectId.Value <= 0)
                return BadRequest(new { Status = 0, Message = "ProjectId is required and must be a valid tbl_project.id." });

            if (dto.LogIds == null || dto.LogIds.Count == 0)
                return BadRequest(new { Status = 0, Message = "LogIds is required and must contain at least one id." });

            try
            {
                string? wkt = dto.Wkt;

                // 1) Coordinates -> WKT
                if (string.IsNullOrWhiteSpace(wkt) && dto.Coordinates != null && dto.Coordinates.Count >= 3)
                {
                    var ring = new List<string>();
                    foreach (var c in dto.Coordinates)
                    {
                        if (c == null || c.Count < 2) continue;
                        ring.Add($"{c[0]} {c[1]}"); // WKT "lon lat"
                    }
                    if (ring.Count < 3)
                        return BadRequest(new { Status = 0, Message = "At least three coordinates required." });

                    if (ring[0] != ring[^1]) ring.Add(ring[0]); // close
                    wkt = $"POLYGON(({string.Join(", ", ring)}))";
                }

                // 2) GeoJSON -> WKT
                if (string.IsNullOrWhiteSpace(wkt) && !string.IsNullOrWhiteSpace(dto.GeoJson))
                {
                    var gj = JsonConvert.DeserializeObject<GeoJson>(dto.GeoJson);
                    var poly = gj?.Features?.FirstOrDefault(f =>
                        f?.Geometry?.Type?.Equals("Polygon", StringComparison.OrdinalIgnoreCase) == true);

                    if (poly == null)
                        return BadRequest(new { Status = 0, Message = "No polygon found in GeoJSON." });

                    var ring = poly.Geometry.Coordinates?.FirstOrDefault();
                    if (ring == null || ring.Count < 3)
                        return BadRequest(new { Status = 0, Message = "Invalid polygon coordinates in GeoJSON." });

                    var first = ring[0];
                    var last = ring[^1];
                    if (first[0] != last[0] || first[1] != last[1])
                        ring.Add(first);

                    var coordsText = string.Join(", ", ring.Select(c => $"{c[0]} {c[1]}"));
                    wkt = $"POLYGON(({coordsText}))";
                }

                if (string.IsNullOrWhiteSpace(wkt))
                    return BadRequest(new { Status = 0, Message = "Provide polygon via Coordinates / Wkt / GeoJson." });

                var ids = dto.LogIds.Distinct().Where(i => i > 0).ToList();
                if (ids.Count == 0)
                    return BadRequest(new { Status = 0, Message = "LogIds must contain valid positive ids." });

                var conn = db.Database.GetDbConnection();
                if (conn.State != System.Data.ConnectionState.Open)
                    await conn.OpenAsync();

                await using var tx = await db.Database.BeginTransactionAsync();

                // INSERT polygon into tbl_savepolygon
                long polygonId;
                await using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"
                        INSERT INTO tbl_savepolygon
                            (project_id, name, region, area, logids_json)
                        VALUES
                            (@pid, @name, ST_GeomFromText(@wkt, 4326), @area, @logjson);";

                    Add(cmd, "@pid", dto.ProjectId.Value);
                    Add(cmd, "@name", dto.Name);
                    Add(cmd, "@wkt", wkt);
                    Add(cmd, "@area", dto.Area);
                    Add(cmd, "@logjson", JsonConvert.SerializeObject(ids));

                    await cmd.ExecuteNonQueryAsync();
                }

                // get inserted ID
                await using (var cmdId = conn.CreateCommand())
                {
                    cmdId.CommandText = "SELECT LAST_INSERT_ID();";
                    var obj = await cmdId.ExecuteScalarAsync();
                    polygonId = (obj is long l) ? l : Convert.ToInt64(obj);
                }

                await tx.CommitAsync();
                await InvalidateMapViewCachesAsync();

                return Ok(new
                {
                    Status = 1,
                    Message = "Polygon saved; geometry stored in `region`.",
                    PolygonId = polygonId,
                    Name = dto.Name,
                    ProjectId = dto.ProjectId.Value,
                    Area = dto.Area,
                    SRID = 4326
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { Status = 0, Message = "Error: " + SafeException.Get(ex) });
            }
        }

        // --- Model for simple save into map_regions ---
        public class SavePolygonModel
        {
            public int? ProjectId { get; set; }
            public string Name { get; set; } = string.Empty;
            public string WKT { get; set; } = string.Empty;
            public List<int>? SessionIds { get; set; } = new();
            public double? Area { get; set; }
            public int? CompanyId { get; set; }
            [JsonPropertyName("company_id")]
            public int? company_id { get; set; }
        }

        public class UpdateProjectPolygonModel : SavePolygonModel
        {
            public int PolygonId { get; set; }
            public int? Id { get; set; }
        }

        public class ReturnAPIResponse
        {
            public int Status { get; set; }
            public string Message { get; set; } = "";
            public object? Data { get; set; }
        }

        private sealed class SubSessionAnalyticsAccumulator
        {
            private sealed class SubSessionStatusMetrics
            {
                public int RecordCount { get; private set; }
                public double TotalDuration { get; private set; }
                public int DurationCount { get; private set; }
                public double TotalSetupTime { get; private set; }
                public int SetupTimeCount { get; private set; }
                public double TotalSpeed { get; private set; }
                public int SpeedCount { get; private set; }
                public double TotalFileSize { get; private set; }
                public int FileSizeCount { get; private set; }
                public double? MinSpeed { get; private set; }
                public double? MaxSpeed { get; private set; }

                public void AddObservation(double? durationMs, double? setupMs, double? speedKbps, double? fileSizeBytes)
                {
                    RecordCount++;

                    if (durationMs.HasValue)
                    {
                        TotalDuration += durationMs.Value;
                        DurationCount++;
                    }

                    if (setupMs.HasValue)
                    {
                        TotalSetupTime += setupMs.Value;
                        SetupTimeCount++;
                    }

                    if (speedKbps.HasValue)
                    {
                        TotalSpeed += speedKbps.Value;
                        SpeedCount++;
                        MinSpeed = !MinSpeed.HasValue ? speedKbps.Value : Math.Min(MinSpeed.Value, speedKbps.Value);
                        MaxSpeed = !MaxSpeed.HasValue ? speedKbps.Value : Math.Max(MaxSpeed.Value, speedKbps.Value);
                    }

                    if (fileSizeBytes.HasValue)
                    {
                        TotalFileSize += fileSizeBytes.Value;
                        FileSizeCount++;
                    }
                }
            }

            private sealed class SubSessionLocation
            {
                public long RowId { get; set; }
                public int SubSessionId { get; set; }
                public string? SubSessionType { get; set; }
                public string? Number { get; set; }
                public string? Direction { get; set; }
                public string? ResultStatusRaw { get; set; }
                public float? StartLat { get; set; }
                public float? StartLon { get; set; }
                public float? EndLat { get; set; }
                public float? EndLon { get; set; }
                public double? DurationMs { get; set; }
                public double? SetupMs { get; set; }
                public string? ResultStatus { get; set; }
            }

            public int SessionId { get; set; }
            public float? StartLat { get; set; }
            public float? StartLon { get; set; }
            public float? EndLat { get; set; }
            public float? EndLon { get; set; }
            public HashSet<int> SubSessionIds { get; } = new();
            private Dictionary<long, SubSessionLocation> SubSessionLocationMap { get; } = new();
            public double TotalDuration { get; private set; }
            public int DurationCount { get; private set; }
            public double TotalSetupTime { get; private set; }
            public int SetupTimeCount { get; private set; }
            public double TotalSpeed { get; private set; }
            public int SpeedCount { get; private set; }
            public double TotalFileSize { get; private set; }
            public int FileSizeCount { get; private set; }
            public double? MinSpeed { get; private set; }
            public double? MaxSpeed { get; private set; }
            private Dictionary<string, SubSessionStatusMetrics> StatusMetricsMap { get; } =
                new(StringComparer.OrdinalIgnoreCase);

            public void AddSubSession(long? subSessionId)
            {
                if (subSessionId.HasValue && subSessionId.Value >= int.MinValue && subSessionId.Value <= int.MaxValue)
                {
                    SubSessionIds.Add((int)subSessionId.Value);
                }
            }

            private static string NormalizeStatus(string? statusRaw)
            {
                if (string.IsNullOrWhiteSpace(statusRaw))
                {
                    return "2";
                }

                var normalized = statusRaw.Trim().ToUpperInvariant();
                var compact = Regex.Replace(normalized, @"[\s_\-]+", "");

                if (compact is "NOTCONNECTED" or "DISCONNECTED" or "FAILED" or "FAIL" or "ERROR" or "FALSE" or "0" or "2" or "NO")
                {
                    return "2";
                }

                if (compact is "SUCCESS" or "SUCCEEDED" or "SUCCESSFUL" or "PASS" or "PASSED" or "OK" or "TRUE" or "1" or "COMPLETE" or "COMPLETED" or "DONE" or "CONNECTED")
                {
                    return "1";
                }

                if (compact.Contains("FAIL", StringComparison.OrdinalIgnoreCase) ||
                    compact.Contains("ERROR", StringComparison.OrdinalIgnoreCase) ||
                    compact.Contains("TIMEOUT", StringComparison.OrdinalIgnoreCase) ||
                    compact.Contains("CANCEL", StringComparison.OrdinalIgnoreCase))
                {
                    return "2";
                }

                return compact switch
                {
                    _ => "2"
                };
            }

            private static string NormalizeStatusLabel(string? statusRaw)
            {
                if (string.IsNullOrWhiteSpace(statusRaw))
                {
                    return "not_connected";
                }

                var normalized = statusRaw.Trim().ToUpperInvariant();
                var compact = Regex.Replace(normalized, @"[\s_\-]+", "");

                if (compact is "SUCCESS" or "SUCCEEDED" or "SUCCESSFUL" or "PASS" or "PASSED" or "OK" or "TRUE" or "1" or "COMPLETE" or "COMPLETED" or "DONE" or "CONNECTED")
                {
                    return "connected";
                }

                if (compact.Contains("TIMEOUT", StringComparison.OrdinalIgnoreCase))
                {
                    return "timeout";
                }

                if (compact.Contains("CANCEL", StringComparison.OrdinalIgnoreCase))
                {
                    return "cancel";
                }

                if (compact is "DISCONNECTED")
                {
                    return "disconnected";
                }

                if (compact is "NOTCONNECTED" or "FALSE" or "0" or "2" or "NO")
                {
                    return "not_connected";
                }

                if (compact.Contains("FAIL", StringComparison.OrdinalIgnoreCase))
                {
                    return "failed";
                }

                if (compact.Contains("ERROR", StringComparison.OrdinalIgnoreCase))
                {
                    return "error";
                }

                return "not_connected";
            }

            private static string MergeStatus(string? currentStatus, string? nextStatusRaw)
            {
                var nextStatus = NormalizeStatus(nextStatusRaw);
                return string.Equals(currentStatus, "1", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(nextStatus, "1", StringComparison.OrdinalIgnoreCase)
                    ? "1"
                    : "2";
            }

            private SubSessionStatusMetrics GetOrCreateStatusMetrics(string? statusRaw)
            {
                var statusKey = NormalizeStatus(statusRaw);
                if (!StatusMetricsMap.TryGetValue(statusKey, out var statusMetrics))
                {
                    statusMetrics = new SubSessionStatusMetrics();
                    StatusMetricsMap[statusKey] = statusMetrics;
                }

                return statusMetrics;
            }

            private SubSessionStatusMetrics GetStatusMetrics(string statusKey)
            {
                return StatusMetricsMap.TryGetValue(statusKey, out var statusMetrics)
                    ? statusMetrics
                    : new SubSessionStatusMetrics();
            }

            private static object ToStatusComparisonResponse(SubSessionStatusMetrics statusMetrics)
            {
                return new
                {
                    count = statusMetrics.RecordCount,
                    total_duration = RoundMetric(statusMetrics.TotalDuration),
                    avg_duration = statusMetrics.DurationCount > 0
                        ? RoundMetric(statusMetrics.TotalDuration / statusMetrics.DurationCount)
                        : 0d,
                    total_setup_time = RoundMetric(statusMetrics.TotalSetupTime),
                    avg_setup_time = statusMetrics.SetupTimeCount > 0
                        ? RoundMetric(statusMetrics.TotalSetupTime / statusMetrics.SetupTimeCount)
                        : 0d,
                    avg_speed = statusMetrics.SpeedCount > 0
                        ? RoundMetric(statusMetrics.TotalSpeed / statusMetrics.SpeedCount)
                        : 0d,
                    min_speed = statusMetrics.MinSpeed.HasValue
                        ? RoundMetric(statusMetrics.MinSpeed.Value)
                        : (double?)null,
                    max_speed = statusMetrics.MaxSpeed.HasValue
                        ? RoundMetric(statusMetrics.MaxSpeed.Value)
                        : (double?)null,
                    total_file_size = RoundMetric(statusMetrics.TotalFileSize),
                    avg_file_size = statusMetrics.FileSizeCount > 0
                        ? RoundMetric(statusMetrics.TotalFileSize / statusMetrics.FileSizeCount)
                        : 0d
                };
            }

            public object ToMetricsResponse()
            {
                var successMetrics = GetStatusMetrics("1");
                var failedMetrics = GetStatusMetrics("2");

                var successCount = successMetrics.RecordCount;
                var failedCount = failedMetrics.RecordCount;

                return new
                {
                    total_duration = RoundMetric(TotalDuration),
                    avg_duration = DurationCount > 0 ? RoundMetric(TotalDuration / DurationCount) : 0d,
                    total_setup_time = RoundMetric(TotalSetupTime),
                    avg_setup_time = SetupTimeCount > 0 ? RoundMetric(TotalSetupTime / SetupTimeCount) : 0d,
                    total_speed = RoundMetric(TotalSpeed),
                    avg_speed = SpeedCount > 0 ? RoundMetric(TotalSpeed / SpeedCount) : 0d,
                    min_speed = MinSpeed.HasValue ? RoundMetric(MinSpeed.Value) : (double?)null,
                    max_speed = MaxSpeed.HasValue ? RoundMetric(MaxSpeed.Value) : (double?)null,
                    total_file_size = RoundMetric(TotalFileSize),
                    avg_file_size = FileSizeCount > 0 ? RoundMetric(TotalFileSize / FileSizeCount) : 0d,
                    status_counts = new
                    {
                        success = successCount,
                        failed = failedCount,
                        total = successCount + failedCount
                    },
                    comparison = new
                    {
                        success = ToStatusComparisonResponse(successMetrics),
                        failed = ToStatusComparisonResponse(failedMetrics)
                    }
                };
            }

            public void AddMetrics(double? durationMs, double? setupMs, double? speedKbps, double? fileSizeBytes, string? resultStatusRaw)
            {
                if (durationMs.HasValue)
                {
                    TotalDuration += durationMs.Value;
                    DurationCount++;
                }

                if (setupMs.HasValue)
                {
                    TotalSetupTime += setupMs.Value;
                    SetupTimeCount++;
                }

                if (speedKbps.HasValue)
                {
                    TotalSpeed += speedKbps.Value;
                    SpeedCount++;
                    MinSpeed = !MinSpeed.HasValue ? speedKbps.Value : Math.Min(MinSpeed.Value, speedKbps.Value);
                    MaxSpeed = !MaxSpeed.HasValue ? speedKbps.Value : Math.Max(MaxSpeed.Value, speedKbps.Value);
                }

                if (fileSizeBytes.HasValue)
                {
                    TotalFileSize += fileSizeBytes.Value;
                    FileSizeCount++;
                }

                var statusMetrics = GetOrCreateStatusMetrics(resultStatusRaw);
                statusMetrics.AddObservation(durationMs, setupMs, speedKbps, fileSizeBytes);
            }

            public void AddSubSessionLocation(long rowId, long? subSessionId, string? subSessionType, string? number, string? direction, float? startLat, float? startLon, float? endLat, float? endLon, double? durationMs, double? setupMs, string? resultStatusRaw)
            {
                if (!subSessionId.HasValue || subSessionId.Value < int.MinValue || subSessionId.Value > int.MaxValue)
                {
                    return;
                }

                var key = rowId;
                var normalizedSubSessionType = NormalizeSubSessionType(subSessionType);
                var normalizedNumber = NormalizeSubSessionText(number);
                var normalizedDirection = NormalizeSubSessionText(direction);
                var normalizedResultStatusRaw = NormalizeSubSessionText(resultStatusRaw);
                if (SubSessionLocationMap.TryGetValue(key, out var existing))
                {
                    existing.SubSessionType ??= normalizedSubSessionType;
                    existing.Number ??= normalizedNumber;
                    existing.Direction ??= normalizedDirection;
                    existing.ResultStatusRaw ??= normalizedResultStatusRaw;
                    existing.StartLat ??= startLat;
                    existing.StartLon ??= startLon;
                    existing.EndLat ??= endLat;
                    existing.EndLon ??= endLon;
                    existing.DurationMs ??= durationMs;
                    existing.SetupMs ??= setupMs;
                    existing.ResultStatus = MergeStatus(existing.ResultStatus, resultStatusRaw);
                    return;
                }

                SubSessionLocationMap[key] = new SubSessionLocation
                {
                    RowId = rowId,
                    SubSessionId = (int)subSessionId.Value,
                    SubSessionType = normalizedSubSessionType,
                    Number = normalizedNumber,
                    Direction = normalizedDirection,
                    ResultStatusRaw = normalizedResultStatusRaw,
                    StartLat = startLat,
                    StartLon = startLon,
                    EndLat = endLat,
                    EndLon = endLon,
                    DurationMs = durationMs,
                    SetupMs = setupMs,
                    ResultStatus = NormalizeStatus(resultStatusRaw)
                };
            }

            private static string? NormalizeSubSessionType(string? subSessionType)
            {
                return string.IsNullOrWhiteSpace(subSessionType)
                    ? null
                    : subSessionType.Trim();
            }

            private static string? NormalizeSubSessionText(string? value)
            {
                return string.IsNullOrWhiteSpace(value)
                    ? null
                    : value.Trim();
            }

            public object ToResponse()
            {
                var subSessions = SubSessionLocationMap.Values
                    .OrderBy(x => x.RowId)
                    .Select(x => new
                    {
                        id = x.RowId,
                        sub_session_id = x.SubSessionId,
                        sub_session_type = x.SubSessionType,
                        number = x.Number,
                        direction = x.Direction,
                        coordinates = new
                        {
                            start_lat = x.StartLat,
                            start_lon = x.StartLon,
                            end_lat = x.EndLat,
                            end_lon = x.EndLon
                        },
                        duration_ms = x.DurationMs.HasValue ? RoundMetric(x.DurationMs.Value) : (double?)null,
                        setup_ms = x.SetupMs.HasValue ? RoundMetric(x.SetupMs.Value) : (double?)null,
                        result_status_raw = x.ResultStatusRaw,
                        result_status = NormalizeStatusLabel(x.ResultStatusRaw)
                    })
                    .ToList();

                return new
                {
                    session_id = SessionId,
                    coordinates = new
                    {
                        start_lat = StartLat,
                        start_lon = StartLon,
                        end_lat = EndLat,
                        end_lon = EndLon
                    },
                    sub_session_count = SubSessionLocationMap.Count,
                    sub_sessions = subSessions,
                    metrics = ToMetricsResponse()
                };
            }
        }

        [HttpPost("ImportPolygon")]
        public Task<JsonResult> ImportPolygon([FromBody] SavePolygonModel model)
        {
            return SavePolygon(model);
        }

        private static async Task EnsureMapRegionsSessionIdCapacityAsync(DbConnection conn)
        {
            await using var inspect = conn.CreateCommand();
            inspect.CommandText = @"
                SELECT
                    c.DATA_TYPE,
                    COALESCE(c.CHARACTER_MAXIMUM_LENGTH, 0),
                    COALESCE(c.CHARACTER_SET_NAME, ''),
                    EXISTS (
                        SELECT 1
                        FROM INFORMATION_SCHEMA.STATISTICS s
                        WHERE s.TABLE_SCHEMA = c.TABLE_SCHEMA
                          AND s.TABLE_NAME = c.TABLE_NAME
                          AND s.COLUMN_NAME = c.COLUMN_NAME
                    ) AS has_index
                FROM INFORMATION_SCHEMA.COLUMNS c
                WHERE TABLE_SCHEMA = DATABASE()
                  AND TABLE_NAME = 'map_regions'
                  AND COLUMN_NAME = 'session_id'
                LIMIT 1;";

            string dataType = "";
            long maxLength = 0;
            string characterSet = "";
            bool hasIndex = false;
            await using (var reader = await inspect.ExecuteReaderAsync())
            {
                if (await reader.ReadAsync())
                {
                    dataType = Convert.ToString(reader.GetValue(0))?.ToLowerInvariant() ?? "";
                    maxLength = Convert.ToInt64(reader.GetValue(1));
                    characterSet = Convert.ToString(reader.GetValue(2))?.ToLowerInvariant() ?? "";
                    hasIndex = Convert.ToInt32(reader.GetValue(3)) == 1;
                }
            }

            if (dataType is "text" or "mediumtext" or "longtext")
            {
                return;
            }

            var bytesPerCharacter = characterSet switch
            {
                "utf8mb4" => 4,
                "utf8" => 3,
                "utf8mb3" => 3,
                "ucs2" => 2,
                "utf16" => 4,
                "utf16le" => 4,
                "utf32" => 4,
                _ => 1,
            };

            var targetLength = 1024L;
            if (hasIndex)
            {
                targetLength = Math.Min(targetLength, 3072L / Math.Max(1, bytesPerCharacter));
            }

            if (targetLength <= 0 || maxLength >= targetLength)
            {
                return;
            }

            await using var alter = conn.CreateCommand();
            alter.CommandText = $"ALTER TABLE map_regions MODIFY COLUMN session_id VARCHAR({targetLength}) NULL;";
            await alter.ExecuteNonQueryAsync();
        }

        [HttpPost("SavePolygon")]
        public async Task<JsonResult> SavePolygon([FromBody] SavePolygonModel model)
        {
            var message = new ReturnAPIResponse();

            try
            {
                if (model == null || string.IsNullOrWhiteSpace(model.WKT) || string.IsNullOrWhiteSpace(model.Name))
                {
                    message.Status = 0;
                    message.Message = "Invalid polygon data (Name and WKT are required).";
                    return Json(message);
                }

                bool isSuperAdmin = _userScope.IsSuperAdmin(User);
                int currentUserId = GetCurrentUserId();
                int targetCompanyId = GetTargetCompanyId(model.CompanyId ?? model.company_id);
                bool useUserScope = !isSuperAdmin && targetCompanyId == 0 && currentUserId > 0;

                if (!isSuperAdmin && targetCompanyId == 0 && !useUserScope)
                {
                    message.Status = 0;
                    message.Message = "Unauthorized. Unable to resolve Company Context.";
                    return Json(message);
                }

                string sessionStr = string.Join(",", model.SessionIds ?? new List<int>());

                var conn = db.Database.GetDbConnection();
                if (conn.State != ConnectionState.Open) await conn.OpenAsync();

                await EnsureMapRegionsSessionIdCapacityAsync(conn);

                var mapRegionColumns = await GetTableColumnSetAsync(conn, "map_regions");
                var hasCreatedByUserId = mapRegionColumns.Contains("created_by_user_id");
                var sql = hasCreatedByUserId
                    ? @"
                    INSERT INTO map_regions (tbl_project_id, name, region, status, session_id, area, created_by_user_id)
                    VALUES (@pid, @name, ST_GeomFromText(@wkt, 4326), 1, @sids, @area, @createdByUserId);"
                    : @"
                    INSERT INTO map_regions (tbl_project_id, name, region, status, session_id, area)
                    VALUES (@pid, @name, ST_GeomFromText(@wkt, 4326), 1, @sids, @area);";

                await using var cmd = conn.CreateCommand();
                cmd.CommandText = sql;

                AddParam(cmd, "@pid", (object?)model.ProjectId ?? DBNull.Value);
                AddParam(cmd, "@name", model.Name ?? string.Empty);
                AddParam(cmd, "@wkt", model.WKT ?? string.Empty);
                AddParam(cmd, "@sids", string.IsNullOrWhiteSpace(sessionStr) ? DBNull.Value : sessionStr);
                AddParam(cmd, "@area", (object?)model.Area ?? DBNull.Value);
                if (hasCreatedByUserId)
                {
                    AddParam(cmd, "@createdByUserId", currentUserId > 0 ? currentUserId : DBNull.Value);
                }

                await cmd.ExecuteNonQueryAsync();

                await using var cmdId = conn.CreateCommand();
                cmdId.CommandText = "SELECT LAST_INSERT_ID();";
                var insertedIdRaw = await cmdId.ExecuteScalarAsync();
                var insertedId = insertedIdRaw != null && insertedIdRaw != DBNull.Value
                    ? Convert.ToInt32(insertedIdRaw)
                    : 0;
                await InvalidateMapViewCachesAsync();

                message.Status = 1;
                message.Message = "Polygon saved successfully.";
                message.Data = new
                {
                    polygonId = insertedId,
                    id = insertedId,
                    saved = true,
                    area = model.Area,
                    sessionCsv = string.IsNullOrWhiteSpace(sessionStr) ? null : sessionStr,
                    currentSessionId = HttpContext?.Session?.Id
                };
            }
            catch (Exception ex)
            {
                message.Status = 0;
                message.Message = "Error saving polygon: " + SafeException.Get(ex);
            }

            return Json(message);
        }

        [HttpPost("UpdateProjectPolygon")]
        public async Task<JsonResult> UpdateProjectPolygon([FromBody] UpdateProjectPolygonModel model)
        {
            var message = new ReturnAPIResponse();

            try
            {
                var polygonId = model?.PolygonId > 0 ? model.PolygonId : model?.Id ?? 0;
                if (model == null || polygonId <= 0 || model.ProjectId is null or <= 0 || string.IsNullOrWhiteSpace(model.WKT))
                {
                    message.Status = 0;
                    message.Message = "Invalid polygon data (PolygonId, ProjectId and WKT are required).";
                    return Json(message);
                }

                var conn = db.Database.GetDbConnection();
                if (conn.State != ConnectionState.Open) await conn.OpenAsync();

                var mapRegionColumns = await GetTableColumnSetAsync(conn, "map_regions");
                var hasUpdatedAt = mapRegionColumns.Contains("updated_at");

                await using var cmd = conn.CreateCommand();
                cmd.CommandText = hasUpdatedAt
                    ? @"
                    UPDATE map_regions
                    SET region = ST_GeomFromText(@wkt, 4326),
                        area = @area,
                        updated_at = NOW()
                    WHERE id = @polygonId
                      AND tbl_project_id = @projectId
                      AND status = 1;"
                    : @"
                    UPDATE map_regions
                    SET region = ST_GeomFromText(@wkt, 4326),
                        area = @area
                    WHERE id = @polygonId
                      AND tbl_project_id = @projectId
                      AND status = 1;";

                AddParam(cmd, "@polygonId", polygonId);
                AddParam(cmd, "@projectId", model.ProjectId.Value);
                AddParam(cmd, "@wkt", model.WKT);
                AddParam(cmd, "@area", (object?)model.Area ?? DBNull.Value);

                var updatedRows = await cmd.ExecuteNonQueryAsync();
                if (updatedRows <= 0)
                {
                    message.Status = 0;
                    message.Message = "Polygon was not found for this project.";
                    return Json(message);
                }

                await InvalidateMapViewCachesAsync();

                message.Status = 1;
                message.Message = "Polygon updated successfully.";
                message.Data = new
                {
                    polygonId,
                    projectId = model.ProjectId.Value,
                    updated = true,
                    area = model.Area
                };
            }
            catch (Exception ex)
            {
                message.Status = 0;
                message.Message = "Error updating polygon: " + SafeException.Get(ex);
            }

            return Json(message);
        }









[HttpGet("GetAvailablePolygons")]
public async Task<IActionResult> GetAvailablePolygons(
    [FromQuery] int? sessionId = null,
    [FromQuery] int? company_id = null)
{
    var totalStopwatch = System.Diagnostics.Stopwatch.StartNew();
    
    // =========================================================
    // 1. SMART SECURITY: RESOLVE COMPANY ID
    // =========================================================
    bool isSuperAdmin = _userScope.IsSuperAdmin(User);
    int targetCompanyId = GetTargetCompanyId(company_id);

    if (isSuperAdmin && !sessionId.HasValue)
    {
        targetCompanyId = 0;
    }

    if (!isSuperAdmin && targetCompanyId == 0)
        return StatusCode(StatusCodes.Status403Forbidden, new { Status = 0, Message = "Unable to resolve company context.", Code = "INVALID_COMPANY_CONTEXT" });

    // =========================================================
    // 2. VALIDATE SPECIFIC SESSION OWNERSHIP (FIXED)
    // =========================================================
    if (targetCompanyId > 0 && sessionId.HasValue)
    {
        // FIX: Use a manual JOIN instead of 's.User' navigation property
        bool isOwned = await (
            from s in db.tbl_session.AsNoTracking()
            join u in db.tbl_user.AsNoTracking() on s.user_id equals u.id
            where s.id == sessionId.Value && u.company_id == targetCompanyId
            select s.id
        ).AnyAsync();

        if (!isOwned)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { Status = 0, Message = "Session does not belong to your company.", Code = "SESSION_FORBIDDEN" });
        }
    }

    try
    {
        // ========================================
        //  BUILD CACHE KEY
        // ========================================
        string cacheKey = $"availablepolygons:{GetProjectListCacheScope()}:C{targetCompanyId}:{sessionId?.ToString() ?? "all"}";

        if (_redis != null && _redis.IsConnected)
        {
            try
            {
                var cached = await _redis.GetObjectAsync<AvailablePolygonsResponse>(cacheKey);
                if (cached != null)
                {
                    totalStopwatch.Stop();
                    Response.Headers["X-Cache"] = "HIT";
                    return Ok(cached);
                }
            }
            catch { }
        }

        // ========================================
        //  FETCH FROM DATABASE
        // ========================================
        var dbStopwatch = System.Diagnostics.Stopwatch.StartNew();
        var rows = new List<object>();
        
        var conn = db.Database.GetDbConnection();
        bool shouldClose = false;
        
        try
        {
            if (conn.State != ConnectionState.Open)
            {
                await conn.OpenAsync();
                shouldClose = true;
            }

            await using var cmd = conn.CreateCommand();
            var mapRegionColumns = await GetTableColumnSetAsync(conn, "map_regions");
            var hasCreatedByUserId = mapRegionColumns.Contains("created_by_user_id");

            // SQL STRATEGY
            string whereClause;
            
            if (targetCompanyId == 0 || sessionId.HasValue)
            {
                // FAST PATH: Super Admin OR Validated Single Session
                var sessionClause = @"
                    (
                        @sid IS NULL
                        OR session_id IS NULL
                        OR session_id = ''
                        OR FIND_IN_SET(@sidStr, session_id) > 0
                    )";
                whereClause = sessionClause;
            }
            else
            {
                // SECURE PATH: Company Admin requesting ALL
                whereClause = hasCreatedByUserId
                    ? @"
                    (
                        map_regions.created_by_user_id IN (
                            SELECT u2.id FROM tbl_user u2 WHERE u2.company_id = @compId
                        )
                        OR
                        EXISTS (
                            SELECT 1 FROM tbl_session s
                            JOIN tbl_user u ON s.user_id = u.id
                            WHERE u.company_id = @compId
                            AND FIND_IN_SET(s.id, map_regions.session_id) > 0
                        )
                    )"
                    : @"
                    EXISTS (
                        SELECT 1 FROM tbl_session s
                        JOIN tbl_user u ON s.user_id = u.id
                        WHERE u.company_id = @compId
                        AND FIND_IN_SET(s.id, map_regions.session_id) > 0
                    )";
            }

            cmd.CommandText = $@"
                SELECT id, name, ST_AsText(region) AS wkt, session_id, area
                FROM map_regions
                WHERE status = 1
                  AND tbl_project_id IS NULL
                  AND {whereClause}";

            AddParam(cmd, "@sid", (object?)sessionId ?? DBNull.Value);
            AddParam(cmd, "@sidStr", sessionId?.ToString() ?? (object)DBNull.Value);
            
            if (targetCompanyId > 0)
            {
                AddParam(cmd, "@compId", targetCompanyId);
            }

            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                var sessionCsv = r.IsDBNull(3) ? null : r.GetString(3);
                var parsed = ParseCsvToIntList(sessionCsv);
                var area = r.IsDBNull(4) ? (double?)null : Convert.ToDouble(r.GetValue(4));

                rows.Add(new
                {
                    id = r.GetFieldValue<int>(0),
                    name = r.IsDBNull(1) ? null : r.GetString(1),
                    wkt = r.IsDBNull(2) ? null : r.GetString(2),
                    area,
                    sessionCsv,
                    sessionIds = parsed
                });
            }
        }

        finally
        {
            if (shouldClose && conn.State == ConnectionState.Open)
                await conn.CloseAsync();
        }

        dbStopwatch.Stop();

        // ========================================
        //  BUILD RESPONSE
        // ========================================
        var response = new AvailablePolygonsResponse
        {
            currentSessionId = HttpContext?.Session?.Id,
            data = rows
        };

        if (_redis != null && _redis.IsConnected)
            await _redis.SetObjectAsync(cacheKey, response, ttlSeconds: 600);

        totalStopwatch.Stop();
        Response.Headers["X-Cache"] = "MISS";
        Response.Headers["X-Row-Count"] = rows.Count.ToString();

        return Ok(response);
    }
    catch (Exception ex)
    {
        return StatusCode(500, new { error = "Failed to fetch polygons", details = SafeException.Get(ex) });
    }
}

[HttpDelete("DeleteAvailablePolygon")]
public async Task<IActionResult> DeleteAvailablePolygon(
    [FromQuery] int polygonId,
    [FromQuery] int? company_id = null)
{
    if (polygonId <= 0)
        return BadRequest(new { Status = 0, Message = "Valid polygonId is required." });

    try
    {
        bool isSuperAdmin = _userScope.IsSuperAdmin(User);
        int targetCompanyId = GetTargetCompanyId(company_id);

        if (!isSuperAdmin && targetCompanyId == 0)
            return StatusCode(StatusCodes.Status403Forbidden, new { Status = 0, Message = "Unable to resolve company context.", Code = "INVALID_COMPANY_CONTEXT" });

        var conn = db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync();

        var mapRegionColumns = await GetTableColumnSetAsync(conn, "map_regions");
        var hasCreatedByUserId = mapRegionColumns.Contains("created_by_user_id");

        string ownershipClause = "1 = 1";
        if (!isSuperAdmin)
        {
            ownershipClause = hasCreatedByUserId
                ? @"
                (
                    map_regions.created_by_user_id IN (
                        SELECT u2.id FROM tbl_user u2 WHERE u2.company_id = @compId
                    )
                    OR
                    EXISTS (
                        SELECT 1 FROM tbl_session s
                        JOIN tbl_user u ON s.user_id = u.id
                        WHERE u.company_id = @compId
                        AND FIND_IN_SET(s.id, map_regions.session_id) > 0
                    )
                )"
                : @"
                EXISTS (
                    SELECT 1 FROM tbl_session s
                    JOIN tbl_user u ON s.user_id = u.id
                    WHERE u.company_id = @compId
                    AND FIND_IN_SET(s.id, map_regions.session_id) > 0
                )";
        }

        await using (var existsCmd = conn.CreateCommand())
        {
            existsCmd.CommandText = $@"
                SELECT COUNT(1)
                FROM map_regions
                WHERE id = @polygonId
                  AND tbl_project_id IS NULL
                  AND {ownershipClause};";
            AddParam(existsCmd, "@polygonId", polygonId);
            if (!isSuperAdmin)
                AddParam(existsCmd, "@compId", targetCompanyId);

            var existsRaw = await existsCmd.ExecuteScalarAsync();
            var exists = existsRaw != null && existsRaw != DBNull.Value && Convert.ToInt32(existsRaw) > 0;
            if (!exists)
            {
                return NotFound(new
                {
                    Status = 0,
                    Message = "Polygon not found, already assigned to a project, or not available for your company."
                });
            }
        }

        await using (var deleteCmd = conn.CreateCommand())
        {
            deleteCmd.CommandText = "DELETE FROM map_regions WHERE id = @polygonId AND tbl_project_id IS NULL;";
            AddParam(deleteCmd, "@polygonId", polygonId);
            await deleteCmd.ExecuteNonQueryAsync();
        }

        await InvalidateMapViewCachesAsync();

        return Ok(new { Status = 1, Message = "Polygon deleted successfully.", polygonId });
    }
    catch (Exception ex)
    {
        return StatusCode(500, new { Status = 0, Message = "Error deleting polygon: " + SafeException.Get(ex) });
    }
}

        [HttpGet("GetSubSessionAnalytics")]
        [HttpGet("GetSubSessionAnalyticsWithStatus")]
        public async Task<IActionResult> GetSubSessionAnalytics(
            [FromQuery] int? sessionId = null,
            [FromQuery] string? sessionIds = null,
            [FromQuery(Name = "session_ids")] string? sessionIdsAlt = null,
            [FromQuery] int? projectId = null)
        {
            try
            {
                var requestedSessionIds = new List<int>();

                if (sessionId.HasValue && sessionId.Value > 0)
                {
                    requestedSessionIds.Add(sessionId.Value);
                }

                requestedSessionIds.AddRange(ParseCsvToIntList(sessionIds));
                requestedSessionIds.AddRange(ParseCsvToIntList(sessionIdsAlt));
                requestedSessionIds = requestedSessionIds
                    .Where(x => x > 0)
                    .Distinct()
                    .OrderBy(x => x)
                    .ToList();

                if ((sessionId.HasValue || !string.IsNullOrWhiteSpace(sessionIds) || !string.IsNullOrWhiteSpace(sessionIdsAlt))
                    && requestedSessionIds.Count == 0)
                {
                    return BadRequest(new { message = "Provide a valid sessionId or comma-separated sessionIds/session_ids." });
                }

                var isWithStatusRoute = Request?.Path.Value?.EndsWith(
                    "/GetSubSessionAnalyticsWithStatus",
                    StringComparison.OrdinalIgnoreCase) == true
                    || string.Equals(Request?.Query["includeStatus"], "1", StringComparison.OrdinalIgnoreCase);

                var cacheKey = BuildMapViewCacheKey(
                    "subsession-v14",
                    BuildSessionIdsCachePart(requestedSessionIds),
                    projectId ?? 0,
                    isWithStatusRoute ? "with-status" : "base");

                var cached = await TryGetMapViewCacheAsync<object>(cacheKey);
                if (cached != null)
                    return Json(cached);

                var conn = db.Database.GetDbConnection();
                if (conn.State != ConnectionState.Open)
                {
                    await conn.OpenAsync();
                }

                // Read the table schema once. This endpoint supports multiple legacy column names,
                // but querying INFORMATION_SCHEMA once per candidate field adds avoidable latency.
                var subSessionColumns = await GetTableColumnSetAsync(conn, "tbl_sub_session");
                string? FindSubSessionColumn(params string[] candidates) =>
                    candidates.FirstOrDefault(subSessionColumns.Contains);

                var subSessionTypeColumn = FindSubSessionColumn(
                    "sub_session_type",
                    "session_type",
                    "type",
                    "test_type",
                    "service_type");

                var subSessionTypeSql = subSessionTypeColumn != null
                    ? $"`{subSessionTypeColumn.Replace("`", "``")}`"
                    : @"
                        CASE
                            WHEN JSON_VALID(json_data) THEN COALESCE(
                                JSON_UNQUOTE(JSON_EXTRACT(json_data, '$.sub_session_type')),
                                JSON_UNQUOTE(JSON_EXTRACT(json_data, '$.session_type')),
                                JSON_UNQUOTE(JSON_EXTRACT(json_data, '$.type')),
                                JSON_UNQUOTE(JSON_EXTRACT(json_data, '$.test_type')),
                                JSON_UNQUOTE(JSON_EXTRACT(json_data, '$.service_type'))
                            )
                            ELSE NULL
                        END";

                var resultStatusColumn = FindSubSessionColumn("status");

                var resultStatusSql = resultStatusColumn != null
                    ? @"
                        CASE
                            WHEN JSON_VALID(json_data) THEN COALESCE(
                                NULLIF(TRIM(JSON_UNQUOTE(JSON_EXTRACT(json_data, '$.result_status'))), ''),
                                NULLIF(TRIM(JSON_UNQUOTE(JSON_EXTRACT(json_data, '$.connection_status'))), ''),
                                NULLIF(TRIM(JSON_UNQUOTE(JSON_EXTRACT(json_data, '$.call_status'))), ''),
                                NULLIF(TRIM(CAST(`" + resultStatusColumn.Replace("`", "``") + @"` AS CHAR)), '')
                            )
                            ELSE NULLIF(TRIM(CAST(`" + resultStatusColumn.Replace("`", "``") + @"` AS CHAR)), '')
                        END"
                    : @"
                        CASE
                            WHEN JSON_VALID(json_data) THEN NULLIF(TRIM(JSON_UNQUOTE(JSON_EXTRACT(json_data, '$.result_status'))), '')
                            ELSE NULL
                        END";

                var numberSql = @"
                    CASE
                        WHEN JSON_VALID(json_data) THEN COALESCE(
                            NULLIF(TRIM(JSON_UNQUOTE(JSON_EXTRACT(json_data, '$.number'))), ''),
                            NULLIF(TRIM(JSON_UNQUOTE(JSON_EXTRACT(json_data, '$.phone_number'))), ''),
                            NULLIF(TRIM(JSON_UNQUOTE(JSON_EXTRACT(json_data, '$.msisdn'))), '')
                        )
                        ELSE NULL
                    END";

                var directionSql = @"
                    CASE
                        WHEN JSON_VALID(json_data) THEN COALESCE(
                            NULLIF(TRIM(JSON_UNQUOTE(JSON_EXTRACT(json_data, '$.direction'))), ''),
                            NULLIF(TRIM(JSON_UNQUOTE(JSON_EXTRACT(json_data, '$.call_direction'))), '')
                        )
                        ELSE NULL
                    END";

                var durationColumn = FindSubSessionColumn(
                    "duration_ms",
                    "duration",
                    "call_duration_ms");

                var speedColumn = FindSubSessionColumn("speed_kbps", "speed");

                var fileSizeColumn = FindSubSessionColumn("file_size_bytes", "file_size");

                var durationSql = durationColumn != null
                    ? $"NULLIF(TRIM(CAST(`{durationColumn.Replace("`", "``")}` AS CHAR)), '')"
                    : @"
                        CASE
                            WHEN JSON_VALID(json_data) THEN JSON_UNQUOTE(JSON_EXTRACT(json_data, '$.duration_ms'))
                            ELSE NULL
                        END";

                var setupSql = @"
    CASE
        WHEN JSON_VALID(json_data) THEN COALESCE(
            NULLIF(TRIM(JSON_UNQUOTE(JSON_EXTRACT(json_data, '$.setup_ms'))), ''),
            NULLIF(TRIM(JSON_UNQUOTE(JSON_EXTRACT(json_data, '$.setup_time'))), ''),
            NULLIF(TRIM(JSON_UNQUOTE(JSON_EXTRACT(json_data, '$.setupTime'))), ''),
            NULLIF(TRIM(JSON_UNQUOTE(JSON_EXTRACT(json_data, '$.call_setup_ms'))), ''),
            NULLIF(TRIM(JSON_UNQUOTE(JSON_EXTRACT(json_data, '$.callSetupMs'))), ''),
            NULLIF(TRIM(JSON_UNQUOTE(JSON_EXTRACT(json_data, '$.call_setup_time'))), ''),
            NULLIF(TRIM(JSON_UNQUOTE(JSON_EXTRACT(json_data, '$.callSetupTime'))), '')
        )
        ELSE NULL
    END";

                var speedSql = speedColumn != null
                    ? $"NULLIF(TRIM(CAST(`{speedColumn.Replace("`", "``")}` AS CHAR)), '')"
                    : @"
                        CASE
                            WHEN JSON_VALID(json_data) THEN JSON_UNQUOTE(JSON_EXTRACT(json_data, '$.speed_kbps'))
                            ELSE NULL
                        END";

                var fileSizeSql = fileSizeColumn != null
                    ? $"NULLIF(TRIM(CAST(`{fileSizeColumn.Replace("`", "``")}` AS CHAR)), '')"
                    : @"
                        CASE
                            WHEN JSON_VALID(json_data) THEN JSON_UNQUOTE(JSON_EXTRACT(json_data, '$.file_size_bytes'))
                            ELSE NULL
                        END";

                var requestedSessionParamNames = requestedSessionIds
                    .Select((_, i) => $"@sid{i}")
                    .ToList();

                var sql = @"
                    SELECT
                        id,
                        session_id,
                        sub_session_id,
                        " + subSessionTypeSql + @" AS sub_session_type,
                        start_lat,
                        start_lon,
                        end_lat,
                        end_lon,
                        " + durationSql + @" AS duration_ms,
                        " + setupSql + @" AS setup_ms,
                        " + speedSql + @" AS speed_kbps,
                        " + fileSizeSql + @" AS file_size_bytes,
                        " + resultStatusSql + @" AS result_status,
                        " + numberSql + @" AS number,
                        " + directionSql + @" AS direction
                    FROM tbl_sub_session ss
                    WHERE ss.session_id IS NOT NULL";

                if (requestedSessionParamNames.Count > 0)
                {
                    sql += $" AND ss.session_id IN ({string.Join(", ", requestedSessionParamNames)})";
                }

                if (projectId.HasValue && projectId.Value > 0)
                {
                    sql += @"
                      AND EXISTS (
                          SELECT 1
                          FROM map_regions p
                          WHERE p.tbl_project_id = @projectId
                            AND p.status = 1
                            AND p.region IS NOT NULL
                            AND NOT ST_IsEmpty(p.region)
                            AND ss.start_lat IS NOT NULL
                            AND ss.start_lon IS NOT NULL
                            AND ss.end_lat IS NOT NULL
                            AND ss.end_lon IS NOT NULL
                            AND ST_Contains(p.region, ST_SRID(POINT(ss.start_lon, ss.start_lat), 4326))
                            AND ST_Contains(p.region, ST_SRID(POINT(ss.end_lon, ss.end_lat), 4326))
                      )";
                }

                sql += " ORDER BY id ASC;";

                var sessionMap = new Dictionary<int, SubSessionAnalyticsAccumulator>();
                var overall = new SubSessionAnalyticsAccumulator();

                await using var cmd = conn.CreateCommand();
                cmd.CommandText = sql;
                cmd.CommandTimeout = 180;

                for (var i = 0; i < requestedSessionIds.Count; i++)
                {
                    AddParam(cmd, $"@sid{i}", requestedSessionIds[i]);
                }

                if (projectId.HasValue && projectId.Value > 0)
                {
                    AddParam(cmd, "@projectId", projectId.Value);
                }
                {
                    await using var reader = await cmd.ExecuteReaderAsync();
                    while (await reader.ReadAsync())
                    {
                        if (reader.IsDBNull(0))
                        {
                            continue;
                        }

                        var rowId = Convert.ToInt64(reader.GetValue(0));
                        var currentSessionId = Convert.ToInt32(reader.GetValue(1));
                        long? subSessionId = reader.IsDBNull(2) ? null : Convert.ToInt64(reader.GetValue(2));
                        var subSessionType = reader.IsDBNull(3) ? null : reader.GetValue(3)?.ToString();
                        float? subSessionStartLat = TryParseNullableFloat(reader.IsDBNull(4) ? null : reader.GetValue(4)?.ToString());
                        float? subSessionStartLon = TryParseNullableFloat(reader.IsDBNull(5) ? null : reader.GetValue(5)?.ToString());
                        float? subSessionEndLat = TryParseNullableFloat(reader.IsDBNull(6) ? null : reader.GetValue(6)?.ToString());
                        float? subSessionEndLon = TryParseNullableFloat(reader.IsDBNull(7) ? null : reader.GetValue(7)?.ToString());
                        var durationMs = TryParseNullableDouble(reader.IsDBNull(8) ? null : reader.GetValue(8)?.ToString());
                        var setupMs = TryParseNullableDouble(reader.IsDBNull(9) ? null : reader.GetValue(9)?.ToString());
                        var speedKbps = TryParseNullableDouble(reader.IsDBNull(10) ? null : reader.GetValue(10)?.ToString());
                        var fileSizeBytes = TryParseNullableDouble(reader.IsDBNull(11) ? null : reader.GetValue(11)?.ToString());
                        var resultStatus = reader.IsDBNull(12) ? null : reader.GetValue(12)?.ToString();
                        var number = reader.IsDBNull(13) ? null : reader.GetValue(13)?.ToString();
                        var direction = reader.IsDBNull(14) ? null : reader.GetValue(14)?.ToString();

                        if (!sessionMap.TryGetValue(currentSessionId, out var sessionAgg))
                        {
                            sessionAgg = new SubSessionAnalyticsAccumulator { SessionId = currentSessionId };
                            sessionMap[currentSessionId] = sessionAgg;
                        }

                        sessionAgg.AddSubSession(subSessionId);
                        sessionAgg.AddSubSessionLocation(rowId, subSessionId, subSessionType, number, direction, subSessionStartLat, subSessionStartLon, subSessionEndLat, subSessionEndLon, durationMs, setupMs, resultStatus);
                        sessionAgg.AddMetrics(durationMs, setupMs, speedKbps, fileSizeBytes, resultStatus);

                        overall.AddMetrics(durationMs, setupMs, speedKbps, fileSizeBytes, resultStatus);
                    }
                }

                var sessionIdsToLoad = sessionMap.Keys.ToList();
                if (sessionIdsToLoad.Count > 0)
                {
                    var sessionCoordinates = await db.tbl_session
                        .AsNoTracking()
                        .Where(s => s.id.HasValue && sessionIdsToLoad.Contains(s.id.Value))
                        .Select(s => new
                        {
                            s.id,
                            s.start_lat,
                            s.start_lon,
                            s.end_lat,
                            s.end_lon
                        })
                        .ToListAsync();

                    foreach (var sessionCoordinate in sessionCoordinates)
                    {
                        if (sessionCoordinate.id.HasValue && sessionMap.TryGetValue(sessionCoordinate.id.Value, out var sessionAgg))
                        {
                            sessionAgg.StartLat = sessionCoordinate.start_lat;
                            sessionAgg.StartLon = sessionCoordinate.start_lon;
                            sessionAgg.EndLat = sessionCoordinate.end_lat;
                            sessionAgg.EndLon = sessionCoordinate.end_lon;
                        }
                    }
                }

                var sessions = sessionMap.Values
                    .OrderBy(x => x.SessionId)
                    .Select(x => x.ToResponse())
                    .ToList();

                object response;
                if (isWithStatusRoute)
                {
                    response = new
                    {
                        status_mode = "column_status_numeric_v1",
                        requested_session_ids = requestedSessionIds,
                        data = sessions,
                        summary = overall.ToMetricsResponse(),
                        status = sessions.Count > 0 ? 1 : 2
                    };
                }
                else
                {
                    response = new
                    {
                        status_mode = "column_status_numeric_v1",
                        requested_session_ids = requestedSessionIds,
                        data = sessions,
                        summary = overall.ToMetricsResponse()
                    };
                }

                await SetMapViewCacheAsync(cacheKey, response, 15);
                return Json(response);
            }
            catch (Exception ex)
            {
                return StatusCode(500, new
                {
                    message = "An error occurred while fetching sub-session analytics.",
                    details = SafeException.Get(ex)
                });
            }
        }

        [HttpGet("GetDiagnosticCallSummary")]
        [HttpGet("GetEventL3CallSummary")]
        public async Task<IActionResult> GetDiagnosticCallSummary(
            [FromQuery] int? sessionId = null,
            [FromQuery] string? sessionIds = null,
            [FromQuery(Name = "session_ids")] string? sessionIdsAlt = null,
            [FromQuery] int? uploadId = null,
            [FromQuery] int take = 20000)
        {
            try
            {
                var requestedSessionIds = new List<int>();
                if (sessionId.HasValue && sessionId.Value > 0)
                {
                    requestedSessionIds.Add(sessionId.Value);
                }

                requestedSessionIds.AddRange(ParseCsvToIntList(sessionIds));
                requestedSessionIds.AddRange(ParseCsvToIntList(sessionIdsAlt));
                requestedSessionIds = requestedSessionIds
                    .Where(x => x > 0)
                    .Distinct()
                    .OrderBy(x => x)
                    .ToList();

                if (!uploadId.HasValue && requestedSessionIds.Count == 0)
                {
                    return BadRequest(new
                    {
                        status = 0,
                        message = "Provide uploadId, sessionId, or comma-separated sessionIds/session_ids."
                    });
                }

                take = Math.Clamp(take, 1, 50000);

                var conn = db.Database.GetDbConnection();
                if (conn.State != ConnectionState.Open)
                {
                    await conn.OpenAsync();
                }

                var hasEventTable = await DiagnosticTableExistsAsync(conn, "tbl_event_log");
                var hasL3Table = await DiagnosticTableExistsAsync(conn, "tbl_l3_log");

                var events = hasEventTable
                    ? await LoadDiagnosticEventRowsAsync(conn, requestedSessionIds, uploadId, take)
                    : new List<DiagnosticEventRow>();
                var l3Rows = hasL3Table
                    ? await LoadDiagnosticL3RowsAsync(conn, requestedSessionIds, uploadId, take)
                    : new List<DiagnosticL3Row>();

                var calls = BuildDiagnosticCallRows(events, l3Rows);
                var timelineRows = BuildDiagnosticTimelineRows(events, l3Rows, calls);
                var frontendCalls = BuildFrontendDiagnosticCalls(calls, timelineRows);
                var connected = calls.Count(x => string.Equals(x.Result, "Connected", StringComparison.OrdinalIgnoreCase));
                var dropped = calls.Count(x => string.Equals(x.Result, "Dropped", StringComparison.OrdinalIgnoreCase));
                var notConnected = calls.Count(x => string.Equals(x.Result, "Not Connected", StringComparison.OrdinalIgnoreCase));
                var analyzer = BuildDiagnosticAnalyzerSummary(timelineRows, calls, connected, dropped, notConnected);
                var flowModels = BuildDiagnosticFlowModels();
                var setupValues = calls
                    .Where(x => x.SetupTimeSeconds.HasValue
                        && string.Equals(x.Result, "Connected", StringComparison.OrdinalIgnoreCase))
                    .Select(x => x.SetupTimeSeconds!.Value)
                    .ToList();
                var durationValues = calls
                    .Where(x => x.CallDurationSeconds.HasValue
                        && string.Equals(x.Result, "Connected", StringComparison.OrdinalIgnoreCase))
                    .Select(x => x.CallDurationSeconds!.Value)
                    .ToList();

                return Json(new
                {
                    status = 1,
                    filters = new
                    {
                        upload_id = uploadId,
                        session_ids = requestedSessionIds,
                        take
                    },
                    summary = new
                    {
                        total_call_attempts = calls.Count,
                        totalCalls = calls.Count,
                        connected,
                        dropped,
                        not_connected = notConnected,
                        notConnected,
                        avg_call_setup_seconds = setupValues.Count > 0 ? Math.Round(setupValues.Average(), 2) : (double?)null,
                        avg_connected_duration_seconds = durationValues.Count > 0 ? Math.Round(durationValues.Average(), 2) : (double?)null,
                        averageSetupTime = setupValues.Count > 0 ? (int)Math.Round(setupValues.Average() * 1000) : 0,
                        averageTalkTime = durationValues.Count > 0 ? (int)Math.Round(durationValues.Average() * 1000) : 0,
                        totalDurationMs = (int)Math.Round(durationValues.Sum() * 1000),
                        totalConnectedDurationMs = (int)Math.Round(durationValues.Sum() * 1000),
                        totalAttemptDurationMs = (int)Math.Round(calls.Where(x => x.StartSeconds.HasValue && x.EndSeconds.HasValue).Sum(x => SecondsBetween(TimeSpan.FromSeconds(x.StartSeconds!.Value), TimeSpan.FromSeconds(x.EndSeconds!.Value))) * 1000),
                        successRate = calls.Count > 0 ? Math.Round((double)connected / calls.Count, 3) : 0,
                        busy = calls.Count(x => string.Equals(x.StatusDetail, "Busy", StringComparison.OrdinalIgnoreCase)),
                        rejected = calls.Count(x => string.Equals(x.StatusDetail, "Rejected", StringComparison.OrdinalIgnoreCase)),
                        setupFailures = calls.Count(x => string.Equals(x.StatusDetail, "Call Setup Failure", StringComparison.OrdinalIgnoreCase)),
                        ongoing = calls.Count(x => string.Equals(x.StatusDetail, "In Progress", StringComparison.OrdinalIgnoreCase)),
                        unknown = calls.Count(x => string.Equals(x.StatusDetail, "Unknown", StringComparison.OrdinalIgnoreCase)),
                        calls = frontendCalls
                    },
                    calls = calls.Select(x => new
                    {
                        call = x.Call,
                        id = x.FrontendId,
                        session_id = x.SessionId,
                        start = x.Start,
                        end = x.End,
                        technology = x.Technology,
                        result = x.Result,
                        status = x.Result,
                        detailedStatus = x.StatusDetail,
                        status_detail = x.StatusDetail,
                        setup_time_seconds = x.SetupTimeSeconds,
                        setup_time = FormatDiagnosticDuration(x.SetupTimeSeconds),
                        callSetupTimeMs = ToMilliseconds(x.SetupTimeSeconds),
                        setupTimeMs = ToMilliseconds(x.SetupTimeSeconds),
                        call_duration_seconds = x.CallDurationSeconds,
                        call_duration = FormatDiagnosticDuration(x.CallDurationSeconds),
                        connectedDurationMs = ToMilliseconds(x.CallDurationSeconds),
                        talkTimeMs = ToMilliseconds(x.CallDurationSeconds),
                        durationMs = ToMilliseconds(x.CallDurationSeconds),
                        disconnectReason = x.Reason,
                        reason = x.Reason
                    }),
                    rows = timelineRows,
                    timeline = timelineRows,
                    analyzer,
                    flow_models = flowModels,
                    flowModels,
                    flow_model_count = flowModels.Count,
                    frontend_summary = new
                    {
                        totalCalls = calls.Count,
                        connected,
                        dropped,
                        notConnected,
                        averageSetupTime = setupValues.Count > 0 ? (int)Math.Round(setupValues.Average() * 1000) : 0,
                        averageTalkTime = durationValues.Count > 0 ? (int)Math.Round(durationValues.Average() * 1000) : 0,
                        totalDurationMs = (int)Math.Round(durationValues.Sum() * 1000),
                        totalConnectedDurationMs = (int)Math.Round(durationValues.Sum() * 1000),
                        totalAttemptDurationMs = (int)Math.Round(calls.Where(x => x.StartSeconds.HasValue && x.EndSeconds.HasValue).Sum(x => SecondsBetween(TimeSpan.FromSeconds(x.StartSeconds!.Value), TimeSpan.FromSeconds(x.EndSeconds!.Value))) * 1000),
                        successRate = calls.Count > 0 ? Math.Round((double)connected / calls.Count, 3) : 0,
                        busy = calls.Count(x => string.Equals(x.StatusDetail, "Busy", StringComparison.OrdinalIgnoreCase)),
                        rejected = calls.Count(x => string.Equals(x.StatusDetail, "Rejected", StringComparison.OrdinalIgnoreCase)),
                        setupFailures = calls.Count(x => string.Equals(x.StatusDetail, "Call Setup Failure", StringComparison.OrdinalIgnoreCase)),
                        ongoing = calls.Count(x => string.Equals(x.StatusDetail, "In Progress", StringComparison.OrdinalIgnoreCase)),
                        unknown = calls.Count(x => string.Equals(x.StatusDetail, "Unknown", StringComparison.OrdinalIgnoreCase)),
                        calls = frontendCalls
                    },
                    data = new
                    {
                        events = events.Select(x => new
                        {
                            x.Id,
                            upload_id = x.UploadId,
                            session_id = x.SessionId,
                            x.SourceFileName,
                            x.RowNo,
                            timestamp = x.TimestampText,
                            x.Latitude,
                            x.Longitude,
                            x.Category,
                            event_name = x.EventName,
                            x.Detail,
                            x.Cause,
                            x.Source,
                            x.Severity
                        }),
                        l3 = l3Rows.Select(x => new
                        {
                            x.Id,
                            upload_id = x.UploadId,
                            session_id = x.SessionId,
                            x.SourceFileName,
                            x.SourceFileType,
                            x.RowNo,
                            timestamp = x.TimestampText,
                            x.Latitude,
                            x.Longitude,
                            x.Category,
                            x.Message,
                            x.Detail,
                            x.Cause,
                            x.Source,
                            x.Severity,
                            raw_text = x.RawText
                        })
                    }
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new
                {
                    status = 0,
                    message = "An error occurred while calculating event/L3 call summary.",
                    details = SafeException.Get(ex)
                });
            }
        }

        [HttpGet("GetDiagnosticTabCounts")]
        public async Task<IActionResult> GetDiagnosticTabCounts(
            [FromQuery] int? sessionId = null,
            [FromQuery] string? sessionIds = null,
            [FromQuery(Name = "session_ids")] string? sessionIdsAlt = null,
            [FromQuery] int? uploadId = null,
            [FromQuery] int take = 50000)
        {
            try
            {
                var request = ParseDiagnosticQuery(sessionId, sessionIds, sessionIdsAlt, uploadId, take);
                if (request.Error != null)
                    return request.Error;

                var conn = await OpenDiagnosticConnectionAsync();
                var eventCount = await CountDiagnosticRowsAsync(conn, "tbl_event_log", request.SessionIds, request.UploadId);
                var l3Count = await CountDiagnosticRowsAsync(conn, "tbl_l3_log", request.SessionIds, request.UploadId);

                var events = eventCount > 0
                    ? await LoadDiagnosticEventRowsAsync(conn, request.SessionIds, request.UploadId, request.Take)
                    : new List<DiagnosticEventRow>();
                var l3Rows = l3Count > 0
                    ? await LoadDiagnosticL3RowsAsync(conn, request.SessionIds, request.UploadId, request.Take)
                    : new List<DiagnosticL3Row>();
                var calls = BuildDiagnosticCallRows(events, l3Rows);
                var rows = BuildDiagnosticTimelineRows(events, l3Rows, calls);
                var connected = calls.Count(x => string.Equals(x.Result, "Connected", StringComparison.OrdinalIgnoreCase));
                var dropped = calls.Count(x => string.Equals(x.Result, "Dropped", StringComparison.OrdinalIgnoreCase));
                var notConnected = calls.Count(x => string.Equals(x.Result, "Not Connected", StringComparison.OrdinalIgnoreCase));
                dynamic analyzer = BuildDiagnosticAnalyzerSummary(rows, calls, connected, dropped, notConnected);

                return Json(new
                {
                    status = 1,
                    map_view_count = rows.Count,
                    excel_view_count = rows.Count,
                    analyzer_count = analyzer.stats.totalProcedures,
                    flow_model_count = BuildDiagnosticFlowModels().Count,
                    l3_count = l3Count,
                    event_count = eventCount,
                    calls = calls.Count,
                    connected,
                    dropped,
                    not_connected = notConnected
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { status = 0, message = "An error occurred while fetching diagnostic tab counts.", details = SafeException.Get(ex) });
            }
        }

        [HttpGet("GetDiagnosticExcelRows")]
        [HttpGet("GetDiagnosticMapRows")]
        public async Task<IActionResult> GetDiagnosticExcelRows(
            [FromQuery] int? sessionId = null,
            [FromQuery] string? sessionIds = null,
            [FromQuery(Name = "session_ids")] string? sessionIdsAlt = null,
            [FromQuery] int? uploadId = null,
            [FromQuery] int take = 20000)
        {
            try
            {
                var request = ParseDiagnosticQuery(sessionId, sessionIds, sessionIdsAlt, uploadId, take);
                if (request.Error != null)
                    return request.Error;

                var conn = await OpenDiagnosticConnectionAsync();
                var events = await LoadDiagnosticEventRowsAsync(conn, request.SessionIds, request.UploadId, request.Take);
                var l3Rows = await LoadDiagnosticL3RowsAsync(conn, request.SessionIds, request.UploadId, request.Take);
                var calls = BuildDiagnosticCallRows(events, l3Rows);
                var rows = BuildDiagnosticTimelineRows(events, l3Rows, calls);

                return Json(new
                {
                    status = 1,
                    count = rows.Count,
                    rows,
                    calls = BuildFrontendDiagnosticCalls(calls, rows)
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { status = 0, message = "An error occurred while fetching diagnostic rows.", details = SafeException.Get(ex) });
            }
        }

        [HttpGet("GetDiagnosticCallSummaryOnly")]
        public async Task<IActionResult> GetDiagnosticCallSummaryOnly(
            [FromQuery] int? sessionId = null,
            [FromQuery] string? sessionIds = null,
            [FromQuery(Name = "session_ids")] string? sessionIdsAlt = null,
            [FromQuery] int? uploadId = null,
            [FromQuery] int take = 20000)
        {
            try
            {
                var request = ParseDiagnosticQuery(sessionId, sessionIds, sessionIdsAlt, uploadId, take);
                if (request.Error != null)
                    return request.Error;

                var conn = await OpenDiagnosticConnectionAsync();
                var storedSummary = await LoadPersistedDiagnosticCallSummaryAsync(conn, request.SessionIds, request.UploadId);
                if (storedSummary != null)
                    return Json(new { status = 1, summary = storedSummary });

                var events = await LoadDiagnosticEventRowsAsync(conn, request.SessionIds, request.UploadId, request.Take);
                var l3Rows = await LoadDiagnosticL3RowsAsync(conn, request.SessionIds, request.UploadId, request.Take);
                var calls = BuildDiagnosticCallRows(events, l3Rows);
                var rows = BuildDiagnosticTimelineRows(events, l3Rows, calls);
                var frontendCalls = BuildFrontendDiagnosticCalls(calls, rows);
                var connected = calls.Count(x => string.Equals(x.Result, "Connected", StringComparison.OrdinalIgnoreCase));
                var dropped = calls.Count(x => string.Equals(x.Result, "Dropped", StringComparison.OrdinalIgnoreCase));
                var notConnected = calls.Count(x => string.Equals(x.Result, "Not Connected", StringComparison.OrdinalIgnoreCase));
                var setupValues = calls.Where(x => x.SetupTimeSeconds.HasValue
                        && string.Equals(x.Result, "Connected", StringComparison.OrdinalIgnoreCase))
                    .Select(x => x.SetupTimeSeconds!.Value).ToList();
                var durationValues = calls.Where(x => x.CallDurationSeconds.HasValue
                        && string.Equals(x.Result, "Connected", StringComparison.OrdinalIgnoreCase))
                    .Select(x => x.CallDurationSeconds!.Value).ToList();

                if (request.SessionIds.Count == 1)
                {
                    var targetHistoryId = await ResolveL3EventHistoryIdAsync(conn, request.SessionIds[0]);
                    if (targetHistoryId.HasValue)
                    {
                        await PersistDiagnosticCallSummaryAsync(request.SessionIds[0], targetHistoryId.Value, request.UploadId, HttpContext.RequestAborted);
                        var materializedSummary = await LoadPersistedDiagnosticCallSummaryAsync(conn, request.SessionIds, request.UploadId);
                        if (materializedSummary != null)
                            return Json(new { status = 1, summary = materializedSummary });
                    }
                }

                return Json(new
                {
                    status = 1,
                    summary = new
                    {
                        totalCalls = calls.Count,
                        connected,
                        dropped,
                        notConnected,
                        averageSetupTime = setupValues.Count > 0 ? (int)Math.Round(setupValues.Average() * 1000) : 0,
                        averageTalkTime = durationValues.Count > 0 ? (int)Math.Round(durationValues.Average() * 1000) : 0,
                        totalDurationMs = (int)Math.Round(durationValues.Sum() * 1000),
                        totalConnectedDurationMs = (int)Math.Round(durationValues.Sum() * 1000),
                        calls = frontendCalls
                    }
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { status = 0, message = "An error occurred while fetching call summary.", details = SafeException.Get(ex) });
            }
        }

        [NonAction]
        public async Task PersistDiagnosticCallSummaryAsync(
            int sessionId,
            long l3EventHistoryId,
            int? uploadId = null,
            CancellationToken cancellationToken = default)
        {
            if (l3EventHistoryId <= 0 || (sessionId <= 0 && !uploadId.HasValue))
                return;

            var conn = await OpenDiagnosticConnectionAsync();
            var sessionIds = sessionId > 0 ? new List<int> { sessionId } : new List<int>();
            var transaction = db.Database.CurrentTransaction?.GetDbTransaction();
            var events = await LoadDiagnosticEventRowsAsync(conn, sessionIds, uploadId, 50000, transaction);
            var l3Rows = await LoadDiagnosticL3RowsAsync(conn, sessionIds, uploadId, 50000, transaction);
            var calls = BuildDiagnosticCallRows(events, l3Rows);

            await using (var deleteCmd = conn.CreateCommand())
            {
                deleteCmd.Transaction = transaction;
                deleteCmd.CommandText = "DELETE FROM tbl_l3_event_call_summary WHERE tbl_l3_event_history_id = @historyId;";
                AddParam(deleteCmd, "@historyId", l3EventHistoryId);
                await deleteCmd.ExecuteNonQueryAsync(cancellationToken);
            }

            foreach (var call in calls)
            {
                await using var insertCmd = conn.CreateCommand();
                insertCmd.Transaction = transaction;
                insertCmd.CommandText = @"
                    INSERT INTO tbl_l3_event_call_summary
                        (tbl_l3_event_history_id, session_id, call_id, start_time, alerting_time, connected_time,
                         end_time, call_status, technology, setup_time, duration, reason, analysis_version)
                    VALUES
                        (@historyId, @sessionId, @callId, @startTime, @alertingTime, @connectedTime,
                         @endTime, @callStatus, @technology, @setupTime, @duration, @reason, @analysisVersion);";
                AddParam(insertCmd, "@historyId", l3EventHistoryId);
                AddParam(insertCmd, "@sessionId", sessionId > 0 ? sessionId : DBNull.Value);
                AddParam(insertCmd, "@callId", call.FrontendId);
                AddParam(insertCmd, "@startTime", ToDiagnosticIsoTimestamp(call.StartSeconds));
                AddParam(insertCmd, "@alertingTime", call.Alerting);
                AddParam(insertCmd, "@connectedTime", ToDiagnosticIsoTimestamp(call.ConnectedSeconds));
                AddParam(insertCmd, "@endTime", ToDiagnosticIsoTimestamp(call.EndSeconds));
                AddParam(insertCmd, "@callStatus", call.Result);
                AddParam(insertCmd, "@technology", call.Technology);
                AddParam(insertCmd, "@setupTime", ToMilliseconds(call.SetupTimeSeconds) ?? 0);
                AddParam(insertCmd, "@duration", ToMilliseconds(call.CallDurationSeconds) ?? 0);
                AddParam(insertCmd, "@reason", FirstNonEmpty(call.Reason, call.StatusDetail));
                AddParam(insertCmd, "@analysisVersion", DiagnosticCallAnalysisVersion);
                await insertCmd.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        [HttpGet("GetDiagnosticAnalyzerSummary")]
        public async Task<IActionResult> GetDiagnosticAnalyzerSummary(
            [FromQuery] int? sessionId = null,
            [FromQuery] string? sessionIds = null,
            [FromQuery(Name = "session_ids")] string? sessionIdsAlt = null,
            [FromQuery] int? uploadId = null,
            [FromQuery] int take = 50000)
        {
            try
            {
                var request = ParseDiagnosticQuery(sessionId, sessionIds, sessionIdsAlt, uploadId, take);
                if (request.Error != null)
                    return request.Error;

                var conn = await OpenDiagnosticConnectionAsync();
                var events = await LoadDiagnosticEventRowsAsync(conn, request.SessionIds, request.UploadId, request.Take);
                var l3Rows = await LoadDiagnosticL3RowsAsync(conn, request.SessionIds, request.UploadId, request.Take);
                var calls = BuildDiagnosticCallRows(events, l3Rows);
                var rows = BuildDiagnosticTimelineRows(events, l3Rows, calls);
                var connected = calls.Count(x => string.Equals(x.Result, "Connected", StringComparison.OrdinalIgnoreCase));
                var dropped = calls.Count(x => string.Equals(x.Result, "Dropped", StringComparison.OrdinalIgnoreCase));
                var notConnected = calls.Count(x => string.Equals(x.Result, "Not Connected", StringComparison.OrdinalIgnoreCase));

                return Json(new
                {
                    status = 1,
                    analyzer = BuildDiagnosticAnalyzerSummary(rows, calls, connected, dropped, notConnected)
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { status = 0, message = "An error occurred while fetching analyzer summary.", details = SafeException.Get(ex) });
            }
        }

        [HttpGet("GetDiagnosticFlowModels")]
        public IActionResult GetDiagnosticFlowModels()
        {
            var flowModels = BuildDiagnosticFlowModels();
            return Json(new
            {
                status = 1,
                count = flowModels.Count,
                flow_models = flowModels,
                flowModels
            });
        }

        [HttpGet("GetDiagnosticL3Messages")]
        public async Task<IActionResult> GetDiagnosticL3Messages(
            [FromQuery] int? sessionId = null,
            [FromQuery] string? sessionIds = null,
            [FromQuery(Name = "session_ids")] string? sessionIdsAlt = null,
            [FromQuery] int? uploadId = null,
            [FromQuery] int take = 20000)
        {
            try
            {
                var request = ParseDiagnosticQuery(sessionId, sessionIds, sessionIdsAlt, uploadId, take);
                if (request.Error != null)
                    return request.Error;

                var importResult = await EnsureSessionDiagnosticDataAsync(request.SessionIds, HttpContext.RequestAborted);
                if (importResult != null)
                    return importResult;

                var conn = await OpenDiagnosticConnectionAsync();
                var rows = await LoadDiagnosticL3RowsAsync(conn, request.SessionIds, request.UploadId, request.Take);
                return Json(new { status = 1, count = rows.Count, l3 = rows });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { status = 0, message = "An error occurred while fetching L3 messages.", details = SafeException.Get(ex) });
            }
        }

        [HttpGet("GetDiagnosticEvents")]
        public async Task<IActionResult> GetDiagnosticEvents(
            [FromQuery] int? sessionId = null,
            [FromQuery] string? sessionIds = null,
            [FromQuery(Name = "session_ids")] string? sessionIdsAlt = null,
            [FromQuery] int? uploadId = null,
            [FromQuery] int take = 20000)
        {
            try
            {
                var request = ParseDiagnosticQuery(sessionId, sessionIds, sessionIdsAlt, uploadId, take);
                if (request.Error != null)
                    return request.Error;

                var importResult = await EnsureSessionDiagnosticDataAsync(request.SessionIds, HttpContext.RequestAborted);
                if (importResult != null)
                    return importResult;

                var conn = await OpenDiagnosticConnectionAsync();
                var rows = await LoadDiagnosticEventRowsAsync(conn, request.SessionIds, request.UploadId, request.Take);
                return Json(new { status = 1, count = rows.Count, events = rows });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { status = 0, message = "An error occurred while fetching events.", details = SafeException.Get(ex) });
            }
        }

        [HttpGet("GenerateDiagnosticEventAnalyzerPdf")]
        public async Task<IActionResult> GenerateDiagnosticEventAnalyzerPdf(
            [FromQuery] int? sessionId = null,
            [FromQuery] string? sessionIds = null,
            [FromQuery(Name = "session_ids")] string? sessionIdsAlt = null,
            [FromQuery] int? uploadId = null,
            [FromQuery] int take = 50000,
            [FromQuery] int reportRows = 600,
            [FromQuery] string? sourceFileName = null)
        {
            try
            {
                var request = ParseDiagnosticQuery(sessionId, sessionIds, sessionIdsAlt, uploadId, take);
                if (request.Error != null)
                    return request.Error;

                reportRows = Math.Clamp(reportRows, 50, 3000);
                var conn = await OpenDiagnosticConnectionAsync();
                var events = await LoadDiagnosticEventRowsAsync(conn, request.SessionIds, request.UploadId, request.Take);
                var l3Rows = await LoadDiagnosticL3RowsAsync(conn, request.SessionIds, request.UploadId, request.Take);
                var calls = BuildDiagnosticCallRows(events, l3Rows);
                var rows = BuildDiagnosticTimelineRows(events, l3Rows, calls);
                var connected = calls.Count(x => string.Equals(x.Result, "Connected", StringComparison.OrdinalIgnoreCase));
                var dropped = calls.Count(x => string.Equals(x.Result, "Dropped", StringComparison.OrdinalIgnoreCase));
                var notConnected = calls.Count(x => string.Equals(x.Result, "Not Connected", StringComparison.OrdinalIgnoreCase));
                var analyzer = BuildDiagnosticAnalyzerMetrics(rows, calls, connected, dropped, notConnected);
                var fileStem = SanitizeDiagnosticFileStem(sourceFileName ?? $"diagnostic-{request.UploadId?.ToString(CultureInfo.InvariantCulture) ?? string.Join("-", request.SessionIds)}");

                var pdf = BuildDiagnosticAnalyzerPdf(sourceFileName, rows.Take(reportRows).ToList(), rows.Count, calls, analyzer);
                return File(pdf, "application/pdf", $"l3-event-analyzer-report-{fileStem}.pdf");
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { status = 0, message = "An error occurred while generating the analyzer PDF.", details = SafeException.Get(ex) });
            }
        }

        [HttpGet("GenerateDiagnosticL3SummaryPdf")]
        public Task<IActionResult> GenerateDiagnosticL3SummaryPdf(
            [FromQuery] int? sessionId = null,
            [FromQuery] string? sessionIds = null,
            [FromQuery(Name = "session_ids")] string? sessionIdsAlt = null,
            [FromQuery] int? uploadId = null,
            [FromQuery] int take = 50000,
            [FromQuery] int reportRows = 100000,
            [FromQuery] string? sourceFileName = null,
            [FromQuery] L3SummaryFilters? filters = null) =>
            GenerateCombinedL3SummaryAsync(sessionId, sessionIds, sessionIdsAlt, uploadId, take, sourceFileName, filters, true, reportRows);

// ========================================
//  RESPONSE DTO FOR CACHING
// ========================================
public class AvailablePolygonsResponse
{
    public string? currentSessionId { get; set; }
    public List<object> data { get; set; } = new();
}   // ----- helpers -----
        private sealed class DiagnosticQueryRequest
        {
            public List<int> SessionIds { get; init; } = new();
            public int? UploadId { get; init; }
            public int Take { get; init; }
            public IActionResult? Error { get; init; }
        }

        private sealed class PersistedDiagnosticCallSummary
        {
            [JsonPropertyName("totalCalls")]
            public int TotalCalls { get; init; }
            [JsonPropertyName("connected")]
            public int Connected { get; init; }
            [JsonPropertyName("dropped")]
            public int Dropped { get; init; }
            [JsonPropertyName("notConnected")]
            public int NotConnected { get; init; }
            [JsonPropertyName("busy")]
            public int Busy { get; init; }
            [JsonPropertyName("rejected")]
            public int Rejected { get; init; }
            [JsonPropertyName("setupFailures")]
            public int SetupFailures { get; init; }
            [JsonPropertyName("ongoing")]
            public int Ongoing { get; init; }
            [JsonPropertyName("unknown")]
            public int Unknown { get; init; }
            [JsonPropertyName("averageSetupTime")]
            public int AverageSetupTime { get; init; }
            [JsonPropertyName("averageTalkTime")]
            public int AverageTalkTime { get; init; }
            [JsonPropertyName("totalDurationMs")]
            public long TotalDurationMs { get; init; }
            [JsonPropertyName("totalConnectedDurationMs")]
            public long TotalConnectedDurationMs { get; init; }
            [JsonPropertyName("totalAttemptDurationMs")]
            public long TotalAttemptDurationMs { get; init; }
            [JsonPropertyName("successRate")]
            public decimal SuccessRate { get; init; }
            [JsonPropertyName("reason")]
            public string? Reason { get; init; }
            [JsonPropertyName("calls")]
            public JsonElement Calls { get; init; }
        }

        private sealed class SubSessionPolygonScope
        {
            public List<int> ProjectIds { get; } = new();
            public List<int> SessionIdsWithProjectPolygon { get; } = new();
        }

        private static void AddParam(DbCommand cmd, string name, object? value)
        {
            var p = cmd.CreateParameter();
            p.ParameterName = name;
            p.Value = value ?? DBNull.Value;
            cmd.Parameters.Add(p);
        }

        private static void AddParams<T>(DbCommand cmd, string prefix, IReadOnlyList<T> values, List<string> parameterNames)
        {
            for (var i = 0; i < values.Count; i++)
            {
                var parameterName = $"@{prefix}{i}";
                parameterNames.Add(parameterName);
                AddParam(cmd, parameterName, values[i]);
            }
        }

        private DiagnosticQueryRequest ParseDiagnosticQuery(
            int? sessionId,
            string? sessionIds,
            string? sessionIdsAlt,
            int? uploadId,
            int take)
        {
            var requestedSessionIds = new List<int>();
            if (sessionId.HasValue && sessionId.Value > 0)
            {
                requestedSessionIds.Add(sessionId.Value);
            }

            requestedSessionIds.AddRange(ParseCsvToIntList(sessionIds));
            requestedSessionIds.AddRange(ParseCsvToIntList(sessionIdsAlt));
            requestedSessionIds = requestedSessionIds
                .Where(x => x > 0)
                .Distinct()
                .OrderBy(x => x)
                .ToList();

            if (!uploadId.HasValue && requestedSessionIds.Count == 0)
            {
                return new DiagnosticQueryRequest
                {
                    Error = BadRequest(new
                    {
                        status = 0,
                        message = "Provide uploadId, sessionId, or comma-separated sessionIds/session_ids."
                    })
                };
            }

            return new DiagnosticQueryRequest
            {
                SessionIds = requestedSessionIds,
                UploadId = uploadId.HasValue && uploadId.Value > 0 ? uploadId : null,
                Take = Math.Clamp(take, 1, 50000)
            };
        }

        private async Task<DbConnection> OpenDiagnosticConnectionAsync()
        {
            var conn = db.Database.GetDbConnection();
            if (conn.State != ConnectionState.Open)
            {
                await conn.OpenAsync();
            }

            return conn;
        }

        private static async Task<PersistedDiagnosticCallSummary?> LoadPersistedDiagnosticCallSummaryAsync(
            DbConnection conn,
            IReadOnlyList<int> sessionIds,
            int? uploadId)
        {
            if (!await DiagnosticTableExistsAsync(conn, "tbl_l3_event_call_summary"))
                return null;
            if (sessionIds.Count != 1)
                return null;

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                SELECT call_id, start_time, alerting_time, connected_time, end_time, call_status,
                       technology, setup_time, duration, reason
                FROM tbl_l3_event_call_summary
                WHERE session_id = @sessionId
                  AND tbl_l3_event_history_id = (
                      SELECT MAX(id) FROM tbl_l3_event_history WHERE session_id = @sessionId
                  )
                  AND analysis_version = @analysisVersion
                ORDER BY id;";
            AddParam(cmd, "@sessionId", sessionIds[0]);
            AddParam(cmd, "@analysisVersion", DiagnosticCallAnalysisVersion);

            await using var reader = await cmd.ExecuteReaderAsync();
            var calls = new List<FrontendDiagnosticCall>();
            var setupTimes = new List<long>();
            var connectedDurations = new List<long>();
            long totalDuration = 0;
            var reasons = new List<string>();
            while (await reader.ReadAsync())
            {
                var status = ReadString(reader, 5) ?? "Not Connected";
                var setupTime = ReadInt64(reader, 7) ?? 0;
                var duration = ReadInt64(reader, 8) ?? 0;
                var reason = ReadString(reader, 9) ?? string.Empty;
                if (string.Equals(status, "Connected", StringComparison.OrdinalIgnoreCase))
                {
                    if (setupTime > 0) setupTimes.Add(setupTime);
                    if (duration > 0) connectedDurations.Add(duration);
                }
                totalDuration += Math.Max(0, duration);
                if (!string.IsNullOrWhiteSpace(reason)) reasons.Add(reason);

                calls.Add(new FrontendDiagnosticCall
                {
                    Id = ReadString(reader, 0) ?? $"Cl{calls.Count + 1}",
                    StartTime = ReadString(reader, 1),
                    DialTime = ReadString(reader, 1),
                    AlertingTime = ReadString(reader, 2),
                    ConnectedTime = ReadString(reader, 3),
                    EndTime = ReadString(reader, 4),
                    TerminationTime = ReadString(reader, 4),
                    CallSetupTimeMs = (int)Math.Min(int.MaxValue, setupTime),
                    SetupTimeMs = (int)Math.Min(int.MaxValue, setupTime),
                    ConnectedDurationMs = (int)Math.Min(int.MaxValue, duration),
                    TalkTimeMs = (int)Math.Min(int.MaxValue, duration),
                    DurationMs = (int)Math.Min(int.MaxValue, duration),
                    TotalDurationMs = (int)Math.Min(int.MaxValue, duration),
                    Status = status,
                    DetailedStatus = reason,
                    CallResult = status,
                    Classification = status,
                    TechnologyStart = ReadString(reader, 6) ?? "Unknown",
                    TechnologyEnd = ReadString(reader, 6) ?? "Unknown",
                    DisconnectReason = reason
                });
            }

            if (calls.Count == 0)
                return null;

            var connected = calls.Count(call => string.Equals(call.Status, "Connected", StringComparison.OrdinalIgnoreCase));
            var dropped = calls.Count(call => string.Equals(call.Status, "Dropped", StringComparison.OrdinalIgnoreCase));
            var notConnected = calls.Count - connected - dropped;
            var callsElement = System.Text.Json.JsonSerializer.SerializeToElement(calls, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase
            });

            return new PersistedDiagnosticCallSummary
            {
                TotalCalls = calls.Count,
                Connected = connected,
                Dropped = dropped,
                NotConnected = notConnected,
                AverageSetupTime = setupTimes.Count > 0 ? (int)Math.Min(int.MaxValue, Math.Round(setupTimes.Average())) : 0,
                AverageTalkTime = connectedDurations.Count > 0 ? (int)Math.Min(int.MaxValue, Math.Round(connectedDurations.Average())) : 0,
                TotalDurationMs = totalDuration,
                TotalConnectedDurationMs = totalDuration,
                SuccessRate = calls.Count > 0 ? Math.Round((decimal)connected / calls.Count, 5) : 0,
                Reason = string.Join("; ", reasons.Distinct(StringComparer.OrdinalIgnoreCase)),
                Calls = callsElement
            };
        }

        private static async Task<long?> ResolveL3EventHistoryIdAsync(DbConnection conn, int sessionId)
        {
            if (!await DiagnosticTableExistsAsync(conn, "tbl_l3_event_history"))
                return null;

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT MAX(id) FROM tbl_l3_event_history WHERE session_id = @sessionId;";
            AddParam(cmd, "@sessionId", sessionId);
            var value = await cmd.ExecuteScalarAsync();
            return value == null || value == DBNull.Value
                ? null
                : Convert.ToInt64(value, CultureInfo.InvariantCulture);
        }

        private sealed class DiagnosticEventRow
        {
            public long Id { get; init; }
            public int? UploadId { get; init; }
            public int? SessionId { get; init; }
            public string? SourceFileName { get; init; }
            public int? RowNo { get; init; }
            public string? TimestampText { get; init; }
            public double? Latitude { get; init; }
            public double? Longitude { get; init; }
            public string? Category { get; init; }
            public string? Direction { get; init; }
            public string? Channel { get; init; }
            public string? EventName { get; init; }
            public string? Detail { get; init; }
            public string? Cause { get; init; }
            public string? Source { get; init; }
            public string? Severity { get; init; }
            private bool timeParsed;
            private TimeSpan? eventTime;
            public TimeSpan? EventTime
            {
                get
                {
                    if (!timeParsed) { eventTime = ParseDiagnosticTime(TimestampText); timeParsed = true; }
                    return eventTime;
                }
            }
            public string Text => string.Join(" ", new[] { Category, EventName, Detail, Cause, Source, Severity }.Where(x => !string.IsNullOrWhiteSpace(x)));
        }

        private sealed class DiagnosticL3Row
        {
            public long Id { get; init; }
            public int? UploadId { get; init; }
            public int? SessionId { get; init; }
            public string? SourceFileName { get; init; }
            public string? SourceFileType { get; init; }
            public int? RowNo { get; init; }
            public string? TimestampText { get; init; }
            public double? Latitude { get; init; }
            public double? Longitude { get; init; }
            public string? Category { get; init; }
            public string? Direction { get; init; }
            public string? Channel { get; init; }
            public string? Message { get; init; }
            public string? Detail { get; init; }
            public string? Cause { get; init; }
            public string? Source { get; init; }
            public string? Severity { get; init; }
            public string? RawText { get; init; }
            private bool timeParsed;
            private TimeSpan? eventTime;
            public TimeSpan? EventTime
            {
                get
                {
                    if (!timeParsed) { eventTime = ParseDiagnosticTime(TimestampText); timeParsed = true; }
                    return eventTime;
                }
            }
            public string Text => string.Join(" ", new[] { Category, Message, Detail, Cause, RawText, Source, Severity }.Where(x => !string.IsNullOrWhiteSpace(x)));
        }

        private sealed class DiagnosticCallRow
        {
            public string Call { get; init; } = string.Empty;
            public string FrontendId { get; init; } = string.Empty;
            public int? SessionId { get; init; }
            public string? Start { get; init; }
            public string? Alerting { get; init; }
            public string? End { get; init; }
            public double? StartSeconds { get; init; }
            public double? ConnectedSeconds { get; init; }
            public double? EndSeconds { get; init; }
            public string Technology { get; init; } = "Unknown";
            public string Result { get; init; } = "Not Connected";
            public string StatusDetail { get; init; } = string.Empty;
            public double? SetupTimeSeconds { get; init; }
            public double? CallDurationSeconds { get; init; }
            public string Reason { get; init; } = string.Empty;
        }

        private sealed class DiagnosticTimelineRow
        {
            public string Id { get; init; } = string.Empty;
            public string SourceType { get; init; } = string.Empty;
            [System.Text.Json.Serialization.JsonIgnore]
            public string Type { get; init; } = string.Empty;
            [System.Text.Json.Serialization.JsonIgnore]
            public long SourceId { get; init; }
            public int? UploadId { get; init; }
            public int? SessionId { get; init; }
            public string? SourceFile { get; init; }
            public int? SourceIndex { get; init; }
            public string? TimestampLabel { get; init; }
            [System.Text.Json.Serialization.JsonIgnore]
            public string? Timestamp { get; init; }
            [System.Text.Json.Serialization.JsonIgnore]
            public double? TimeOfDaySeconds { get; init; }
            [System.Text.Json.Serialization.JsonIgnore]
            public string? Category { get; init; }
            [System.Text.Json.Serialization.JsonIgnore]
            public string? SourceCategory { get; init; }
            public string Domain { get; init; } = "Radio";
            public string Title { get; init; } = string.Empty;
            [System.Text.Json.Serialization.JsonIgnore]
            public string OfficialName { get; init; } = string.Empty;
            public string Message { get; init; } = string.Empty;
            public string Summary { get; init; } = string.Empty;
            public string RawMessage { get; init; } = string.Empty;
            public string? Cause { get; init; }
            [System.Text.Json.Serialization.JsonIgnore]
            public string? OriginSource { get; init; }
            public string? Direction { get; init; }
            public string? Channel { get; init; }
            public string Severity { get; init; } = "info";
            public string Technology { get; init; } = "Unknown";
            public string? Interface { get; init; }
            [System.Text.Json.Serialization.JsonIgnore]
            public string? Protocol { get; init; }
            [System.Text.Json.Serialization.JsonIgnore]
            public string? Procedure { get; init; }
            public List<string> ServiceIndicators { get; init; } = new();
            public string? EventKey { get; init; }
            public double? Latitude { get; init; }
            public double? Longitude { get; init; }
            public string? CallId { get; set; }
        }

        private sealed class FrontendDiagnosticCall
        {
            public string Id { get; init; } = string.Empty;
            public string? StartTime { get; init; }
            public string? DialTime { get; init; }
            public string? AlertingTime { get; init; }
            public string? ConnectedTime { get; init; }
            public string? EndTime { get; init; }
            public string? TerminationTime { get; init; }
            public int? CallSetupTimeMs { get; init; }
            public int? SetupTimeMs { get; init; }
            public int? ConnectedDurationMs { get; init; }
            public int? TalkTimeMs { get; init; }
            public int? DurationMs { get; init; }
            public int? AttemptDurationMs { get; init; }
            public int? TotalDurationMs { get; init; }
            public string Status { get; init; } = "Not Connected";
            public string DetailedStatus { get; init; } = string.Empty;
            public string CallResult { get; init; } = string.Empty;
            public string Classification { get; init; } = string.Empty;
            public double Confidence { get; init; } = 0.75;
            public bool ConnectionEstimated { get; init; }
            public string Direction { get; init; } = "Unknown";
            public string TechnologyStart { get; init; } = "Unknown";
            public string TechnologyEnd { get; init; } = "Unknown";
            public string DisconnectReason { get; init; } = string.Empty;
            public int? CauseCode { get; init; }
            public string? CauseName { get; init; }
            public List<object> ConnectedEvidence { get; init; } = new();
            public List<object> ConnectionSupportingEvidence { get; init; } = new();
            public List<object> ReleaseEvidence { get; init; } = new();
            public List<object> HandoverAttempts { get; init; } = new();
            public List<object> SuccessfulHandovers { get; init; } = new();
            public List<object> FailedHandovers { get; init; } = new();
            public List<object> Handovers { get; init; } = new();
            public List<object> RrcRecoveryEvents { get; init; } = new();
            public bool RadioIssueDetected { get; init; }
            public bool RadioRecovered { get; init; }
            public List<DiagnosticTimelineRow> SipEvents { get; init; } = new();
            public List<DiagnosticTimelineRow> ImsEvents { get; init; } = new();
            public List<DiagnosticTimelineRow> L3Events { get; init; } = new();
            public List<DiagnosticTimelineRow> EventEvents { get; init; } = new();
            public List<DiagnosticTimelineRow> Events { get; init; } = new();
            public List<string> Warnings { get; init; } = new();
            public List<string> Recommendations { get; init; } = new();
        }

        private sealed class DiagnosticCallBuilder
        {
            public int? SessionId { get; init; }
            public TimeSpan? StartTime { get; set; }
            public TimeSpan? ConnectedTime { get; set; }
            public TimeSpan? EndTime { get; set; }
            public string? StartText { get; set; }
            public string? EndText { get; set; }
            public TimeSpan? AlertingTime { get; set; }
            public string? AlertingText { get; set; }
            public string Technology { get; set; } = "Unknown";
            public string Result { get; set; } = "Not Connected";
            public string StatusDetail { get; set; } = string.Empty;
            public string Reason { get; set; } = string.Empty;
            public string EvidenceText { get; set; } = string.Empty;
            public List<TimeSpan?> ActiveHints { get; } = new();
            public List<string> Evidence { get; } = new();
        }

        private static async Task<bool> DiagnosticTableExistsAsync(DbConnection conn, string tableName, DbTransaction? transaction = null)
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = @"
                SELECT 1
                FROM INFORMATION_SCHEMA.TABLES
                WHERE TABLE_SCHEMA = DATABASE()
                  AND TABLE_NAME = @tableName
                LIMIT 1;";
            AddParam(cmd, "@tableName", tableName);
            var result = await cmd.ExecuteScalarAsync();
            return result != null && result != DBNull.Value;
        }

        private static async Task<bool> DiagnosticColumnExistsAsync(DbConnection conn, string tableName, string columnName, DbTransaction? transaction = null)
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = @"
                SELECT 1
                FROM INFORMATION_SCHEMA.COLUMNS
                WHERE TABLE_SCHEMA = DATABASE()
                  AND TABLE_NAME = @tableName
                  AND COLUMN_NAME = @columnName
                LIMIT 1;";
            AddParam(cmd, "@tableName", tableName);
            AddParam(cmd, "@columnName", columnName);
            var result = await cmd.ExecuteScalarAsync();
            return result != null && result != DBNull.Value;
        }

        private static async Task<int> CountDiagnosticRowsAsync(
            DbConnection conn,
            string tableName,
            IReadOnlyList<int> sessionIds,
            int? uploadId)
        {
            if (!await DiagnosticTableExistsAsync(conn, tableName))
                return 0;

            await using var cmd = conn.CreateCommand();
            var safeTableName = tableName.Replace("`", "``");
            var whereSql = BuildDiagnosticFilterSql(cmd, sessionIds, uploadId);
            cmd.CommandTimeout = 180;
            cmd.CommandText = $"SELECT COUNT(*) FROM `{safeTableName}`{whereSql};";
            var value = await cmd.ExecuteScalarAsync();
            return value == null || value == DBNull.Value
                ? 0
                : Convert.ToInt32(value, CultureInfo.InvariantCulture);
        }

        private static string BuildDiagnosticFilterSql(DbCommand cmd, IReadOnlyList<int> sessionIds, int? uploadId)
        {
            var where = new List<string>();
            if (sessionIds.Count > 0)
            {
                var names = new List<string>();
                AddParams(cmd, "diagSid", sessionIds, names);
                where.Add($"session_id IN ({string.Join(", ", names)})");
            }

            if (uploadId.HasValue && uploadId.Value > 0)
            {
                AddParam(cmd, "@diagUploadId", uploadId.Value);
                where.Add(@"(
                    tbl_upload_id = @diagUploadId
                    OR tbl_upload_id = (
                        SELECT h.tbl_upload_id
                        FROM tbl_l3_event_history h
                        WHERE h.id = @diagUploadId
                          AND h.tbl_upload_id IS NOT NULL
                        LIMIT 1
                    )
                )");
            }

            return where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : string.Empty;
        }

        private static async Task<List<DiagnosticEventRow>> LoadDiagnosticEventRowsAsync(
            DbConnection conn,
            IReadOnlyList<int> sessionIds,
            int? uploadId,
            int take,
            DbTransaction? transaction = null)
        {
            var rows = new List<DiagnosticEventRow>();
            if (!await DiagnosticTableExistsAsync(conn, "tbl_event_log", transaction))
                return rows;
            var causeSql = await DiagnosticColumnExistsAsync(conn, "tbl_event_log", "cause", transaction)
                ? "cause"
                : "NULL AS cause";

            await using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            var whereSql = BuildDiagnosticFilterSql(cmd, sessionIds, uploadId);
            AddParam(cmd, "@diagTake", take);
            cmd.CommandTimeout = 180;
            cmd.CommandText = @"
                SELECT id, tbl_upload_id, session_id, source_file_name, row_no,
                       COALESCE(NULLIF(timestamp_text, ''), CASE WHEN JSON_VALID(raw_json) THEN COALESCE(
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.timestamp')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.time_stamp')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.datetime')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.date_time')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.time'))
                       ) END) AS timestamp_text,
                       latitude, longitude,
                       COALESCE(NULLIF(category, ''), CASE WHEN JSON_VALID(raw_json) THEN COALESCE(
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.category')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.event_category')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.class')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.group'))
                       ) END) AS category,
                       COALESCE(NULLIF(direction, ''), CASE WHEN JSON_VALID(raw_json) THEN COALESCE(
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.direction')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.dir')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.call_direction'))
                       ) END) AS direction,
                       COALESCE(NULLIF(channel, ''), CASE WHEN JSON_VALID(raw_json) THEN COALESCE(
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.channel')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.chan')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.channel_name')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.channel_number')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.earfcn'))
                       ) END) AS channel,
                       COALESCE(NULLIF(event_name, ''), CASE WHEN JSON_VALID(raw_json) THEN COALESCE(
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.event_name')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.eventname')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.event_type')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.eventtype')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.event')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.name')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.type'))
                       ) END) AS event_name,
                       COALESCE(NULLIF(detail, ''), CASE WHEN JSON_VALID(raw_json) THEN COALESCE(
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.value')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.detail')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.details')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.description')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.info')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.message')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.data'))
                       ) END) AS detail,
                       " + causeSql + @",
                       source, severity
                FROM tbl_event_log" + whereSql + @"
                ORDER BY session_id, id
                LIMIT @diagTake;";

            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                rows.Add(new DiagnosticEventRow
                {
                    Id = ReadInt64(reader, 0) ?? 0,
                    UploadId = ReadInt32(reader, 1),
                    SessionId = ReadInt32(reader, 2),
                    SourceFileName = ReadString(reader, 3),
                    RowNo = ReadInt32(reader, 4),
                    TimestampText = ReadString(reader, 5),
                    Latitude = ReadDouble(reader, 6),
                    Longitude = ReadDouble(reader, 7),
                    Category = ReadString(reader, 8),
                    Direction = ReadString(reader, 9),
                    Channel = ReadString(reader, 10),
                    EventName = ReadString(reader, 11),
                    Detail = ReadString(reader, 12),
                    Cause = ReadString(reader, 13),
                    Source = ReadString(reader, 14),
                    Severity = ReadString(reader, 15)
                });
            }

            return rows;
        }

        private static async Task<List<DiagnosticL3Row>> LoadDiagnosticL3RowsAsync(
            DbConnection conn,
            IReadOnlyList<int> sessionIds,
            int? uploadId,
            int take,
            DbTransaction? transaction = null)
        {
            var rows = new List<DiagnosticL3Row>();
            if (!await DiagnosticTableExistsAsync(conn, "tbl_l3_log", transaction))
                return rows;
            var causeSql = await DiagnosticColumnExistsAsync(conn, "tbl_l3_log", "cause", transaction)
                ? "cause"
                : "NULL AS cause";

            await using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            var whereSql = BuildDiagnosticFilterSql(cmd, sessionIds, uploadId);
            AddParam(cmd, "@diagTake", take);
            cmd.CommandTimeout = 180;
            cmd.CommandText = @"
                SELECT id, tbl_upload_id, session_id, source_file_name, source_file_type, row_no,
                       COALESCE(NULLIF(timestamp_text, ''), CASE WHEN JSON_VALID(raw_json) THEN COALESCE(
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.timestamp')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.time_stamp')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.datetime')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.date_time')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.time'))
                       ) END) AS timestamp_text,
                       latitude, longitude,
                       COALESCE(NULLIF(category, ''), CASE WHEN JSON_VALID(raw_json) THEN COALESCE(
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.category')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.layer')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.protocol')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.stack')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.channel'))
                       ) END) AS category,
                       COALESCE(NULLIF(direction, ''), CASE WHEN JSON_VALID(raw_json) THEN COALESCE(
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.direction')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.dir')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.call_direction'))
                       ) END) AS direction,
                       COALESCE(NULLIF(channel, ''), CASE WHEN JSON_VALID(raw_json) THEN COALESCE(
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.channel')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.chan')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.channel_name')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.channel_number')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.earfcn'))
                       ) END) AS channel,
                       COALESCE(NULLIF(message, ''), CASE WHEN JSON_VALID(raw_json) THEN COALESCE(
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.message_name')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.messagename')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.msg_name')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.message_type')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.messagetype')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.message')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.msg')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.name'))
                       ) END) AS message,
                       COALESCE(NULLIF(detail, ''), CASE WHEN JSON_VALID(raw_json) THEN COALESCE(
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.decode')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.decoded')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.decoded_text')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.detail')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.details')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.text')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.content')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.info')),
                           JSON_UNQUOTE(JSON_EXTRACT(raw_json, '$.description'))
                       ) END) AS detail,
                       " + causeSql + @",
                       source, severity, raw_text
                FROM tbl_l3_log" + whereSql + @"
                ORDER BY session_id, id
                LIMIT @diagTake;";

            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                rows.Add(new DiagnosticL3Row
                {
                    Id = ReadInt64(reader, 0) ?? 0,
                    UploadId = ReadInt32(reader, 1),
                    SessionId = ReadInt32(reader, 2),
                    SourceFileName = ReadString(reader, 3),
                    SourceFileType = ReadString(reader, 4),
                    RowNo = ReadInt32(reader, 5),
                    TimestampText = ReadString(reader, 6),
                    Latitude = ReadDouble(reader, 7),
                    Longitude = ReadDouble(reader, 8),
                    Category = ReadString(reader, 9),
                    Direction = ReadString(reader, 10),
                    Channel = ReadString(reader, 11),
                    Message = ReadString(reader, 12),
                    Detail = ReadString(reader, 13),
                    Cause = ReadString(reader, 14),
                    Source = ReadString(reader, 15),
                    Severity = ReadString(reader, 16),
                    RawText = ReadString(reader, 17)
                });
            }

            return rows;
        }

        private static List<DiagnosticCallRow> BuildDiagnosticCallRows(
            IReadOnlyList<DiagnosticEventRow> events,
            IReadOnlyList<DiagnosticL3Row> l3Rows)
        {
            var calls = new List<DiagnosticCallRow>();
            var activeBySession = new Dictionary<int, DiagnosticCallBuilder>();
            var technologyIndex = new DiagnosticL3TimeIndex(l3Rows);
            var orderedEvents = events
                .Where(IsDiagnosticCallRelated)
                .Where(row => !IsStaleDiagnosticEvent(row))
                .OrderBy(x => x.SessionId ?? 0)
                .ThenBy(x => x.EventTime ?? TimeSpan.Zero)
                .ThenBy(x => x.Id)
                .ToList();

            foreach (var ev in orderedEvents)
            {
                var sessionKey = ev.SessionId ?? 0;
                var text = ev.Text;
                var eventTime = ev.EventTime;
                activeBySession.TryGetValue(sessionKey, out var active);

                var startsCall = IsDiagnosticCallStart(ev);
                var connectedCall = IsDiagnosticCallConnected(ev);
                var endsCall = IsDiagnosticCallEnd(ev);

                if (active != null && IsDiagnosticCallAlerting(ev))
                {
                    active.AlertingTime ??= eventTime;
                    active.AlertingText ??= ev.TimestampText;
                    active.Evidence.Add($"ALERTING|{ev.TimestampText}|{ev.EventName}|{ev.Detail}");
                }

                if (active != null && string.Equals(ev.EventName?.Trim(), "CALL_ACTIVE", StringComparison.OrdinalIgnoreCase))
                {
                    active.ActiveHints.Add(eventTime);
                    active.Evidence.Add($"ACTIVE_HINT|{ev.TimestampText}|{ev.Detail}");
                }

                var explicitNewAttempt = string.Equals(ev.EventName?.Trim(), "CALL_DIAL_INITIATED", StringComparison.OrdinalIgnoreCase);
                if (startsCall && active != null && explicitNewAttempt)
                {
                    active.EndTime ??= eventTime;
                    active.EndText ??= ev.TimestampText;
                    active.Result = active.ConnectedTime.HasValue ? "Connected" : "Not Connected";
                    active.StatusDetail = active.ConnectedTime.HasValue ? "Completed" : "Call Setup Failure";
                    active.Reason = "Call attempt was closed when the next dial attempt started.";
                    FinalizeDiagnosticCall(active, events, l3Rows);
                    calls.Add(ToDiagnosticCallRow(active, calls.Count + 1));
                    activeBySession.Remove(sessionKey);
                    active = null;
                }

                if (startsCall && active == null)
                {
                    active = new DiagnosticCallBuilder
                    {
                        SessionId = ev.SessionId,
                        StartTime = eventTime,
                        StartText = ev.TimestampText,
                        Technology = ResolveDiagnosticTechnology(text, technologyIndex, ev.SessionId, eventTime)
                    };
                    activeBySession[sessionKey] = active;
                }

                if (active != null)
                    active.EvidenceText = string.Join(" ", new[] { active.EvidenceText, text }.Where(value => !string.IsNullOrWhiteSpace(value)));

                if (connectedCall && active != null)
                {
                    active.ConnectedTime ??= eventTime;
                    active.StatusDetail = "Completed";
                    if (active.Technology == "Unknown")
                    {
                        active.Technology = ResolveDiagnosticTechnology(text, technologyIndex, ev.SessionId, eventTime);
                    }
                    activeBySession[sessionKey] = active;
                }

                if (!endsCall)
                {
                    continue;
                }

                if (active == null)
                    continue;

                active.EndTime = eventTime;
                active.EndText = ev.TimestampText;
                var evidenceText = string.Join(" ", new[] { active.EvidenceText, text }.Where(value => !string.IsNullOrWhiteSpace(value)));
                active.Reason = ResolveDiagnosticReason(evidenceText);
                FinalizeDiagnosticCall(active, events, l3Rows);
                if (active.Technology == "Unknown")
                {
                    active.Technology = ResolveDiagnosticTechnology(text, technologyIndex, ev.SessionId, eventTime);
                }

                calls.Add(ToDiagnosticCallRow(active, calls.Count + 1));
                activeBySession.Remove(sessionKey);
            }

            foreach (var active in activeBySession.Values.Where(x => x.StartTime.HasValue))
            {
                FinalizeDiagnosticCall(active, events, l3Rows);
                if (!active.EndTime.HasValue)
                    active.StatusDetail = active.ConnectedTime.HasValue ? "In Progress" : "No End Event";
                calls.Add(ToDiagnosticCallRow(active, calls.Count + 1));
            }

            return calls;
        }

        [NonAction]
        public static DiagnosticCallRegressionResult AnalyzeDiagnosticRowsForRegression(
            IEnumerable<DiagnosticAnalyzerInput> eventRows,
            IEnumerable<DiagnosticAnalyzerInput> l3Rows)
        {
            var events = eventRows.Select((row, index) => new DiagnosticEventRow
            {
                Id = index + 1,
                SessionId = row.SessionId,
                TimestampText = row.Timestamp,
                Category = row.Category,
                EventName = row.Name,
                Detail = row.Detail,
                Source = row.Source
            }).ToList();
            var l3 = l3Rows.Select((row, index) => new DiagnosticL3Row
            {
                Id = index + 1,
                SessionId = row.SessionId,
                TimestampText = row.Timestamp,
                Category = row.Category,
                Message = row.Name,
                Detail = row.Detail,
                Source = row.Source
            }).ToList();
            var calls = BuildDiagnosticCallRows(events, l3);
            return new DiagnosticCallRegressionResult
            {
                Calls = calls.Select(call => new DiagnosticCallRegressionRow
                {
                    Id = call.FrontendId,
                    Start = call.Start,
                    Alerting = call.Alerting,
                    End = call.End,
                    Result = call.Result,
                    Reason = call.Reason
                }).ToList()
            };
        }

        private static DiagnosticCallRow ToDiagnosticCallRow(DiagnosticCallBuilder call, int index)
        {
            var setupSeconds = call.StartTime.HasValue && call.ConnectedTime.HasValue
                ? SecondsBetween(call.StartTime.Value, call.ConnectedTime.Value)
                : (double?)null;
            var durationSeconds = call.ConnectedTime.HasValue && call.EndTime.HasValue
                ? SecondsBetween(call.ConnectedTime.Value, call.EndTime.Value)
                : (double?)null;

            return new DiagnosticCallRow
            {
                Call = $"C{index}",
                FrontendId = $"Cl{index}",
                SessionId = call.SessionId,
                Start = FormatDiagnosticTime(call.StartTime, call.StartText),
                Alerting = FormatDiagnosticTime(call.AlertingTime, call.AlertingText),
                End = FormatDiagnosticTime(call.EndTime, call.EndText),
                StartSeconds = call.StartTime?.TotalSeconds,
                ConnectedSeconds = call.ConnectedTime?.TotalSeconds,
                EndSeconds = call.EndTime?.TotalSeconds,
                Technology = string.IsNullOrWhiteSpace(call.Technology) ? "Unknown" : call.Technology,
                Result = call.Result,
                StatusDetail = call.StatusDetail,
                SetupTimeSeconds = setupSeconds.HasValue ? Math.Round(setupSeconds.Value, 2) : null,
                CallDurationSeconds = durationSeconds.HasValue ? Math.Round(durationSeconds.Value, 2) : null,
                Reason = string.IsNullOrWhiteSpace(call.Reason) ? "No reason found in Event/L3 logs." : call.Reason
            };
        }

        private static List<DiagnosticTimelineRow> BuildDiagnosticTimelineRows(
            IReadOnlyList<DiagnosticEventRow> events,
            IReadOnlyList<DiagnosticL3Row> l3Rows,
            IReadOnlyList<DiagnosticCallRow> calls)
        {
            var rows = new List<DiagnosticTimelineRow>();

            var technologyIndex = new DiagnosticL3TimeIndex(l3Rows);
            var callsBySession = calls.ToLookup(call => call.SessionId);

            rows.AddRange(events.Select(x =>
            {
                var text = x.Text;
                var time = x.EventTime;
                return new DiagnosticTimelineRow
                {
                    Id = $"event-{x.Id}",
                    SourceType = "event",
                    Type = "event",
                    SourceId = x.Id,
                    UploadId = x.UploadId,
                    SessionId = x.SessionId,
                    SourceFile = x.SourceFileName,
                    SourceIndex = x.RowNo,
                    TimestampLabel = x.TimestampText,
                    Timestamp = ToDiagnosticIsoTimestamp(time),
                    TimeOfDaySeconds = time?.TotalSeconds,
                    Category = string.IsNullOrWhiteSpace(x.Category) ? "Event" : x.Category,
                    SourceCategory = x.Category,
                    Domain = ResolveDiagnosticDomain(x.Category, x.EventName, x.Detail),
                    Title = FirstNonEmpty(x.EventName, x.Category, "Event"),
                    OfficialName = FirstNonEmpty(x.EventName, x.Category, "Event"),
                    Message = FirstNonEmpty(x.EventName, x.Detail, x.Category, "Event"),
                    Summary = FirstNonEmpty(x.Detail, x.EventName, x.Category, string.Empty),
                    RawMessage = FirstNonEmpty(x.Detail, x.EventName, x.Category, string.Empty),
                    Cause = x.Cause,
                    OriginSource = x.Source,
                    Direction = x.Direction,
                    Channel = x.Channel,
                    Severity = NormalizeDiagnosticSeverity(x.Severity, text),
                    Technology = ResolveDiagnosticTechnology(text, technologyIndex, x.SessionId, time),
                    Interface = ResolveDiagnosticInterface(text),
                    Protocol = ResolveDiagnosticProtocol(text),
                    Procedure = ResolveDiagnosticProcedure(text),
                    ServiceIndicators = DetectDiagnosticServiceIndicators(text),
                    EventKey = x.EventName,
                    Latitude = x.Latitude,
                    Longitude = x.Longitude
                };
            }));

            rows.AddRange(l3Rows.Select(x =>
            {
                var text = x.Text;
                var time = x.EventTime;
                var nrRrcSummary = NrRrcOtaDecoder.TryDecodeSummary(text);
                var rawMessage = FirstNonEmpty(nrRrcSummary, x.RawText, x.Detail, x.Message, string.Empty);
                var summary = FirstNonEmpty(nrRrcSummary, x.Detail, x.RawText, x.Message, string.Empty);
                return new DiagnosticTimelineRow
                {
                    Id = $"l3-{x.Id}",
                    SourceType = "l3",
                    Type = "l3",
                    SourceId = x.Id,
                    UploadId = x.UploadId,
                    SessionId = x.SessionId,
                    SourceFile = x.SourceFileName,
                    SourceIndex = x.RowNo,
                    TimestampLabel = x.TimestampText,
                    Timestamp = ToDiagnosticIsoTimestamp(time),
                    TimeOfDaySeconds = time?.TotalSeconds,
                    Category = string.IsNullOrWhiteSpace(x.Category) ? "L3" : x.Category,
                    SourceCategory = x.Category,
                    Domain = ResolveDiagnosticDomain(x.Category, x.Message, x.Detail),
                    Title = FirstNonEmpty(x.Message, x.Category, "L3 Message"),
                    OfficialName = FirstNonEmpty(x.Message, x.Category, "L3 Message"),
                    Message = FirstNonEmpty(x.Message, x.Category, "L3 Message"),
                    Summary = summary,
                    RawMessage = rawMessage,
                    Cause = x.Cause,
                    OriginSource = x.Source,
                    Direction = x.Direction,
                    Channel = x.Channel,
                    Severity = NormalizeDiagnosticSeverity(x.Severity, text),
                    Technology = ResolveDiagnosticTechnology(text, technologyIndex, x.SessionId, time),
                    Interface = ResolveDiagnosticInterface(text),
                    Protocol = ResolveDiagnosticProtocol(text),
                    Procedure = ResolveDiagnosticProcedure(text),
                    ServiceIndicators = DetectDiagnosticServiceIndicators(text),
                    EventKey = x.Message,
                    Latitude = x.Latitude,
                    Longitude = x.Longitude
                };
            }));

            rows = rows
                .OrderBy(x => x.SessionId ?? 0)
                .ThenBy(x => x.TimeOfDaySeconds ?? double.MaxValue)
                .ThenBy(x => x.SourceId)
                .ToList();

            foreach (var row in rows)
            {
                row.CallId = FindDiagnosticCallId(row, callsBySession[row.SessionId]);
            }

            return rows;
        }

        private static List<FrontendDiagnosticCall> BuildFrontendDiagnosticCalls(
            IReadOnlyList<DiagnosticCallRow> calls,
            IReadOnlyList<DiagnosticTimelineRow> rows)
        {
            return calls.Select(call =>
            {
                var callRows = rows
                    .Where(row => string.Equals(row.CallId, call.FrontendId, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                var connectedMs = ToMilliseconds(call.CallDurationSeconds);
                var setupMs = ToMilliseconds(call.SetupTimeSeconds);
                var attemptMs = call.StartSeconds.HasValue && call.EndSeconds.HasValue
                    ? ToMilliseconds(SecondsBetween(TimeSpan.FromSeconds(call.StartSeconds.Value), TimeSpan.FromSeconds(call.EndSeconds.Value)))
                    : null;
                var causeCode = ExtractCauseCode(callRows.Select(x => x.Cause).Concat(callRows.Select(x => x.RawMessage)).Concat(new[] { call.Reason }));

                return new FrontendDiagnosticCall
                {
                    Id = call.FrontendId,
                    StartTime = ToDiagnosticIsoTimestamp(call.StartSeconds),
                    DialTime = ToDiagnosticIsoTimestamp(call.StartSeconds),
                    AlertingTime = call.Alerting,
                    ConnectedTime = ToDiagnosticIsoTimestamp(call.ConnectedSeconds),
                    EndTime = ToDiagnosticIsoTimestamp(call.EndSeconds),
                    TerminationTime = ToDiagnosticIsoTimestamp(call.EndSeconds),
                    CallSetupTimeMs = setupMs,
                    SetupTimeMs = setupMs,
                    ConnectedDurationMs = connectedMs,
                    TalkTimeMs = connectedMs,
                    DurationMs = connectedMs,
                    AttemptDurationMs = attemptMs,
                    TotalDurationMs = connectedMs,
                    Status = call.Result,
                    DetailedStatus = call.StatusDetail,
                    CallResult = call.Result,
                    Classification = call.StatusDetail,
                    Direction = InferDiagnosticDirection(callRows),
                    TechnologyStart = call.Technology,
                    TechnologyEnd = call.Technology,
                    DisconnectReason = call.Reason,
                    CauseCode = causeCode,
                    CauseName = causeCode.HasValue ? ResolveCauseName(causeCode.Value) : null,
                    ConnectedEvidence = call.ConnectedSeconds.HasValue ? new List<object> { new { label = "Connected event", timestamp = ToDiagnosticIsoTimestamp(call.ConnectedSeconds) } } : new List<object>(),
                    ReleaseEvidence = call.EndSeconds.HasValue ? new List<object> { new { label = call.Reason, timestamp = ToDiagnosticIsoTimestamp(call.EndSeconds) } } : new List<object>(),
                    RadioIssueDetected = callRows.Any(x => HasAny(x.RawMessage, "RADIO FAILURE", "RLF", "SCGFAIL", "RADIO LINK FAILURE")),
                    RadioRecovered = callRows.Any(x => HasAny(x.RawMessage, "RECONFIGURATION COMPLETE", "RECOVERY", "REESTABLISHMENT COMPLETE")),
                    SipEvents = callRows.Where(x => HasAny(x.RawMessage, "SIP", "IMS")).ToList(),
                    ImsEvents = callRows.Where(x => HasAny($"{x.Category} {x.RawMessage}", "SIP", "IMS")).ToList(),
                    L3Events = callRows.Where(x => x.Type == "l3").ToList(),
                    EventEvents = callRows.Where(x => x.Type == "event").ToList(),
                    Events = callRows,
                    Warnings = callRows.Count == 0 ? new List<string> { "No Event/L3 rows were matched to this call window." } : new List<string>(),
                    Recommendations = new List<string>()
                };
            }).ToList();
        }

        private static object BuildDiagnosticAnalyzerSummary(
            IReadOnlyList<DiagnosticTimelineRow> rows,
            IReadOnlyList<DiagnosticCallRow> calls,
            int connected,
            int dropped,
            int notConnected)
        {
            var metrics = BuildDiagnosticAnalyzerMetrics(rows, calls, connected, dropped, notConnected);
            return new
            {
                procedures = new List<object>(),
                calls,
                states = new
                {
                    rrc = metrics.RrcState,
                    nas = metrics.NasState,
                    ims = metrics.ImsState
                },
                stats = new
                {
                    totalRows = metrics.TotalRows,
                    analyzedRows = metrics.AnalyzedRows,
                    totalProcedures = metrics.TotalProcedures,
                    callProcedures = metrics.CallProcedures,
                    totalCalls = metrics.TotalCalls,
                    completedCalls = metrics.CompletedCalls,
                    droppedCalls = metrics.DroppedCalls,
                    notConnectedCalls = metrics.NotConnectedCalls,
                    failures = metrics.Failures,
                    rsrpProcedures = metrics.RsrpProcedures,
                    technologies = metrics.Technologies
                }
            };
        }

        private sealed class DiagnosticAnalyzerMetrics
        {
            public int TotalRows { get; init; }
            public int AnalyzedRows { get; init; }
            public int TotalProcedures { get; init; }
            public int CallProcedures { get; init; }
            public int TotalCalls { get; init; }
            public int CompletedCalls { get; init; }
            public int DroppedCalls { get; init; }
            public int NotConnectedCalls { get; init; }
            public int Failures { get; init; }
            public int RsrpProcedures { get; init; }
            public List<string> Technologies { get; init; } = new();
            public string RrcState { get; init; } = "RRC_IDLE";
            public string NasState { get; init; } = "NAS Deregistered";
            public string ImsState { get; init; } = "IMS Unregistered";
        }

        private static DiagnosticAnalyzerMetrics BuildDiagnosticAnalyzerMetrics(
            IReadOnlyList<DiagnosticTimelineRow> rows,
            IReadOnlyList<DiagnosticCallRow> calls,
            int connected,
            int dropped,
            int notConnected)
        {
            var ordered = rows
                .Where(x => !string.IsNullOrWhiteSpace(x.Procedure) || !string.IsNullOrWhiteSpace(x.Message))
                .OrderBy(x => x.SessionId ?? 0)
                .ThenBy(x => x.TimeOfDaySeconds ?? double.MaxValue)
                .ThenBy(x => x.SourceId)
                .ToList();

            var procedureCount = 0;
            string? lastKey = null;
            double? lastTime = null;
            foreach (var row in ordered)
            {
                var procedure = FirstNonEmpty(row.Procedure, row.Message, row.Category, "Unknown");
                var key = $"{row.SessionId ?? 0}|{row.CallId ?? "no-call"}|{procedure}";
                var gapSeconds = row.TimeOfDaySeconds.HasValue && lastTime.HasValue
                    ? Math.Abs(row.TimeOfDaySeconds.Value - lastTime.Value)
                    : 0;

                if (!string.Equals(key, lastKey, StringComparison.OrdinalIgnoreCase) || gapSeconds > 10)
                {
                    procedureCount += 1;
                    lastKey = key;
                }

                if (row.TimeOfDaySeconds.HasValue)
                {
                    lastTime = row.TimeOfDaySeconds.Value;
                }
            }

            var failures = ordered.Count(x => string.Equals(x.Severity, "failure", StringComparison.OrdinalIgnoreCase));
            var rsrpMatched = ordered.Count(x => HasAny($"{x.RawMessage} {x.Summary} {x.Message}", "RSRP"));
            var technologies = ordered
                .Select(x => x.Technology)
                .Where(x => !string.IsNullOrWhiteSpace(x) && !string.Equals(x, "Unknown", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            return new DiagnosticAnalyzerMetrics
            {
                TotalRows = rows.Count,
                AnalyzedRows = ordered.Count,
                TotalProcedures = procedureCount,
                CallProcedures = ordered.Select(x => x.CallId).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().Count(),
                TotalCalls = calls.Count,
                CompletedCalls = connected,
                DroppedCalls = dropped,
                NotConnectedCalls = notConnected,
                Failures = failures,
                RsrpProcedures = rsrpMatched,
                Technologies = technologies,
                RrcState = InferAnalyzerRrcState(ordered),
                NasState = InferAnalyzerNasState(ordered),
                ImsState = InferAnalyzerImsState(ordered)
            };
        }

        private static List<object> BuildDiagnosticFlowModels()
        {
            static object Step(string label, string from, string to) => new { label, from, to };
            static object Model(string id, string name, string technology, string access, string objective, string[] nodes, string[] kpis, string observation, object[] steps) => new
            {
                id,
                name,
                technology,
                access,
                objective,
                nodes,
                kpis,
                observation,
                steps
            };

            return new List<object>
            {
                Model("gsm-mo-call", "GSM MO Call", "GSM", "2G", "CS voice accessibility and setup",
                    new[] { "UE", "BTS/BSC", "MSC" },
                    new[] { "CSSR", "Accessibility", "DCR" },
                    "Failures before Connect impact CSSR.",
                    new[]
                    {
                        Step("Channel Request", "UE", "BTS/BSC"),
                        Step("Immediate Assignment", "BTS/BSC", "UE"),
                        Step("CM Service Request", "UE", "MSC"),
                        Step("Authentication", "MSC", "UE"),
                        Step("Cipher Mode", "MSC", "UE"),
                        Step("SETUP", "UE", "MSC"),
                        Step("Call Proceeding", "MSC", "UE"),
                        Step("Alerting", "MSC", "UE"),
                        Step("Connect", "MSC", "UE"),
                        Step("Disconnect", "UE", "MSC"),
                        Step("Release", "MSC", "UE")
                    }),
                Model("umts-cs-mo-call", "UMTS CS MO Call", "UMTS", "3G", "CS voice setup over UTRAN",
                    new[] { "UE", "NodeB/RNC", "MSC" },
                    new[] { "CSSR", "RRC Setup Success", "DCR" },
                    "RRC setup and RAB assignment failures block CS call setup.",
                    new[]
                    {
                        Step("RRC Connection Request", "UE", "NodeB/RNC"),
                        Step("RRC Connection Setup", "NodeB/RNC", "UE"),
                        Step("RRC Setup Complete", "UE", "NodeB/RNC"),
                        Step("CM Service Request", "UE", "MSC"),
                        Step("Authentication", "MSC", "UE"),
                        Step("Security Mode", "MSC", "UE"),
                        Step("RAB Assignment", "MSC", "NodeB/RNC"),
                        Step("SETUP", "UE", "MSC"),
                        Step("Alerting", "MSC", "UE"),
                        Step("Connect", "MSC", "UE"),
                        Step("Release", "MSC", "UE")
                    }),
                Model("lte-initial-attach", "LTE Initial Attach", "LTE", "4G", "UE registration with EPC",
                    new[] { "UE", "eNodeB", "MME", "SGW/PGW" },
                    new[] { "Accessibility", "Attach Success", "EPS Bearer Success" },
                    "Successful attach confirms UE registration with EPC.",
                    new[]
                    {
                        Step("Cell Selection", "UE", "eNodeB"),
                        Step("MIB/SIB", "eNodeB", "UE"),
                        Step("RRC Connection Request", "UE", "eNodeB"),
                        Step("RRC Connection Setup", "eNodeB", "UE"),
                        Step("RRC Setup Complete", "UE", "eNodeB"),
                        Step("Attach Request", "UE", "MME"),
                        Step("Authentication", "MME", "UE"),
                        Step("Security Mode", "MME", "UE"),
                        Step("Attach Accept", "MME", "UE"),
                        Step("Attach Complete", "UE", "MME"),
                        Step("Default EPS Bearer", "MME", "SGW/PGW"),
                        Step("RRC Reconfiguration Complete", "UE", "eNodeB")
                    }),
                Model("lte-volte-mo-call", "LTE VoLTE MO Call", "LTE IMS", "4G", "Mobile originated VoLTE call setup",
                    new[] { "UE", "eNodeB", "MME", "IMS" },
                    new[] { "VoLTE CSSR", "MOS", "RTP Continuity" },
                    "Voice is carried over LTE using IMS.",
                    new[]
                    {
                        Step("IMS Registration", "UE", "IMS"),
                        Step("Service Request", "UE", "MME"),
                        Step("Dedicated EPS Bearer", "MME", "IMS"),
                        Step("SIP INVITE", "UE", "IMS"),
                        Step("100 Trying", "IMS", "UE"),
                        Step("183 Session Progress", "IMS", "UE"),
                        Step("PRACK", "UE", "IMS"),
                        Step("180 Ringing", "IMS", "UE"),
                        Step("200 OK", "IMS", "UE"),
                        Step("ACK", "UE", "IMS"),
                        Step("RTP Voice", "UE", "IMS"),
                        Step("BYE", "UE", "IMS")
                    }),
                Model("lte-volte-mt-call", "LTE VoLTE MT Call", "LTE IMS", "4G", "Mobile terminated VoLTE call setup",
                    new[] { "UE", "eNodeB", "MME", "IMS" },
                    new[] { "Paging Success", "CSSR", "MOS" },
                    "Paging and RRC resume/connectivity drive MT call accessibility.",
                    new[]
                    {
                        Step("Paging", "eNodeB", "UE"),
                        Step("RRC Connection", "UE", "eNodeB"),
                        Step("Service Request", "UE", "MME"),
                        Step("Dedicated Bearer", "MME", "IMS"),
                        Step("SIP INVITE", "IMS", "UE"),
                        Step("180 Ringing", "UE", "IMS"),
                        Step("200 OK", "UE", "IMS"),
                        Step("ACK", "IMS", "UE"),
                        Step("RTP Voice", "UE", "IMS"),
                        Step("BYE", "UE", "IMS")
                    }),
                Model("lte-handover", "LTE X2/S1 Handover", "LTE", "4G", "Connected-mode mobility",
                    new[] { "UE", "Source eNodeB", "Target eNodeB", "MME/SGW" },
                    new[] { "HOSR", "Mobility Success", "RLF" },
                    "Measurement, HO command, random access and path switch identify the mobility break point.",
                    new[]
                    {
                        Step("Measurement Report", "UE", "Source eNodeB"),
                        Step("Handover Request", "Source eNodeB", "Target eNodeB"),
                        Step("Handover Request Ack", "Target eNodeB", "Source eNodeB"),
                        Step("RRC Reconfiguration HO Command", "Source eNodeB", "UE"),
                        Step("Random Access", "UE", "Target eNodeB"),
                        Step("RRC Reconfiguration Complete", "UE", "Target eNodeB"),
                        Step("Path Switch", "Target eNodeB", "MME/SGW"),
                        Step("UE Context Release", "Source eNodeB", "MME/SGW")
                    }),
                Model("lte-nsa-endc", "LTE-NSA EN-DC", "LTE-NR NSA", "5G NSA", "NR secondary node addition and release",
                    new[] { "UE", "eNodeB", "gNB" },
                    new[] { "EN-DC Success", "5G Availability" },
                    "B1/B2 measurements and SCG reconfiguration reveal EN-DC activation health.",
                    new[]
                    {
                        Step("LTE Connected", "UE", "eNodeB"),
                        Step("Measurement Report B1/B2", "UE", "eNodeB"),
                        Step("Secondary Node Addition Request", "eNodeB", "gNB"),
                        Step("Secondary Node Addition Ack", "gNB", "eNodeB"),
                        Step("RRC Reconfiguration SCG Add", "eNodeB", "UE"),
                        Step("RRC Reconfiguration Complete", "UE", "eNodeB"),
                        Step("EN-DC Active", "UE", "gNB"),
                        Step("SCG Modification/Release", "eNodeB", "UE")
                    }),
                Model("nsa-voice-data", "5G NSA Voice and Data", "LTE-NR NSA IMS", "5G NSA", "VoLTE voice with NR data split",
                    new[] { "UE", "eNodeB", "gNB", "IMS" },
                    new[] { "5G Availability", "Throughput", "VoLTE CSSR" },
                    "Voice remains on LTE anchor while user data uses NR.",
                    new[]
                    {
                        Step("EN-DC Active", "UE", "gNB"),
                        Step("IMS Registration", "UE", "IMS"),
                        Step("SIP INVITE", "UE", "IMS"),
                        Step("100 Trying", "IMS", "UE"),
                        Step("183 Session Progress", "IMS", "UE"),
                        Step("PRACK", "UE", "IMS"),
                        Step("180 Ringing", "IMS", "UE"),
                        Step("200 OK", "IMS", "UE"),
                        Step("ACK", "UE", "IMS"),
                        Step("RTP Voice LTE Anchor", "UE", "IMS"),
                        Step("User Data NR", "UE", "gNB")
                    }),
                Model("sa-registration", "5G SA Registration", "NR SA", "5G SA", "UE registration with 5GC",
                    new[] { "UE", "gNB", "AMF", "SMF/UPF" },
                    new[] { "Registration Success", "Accessibility" },
                    "Registration and PDU session setup confirm 5GC access.",
                    new[]
                    {
                        Step("Cell Selection", "UE", "gNB"),
                        Step("MIB/SIB", "gNB", "UE"),
                        Step("RRC Setup", "UE", "gNB"),
                        Step("Registration Request", "UE", "AMF"),
                        Step("Authentication", "AMF", "UE"),
                        Step("Security Mode", "AMF", "UE"),
                        Step("Registration Accept", "AMF", "UE"),
                        Step("Registration Complete", "UE", "AMF"),
                        Step("PDU Session Establishment", "UE", "SMF/UPF")
                    }),
                Model("sa-vonr", "5G SA VoNR", "NR SA IMS", "5G SA", "Voice over NR setup",
                    new[] { "UE", "gNB", "AMF/SMF", "IMS" },
                    new[] { "VoNR CSSR", "MOS", "QoS Flow Success" },
                    "QoS flow setup and SIP call setup define VoNR accessibility.",
                    new[]
                    {
                        Step("IMS Registration", "UE", "IMS"),
                        Step("QoS Flow Setup", "AMF/SMF", "UE"),
                        Step("SIP INVITE", "UE", "IMS"),
                        Step("100 Trying", "IMS", "UE"),
                        Step("183 Session Progress", "IMS", "UE"),
                        Step("PRACK", "UE", "IMS"),
                        Step("180 Ringing", "IMS", "UE"),
                        Step("200 OK", "IMS", "UE"),
                        Step("ACK", "UE", "IMS"),
                        Step("RTP Voice over NR", "UE", "IMS"),
                        Step("BYE", "UE", "IMS")
                    })
            };
        }

        private static string InferAnalyzerRrcState(IReadOnlyList<DiagnosticTimelineRow> rows)
        {
            var latest = rows.LastOrDefault(x => HasAny($"{x.RawMessage} {x.Message}", "RRC CONNECTED", "RECONFIGURATION COMPLETE", "SETUP COMPLETE", "RRC RELEASE", "RRC IDLE"));
            var text = $"{latest?.RawMessage} {latest?.Message}";
            if (HasAny(text, "RRC RELEASE", "RRC IDLE"))
                return "RRC_IDLE";
            if (latest != null)
                return "RRC_CONNECTED";
            return "RRC_IDLE";
        }

        private static string InferAnalyzerNasState(IReadOnlyList<DiagnosticTimelineRow> rows)
        {
            var text = string.Join(" ", rows.Select(x => $"{x.RawMessage} {x.Message}"));
            if (HasAny(text, "ATTACH ACCEPT", "REGISTRATION ACCEPT", "NAS REGISTERED", "EPS BEARER"))
                return "NAS Registered";
            return "NAS Deregistered";
        }

        private static string InferAnalyzerImsState(IReadOnlyList<DiagnosticTimelineRow> rows)
        {
            var text = string.Join(" ", rows.Select(x => $"{x.RawMessage} {x.Message}"));
            if (HasAny(text, "IMS REGISTERED", "SIP REGISTER 200", "SIP 200 OK", "CALL_ACTIVE"))
                return "IMS Registered";
            return "IMS Unregistered";
        }

        private static string? FindDiagnosticCallId(DiagnosticTimelineRow row, IEnumerable<DiagnosticCallRow> calls)
        {
            if (!row.TimeOfDaySeconds.HasValue)
                return null;

            var sameSessionCalls = calls
                .Where(call => call.SessionId == row.SessionId && call.StartSeconds.HasValue)
                .ToList();

            var matching = sameSessionCalls.FirstOrDefault(call =>
            {
                var start = call.StartSeconds!.Value;
                var end = call.EndSeconds ?? call.ConnectedSeconds ?? start;
                if (end < start)
                    end += TimeSpan.FromDays(1).TotalSeconds;
                var value = row.TimeOfDaySeconds.Value < start ? row.TimeOfDaySeconds.Value + TimeSpan.FromDays(1).TotalSeconds : row.TimeOfDaySeconds.Value;
                return value >= start - 2 && value <= end + 2;
            });

            if (matching != null)
                return matching.FrontendId;

            return sameSessionCalls
                .OrderBy(call => Math.Abs((call.StartSeconds ?? 0) - row.TimeOfDaySeconds.Value))
                .FirstOrDefault(call => Math.Abs((call.StartSeconds ?? 0) - row.TimeOfDaySeconds.Value) <= 30)
                ?.FrontendId;
        }

        private static int? ToMilliseconds(double? seconds)
        {
            return seconds.HasValue ? (int)Math.Round(seconds.Value * 1000) : null;
        }

        private static string? ToDiagnosticIsoTimestamp(double? seconds)
        {
            return seconds.HasValue
                ? DateTimeOffset.UnixEpoch.AddSeconds(seconds.Value).ToString("O", CultureInfo.InvariantCulture)
                : null;
        }

        private static string? ToDiagnosticIsoTimestamp(TimeSpan? time)
        {
            return time.HasValue ? ToDiagnosticIsoTimestamp(time.Value.TotalSeconds) : null;
        }

        private static string FirstNonEmpty(params string?[] values)
        {
            return values.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x))?.Trim() ?? string.Empty;
        }

        private static string NormalizeDiagnosticSeverity(string? severity, string text)
        {
            if (HasAny(text, "FAIL", "FAILED", "FAILURE", "DROP", "DROPPED", "REJECT", "BUSY", "RLF"))
                return "failure";
            return string.IsNullOrWhiteSpace(severity) ? "info" : severity.Trim().ToLowerInvariant();
        }

        private static string ResolveDiagnosticDomain(string? category, string? name, string? detail)
        {
            var text = $"{category} {name} {detail}".ToUpperInvariant();
            if (HasAny(text, "NAS"))
                return "NAS";
            if (HasAny(text, "IMS", "SIP", "CALL"))
                return "IMS";
            if (HasAny(text, "RRC", "LTE", "NR", "GSM", "WCDMA", "RADIO"))
                return "RRC";
            return "Event";
        }

        private static string ResolveDiagnosticProtocol(string text)
        {
            if (HasAny(text, "SIP", "IMS"))
                return "IMS";
            if (HasAny(text, "NR-RRC", "NR RRC"))
                return "NR-RRC";
            if (HasAny(text, "LTE-RRC", "LTE RRC", "RRC"))
                return "LTE-RRC";
            if (HasAny(text, "NAS"))
                return "NAS";
            return "Event";
        }

        private static string ResolveDiagnosticInterface(string text)
        {
            if (HasAny(text, "SIP", "IMS"))
                return "IMS";
            if (HasExplicitNrDiagnosticInterface(text))
                return "NR-Uu";
            if (HasAny(text, "LTE", "RRC"))
                return "LTE-Uu";
            if (HasAny(text, "NAS"))
                return "NAS";
            return "Event";
        }

        private static bool HasExplicitNrDiagnosticInterface(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return false;

            return Regex.IsMatch(text,
                @"\b(?:NR[-_\s]?RRC|NR[-_\s]?UU|NR[-_\s]?Uu|RRC[-_\s]?NR|5G[-_\s]?NR)\b",
                RegexOptions.IgnoreCase);
        }

        private static string ResolveDiagnosticProcedure(string text)
        {
            if (HasAny(text, "HANDOVER"))
                return "Handover";
            if (HasAny(text, "REESTABLISHMENT"))
                return "RRC Reestablishment";
            if (HasAny(text, "SIP INVITE", "SIP 200", "SIP ACK", "SIP BYE"))
                return "IMS Call";
            if (HasAny(text, "CALL"))
                return "Call";
            if (HasAny(text, "MEASUREMENT"))
                return "Measurement";
            return ResolveDiagnosticProtocol(text);
        }


        private static List<string> DetectDiagnosticServiceIndicators(string text)
        {
            var indicators = new List<string>();
            if (string.IsNullOrWhiteSpace(text))
                return indicators;

            if (Regex.IsMatch(text, @"\b(?:VOLTE|VOICE\s+OVER\s+LTE|LTE\s+IMS)\b|AIRTEL_IND_VOLTE|volte_call", RegexOptions.IgnoreCase))
                indicators.Add("VoLTE");
            if (Regex.IsMatch(text, @"\b(?:VONR|VOICE\s+OVER\s+NR)\b|is_vonr_enabled", RegexOptions.IgnoreCase))
                indicators.Add("VoNR");
            if (Regex.IsMatch(text, @"\bTMSI\b", RegexOptions.IgnoreCase))
                indicators.Add("TMSI");
            if (Regex.IsMatch(text, @"\b(?:qHyst|sNonIntraSearchP|threshServingLowP|qRxLevMin|qQualMin|sIntraSearchP|tReselNR|scsCommon|ssbOffset|coreset0|ss0)\b", RegexOptions.IgnoreCase))
                indicators.Add("RRC/SIB Parameters");

            return indicators.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static string InferDiagnosticDirection(IReadOnlyList<DiagnosticTimelineRow> rows)
        {
            var text = string.Join(" ", rows.Select(x => x.RawMessage));
            if (HasAny(text, "INCOMING", "MT CALL", "RINGING"))
                return "Incoming";
            if (HasAny(text, "OUTGOING", "MO CALL", "DIAL"))
                return "Outgoing";
            return "Unknown";
        }

        private static int? ExtractCauseCode(IEnumerable<string?> texts)
        {
            foreach (var text in texts)
            {
                if (string.IsNullOrWhiteSpace(text))
                    continue;

                if (int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var directCause))
                    return directCause;

                var labeledMatch = Regex.Match(text, @"^\s*(\d+)\s*-");
                if (labeledMatch.Success && int.TryParse(labeledMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var labeledCause))
                    return labeledCause;

                var match = Regex.Match(text, @"cause\s*=\s*(\d+)", RegexOptions.IgnoreCase);
                if (match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var cause))
                    return cause;
            }

            return null;
        }

        private static string ResolveCauseName(int causeCode)
        {
            return causeCode switch
            {
                2 => "Remote normal release",
                3 => "Local normal release",
                4 => "Busy / not connected",
                16 => "Rejected",
                _ => $"Cause {causeCode}"
            };
        }

        private static string SanitizeDiagnosticFileStem(string value)
        {
            var sanitized = Regex.Replace(value.ToLowerInvariant(), @"[^a-z0-9]+", "-").Trim('-');
            return string.IsNullOrWhiteSpace(sanitized) ? "diagnostic-report" : sanitized;
        }

        private static byte[] BuildDiagnosticL3SummaryPdf(
            string? sourceFileName,
            IReadOnlyList<DiagnosticCallRow> calls,
            IReadOnlyList<DiagnosticTimelineRow> visibleRows,
            int totalRows,
            int totalL3Rows,
            int totalEventRows)
        {
            var layout = new DiagnosticPdfLayout();
            var l3Count = visibleRows.Count(x => string.Equals(x.Type, "l3", StringComparison.OrdinalIgnoreCase));
            var eventCount = visibleRows.Count(x => string.Equals(x.Type, "event", StringComparison.OrdinalIgnoreCase));

            layout.AddLine("L3 / Event Call Summary Report", "F2", 18, 0, 6);
            layout.AddWrapped("Call summary with every L3 and Event row listed in timestamp sequence.", "F1", 10, 0, 4);
            layout.AddSpacer(8);
            layout.AddWrapped($"Source File: {sourceFileName ?? "N/A"}", "F1", 10, 0, 3);
            layout.AddWrapped($"Generated At: {FormatDiagnosticPdfTimestamp(DateTimeOffset.UtcNow)}", "F1", 10, 0, 3);
            layout.AddWrapped($"Sequence Rows: {totalRows} ({totalL3Rows} L3, {totalEventRows} Event)", "F1", 10, 0, 3);
            if (visibleRows.Count != totalRows)
                layout.AddWrapped($"Exported Rows: first {visibleRows.Count} rows included in this PDF.", "F1", 10, 0, 3);

            layout.AddSpacer(10);
            AddDiagnosticCallSummarySection(layout, calls);

            layout.AddSpacer(12);
            AddDiagnosticL3EventSequenceSection(layout, visibleRows, l3Count, eventCount);

            return BuildFrontendStylePdf(layout);
        }

        private static byte[] BuildDiagnosticAnalyzerPdf(
            string? sourceFileName,
            IReadOnlyList<DiagnosticTimelineRow> visibleRows,
            int totalRows,
            IReadOnlyList<DiagnosticCallRow> calls,
            DiagnosticAnalyzerMetrics analyzer)
        {
            var layout = new DiagnosticPdfLayout();
            var technologies = analyzer.Technologies.Count > 0 ? string.Join(", ", analyzer.Technologies) : "N/A";

            layout.AddLine("L3 Event Analyzer Report", "F2", 18, 0, 6);
            layout.AddWrapped("Professional decoded report built from the currently available L3 and Event evidence. Sections are included only when the uploaded files provide enough data.", "F1", 10, 0, 4);
            layout.AddSpacer(8);
            layout.AddWrapped($"Source File: {sourceFileName ?? "N/A"}", "F1", 10, 0, 3);
            layout.AddWrapped("Report Scope: ", "F1", 10, 0, 3);
            layout.AddWrapped($"Generated At: {FormatDiagnosticPdfTimestamp(DateTimeOffset.UtcNow)}", "F1", 10, 0, 3);
            layout.AddWrapped($"Technology Mix: {technologies}", "F1", 10, 0, 3);

            layout.AddSpacer(10);
            layout.AddLine("Dashboard", "F2", 13, 0, 5);
            var durationMs = CalculateDiagnosticDurationMs(visibleRows);
            var protocols = visibleRows.Select(x => x.Protocol).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            var registrationCount = visibleRows.Count(x => Regex.IsMatch($"{x.Procedure} {x.Message}", "registration|attach", RegexOptions.IgnoreCase));
            var cellChanges = visibleRows.Count(x => Regex.IsMatch($"{x.Procedure} {x.Message}", "handover|cell\\W*change|mobility", RegexOptions.IgnoreCase));
            var attachCount = visibleRows.Count(x => Regex.IsMatch($"{x.Procedure} {x.Message}", "attach", RegexOptions.IgnoreCase));
            var tauCount = visibleRows.Count(x => Regex.IsMatch($"{x.Procedure} {x.Message}", "tracking\\W*area\\W*update|tau", RegexOptions.IgnoreCase));
            var rrcConnections = visibleRows.Count(x => Regex.IsMatch($"{x.Procedure} {x.Message}", "rrc\\W*(connection|resume|setup|reconfiguration)", RegexOptions.IgnoreCase));

            new[]
            {
                $"Test Duration: {FormatDiagnosticDurationMs(durationMs)}",
                $"Total Messages: {totalRows}",
                $"Total Protocols: {protocols}",
                $"Technologies Detected: {technologies}",
                $"Registration Count: {registrationCount}",
                $"Cell Changes: {cellChanges}",
                $"Calls: {calls.Count}",
                $"Attach Count: {attachCount}",
                $"TAU Count: {tauCount}",
                $"RRC Connections: {rrcConnections}",
                $"Errors: {analyzer.Failures}",
            }.ToList().ForEach(line => layout.AddWrapped($"- {line}", "F1", 10, 8, 3));

            layout.AddSpacer(10);
            layout.AddLine("Executive Summary", "F2", 13, 0, 5);
            CreateDiagnosticExecutiveSummaryLines(totalRows, protocols, technologies, calls, analyzer, durationMs)
                .ForEach(line => layout.AddWrapped($"- {line}", "F1", 10, 8, 3));

            if (calls.Count > 0)
            {
                layout.AddSpacer(10);
                layout.AddLine("Call Inventory", "F2", 13, 0, 5);
                layout.AddTable(
                    new[] { "Call ID", "Start", "End", "Status", "Setup Time", "Duration" },
                    calls.Select(call => (IReadOnlyList<string>)new[]
                    {
                        call.FrontendId,
                        call.Start ?? "--:--:--",
                        call.End ?? "--:--:--",
                        call.Result,
                        FormatDiagnosticDuration(call.SetupTimeSeconds) ?? "0s",
                        FormatDiagnosticDuration(call.CallDurationSeconds) ?? "0s",
                    }).ToList(),
                    new[] { 12, 9, 9, 12, 10, 10 });
            }

            var technologyRows = CreateDiagnosticTechnologyTimelineRows(visibleRows);
            if (technologyRows.Count > 0)
            {
                layout.AddSpacer(10);
                layout.AddLine("Technology Timeline", "F2", 13, 0, 5);
                layout.AddWrapped($"Technology Timeline: {technologyRows.Count} transition{(technologyRows.Count > 1 ? "s" : "")} found in the selected scope.", "F1", 10, 0, 3);
                layout.AddTable(new[] { "Time", "Technology", "Observed In" }, technologyRows, new[] { 10, 14, 28 });
            }

            layout.AddSpacer(10);
            layout.AddLine("Procedure Overview", "F2", 13, 0, 5);
            layout.AddTable(
                new[] { "ID", "Name", "Result", "Tech", "Duration", "RSRP", "Rows" },
                CreateDiagnosticProcedureOverviewRows(visibleRows),
                new[] { 6, 20, 9, 10, 9, 18, 6 });

            layout.AddSpacer(10);
            layout.AddLine("L3 / Event Message Sequence", "F2", 13, 0, 5);
            layout.AddWrapped($"Analyzed timeline rows listed below in timestamp order. Showing {visibleRows.Count} of {totalRows}.", "F1", 10, 0, 3);
            layout.AddWrappedMessageTable(CreateDiagnosticMessageRows(visibleRows));

            return BuildFrontendStylePdf(layout);
        }

        private static void AddDiagnosticCallSummarySection(DiagnosticPdfLayout layout, IReadOnlyList<DiagnosticCallRow> calls)
        {
            layout.AddLine("Call Summary", "F2", 13, 0, 5);
            if (calls.Count == 0)
            {
                layout.AddWrapped("No call sessions were detected in the available Event evidence.", "F1", 10, 0, 3);
                return;
            }

            var connected = calls.Count(x => string.Equals(x.Result, "Connected", StringComparison.OrdinalIgnoreCase));
            var dropped = calls.Count(x => string.Equals(x.Result, "Dropped", StringComparison.OrdinalIgnoreCase));
            var notConnected = calls.Count(x => string.Equals(x.Result, "Not Connected", StringComparison.OrdinalIgnoreCase));
            var busy = calls.Count(x => string.Equals(x.StatusDetail, "Busy", StringComparison.OrdinalIgnoreCase));
            var rejected = calls.Count(x => string.Equals(x.StatusDetail, "Rejected", StringComparison.OrdinalIgnoreCase));
            var setupFailures = calls.Count(x => string.Equals(x.Result, "Not Connected", StringComparison.OrdinalIgnoreCase) || string.Equals(x.Result, "Dropped", StringComparison.OrdinalIgnoreCase));
            var setupValues = calls.Where(x => x.SetupTimeSeconds.HasValue
                    && string.Equals(x.Result, "Connected", StringComparison.OrdinalIgnoreCase))
                .Select(x => x.SetupTimeSeconds!.Value).ToList();
            var connectedDuration = calls.Where(x => x.CallDurationSeconds.HasValue
                    && string.Equals(x.Result, "Connected", StringComparison.OrdinalIgnoreCase))
                .Sum(x => x.CallDurationSeconds!.Value);

            new[]
            {
                $"Calls Made: {calls.Count}",
                $"Connected: {connected}",
                $"Dropped: {dropped}",
                $"Not Connected: {notConnected}",
                $"Busy: {busy}",
                $"Rejected: {rejected}",
                $"Setup Failures: {setupFailures}",
                $"Average Setup Time: {FormatDiagnosticDuration(setupValues.Count > 0 ? setupValues.Average() : 0) ?? "0s"}",
                $"Total Connected Duration: {FormatDiagnosticDuration(connectedDuration) ?? "0s"}",
            }.ToList().ForEach(line => layout.AddWrapped($"- {line}", "F1", 10, 8, 3));

            layout.AddSpacer(6);
            layout.AddLine("Call Inventory", "F2", 10, 0, 3);
            layout.AddTable(
                new[] { "Call ID", "Start", "End", "Status", "Setup", "Duration", "Reason" },
                calls.Select(call => (IReadOnlyList<string>)new[]
                {
                    call.FrontendId,
                    call.Start ?? "--:--:--",
                    call.End ?? "--:--:--",
                    FirstNonEmpty(call.StatusDetail, call.Result, "N/A"),
                    FormatDiagnosticDuration(call.SetupTimeSeconds) ?? "0s",
                    FormatDiagnosticDuration(call.CallDurationSeconds) ?? "0s",
                    FirstNonEmpty(call.Reason, "N/A"),
                }).ToList(),
                new[] { 10, 8, 8, 14, 8, 8, 14 });
        }

        private static void AddDiagnosticL3EventSequenceSection(
            DiagnosticPdfLayout layout,
            IReadOnlyList<DiagnosticTimelineRow> rows,
            int l3Count,
            int eventCount)
        {
            layout.AddLine("L3 / Event Message Sequence", "F2", 13, 0, 5);
            layout.AddWrapped($"All {rows.Count} L3/Event row{(rows.Count == 1 ? "" : "s")} are listed below in timestamp order.", "F1", 10, 0, 3);
            if (rows.Count == 0)
            {
                layout.AddWrapped("No L3 or Event messages were found in the selected scope.", "F1", 10, 0, 3);
                return;
            }

            layout.AddSpacer(6);
            layout.AddLine("Sequence Breakdown", "F2", 10, 0, 3);
            layout.AddTable(new[] { "Type", "Count" }, new List<IReadOnlyList<string>>
            {
                new[] { "L3", l3Count.ToString(CultureInfo.InvariantCulture) },
                new[] { "EVENT", eventCount.ToString(CultureInfo.InvariantCulture) },
            }, new[] { 28, 8 });

            var categoryRows = CreateDiagnosticBreakdownRows(rows, x => FirstNonEmpty(x.SourceCategory, x.Category, "Unknown"));
            if (categoryRows.Count > 0)
            {
                layout.AddSpacer(4);
                layout.AddTable(new[] { "Category", "Count" }, categoryRows, new[] { 28, 8 });
            }

            var sourceRows = CreateDiagnosticBreakdownRows(rows, x => FirstNonEmpty(x.SourceFile, x.OriginSource, "Unknown"));
            if (sourceRows.Count > 0)
            {
                layout.AddSpacer(4);
                layout.AddTable(new[] { "Source", "Count" }, sourceRows, new[] { 44, 8 });
            }

            layout.AddSpacer(8);
            layout.AddWrappedMessageTable(CreateDiagnosticMessageRows(rows));
        }

        private static List<IReadOnlyList<string>> CreateDiagnosticBreakdownRows(
            IReadOnlyList<DiagnosticTimelineRow> rows,
            Func<DiagnosticTimelineRow, string> selector,
            int maxRows = 20)
        {
            return rows
                .GroupBy(row => FirstNonEmpty(selector(row), "Unknown"), StringComparer.OrdinalIgnoreCase)
                .Select(group => (IReadOnlyList<string>)new[] { group.Key, group.Count().ToString(CultureInfo.InvariantCulture) })
                .OrderByDescending(row => int.TryParse(row[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var count) ? count : 0)
                .ThenBy(row => row[0], StringComparer.OrdinalIgnoreCase)
                .Take(maxRows)
                .ToList();
        }

        private static IReadOnlyList<IReadOnlyList<string>> CreateDiagnosticMessageRows(IReadOnlyList<DiagnosticTimelineRow> rows)
        {
            return rows.Select(row => (IReadOnlyList<string>)new[]
            {
                FirstNonEmpty(row.Type?.ToUpperInvariant(), "-"),
                FirstNonEmpty(row.TimestampLabel, "--:--:--"),
                FirstNonEmpty(row.SourceCategory, row.Category, "Unknown"),
                FirstNonEmpty(row.RawMessage, row.Summary, row.Title, "-"),
            }).ToList();
        }

        private static List<IReadOnlyList<string>> CreateDiagnosticTechnologyTimelineRows(IReadOnlyList<DiagnosticTimelineRow> rows)
        {
            var result = new List<IReadOnlyList<string>>();
            string? previous = null;

            foreach (var row in rows.OrderBy(x => x.TimeOfDaySeconds ?? double.MaxValue).ThenBy(x => x.SourceId))
            {
                var technology = FirstNonEmpty(row.Technology, string.Empty);
                if (IsUnknownDiagnosticCategory(technology))
                    continue;
                if (string.Equals(previous, technology, StringComparison.OrdinalIgnoreCase))
                    continue;

                previous = technology;
                result.Add(new[]
                {
                    FirstNonEmpty(row.TimestampLabel, "--:--:--"),
                    technology,
                    FirstNonEmpty(row.Procedure, row.Message, row.Title, "Observed Row"),
                });
            }

            return result;
        }

        private static List<IReadOnlyList<string>> CreateDiagnosticProcedureOverviewRows(IReadOnlyList<DiagnosticTimelineRow> rows)
        {
            var grouped = rows
                .Where(row => !string.IsNullOrWhiteSpace(row.Procedure) || !string.IsNullOrWhiteSpace(row.Message))
                .GroupBy(row => FirstNonEmpty(row.CallId, "no-call") + "|" + FirstNonEmpty(row.Procedure, row.Message, row.Category, "Unknown"))
                .Take(300)
                .Select((group, index) =>
                {
                    var first = group.OrderBy(x => x.TimeOfDaySeconds ?? double.MaxValue).First();
                    var last = group.OrderBy(x => x.TimeOfDaySeconds ?? double.MaxValue).Last();
                    var duration = first.TimeOfDaySeconds.HasValue && last.TimeOfDaySeconds.HasValue
                        ? Math.Max(0, last.TimeOfDaySeconds.Value - first.TimeOfDaySeconds.Value)
                        : 0;
                    var text = string.Join(" ", group.Select(x => $"{x.Message} {x.Summary} {x.RawMessage}"));
                    var result = Regex.IsMatch(text, @"\b(fail|reject|error|timeout|drop|rlf)\b", RegexOptions.IgnoreCase)
                        ? "Failure"
                        : "Observed";

                    return (IReadOnlyList<string>)new[]
                    {
                        $"P-{index + 1:000}",
                        FirstNonEmpty(first.Procedure, first.Message, first.Category, "Row Analysis"),
                        result,
                        IsUnknownDiagnosticCategory(first.Technology) ? "N/A" : first.Technology,
                        FormatDiagnosticDuration(duration) ?? "0s",
                        ExtractDiagnosticRsrp(text),
                        group.Count().ToString(CultureInfo.InvariantCulture),
                    };
                })
                .ToList();

            if (grouped.Count == 0)
            {
                grouped.Add(new[] { "P-001", "Row Analysis", "Observed", "N/A", "0s", "N/A", rows.Count.ToString(CultureInfo.InvariantCulture) });
            }

            return grouped;
        }

        private static List<string> CreateDiagnosticExecutiveSummaryLines(
            int totalRows,
            int protocols,
            string technologies,
            IReadOnlyList<DiagnosticCallRow> calls,
            DiagnosticAnalyzerMetrics analyzer,
            double durationMs)
        {
            var connected = calls.Count(x => string.Equals(x.Result, "Connected", StringComparison.OrdinalIgnoreCase));
            var lines = new List<string>
            {
                $"The log covers {FormatDiagnosticDurationMs(durationMs)} with {totalRows} decoded rows across {protocols} protocol groups."
            };

            if (!string.Equals(technologies, "N/A", StringComparison.OrdinalIgnoreCase))
                lines.Add($"Detected radio technologies: {technologies}.");

            if (calls.Count > 0)
                lines.Add($"{calls.Count} call session{(calls.Count > 1 ? "s were" : " was")} detected, with {connected} connected and {calls.Count - connected} not fully connected or dropped.");

            if (analyzer.Failures > 0)
                lines.Add($"{analyzer.Failures} failure-like indication{(analyzer.Failures > 1 ? "s were" : " was")} found in the analyzed scope.");
            else
                lines.Add("No strong failure signature was detected in the analyzed scope.");

            return lines;
        }

        private static string FormatDiagnosticPdfTimestamp(DateTimeOffset value)
        {
            return value.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff 'UTC'", CultureInfo.InvariantCulture);
        }

        private static double CalculateDiagnosticDurationMs(IReadOnlyList<DiagnosticTimelineRow> rows)
        {
            var times = rows.Where(x => x.TimeOfDaySeconds.HasValue).Select(x => x.TimeOfDaySeconds!.Value).ToList();
            return times.Count == 0 ? 0 : Math.Max(0, times.Max() - times.Min()) * 1000;
        }

        private static string FormatDiagnosticDurationMs(double ms)
        {
            if (ms <= 0)
                return "0s";
            if (ms < 1000)
                return $"{Math.Round(ms).ToString(CultureInfo.InvariantCulture)} ms";

            var totalSeconds = (int)Math.Round(ms / 1000);
            var minutes = totalSeconds / 60;
            var seconds = totalSeconds % 60;
            if (minutes >= 60)
            {
                var hours = minutes / 60;
                var remainingMinutes = minutes % 60;
                return $"{hours}h {remainingMinutes}m {seconds}s";
            }

            return minutes > 0 ? $"{minutes}m {seconds}s" : $"{seconds}s";
        }

        private static bool IsUnknownDiagnosticCategory(string? value)
        {
            var normalized = (value ?? string.Empty).Trim().ToLowerInvariant();
            return normalized is "" or "-" or "--" or "n/a" or "na" or "null" or "undefined" or "unknown" or "unknown/no service" or "unknown / no service" or "no service";
        }

        private static string ExtractDiagnosticRsrp(string text)
        {
            var match = Regex.Match(text, @"RSRP\s*[:=]?\s*(-?\d+(?:\.\d+)?)\s*dBm", RegexOptions.IgnoreCase);
            return match.Success ? $"{match.Groups[1].Value} dBm" : "N/A";
        }

        private sealed record DiagnosticPdfEntry(string Text, double X, double Y, string Font, int Size);

        private sealed class DiagnosticPdfLayout
        {
            private const double PageWidth = 612;
            private const double PageHeight = 792;
            private const double MarginX = 48;
            private const double MarginTop = 48;
            private const double MarginBottom = 48;

            private readonly List<List<DiagnosticPdfEntry>> _pages = new() { new List<DiagnosticPdfEntry>() };
            private double _y = PageHeight - MarginTop;

            public IReadOnlyList<IReadOnlyList<DiagnosticPdfEntry>> Pages => _pages;

            public void AddLine(string? text, string font = "F1", int size = 10, int indent = 0, int spacing = 4)
            {
                var lineHeight = size + spacing;
                EnsureSpace(lineHeight);
                _pages[^1].Add(new DiagnosticPdfEntry(ToPdfSafeText(text), MarginX + indent, _y, font, size));
                _y -= lineHeight;
            }

            public void AddWrapped(string? text, string font = "F1", int size = 10, int indent = 0, int spacing = 4)
            {
                var width = PageWidth - (MarginX * 2) - indent;
                var maxChars = Math.Max(16, (int)Math.Floor(width / (size * 0.56)));
                foreach (var line in WrapPdfText(text, maxChars))
                    AddLine(line, font, size, indent, spacing);
            }

            public void AddSpacer(int height = 8)
            {
                EnsureSpace(height);
                _y -= height;
            }

            public void AddTable(IReadOnlyList<string> headers, IReadOnlyList<IReadOnlyList<string>> rows, IReadOnlyList<int> widths)
            {
                string FormatRow(IReadOnlyList<string> values)
                {
                    return string.Join("  ", values.Select((value, index) => TruncatePdfText(value, widths[index]).PadRight(widths[index])));
                }

                AddLine(FormatRow(headers), "F3", 9, 0, 3);
                AddLine(string.Join("  ", widths.Select(width => new string('-', width))), "F3", 9, 0, 3);
                foreach (var row in rows)
                    AddLine(FormatRow(row), "F3", 9, 0, 3);
            }

            public void AddWrappedMessageTable(IReadOnlyList<IReadOnlyList<string>> rows)
            {
                var headers = new[] { "Type", "Timestamp", "Category", "Detail" };
                var widths = new[] { 6, 14, 16, 46 };

                string FormatRow(IReadOnlyList<string> values)
                {
                    return string.Join("  ", values.Select((value, index) => TruncatePdfText(value, widths[index]).PadRight(widths[index])));
                }

                AddLine(FormatRow(headers), "F3", 8, 0, 2);
                AddLine(string.Join("  ", widths.Select(width => new string('-', width))), "F3", 8, 0, 2);

                foreach (var row in rows)
                {
                    var wrappedCells = row.Select((value, index) => WrapPdfText(value, widths[index]).ToList()).ToList();
                    var lineCount = wrappedCells.Count == 0 ? 0 : wrappedCells.Max(cell => cell.Count);
                    for (var lineIndex = 0; lineIndex < lineCount; lineIndex++)
                    {
                        AddLine(
                            FormatRow(wrappedCells.Select(cell => lineIndex < cell.Count ? cell[lineIndex] : string.Empty).ToList()),
                            "F3",
                            8,
                            0,
                            2);
                    }
                    AddLine(string.Join("  ", widths.Select(width => new string('-', width))), "F3", 8, 0, 2);
                }
            }

            private void EnsureSpace(double heightNeeded)
            {
                if (_y - heightNeeded >= MarginBottom)
                    return;

                _pages.Add(new List<DiagnosticPdfEntry>());
                _y = PageHeight - MarginTop;
            }
        }

        private static byte[] BuildFrontendStylePdf(DiagnosticPdfLayout layout)
        {
            var objects = new List<string>();
            var pageIds = new List<int>();
            var contentIds = new List<int>();

            int ReserveObject()
            {
                objects.Add(string.Empty);
                return objects.Count;
            }

            void SetObject(int id, string body)
            {
                objects[id - 1] = body;
            }

            var catalogId = ReserveObject();
            var pagesId = ReserveObject();
            var fontRegularId = ReserveObject();
            var fontBoldId = ReserveObject();
            var fontMonoId = ReserveObject();

            foreach (var _ in layout.Pages)
            {
                pageIds.Add(ReserveObject());
                contentIds.Add(ReserveObject());
            }

            SetObject(catalogId, $"<< /Type /Catalog /Pages {pagesId} 0 R >>");
            SetObject(pagesId, $"<< /Type /Pages /Kids [{string.Join(" ", pageIds.Select(id => $"{id} 0 R"))}] /Count {pageIds.Count} >>");
            SetObject(fontRegularId, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");
            SetObject(fontBoldId, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold >>");
            SetObject(fontMonoId, "<< /Type /Font /Subtype /Type1 /BaseFont /Courier >>");

            for (var index = 0; index < layout.Pages.Count; index++)
            {
                var contentStream = string.Join("\n", layout.Pages[index].Select(entry =>
                    $"BT /{entry.Font} {entry.Size} Tf 1 0 0 1 {entry.X.ToString("0.###", CultureInfo.InvariantCulture)} {entry.Y.ToString("0.###", CultureInfo.InvariantCulture)} Tm ({PdfEscape(entry.Text)}) Tj ET"));
                var contentLength = Encoding.ASCII.GetByteCount(contentStream);

                SetObject(contentIds[index], $"<< /Length {contentLength} >>\nstream\n{contentStream}\nendstream");
                SetObject(
                    pageIds[index],
                    $"<< /Type /Page /Parent {pagesId} 0 R /MediaBox [0 0 612 792] "
                    + $"/Resources << /Font << /F1 {fontRegularId} 0 R /F2 {fontBoldId} 0 R /F3 {fontMonoId} 0 R >> >> "
                    + $"/Contents {contentIds[index]} 0 R >>");
            }

            var pdf = new StringBuilder("%PDF-1.4\n");
            var offsets = new List<int> { 0 };

            for (var index = 0; index < objects.Count; index++)
            {
                offsets.Add(Encoding.ASCII.GetByteCount(pdf.ToString()));
                pdf.Append(index + 1).Append(" 0 obj\n").Append(objects[index]).Append("\nendobj\n");
            }

            var xrefOffset = Encoding.ASCII.GetByteCount(pdf.ToString());
            pdf.Append("xref\n0 ").Append(objects.Count + 1).Append('\n');
            pdf.Append("0000000000 65535 f \n");
            for (var index = 1; index < offsets.Count; index++)
                pdf.Append(offsets[index].ToString("0000000000", CultureInfo.InvariantCulture)).Append(" 00000 n \n");
            pdf.Append("trailer\n<< /Size ").Append(objects.Count + 1).Append(" /Root ").Append(catalogId).Append(" 0 R >>\nstartxref\n");
            pdf.Append(xrefOffset.ToString(CultureInfo.InvariantCulture)).Append("\n%%EOF");

            return Encoding.ASCII.GetBytes(pdf.ToString());
        }

        private static byte[] BuildSimpleDiagnosticPdf(string title, IReadOnlyList<string> lines)
        {
            var layout = new DiagnosticPdfLayout();
            layout.AddLine(title, "F2", 18, 0, 6);
            foreach (var line in lines)
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    layout.AddSpacer(8);
                    continue;
                }

                var normalized = NormalizePdfDisplayLine(line);
                var isSection = !normalized.StartsWith("-", StringComparison.Ordinal)
                    && !normalized.Contains(":", StringComparison.Ordinal)
                    && !normalized.Contains("|", StringComparison.Ordinal)
                    && normalized.Length <= 80;

                if (isSection)
                    layout.AddLine(normalized, "F2", 13, 0, 5);
                else if (normalized.Contains("|", StringComparison.Ordinal))
                    layout.AddWrapped(normalized, "F3", 9, line.StartsWith(" ", StringComparison.Ordinal) ? 8 : 0, 2);
                else
                    layout.AddWrapped(normalized, "F1", 10, line.StartsWith(" ", StringComparison.Ordinal) || normalized.StartsWith("-", StringComparison.Ordinal) ? 8 : 0, 3);
            }

            return BuildFrontendStylePdf(layout);
        }

        private static IEnumerable<string> WrapPdfText(string? text, int maxChars)
        {
            var normalized = NormalizePdfDisplayLine(text);
            if (string.IsNullOrWhiteSpace(normalized))
            {
                yield return string.Empty;
                yield break;
            }

            if (normalized.Length <= maxChars)
            {
                yield return normalized;
                yield break;
            }

            var words = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var current = string.Empty;
            foreach (var word in words)
            {
                if (string.IsNullOrEmpty(current))
                {
                    current = word;
                    continue;
                }

                var candidate = $"{current} {word}";
                if (candidate.Length <= maxChars)
                {
                    current = candidate;
                    continue;
                }

                yield return current;
                current = word;
            }

            if (!string.IsNullOrWhiteSpace(current))
                yield return current;
        }

        private static string TruncatePdfText(string? value, int length)
        {
            var text = ToPdfSafeText(value);
            if (text.Length <= length)
                return text;
            if (length <= 1)
                return text[..length];
            return $"{text[..(length - 1)]}~";
        }

        private static string NormalizePdfDisplayLine(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return string.Empty;

            return Regex.Replace(value.Replace("\r", " ").Replace("\n", " "), @"\s+", " ").Trim();
        }

        private static string ToPdfSafeText(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return string.Empty;

            var builder = new StringBuilder(value.Length);
            foreach (var ch in value)
            {
                builder.Append(ch >= 32 && ch <= 126 ? ch : ' ');
            }

            return Regex.Replace(builder.ToString(), @"\s+", " ").Trim();
        }

        private static string PdfEscape(string value)
        {
            return value
                .Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("(", "\\(", StringComparison.Ordinal)
                .Replace(")", "\\)", StringComparison.Ordinal);
        }

        private static bool IsDiagnosticCallRelated(DiagnosticEventRow row)
        {
            var eventKey = (row.EventName ?? string.Empty).Trim();
            var text = row.Text;
            return Regex.IsMatch(eventKey, @"^(CALL_DIAL_INITIATED|CALL_DIALING|CALL_ALERTING|CALL_ACTIVE|CALL_CAPS_REMOTE|CALL_DISCONNECT_NONZERO_CAUSE|CALL_DISCONNECTED|CALL_END|IMS_DIAL_INTERNAL|IMS_CALL_DIAL|MO_CALL|CallState|mPreciseCallState)$", RegexOptions.IgnoreCase)
                || Regex.IsMatch(text, @"\b(SIP(?:/2\.0)?\s+(?:INVITE|100|180|183|200|ACK|BYE|CANCEL)|CM SERVICE REQUEST|CC SETUP|CC CONNECT|CC DISCONNECT|RELEASE COMPLETE|RADIO LINK FAILURE|RLF|HANDOVER FAILURE|IMS REGISTRATION LOST|BEARER FAILURE)\b", RegexOptions.IgnoreCase);
        }

        private static bool IsStaleDiagnosticEvent(DiagnosticEventRow row)
        {
            if (!row.EventTime.HasValue || string.IsNullOrWhiteSpace(row.Detail))
                return false;

            var match = Regex.Match(row.Detail, @"(?:\d{2}-\d{2}\s+)?(?<time>\d{2}:\d{2}:\d{2}(?:\.\d{1,3})?)");
            if (!match.Success || !TimeSpan.TryParse(match.Groups["time"].Value, CultureInfo.InvariantCulture, out var embedded))
                return false;

            var difference = row.EventTime.Value.TotalSeconds - embedded.TotalSeconds;
            if (difference < -43200) difference += 86400;
            if (difference > 43200) difference -= 86400;
            return difference > 10;
        }

        private static bool IsDiagnosticCallAlerting(DiagnosticEventRow row)
        {
            var text = $"{row.EventName} {row.Detail}";
            return Regex.IsMatch(text, @"\b(CALL[ _-]?ALERTING|ALERTING|RINGING|SIP\s+180|SIP\s+183)\b", RegexOptions.IgnoreCase);
        }

        private static void FinalizeDiagnosticCall(
            DiagnosticCallBuilder call,
            IReadOnlyList<DiagnosticEventRow> eventRows,
            IReadOnlyList<DiagnosticL3Row> l3Rows)
        {
            var relatedEvents = eventRows.Where(row => row.SessionId == call.SessionId
                    && !IsStaleDiagnosticEvent(row)
                    && row.EventTime.HasValue
                    && (!call.StartTime.HasValue || row.EventTime.Value >= call.StartTime.Value - TimeSpan.FromSeconds(1))
                    && (!call.EndTime.HasValue || row.EventTime.Value <= call.EndTime.Value + TimeSpan.FromSeconds(2)))
                .ToList();
            var window = l3Rows.Where(row => row.SessionId == call.SessionId
                    && row.EventTime.HasValue
                    && (!call.StartTime.HasValue || row.EventTime.Value >= call.StartTime.Value - TimeSpan.FromSeconds(2))
                    && (!call.EndTime.HasValue || row.EventTime.Value <= call.EndTime.Value + TimeSpan.FromSeconds(2)))
                .OrderBy(row => row.EventTime)
                .ToList();
            var l3Text = string.Join(" ", window.Select(row => row.Text));
            var eventText = string.Join(" ", relatedEvents.Select(row => row.Text));
            var allText = $"{eventText} {l3Text}";

            var inviteHandshakeTime = FindSuccessfulInviteHandshakeTime(relatedEvents);
            var remoteCapabilityTime = relatedEvents
                .Where(IsDiagnosticCallConnected)
                .Select(row => row.EventTime)
                .Where(time => time.HasValue)
                .Select(time => time!.Value)
                .OrderBy(time => time)
                .LastOrDefault();
            var strongConnect = inviteHandshakeTime.HasValue || remoteCapabilityTime != default
                || Regex.IsMatch(allText,
                    @"\b(CONNECT(?:\s+ACK(?:NOWLEDGE)?)?|CC\s+CONNECT|CALL_CONNECTED|PRECISE_CALL_STATE_ACTIVE|ESTABLISHED DIALOG)\b",
                    RegexOptions.IgnoreCase);
            var attemptSeconds = call.StartTime.HasValue && call.EndTime.HasValue
                ? SecondsBetween(call.StartTime.Value, call.EndTime.Value)
                : 0;
            var cause = Regex.Match(allText, @"\bcause\s*[:=]\s*(?<cause>\d+)\b", RegexOptions.IgnoreCase);
            var rawCause = cause.Success ? cause.Groups["cause"].Value : null;

            // Some vendor logs expose answer only as a sustained media/call session.
            // Require several independent hints; duration alone never establishes a call.
            var corroboratedMediaSession = call.AlertingTime.HasValue
                && call.ActiveHints.Count > 0
                && attemptSeconds >= 45
                && !string.Equals(rawCause, "4", StringComparison.Ordinal);
            var sustainedSignaling = window.Count(row => Regex.IsMatch(row.Text, @"MEASUREMENT REPORT|RRC CONNECTION RECONFIGURATION|DEDICATED", RegexOptions.IgnoreCase)) >= 3;
            var sustainedNormalSession = call.AlertingTime.HasValue
                && attemptSeconds >= 60
                && sustainedSignaling
                && string.Equals(rawCause, "3", StringComparison.Ordinal);
            // A setup-failure cause must override a generic capability signal.
            var connected = !string.Equals(rawCause, "4", StringComparison.Ordinal)
                && (strongConnect
                    || call.ConnectedTime.HasValue
                    || corroboratedMediaSession
                    || sustainedNormalSession);
            if (connected && inviteHandshakeTime.HasValue)
            {
                // CALL_ACTIVE can be emitted before SIP answer; use the completed
                // INVITE/200 OK/ACK handshake as the true connection time.
                call.ConnectedTime = inviteHandshakeTime;
            }
            else if (connected && !call.ConnectedTime.HasValue && remoteCapabilityTime != default
                && (!call.EndTime.HasValue || remoteCapabilityTime <= call.EndTime.Value))
            {
                call.ConnectedTime = remoteCapabilityTime;
            }
            else if (connected && !call.ConnectedTime.HasValue)
            {
                call.ConnectedTime = call.ActiveHints.FirstOrDefault(time => time.HasValue
                        && (!call.AlertingTime.HasValue || time.Value > call.AlertingTime.Value)
                        && (!call.EndTime.HasValue || time.Value <= call.EndTime.Value))
                    ?? call.AlertingTime;
            }

            var radioFailure = Regex.IsMatch(allText, @"\b(RADIO LINK FAILURE|RLF|T310|REESTABLISHMENT (?:FAILURE|REJECT)|RACH FAILURE|OUT OF SERVICE|BEARER FAILURE|CONNECTION LOST|HANDOVER FAILURE)\b", RegexOptions.IgnoreCase);
            var recovery = Regex.IsMatch(allText, @"\b(REESTABLISHMENT COMPLETE|RECONFIGURATION COMPLETE|HANDOVER COMPLETE|SERVICE RESTORED|RECOVERED)\b", RegexOptions.IgnoreCase);
            var userOrNormalEnd = Regex.IsMatch(allText, @"\b(LOCAL_HANGUP|USER_TERMINATED|NORMAL_CLEARING|NORMAL CALL CLEARING|RELEASE COMPLETE|SIP BYE)\b", RegexOptions.IgnoreCase);
            var abnormalLoss = radioFailure && !recovery && !userOrNormalEnd;

            // A vendor disconnect cause by itself does not prove that an answered
            // call was dropped. Require explicit radio/network failure evidence.
            call.Result = !connected ? (call.EndTime.HasValue ? "Not Connected" : "Unknown")
                : abnormalLoss ? "Dropped"
                : "Connected";
            call.StatusDetail = ResolveDiagnosticStatusDetail(allText, call.Result);
            call.Reason = call.Result switch
            {
                "Dropped" => "Abnormal failure.",
                "Not Connected" => "Not connected.",
                "Connected" when radioFailure && recovery => "Normal disconnection; radio issue recovered.",
                "Connected" => "Normal disconnection.",
                _ => "Unknown call state."
            };
            var l3Technology = ResolveDiagnosticCallTechnologyFromL3(window, l3Rows, call.SessionId, call.StartTime, call.EndTime);
            if (!IsUnknownDiagnosticCategory(l3Technology))
                call.Technology = l3Technology;
            call.Evidence.AddRange(window.Take(100).Select(row => $"L3|{row.TimestampText}|{row.Category}|{row.Message}"));
        }

        private static bool IsDiagnosticCallStart(DiagnosticEventRow row)
        {
            var eventKey = (row.EventName ?? string.Empty).Trim();
            if (eventKey.Equals("CALL_DIAL_INITIATED", StringComparison.OrdinalIgnoreCase)
                || eventKey.Equals("CALL_DIALING", StringComparison.OrdinalIgnoreCase)
                || eventKey.Equals("IMS_DIAL_INTERNAL", StringComparison.OrdinalIgnoreCase)
                || eventKey.Equals("IMS_CALL_DIAL", StringComparison.OrdinalIgnoreCase)
                || eventKey.Equals("MO_CALL", StringComparison.OrdinalIgnoreCase))
                return true;

            var text = row.Text;
            if (Regex.IsMatch(text, @"\b(SIP(?:/2\.0)?\s+INVITE|CM SERVICE REQUEST|CC SETUP)\b", RegexOptions.IgnoreCase))
                return true;

            if (!eventKey.Equals("CallState", StringComparison.OrdinalIgnoreCase)
                && !eventKey.Equals("mPreciseCallState", StringComparison.OrdinalIgnoreCase))
                return false;

            var detail = row.Detail ?? string.Empty;
            return Regex.IsMatch(detail, @"\b(dial(?:ing)?|calling|trying)\b", RegexOptions.IgnoreCase)
                || (Regex.IsMatch(detail, @"\b(ring(?:ing)?|alert(?:ing)?)\b", RegexOptions.IgnoreCase)
                    && Regex.IsMatch(detail, @"\b(incoming|mt call|mobile terminated)\b", RegexOptions.IgnoreCase));
        }

        private static bool IsDiagnosticCallConnected(DiagnosticEventRow row)
        {
            var eventKey = (row.EventName ?? string.Empty).Trim();
            if (eventKey.Equals("CALL_CAPS_REMOTE", StringComparison.OrdinalIgnoreCase))
            {
                // Some device logs omit SIP 200/ACK and expose answer through
                // the remote media call-type transition instead.
                return Regex.IsMatch(row.Detail ?? string.Empty, @"\bcallType\s*=\s*3\b", RegexOptions.IgnoreCase);
            }

            if (eventKey.Equals("CALL_ACTIVE", StringComparison.OrdinalIgnoreCase))
            {
                var activeDetail = row.Detail ?? string.Empty;
                return !Regex.IsMatch(activeDetail, @"apply(?:Local|Remote)CallCapabilities|CALL_CAPS_(?:LOCAL|REMOTE)|localProfile|remoteProfile", RegexOptions.IgnoreCase)
                    && Regex.IsMatch(activeDetail, @"\b(active|connected|answered|established)\b", RegexOptions.IgnoreCase);
            }

            var detail = row.Detail ?? string.Empty;
            return (eventKey.Equals("CallState", StringComparison.OrdinalIgnoreCase)
                    || eventKey.Equals("mPreciseCallState", StringComparison.OrdinalIgnoreCase))
                && Regex.IsMatch(detail, @"\b(connected|established|answered|in[- ]?call)\b", RegexOptions.IgnoreCase);
        }

        private static TimeSpan? FindSuccessfulInviteHandshakeTime(IReadOnlyList<DiagnosticEventRow> events)
        {
            var ordered = events
                .Where(row => row.EventTime.HasValue)
                .OrderBy(row => row.EventTime)
                .ThenBy(row => row.Id)
                .ToList();
            var inviteSeen = false;

            foreach (var row in ordered)
            {
                var text = row.Text;
                if (Regex.IsMatch(text, @"\b(?:UL\s+)?SIP\s+INVITE\b", RegexOptions.IgnoreCase))
                {
                    inviteSeen = true;
                    continue;
                }

                if (!inviteSeen || !Regex.IsMatch(text, @"\bSIP\s*/\s*2\.0\s+200\s+OK\b", RegexOptions.IgnoreCase))
                    continue;

                var responseTime = row.EventTime!.Value;
                var ack = ordered.FirstOrDefault(candidate => candidate.EventTime > responseTime
                    && candidate.EventTime <= responseTime + TimeSpan.FromSeconds(5)
                    && Regex.IsMatch(candidate.Text, @"\b(?:UL\s+)?SIP\s+ACK\b", RegexOptions.IgnoreCase));
                if (ack?.EventTime == null)
                    continue;

                // Some logs contain provisional/repeated 200 responses. The
                // response immediately preceding ACK is the answer timestamp.
                if (!ordered.Any(candidate => candidate.EventTime > responseTime
                        && candidate.EventTime < ack.EventTime
                        && Regex.IsMatch(candidate.Text, @"\bSIP\s*/\s*2\.0\s+200\s+OK\b", RegexOptions.IgnoreCase)))
                    return ack.EventTime;
            }

            return null;
        }

        private static bool IsDiagnosticCallEnd(DiagnosticEventRow row)
        {
            var eventKey = (row.EventName ?? string.Empty).Trim();
            if (eventKey.Equals("CALL_DISCONNECTED", StringComparison.OrdinalIgnoreCase)
                || eventKey.Equals("CALL_DISCONNECT_NONZERO_CAUSE", StringComparison.OrdinalIgnoreCase)
                || eventKey.Equals("CALL_END", StringComparison.OrdinalIgnoreCase))
                return true;

            if (Regex.IsMatch(row.Text, @"\b(SIP(?:/2\.0)?\s+(?:BYE|CANCEL)|CC DISCONNECT|RELEASE COMPLETE)\b", RegexOptions.IgnoreCase))
                return true;

            return (eventKey.Equals("CallState", StringComparison.OrdinalIgnoreCase)
                    || eventKey.Equals("mPreciseCallState", StringComparison.OrdinalIgnoreCase))
                && Regex.IsMatch(row.Detail ?? string.Empty, @"\b(idle|disconnected|disconnecting|ended)\b", RegexOptions.IgnoreCase);
        }

        private static string ResolveDiagnosticResult(string text, bool connected)
        {
            var upper = text.ToUpperInvariant();
            if (connected && HasAny(upper, "DROP", "DROPPED", "CALL_DISCONNECT_NONZERO_CAUSE", "RADIO FAILURE", "RADIO LINK FAILURE", "RLF", "CONNECTION LOST", "HANDOVER FAILURE", "IMS REGISTRATION LOST", "BEARER FAILURE"))
            {
                return "Dropped";
            }
            return connected ? "Connected" : "Not Connected";
        }

        private static string ResolveDiagnosticStatusDetail(string text, string result)
        {
            var upper = text.ToUpperInvariant();
            if (HasAny(upper, "BUSY"))
                return "Busy";
            if (!string.Equals(result, "Connected", StringComparison.OrdinalIgnoreCase)
                && Regex.IsMatch(text, @"\bcause\s*[:=]\s*4\b", RegexOptions.IgnoreCase))
                return "Busy";
            if (HasAny(upper, "RADIO FAILURE"))
                return "Radio Failure";
            if (HasAny(upper, "REJECT"))
                return "Rejected";
            if (!string.Equals(result, "Connected", StringComparison.OrdinalIgnoreCase)
                && Regex.IsMatch(text, @"\bcause\s*[:=]\s*16\b", RegexOptions.IgnoreCase))
                return "Rejected";
            if (HasAny(upper, "NO ANSWER"))
                return "No Answer";
            if (string.Equals(result, "Connected", StringComparison.OrdinalIgnoreCase))
                return "Completed";
            if (string.Equals(result, "Dropped", StringComparison.OrdinalIgnoreCase))
                return "Dropped";
            return "Call Setup Failure";
        }

        private static string ResolveDiagnosticReason(string text)
        {
            var upper = text.ToUpperInvariant();
            if (HasAny(upper, "RADIO FAILURE"))
                return "Radio Failure";
            if (HasAny(upper, "BUSY"))
                return "Busy";
            if (HasAny(upper, "REJECT"))
                return "Rejected by network or remote party.";
            if (HasAny(upper, "NO ANSWER"))
                return "No answer.";
            if (HasAny(upper, "DROP", "DROPPED", "RLF"))
                return "Call dropped.";
            if (HasAny(upper, "LOCAL", "USER", "DEVICE"))
                return "Call ended locally by the user or device.";
            if (HasAny(upper, "IDLE", "ENDED", "DISCONNECT", "RELEASE"))
                return "Call ended.";
            return "No reason found in Event/L3 logs.";
        }

        private static string ResolveDiagnosticTechnology(
            string text,
            DiagnosticL3TimeIndex index,
            int? sessionId,
            TimeSpan? eventTime)
        {
            var upper = text.ToUpperInvariant();
            var directTechnology = ResolveDiagnosticRadioTechnology(upper);
            if (!IsUnknownDiagnosticCategory(directTechnology))
                return directTechnology;

            var l3Text = index.Find(sessionId, eventTime)?.Text.ToUpperInvariant() ?? string.Empty;
            var contextTechnology = ResolveDiagnosticRadioTechnology(l3Text);
            if (!IsUnknownDiagnosticCategory(contextTechnology))
                return contextTechnology;

            if (HasAny(upper, "LTE IMS", "VOLTE", "IMS", "SIP"))
                return "4G LTE";

            return "Unknown";
        }
        private static string ResolveDiagnosticCallTechnologyFromL3(
            IReadOnlyList<DiagnosticL3Row> windowRows,
            IReadOnlyList<DiagnosticL3Row> allL3Rows,
            int? sessionId,
            TimeSpan? startTime,
            TimeSpan? endTime)
        {
            var technology = ResolveTechnologyFromL3Rows(windowRows);
            if (!IsUnknownDiagnosticCategory(technology))
                return technology;

            var anchor = startTime ?? endTime;
            if (!anchor.HasValue)
                return "Unknown";

            var nearby = allL3Rows
                .Where(row => row.SessionId == sessionId && row.EventTime.HasValue)
                .Select(row => new
                {
                    Row = row,
                    Distance = Math.Min(
                        SecondsBetween(anchor.Value, row.EventTime!.Value),
                        SecondsBetween(row.EventTime!.Value, anchor.Value))
                })
                .Where(item => item.Distance <= 30)
                .OrderBy(item => item.Distance)
                .Take(20)
                .Select(item => item.Row)
                .ToList();

            return ResolveTechnologyFromL3Rows(nearby);
        }

        private static string ResolveTechnologyFromL3Rows(IReadOnlyList<DiagnosticL3Row> rows)
        {
            if (rows.Count == 0)
                return "Unknown";

            var text = string.Join(" ", rows.Select(row => row.Text)).ToUpperInvariant();
            var technology = ResolveDiagnosticRadioTechnology(text);
            if (!IsUnknownDiagnosticCategory(technology))
                return technology;

            if (HasAny(text, "LTE IMS", "VOLTE", "IMS", "SIP"))
                return "4G LTE";

            return "Unknown";
        }

        private static string ResolveDiagnosticRadioTechnology(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return "Unknown";

            var upper = text.ToUpperInvariant();
            if (HasAny(upper, "NR-RRC", "NR RRC", "NR_RRC") || Regex.IsMatch(upper, @"(^|[^A-Z0-9])5G([^A-Z0-9]|$)"))
                return "5G NSA / NR";

            if (HasAny(upper, "LTE ANCHOR", "LTE-ANCHOR", "LTE_ANCHOR", "ENDC", "EN-DC", "E-UTRA-NR", "EVENTB1-NR", "NR-R15", "MNR", "NSA"))
                return "4G LTE Anchor NSA";

            if (HasAny(upper, "LTE-RRC", "LTE RRC", "E-UTRA", "EUTRA", "LTE", "4G"))
                return "4G LTE";

            if (HasAny(upper, "WCDMA", "UMTS", "UTRAN", "HSPA", "3G"))
                return "3G";

            if (HasExplicit2GDiagnosticTechnology(upper))
                return "2G";

            return "Unknown";
        }
        private static bool HasExplicit2GDiagnosticTechnology(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return false;

            var upper = text.ToUpperInvariant();

            // Do not classify generic words like "2G", "GSM", "RxLev", or "RxQual" as L3 technology.
            // They can appear in CSV headers, display fields, Android properties, or KPI labels.
            // Only explicit 2G signalling/RAT protocol terms should create a 2G technology bucket.
            return Regex.IsMatch(upper, @"(^|[^A-Z0-9])(GERAN|GSM\s+RR|GSM-RR|LAPDM|LAPD-M|SDCCH|GPRS|EDGE)([^A-Z0-9]|$)");
        }

        private static bool HasAny(string text, params string[] terms)
        {
            return terms.Any(term => text.Contains(term, StringComparison.OrdinalIgnoreCase));
        }

        private static string? FormatDiagnosticTime(TimeSpan? value, string? fallback)
        {
            if (value.HasValue)
            {
                return value.Value.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);
            }

            return string.IsNullOrWhiteSpace(fallback) ? null : fallback;
        }

        private static string? FormatDiagnosticDuration(double? seconds)
        {
            if (!seconds.HasValue)
                return null;

            var rounded = (int)Math.Round(seconds.Value);
            if (rounded < 60)
                return $"{rounded}s";

            var minutes = rounded / 60;
            var remainSeconds = rounded % 60;
            return remainSeconds == 0 ? $"{minutes}m" : $"{minutes}m {remainSeconds}s";
        }

        private static double SecondsBetween(TimeSpan start, TimeSpan end)
        {
            var seconds = (end - start).TotalSeconds;
            if (seconds < 0)
            {
                seconds += TimeSpan.FromDays(1).TotalSeconds;
            }

            return seconds;
        }

        private static TimeSpan? ParseDiagnosticTime(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return null;

            value = value.Trim();
            var formats = new[]
            {
                @"hh\:mm\:ss\.fff",
                @"h\:mm\:ss\.fff",
                @"hh\:mm\:ss",
                @"h\:mm\:ss"
            };

            if (TimeSpan.TryParseExact(value, formats, CultureInfo.InvariantCulture, out var exact))
                return exact;

            if (DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var dateTime))
                return dateTime.TimeOfDay;

            return null;
        }

        private static string? ReadString(DbDataReader reader, int ordinal)
        {
            return reader.IsDBNull(ordinal) ? null : reader.GetValue(ordinal)?.ToString();
        }

        private static int? ReadInt32(DbDataReader reader, int ordinal)
        {
            if (reader.IsDBNull(ordinal))
                return null;
            return Convert.ToInt32(reader.GetValue(ordinal), CultureInfo.InvariantCulture);
        }

        private static long? ReadInt64(DbDataReader reader, int ordinal)
        {
            if (reader.IsDBNull(ordinal))
                return null;
            return Convert.ToInt64(reader.GetValue(ordinal), CultureInfo.InvariantCulture);
        }

        private static double? ReadDouble(DbDataReader reader, int ordinal)
        {
            if (reader.IsDBNull(ordinal))
                return null;
            return Convert.ToDouble(reader.GetValue(ordinal), CultureInfo.InvariantCulture);
        }

        private async Task<SubSessionPolygonScope> ResolveSubSessionPolygonScopeAsync(
            DbConnection conn,
            List<int> requestedSessionIds,
            CancellationToken ct = default)
        {
            var scope = new SubSessionPolygonScope();
            if (requestedSessionIds.Count == 0)
                return scope;

            var requestedSet = requestedSessionIds.ToHashSet();

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                SELECT id, ref_session_id
                FROM tbl_project
                WHERE ref_session_id IS NOT NULL
                  AND TRIM(ref_session_id) <> ''
                  AND `polygon` IS NOT NULL
                  AND NOT ST_IsEmpty(`polygon`);";
            cmd.CommandTimeout = 180;

            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                if (reader.IsDBNull(0) || reader.IsDBNull(1))
                    continue;

                var projectId = Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture);
                var matchedSessionIds = ParseCsvToIntList(reader.GetString(1))
                    .Where(requestedSet.Contains)
                    .Distinct()
                    .ToList();

                if (matchedSessionIds.Count == 0)
                    continue;

                scope.ProjectIds.Add(projectId);
                scope.SessionIdsWithProjectPolygon.AddRange(matchedSessionIds);
            }

            scope.ProjectIds.Sort();
            scope.SessionIdsWithProjectPolygon.Sort();

            return scope;
        }

        private static async Task<string?> GetFirstExistingColumnAsync(DbConnection conn, string tableName, params string[] candidateColumns)
        {
            if (candidateColumns.Length == 0)
            {
                return null;
            }

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $@"
                SELECT COLUMN_NAME
                FROM INFORMATION_SCHEMA.COLUMNS
                WHERE TABLE_SCHEMA = DATABASE()
                  AND TABLE_NAME = @tableName
                  AND COLUMN_NAME IN ({string.Join(", ", candidateColumns.Select((_, i) => $"@column{i}"))});";

            AddParam(cmd, "@tableName", tableName);
            for (var i = 0; i < candidateColumns.Length; i++)
            {
                AddParam(cmd, $"@column{i}", candidateColumns[i]);
            }

            var existingColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                if (!reader.IsDBNull(0))
                {
                    existingColumns.Add(reader.GetString(0));
                }
            }

            return candidateColumns.FirstOrDefault(existingColumns.Contains);
        }

        private sealed class ExistingColumnInfo
        {
            public string Name { get; init; } = string.Empty;
            public string DataType { get; init; } = string.Empty;
            public string ColumnType { get; init; } = string.Empty;
        }

        private static async Task<ExistingColumnInfo?> GetFirstExistingColumnInfoAsync(DbConnection conn, string tableName, params string[] candidateColumns)
        {
            if (candidateColumns.Length == 0)
            {
                return null;
            }

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $@"
                SELECT COLUMN_NAME, DATA_TYPE, COLUMN_TYPE
                FROM INFORMATION_SCHEMA.COLUMNS
                WHERE TABLE_SCHEMA = DATABASE()
                  AND TABLE_NAME = @tableName
                  AND COLUMN_NAME IN ({string.Join(", ", candidateColumns.Select((_, i) => $"@column{i}"))});";

            AddParam(cmd, "@tableName", tableName);
            for (var i = 0; i < candidateColumns.Length; i++)
            {
                AddParam(cmd, $"@column{i}", candidateColumns[i]);
            }

            var existingColumns = new Dictionary<string, ExistingColumnInfo>(StringComparer.OrdinalIgnoreCase);
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                if (reader.IsDBNull(0))
                {
                    continue;
                }

                var columnName = reader.GetString(0);
                existingColumns[columnName] = new ExistingColumnInfo
                {
                    Name = columnName,
                    DataType = reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
                    ColumnType = reader.IsDBNull(2) ? string.Empty : reader.GetString(2),
                };
            }

            foreach (var candidate in candidateColumns)
            {
                if (existingColumns.TryGetValue(candidate, out var match))
                {
                    return match;
                }
            }

            return null;
        }

        private static bool IsTextColumnType(string? dataType)
        {
            var normalized = string.IsNullOrWhiteSpace(dataType) ? string.Empty : dataType.Trim().ToLowerInvariant();
            return normalized is "char" or "varchar" or "text" or "tinytext" or "mediumtext" or "longtext";
        }

        private static bool IsNumericColumnType(string? dataType)
        {
            var normalized = string.IsNullOrWhiteSpace(dataType) ? string.Empty : dataType.Trim().ToLowerInvariant();
            return normalized is
                "tinyint" or
                "smallint" or
                "mediumint" or
                "int" or
                "integer" or
                "bigint" or
                "decimal" or
                "numeric" or
                "float" or
                "double" or
                "real";
        }

        private async Task EnsureSitePredictionTextColumnAsync(
            DbConnection conn,
            string tableName,
            string columnName,
            string varcharDefinition = "VARCHAR(255) NULL")
        {
            await using var inspectCmd = conn.CreateCommand();
            inspectCmd.CommandText = @"
                SELECT DATA_TYPE
                FROM INFORMATION_SCHEMA.COLUMNS
                WHERE TABLE_SCHEMA = DATABASE()
                  AND TABLE_NAME = @tableName
                  AND COLUMN_NAME = @columnName
                LIMIT 1;";
            AddParam(inspectCmd, "@tableName", tableName);
            AddParam(inspectCmd, "@columnName", columnName);

            var dataTypeObj = await inspectCmd.ExecuteScalarAsync();
            var dataType = dataTypeObj == null || dataTypeObj == DBNull.Value
                ? null
                : Convert.ToString(dataTypeObj)?.Trim();

            if (string.IsNullOrWhiteSpace(dataType))
            {
                await using var addCmd = conn.CreateCommand();
                addCmd.CommandText = $@"ALTER TABLE `{tableName}` ADD COLUMN `{columnName}` {varcharDefinition};";
                await addCmd.ExecuteNonQueryAsync();
                return;
            }

            if (IsTextColumnType(dataType))
            {
                return;
            }

            await using var alterCmd = conn.CreateCommand();
            alterCmd.CommandText = $@"ALTER TABLE `{tableName}` MODIFY COLUMN `{columnName}` {varcharDefinition};";
            await alterCmd.ExecuteNonQueryAsync();
        }

        private async Task EnsureSitePredictionNameColumnsAsync(DbConnection conn)
        {
            await EnsureSitePredictionTextColumnAsync(conn, "site_prediction", "site");
            await EnsureSitePredictionTextColumnAsync(conn, "site_prediction_optimized", "site");
            await EnsureSitePredictionTextColumnAsync(conn, "site_prediction", "site_name");
            await EnsureSitePredictionTextColumnAsync(conn, "site_prediction_optimized", "site_name");
        }

        private async Task EnsureSitePredictionCellIdColumnsAsync(DbConnection conn)
        {
            await EnsureSitePredictionTextColumnAsync(conn, "site_prediction", "cell_id", "VARCHAR(64) NULL");
            await EnsureSitePredictionTextColumnAsync(conn, "site_prediction_optimized", "cell_id", "VARCHAR(64) NULL");
        }

        private async Task EnsureSitePredictionFrequencyColumnsAsync(DbConnection conn)
        {
            await EnsureSitePredictionTextColumnAsync(conn, "site_prediction", "frequency", "VARCHAR(64) NULL");
            await EnsureSitePredictionTextColumnAsync(conn, "site_prediction_optimized", "frequency", "VARCHAR(64) NULL");
        }

        private async Task EnsureSitePredictionBandColumnsAsync(DbConnection conn)
        {
            await EnsureSitePredictionTextColumnAsync(conn, "site_prediction", "band", "VARCHAR(50) NULL");
            var hasOptimizedTable = await DiagnosticTableExistsAsync(conn, "site_prediction_optimized");
            if (hasOptimizedTable)
                await EnsureSitePredictionTextColumnAsync(conn, "site_prediction_optimized", "band", "VARCHAR(50) NULL");

            // Older databases stored this column as a number. Once converted to
            // text, recover or correct the prefix from the row technology for
            // legacy numeric and prefixed values.
            var tables = hasOptimizedTable
                ? new[] { "site_prediction", "site_prediction_optimized" }
                : new[] { "site_prediction" };
            foreach (var table in tables)
            {
                await using var normalizeCmd = conn.CreateCommand();
                normalizeCmd.CommandText = $@"
                    UPDATE `{table}`
                    SET band = CASE
                        WHEN TRIM(COALESCE(band, '')) REGEXP '^[bBnN]?[0-9]+$'
                         AND UPPER(COALESCE(Technology, technology, '')) REGEXP '(^|[^A-Z0-9])(5G|NR)([^A-Z0-9]|$)'
                            THEN CONCAT('n', CASE WHEN LEFT(TRIM(band), 1) IN ('B', 'b', 'N', 'n') THEN SUBSTRING(TRIM(band), 2) ELSE TRIM(band) END)
                        WHEN TRIM(COALESCE(band, '')) REGEXP '^[bBnN]?[0-9]+$'
                         AND UPPER(COALESCE(Technology, technology, '')) REGEXP '(^|[^A-Z0-9])(4G|LTE)([^A-Z0-9]|$)'
                            THEN CONCAT('B', CASE WHEN LEFT(TRIM(band), 1) IN ('B', 'b', 'N', 'n') THEN SUBSTRING(TRIM(band), 2) ELSE TRIM(band) END)
                        ELSE TRIM(band)
                    END
                    WHERE band IS NOT NULL
                      AND TRIM(band) <> ''
                      AND (
                          TRIM(band) REGEXP '^[0-9]+$'
                          OR (
                              UPPER(COALESCE(Technology, technology, '')) REGEXP '(^|[^A-Z0-9])(5G|NR)([^A-Z0-9]|$)'
                              AND TRIM(band) REGEXP '^[bB][0-9]+$'
                          )
                          OR (
                              UPPER(COALESCE(Technology, technology, '')) REGEXP '(^|[^A-Z0-9])(4G|LTE)([^A-Z0-9]|$)'
                              AND TRIM(band) REGEXP '^[nN][0-9]+$'
                          )
                      );";
                await normalizeCmd.ExecuteNonQueryAsync();
            }
        }

        private async Task EnsureProjectRefSessionIdColumnAsync()
        {
            var conn = db.Database.GetDbConnection();
            if (conn.State != ConnectionState.Open)
                await conn.OpenAsync();

            await EnsureSitePredictionTextColumnAsync(conn, "tbl_project", "ref_session_id", "LONGTEXT NULL");
        }

        private async Task RefreshProjectL3FlagFromSessionsAsync(int projectId)
        {
            // Derive the project flag from actual imported L3 rows, not a static value.
            await db.Database.ExecuteSqlInterpolatedAsync($@"
                UPDATE tbl_project p
                SET l3 = EXISTS(
                    SELECT 1
                    FROM tbl_l3_log l
                    WHERE l.session_id IS NOT NULL
                      AND FIND_IN_SET(CAST(l.session_id AS CHAR), p.ref_session_id) > 0
                )
                WHERE p.id = {projectId};");
        }

        private async Task EnsureSitePredictionColorColumnAsync(DbConnection conn)
        {
            await using var existsCmd = conn.CreateCommand();
            existsCmd.CommandText = @"
                SELECT COUNT(*)
                FROM INFORMATION_SCHEMA.COLUMNS
                WHERE TABLE_SCHEMA = DATABASE()
                  AND TABLE_NAME = 'site_prediction'
                  AND COLUMN_NAME = 'site_color';";

            var exists = Convert.ToInt32(await existsCmd.ExecuteScalarAsync());
            if (exists > 0)
                return;

            await using var alterCmd = conn.CreateCommand();
            alterCmd.CommandText = "ALTER TABLE `site_prediction` ADD COLUMN `site_color` VARCHAR(50) NULL;";
            await alterCmd.ExecuteNonQueryAsync();
        }

        public sealed class SitePredictionClusterColorRequest
        {
            public long? ProjectId { get; set; }
            public string? Cluster { get; set; }
            public string? ColorCode { get; set; }
            public string? SiteColor { get; set; }
            public string? SiteColorCode { get; set; }
            public string? Color { get; set; }

            [System.Text.Json.Serialization.JsonExtensionData]
            public Dictionary<string, System.Text.Json.JsonElement>? Extra { get; set; }
        }

        private static string? FirstNonBlank(params string?[] values)
        {
            foreach (var value in values)
            {
                if (!string.IsNullOrWhiteSpace(value))
                    return value.Trim();
            }
            return null;
        }

        private static string? GetExtraString(SitePredictionClusterColorRequest? request, params string[] keys)
        {
            if (request?.Extra == null || keys.Length == 0)
                return null;

            foreach (var key in keys)
            {
                var match = request.Extra.FirstOrDefault(x => string.Equals(x.Key, key, StringComparison.OrdinalIgnoreCase));
                if (string.IsNullOrWhiteSpace(match.Key))
                    continue;

                if (match.Value.ValueKind == System.Text.Json.JsonValueKind.String)
                    return match.Value.GetString();

                if (match.Value.ValueKind != System.Text.Json.JsonValueKind.Null &&
                    match.Value.ValueKind != System.Text.Json.JsonValueKind.Undefined)
                {
                    return match.Value.ToString();
                }
            }

            return null;
        }

        private static long? TryParseLong(string? value)
        {
            return long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : null;
        }

        private static bool IsSupportedColorCode(string value)
        {
            var color = value.Trim();
            return Regex.IsMatch(color, "^#(?:[0-9a-fA-F]{3}|[0-9a-fA-F]{4}|[0-9a-fA-F]{6}|[0-9a-fA-F]{8})$") ||
                   Regex.IsMatch(color, "^rgba?\\([^)]{1,80}\\)$", RegexOptions.IgnoreCase) ||
                   Regex.IsMatch(color, "^hsla?\\([^)]{1,80}\\)$", RegexOptions.IgnoreCase);
        }

        private static bool TryParseNodeIdForNumericColumn(string? raw, out double parsedValue)
        {
            parsedValue = 0;
            if (string.IsNullOrWhiteSpace(raw))
            {
                return false;
            }

            var trimmed = raw.Trim();
            if (double.TryParse(trimmed, NumberStyles.Any, CultureInfo.InvariantCulture, out parsedValue))
            {
                return true;
            }

            var match = Regex.Match(trimmed, @"^[A-Za-z_\-\s]*?(\d+(?:\.\d+)?)$");
            if (!match.Success)
            {
                return false;
            }

            return double.TryParse(match.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out parsedValue);
        }

        private static double? TryParseNullableDouble(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            if (double.TryParse(raw, NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed))
            {
                return parsed;
            }

            return null;
        }

        private static float? TryParseNullableFloat(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            if (float.TryParse(raw, NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed))
            {
                return parsed;
            }

            return null;
        }


        private static double RoundMetric(double value)
        {
            return Math.Round(value, 2, MidpointRounding.AwayFromZero);
        }

        private static List<int> ParseCsvToIntList(string? csv)
        {
            if (string.IsNullOrWhiteSpace(csv)) return new List<int>();
            var parts = csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var list = new List<int>(parts.Length);
            foreach (var s in parts)
                if (int.TryParse(s, out var v)) list.Add(v);
            return list;
        }

        // =========================================================
        // ================== Polygon analytics ====================
        // =========================================================

        [HttpGet, Route("GetPolygonLogCount")]
        public async Task<JsonResult> GetPolygonLogCount(int polygonId, DateTime? from = null, DateTime? to = null)
        {
            try
            {
                var cacheKey = BuildMapViewCacheKey("polygon-log-count", polygonId, from, to);
                var cached = await TryGetMapViewCacheAsync<object>(cacheKey);
                if (cached != null)
                    return Json(cached);

                IQueryable<tbl_network_log> q = db.tbl_network_log.Where(l => l.polygon_id == polygonId);

                if (from.HasValue)
                    q = q.Where(l => l.timestamp >= from.Value);

                if (to.HasValue)
                    q = q.Where(l => l.timestamp < to.Value.AddDays(1));

                var total = await q.CountAsync();
                DateTime? first = await q.MinAsync(l => l.timestamp);
                DateTime? last = await q.MaxAsync(l => l.timestamp);

                var response = new { polygonId, total, from, to, first, last };
                await SetMapViewCacheAsync(cacheKey, response);
                return Json(response);
            }
            catch (Exception ex)
            {
                return new JsonResult(new { message = "Server error: " + SafeException.Get(ex) }) { StatusCode = 500 };
            }
        }

        // =========================================================
        // =========== Project creation / polygon linking ==========
        // =========================================================

        public class CreateProjectModel
        {
            public string ProjectName { get; set; } = string.Empty;
            public string? Provider { get; set; }
            public string? Tech { get; set; }
            public string? Band { get; set; }
            public string? EarFcn { get; set; }
            public string? Apps { get; set; }
            public DateTime? FromDate { get; set; }
            public DateTime? ToDate { get; set; }
            public List<int>? PolygonIds { get; set; }
            public List<int>? SessionIds { get; set; }
            public string? GridSize { get; set; }
            public string? grid_size { get; set; }
            public string? LogGrid { get; set; }
            public string? log_grid { get; set; }
            public int? company_id { get; set; }
            public int? CompanyId { get; set; }
        }

        public class UpdateProjectSessionsModel
        {
            public int ProjectId { get; set; }
            public List<int>? SessionIds { get; set; }
        }

        public class UpdateProjectSiteSizeModel
        {
            public int ProjectId { get; set; }
            public decimal SiteSize { get; set; }
        }

        private async Task<List<int>> FilterSessionIdsWithMappableLogsAsync(IEnumerable<int>? sessionIds)
        {
            var requested = (sessionIds ?? Enumerable.Empty<int>())
                .Where(id => id > 0)
                .Distinct()
                .ToList();

            if (requested.Count == 0)
                return new List<int>();

            var conn = db.Database.GetDbConnection();
            var shouldClose = false;
            if (conn.State != ConnectionState.Open)
            {
                await conn.OpenAsync(HttpContext.RequestAborted);
                shouldClose = true;
            }

            var available = new List<int>();
            try
            {
                await using var cmd = conn.CreateCommand();
                var parameterNames = new List<string>();
                AddParams(cmd, "validSid", requested, parameterNames);
                cmd.CommandText = $@"
                    SELECT s.id
                    FROM tbl_session s
                    WHERE s.id IN ({string.Join(",", parameterNames)})
                      AND EXISTS (
                        SELECT 1
                        FROM tbl_network_log nl
                        WHERE nl.session_id = s.id
                      AND nl.lat IS NOT NULL
                      AND nl.lon IS NOT NULL
                      AND (nl.primary_cell_info_1 LIKE 'SSID:%' OR nl.primary_cell_info_1 LIKE '%BSSID:%'
                           OR UPPER(TRIM(COALESCE(nl.band, ''))) <> 'UNKNOWN')
                      AND nl.primary_cell_info_1 IS NOT NULL
                      AND TRIM(nl.primary_cell_info_1) <> ''
                      AND (
                          NULLIF(TRIM(nl.band), '') IS NOT NULL
                          OR UPPER(TRIM(COALESCE(nl.network, ''))) LIKE '%5G%'
                          OR nl.primary_cell_info_1 LIKE 'SSID:%'
                          OR nl.primary_cell_info_1 LIKE '%BSSID:%'
                      )
                      AND (
                          nl.primary_cell_info_1 LIKE '%mRegistered=YES%'
                          OR nl.primary_cell_info_1 LIKE 'SSID:%'
                          OR nl.primary_cell_info_1 LIKE '%BSSID:%'
                          OR LOWER(COALESCE(s.type, '')) = 'wifi'
                          OR UPPER(CONCAT_WS(' ', COALESCE(nl.network, ''), COALESCE(nl.band, ''), COALESCE(nl.primary_cell_info_1, ''), COALESCE(nl.all_neigbor_cell_info, ''))) LIKE '%5G%'
                          OR UPPER(CONCAT_WS(' ', COALESCE(nl.network, ''), COALESCE(nl.band, ''), COALESCE(nl.primary_cell_info_1, ''), COALESCE(nl.all_neigbor_cell_info, ''))) LIKE '%NRARFCN%'
                          OR UPPER(CONCAT_WS(' ', COALESCE(nl.network, ''), COALESCE(nl.band, ''), COALESCE(nl.primary_cell_info_1, ''), COALESCE(nl.all_neigbor_cell_info, ''))) LIKE '%MNR%'
                          OR UPPER(CONCAT_WS(' ', COALESCE(nl.network, ''), COALESCE(nl.band, ''), COALESCE(nl.primary_cell_info_1, ''), COALESCE(nl.all_neigbor_cell_info, ''))) LIKE '%NCI%'
                          OR UPPER(CONCAT_WS(' ', COALESCE(nl.network, ''), COALESCE(nl.band, ''), COALESCE(nl.primary_cell_info_1, ''), COALESCE(nl.all_neigbor_cell_info, ''))) REGEXP '(^|[^A-Z0-9])NR([^A-Z0-9]|$)'
                          OR UPPER(CONCAT_WS(' ', COALESCE(nl.network, ''), COALESCE(nl.band, ''), COALESCE(nl.primary_cell_info_1, ''), COALESCE(nl.all_neigbor_cell_info, ''))) REGEXP '(^|[^A-Z0-9])N[0-9]{{1,3}}([^A-Z0-9]|$)'
                      )
                      LIMIT 1
                    );";

                await using var reader = await cmd.ExecuteReaderAsync(HttpContext.RequestAborted);
                while (await reader.ReadAsync(HttpContext.RequestAborted))
                {
                    if (!reader.IsDBNull(0))
                        available.Add(Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture));
                }
            }
            finally
            {
                if (shouldClose && conn.State == ConnectionState.Open)
                    await conn.CloseAsync();
            }

            var availableSet = available.ToHashSet();
            return requested.Where(availableSet.Contains).ToList();
        }

        private async Task SanitizeProjectListSessionsAsync(List<object> projects)
        {
            var rows = projects.Cast<Dictionary<string, object?>>().ToList();
            var sessionIdsByProject = rows.Select(row => ParseCsvToIntList(
                Convert.ToString(row["ref_session_id"], CultureInfo.InvariantCulture))).ToList();
            var available = (await FilterSessionIdsWithMappableLogsAsync(
                sessionIdsByProject.SelectMany(ids => ids))).ToHashSet();

            for (var i = 0; i < rows.Count; i++)
            {
                var filtered = sessionIdsByProject[i].Where(available.Contains).Distinct().ToList();
                rows[i]["ref_session_id"] = filtered.Count == 0 ? null : string.Join(",", filtered);
            }
        }

        private static Dictionary<string, object?> ReadProjectListRow(DbDataReader reader, bool includeGeometry)
        {
            var row = new Dictionary<string, object?>();
            foreach (var name in new[]
            {
                "id", "project_name", "ref_session_id", "from_date", "to_date", "provider",
                "tech", "band", "earfcn", "apps", "grid_size", "log_grid", "sitesize",
                "l3", "event", "created_on", "Download_path"
            })
                row[name] = reader[name] == DBNull.Value ? null : reader[name];

            row["l3"] = Convert.ToBoolean(row["l3"] ?? false, CultureInfo.InvariantCulture);
            row["event"] = Convert.ToBoolean(row["event"] ?? false, CultureInfo.InvariantCulture);
            foreach (var name in new[] { "project_polygon_wkt", "region_wkt", "region_blob_b64", "geometry_wkt" })
            {
                row[name] = includeGeometry && reader[name] != DBNull.Value ? reader[name] : null;
            }
            return row;
        }

        private async Task<(int? CompanyId, string? Error)> ResolveProjectCompanyIdAsync(CreateProjectModel? model)
        {
            var isSuperAdmin = _userScope.IsSuperAdmin(User);
            int? requestedCompanyId = model?.company_id ?? model?.CompanyId;
            int targetCompanyId = _userScope.GetTargetCompanyId(User, requestedCompanyId);
            int? projectCompanyId = targetCompanyId > 0 ? targetCompanyId : null;

            if (!projectCompanyId.HasValue && model?.SessionIds != null && model.SessionIds.Any())
            {
                var inferredCompanyIds = await (
                    from s in db.tbl_session
                    join u in db.tbl_user on s.user_id equals u.id
                    where s.id.HasValue
                          && model.SessionIds.Contains(s.id.Value)
                          && u.company_id.HasValue
                          && u.company_id.Value > 0
                    select u.company_id.GetValueOrDefault()
                )
                .Distinct()
                .Take(2)
                .ToListAsync();

                if (inferredCompanyIds.Count == 1)
                {
                    projectCompanyId = inferredCompanyIds[0];
                }
                else if (inferredCompanyIds.Count > 1)
                {
                    if (isSuperAdmin && !requestedCompanyId.HasValue)
                    {
                        projectCompanyId = 0;
                    }
                    else
                    {
                        return (null, "Selected sessions belong to multiple companies. Please choose sessions from a single company.");
                    }
                }
            }

            if (!projectCompanyId.HasValue)
            {
                if (isSuperAdmin && !requestedCompanyId.HasValue)
                {
                    return (0, null);
                }

                return (null, "Company is required to create a project. Please select a company or choose sessions from one company.");
            }

            return (projectCompanyId, null);
        }

        [HttpPost, Route("CreateProjectWithPolygons")]

public async Task<JsonResult> CreateProjectWithPolygons([FromBody] CreateProjectModel model)
{
    var message = new ReturnAPIResponse();
    int newProjectId = 0; 

    if (model == null || string.IsNullOrWhiteSpace(model.ProjectName))
    {
        return Json(new { Status = 0, Message = "Project Name is required." });
    }

    var companyResolution = await ResolveProjectCompanyIdAsync(model);
    if (!companyResolution.CompanyId.HasValue)
    {
        return Json(new { Status = 0, Message = companyResolution.Error });
    }
    var mappableSessionIds = await FilterSessionIdsWithMappableLogsAsync(model.SessionIds);

    // 2. Create the Execution Strategy
    var strategy = db.Database.CreateExecutionStrategy();

    try
    {
        await EnsureProjectRefSessionIdColumnAsync();

        await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            try
            {
                var newProj = new tbl_project
                {
                    project_name   = model.ProjectName,
                    company_id     = companyResolution.CompanyId.Value,
                    provider       = model.Provider,
                    tech           = model.Tech,
                    band           = model.Band,
                    earfcn         = model.EarFcn,
                    apps           = model.Apps,
                    from_date      = model.FromDate?.ToString("yyyy-MM-dd"),
                    to_date        = model.ToDate?.ToString("yyyy-MM-dd"),
                    created_on     = DateTime.UtcNow,
                    status         = 1,
                    ref_session_id = mappableSessionIds.Any()
                                        ? string.Join(",", mappableSessionIds)
                                        : null
                };

                db.tbl_project.Add(newProj);
                await db.SaveChangesAsync();
                await RefreshProjectL3FlagFromSessionsAsync(newProj.id);

                newProjectId = newProj.id; 
                await TryUpdateProjectGridSizeAsync(newProjectId, model.GridSize ?? model.grid_size);
                await TryUpdateProjectLogGridAsync(newProjectId, model.LogGrid ?? model.log_grid);
                await TryUpdateProjectSiteSizeAsync(newProjectId, 1m);

                if (model.PolygonIds != null && model.PolygonIds.Any())
                {
                    var polygons = await db.map_regions
                                           .Where(p => model.PolygonIds.Contains(p.id))
                                           .ToListAsync();

                    foreach (var p in polygons)
                    {
                        p.tbl_project_id = newProj.id;
                    }

                    await db.SaveChangesAsync();
                }

                await transaction.CommitAsync();
            }
            catch
            {
                await transaction.RollbackAsync();
                throw; 
            }
        });

        // Fetch the created project data 
        var createdProjectData = await db.tbl_project
            .AsNoTracking()
            .Where(p => p.id == newProjectId)
            .Select(p => new
            {
                p.id,
                p.project_name,
                p.ref_session_id,
                p.from_date,
                p.to_date,
                p.provider,
                p.tech,
                p.band,
                p.earfcn,
                p.apps,
                p.created_on,
                p.status
            })
            .FirstOrDefaultAsync();

        message.Status  = 1;
        message.Message = "Project created successfully.";
        message.Data    = new
        {
            projectId = newProjectId,
            project   = createdProjectData
        };

        await ProjectListCache.InvalidateAsync(_redis);
    }
    catch (Exception ex)
    {
        // SURFACING THE REAL ERROR:
        // EF Core hides DB constraints in the InnerException. This will print the actual SQL error.
        string actualError = SafeException.GetInnermost(ex);
        
        message.Status  = 0;
        message.Message = "Error creating project: " + actualError;
        message.Data    = null;
    }

    return Json(message);
}

        [HttpPost, Route("AssignPolygonToProject")]
        public async Task<JsonResult> AssignPolygonToProject(int polygonId, int projectId)
        {
            var message = new ReturnAPIResponse();
            try
            {
                var conn = db.Database.GetDbConnection();
                if (conn.State != ConnectionState.Open) await conn.OpenAsync();

                await using (var existsCmd = conn.CreateCommand())
                {
                    existsCmd.CommandText = "SELECT COUNT(1) FROM map_regions WHERE id = @polygonId;";
                    AddParam(existsCmd, "@polygonId", polygonId);
                    var existsRaw = await existsCmd.ExecuteScalarAsync();
                    var exists = existsRaw != null && existsRaw != DBNull.Value && Convert.ToInt32(existsRaw) > 0;
                    if (!exists)
                    {
                        message.Status = 0;
                        message.Message = "Polygon not found.";
                        return Json(message);
                    }
                }

                await using (var updateCmd = conn.CreateCommand())
                {
                    updateCmd.CommandText = "UPDATE map_regions SET tbl_project_id = @projectId WHERE id = @polygonId;";
                    AddParam(updateCmd, "@projectId", projectId);
                    AddParam(updateCmd, "@polygonId", polygonId);
                    await updateCmd.ExecuteNonQueryAsync();
                }

                await InvalidateMapViewCachesAsync();

                message.Status = 1;
                message.Message = "Polygon linked to project.";
            }
            catch (Exception ex)
            {
                message.Status = 0;
                message.Message = "Error: " + SafeException.Get(ex);
            }
            return Json(message);
        }

        // =========================================================
        // =============== Logs: list/filter endpoints =============
        // =========================================================

public class MapFilter
{
    public int session_id { get; set; }
    public string? NetworkType { get; set; } // This now refers to Provider
    public DateTime? StartDate { get; set; }
    public DateTime? EndDate { get; set; }
    public long? project_id { get; set; }
    public int page { get; set; } = 1;
    public int limit { get; set; } = 50000;
}

public class LogFilterModel
{
    public DateTime? StartDate { get; set; }
    public DateTime? EndDate { get; set; }
    public TimeSpan? StartTime { get; set; }   // Time picker (HH:mm or HH:mm:ss)
    public TimeSpan? EndTime { get; set; } 
    public string? Provider { get; set; }
    public int? PolygonId { get; set; }
    public DateTime? CursorTs { get; set; }
}

// App list


// App list
private static readonly string[] BaseApps =
{
    "Whatsapp","Instagram","YT","Google Chrome","Google Search","FB",
    "Gmail","Outlook","Spotify","Blinkit","Jio Hotstar","Netflix","Amazon Prime"
};

private sealed class AppAgg
{
    public string AppName { get; }
    public int SampleCount { get; set; }

    public double RsrpSum { get; set; }
    public int RsrpCnt { get; set; }

    public double RsrqSum { get; set; }
    public int RsrqCnt { get; set; }

    public double SinrSum { get; set; }
    public int SinrCnt { get; set; }

    public double MosSum { get; set; }
    public int MosCnt { get; set; }

    // Throughput
    public double DlSum { get; set; }
    public int DlCnt { get; set; }

    public double UlSum { get; set; }
    public int UlCnt { get; set; }

    // Duration tracking
    public DateTime? PreviousTimestamp { get; set; }
    public int ActiveDurationSeconds { get; set; }
    public DateTime? FirstTimestamp { get; set; }
    public DateTime? LastTimestamp { get; set; }

    public AppAgg(string name) { AppName = name; }

    // This was the missing method causing your error
    public void AddSample(DateTime ts, double? rsrp, double? rsrq, double? sinr, double? mos, string? dl_tpt, string? ul_tpt)
    {
        // 1. Accumulate Signal KPIs
        if (rsrp.HasValue) { RsrpSum += rsrp.Value; RsrpCnt++; }
        if (rsrq.HasValue) { RsrqSum += rsrq.Value; RsrqCnt++; }
        if (sinr.HasValue) { SinrSum += sinr.Value; SinrCnt++; }
        if (mos.HasValue)  { MosSum += mos.Value;  MosCnt++; }

        // 2. Accumulate Throughput (Convert string to double safely)
        if (double.TryParse(dl_tpt, NumberStyles.Any, CultureInfo.InvariantCulture, out var dlVal))
        {
            DlSum += dlVal; DlCnt++;
        }
        if (double.TryParse(ul_tpt, NumberStyles.Any, CultureInfo.InvariantCulture, out var ulVal))
        {
            UlSum += ulVal; UlCnt++;
        }

        // 3. Track Duration
        if (!FirstTimestamp.HasValue) FirstTimestamp = ts;
        LastTimestamp = ts;

        if (PreviousTimestamp.HasValue)
        {
            var gap = (ts - PreviousTimestamp.Value).TotalSeconds;
            // Only count duration if samples are close enough (e.g., < 300 seconds)
            if (gap > 0 && gap <= 300) // 300 matches the 'MaxGapSeconds' passed in calls
            {
                ActiveDurationSeconds += (int)gap;
            }
        }
        PreviousTimestamp = ts;
    }

    // This method is used to finalize the result for the JSON response
    public object ToResult(int maxGapSeconds)
    {
        return new AppSummaryResult
        {
            appName = AppName,
            SampleCount = SampleCount,
            avgRsrp = RsrpCnt > 0 ? Math.Round(RsrpSum / RsrpCnt, 2) : 0,
            avgRsrq = RsrqCnt > 0 ? Math.Round(RsrqSum / RsrqCnt, 2) : 0,
            avgSinr = SinrCnt > 0 ? Math.Round(SinrSum / SinrCnt, 2) : 0,
            avgMos = MosCnt > 0 ? Math.Round(MosSum / MosCnt, 2) : 0,
            avgDl = DlCnt > 0 ? Math.Round(DlSum / DlCnt, 2) : 0,
            avgUl = UlCnt > 0 ? Math.Round(UlSum / UlCnt, 2) : 0,
            durationSeconds = ActiveDurationSeconds,
            durationHHMMSS = TimeSpan.FromSeconds(ActiveDurationSeconds).ToString(@"hh\:mm\:ss")
        };
    }
}
// apps string se base app ka naam
private static string? DetectAppName(string? apps)
{
    if (string.IsNullOrWhiteSpace(apps))
        return null;

    foreach (var app in BaseApps)
    {
        if (apps.IndexOf(app, StringComparison.OrdinalIgnoreCase) >= 0)
            return app;
    }

    return null;
}

// Generic: koi bhi type ho (string / float / double / decimal / int ...)
// use double? me convert karo
private static double? AsDouble(object? value)
{
    if (value == null)
        return null;

    switch (value)
    {
        case double d:
            return d;
        case float f:
            return f;
        case decimal m:
            return (double)m;
        case int i:
            return i;
        case long l:
            return l;
        case string s:
            if (double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var dv))
                return dv;
            return null;
        default:
            try
            {
                return Convert.ToDouble(value, CultureInfo.InvariantCulture);
            }
            catch
            {
                return null;
            }
    }
}


public class MapFilter1
{
    public string? session_ids { get; set; }
    public string? sessionIds { get; set; }
    public string? sessionId { get; set; }
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
    public int page { get; set; } = 1;
    public int limit { get; set; } = 20000;
    public string NetworkType { get; set; } = "ALL";
    public DateTime? StartDate { get; set; }
    public DateTime? EndDate { get; set; }
    public long? project_id { get; set; }
    public bool force_refresh { get; set; }
    public bool ForceRefresh { get; set; }
    public DateTime? cursor_timestamp { get; set; }
    public int? cursor_id { get; set; }
    public bool include_summary { get; set; } = true;

    internal MapFilter1 WithoutProject()
    {
        var copy = (MapFilter1)MemberwiseClone();
        copy.project_id = null;
        return copy;
    }

    public string? GetRawSessionIds()
    {
        return new[] { session_ids, sessionIds, GetExtensionString("session_Ids"), sessionId }
            .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
    }

    public List<long> GetSessionIds()
    {
        var raw = GetRawSessionIds();

        if (string.IsNullOrWhiteSpace(raw))
            return new List<long>();

        return raw
            .Split(new[] { ',', ';', '|' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => long.TryParse(s.Trim(), out long id) ? id : 0)
            .Where(id => id > 0)
            .Distinct()
            .ToList();
    }

    private string? GetExtensionString(string name)
    {
        if (ExtensionData == null || !ExtensionData.TryGetValue(name, out var value))
            return null;

        return value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : value.ToString();
    }
}
[HttpGet, Route("GetNetworkLog")]
public Task<JsonResult> GetNetworkLog([FromQuery] MapFilter1 filters)
    => GetNetworkLogCore(filters);

[HttpPost, Route("GetNetworkLog")]
public Task<JsonResult> GetNetworkLogPost([FromBody] MapFilter1 filters)
    => GetNetworkLogCore(filters);

[HttpPost, Route("SaveNetworkLogHotspot")]
[HttpPost, Route("SaveSessionHotspot")]
[HttpPost, Route("SaveHotspot")]
public async Task<IActionResult> UpdateNetworkLogHotspot([FromBody] UpdateNetworkLogHotspotRequest request)
{
    if (request == null || request.EffectiveProjectId <= 0)
        return BadRequest(new { Status = 0, Message = "ProjectId is required." });

    var projectId = request.EffectiveProjectId;
    var sessionId = request.EffectiveSessionId;
    var hotspotId = request.EffectiveHotspotId;
    string scope;
    try
    {
        scope = NormalizeHotspotScope(request.EffectiveScope, sessionId);
    }
    catch (InvalidOperationException ex)
    {
        return BadRequest(new { Status = 0, Message = ex.Message });
    }
    var isSessionScope = string.Equals(scope, "session", StringComparison.OrdinalIgnoreCase);

    var project = await ResourceAccess.Projects(db.tbl_project, User)
        .AsNoTracking()
        .Where(row => row.id == projectId)
        .Select(row => new { row.id, row.ref_session_id })
        .FirstOrDefaultAsync();

    if (project == null)
        return NotFound(new { Status = 0, Message = "Project not found or access denied." });

    var sessionIds = _networkLogData.ParseSessionIds(project.ref_session_id).ToList();
    if (isSessionScope)
    {
        if (sessionId <= 0)
            return BadRequest(new { Status = 0, Message = "SessionId is required when scope is session." });

        if (!sessionIds.Contains(sessionId))
            return NotFound(new { Status = 0, Message = "Session was not found in this project." });
    }
    else
    {
        sessionId = 0;
    }

    string? lineJson;
    try
    {
        lineJson = NormalizeHotspotLineJson(request);
    }
    catch (InvalidOperationException ex)
    {
        return BadRequest(new { Status = 0, Message = ex.Message });
    }

    var hotspot = TrimToNull(request.Hotspot, 1000);
    var symbol = TrimToNull(request.EffectiveSymbol, 100);

    var connString = db.Database.GetConnectionString() ?? throw new InvalidOperationException("Database connection is not configured.");
    await EnsureHotspotTableAsync(connString);

    await using var conn = new MySqlConnection(connString);
    await conn.OpenAsync(HttpContext.RequestAborted);

    await using var cmd = conn.CreateCommand();
    if (hotspotId > 0)
    {
        cmd.CommandText = @"
            UPDATE tbl_hotspots
            SET scope = @scope,
                session_id = @sessionId,
                hotspot = @hotspot,
                hotspot_symbol = @symbol,
                hotspot_line_json = @lineJson,
                updated_at = CURRENT_TIMESTAMP
            WHERE id = @hotspotId
              AND project_id = @projectId;";

        cmd.Parameters.AddWithValue("@hotspotId", hotspotId);
        cmd.Parameters.AddWithValue("@projectId", projectId);
        cmd.Parameters.AddWithValue("@scope", scope);
        cmd.Parameters.AddWithValue("@sessionId", isSessionScope ? (object)sessionId : DBNull.Value);
        cmd.Parameters.AddWithValue("@hotspot", (object?)hotspot ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@symbol", (object?)symbol ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@lineJson", (object?)lineJson ?? DBNull.Value);

        var rows = await cmd.ExecuteNonQueryAsync(HttpContext.RequestAborted);
        if (rows == 0)
            return NotFound(new { Status = 0, Message = "Hotspot not found in this project." });
    }
    else
    {
        cmd.CommandText = @"
            INSERT INTO tbl_hotspots
                (project_id, scope, session_id, hotspot, hotspot_symbol, hotspot_line_json, created_at, updated_at)
            VALUES
                (@projectId, @scope, @sessionId, @hotspot, @symbol, @lineJson, CURRENT_TIMESTAMP, CURRENT_TIMESTAMP);
            SELECT LAST_INSERT_ID();";

        cmd.Parameters.AddWithValue("@projectId", projectId);
        cmd.Parameters.AddWithValue("@scope", scope);
        cmd.Parameters.AddWithValue("@sessionId", isSessionScope ? (object)sessionId : DBNull.Value);
        cmd.Parameters.AddWithValue("@hotspot", (object?)hotspot ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@symbol", (object?)symbol ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@lineJson", (object?)lineJson ?? DBNull.Value);

        hotspotId = Convert.ToInt64(await cmd.ExecuteScalarAsync(HttpContext.RequestAborted), CultureInfo.InvariantCulture);
    }

    await InvalidateMapViewCachesAsync();

    return Ok(new
    {
        Status = 1,
        Message = "Hotspot saved successfully.",
        Data = new
        {
            id = hotspotId,
            projectId,
            scope,
            sessionId = isSessionScope ? sessionId : (long?)null,
            hotspot,
            hotspot_symbol = symbol,
            hotspot_line_json = lineJson
        }
    });
}

[HttpGet, Route("GetNetworkLogHotspots")]
[HttpGet, Route("GetSessionHotspots")]
[HttpGet, Route("GetHotspots")]
public async Task<IActionResult> GetNetworkLogHotspots(
    [FromQuery] int projectId,
    [FromQuery] long sessionId = 0,
    [FromQuery] string? scope = null)
{
    if (projectId <= 0)
        return BadRequest(new { Status = 0, Message = "ProjectId is required." });

    var project = await ResourceAccess.Projects(db.tbl_project, User)
        .AsNoTracking()
        .Where(row => row.id == projectId)
        .Select(row => new { row.id, row.ref_session_id })
        .FirstOrDefaultAsync();

    if (project == null)
        return NotFound(new { Status = 0, Message = "Project not found or access denied." });

    var connString = db.Database.GetConnectionString() ?? throw new InvalidOperationException("Database connection is not configured.");
    await EnsureHotspotTableAsync(connString);

    await using var conn = new MySqlConnection(connString);
    await conn.OpenAsync(HttpContext.RequestAborted);

    await using var cmd = conn.CreateCommand();
    string? normalizedScope;
    try
    {
        normalizedScope = NormalizeNullableHotspotScope(scope);
    }
    catch (InvalidOperationException ex)
    {
        return BadRequest(new { Status = 0, Message = ex.Message });
    }
    var filters = new List<string>();
    if (!string.IsNullOrEmpty(normalizedScope))
    {
        filters.Add("scope = @scope");
        cmd.Parameters.AddWithValue("@scope", normalizedScope);
    }

    if (sessionId > 0)
    {
        filters.Add(normalizedScope == "session"
            ? "session_id = @sessionId"
            : "(scope = 'project' OR session_id = @sessionId)");
        cmd.Parameters.AddWithValue("@sessionId", sessionId);
    }

    var extraFilter = filters.Count > 0 ? $"AND {string.Join(" AND ", filters)}" : "";
    cmd.CommandText = $@"
        SELECT id, project_id, scope, session_id, hotspot, hotspot_symbol, hotspot_line_json, updated_at
        FROM tbl_hotspots
        WHERE project_id = @projectId
          {extraFilter}
          AND (
              NULLIF(TRIM(COALESCE(hotspot, '')), '') IS NOT NULL
              OR NULLIF(TRIM(COALESCE(hotspot_symbol, '')), '') IS NOT NULL
              OR NULLIF(TRIM(COALESCE(hotspot_line_json, '')), '') IS NOT NULL
          )
        ORDER BY updated_at, id;";

    cmd.Parameters.AddWithValue("@projectId", projectId);

    var rows = new List<object>();
    await using var reader = await cmd.ExecuteReaderAsync(HttpContext.RequestAborted);
    while (await reader.ReadAsync(HttpContext.RequestAborted))
    {
        rows.Add(new
        {
            id = reader.IsDBNull(0) ? 0 : reader.GetInt32(0),
            project_id = reader.IsDBNull(1) ? 0 : reader.GetInt32(1),
            scope = reader.IsDBNull(2) ? "project" : reader.GetString(2),
            session_id = reader.IsDBNull(3) ? (long?)null : Convert.ToInt64(reader.GetValue(3), CultureInfo.InvariantCulture),
            hotspot = reader.IsDBNull(4) ? "" : reader.GetString(4),
            hotspot_symbol = reader.IsDBNull(5) ? "" : reader.GetString(5),
            hotspot_line_json = reader.IsDBNull(6) ? "" : reader.GetString(6),
            updated_at = reader.IsDBNull(7) ? (DateTime?)null : reader.GetDateTime(7)
        });
    }

    return Ok(new
    {
        Status = 1,
        Data = rows
    });
}

public sealed class UpdateNetworkLogHotspotRequest
{
    public int ProjectId { get; set; }
    [JsonPropertyName("project_id")]
    public int ProjectIdSnake { get; set; }
    public long NetworkLogId { get; set; }
    [JsonPropertyName("network_log_id")]
    public long NetworkLogIdSnake { get; set; }
    public long HotspotId { get; set; }
    [JsonPropertyName("hotspot_id")]
    public long HotspotIdSnake { get; set; }
    public long SessionId { get; set; }
    [JsonPropertyName("session_id")]
    public long SessionIdSnake { get; set; }
    public string? Scope { get; set; }
    public string? Hotspot { get; set; }
    public string? Symbol { get; set; }
    public string? HotspotSymbol { get; set; }
    [JsonPropertyName("hotspot_symbol")]
    public string? HotspotSymbolSnake { get; set; }
    public string? HotspotLineJson { get; set; }
    [JsonPropertyName("hotspot_line_json")]
    public string? HotspotLineJsonSnake { get; set; }
    public JsonElement Line { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public int EffectiveProjectId => ProjectId > 0 ? ProjectId : ProjectIdSnake;
    [System.Text.Json.Serialization.JsonIgnore]
    public long EffectiveNetworkLogId => NetworkLogId > 0 ? NetworkLogId : NetworkLogIdSnake;
    [System.Text.Json.Serialization.JsonIgnore]
    public long EffectiveHotspotId => HotspotId > 0 ? HotspotId : HotspotIdSnake;
    [System.Text.Json.Serialization.JsonIgnore]
    public long EffectiveSessionId => SessionId > 0 ? SessionId : SessionIdSnake;
    [System.Text.Json.Serialization.JsonIgnore]
    public string? EffectiveScope => Scope;
    [System.Text.Json.Serialization.JsonIgnore]
    public string? EffectiveSymbol => Symbol ?? HotspotSymbol ?? HotspotSymbolSnake;
    [System.Text.Json.Serialization.JsonIgnore]
    public string? EffectiveLineJson => HotspotLineJson ?? HotspotLineJsonSnake;
}

private static string? TrimToNull(string? value, int maxLength)
{
    if (string.IsNullOrWhiteSpace(value))
        return null;

    var trimmed = value.Trim();
    return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
}

private static string NormalizeHotspotScope(string? scope, long sessionId)
{
    if (string.IsNullOrWhiteSpace(scope))
        return sessionId > 0 ? "session" : "project";

    var normalized = scope.Trim().ToLowerInvariant();
    if (normalized is "project" or "session")
        return normalized;

    throw new InvalidOperationException("Hotspot scope must be project or session.");
}

private static string? NormalizeNullableHotspotScope(string? scope)
{
    if (string.IsNullOrWhiteSpace(scope))
        return null;

    var normalized = scope.Trim().ToLowerInvariant();
    if (normalized is "project" or "session")
        return normalized;

    throw new InvalidOperationException("Hotspot scope must be project or session.");
}

private static string? NormalizeHotspotLineJson(UpdateNetworkLogHotspotRequest request)
{
    const int MaxLineJsonLength = 100_000;
    var rawLineJson = request.EffectiveLineJson;
    if (!string.IsNullOrWhiteSpace(rawLineJson))
    {
        var trimmed = rawLineJson.Trim();
        if (trimmed.Length > MaxLineJsonLength)
            throw new InvalidOperationException("Hotspot line data is too large.");

        try
        {
            using var _ = JsonDocument.Parse(trimmed);
        }
        catch (System.Text.Json.JsonException)
        {
            throw new InvalidOperationException("Hotspot line data must be valid JSON.");
        }

        return trimmed;
    }

    if (request.Line.ValueKind == JsonValueKind.Undefined || request.Line.ValueKind == JsonValueKind.Null)
        return null;

    var lineJson = request.Line.GetRawText();
    if (lineJson.Length > MaxLineJsonLength)
        throw new InvalidOperationException("Hotspot line data is too large.");

    return lineJson;
}

private async Task<JsonResult> GetNetworkLogCore(MapFilter1 filters)
{
    var totalStopwatch = Stopwatch.StartNew();
    var validationWatch = Stopwatch.StartNew();
    var sessionIds = _networkLogData.ParseSessionIds(filters?.GetRawSessionIds())
        .ToList();

    if (sessionIds.Count > 0)
    {
        var validSessionIds = await FilterSessionIdsWithMappableLogsAsync(
            sessionIds
                .Where(id => id <= int.MaxValue)
                .Select(id => (int)id));
        sessionIds = validSessionIds.Select(id => (long)id).ToList();
    }
    Response.Headers["X-Session-Validation-Ms"] = validationWatch.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture);

    if (filters == null || sessionIds.Count == 0)
        return Json(new { message = "No valid session IDs provided", data = new List<object>() });

    try
    {
        var limit = Math.Min(Math.Max(filters.limit, 1), 50000);
        var page = filters.page <= 0 ? 1 : filters.page;
        var pageOffset = checked((page - 1) * limit);
        var forceRefresh = filters.force_refresh || filters.ForceRefresh;
        var cursorKey = filters.cursor_timestamp.HasValue && filters.cursor_id.HasValue && filters.cursor_id.Value > 0
            ? $":cursor:{filters.cursor_timestamp.Value.Ticks}:{filters.cursor_id.Value}"
            : "";
        var summaryKey = filters.include_summary ? ":summary:1" : ":summary:0";
        string connString = db.Database.GetConnectionString() ?? throw new InvalidOperationException("Database connection is not configured.");
        string? providerNormalized = null;
        Response.Headers["X-Cache"] = forceRefresh ? "BYPASS" : "MISS";

        var databaseScope = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(connString)));
        var selection = BuildNetworkLogCacheKey(sessionIds, providerNormalized, filters.NetworkType,
            filters.StartDate, filters.EndDate, filters.project_id);
        var snapshotKey = "networklog:snapshot:v1:" + Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes($"{databaseScope}:{selection}:{GetCurrentUserId()}:{limit}")));
        var useOffset = cursorKey.Length == 0;
        var cancellation = HttpContext.RequestAborted;
        if (useOffset && page > 1 && HttpContext.Session.GetString(snapshotKey) is string saved)
        {
            var snapshot = NetworkLogSnapshot.Find(saved);
            if (snapshot == null)
            {
                Response.StatusCode = StatusCodes.Status409Conflict;
                return Json(new { success = false, code = "snapshot_expired",
                    message = "The network log snapshot expired. Reload from page 1." });
            }
            var rows = await snapshot.ReadAsync(page, cancellation);
            Response.Headers["X-Data-Version"] = snapshot.Version;
            Response.Headers["X-Cache"] = "SNAPSHOT";
            var frozen = new NetworkLogFullResponse { data = rows, TotalCount = snapshot.Total,
                DataVersion = snapshot.Version, CachedAt = DateTime.UtcNow };
            return Json(ToNetworkLogResponseObject(frozen, snapshot.Total, "SNAPSHOT"));
        }

        // Network log pages include large JSON columns. Compress the database wire traffic.
        var readConnectionString = new MySqlConnectionStringBuilder(connString) { UseCompression = true };
        var readConnection = new MySqlConnection(readConnectionString.ConnectionString);
        var transferred = false;
        try
        {
            await readConnection.OpenAsync(HttpContext.RequestAborted);
            var readTransaction = await readConnection.BeginTransactionAsync(
                IsolationLevel.RepeatableRead, HttpContext.RequestAborted);
            var versionWatch = Stopwatch.StartNew();
            var pageFilters = filters;
            var (dataVersion, matchingRows) = await GetNetworkLogDataVersionAsync(
                connString,
                sessionIds,
                providerNormalized,
                pageFilters,
                readConnection,
                readTransaction
            );
            // Resolve the legacy empty-project fallback against the entire selection.
            // An exhausted page or cursor must never switch to a wider set of rows.
            if (matchingRows == 0 && filters.project_id is > 0)
            {
                pageFilters = filters.WithoutProject();
                (dataVersion, matchingRows) = await GetNetworkLogDataVersionAsync(
                    connString, sessionIds, providerNormalized, pageFilters, readConnection, readTransaction);
                dataVersion = "fallback-" + dataVersion;
            }
            Response.Headers["X-Data-Version-Ms"] = versionWatch.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture);

            string cacheKey = BuildNetworkLogCacheKey(
                sessionIds,
                providerNormalized,
                filters.NetworkType,
                filters.StartDate,
                filters.EndDate,
                filters.project_id,
                dataVersion
            );
            string pageCacheKey = $"{cacheKey}:db:{databaseScope}:page:{page}:limit:{limit}{cursorKey}{summaryKey}";
            var cacheWatch = Stopwatch.StartNew();
            // Derive the final page and total from the same repeatable-read snapshot.
            var pageLimit = cursorKey.Length == 0
                ? (int)Math.Clamp(matchingRows - pageOffset, 0L, limit)
                : limit;
            var total = checked((int)matchingRows);
            async Task<NetworkLogFullResponse> LoadPageAsync()
            {
                var result = await BuildNetworkLogPageCacheAsync(connString, sessionIds, providerNormalized,
                    pageFilters, pageLimit, pageOffset, dataVersion, readConnection, readTransaction);
                if (cursorKey.Length == 0 && result.data.Count != pageLimit)
                    throw new InvalidOperationException("Network log page does not match the database snapshot.");
                result.TotalCount = total;
                return result;
            }
            var cached = await NetworkLogPages.GetOrCreateAsync(pageCacheKey, _redis,
                LoadPageAsync, model => model.data.Count, forceRefresh || (useOffset && page == 1 && total > limit));
            if (cached.Hit && (cached.Value.DataVersion != dataVersion || cached.Value.TotalCount != total ||
                (cursorKey.Length == 0 && cached.Value.data.Count != pageLimit)))
            {
                cached = await NetworkLogPages.GetOrCreateAsync(pageCacheKey, _redis,
                    LoadPageAsync, model => model.data.Count, true);
            }
            if (useOffset && page == 1 && total > limit && (total - 1) / limit < 100)
            {
                // Return page one while the same repeatable-read transaction
                // produces the other pages in order. Each reader awaits only its page.
                var (sqlFilter, args) = await BuildSqlWhereAsync(sessionIds, providerNormalized, pageFilters);
                var snapshot = new NetworkLogSnapshot(total, dataVersion);
                try
                {
                    HttpContext.Session.SetString(snapshotKey, snapshot.Publish());
                    snapshot.Start((total - 1) / limit, async token =>
                    {
                        await using var ownedConnection = readConnection;
                        await using var ownedTransaction = readTransaction;
                        for (var start = limit; start < total; )
                        {
                            token.ThrowIfCancellationRequested();
                            var take = Math.Min(limit, total - start);
                            var rows = await ReadNetworkLogRowsAsync(ownedConnection, ownedTransaction,
                                pageFilters, take, start, sqlFilter, args, token);
                            if (rows.Count != take) throw new InvalidDataException("Incomplete network log snapshot.");
                            await snapshot.AppendAsync(rows, token);
                            start += take;
                            if (start == total) await ownedTransaction.CommitAsync(token);
                            snapshot.MarkReady();
                        }
                    });
                    transferred = true;
                }
                catch
                {
                    snapshot.Dispose();
                    throw;
                }
            }
            else
            {
                await readTransaction.CommitAsync(cancellation);
                if (useOffset && page == 1) HttpContext.Session.Remove(snapshotKey);
            }
            Response.Headers["X-Read-Isolation"] = "REPEATABLE-READ";
            var cacheState = forceRefresh ? "BYPASS" : cached.Hit ? "HIT" : "MISS";
            Response.Headers["X-Cache"] = cacheState;
            Response.Headers["X-Cache-Store"] = cached.Store;
            Response.Headers["X-Page-Load-Ms"] = cacheWatch.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture);
            if (cached.Hit)
            {
                Response.Headers["X-Cache-Lookup-Ms"] = cacheWatch.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture);
                Response.Headers["X-Cached-Version"] = cached.Value.DataVersion ?? "unknown";
            }

            totalStopwatch.Stop();
            Response.Headers["X-Total-Ms"] = totalStopwatch.ElapsedMilliseconds.ToString();
            Response.Headers["X-Data-Version"] = dataVersion;

            return Json(ToNetworkLogResponseObject(cached.Value, total, cacheState));
        }
        finally
        {
            if (!transferred) await readConnection.DisposeAsync();
        }
    }
    catch (Exception ex)
    {
        return Json(new { message = "Server Error", details = SafeException.Get(ex) });
    }
}

private async Task<NetworkLogFullResponse> BuildNetworkLogPageCacheAsync(
    string connString,
    List<long> sessionIds,
    string? provider,
    MapFilter1 filters,
    int limit,
    int pageOffset,
    string dataVersion,
    MySqlConnection readConnection,
    MySqlTransaction readTransaction)
{
    var includeSummary = filters.include_summary && filters.page <= 1;

    var (whereClause, parameters) = await BuildSqlWhereAsync(sessionIds, provider, filters);

    if (!includeSummary)
    {
        return new NetworkLogFullResponse
        {
            data = await GetMainDataOnlyRaw(readConnection, readTransaction, filters, limit, pageOffset, whereClause, parameters),
            app_summary = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase),
            io_summary = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase),
            tpt_volume = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase),
            TotalCount = 0,
            Sessions = new List<SessionCountDto>(),
            CachedAt = DateTime.UtcNow,
            DataVersion = dataVersion
        };
    }

    var summaryIdentity = System.Text.Json.JsonSerializer.Serialize(new
    {
        connString, whereClause, dataVersion,
        parameters = parameters.OrderBy(pair => pair.Key, StringComparer.Ordinal)
    });
    var summaryCacheKey = "networklog:v44:summary:" +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(summaryIdentity)));
    var cachedSummary = await NetworkLogSummaries.GetOrCreateAsync(summaryCacheKey, _redis, async () =>
    {
        // One connection/transaction is deliberate: concurrent connections can
        // observe different commits (or dirty rows during a failed import).
        var apps = await GetAppSummaryRaw(readConnection, readTransaction, whereClause, parameters);
        var stats = await GetCombinedStatsRaw(readConnection, readTransaction, whereClause, parameters);
        return new NetworkLogFullResponse
        {
            app_summary = apps,
            io_summary = stats.IoSummary,
            tpt_volume = stats.Volume,
            TotalCount = (int)stats.Sessions.Sum(x => x.Count),
            Sessions = stats.Sessions,
            CachedAt = DateTime.UtcNow,
            DataVersion = dataVersion
        };
    }, _ => 1, filters.force_refresh || filters.ForceRefresh);
    var summary = cachedSummary.Value;
    var data = await GetMainDataOnlyRaw(readConnection, readTransaction,
        filters, limit, pageOffset, whereClause, parameters);

    return new NetworkLogFullResponse
    {
        data = data,
        app_summary = summary.app_summary,
        io_summary = summary.io_summary,
        tpt_volume = summary.tpt_volume,
        TotalCount = summary.TotalCount,
        Sessions = summary.Sessions,
        CachedAt = DateTime.UtcNow,
        DataVersion = dataVersion
    };
}

private static object ToNetworkLogResponseObject(
    NetworkLogFullResponse cacheModel,
    int snapshotCount,
    string cacheState)
{
    var lastRow = cacheModel.data.LastOrDefault(row => row.timestamp.HasValue);

    return new
    {
        data = cacheModel.data,
        app_summary = cacheModel.app_summary,
        io_summary = cacheModel.io_summary,
        tpt_volume = cacheModel.tpt_volume,
        total_count = snapshotCount,
        snapshot_count = snapshotCount,
        session_count = cacheModel.Sessions.Count,
        sessions = cacheModel.Sessions,
        cachedAt = cacheModel.CachedAt,
        cache_state = cacheState,
        data_version = cacheModel.DataVersion,
        next_cursor_timestamp = lastRow?.timestamp,
        next_cursor_id = lastRow?.id
    };
}

// ---------------------------------------------------------
// 1Ã¯Â¸ÂÃ¢Æ’Â£ MAIN DATA (Full filtered fetch via EF Core)
// ---------------------------------------------------------
private async Task<List<NetworkLogCacheRow>> GetMainDataOnlyEF(
    List<long> sessionIds, string? provider, MapFilter1 filters)
{
    IQueryable<tbl_network_log> query = db.tbl_network_log.AsNoTracking()
        .Where(log => log.session_id.HasValue && sessionIds.Contains((long)log.session_id.Value));

    query = query.Where(log =>
        log.band == null ||
        log.band.Trim().ToUpper() != "UNKNOWN");

    query = query.Where(log =>
        log.primary_cell_info_1 != null &&
        log.primary_cell_info_1.Trim() != "");

    query = query.Where(log =>
        (log.m_alpha_short != null && log.m_alpha_short.Trim() != "") ||
        (log.m_alpha_long != null && log.m_alpha_long.Trim() != "") ||
        ((log.network ?? "").ToUpper().Contains("5G")));

    if (!string.IsNullOrEmpty(provider))
        query = query.Where(log =>
            ((log.m_alpha_short != null && log.m_alpha_short != "" ? log.m_alpha_short : log.m_alpha_long) ?? "")
                .ToLower()
                .Contains(provider));

    var wifiPredicate = (System.Linq.Expressions.Expression<Func<tbl_network_log, bool>>)(log =>
        log.primary_cell_info_1 != null &&
        (log.primary_cell_info_1.StartsWith("SSID:") || log.primary_cell_info_1.Contains("BSSID:")));
    var registeredCellPredicate = (System.Linq.Expressions.Expression<Func<tbl_network_log, bool>>)(log =>
        log.primary_cell_info_1 != null &&
        log.primary_cell_info_1.Contains("mRegistered=YES") &&
        log.rsrp >= -140 && log.rsrp <= -44 &&
        log.rsrq >= -34 && log.rsrq <= -3 &&
        log.sinr >= -20 && log.sinr <= 40 &&
        log.mos >= 1 && log.mos <= 5);
    var fiveGCellPredicate = (System.Linq.Expressions.Expression<Func<tbl_network_log, bool>>)(log =>
        (
            (log.network ?? "") + " " +
            (log.band ?? "") + " " +
            (log.primary_cell_info_1 ?? "") + " " +
            (log.all_neigbor_cell_info ?? "")
        ).ToUpper().Contains("5G") ||
        (
            (log.network ?? "") + " " +
            (log.band ?? "") + " " +
            (log.primary_cell_info_1 ?? "") + " " +
            (log.all_neigbor_cell_info ?? "")
        ).ToUpper().Contains("NRARFCN") ||
        (
            (log.network ?? "") + " " +
            (log.band ?? "") + " " +
            (log.primary_cell_info_1 ?? "") + " " +
            (log.all_neigbor_cell_info ?? "")
        ).ToUpper().Contains("MNR") ||
        (
            (log.network ?? "") + " " +
            (log.band ?? "") + " " +
            (log.primary_cell_info_1 ?? "") + " " +
            (log.all_neigbor_cell_info ?? "")
        ).ToUpper().Contains("NCI"));

    // network type (4G/5G/etc) filtering
    if (!string.IsNullOrWhiteSpace(filters.NetworkType) &&
        !filters.NetworkType.Equals("All", StringComparison.OrdinalIgnoreCase))
    {
        var nt = filters.NetworkType.Trim();
        if (nt.Equals("wifi", StringComparison.OrdinalIgnoreCase) ||
            nt.Equals("wi-fi", StringComparison.OrdinalIgnoreCase))
        {
            query = query.Where(wifiPredicate);
        }
        else
        {
            if (nt.Equals("5g", StringComparison.OrdinalIgnoreCase) ||
                nt.Equals("5g nsa", StringComparison.OrdinalIgnoreCase) ||
                nt.Equals("nr", StringComparison.OrdinalIgnoreCase))
            {
                query = query.Where(fiveGCellPredicate);
            }
            else
            {
                query = query
                    .Where(registeredCellPredicate)
                    .Where(log => log.network != null && EF.Functions.Like(log.network, $"%{nt}%"));
            }
        }
    }
    else
    {
        query = query.Where(log =>
            (
                log.primary_cell_info_1 != null &&
                log.primary_cell_info_1.Contains("mRegistered=YES") &&
                log.rsrp >= -140 && log.rsrp <= -44 &&
                log.rsrq >= -34 && log.rsrq <= -3 &&
                log.sinr >= -20 && log.sinr <= 40 &&
                log.mos >= 1 && log.mos <= 5
            ) ||
            (
                log.primary_cell_info_1 != null &&
                (log.primary_cell_info_1.StartsWith("SSID:") || log.primary_cell_info_1.Contains("BSSID:"))
            ) ||
            (
                (((log.network ?? "") + " " +
                  (log.band ?? "") + " " +
                  (log.primary_cell_info_1 ?? "") + " " +
                  (log.all_neigbor_cell_info ?? "")).ToUpper().Contains("5G")) ||
                (((log.network ?? "") + " " +
                  (log.band ?? "") + " " +
                  (log.primary_cell_info_1 ?? "") + " " +
                  (log.all_neigbor_cell_info ?? "")).ToUpper().Contains("NRARFCN")) ||
                (((log.network ?? "") + " " +
                  (log.band ?? "") + " " +
                  (log.primary_cell_info_1 ?? "") + " " +
                  (log.all_neigbor_cell_info ?? "")).ToUpper().Contains("MNR")) ||
                (((log.network ?? "") + " " +
                  (log.band ?? "") + " " +
                  (log.primary_cell_info_1 ?? "") + " " +
                  (log.all_neigbor_cell_info ?? "")).ToUpper().Contains("NCI"))
            ));
    }

    DateTime? from = filters.StartDate;
    DateTime? to = filters.EndDate?.AddDays(1);
    if (from.HasValue) query = query.Where(log => log.timestamp >= from.Value);
    if (to.HasValue) query = query.Where(log => log.timestamp < to.Value);

    var rows = await query.OrderBy(log => log.timestamp)
        .Select(log => new NetworkLogCacheRow
        {
            id = log.id,
            session_id = log.session_id ?? 0,
            timestamp = log.timestamp,
            lat = log.lat,
            lon = log.lon,
            battery = log.battery,
            Speed = log.Speed,
            level = log.level,
            apps = log.apps ?? "",
            num_cells = log.num_cells,
            network = log.network ?? "",
            m_alpha_short = log.m_alpha_short ?? "",
            m_alpha_long = log.m_alpha_long ?? "",
            pci = log.pci ?? "",
            rssi = log.rssi,
            rsrp = log.rsrp,
            rsrq = log.rsrq,
            sinr = log.sinr,
            mos = log.mos,
            jitter = log.jitter,
            latency = log.latency,
            tac = log.tac,
            packet_loss = log.packet_loss,
            dl_tpt = log.dl_tpt ?? "0",
            ul_tpt = log.ul_tpt ?? "0",
            band = log.band ?? "",
            image_path = log.image_path ?? "",
            hotspot = "",
            hotspot_symbol = "",
            hotspot_line_json = "",
            indoor_outdoor = log.indoor_outdoor ?? "",
            nodeb_id = log.nodeb_id ?? "",
            cell_id = log.cell_id ?? "",
            direction = log.direction ?? "",
            ta = log.ta,
            channel = log.channel ?? "",
            primary_cell_info_1 = log.primary_cell_info_1 ?? "",
            connection_type = log.primary_cell_info_1 != null &&
                (log.primary_cell_info_1.StartsWith("SSID:") || log.primary_cell_info_1.Contains("BSSID:"))
                    ? "wifi"
                    : "network"
        })
        .ToListAsync();

    Backfill5GNetworkLogFields(rows);
    NormalizeNetworkLogRows(rows);
    return rows;
}

private Task<List<NetworkLogCacheRow>> GetMainDataOnlyRaw(
    MySqlConnection conn,
    MySqlTransaction transaction,
    MapFilter1 filters,
    int limit,
    int offset,
    string baseWhereClause,
    IReadOnlyDictionary<string, object> baseParameters)
    => ReadNetworkLogRowsAsync(conn, transaction, filters, limit, offset, baseWhereClause, baseParameters, HttpContext.RequestAborted);

private static async Task<List<NetworkLogCacheRow>> ReadNetworkLogRowsAsync(
    MySqlConnection conn,
    MySqlTransaction transaction,
    MapFilter1 filters,
    int limit,
    int offset,
    string baseWhereClause,
    IReadOnlyDictionary<string, object> baseParameters, CancellationToken token)
{
    var whereClause = baseWhereClause;
    var parameters = new Dictionary<string, object>(baseParameters);
    string providerIndexHint;
    using (var indexCommand = new MySqlCommand(@"
        SELECT EXISTS (
            SELECT 1 FROM information_schema.statistics
            WHERE table_schema = DATABASE() AND table_name = 'tbl_network_log'
              AND index_name = 'idx_networklog_session_lat_lon'
        )", conn, transaction))
    {
        providerIndexHint = Convert.ToInt32(await indexCommand.ExecuteScalarAsync(token), CultureInfo.InvariantCulture) == 1
            ? "FORCE INDEX (idx_networklog_session_lat_lon)" : "";
    }
    const string cleanedShortTemplate = "NULLIF(TRIM(BOTH CHAR(39) FROM TRIM(BOTH '\"\"' FROM TRIM({0}.m_alpha_short))), '')";
    const string cleanedLongTemplate = "NULLIF(TRIM(BOTH CHAR(39) FROM TRIM(BOTH '\"\"' FROM TRIM({0}.m_alpha_long))), '')";
    const string techKeyTemplate = @"
                CASE
                    WHEN UPPER(TRIM(COALESCE({0}.network, ''))) LIKE '%5G%' THEN '5G'
                    WHEN UPPER(TRIM(COALESCE({0}.network, ''))) = '4G(LTE-ANCHOR NSA)' THEN '4G(LTE-ANCHOR NSA)'
                    WHEN UPPER(TRIM(COALESCE({0}.network, ''))) LIKE '%4G%' THEN '4G'
                    WHEN UPPER(TRIM(COALESCE({0}.network, ''))) LIKE '%3G%' THEN '3G'
                    WHEN UPPER(TRIM(COALESCE({0}.network, ''))) LIKE '%2G%' THEN '2G'
                    ELSE UPPER(TRIM(COALESCE({0}.network, '')))
                END";
    var bpShort = string.Format(CultureInfo.InvariantCulture, cleanedShortTemplate, "bp");
    var bpLong = string.Format(CultureInfo.InvariantCulture, cleanedLongTemplate, "bp");
    var srcShort = string.Format(CultureInfo.InvariantCulture, cleanedShortTemplate, "src");
    var srcLong = string.Format(CultureInfo.InvariantCulture, cleanedLongTemplate, "src");
    var bpTechKey = string.Format(CultureInfo.InvariantCulture, techKeyTemplate, "bp");
    var srcTechKey = string.Format(CultureInfo.InvariantCulture, techKeyTemplate, "src");
    var providerNameSql = $@"COALESCE(
                {bpShort},
                {bpLong},
                (
                    SELECT {srcShort}
                    FROM tbl_network_log src {providerIndexHint}
                    WHERE src.session_id = bp.session_id
                      AND src.id < bp.id
                      AND src.lat <=> bp.lat
                      AND src.lon <=> bp.lon
                      AND ({srcTechKey} = {bpTechKey} OR {bpTechKey} = '5G')
                      AND {srcShort} IS NOT NULL
                    ORDER BY src.id DESC
                    LIMIT 1
                ),
                (
                    SELECT {srcShort}
                    FROM tbl_network_log src {providerIndexHint}
                    WHERE src.session_id = bp.session_id
                      AND src.id > bp.id
                      AND src.lat <=> bp.lat
                      AND src.lon <=> bp.lon
                      AND ({srcTechKey} = {bpTechKey} OR {bpTechKey} = '5G')
                      AND {srcShort} IS NOT NULL
                    ORDER BY src.id ASC
                    LIMIT 1
                ),
                (
                    SELECT {srcLong}
                    FROM tbl_network_log src {providerIndexHint}
                    WHERE src.session_id = bp.session_id
                      AND src.id < bp.id
                      AND src.lat <=> bp.lat
                      AND src.lon <=> bp.lon
                      AND ({srcTechKey} = {bpTechKey} OR {bpTechKey} = '5G')
                      AND {srcLong} IS NOT NULL
                    ORDER BY src.id DESC
                    LIMIT 1
                ),
                (
                    SELECT {srcLong}
                    FROM tbl_network_log src {providerIndexHint}
                    WHERE src.session_id = bp.session_id
                      AND src.id > bp.id
                      AND src.lat <=> bp.lat
                      AND src.lon <=> bp.lon
                      AND ({srcTechKey} = {bpTechKey} OR {bpTechKey} = '5G')
                      AND {srcLong} IS NOT NULL
                    ORDER BY src.id ASC
                    LIMIT 1
                )
            )";
    var dataWhereClause = whereClause;
    if (filters.cursor_timestamp.HasValue && filters.cursor_id.HasValue && filters.cursor_id.Value > 0)
    {
        dataWhereClause += " AND (timestamp > @cursorTimestamp OR (timestamp = @cursorTimestamp AND id > @cursorId))";
        parameters["@cursorTimestamp"] = filters.cursor_timestamp.Value;
        parameters["@cursorId"] = filters.cursor_id.Value;
        offset = 0;
    }

    string sql = $@"
        WITH base_page AS (
            SELECT id, timestamp
            FROM tbl_network_log
            WHERE {dataWhereClause}
            ORDER BY timestamp, id
            LIMIT @limit OFFSET @offset
        )
        SELECT
            bp.id, bp.session_id, bp.timestamp, bp.lat, bp.lon, bp.battery, bp.Speed, bp.level, bp.apps, bp.num_cells,
            bp.network,
            {providerNameSql} AS provider_name,
            bp.pci, bp.rssi, bp.rsrp, bp.rsrq, bp.sinr, bp.mos, bp.jitter, bp.latency, bp.tac,
            bp.packet_loss, bp.dl_tpt, bp.ul_tpt,
            bp.band,
            bp.image_path, '' AS hotspot, '' AS hotspot_symbol, '' AS hotspot_line_json,
            bp.indoor_outdoor, bp.nodeb_id, bp.cell_id,
            CASE
                WHEN bp.primary_cell_info_1 LIKE 'SSID:%'
                  OR bp.primary_cell_info_1 LIKE '%BSSID:%'
                  OR EXISTS (
                      SELECT 1
                      FROM tbl_session s
                      WHERE s.id = bp.session_id
                        AND LOWER(COALESCE(s.type, '')) = 'wifi'
                  )
                THEN 'wifi'
                ELSE 'network'
            END AS connection_type,
            bp.primary_cell_info_1, bp.earfcn, bp.extra_json, bp.direction, bp.ta, bp.channel
        FROM base_page selected
        JOIN tbl_network_log bp ON bp.id = selected.id
        ORDER BY selected.timestamp, selected.id;";

    var rows = new List<NetworkLogCacheRow>();
    using var cmd = new MySqlCommand(sql, conn, transaction);
    cmd.CommandTimeout = 180;
    foreach (var p in parameters) cmd.Parameters.AddWithValue(p.Key, p.Value);
    cmd.Parameters.AddWithValue("@limit", limit);
    cmd.Parameters.AddWithValue("@offset", offset);

    using var rd = await cmd.ExecuteReaderAsync(token);
    while (await rd.ReadAsync(token))
    {
        rows.Add(new NetworkLogCacheRow
        {
            id = rd.IsDBNull(0) ? 0 : rd.GetInt32(0),
            session_id = rd.IsDBNull(1) ? 0 : Convert.ToInt32(rd.GetInt64(1)),
            timestamp = rd.IsDBNull(2) ? (DateTime?)null : rd.GetDateTime(2),
            lat = rd.IsDBNull(3) ? (float?)null : rd.GetFloat(3),
            lon = rd.IsDBNull(4) ? (float?)null : rd.GetFloat(4),
            battery = rd.IsDBNull(5) ? (int?)null : rd.GetInt32(5),
            Speed = rd.IsDBNull(6) ? (float?)null : rd.GetFloat(6),
            level = rd.IsDBNull(7) ? (int?)null : rd.GetInt32(7),
            apps = rd.IsDBNull(8) ? "" : rd.GetString(8),
            num_cells = rd.IsDBNull(9) ? (int?)null : rd.GetInt32(9),
            network = rd.IsDBNull(10) ? "" : rd.GetString(10),
            m_alpha_long = rd.IsDBNull(11) ? "" : CleanProviderDisplayName(rd.GetString(11)),
            pci = rd.IsDBNull(12) ? "" : rd.GetString(12),
            rssi = rd.IsDBNull(13) ? (float?)null : rd.GetFloat(13),
            rsrp = rd.IsDBNull(14) ? (float?)null : rd.GetFloat(14),
            rsrq = rd.IsDBNull(15) ? (float?)null : rd.GetFloat(15),
            sinr = rd.IsDBNull(16) ? (float?)null : rd.GetFloat(16),
            mos = rd.IsDBNull(17) ? (float?)null : rd.GetFloat(17),
            jitter = rd.IsDBNull(18) ? (float?)null : rd.GetFloat(18),
            latency = rd.IsDBNull(19) ? (float?)null : rd.GetFloat(19),
            tac = rd.IsDBNull(20) ? "" : Convert.ToString(rd.GetValue(20), CultureInfo.InvariantCulture) ?? "",
            packet_loss = rd.IsDBNull(21) ? (float?)null : rd.GetFloat(21),
            dl_tpt = rd.IsDBNull(22) ? "0" : Convert.ToString(rd.GetValue(22), CultureInfo.InvariantCulture) ?? "0",
            ul_tpt = rd.IsDBNull(23) ? "0" : Convert.ToString(rd.GetValue(23), CultureInfo.InvariantCulture) ?? "0",
            band = rd.IsDBNull(24) ? "" : rd.GetString(24),
            image_path = rd.IsDBNull(25) ? "" : rd.GetString(25),
            hotspot = rd.IsDBNull(26) ? "" : rd.GetString(26),
            hotspot_symbol = rd.IsDBNull(27) ? "" : rd.GetString(27),
            hotspot_line_json = rd.IsDBNull(28) ? "" : rd.GetString(28),
            indoor_outdoor = rd.IsDBNull(29) ? "" : rd.GetString(29),
            nodeb_id = rd.IsDBNull(30) ? "" : rd.GetString(30),
            cell_id = rd.IsDBNull(31) ? "" : rd.GetString(31),
            connection_type = rd.IsDBNull(32) ? "network" : rd.GetString(32),
            primary_cell_info_1 = rd.IsDBNull(33) ? "" : rd.GetString(33),
            earfcn = rd.IsDBNull(34) ? "" : Convert.ToString(rd.GetValue(34), CultureInfo.InvariantCulture) ?? "",
            extra_json = rd.IsDBNull(35) ? "" : rd.GetString(35),
            direction = rd.IsDBNull(36) ? "" : rd.GetString(36),
            ta = rd.IsDBNull(37) ? "" : Convert.ToString(rd.GetValue(37), CultureInfo.InvariantCulture) ?? "",
            channel = rd.IsDBNull(38) ? "" : rd.GetString(38)
        });
    }

    Backfill5GNetworkLogFields(rows);
    NormalizeNetworkLogRows(rows);
    return rows;
}
// ---------------------------------------------------------
//  APP SUMMARY (Updated with Operator Name)
// ---------------------------------------------------------
// ---------------------------------------------------------
//  APP SUMMARY (Fixed: Shows Multiple Operators)
// ---------------------------------------------------------
private async Task<Dictionary<string, object>> GetAppSummaryRaw(
    MySqlConnection conn,
    MySqlTransaction transaction,
    string whereClause,
    IReadOnlyDictionary<string, object> baseParameters)
{
    var parameters = new Dictionary<string, object>(baseParameters);

    // List of apps to track
    var baseApps = new[] { "Whatsapp", "Instagram", "YT", "Google Chrome", "Google Search", "FB", "Gmail", "Outlook", "Spotify", "Blinkit", "Jio Hotstar","Netflix", "Amazon Prime ", };
    
    var caseBuilder = new StringBuilder();
    foreach (var app in baseApps)
    {
        string pName = $"@app_{Math.Abs(app.GetHashCode())}";
        // Case-insensitive matching
        caseBuilder.Append($" WHEN LOWER(apps) LIKE {pName} THEN '{app}' ");
        if (!parameters.ContainsKey(pName)) parameters.Add(pName, $"%{app.ToLower()}%");
    }

    // Ã¢Å¡Â¡ UPDATED QUERY: Uses GROUP_CONCAT to show ALL operators
    string sql = $@"
        SELECT 
            -- 0. App Name
            CASE {caseBuilder} ELSE 'Other' END as DetectedApp,
            
            -- 1. Count
            COUNT(*) as sample_count,
            
            -- 2-8. Averages
            AVG(rsrp), AVG(rsrq), AVG(sinr), AVG(mos), AVG(jitter), AVG(latency), AVG(packet_loss),
            
            -- 9-10. Throughput (Ignoring 0s)
            AVG(NULLIF(dl_tpt + 0, 0)), 
            AVG(NULLIF(ul_tpt + 0, 0)),
            
            -- 11-12. Time
            MAX(timestamp), MIN(timestamp),
            
            -- 13. OPERATOR LIST (The Fix)
            -- This combines all distinct operators into one string like 'Jio, Airtel'
            GROUP_CONCAT(
                DISTINCT NULLIF(COALESCE(NULLIF(TRIM(m_alpha_short), ''), m_alpha_long), '')
                ORDER BY COALESCE(NULLIF(TRIM(m_alpha_short), ''), m_alpha_long)
                SEPARATOR ', '
            )

        FROM tbl_network_log
        WHERE {whereClause} 
          AND apps IS NOT NULL 
          AND apps != '' 
          AND apps != '0'
        GROUP BY DetectedApp
        HAVING DetectedApp != 'Other'";

    var result = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
    
    using var cmd = new MySqlCommand(sql, conn, transaction);
    cmd.CommandTimeout = 180;
    foreach(var p in parameters) cmd.Parameters.AddWithValue(p.Key, p.Value);

    using var rd = await cmd.ExecuteReaderAsync();
    while (await rd.ReadAsync())
    {
        string appName = rd.GetString(0); // Index 0: DetectedApp
        
        // Calculate Duration
        DateTime maxTs = rd.GetDateTime(11);
        DateTime minTs = rd.GetDateTime(12);
        TimeSpan span = maxTs - minTs;
        int duration = (int)span.TotalSeconds;
        if (duration == 0 && rd.GetInt32(1) > 0) duration = 1; 

        // Read the Multi-Operator String (Index 13)
        string opNames = rd.IsDBNull(13) ? "Unknown" : rd.GetString(13);

        result[appName] = new 
        { 
            appName,
            operatorName = opNames, // Now returns "Jio, Airtel" etc.
            sampleCount = rd.GetInt32(1),
            avgRsrp = Math.Round(rd.IsDBNull(2) ? 0 : rd.GetDouble(2), 2),
            avgRsrq = Math.Round(rd.IsDBNull(3) ? 0 : rd.GetDouble(3), 2),
            avgSinr = Math.Round(rd.IsDBNull(4) ? 0 : rd.GetDouble(4), 2),
            avgMos = Math.Round(rd.IsDBNull(5) ? 0 : rd.GetDouble(5), 2),
            avgJitter = Math.Round(rd.IsDBNull(6) ? 0 : rd.GetDouble(6), 2),
            avgLatency = Math.Round(rd.IsDBNull(7) ? 0 : rd.GetDouble(7), 2),
            avgPacketLoss = Math.Round(rd.IsDBNull(8) ? 0 : rd.GetDouble(8), 2),
            avgDlTptMbps = Math.Round(rd.IsDBNull(9) ? 0 : rd.GetDouble(9), 2),
            avgUlTptMbps = Math.Round(rd.IsDBNull(10) ? 0 : rd.GetDouble(10), 2),
            firstUsedAt = minTs,
            lastUsedAt = maxTs,
            durationSeconds = duration,
            durationHHMMSS = span.ToString(@"hh\:mm\:ss")
        };
    }
    return result;
}
//---------------------------------------------------
// 3Ã¯Â¸ÂÃ¢Æ’Â£ COMBINED STATS (Volume + IO + Sessions in ONE Query)
// ---------------------------------------------------------
private async Task<CombinedStatsDto> GetCombinedStatsRaw(
    MySqlConnection conn,
    MySqlTransaction transaction,
    string whereClause,
    IReadOnlyDictionary<string, object> baseParameters)
{
    var parameters = new Dictionary<string, object>(baseParameters);

    // Aggregate once at the session/environment grain, then combine the groups.
    string sql = $@"
        SELECT session_id, indoor_outdoor, COUNT(*),
            COUNT(CASE WHEN dl_tpt IS NOT NULL AND dl_tpt != '' THEN 1 END),
            COUNT(CASE WHEN ul_tpt IS NOT NULL AND ul_tpt != '' THEN 1 END),
            MIN(total_rx_kb + 0), MAX(total_rx_kb + 0),
            MIN(total_tx_kb + 0), MAX(total_tx_kb + 0)
        FROM tbl_network_log
        WHERE {whereClause}
        GROUP BY session_id, indoor_outdoor;";

    var stats = new CombinedStatsDto();
    
    using var cmd = new MySqlCommand(sql, conn, transaction);
    cmd.CommandTimeout = 180;
    foreach(var p in parameters) cmd.Parameters.AddWithValue(p.Key, p.Value);

    using var rd = await cmd.ExecuteReaderAsync();

    var sessionCounts = new Dictionary<long, int>();
    var environments = new Dictionary<string, (int Input, int Output)>(StringComparer.OrdinalIgnoreCase);
    double? rxMin = null, rxMax = null, txMin = null, txMax = null;
    while (await rd.ReadAsync())
    {
        var sessionId = rd.GetInt64(0);
        var environment = rd.IsDBNull(1) ? "Unknown" : rd.GetString(1);
        sessionCounts[sessionId] = sessionCounts.GetValueOrDefault(sessionId) + rd.GetInt32(2);
        var counts = environments.GetValueOrDefault(environment);
        environments[environment] = (counts.Input + rd.GetInt32(3), counts.Output + rd.GetInt32(4));

        if (!rd.IsDBNull(5)) rxMin = Math.Min(rxMin ?? double.PositiveInfinity, rd.GetDouble(5));
        if (!rd.IsDBNull(6)) rxMax = Math.Max(rxMax ?? double.NegativeInfinity, rd.GetDouble(6));
        if (!rd.IsDBNull(7)) txMin = Math.Min(txMin ?? double.PositiveInfinity, rd.GetDouble(7));
        if (!rd.IsDBNull(8)) txMax = Math.Max(txMax ?? double.NegativeInfinity, rd.GetDouble(8));
    }

    stats.Volume = new { dl_kb = rxMax - rxMin ?? 0, ul_kb = txMax - txMin ?? 0 };
    foreach (var entry in environments)
        stats.IoSummary[entry.Key] = new { inputCount = entry.Value.Input, outputCount = entry.Value.Output };
    foreach (var entry in sessionCounts.OrderBy(entry => entry.Key))
        stats.Sessions.Add(new SessionCountDto { SessionId = entry.Key, Count = entry.Value });

    return stats;
}

// ---------------------------------------------------------
// HELPERS
// ---------------------------------------------------------
private async Task<string?> ResolveProjectFilterWktAsync(long? projectId)
{
    if (!projectId.HasValue || projectId.Value <= 0)
        return null;

    var requestCacheKey = $"mapview:project-filter-wkt:{projectId.Value}";
    if (HttpContext?.Items.TryGetValue(requestCacheKey, out var cachedValue) == true)
    {
        var cachedText = cachedValue as string;
        return string.IsNullOrWhiteSpace(cachedText) ? null : cachedText;
    }

    string connString = db.Database.GetConnectionString() ?? throw new InvalidOperationException("Database connection is not configured.");
    using var conn = new MySqlConnection(connString);
    await conn.OpenAsync();

    using var cmd = conn.CreateCommand();
    cmd.CommandText = @"
        SELECT polygon_wkt
        FROM (
            SELECT
                ST_AsText(p.polygon) AS polygon_wkt,
                1 AS prio,
                0 AS row_order
            FROM tbl_project p
            WHERE p.id = @pid

            UNION ALL

            SELECT
                ST_AsText(mr.region) AS polygon_wkt,
                2 AS prio,
                mr.id AS row_order
            FROM map_regions mr
            WHERE mr.tbl_project_id = @pid
        ) src
        WHERE polygon_wkt IS NOT NULL AND polygon_wkt <> ''
        ORDER BY prio ASC, row_order DESC
        LIMIT 1;";
    cmd.Parameters.AddWithValue("@pid", projectId.Value);

    var result = await cmd.ExecuteScalarAsync();
    var wkt = result == null || result == DBNull.Value
        ? null
        : Convert.ToString(result, CultureInfo.InvariantCulture);

    var normalizedWkt = string.IsNullOrWhiteSpace(wkt) ? null : wkt.Trim();
    if (HttpContext != null)
        HttpContext.Items[requestCacheKey] = normalizedWkt ?? string.Empty;

    return normalizedWkt;
}

private async Task<(string Clause, Dictionary<string, object> Params)> BuildSqlWhereAsync(
    List<long> ids, string? provider, MapFilter1 filters)
{
    var (clause, p) = BuildSqlWhere(ids, provider, filters);

    var projectPolygonWkt = await ResolveProjectFilterWktAsync(filters?.project_id);
    if (!string.IsNullOrWhiteSpace(projectPolygonWkt))
    {
        clause += " AND lat IS NOT NULL AND lon IS NOT NULL";
        clause += " AND ST_Contains(ST_GeomFromText(@projectPolygonWkt, 4326), ST_SRID(POINT(lon, lat), 4326))";
        p["@projectPolygonWkt"] = projectPolygonWkt;
    }

    return (clause, p);
}

private (string Clause, Dictionary<string, object> Params) BuildSqlWhere(
    List<long> ids, string? provider, MapFilter1 filters)
{
    return _networkLogData.BuildNetworkLogSqlWhere(
        ids,
        provider,
        filters?.NetworkType,
        filters?.StartDate,
        filters?.EndDate);
}

// Data Transfer Objects
public class CombinedStatsDto
{
    public object Volume { get; set; } = new { dl_kb = 0.0, ul_kb = 0.0 };
    public Dictionary<string, object> IoSummary { get; set; } = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
    public List<SessionCountDto> Sessions { get; set; } = new List<SessionCountDto>();
}

public class SessionCountDto
{
    public long SessionId { get; set; }
    public int Count { get; set; }
}

private async Task EnsureSessionHotspotTableAsync(string connString)
{
    if (SessionHotspotTableEnsured || string.IsNullOrWhiteSpace(connString))
        return;

    try
    {
        await using var conn = new MySqlConnection(connString);
        await conn.OpenAsync(HttpContext.RequestAborted);

        await using (var createCmd = conn.CreateCommand())
        {
            createCmd.CommandText = @"
                CREATE TABLE IF NOT EXISTS tbl_session_hotspots (
                    id INT NOT NULL AUTO_INCREMENT,
                    project_id INT NOT NULL,
                    session_id BIGINT NOT NULL,
                    hotspot LONGTEXT NULL,
                    hotspot_symbol VARCHAR(100) NULL,
                    hotspot_line_json LONGTEXT NULL,
                    created_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP,
                    updated_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP ON UPDATE CURRENT_TIMESTAMP,
                    PRIMARY KEY (id),
                    UNIQUE KEY ux_session_hotspots_project_session (project_id, session_id),
                    KEY ix_session_hotspots_session (session_id)
                );";
            await createCmd.ExecuteNonQueryAsync(HttpContext.RequestAborted);
        }

        SessionHotspotTableEnsured = true;
    }
    catch (Exception ex)
    {
        Console.WriteLine($" Session hotspot table ensure skipped: {SafeException.Get(ex)}");
    }
}

private async Task EnsureHotspotTableAsync(string connString)
{
    if (HotspotTableEnsured || string.IsNullOrWhiteSpace(connString))
        return;

    try
    {
        await using var conn = new MySqlConnection(connString);
        await conn.OpenAsync(HttpContext.RequestAborted);

        await using (var createCmd = conn.CreateCommand())
        {
            createCmd.CommandText = @"
                CREATE TABLE IF NOT EXISTS tbl_hotspots (
                    id INT NOT NULL AUTO_INCREMENT,
                    project_id INT NOT NULL,
                    scope VARCHAR(20) NOT NULL DEFAULT 'project',
                    session_id BIGINT NULL,
                    hotspot LONGTEXT NULL,
                    hotspot_symbol VARCHAR(100) NULL,
                    hotspot_line_json LONGTEXT NULL,
                    legacy_session_hotspot_id INT NULL,
                    created_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP,
                    updated_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP ON UPDATE CURRENT_TIMESTAMP,
                    PRIMARY KEY (id),
                    KEY ix_hotspots_project_scope (project_id, scope),
                    KEY ix_hotspots_project_session (project_id, session_id),
                    UNIQUE KEY ux_hotspots_legacy_session (legacy_session_hotspot_id)
                );";
            await createCmd.ExecuteNonQueryAsync(HttpContext.RequestAborted);
        }

        var hasLegacySessionTable = false;
        await using (var checkCmd = conn.CreateCommand())
        {
            checkCmd.CommandText = @"
                SELECT COUNT(*)
                FROM information_schema.tables
                WHERE table_schema = DATABASE()
                  AND table_name = 'tbl_session_hotspots';";
            hasLegacySessionTable = Convert.ToInt32(await checkCmd.ExecuteScalarAsync(HttpContext.RequestAborted), CultureInfo.InvariantCulture) > 0;
        }

        if (hasLegacySessionTable)
        {
            await using var migrateCmd = conn.CreateCommand();
            migrateCmd.CommandText = @"
                INSERT IGNORE INTO tbl_hotspots
                    (project_id, scope, session_id, hotspot, hotspot_symbol, hotspot_line_json,
                     legacy_session_hotspot_id, created_at, updated_at)
                SELECT project_id, 'session', session_id, hotspot, hotspot_symbol, hotspot_line_json,
                       id, created_at, updated_at
                FROM tbl_session_hotspots;";
            await migrateCmd.ExecuteNonQueryAsync(HttpContext.RequestAborted);
        }

        HotspotTableEnsured = true;
    }
    catch (Exception ex)
    {
        Console.WriteLine($" Hotspot table ensure skipped: {SafeException.Get(ex)}");
    }
}

private async Task<(string Version, long Count)> GetNetworkLogDataVersionAsync(
    string connString,
    List<long> sessionIds,
    string? provider,
    MapFilter1 filters,
    MySqlConnection conn,
    MySqlTransaction transaction)
{
    if (sessionIds == null || sessionIds.Count == 0 || string.IsNullOrWhiteSpace(connString))
        return ("empty", 0);

    var (whereClause, parameters) = await BuildSqlWhereAsync(sessionIds, provider, filters);

    async Task<(string Version, long Count)> ReadVersionAsync(bool includeUpdatedAt)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = includeUpdatedAt
            ? $@"
                SELECT
                    COUNT(*) AS row_count,
                    COALESCE(MAX(id), 0) AS max_id,
                    COALESCE(UNIX_TIMESTAMP(MAX(updated_at)), 0) AS max_updated_at,
                    COALESCE(UNIX_TIMESTAMP(MAX(timestamp)), 0) AS max_timestamp
                FROM tbl_network_log
                WHERE {whereClause};"
            : $@"
                SELECT
                    COUNT(*) AS row_count,
                    COALESCE(MAX(id), 0) AS max_id,
                    0 AS max_updated_at,
                    COALESCE(UNIX_TIMESTAMP(MAX(timestamp)), 0) AS max_timestamp
                FROM tbl_network_log
                WHERE {whereClause};";

        foreach (var parameter in parameters)
            AddParameter(cmd, parameter.Key, parameter.Value);

        using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
            return ("0-0-0-0", 0);

        var count = Convert.ToInt64(reader["row_count"], CultureInfo.InvariantCulture);
        var maxId = Convert.ToInt64(reader["max_id"], CultureInfo.InvariantCulture);
        var maxUpdatedAt = Convert.ToInt64(reader["max_updated_at"], CultureInfo.InvariantCulture);
        var maxTimestamp = Convert.ToInt64(reader["max_timestamp"], CultureInfo.InvariantCulture);
        return ($"{count}-{maxId}-{maxUpdatedAt}-{maxTimestamp}", count);
    }

    try
    {
        return await ReadVersionAsync(includeUpdatedAt: true);
    }
    catch (Exception ex)
    {
        Console.WriteLine($" Network log version fallback: {SafeException.Get(ex)}");
        return await ReadVersionAsync(includeUpdatedAt: false);
    }
}

private string BuildNetworkLogCacheKey(
    List<long> sessionIds, 
    string? provider,
    string networkType,
    DateTime? from, 
    DateTime? to,
    long? projectId = null,
    string dataVersion = "noversion")
{
    var sortedSessionIds = _networkLogData.BuildSessionIdsCachePart(sessionIds);
    string providerKey = provider ?? "all";
    string networkTypeKey = NormalizeCacheKeyPart(string.IsNullOrWhiteSpace(networkType) ? "all" : networkType);
    string fromKey = from?.Ticks.ToString(CultureInfo.InvariantCulture) ?? "null";
    string toKey = to?.Ticks.ToString(CultureInfo.InvariantCulture) ?? "null";
    string projectKey = projectId.HasValue && projectId.Value > 0
        ? projectId.Value.ToString(CultureInfo.InvariantCulture)
        : "no_project";
    string versionKey = NormalizeCacheKeyPart(dataVersion);

    return $"networklog:v46:{GetProjectListCacheScope()}:{sortedSessionIds}:{providerKey}:{networkTypeKey}:{fromKey}:{toKey}:{projectKey}:{versionKey}";
}

private static string CleanProviderDisplayName(string value)
{
    return string.IsNullOrWhiteSpace(value)
        ? ""
        : value.Trim().Trim('"', '\'');
}

private static readonly Regex NetworkLogPrimaryCellBandRegex = new Regex(
    @"\bmBands?\s*=\s*\[?\s*(?:n|N)?(\d{1,3})",
    RegexOptions.IgnoreCase | RegexOptions.Compiled);

private static void NormalizeNetworkLogRows(List<NetworkLogCacheRow> rows)
{
    foreach (var row in rows)
    {
        ApplyNetworkLogDownloadSize(row);
        ApplyNetworkLogExtraJsonFallbacks(row);
        ApplyNetworkLogBsic(row);
        row.ta = NormalizeTimingAdvance(row.ta, row.tac, row.primary_cell_info_1);
        row.m_alpha_long = CleanProviderDisplayName(ResolvePreferredProviderName(row));
        row.provider = NormalizeNetworkLogProvider(row);
        row.band = NormalizeNetworkLogBand(row.band);
        row.technology = NormalizeNetworkLogTechnology(row.network, row.band);
        row.networkType = row.technology;
        row.is_wifi = string.Equals(row.connection_type, "wifi", StringComparison.OrdinalIgnoreCase);
        row.log_type = row.is_wifi ? "wifi" : "network";
        if (row.is_wifi) WifiScanInfoParser.Apply(row, row.primary_cell_info_1);
    }
}

private static void ApplyNetworkLogDownloadSize(NetworkLogCacheRow row)
{
    var metrics = ExtractDownloadSizeMetrics(row);
    row.download_direction = metrics.Direction ?? "";
    row.download_result_status = metrics.ResultStatus ?? "";
    row.download_size_source = metrics.Source ?? "";
    row.downloaded_file_size_bytes = metrics.TotalBytes;
    row.downloaded_file_size_mb = BytesToMb(metrics.TotalBytes);
    row.downloaded_file_size_4g_bytes = metrics.LteBytes;
    row.downloaded_file_size_4g_mb = BytesToMb(metrics.LteBytes);
    row.downloaded_file_size_5g_bytes = metrics.NrBytes;
    row.downloaded_file_size_5g_mb = BytesToMb(metrics.NrBytes);
}


private static void ApplyNetworkLogExtraJsonFallbacks(NetworkLogCacheRow row)
{
    row.extra_json_data = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
    if (!TryParseNetworkLogExtraJson(row.extra_json, out var doc, out var normalized))
        return;

    using (doc)
    {
        var root = doc.RootElement;
        foreach (var property in root.EnumerateObject())
            row.extra_json_data[property.Name] = JsonElementToPlainValue(property.Value);
        if (normalized)
            row.extra_json = root.GetRawText();
        row.dl_tpt = PreferExistingOrJson(row.dl_tpt, root, "ps_app_dl_mbps", "wire_dl_mbps", "pdcp_dl_mbps", "lte_mac_dl_mbps", "lte_mac_dl_delivered_mbps", "dl_tpt");
        row.ul_tpt = PreferExistingOrJson(row.ul_tpt, root, "ps_app_ul_mbps", "wire_ul_mbps", "lte_mac_ul_mbps", "lte_mac_ul_delivered_mbps", "ul_tpt");
        row.rsrp ??= ToFloat(FirstJsonNumber(root, default, "disp_rsrp_dbm", "disp_dbm"));
        row.rsrq ??= ToFloat(FirstJsonNumber(root, default, "disp_rsrq_db"));
        row.rssi ??= ToFloat(FirstJsonNumber(root, default, "disp_rssi_dbm"));
        row.sinr ??= ToFloat(FirstJsonNumber(root, default, "disp_rssnr_db"));
        row.level ??= ToInt(FirstJsonNumber(root, default, "disp_level", "disp_overall_level"));
    }
}

// Use the legacy metric names for every upload, so the frontend's union of
// extra_json keys contains one option per metric across old and new sessions.
private static bool TryParseNetworkLogExtraJson(string? raw, out JsonDocument doc, out bool normalized)
{
    normalized = false;
    if (!TryParseJsonObject(raw, out doc))
        return false;

    var hasCaptured = TryGetPropertyIgnoreCase(doc.RootElement, "network_log_fields", out var captured)
        && captured.ValueKind == JsonValueKind.Object;
    var hasVideoSamples = TryGetPropertyIgnoreCase(doc.RootElement, "video_test_samples", out var videoSamples);
    var aliases = new[]
    {
        ("ps_app_dl_mbps", "PS App DL (Mbps)"),
        ("ps_app_ul_mbps", "PS App UL (Mbps)"),
        ("lte_mac_dl_mbps", "LTE MAC Thpt DL (Mbps)"),
        ("lte_mac_ul_mbps", "LTE MAC Thpt UL (Mbps)"),
        ("nr_mac_dl_mbps", "NR MAC Thpt DL (Mbps)"),
        ("nr_mac_ul_mbps", "NR MAC Thpt UL (Mbps)"),
        ("dl_tpt", "DL THPT"),
        ("ul_tpt", "UL THPT"),
        ("pusch_tx", "PUSCH Tx (dBm)")
    };
    var rootElement = doc.RootElement;
    if (!hasCaptured && !hasVideoSamples && !aliases.Any(alias => TryGetPropertyIgnoreCase(rootElement, alias.Item2, out _))
        && !NetworkLogRadioMetrics.HasMetrics(rootElement))
        return true;

    using var original = doc;
    var fields = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
    foreach (var property in original.RootElement.EnumerateObject())
        fields[property.Name] = property.Value;

    void Fill(string key, JsonElement value)
    {
        if (!fields.TryGetValue(key, out var current)
            || current.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
            || (current.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(current.GetString())))
            fields[key] = value;
    }

    if (hasCaptured)
    {
        foreach (var property in captured.EnumerateObject())
            Fill(property.Name, property.Value);
    }

    if (hasCaptured)
        fields.Remove("network_log_fields");

    // The raw samples remain in MySQL. Plotting uses the flattened fields
    // associated with the latest measurement at the network-log timestamp.
    if (fields.Remove("video_test_samples"))
    {
        if (videoSamples.ValueKind == JsonValueKind.Array)
        {
            var latest = videoSamples.EnumerateArray().LastOrDefault(sample => sample.ValueKind == JsonValueKind.Object);
            if (latest.ValueKind == JsonValueKind.Object)
                foreach (var property in latest.EnumerateObject())
                    Fill(property.Name, property.Value);
        }
    }

    NetworkLogRadioMetrics.NormalizeApiFields(fields);

    foreach (var (key, header) in aliases)
    {
        if (fields.TryGetValue(header, out var value))
        {
            Fill(key, value);
            fields.Remove(header);
        }
    }

    doc = JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(fields));
    normalized = true;
    return true;
}


private static void ApplyNetworkLogBsic(NetworkLogCacheRow row)
{
    if (!IsGsmNetworkLogRow(row))
        return;

    var bsic = ExtractBsicDecimal(row.primary_cell_info_1)
        ?? ExtractBsicFromGeneric2GFields(row);
    if (string.IsNullOrWhiteSpace(bsic))
        return;

    row.bsic = bsic;
}

private static bool IsGsmNetworkLogRow(NetworkLogCacheRow row)
{
    var text = string.Join(" ", row.network, row.band, row.primary_cell_info_1);
    return Regex.IsMatch(text, @"\b(?:2G|GSM|GERAN|CellInfoGsm|CellIdentityGsm)\b", RegexOptions.IgnoreCase);
}

private static string? ExtractBsicDecimal(string? primaryCellInfo)
{
    if (string.IsNullOrWhiteSpace(primaryCellInfo))
        return null;

    var match = Regex.Match(primaryCellInfo, @"\b(?:mBsic|bsic)\s*[:=]\s*(0x[0-9A-Fa-f]+|\d+)", RegexOptions.IgnoreCase);
    if (!match.Success)
        return null;

    return ConvertBsicToDecimal(match.Groups[1].Value.Trim());
}

private static string? ExtractBsicFromGeneric2GFields(NetworkLogCacheRow row)
{
    if (row.rsrq.HasValue && IsWholeNumber(row.rsrq.Value) && row.rsrq.Value is >= 0 and <= 63)
        return ((int)Math.Round(row.rsrq.Value, MidpointRounding.AwayFromZero)).ToString(CultureInfo.InvariantCulture);

    return null;
}

private static string? ConvertBsicToDecimal(string raw)
{
    try
    {
        var value = raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? Convert.ToInt32(raw[2..], 16)
            : Convert.ToInt32(raw, CultureInfo.InvariantCulture);
        return value is >= 0 and <= 63 ? value.ToString(CultureInfo.InvariantCulture) : null;
    }
    catch
    {
        return null;
    }
}

private static bool IsWholeNumber(float value)
{
    return Math.Abs(value - MathF.Round(value)) < 0.0001f;
}

private static object? JsonElementToPlainValue(JsonElement value)
{
    return value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.TryGetInt64(out var longValue) ? longValue : value.TryGetDouble(out var doubleValue) ? doubleValue : value.ToString(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null => null,
        JsonValueKind.Object => value.EnumerateObject().ToDictionary(p => p.Name, p => JsonElementToPlainValue(p.Value), StringComparer.OrdinalIgnoreCase),
        JsonValueKind.Array => value.EnumerateArray().Select(JsonElementToPlainValue).ToList(),
        _ => value.ToString()
    };
}

private static string PreferExistingOrJson(string? current, JsonElement root, params string[] keys)
{
    if (double.TryParse(current, NumberStyles.Float, CultureInfo.InvariantCulture, out var existing) && existing > 0)
        return current ?? "";

    var value = FirstPositiveJsonNumber(root, default, keys);
    return value.HasValue ? value.Value.ToString("0.###", CultureInfo.InvariantCulture) : current ?? "";
}

private static float? ToFloat(double? value)
{
    return value.HasValue ? (float)value.Value : null;
}

private static int? ToInt(double? value)
{
    return value.HasValue ? (int)Math.Round(value.Value, MidpointRounding.AwayFromZero) : null;
}

private static DownloadSizeMetrics ExtractDownloadSizeMetrics(NetworkLogCacheRow row)
{
    if (!TryParseNetworkLogExtraJson(row.extra_json, out var root, out _))
        return new DownloadSizeMetrics();

    using (root)
    {
        var rootElement = root.RootElement;
        var psElement = TryGetPropertyIgnoreCase(rootElement, "ps", out var psRaw)
            ? ParsePossiblyLooseJsonObject(JsonElementToString(psRaw))
            : TryGetPropertyIgnoreCase(rootElement, "ps_data", out var psDataRaw)
                ? ParsePossiblyLooseJsonObject(JsonElementToString(psDataRaw))
                : null;

        try
        {
            var ps = psElement?.RootElement;
            var direction = FirstNonBlank(
                ps.HasValue ? GetJsonString(ps.Value, "direction") : null,
                GetJsonString(rootElement, "direction"));

            var resultStatus = FirstNonBlank(
                ps.HasValue ? GetJsonString(ps.Value, "result_status") : null,
                GetJsonString(rootElement, "result_status"));

            var directDownBytes = FirstJsonNumber(
                ps.HasValue ? ps.Value : default,
                rootElement,
                "down_bytes",
                "downloaded_bytes",
                "download_bytes",
                "downloaded_file_size_bytes",
                "downloaded_file_size_4g_bytes");

            var fileSizeBytes = FirstJsonNumber(
                ps.HasValue ? ps.Value : default,
                rootElement,
                "file_size_bytes",
                "filesize_bytes",
                "downloaded_file_size_bytes");

            var durationMs = FirstJsonNumber(
                ps.HasValue ? ps.Value : default,
                rootElement,
                "duration_ms",
                "duration");

            var lteMbps = FirstPositiveJsonNumber(rootElement, default,
                "lte_mac_dl_delivered_mbps",
                "lte_mac_dl_mbps",
                "lte_mac_dl_cc1_mbps",
                "ps_app_dl_mbps",
                "wire_dl_mbps",
                "pdcp_dl_mbps");
            var nrMbps = FirstPositiveJsonNumber(rootElement, default,
                "nr_mac_dl_delivered_mbps",
                "nr_mac_dl_mbps");
            var flatTotalDlMbps = FirstPositiveJsonNumber(rootElement, default,
                "ps_app_dl_mbps",
                "wire_dl_mbps",
                "pdcp_dl_mbps");
            var flatUlMbps = FirstPositiveJsonNumber(rootElement, default,
                "ps_app_ul_mbps",
                "wire_ul_mbps",
                "lte_mac_ul_mbps",
                "lte_mac_ul_delivered_mbps");

            long? lteBytes = null;
            long? nrBytes = null;
            var source = "";

            if (durationMs is > 0)
            {
                lteBytes = MbpsDurationToBytes(lteMbps ?? flatTotalDlMbps, durationMs);
                nrBytes = MbpsDurationToBytes(nrMbps, durationMs);
            }

            var totalBytesRaw = directDownBytes ?? fileSizeBytes;
            long? totalBytes = totalBytesRaw.HasValue
                ? Math.Max(0, (long)Math.Round(totalBytesRaw.Value))
                : null;

            if (totalBytes.HasValue)
            {
                source = directDownBytes.HasValue ? "ps.down_bytes" : "ps.file_size_bytes";
                ScaleSplitToTotal(totalBytes.Value, ref lteBytes, ref nrBytes);
            }
            else
            {
                if (!durationMs.HasValue && (lteMbps is > 0 || nrMbps is > 0 || flatTotalDlMbps is > 0))
                {
                    lteBytes = MbpsDurationToBytes(lteMbps ?? flatTotalDlMbps, 1000);
                    nrBytes = MbpsDurationToBytes(nrMbps, 1000);
                }

                var estimatedTotal = SafeAdd(lteBytes, nrBytes);
                if (estimatedTotal.HasValue)
                {
                    totalBytes = estimatedTotal.Value;
                    if (string.IsNullOrWhiteSpace(source))
                        source = durationMs.HasValue
                            ? "extra_json_dl_mbps_duration_estimate"
                            : (lteMbps is > 0 || nrMbps is > 0)
                                ? "extra_json_mac_dl_mbps_1s_estimate"
                                : "extra_json_flat_dl_mbps_1s_estimate";
                }
            }

            return new DownloadSizeMetrics
            {
                Direction = FirstNonBlank(direction, InferTransferDirection(flatTotalDlMbps, flatUlMbps)),
                ResultStatus = FirstNonBlank(resultStatus, totalBytes.HasValue ? "ESTIMATED" : null),
                Source = source,
                TotalBytes = totalBytes,
                LteBytes = lteBytes,
                NrBytes = nrBytes
            };
        }
        finally
        {
            psElement?.Dispose();
        }
    }
}

private static JsonDocument? ParsePossiblyLooseJsonObject(string? raw)
{
    if (string.IsNullOrWhiteSpace(raw))
        return null;

    if (TryParseJsonObject(raw, out var strict))
        return strict;

    var normalized = raw.Trim();
    if (normalized.StartsWith("{", StringComparison.Ordinal) &&
        normalized.EndsWith("}", StringComparison.Ordinal))
    {
        normalized = normalized.Replace('\'', '"').Replace(';', ',');
        if (TryParseJsonObject(normalized, out var loose))
            return loose;
    }

    return null;
}

private static bool TryParseJsonObject(string? raw, out JsonDocument document)
{
    document = null!;
    if (string.IsNullOrWhiteSpace(raw))
        return false;

    try
    {
        var parsed = JsonDocument.Parse(raw);
        if (parsed.RootElement.ValueKind == JsonValueKind.Object)
        {
            document = parsed;
            return true;
        }

        if (parsed.RootElement.ValueKind == JsonValueKind.String)
        {
            var inner = parsed.RootElement.GetString();
            parsed.Dispose();
            if (!string.IsNullOrWhiteSpace(inner) && !string.Equals(inner, raw, StringComparison.Ordinal))
                return TryParseJsonObject(inner, out document);
            return false;
        }

        parsed.Dispose();
    }
    catch
    {
    }

    return false;
}

private static string? JsonElementToString(JsonElement element)
{
    return element.ValueKind == JsonValueKind.String
        ? element.GetString()
        : element.GetRawText();
}

private static bool TryGetPropertyIgnoreCase(JsonElement element, string name, out JsonElement value)
{
    if (element.ValueKind == JsonValueKind.Object)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }
    }

    value = default;
    return false;
}

private static string? GetJsonString(JsonElement element, string name)
{
    if (!TryGetPropertyIgnoreCase(element, name, out var value))
        return null;

    return value.ValueKind == JsonValueKind.String
        ? value.GetString()
        : value.ToString();
}

private static double? FirstJsonNumber(JsonElement primary, JsonElement secondary, params string[] names)
{
    foreach (var name in names)
    {
        var value = GetJsonNumber(primary, name) ?? GetJsonNumber(secondary, name);
        if (value.HasValue)
            return value.Value;
    }

    return null;
}

private static double? GetJsonNumber(JsonElement element, string name)
{
    if (element.ValueKind != JsonValueKind.Object || !TryGetPropertyIgnoreCase(element, name, out var value))
        return null;

    if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number))
        return number;

    if (value.ValueKind == JsonValueKind.String)
        return TryParseNullableDouble(value.GetString());

    return null;
}


private static double? FirstPositiveJsonNumber(JsonElement primary, JsonElement secondary, params string[] names)
{
    foreach (var name in names)
    {
        var value = GetJsonNumber(primary, name) ?? GetJsonNumber(secondary, name);
        if (value is > 0)
            return value.Value;
    }

    return null;
}

private static string? InferTransferDirection(double? dlMbps, double? ulMbps)
{
    var hasDl = dlMbps is > 0;
    var hasUl = ulMbps is > 0;
    if (hasDl && hasUl) return "Both";
    if (hasDl) return "Downlink";
    if (hasUl) return "Uplink";
    return null;
}

private static string? NormalizeTimingAdvance(string? currentTa, string? tac, string? primaryCellInfo)
{
    var extracted = ExtractTimingAdvance(primaryCellInfo);
    if (string.IsNullOrWhiteSpace(currentTa))
        return extracted;

    var trimmed = currentTa.Trim();
    if (trimmed.Equals("2147483647", StringComparison.OrdinalIgnoreCase))
        return extracted ?? string.Empty;

    if (trimmed.Equals(tac?.Trim(), StringComparison.OrdinalIgnoreCase))
        return extracted ?? string.Empty;

    if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var taValue)
        && taValue > 1282)
        return extracted ?? string.Empty;

    return trimmed;
}

private static string? ExtractTimingAdvance(string? primaryCellInfo)
{
    if (string.IsNullOrWhiteSpace(primaryCellInfo))
        return null;

    var matches = Regex.Matches(primaryCellInfo, @"ta\s*=\s*(-?\d+)", RegexOptions.IgnoreCase);
    foreach (Match match in matches)
    {
        var value = match.Groups[1].Value;
        if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            && parsed >= 0
            && parsed != 2147483647)
            return value;
    }

    return null;
}

private static long? MbpsDurationToBytes(double? mbps, double? durationMs)
{
    if (!mbps.HasValue || !durationMs.HasValue || mbps.Value <= 0 || durationMs.Value <= 0)
        return null;

    return (long)Math.Round(mbps.Value * (durationMs.Value / 1000d) * 1_000_000d / 8d);
}

private static long? SafeAdd(long? left, long? right)
{
    if (!left.HasValue && !right.HasValue)
        return null;

    return (left ?? 0) + (right ?? 0);
}

private static double? BytesToMb(long? bytes)
{
    return bytes.HasValue
        ? Math.Round(bytes.Value / 1024d / 1024d, 3)
        : null;
}

private static void ScaleSplitToTotal(double totalBytes, ref long? lteBytes, ref long? nrBytes)
{
    if (totalBytes < 0)
        return;

    var splitTotal = (lteBytes ?? 0) + (nrBytes ?? 0);
    if (splitTotal <= 0)
        return;

    var scale = totalBytes / splitTotal;
    lteBytes = (long)Math.Round((lteBytes ?? 0) * scale);
    nrBytes = Math.Max(0, (long)Math.Round(totalBytes) - (lteBytes ?? 0));
}

private sealed class DownloadSizeMetrics
{
    public string? Direction { get; set; }
    public string? ResultStatus { get; set; }
    public string? Source { get; set; }
    public long? TotalBytes { get; set; }
    public long? LteBytes { get; set; }
    public long? NrBytes { get; set; }
}

private static void Backfill5GNetworkLogFields(List<NetworkLogCacheRow> rows)
{
    if (rows.Count == 0)
        return;

    var nextAtLocation = new NetworkLogCacheRow?[rows.Count];
    var byLocation = new Dictionary<(float? Lat, float? Lon), NetworkLogCacheRow>();
    for (var index = rows.Count - 1; index >= 0; index--)
    {
        var row = rows[index];
        var location = (row.lat, row.lon);
        byLocation.TryGetValue(location, out nextAtLocation[index]);
        byLocation[location] = row;
    }

    byLocation.Clear();
    for (var index = 0; index < rows.Count; index++)
    {
        var row = rows[index];
        var location = (row.lat, row.lon);
        byLocation.TryGetValue(location, out var previous);
        byLocation[location] = row;
        if (!Is5GNetworkLogTechnology(row.network))
            continue;

        if (IsMissingNetworkLogValue(row.band) || IsGenericNrNetworkLogBand(row.band))
        {
            row.band = Resolve5GBandFromPrimaryCellInfo(row.primary_cell_info_1)
                ?? (IsMissingNetworkLogValue(row.band) ? "nr" : row.band);
        }

        var needsShort = IsMissingNetworkLogValue(row.m_alpha_short);
        var needsLong = IsMissingNetworkLogValue(row.m_alpha_long);
        if (!needsShort && !needsLong)
            continue;

        var next = nextAtLocation[index];

        if (needsShort)
        {
            if (previous != null && !IsMissingNetworkLogValue(previous.m_alpha_short))
                row.m_alpha_short = previous.m_alpha_short;
            else if (next != null && !IsMissingNetworkLogValue(next.m_alpha_short))
                row.m_alpha_short = next.m_alpha_short;
        }

        if (needsLong)
        {
            if (previous != null && !IsMissingNetworkLogValue(previous.m_alpha_long))
                row.m_alpha_long = previous.m_alpha_long;
            else if (next != null && !IsMissingNetworkLogValue(next.m_alpha_long))
                row.m_alpha_long = next.m_alpha_long;
        }
    }
}

private static string ResolvePreferredProviderName(NetworkLogCacheRow row)
{
    if (!IsMissingNetworkLogValue(row.m_alpha_short))
        return row.m_alpha_short;

    return row.m_alpha_long;
}

private static bool IsMissingNetworkLogValue(string? value)
{
    if (string.IsNullOrWhiteSpace(value))
        return true;

    var normalized = value.Trim();
    return normalized.Equals("NA", StringComparison.OrdinalIgnoreCase) ||
           normalized.Equals("N/A", StringComparison.OrdinalIgnoreCase) ||
           normalized.Equals("NULL", StringComparison.OrdinalIgnoreCase);
}

private static bool IsGenericNrNetworkLogBand(string? value)
{
    return string.Equals(CleanProviderDisplayName(value ?? ""), "nr", StringComparison.OrdinalIgnoreCase);
}

private static string? Resolve5GBandFromPrimaryCellInfo(string? primaryCellInfo)
{
    if (string.IsNullOrWhiteSpace(primaryCellInfo))
        return null;

    var match = NetworkLogPrimaryCellBandRegex.Match(primaryCellInfo);
    if (!match.Success ||
        !int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var bandNumber) ||
        bandNumber <= 0)
    {
        return null;
    }

    return $"n{bandNumber}";
}

private static bool Is5GNetworkLogTechnology(string? network)
{
    return string.Equals(NormalizeNetworkLogTechnology(network, ""), "5G", StringComparison.OrdinalIgnoreCase);
}

private static string GetNetworkLogTechKey(string? network)
{
    var normalized = network?.Trim() ?? string.Empty;
    if (normalized.IndexOf("5G", StringComparison.OrdinalIgnoreCase) >= 0)
        return "5G";
    if (normalized.Equals("4G(LTE-ANCHOR NSA)", StringComparison.OrdinalIgnoreCase))
        return "4G(LTE-ANCHOR NSA)";
    if (normalized.IndexOf("4G", StringComparison.OrdinalIgnoreCase) >= 0)
        return "4G";
    if (normalized.IndexOf("3G", StringComparison.OrdinalIgnoreCase) >= 0)
        return "3G";
    if (normalized.IndexOf("2G", StringComparison.OrdinalIgnoreCase) >= 0)
        return "2G";
    return normalized.ToUpperInvariant();
}

private static string NormalizeNetworkLogProvider(NetworkLogCacheRow row)
{
    var provider = CleanProviderDisplayName(row.m_alpha_long);
    if (row.connection_type.Equals("wifi", StringComparison.OrdinalIgnoreCase))
        return string.IsNullOrWhiteSpace(provider) ? "Unknown" : provider;

    var lower = provider.Trim().ToLowerInvariant();
    if (string.IsNullOrWhiteSpace(lower) || lower is "unknown" or "null" or "n/a" or "na")
        return "Unknown";
    if (lower.Contains("jio")) return "Jio";
    if (lower.Contains("airtel") || lower.Contains("bharti")) return "Airtel";
    if (lower.Contains("vodafone") || lower.Contains("idea") || lower == "vi" || lower.Contains("vi india")) return "Vi India";
    if (lower.Contains("bsnl")) return "BSNL";
    return CultureInfo.CurrentCulture.TextInfo.ToTitleCase(lower);
}

private static string NormalizeNetworkLogBand(string? band)
{
    var value = CleanProviderDisplayName(band ?? "");
    if (string.IsNullOrWhiteSpace(value) || value.Equals("-1", StringComparison.OrdinalIgnoreCase))
        return "";
    return value;
}

private static string NormalizeNetworkLogTechnology(string? network, string? band)
{
    var networkText = (network ?? "").Trim();
    var combined = $"{networkText} {band ?? ""}".ToUpperInvariant();
    if (combined.Contains("WIFI") || combined.Contains("WI-FI")) return "WiFi";
    if (
        combined.Contains("5G")
        || combined.Contains("NR NSA")
        || combined.Contains("NR SA")
        || combined.Contains("NR-CA")
        || combined.Contains("NR-DC")
        || combined.Contains("VONR")
        || combined.Contains("LTE ANCHOR")
        || combined.Contains("LTE-ANCHOR")
        || combined.Contains("LTE_ANCHOR")
        || combined.Contains("NSA")
        || combined.Contains("ENDC")
        || combined.Contains("EN-DC")
        || Regex.IsMatch(combined, @"(^|[^A-Z0-9])NR([^A-Z0-9]|$)")
        || Regex.IsMatch(combined, @"(^|[^A-Z0-9])N[0-9]{1,3}([^A-Z0-9]|$)")
    )
    {
        return "5G";
    }
    if (
        combined.Contains("4G")
        || combined.Contains("LTE")
        || combined.Contains("LTE-A")
        || combined.Contains("LTE A")
        || combined.Contains("LTE-A PRO")
        || combined.Contains("LTE A PRO")
        || combined.Contains("LTE CA")
        || combined.Contains("VOLTE")
        || combined.Contains("NB-IOT")
        || combined.Contains("LTE-M")
    ) return "4G";
    if (
        combined.Contains("3G")
        || combined.Contains("WCDMA")
        || combined.Contains("UMTS")
        || combined.Contains("HSPA")
        || combined.Contains("HSPA+")
        || combined.Contains("DC-HSPA+")
    ) return "3G";
    if (combined.Contains("2G") || combined.Contains("GSM") || combined.Contains("EDGE") || combined.Contains("GPRS")) return "2G";
    return string.IsNullOrWhiteSpace(networkText) ? "Unknown" : networkText;
}

private void AddParameter(DbCommand cmd, string name, object value)
{
    var param = cmd.CreateParameter();
    param.ParameterName = name;
    param.Value = value ?? DBNull.Value;
    cmd.Parameters.Add(param);
}

public class NetworkLogFullResponse
{
    public List<NetworkLogCacheRow> data { get; set; } = new();
    public Dictionary<string, object> app_summary { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, object> io_summary { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public object? tpt_volume { get; set; }
    public DateTime CachedAt { get; set; }
    public string? DataVersion { get; set; }
    public int TotalCount { get; set; }
    public List<SessionCountDto> Sessions { get; set; } = new();
}
public class ProviderNetworkTime
{
    public required string Provider { get; set; }
    public required string Network { get; set; }
    public double TimeSeconds { get; set; }
}
public class SessionIdsRequest
{
    public List<int> SessionIds { get; set; } = new();
}

public sealed class HandoverTargetObservationRequest
{
    public List<long> session_ids { get; set; } = new();
    public long? project_id { get; set; }
    public int lookback_seconds { get; set; } = 30;
    public int lookahead_seconds { get; set; } = 30;
    public List<HandoverTargetObservationQuery> transitions { get; set; } = new();
}

public sealed class HandoverTargetObservationQuery
{
    public string observation_key { get; set; } = "";
    public long session_id { get; set; }
    public string source_pci { get; set; } = "";
    public string target_pci { get; set; } = "";
    public string source_earfcn { get; set; } = "";
    public string target_earfcn { get; set; } = "";
    public DateTime timestamp { get; set; }
}

public sealed class HandoverTargetObservationResult
{
    public string observation_key { get; set; } = "";
    public bool observed { get; set; }
    public bool forward_observed { get; set; }
    public bool reverse_observed { get; set; }
    public string neighbour_relation { get; set; } = "not_observed";
    public string observed_direction { get; set; } = "none";
    public DateTime? observed_at { get; set; }
    public DateTime? reverse_observed_at { get; set; }
    public double? rsrp { get; set; }
    public double? forward_neighbour_rsrp { get; set; }
    public double? reverse_neighbour_rsrp { get; set; }
    public double? rsrq { get; set; }
    public double? sinr { get; set; }
    public string pci { get; set; } = "";
    public string earfcn { get; set; } = "";
    public string nodeb_id { get; set; } = "";
    public string cell_id { get; set; } = "";
}

private sealed class HandoverNeighbourCandidate
{
    public long session_id { get; set; }
    public DateTime timestamp { get; set; }
    public string pci { get; set; } = "";
    public string earfcn { get; set; } = "";
    public double? rsrp { get; set; }
    public double? rsrq { get; set; }
    public double? sinr { get; set; }
    public string nodeb_id { get; set; } = "";
    public string cell_id { get; set; } = "";
    public double? lat { get; set; }
    public double? lon { get; set; }
}

private sealed class HandoverPrimaryCandidate
{
    public long session_id { get; set; }
    public DateTime timestamp { get; set; }
    public string pci { get; set; } = "";
    public string earfcn { get; set; } = "";
    public double? lat { get; set; }
    public double? lon { get; set; }
}

public class NetworkLogCacheRow : WifiNetworkLogFields
{
    public int id { get; set; }
    public int session_id { get; set; }
    public DateTime? timestamp { get; set; }
    public float? lat { get; set; }
    public float? lon { get; set; }
    public int? battery { get; set; }
    public float? Speed { get; set; }
    public int? level { get; set; }
    public string apps { get; set; } = "";
    public int? num_cells { get; set; }
    public string network { get; set; } = "";
    public string technology { get; set; } = "";
    public string networkType { get; set; } = "";
    [System.Text.Json.Serialization.JsonIgnore]
    public string m_alpha_short { get; set; } = "";
    public string m_alpha_long { get; set; } = "";
    public string provider { get; set; } = "";
    public string pci { get; set; } = "";
    public string bsic { get; set; } = "";
    public float? rssi { get; set; }
    public float? rsrp { get; set; }
    public float? rsrq { get; set; }
    public float? sinr { get; set; }
    public float? mos { get; set; }
    public float? jitter { get; set; }
    public float? latency { get; set; }
    public string? tac { get; set; }
    public float? packet_loss { get; set; }
    public string dl_tpt { get; set; } = "";
    public string ul_tpt { get; set; } = "";
    public string band { get; set; } = "";
    public string image_path { get; set; } = "";
    public string hotspot { get; set; } = "";
    public string hotspot_symbol { get; set; } = "";
    public string hotspot_line_json { get; set; } = "";
    public string indoor_outdoor { get; set; } = "";
    public string nodeb_id { get; set; } = "";
    public string cell_id { get; set; } = "";
    public string earfcn { get; set; } = "";
    public string direction { get; set; } = "";
    public string channel { get; set; } = "";
    [Newtonsoft.Json.JsonIgnore]
    [System.Text.Json.Serialization.JsonIgnore]
    public string primary_cell_info_1 { get; set; } = "";
    public string connection_type { get; set; } = "network";
    public string log_type { get; set; } = "network";
    public bool is_wifi { get; set; }
    public string extra_json { get; set; } = "";
    [Newtonsoft.Json.JsonIgnore]
    [System.Text.Json.Serialization.JsonIgnore]
    public Dictionary<string, object?> extra_json_data { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public long? downloaded_file_size_bytes { get; set; }
    public double? downloaded_file_size_mb { get; set; }
    public long? downloaded_file_size_4g_bytes { get; set; }
    public double? downloaded_file_size_4g_mb { get; set; }
    public long? downloaded_file_size_5g_bytes { get; set; }
    public double? downloaded_file_size_5g_mb { get; set; }
    public string download_direction { get; set; } = "";
    public string download_result_status { get; set; } = "";
    public string download_size_source { get; set; } = "";
            public string? ta { get; internal set; }
        }

// Delete project and unlink the polygon 
[HttpDelete, Route("DeleteProject")]
public async Task<IActionResult> DeleteProject([FromQuery] int projectId)
{
    var message = new ReturnAPIResponse();

    if (projectId <= 0)
    {
        return BadRequest(new { Status = 0, Message = "A valid ProjectId is required." });
    }

    try
    {
        // 1. Initial Checks (Performed outside the retry strategy to avoid unnecessary queries)
        var project = await db.tbl_project.AsNoTracking().FirstOrDefaultAsync(p => p.id == projectId);
        if (project == null)
        {
            return NotFound(new { Status = 0, Message = "Project not found." });
        }

        // 2. Security Check
        int targetCompanyId = _userScope.GetTargetCompanyId(User, null);
        if (!_userScope.IsSuperAdmin(User) && project.company_id != targetCompanyId)
        {
            return Unauthorized(new { Status = 0, Message = "Unauthorized to delete this project." });
        }

        // 3. Create the Execution Strategy for safe transactions
        var strategy = db.Database.CreateExecutionStrategy();

        // 4. Wrap the transaction inside the strategy
        await strategy.ExecuteAsync(async () =>
        {
            // Start the transaction INSIDE the execution strategy delegate
            await using var transaction = await db.Database.BeginTransactionAsync();

            try
            {
                // A. Cleanup: map_regions
                var linkedMapRegions = await db.map_regions.Where(p => p.tbl_project_id == projectId).ToListAsync();
                foreach (var poly in linkedMapRegions)
                {
                    poly.tbl_project_id = null;
                }

                // B. Cleanup: tbl_savepolygon via raw SQL
                var conn = db.Database.GetDbConnection();
                if (conn.State != ConnectionState.Open)
                {
                    await conn.OpenAsync();
                }

                await using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "UPDATE tbl_savepolygon SET project_id = NULL WHERE project_id = @pid";
                    cmd.Transaction = transaction.GetDbTransaction(); 
                    
                    var pIdParam = cmd.CreateParameter();
                    pIdParam.ParameterName = "@pid";
                    pIdParam.Value = projectId;
                    cmd.Parameters.Add(pIdParam);
                    
                    await cmd.ExecuteNonQueryAsync();
                }

                // C. Remove the project (Re-fetch inside the tracked context so EF knows to delete it)
                var projToDelete = await db.tbl_project.FindAsync(projectId);
                if (projToDelete != null)
                {
                    db.tbl_project.Remove(projToDelete);
                }

                // Commit all changes atomically
                await db.SaveChangesAsync();
                await transaction.CommitAsync();
                await InvalidateMapViewCachesAsync();
            }
            catch
            {
                // Roll back if anything fails, then re-throw so the Execution Strategy can decide whether to retry
                await transaction.RollbackAsync();
                throw; 
            }
        });

        // 5. Cache Invalidation
        if (_redis != null && _redis.IsConnected)
        {
            try
            {
                // Uncomment and adjust based on your RedisService's actual delete method (e.g., RemoveAsync, DeleteKeyAsync)
                // await _redis.RemoveAsync($"projectpolygons:{projectId}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Redis cache clear failed on project delete: {SafeException.Get(ex)}");
            }
        }

        message.Status = 1;
        message.Message = $"Project '{project.project_name}' deleted successfully. Polygons are now unused and available.";
        return Ok(message);
    }
    catch (Exception ex)
    {
        return StatusCode(500, new { Status = 0, Message = "Error deleting project: " + SafeException.Get(ex) });
    }
}

[HttpPut, Route("UpdateProjectSessions")]
public async Task<IActionResult> UpdateProjectSessions([FromBody] UpdateProjectSessionsModel model)
{
    if (model == null || model.ProjectId <= 0)
    {
        return BadRequest(new { Status = 0, Message = "ProjectId is required." });
    }

    try
    {
        await EnsureProjectRefSessionIdColumnAsync();

        var project = await db.tbl_project.FirstOrDefaultAsync(p => p.id == model.ProjectId);
        if (project == null)
        {
            return NotFound(new { Status = 0, Message = "Project not found." });
        }

        int targetCompanyId = _userScope.GetTargetCompanyId(User, null);
        if (!_userScope.IsSuperAdmin(User) && project.company_id != targetCompanyId)
        {
            return Unauthorized(new { Status = 0, Message = "Unauthorized to update this project." });
        }

        var sessionIds = await FilterSessionIdsWithMappableLogsAsync(model.SessionIds);

        project.ref_session_id = sessionIds.Any() ? string.Join(",", sessionIds) : null;
        await db.SaveChangesAsync();
        await RefreshProjectL3FlagFromSessionsAsync(project.id);
        await ProjectListCache.InvalidateAsync(_redis);
        await InvalidateMapViewCachesAsync();

        return Ok(new
        {
            Status = 1,
            Message = "Project sessions updated successfully.",
            Data = new
            {
                project.id,
                project.project_name,
                project.ref_session_id,
                project.from_date,
                project.to_date,
                project.provider,
                project.tech,
                project.band,
                project.earfcn,
                project.apps,
                project.grid_size,
                project.log_grid,
                project.created_on,
                project.status
            }
        });
    }
    catch (Exception ex)
    {
        return StatusCode(500, new
        {
            Status = 0,
            Message = "Error updating project sessions.",
            Details = SafeException.Get(ex)
        });
    }
}

[HttpPut, Route("UpdateProjectSiteSize")]
public async Task<IActionResult> UpdateProjectSiteSize([FromBody] UpdateProjectSiteSizeModel model)
{
    if (model == null || model.ProjectId <= 0)
    {
        return BadRequest(new { Status = 0, Message = "ProjectId is required." });
    }

    if (model.SiteSize <= 0)
    {
        return BadRequest(new { Status = 0, Message = "SiteSize must be greater than 0." });
    }

    try
    {
        int targetCompanyId = _userScope.GetTargetCompanyId(User, null);
        var conn = db.Database.GetDbConnection();
        var shouldClose = false;
        try
        {
            if (conn.State != ConnectionState.Open)
            {
                await conn.OpenAsync();
                shouldClose = true;
            }

            var projectColumns = await GetTableColumnSetAsync(conn, "tbl_project");
            if (!projectColumns.Contains("sitesize"))
            {
                return BadRequest(new
                {
                    Status = 0,
                    Message = "tbl_project.sitesize column is missing. Please run the sitesize SQL migration first."
                });
            }

            await using var selectCmd = conn.CreateCommand();
            selectCmd.CommandText = "SELECT id, project_name, company_id FROM tbl_project WHERE id = @projectId LIMIT 1;";
            AddParam(selectCmd, "@projectId", model.ProjectId);

            string? projectName = null;
            int? projectCompanyId = null;
            await using (var reader = await selectCmd.ExecuteReaderAsync())
            {
                if (!await reader.ReadAsync())
                {
                    return NotFound(new { Status = 0, Message = "Project not found." });
                }

                projectName = reader["project_name"] == DBNull.Value ? null : Convert.ToString(reader["project_name"]);
                projectCompanyId = reader["company_id"] == DBNull.Value ? null : Convert.ToInt32(reader["company_id"]);
            }

            if (!_userScope.IsSuperAdmin(User) && projectCompanyId != targetCompanyId)
            {
                return Unauthorized(new { Status = 0, Message = "Unauthorized to update this project." });
            }

            await using var updateCmd = conn.CreateCommand();
            updateCmd.CommandText = "UPDATE tbl_project SET sitesize = @siteSize WHERE id = @projectId;";
            AddParam(updateCmd, "@siteSize", model.SiteSize);
            AddParam(updateCmd, "@projectId", model.ProjectId);
            await updateCmd.ExecuteNonQueryAsync();

            await ProjectListCache.InvalidateAsync(_redis);
            await InvalidateMapViewCachesAsync();

            return Ok(new
            {
                Status = 1,
                Message = "Project site size updated successfully.",
                Data = new
                {
                    id = model.ProjectId,
                    project_name = projectName,
                    sitesize = model.SiteSize,
                }
            });
        }
        finally
        {
            if (shouldClose && conn.State == ConnectionState.Open)
                await conn.CloseAsync();
        }
    }
    catch (Exception ex)
    {
        return StatusCode(500, new
        {
            Status = 0,
            Message = "Error updating project site size.",
            Details = SafeException.Get(ex)
        });
    }
}

[HttpGet("session/provider-network-time/combined")]
public async Task<IActionResult> GetCombinedProviderNetworkTime(
    [FromQuery] string sessionIds)
{
    if (string.IsNullOrWhiteSpace(sessionIds))
    {
        return BadRequest(new { message = "sessionIds are required" });
    }

    // "2696,2678,2701" -> List<int>
    var sessionIdList = sessionIds
        .Split(',')
        .Select(x => int.TryParse(x.Trim(), out var id) ? id : 0)
        .Where(x => x > 0)
        .Distinct()
        .ToList();

    if (!sessionIdList.Any())
    {
        return BadRequest(new { message = "Invalid sessionIds" });
    }

    try
    {
        var cacheKey = BuildMapViewCacheKey("combined-provider-network-time-v2", sessionIdList);
        var cached = await TryGetMapViewCacheAsync<object>(cacheKey);
        if (cached != null)
            return Ok(cached);

        var logs = await db.tbl_network_log
            .AsNoTracking()
            .Where(x =>
                x.session_id.HasValue && sessionIdList.Contains(x.session_id.Value) &&
                x.timestamp != null)
            .OrderBy(x => x.session_id)
            .ThenBy(x => x.timestamp)
            .Select(x => new
            {
                x.session_id,
                x.timestamp,
                x.network,
                x.band,
                x.primary_cell_info_1,
                x.all_neigbor_cell_info,
                x.m_alpha_long
            })
            .ToListAsync();

        if (logs.Count < 2)
        {
            var empty = new { message = "Not enough data" };
            await SetMapViewCacheAsync(cacheKey, empty);
            return Ok(empty);
        }

        // provider|network => totalSeconds
        var result = new Dictionary<string, double>();

        for (int i = 0; i < logs.Count - 1; i++)
        {
            var current = logs[i];
            var next = logs[i + 1];

            // Never mix different sessions
            if (current.session_id != next.session_id)
                continue;

            var diffSeconds =
                (next.timestamp.GetValueOrDefault() - current.timestamp.GetValueOrDefault()).TotalSeconds;

            // Ignore invalid or abnormal gaps
            if (diffSeconds <= 0 || diffSeconds > 3600)
                continue;

            // ----------------------------
            // Interval attribution
            // Keep provider + network classification from the SAME sample.
            // For [current, next), prefer current sample; fallback to next only if current is unusable.
            // ----------------------------
            string NormalizeProvider(string? raw)
            {
                if (string.IsNullOrWhiteSpace(raw)) return "UNKNOWN";
                var p = raw.Trim().ToUpperInvariant();

                if (p.Contains("AIRTEL")) return "AIRTEL";
                if (p.Contains("JIO")) return "JIO";
                if (p.Contains("VOD") || p.Contains("IDEA") || p.Contains(" VI ") || p.StartsWith("VI") || p.Contains("VIL"))
                    return "VI";

                return p;
            }

            string ResolveGeneration(string? band, string? network)
            {
                var t = TechClassifier.Classify(band, network, null, null);
                return string.IsNullOrWhiteSpace(t.Generation) || t.Generation.Equals("Unknown", StringComparison.OrdinalIgnoreCase)
                    ? "OTHER"
                    : t.Generation.ToUpperInvariant();
            }

            var providerCurrent = NormalizeProvider(current.m_alpha_long);
            var networkCurrent = ResolveGeneration(current.band, current.network);

            bool currentUsable = providerCurrent != "UNKNOWN" && networkCurrent != "OTHER";

            string provider = currentUsable ? providerCurrent : NormalizeProvider(next.m_alpha_long);
            string networkType = currentUsable
                ? networkCurrent
                : ResolveGeneration(next.band, next.network);

            string key = $"{provider}|{networkType}";

            if (!result.ContainsKey(key))
                result[key] = 0;

            result[key] += diffSeconds;
        }

        var response = result.Select(x =>
        {
            var parts = x.Key.Split('|');
            var seconds = x.Value;

            return new
            {
                provider = parts[0],
                network = parts[1],
                timeSeconds = Math.Round(seconds, 2),
                timeMinutes = Math.Round(seconds / 60, 2),
                timeHours = Math.Round(seconds / 3600, 2),
                timeReadable = TimeSpan
                    .FromSeconds(seconds)
                    .ToString(@"hh\:mm\:ss")
            };
        })
        .OrderByDescending(x => x.timeSeconds)
        .ToList();

        var payload = new { data = response };
        await SetMapViewCacheAsync(cacheKey, payload);
        return Ok(payload);
    }
    catch (Exception ex)
    {
        return StatusCode(500, new
        {
            message = "Error calculating combined provider network time",
            error = SafeException.Get(ex)
        });
    }
}


// cdf value calcuation s
[HttpGet("kpi-distribution")]
public async Task<IActionResult> GetKpiDistribution(
    [FromQuery] string sessionIds,
    [FromQuery] string? kpi)
{
    if (string.IsNullOrWhiteSpace(sessionIds))
        return BadRequest("sessionIds are required");

    var sessionIdList = sessionIds
        .Split(',', StringSplitOptions.RemoveEmptyEntries)
        .Select(id => int.TryParse(id.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0)
        .Where(id => id > 0)
        .Distinct()
        .OrderBy(id => id)
        .Take(100)
        .ToList();

    if (sessionIdList.Count == 0)
        return BadRequest("Invalid sessionIds");

    string ids = string.Join(",", sessionIdList);
    var cacheKey = BuildMapViewCacheKey("kpi-distribution", ids, kpi ?? "all");
    var cached = await TryGetMapViewCacheAsync<object>(cacheKey);
    if (cached != null)
        return Ok(cached);

    // Ã°Å¸â€Â¹ KPI Ã¢â€ â€™ SQL Expression Map (RSRP FIXED)
    var kpiMap = new Dictionary<string, (string expr, string column)>
    {
        { "rsrp", ("ROUND(rsrp)", "rsrp") },      // Ã¢Å“â€¦ FIXED
        { "rsrq", ("ROUND(rsrq)", "rsrq") },
        { "sinr", ("ROUND(sinr,1)", "sinr") },
        { "mos",  ("ROUND(mos,1)", "mos") },
        { "pci",  ("pci", "pci") },
        { "dl_tpt", ("ROUND(dl_tpt,2)", "dl_tpt") },
        { "ul_tpt", ("ROUND(ul_tpt,2)", "ul_tpt") }
    };

    async Task<List<KpiDistributionRow>> RunQuery(string expr, string rawColumn)
    {
        var parameters = sessionIdList
            .Select((id, index) => new MySqlParameter($"@sid{index}", id))
            .ToArray();
        var sessionPlaceholders = string.Join(",", parameters.Select(p => p.ParameterName));

        string sql = $@"
        SELECT
            value,
            count,
            cumulative_count,
            ROUND((cumulative_count / total_samples) * 100, 4) AS percentage
        FROM (
            SELECT
                CAST({expr} AS SIGNED) AS value,
                COUNT(*) AS count,
                SUM(COUNT(*)) OVER (ORDER BY CAST({expr} AS SIGNED)) AS cumulative_count,
                SUM(COUNT(*)) OVER () AS total_samples
            FROM tbl_network_log
            WHERE session_id IN ({sessionPlaceholders})
              AND {rawColumn} IS NOT NULL
            GROUP BY CAST({expr} AS SIGNED)
        ) t
        ORDER BY CAST(value AS SIGNED);
        ";

        return await db.KpiDistributionRows
            .FromSqlRaw(sql, parameters)
            .AsNoTracking()
            .ToListAsync();
    }

    // Ã°Å¸â€Â¹ SINGLE KPI
    if (!string.IsNullOrWhiteSpace(kpi))
    {
        kpi = kpi.ToLower();

        if (!kpiMap.ContainsKey(kpi))
            return BadRequest("Invalid KPI");

        var (expr, column) = kpiMap[kpi];
        var data = await RunQuery(expr, column);

        var response = new
        {
            Status = 1,
            KPI = kpi,
            Data = data
        };
        await SetMapViewCacheAsync(cacheKey, response);
        return Ok(response);
    }

    // Ã°Å¸â€Â¹ ALL KPIs
    var allData = new Dictionary<string, object>();

    foreach (var item in kpiMap)
    {
        allData[item.Key] = await RunQuery(item.Value.expr, item.Value.column);
    }

    var allResponse = new
    {
        Status = 1,
        Data = allData
    };
    await SetMapViewCacheAsync(cacheKey, allResponse);
    return Ok(allResponse);
}

[HttpGet("lat-lon-distribution")]
public async Task<IActionResult> GetLatLonDistribution(
    [FromQuery] string sessionIds)
{
    if (string.IsNullOrWhiteSpace(sessionIds))
        return BadRequest("sessionIds are required");

    var sessionIdList = sessionIds
        .Split(',', StringSplitOptions.RemoveEmptyEntries)
        .Select(id => int.TryParse(id.Trim(), out var v) ? v : 0)
        .Where(v => v > 0)
        .Distinct()
        .OrderBy(x => x)
        .ToList();

    if (!sessionIdList.Any())
        return BadRequest("Invalid sessionIds");

    // ========================================
    // Ã°Å¸â€â€˜ BUILD REDIS CACHE KEY
    // ========================================
    string cacheKey = $"latlon:dist:{GetProjectListCacheScope()}:{string.Join("-", sessionIdList)}";

    var totalStopwatch = System.Diagnostics.Stopwatch.StartNew();

    // ========================================
    // Ã°Å¸â€Â TRY REDIS CACHE
    // ========================================
    if (_redis != null && _redis.IsConnected)
    {
        try
        {
            var cacheWatch = System.Diagnostics.Stopwatch.StartNew();
            var cached = await _redis.GetObjectAsync<object>(cacheKey);
            cacheWatch.Stop();

            if (cached != null)
            {
                totalStopwatch.Stop();

                Response.Headers["X-Cache"] = "HIT";
                Response.Headers["X-Cache-Lookup-Ms"] = cacheWatch.ElapsedMilliseconds.ToString();
                Response.Headers["X-Total-Ms"] = totalStopwatch.ElapsedMilliseconds.ToString();

                return Ok(cached);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Ã¢Å¡Â Ã¯Â¸Â Redis read error: {SafeException.Get(ex)}");
        }
    }

    // ========================================
    // Ã°Å¸â€”â€žÃ¯Â¸Â FETCH FROM DATABASE
    // ========================================
    var conn = db.Database.GetDbConnection();
    bool shouldClose = false;

    var rows = new List<object>();

    try
    {
        if (conn.State != ConnectionState.Open)
        {
            await conn.OpenAsync();
            shouldClose = true;
        }

        var sidParams = sessionIdList
            .Select((_, i) => $"@sid{i}")
            .ToList();

        string inClause = string.Join(",", sidParams);

        var sql = $@"
WITH rounded_data AS (
    SELECT
        ROUND(lat, 4) AS lat_4,
        ROUND(lon, 4) AS lon_4
    FROM tbl_network_log
    WHERE lat IS NOT NULL
      AND lon IS NOT NULL
      AND session_id IN ({inClause})
),
grouped_data AS (
    SELECT
        lat_4,
        lon_4,
        COUNT(*) AS log_count
    FROM rounded_data
    GROUP BY lat_4, lon_4
),
total_logs AS (
    SELECT SUM(log_count) AS total_count
    FROM grouped_data
)
SELECT
    lat_4,
    lon_4,
    log_count,
    ROUND(log_count * 100.0 / total_count, 4) AS percentage,
    SUM(log_count) OVER (ORDER BY log_count DESC) AS cumulative_count,
    ROUND(
        SUM(log_count) OVER (ORDER BY log_count DESC) * 100.0 / total_count,
        4
    ) AS cumulative_percentage
FROM grouped_data, total_logs
ORDER BY log_count DESC;
";

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;

        for (int i = 0; i < sessionIdList.Count; i++)
            AddParameter(cmd, $"@sid{i}", sessionIdList[i]);

        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(new
            {
                latitude = reader.GetDecimal(0),
                longitude = reader.GetDecimal(1),
                count = reader.GetInt32(2),
                percentage = reader.GetDecimal(3),
                cumulativeCount = reader.GetInt32(4),
                cumulativePercentage = reader.GetDecimal(5)
            });
        }
    }
    finally
    {
        if (shouldClose && conn.State == ConnectionState.Open)
            await conn.CloseAsync();
    }

    var response = new
    {
        Status = 1,
        SessionCount = sessionIdList.Count,
        Data = rows
    };

    // ========================================
    // Ã°Å¸â€™Â¾ SAVE TO REDIS
    // ========================================
    if (_redis != null && _redis.IsConnected)
    {
        try
        {
            await _redis.SetObjectAsync(cacheKey, response, ttlSeconds: 300);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Ã¢Å¡Â Ã¯Â¸Â Redis write error: {SafeException.Get(ex)}");
        }
    }

    totalStopwatch.Stop();

    Response.Headers["X-Cache"] = "MISS";
    Response.Headers["X-Total-Ms"] = totalStopwatch.ElapsedMilliseconds.ToString();
    Response.Headers["X-Row-Count"] = rows.Count.ToString();

    return Ok(response);
}






// see in thiss indoor andd oudoor degreadation parrt  through the sessionss and  we can use the mutliple sessionss ( call as the sessionIds=)

// [HttpGet("i/o-degradation")]
// public async Task<IActionResult> GetIndoorOutdoorDegradationBySession(
//     [FromQuery] string sessionIds
// )
// {
//     try
//     {
//         db.Database.SetCommandTimeout(180);

//         // ===============================
//         // 1Ã¯Â¸Â Parse Session IDs
//         // ===============================
//         var sessionIdList = sessionIds
//             .Split(',', StringSplitOptions.RemoveEmptyEntries)
//             .Select(id => int.Parse(id.Trim()))
//             .ToList();

//         if (!sessionIdList.Any())
//         {
//             return BadRequest(new
//             {
//                 Status = 0,
//                 Message = "Session IDs are required"
//             });
//         }

//         // ===============================
//         // 2Ã¯Â¸Â Indoor vs Outdoor Averages (DB LEVEL)
//         // ===============================
//         var avgData = await db.tbl_network_log
//             .AsNoTracking()
//             .Where(x =>
//                 sessionIdList.Contains(x.session_id) &&
//                 (x.indoor_outdoor == "Indoor" || x.indoor_outdoor == "Outdoor") &&
//                 x.sinr != null &&
//                 x.mos != null
//             )
//             .GroupBy(x => x.indoor_outdoor)
//             .Select(g => new
//             {
//                 Type = g.Key,
//                 AvgSINR = g.Average(x => x.sinr.Value),
//                 AvgMOS = g.Average(x => x.mos.Value)
//             })
//             .ToListAsync();

//         var indoor = avgData.FirstOrDefault(x => x.Type == "Indoor");
//         var outdoor = avgData.FirstOrDefault(x => x.Type == "Outdoor");

//         if (indoor == null || outdoor == null)
//         {
//             return Ok(new
//             {
//                 Status = 1,
//                 Message = "Not enough Indoor / Outdoor data for given sessions"
//             });
//         }

//         double sinrDropPercent =
//             ((outdoor.AvgSINR - indoor.AvgSINR) / outdoor.AvgSINR) * 100;

//         double mosDropPercent =
//             ((outdoor.AvgMOS - indoor.AvgMOS) / outdoor.AvgMOS) * 100;

//         // ===============================
//         // 3Ã¯Â¸Â Degraded Indoor Locations
//         // ===============================
//         var degradedIndoorLocations = await db.tbl_network_log
//             .AsNoTracking()
//             .Where(x =>
//                 sessionIdList.Contains(x.session_id) &&
//                 x.indoor_outdoor == "Indoor" &&
//                 x.lat != null &&
//                 x.lon != null &&
//                 (x.sinr < 5 || x.mos < 3)
//             )
//             .Select(x => new
//             {
//                 lat = x.lat,
//                 lon = x.lon,
//                 sinr = x.sinr,
//                 mos = x.mos,
//                 network = x.network,
//                 operatorName = x.m_alpha_long
//             })
//             .OrderBy(x => x.sinr)
            
//             .ToListAsync();

//         // ===============================
//         // 4Ã¯Â¸Â 5G Indoor Weak Stability
//         // ===============================
//         var indoor5GWeakStability = await db.tbl_network_log
//             .AsNoTracking()
//             .Where(x =>
//                 sessionIdList.Contains(x.session_id) &&
//                 x.indoor_outdoor == "Indoor" &&
//                 x.network != null &&
//                 (x.network.Contains("5G") || x.network.Contains("NR")) &&
//                 x.lat != null &&
//                 x.lon != null &&
//                 x.sinr < 5 &&
//                 x.dl_tpt != null
//             )
//             .Select(x => new
//             {
//                 lat = x.lat,
//                 lon = x.lon,
//                 sinr = x.sinr,
//                 dl_tpt_mbps = Convert.ToDouble(x.dl_tpt),
//                 operatorName = x.m_alpha_long
//             })
//             .OrderBy(x => x.sinr)
            
//             .ToListAsync();

//         // ===============================
//         // 5Ã¯Â¸Â RESPONSE
//         // ===============================
//         return Ok(new
//         {
//             Status = 1,
//             Message = "IndoorÃ¢â‚¬â€œOutdoor Degradation (Session-wise)",
//             SessionIds = sessionIdList,
//             Summary = new
//             {
//                 IndoorAvgSINR = Math.Round(indoor.AvgSINR, 2),
//                 OutdoorAvgSINR = Math.Round(outdoor.AvgSINR, 2),
//                 SINR_Degradation_Percent = Math.Round(sinrDropPercent, 2),
//                 IndoorAvgMOS = Math.Round(indoor.AvgMOS, 2),
//                 OutdoorAvgMOS = Math.Round(outdoor.AvgMOS, 2),
//                 MOS_Degradation_Percent = Math.Round(mosDropPercent, 2)
//             },
//             Insights = new[]
//             {
//                 $"Indoor SINR is {Math.Round(sinrDropPercent,2)}% lower than Outdoor for selected sessions, causing {Math.Round(mosDropPercent,2)}% MOS degradation.",
//                 "5G Indoor samples show higher throughput but poor signal stability at specific indoor locations."
//             },
//             DegradedIndoorLocations = degradedIndoorLocations,
//             Indoor5GWeakStabilityLocations = indoor5GWeakStability
//         });
//     }
//     catch (Exception ex)
//     {
//         return StatusCode(500, new
//         {
//             Status = 0,
//             Message = "Error calculating degradation map for sessions",
//             Error = SafeException.Get(ex)
//         });
//     }
// }

[HttpGet("GetN78NeighboursSimple")]
public async Task<IActionResult> GetN78NeighboursSimple([FromQuery] string sessionIds)
{
    // ================= VALIDATION =================
    if (string.IsNullOrWhiteSpace(sessionIds))
        return BadRequest("sessionIds are required");

    var parsedIds = sessionIds
        .Split(',', StringSplitOptions.RemoveEmptyEntries)
        .Select(x => int.TryParse(x, out var v) ? v : 0)
        .Where(v => v > 0)
        .Distinct()
        .ToList();

    if (parsedIds.Count == 0)
        return BadRequest("No valid sessionIds");

    string sessionCsv = string.Join(",", parsedIds);
    string cacheKey = $"n78_simple_kpi:{GetProjectListCacheScope()}:{sessionCsv}";

    // ================= REDIS READ =================
    if (_redis != null && _redis.IsConnected)
    {
        try
        {
            var cached = await _redis.GetObjectAsync<List< N78NeighbourSimpleDto>>(cacheKey);
            if (cached != null)
            {
                Response.Headers["X-Cache"] = "HIT";
                return Ok(new
                {
                    Status = 1,
                    Cached = true,
                    SessionCount = parsedIds.Count,
                    RecordCount = cached.Count,
                    Data = cached
                });
            }
        }
        catch { }
    }

    // ================= SQL =================
   var sql = $@"
SELECT
    p.id AS id,
    p.session_id,
    p.timestamp,
    p.lat,
    p.lon,
    p.indoor_outdoor,

    -- Primary info
    p.network AS primary_network,
    p.band    AS primary_band,
    '5GNSA'   AS network_type,
    p.m_alpha_long AS provider,

    -- KPIs (numeric in DB)
    p.rsrp AS rsrp,
    p.rsrq AS rsrq,
    p.sinr AS sinr,
    p.mos  AS mos,

    -- Ã°Å¸â€Â¥ Throughput (VARCHAR Ã¢â€ â€™ DOUBLE FIX)
    CAST(NULLIF(p.dl_tpt, '') AS DECIMAL(12,4)) AS dl_tpt,
    CAST(NULLIF(p.ul_tpt, '') AS DECIMAL(12,4)) AS ul_tpt,

    -- Neighbour info
    n.network AS neighbour_network,
    n.lat     AS neighbour_lat,
    n.lon     AS neighbour_lon,
    n.band    AS neighbour_band,

    -- Distance (numeric)
    ST_Distance_Sphere(
        POINT(p.lon, p.lat),
        POINT(n.lon, n.lat)
    ) AS distance_meters

FROM tbl_network_log p
INNER JOIN tbl_network_log_neighbour n
    ON  p.session_id = n.session_id
    AND p.timestamp  = n.timestamp
    AND p.lat        = n.lat
    AND p.lon        = n.lon
WHERE p.session_id IN ({sessionCsv})
  AND (p.network LIKE '%NR%' OR p.network LIKE '%5G%')
  AND (n.network LIKE '%LTE%' OR n.network LIKE '%4G%')
ORDER BY p.timestamp;
";


    // ================= DB EXECUTION =================
    var data = await db.N78NeighbourSimpleDto
        .FromSqlRaw(sql)
        .AsNoTracking()
        .ToListAsync();

    // ================= REDIS WRITE =================
    if (_redis != null && _redis.IsConnected)
    {
        try
        {
            await _redis.SetObjectAsync(cacheKey, data, ttlSeconds: 300);
        }
        catch { }
    }

    Response.Headers["X-Cache"] = "MISS";

    return Ok(new
    {
        Status = 1,
        Cached = false,
        SessionCount = parsedIds.Count,
        RecordCount = data.Count,
        Data = data
    });
}


 
// [HttpGet("GetN78Neighbours")]
// public async Task<IActionResult> GetN78Neighbours([FromQuery] string sessionIds)
// {
//     // ================= VALIDATION =================
//     if (string.IsNullOrWhiteSpace(sessionIds))
//         return BadRequest("sessionIds are required");

//     var parsedIds = sessionIds
//         .Split(',', StringSplitOptions.RemoveEmptyEntries)
//         .Select(x => int.TryParse(x, out var v) ? v : 0)
//         .Where(v => v > 0)
//         .Distinct()
//         .ToList();

//     if (parsedIds.Count == 0)
//         return BadRequest("No valid sessionIds");

//     string sessionCsv = string.Join(",", parsedIds);
//     string cacheKey = $"n78_neighbour:{sessionCsv}";

//     // ================= REDIS READ =================
//     if (_redis != null && _redis.IsConnected)
//     {
//         try
//         {
//             var cached = await _redis.GetObjectAsync<List<N78NeighbourDto>>(cacheKey);
//             if (cached != null)
//             {
//                 Response.Headers["X-Cache"] = "HIT";
//                 return Ok(new
//                 {
//                     Status = 1,
//                     Cached = true,
//                     SessionCount = parsedIds.Count,
//                     RecordCount = cached.Count,
//                     Data = cached
//                 });
//             }
//         }
//         catch { }
//     }

//     // ================= FAST SQL (NO TIMEOUT) =================
//     var sql = $@"
//         SELECT
//             l.id,
//             l.session_id,
//             l.timestamp,
//             l.lat,
//             l.lon,
//             l.indoor_outdoor,
//             l.network,
//             '5GNSA' AS network_type,
//             l.m_alpha_long,
//             l.rsrp,
//             l.rsrq,
//             l.sinr,
//             l.mos,
//             l.dl_tpt,
//             l.ul_tpt,
//             l.rssi,
//             n.lat AS neighbour_lat,
//             n.lon AS neighbour_lon,
//             n.band AS neighbour_band,
//             ST_Distance_Sphere(
//                 POINT(l.lon, l.lat),
//                 POINT(n.lon, n.lat)
//             ) AS distance_meters
//         FROM
//         (
//             SELECT id, session_id, timestamp, lat, lon,
//                    indoor_outdoor, network, m_alpha_long,
//                    rsrp, rsrq, sinr, mos, dl_tpt, ul_tpt, rssi
//             FROM tbl_network_log
//             WHERE session_id IN ({sessionCsv})
//               AND lat IS NOT NULL
//               AND lon IS NOT NULL
//         ) l
//         JOIN
//         (
//             SELECT lat, lon, band
//             FROM tbl_network_log_neighbour
//             WHERE band = 'n78'
//               AND lat IS NOT NULL
//               AND lon IS NOT NULL
//         ) n
//           ON n.lat BETWEEN l.lat - 0.00005 AND l.lat + 0.00005
//          AND n.lon BETWEEN l.lon - 0.00005 AND l.lon + 0.00005
//         WHERE ST_Distance_Sphere(
//                 POINT(l.lon, l.lat),
//                 POINT(n.lon, n.lat)
//               ) <= 0;
//     ";

//     // ================= DB EXECUTION =================
//     var data = await db.N78NeighbourDto
//         .FromSqlRaw(sql)
//         .AsNoTracking()
//         .ToListAsync();

//     // ================= REDIS WRITE =================
//     if (_redis != null && _redis.IsConnected)
//     {
//         try
//         {
//             await _redis.SetObjectAsync(cacheKey, data, ttlSeconds: 300);
//         }
//         catch { }
//     }

//     Response.Headers["X-Cache"] = "MISS";

//     return Ok(new
//     {
//         Status = 1,
//         Cached = false,
//         SessionCount = parsedIds.Count,
//         RecordCount = data.Count,
//         Data = data
//     });
// }




[HttpGet("GetN78Neighbours")]
public async Task<IActionResult> GetN78Neighbours([FromQuery] string session_ids, [FromQuery] long? project_id = null)
{
    // ================= 1. VALIDATION =================
    if (string.IsNullOrWhiteSpace(session_ids))
        return BadRequest(new { Status = 0, Message = "session_ids are required" });

    var parsedIds = session_ids
        .Split(',', StringSplitOptions.RemoveEmptyEntries)
        .Select(x => int.TryParse(x.Trim(), out var v) ? v : 0)
        .Where(v => v > 0)
        .Distinct()
        .ToList();

    if (parsedIds.Count == 0)
        return BadRequest(new { Status = 0, Message = "No valid session_ids" });

    string sessionCsv = string.Join(",", parsedIds);
    string projectKey = project_id.HasValue && project_id.Value > 0
        ? project_id.Value.ToString(CultureInfo.InvariantCulture)
        : "no_project";
    string cacheKey = $"n78_neighbours:v3:{GetProjectListCacheScope()}:{sessionCsv}:project:{projectKey}";
    var projectPolygonWkt = await ResolveProjectFilterWktAsync(project_id);

    // ================= 2. REDIS READ =================
    if (_redis != null && _redis.IsConnected)
    {
        try
        {
            var cached = await _redis.GetObjectAsync<List<LTE5GNeighbourDto>>(cacheKey);
            if (cached != null)
            {
                Response.Headers["X-Cache"] = "HIT";
                return Ok(new
                {
                    Status = 1,
                    Cached = true,
                    SessionCount = parsedIds.Count,
                    RecordCount = cached.Count,
                    Data = cached
                });
            }
        }
        catch { /* Redis unavailable Ã¢â‚¬â€ fall through to DB */ }
    }

    // ================= 3. RAW SQL =================
    string polygonFilterClause = !string.IsNullOrWhiteSpace(projectPolygonWkt)
        ? "AND p.lat IS NOT NULL AND p.lon IS NOT NULL AND ST_Contains(ST_GeomFromText(@projectPolygonWkt, 4326), ST_SRID(POINT(p.lon, p.lat), 4326))"
        : string.Empty;

    string primarySql = $@"
    SELECT
        id, session_id, timestamp, lat, lon, indoor_outdoor, 
        m_alpha_long AS provider,
        network AS primary_network, 
        band AS primary_band, 
        pci AS primary_pci, 
        rsrp AS primary_rsrp, 
        rsrq AS primary_rsrq, 
        sinr AS primary_sinr, 
        mos,
        CAST(NULLIF(dl_tpt, '') AS DECIMAL(12,4)) AS dl_tpt,
        CAST(NULLIF(ul_tpt, '') AS DECIMAL(12,4)) AS ul_tpt
    FROM tbl_network_log p
    WHERE p.session_id IN ({sessionCsv}) AND p.`primary` = 'yes'
      {polygonFilterClause}
    ORDER BY p.timestamp, p.id;";

    string neighbourSql = $@"
    SELECT
        id, session_id, lat, lon,
        network, band, pci, rsrp, rsrq, sinr, m_alpha_long,
        CAST(NULLIF(dl_tpt, '') AS DECIMAL(12,4)) AS dl_tpt,
        CAST(NULLIF(ul_tpt, '') AS DECIMAL(12,4)) AS ul_tpt
    FROM tbl_network_log_neighbour
    WHERE session_id IN ({sessionCsv})
      AND (
            network LIKE '%5G%' OR network LIKE '%NR%'
            OR network LIKE '%4G%' OR network LIKE '%LTE%'
            OR network LIKE '%2G%' OR network LIKE '%GSM%'
            OR network LIKE '%EDGE%' OR network LIKE '%GPRS%'
      );";

    // ================= 4. RAW ADO.NET READ =================
    var data = new List<LTE5GNeighbourDto>();
    const int N78NeighbourCommandTimeoutSeconds = 300;

    var conn = db.Database.GetDbConnection();
    bool shouldClose = false;
    try
    {
        if (conn.State != System.Data.ConnectionState.Open)
        {
            await conn.OpenAsync();
            shouldClose = true;
        }

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = primarySql;
        cmd.CommandTimeout = N78NeighbourCommandTimeoutSeconds;
        if (!string.IsNullOrWhiteSpace(projectPolygonWkt))
        {
            AddParameter(cmd, "@projectPolygonWkt", projectPolygonWkt);
        }

        var primaryRows = new List<LTE5GNeighbourDto>();
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                primaryRows.Add(new LTE5GNeighbourDto
                {
                    id           = reader.IsDBNull(0)  ? 0 : reader.GetInt32(0),
                    session_id   = reader.IsDBNull(1)  ? 0 : reader.GetInt32(1),
                    timestamp    = reader.IsDBNull(2)  ? default : reader.GetDateTime(2),
                    lat          = reader.IsDBNull(3)  ? 0d : Convert.ToDouble(reader.GetValue(3)),
                    lon          = reader.IsDBNull(4)  ? 0d : Convert.ToDouble(reader.GetValue(4)),
                    indoor_outdoor = reader.IsDBNull(5) ? null : reader.GetString(5),
                    provider       = reader.IsDBNull(6) ? null : reader.GetString(6),

                    // --- Primary KPIs (float? in DB -> double? in DTO) ---
                    primary_network = reader.IsDBNull(7)  ? null : reader.GetString(7),
                    primary_band    = reader.IsDBNull(8)  ? null : reader.GetString(8),
                    primary_pci     = reader.IsDBNull(9)  ? null : reader.GetString(9),
                    primary_rsrp    = reader.IsDBNull(10) ? null : (double?)Convert.ToDouble(reader.GetValue(10)),
                    primary_rsrq    = reader.IsDBNull(11) ? null : (double?)Convert.ToDouble(reader.GetValue(11)),
                    primary_sinr    = reader.IsDBNull(12) ? null : (double?)Convert.ToDouble(reader.GetValue(12)),
                    mos             = reader.IsDBNull(13) ? null : (double?)Convert.ToDouble(reader.GetValue(13)),

                    dl_tpt = reader.IsDBNull(14) ? null : (decimal?)Convert.ToDecimal(reader.GetValue(14)),
                    ul_tpt = reader.IsDBNull(15) ? null : (decimal?)Convert.ToDecimal(reader.GetValue(15)),
                });
            }
        }

        var neighboursByLocation = new Dictionary<string, List<LTE5GNeighbourDto>>(StringComparer.Ordinal);
        await using var neighbourCmd = conn.CreateCommand();
        neighbourCmd.CommandText = neighbourSql;
        neighbourCmd.CommandTimeout = N78NeighbourCommandTimeoutSeconds;
        await using (var neighbourReader = await neighbourCmd.ExecuteReaderAsync())
        {
            while (await neighbourReader.ReadAsync())
            {
                var row = new LTE5GNeighbourDto
                {
                    id = neighbourReader.IsDBNull(0) ? 0 : neighbourReader.GetInt32(0),
                    session_id = neighbourReader.IsDBNull(1) ? 0 : neighbourReader.GetInt32(1),
                    lat = neighbourReader.IsDBNull(2) ? 0d : Convert.ToDouble(neighbourReader.GetValue(2)),
                    lon = neighbourReader.IsDBNull(3) ? 0d : Convert.ToDouble(neighbourReader.GetValue(3)),
                    neighbour_network = neighbourReader.IsDBNull(4) ? null : neighbourReader.GetString(4),
                    neighbour_band = neighbourReader.IsDBNull(5) ? null : neighbourReader.GetString(5),
                    neighbour_pci = neighbourReader.IsDBNull(6) ? null : neighbourReader.GetString(6),
                    neighbour_rsrp = neighbourReader.IsDBNull(7) ? null : (double?)Convert.ToDouble(neighbourReader.GetValue(7)),
                    neighbour_rsrq = neighbourReader.IsDBNull(8) ? null : (double?)Convert.ToDouble(neighbourReader.GetValue(8)),
                    neighbour_sinr = neighbourReader.IsDBNull(9) ? null : (double?)Convert.ToDouble(neighbourReader.GetValue(9)),
                    neighbour_provider = neighbourReader.IsDBNull(10) ? null : neighbourReader.GetString(10),
                    neighbour_dl_tpt = neighbourReader.IsDBNull(11) ? null : (decimal?)Convert.ToDecimal(neighbourReader.GetValue(11)),
                    neighbour_ul_tpt = neighbourReader.IsDBNull(12) ? null : (decimal?)Convert.ToDecimal(neighbourReader.GetValue(12)),
                };

                var key = BuildN78LocationKey(row.session_id, row.lat, row.lon);
                if (!neighboursByLocation.TryGetValue(key, out var list))
                {
                    list = new List<LTE5GNeighbourDto>();
                    neighboursByLocation[key] = list;
                }
                list.Add(row);
            }
        }

        foreach (var primary in primaryRows)
        {
            var key = BuildN78LocationKey(primary.session_id, primary.lat, primary.lon);
            if (!neighboursByLocation.TryGetValue(key, out var neighbours))
                continue;

            var primaryTech = ResolveN78Tech(primary.primary_network);
            var best = neighbours
                .Where(n => IsN78TechPair(primaryTech, ResolveN78Tech(n.neighbour_network)))
                .OrderByDescending(n => n.neighbour_rsrp ?? double.NegativeInfinity)
                .ThenBy(n => n.id)
                .FirstOrDefault();

            if (best == null)
                continue;

            primary.neighbour_network = best.neighbour_network;
            primary.neighbour_band = best.neighbour_band;
            primary.neighbour_pci = best.neighbour_pci;
            primary.neighbour_rsrp = best.neighbour_rsrp;
            primary.neighbour_rsrq = best.neighbour_rsrq;
            primary.neighbour_sinr = best.neighbour_sinr;
            primary.neighbour_provider = best.neighbour_provider;
            primary.neighbour_dl_tpt = best.neighbour_dl_tpt;
            primary.neighbour_ul_tpt = best.neighbour_ul_tpt;
            data.Add(primary);
        }
    }
    finally
    {
        if (shouldClose && conn.State == System.Data.ConnectionState.Open)
            await conn.CloseAsync();
    }

    // ================= 5. REDIS WRITE =================
    if (_redis != null && _redis.IsConnected)
    {
        try { await _redis.SetObjectAsync(cacheKey, data, ttlSeconds: 300); }
        catch { /* best-effort cache Ã¢â‚¬â€ don't fail the request */ }
    }

    Response.Headers["X-Cache"] = "MISS";

    return Ok(new
    {
        Status = 1,
        Cached = false,
        SessionCount = parsedIds.Count,
        RecordCount = data.Count,
        Data = data
    });
}

[HttpPost("GetHandoverTargetObservations")]
public async Task<IActionResult> GetHandoverTargetObservations(
    [FromBody] HandoverTargetObservationRequest request)
{
    if (request == null)
        return BadRequest(new { Status = 0, Message = "Request body is required" });

    var allowedSessionIds = (request.session_ids ?? new List<long>())
        .Where(id => id > 0)
        .Distinct()
        .Take(100)
        .ToHashSet();
    if (allowedSessionIds.Count == 0)
        return BadRequest(new { Status = 0, Message = "At least one valid session_id is required" });

    var transitions = (request.transitions ?? new List<HandoverTargetObservationQuery>())
        .Where(item =>
            item != null &&
            allowedSessionIds.Contains(item.session_id) &&
            item.timestamp != default &&
            !string.IsNullOrWhiteSpace(item.target_pci))
        .GroupBy(item => string.IsNullOrWhiteSpace(item.observation_key)
            ? $"{item.session_id}|{item.timestamp:O}|{item.source_pci}|{item.target_pci}|{item.target_earfcn}"
            : item.observation_key.Trim(), StringComparer.Ordinal)
        .Select(group => group.First())
        .Take(5000)
        .ToList();

    if (transitions.Count == 0)
        return Ok(new { Status = 1, Cached = false, RecordCount = 0, Data = new List<HandoverTargetObservationResult>() });

    var lookbackSeconds = Math.Clamp(request.lookback_seconds, 5, 300);
    var lookaheadSeconds = Math.Clamp(request.lookahead_seconds, 5, 300);
    var canonicalRequest = string.Join(";", transitions
        .OrderBy(item => item.observation_key, StringComparer.Ordinal)
        .Select(item => string.Create(
            CultureInfo.InvariantCulture,
            $"{item.observation_key}|{item.session_id}|{item.timestamp.ToUniversalTime():O}|{item.source_pci?.Trim()}|{item.target_pci.Trim()}|{item.source_earfcn?.Trim()}|{item.target_earfcn?.Trim()}")));
    var requestHash = Convert.ToHexString(
        System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(canonicalRequest)))
        .ToLowerInvariant();
    var projectKey = request.project_id.HasValue && request.project_id.Value > 0
        ? request.project_id.Value.ToString(CultureInfo.InvariantCulture)
        : "no_project";
    var cacheKey = $"handover_target_observations:v4:{GetProjectListCacheScope()}:project:{projectKey}:lookback:{lookbackSeconds}:lookahead:{lookaheadSeconds}:{requestHash}";

    if (_redis?.IsConnected == true)
    {
        try
        {
            var cached = await _redis.GetObjectAsync<List<HandoverTargetObservationResult>>(cacheKey);
            if (cached != null)
            {
                Response.Headers["X-Cache"] = "HIT";
                return Ok(new
                {
                    Status = 1,
                    Cached = true,
                    RecordCount = cached.Count,
                    Data = cached
                });
            }
        }
        catch
        {
            // Redis is best effort; calculate from the database below.
        }
    }

    var minTimestamp = transitions.Min(item => item.timestamp).AddSeconds(-lookbackSeconds);
    var maxTimestamp = transitions.Max(item => item.timestamp).AddSeconds(lookaheadSeconds);
    var relevantPcis = transitions
        .SelectMany(item => new[] { item.source_pci?.Trim(), item.target_pci?.Trim() })
        .Where(value => !string.IsNullOrWhiteSpace(value))
        .Select(value => value!)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();
    var sessionIds = transitions.Select(item => item.session_id).Distinct().ToList();
    var sessionParameters = sessionIds.Select((_, index) => $"@handoverSid{index}").ToList();
    var pciParameters = relevantPcis.Select((_, index) => $"@handoverPci{index}").ToList();
    var projectPolygonWkt = await ResolveProjectFilterWktAsync(request.project_id);
    var neighbourPolygonClause = !string.IsNullOrWhiteSpace(projectPolygonWkt)
        ? "AND n.lat IS NOT NULL AND n.lon IS NOT NULL AND ST_Contains(ST_GeomFromText(@handoverProjectPolygonWkt, 4326), ST_SRID(POINT(n.lon, n.lat), 4326))"
        : string.Empty;
    var primaryPolygonClause = !string.IsNullOrWhiteSpace(projectPolygonWkt)
        ? "AND p.lat IS NOT NULL AND p.lon IS NOT NULL AND ST_Contains(ST_GeomFromText(@handoverProjectPolygonWkt, 4326), ST_SRID(POINT(p.lon, p.lat), 4326))"
        : string.Empty;

    var sql = $@"
        SELECT
            'neighbour' AS row_kind,
            n.session_id,
            n.timestamp,
            n.pci,
            n.earfcn,
            n.rsrp,
            n.rsrq,
            n.sinr,
            n.nodeb_id,
            n.cell_id,
            n.lat,
            n.lon
        FROM tbl_network_log_neighbour n
        WHERE n.session_id IN ({string.Join(",", sessionParameters)})
          AND n.timestamp >= @handoverMinTimestamp
          AND n.timestamp <= @handoverMaxTimestamp
          AND TRIM(n.pci) IN ({string.Join(",", pciParameters)})
          AND UPPER(TRIM(COALESCE(n.`primary`, ''))) IN ('NO', 'N', 'FALSE', '0')
          {neighbourPolygonClause}

        UNION ALL

        SELECT
            'primary' AS row_kind,
            p.session_id,
            p.timestamp,
            p.pci,
            p.earfcn,
            NULL AS rsrp,
            NULL AS rsrq,
            NULL AS sinr,
            NULL AS nodeb_id,
            NULL AS cell_id,
            p.lat,
            p.lon
        FROM tbl_network_log p
        WHERE p.session_id IN ({string.Join(",", sessionParameters)})
          AND p.timestamp >= @handoverMinTimestamp
          AND p.timestamp <= @handoverMaxTimestamp
          AND TRIM(p.pci) IN ({string.Join(",", pciParameters)})
          AND UPPER(TRIM(COALESCE(p.`primary`, ''))) IN ('YES', 'Y', 'TRUE', '1')
          {primaryPolygonClause}

        ORDER BY session_id, timestamp;";

    var candidates = new List<HandoverNeighbourCandidate>();
    var primaryCandidates = new List<HandoverPrimaryCandidate>();
    var connection = db.Database.GetDbConnection();
    var shouldClose = false;
    try
    {
        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync();
            shouldClose = true;
        }

        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 300;
        for (var index = 0; index < sessionIds.Count; index++)
            AddParameter(command, sessionParameters[index], sessionIds[index]);
        for (var index = 0; index < relevantPcis.Count; index++)
            AddParameter(command, pciParameters[index], relevantPcis[index]);
        AddParameter(command, "@handoverMinTimestamp", minTimestamp);
        AddParameter(command, "@handoverMaxTimestamp", maxTimestamp);
        if (!string.IsNullOrWhiteSpace(projectPolygonWkt))
            AddParameter(command, "@handoverProjectPolygonWkt", projectPolygonWkt);

        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            if (reader.IsDBNull(0) || reader.IsDBNull(1) || reader.IsDBNull(2) || reader.IsDBNull(3))
                continue;

            var rowKind = Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture) ?? "";
            var sessionId = Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture);
            var timestamp = reader.GetDateTime(2);
            var pci = Convert.ToString(reader.GetValue(3), CultureInfo.InvariantCulture)?.Trim() ?? "";
            var earfcn = reader.IsDBNull(4) ? "" : Convert.ToString(reader.GetValue(4), CultureInfo.InvariantCulture)?.Trim() ?? "";
            double? lat = reader.IsDBNull(10) ? null : Convert.ToDouble(reader.GetValue(10), CultureInfo.InvariantCulture);
            double? lon = reader.IsDBNull(11) ? null : Convert.ToDouble(reader.GetValue(11), CultureInfo.InvariantCulture);

            if (string.Equals(rowKind, "primary", StringComparison.OrdinalIgnoreCase))
            {
                primaryCandidates.Add(new HandoverPrimaryCandidate
                {
                    session_id = sessionId,
                    timestamp = timestamp,
                    pci = pci,
                    earfcn = earfcn,
                    lat = lat,
                    lon = lon,
                });
                continue;
            }

            candidates.Add(new HandoverNeighbourCandidate
            {
                session_id = sessionId,
                timestamp = timestamp,
                pci = pci,
                earfcn = earfcn,
                rsrp = reader.IsDBNull(5) ? null : Convert.ToDouble(reader.GetValue(5), CultureInfo.InvariantCulture),
                rsrq = reader.IsDBNull(6) ? null : Convert.ToDouble(reader.GetValue(6), CultureInfo.InvariantCulture),
                sinr = reader.IsDBNull(7) ? null : Convert.ToDouble(reader.GetValue(7), CultureInfo.InvariantCulture),
                nodeb_id = reader.IsDBNull(8) ? "" : Convert.ToString(reader.GetValue(8), CultureInfo.InvariantCulture)?.Trim() ?? "",
                cell_id = reader.IsDBNull(9) ? "" : Convert.ToString(reader.GetValue(9), CultureInfo.InvariantCulture)?.Trim() ?? "",
                lat = lat,
                lon = lon,
            });
        }
    }
    finally
    {
        if (shouldClose && connection.State == ConnectionState.Open)
            await connection.CloseAsync();
    }

    var candidatesBySessionAndPci = candidates
        .GroupBy(item => $"{item.session_id}|{item.pci}", StringComparer.OrdinalIgnoreCase)
        .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.OrdinalIgnoreCase);
    var primariesBySessionAndPci = primaryCandidates
        .GroupBy(item => $"{item.session_id}|{item.pci}", StringComparer.OrdinalIgnoreCase)
        .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.OrdinalIgnoreCase);
    var results = new List<HandoverTargetObservationResult>(transitions.Count);

    static bool IsSameRadioSample(
        HandoverNeighbourCandidate neighbour,
        HandoverPrimaryCandidate primary)
    {
        var timestampMatches = Math.Abs((neighbour.timestamp - primary.timestamp).TotalSeconds) <= 1;
        var locationMatches =
            neighbour.lat.HasValue && neighbour.lon.HasValue &&
            primary.lat.HasValue && primary.lon.HasValue &&
            Math.Abs(neighbour.lat.Value - primary.lat.Value) <= 0.00001 &&
            Math.Abs(neighbour.lon.Value - primary.lon.Value) <= 0.00001;
        return timestampMatches || locationMatches;
    }

    foreach (var transition in transitions)
    {
        var observationKey = string.IsNullOrWhiteSpace(transition.observation_key)
            ? $"{transition.session_id}|{transition.timestamp:O}|{transition.source_pci}|{transition.target_pci}|{transition.target_earfcn}"
            : transition.observation_key.Trim();
        var forwardLookupKey = $"{transition.session_id}|{transition.target_pci.Trim()}";
        var sourcePrimaryLookupKey = $"{transition.session_id}|{transition.source_pci?.Trim()}";
        HandoverNeighbourCandidate? forwardObserved = null;
        if (
            !string.IsNullOrWhiteSpace(transition.source_pci) &&
            candidatesBySessionAndPci.TryGetValue(forwardLookupKey, out var forwardCandidates) &&
            primariesBySessionAndPci.TryGetValue(sourcePrimaryLookupKey, out var sourcePrimaryCandidates)
        )
        {
            var windowStart = transition.timestamp.AddSeconds(-lookbackSeconds);
            var matchingSourcePrimaries = sourcePrimaryCandidates
                .Where(item => item.timestamp >= windowStart && item.timestamp <= transition.timestamp)
                .Where(item =>
                    string.IsNullOrWhiteSpace(transition.source_earfcn) ||
                    string.IsNullOrWhiteSpace(item.earfcn) ||
                    string.Equals(item.earfcn, transition.source_earfcn.Trim(), StringComparison.OrdinalIgnoreCase))
                .ToList();
            forwardObserved = forwardCandidates
                .Where(item => item.timestamp >= windowStart && item.timestamp <= transition.timestamp)
                .Where(item =>
                    string.IsNullOrWhiteSpace(transition.target_earfcn) ||
                    string.IsNullOrWhiteSpace(item.earfcn) ||
                    string.Equals(item.earfcn, transition.target_earfcn.Trim(), StringComparison.OrdinalIgnoreCase))
                .Where(item => matchingSourcePrimaries.Any(primary => IsSameRadioSample(item, primary)))
                .OrderByDescending(item => item.timestamp)
                .ThenByDescending(item => item.rsrp ?? double.NegativeInfinity)
                .FirstOrDefault();
        }

        var reverseLookupKey = $"{transition.session_id}|{transition.source_pci?.Trim()}";
        var targetPrimaryLookupKey = $"{transition.session_id}|{transition.target_pci.Trim()}";
        HandoverNeighbourCandidate? reverseObserved = null;
        if (
            !string.IsNullOrWhiteSpace(transition.source_pci) &&
            candidatesBySessionAndPci.TryGetValue(reverseLookupKey, out var reverseCandidates) &&
            primariesBySessionAndPci.TryGetValue(targetPrimaryLookupKey, out var targetPrimaryCandidates)
        )
        {
            var windowEnd = transition.timestamp.AddSeconds(lookaheadSeconds);
            var matchingTargetPrimaries = targetPrimaryCandidates
                .Where(item => item.timestamp >= transition.timestamp && item.timestamp <= windowEnd)
                .Where(item =>
                    string.IsNullOrWhiteSpace(transition.target_earfcn) ||
                    string.IsNullOrWhiteSpace(item.earfcn) ||
                    string.Equals(item.earfcn, transition.target_earfcn.Trim(), StringComparison.OrdinalIgnoreCase))
                .ToList();
            reverseObserved = reverseCandidates
                .Where(item => item.timestamp >= transition.timestamp && item.timestamp <= windowEnd)
                .Where(item =>
                    string.IsNullOrWhiteSpace(transition.source_earfcn) ||
                    string.IsNullOrWhiteSpace(item.earfcn) ||
                    string.Equals(item.earfcn, transition.source_earfcn.Trim(), StringComparison.OrdinalIgnoreCase))
                .Where(item => matchingTargetPrimaries.Any(primary => IsSameRadioSample(item, primary)))
                .OrderBy(item => item.timestamp)
                .ThenByDescending(item => item.rsrp ?? double.NegativeInfinity)
                .FirstOrDefault();
        }

        var forwardFound = forwardObserved != null;
        var reverseFound = reverseObserved != null;
        var neighbourRelation = forwardFound && reverseFound
            ? "two_way"
            : forwardFound || reverseFound
                ? "one_way"
                : "not_observed";
        var observedDirection = forwardFound && reverseFound
            ? "both"
            : forwardFound
                ? "source_to_target"
                : reverseFound
                    ? "target_to_source"
                    : "none";

        results.Add(new HandoverTargetObservationResult
        {
            observation_key = observationKey,
            observed = forwardFound,
            forward_observed = forwardFound,
            reverse_observed = reverseFound,
            neighbour_relation = neighbourRelation,
            observed_direction = observedDirection,
            observed_at = forwardObserved?.timestamp,
            reverse_observed_at = reverseObserved?.timestamp,
            rsrp = forwardObserved?.rsrp,
            forward_neighbour_rsrp = forwardObserved?.rsrp,
            reverse_neighbour_rsrp = reverseObserved?.rsrp,
            rsrq = forwardObserved?.rsrq,
            sinr = forwardObserved?.sinr,
            pci = forwardObserved?.pci ?? transition.target_pci.Trim(),
            earfcn = forwardObserved?.earfcn ?? transition.target_earfcn?.Trim() ?? "",
            nodeb_id = forwardObserved?.nodeb_id ?? "",
            cell_id = forwardObserved?.cell_id ?? "",
        });
    }

    if (_redis?.IsConnected == true)
    {
        try
        {
            await _redis.SetObjectAsync(cacheKey, results, ttlSeconds: 300);
        }
        catch
        {
            // Best-effort cache only.
        }
    }

    Response.Headers["X-Cache"] = "MISS";
    return Ok(new
    {
        Status = 1,
        Cached = false,
        RecordCount = results.Count,
        CandidateCount = candidates.Count,
        Data = results
    });
}

private static string BuildN78LocationKey(int sessionId, double lat, double lon)
{
    return string.Create(
        CultureInfo.InvariantCulture,
        $"{sessionId}|{lat:R}|{lon:R}");
}

private static string ResolveN78Tech(string? network)
{
    var value = network?.Trim().ToUpperInvariant() ?? "";
    if (value.Contains("5G") || value.Contains("NR"))
        return "5G";
    if (value.Contains("4G") || value.Contains("LTE"))
        return "4G";
    if (value.Contains("2G") || value.Contains("GSM") || value.Contains("EDGE") || value.Contains("GPRS"))
        return "2G";
    return "";
}

private static bool IsN78TechPair(string primaryTech, string neighbourTech)
{
    return !string.IsNullOrWhiteSpace(primaryTech)
        && !string.IsNullOrWhiteSpace(neighbourTech)
        && !string.Equals(primaryTech, neighbourTech, StringComparison.OrdinalIgnoreCase);
}


// [HttpGet("Get4GWith5GNeighbours")]
// public async Task<IActionResult> Get4GWith5GNeighbours([FromQuery] string session_ids)
// {
//     // ================= VALIDATION =================
//     if (string.IsNullOrWhiteSpace(session_ids))
//         return BadRequest(new { Status = 0, Message = "session_ids are required" });

//     var parsedIds = session_ids
//         .Split(',', StringSplitOptions.RemoveEmptyEntries)
//         .Select(x => int.TryParse(x.Trim(), out var v) ? v : 0)
//         .Where(v => v > 0)
//         .Distinct()
//         .ToList();

//     if (parsedIds.Count == 0)
//         return BadRequest(new { Status = 0, Message = "No valid session_ids" });

//     string sessionCsv = string.Join(",", parsedIds);
//     string cacheKey = $"4g_5g_neighbour_v2:{sessionCsv}";

//     // ================= REDIS READ =================
//     if (_redis != null && _redis.IsConnected)
//     {
//         try
//         {
//             var cached = await _redis.GetObjectAsync<List<LTE5GNeighbourDto>>(cacheKey);
//             if (cached != null)
//             {
//                 Response.Headers["X-Cache"] = "HIT";
//                 return Ok(new
//                 {
//                     Status = 1,
//                     Cached = true,
//                     SessionCount = parsedIds.Count,
//                     RecordCount = cached.Count,
//                     Data = cached
//                 });
//             }
//         }
//         catch { }
//     }

//     // ================= YOUR FAST WORKING SQL =================
//     var sql = $@"
//         SELECT 
//             p.id,
//             p.session_id,
//             p.timestamp,
//             p.lat,
//             p.lon,
//             p.indoor_outdoor,
//             p.network AS primary_network,
//             p.band AS primary_band,
//             p.rsrp AS primary_rsrp,
//             p.rsrq AS primary_rsrq,
//             p.sinr AS primary_sinr,
//             p.pci AS primary_pci,
//             p.m_alpha_long AS provider,
//             p.mos,
//             CAST(NULLIF(p.dl_tpt, '') AS DECIMAL(12,4)) AS dl_tpt,
//             CAST(NULLIF(p.ul_tpt, '') AS DECIMAL(12,4)) AS ul_tpt,
//             n.band AS neighbour_band,
//             n.rsrp AS neighbour_rsrp,
//             n.rsrq AS neighbour_rsrq,
//             n.pci AS neighbour_pci
//         FROM tbl_network_log p
//         INNER JOIN tbl_network_log_neighbour n 
//             ON p.lat = n.lat
//             AND p.lon = n.lon
//             AND p.session_id = n.session_id
//         WHERE 
//             p.network IN ('LTE', '4G', 'LTE-A', 'LTE+', 'LTE_CA')
//             AND n.band IN (
//                 'n1', 'n3', 'n5', 'n7', 'n8', 'n20', 'n28',
//                 'n38', 'n40', 'n41', 'n66', 'n71', 
//                 'n77', 'n78', 'n79',
//                 'N1', 'N3', 'N5', 'N7', 'N8', 'N20', 'N28',
//                 'N38', 'N40', 'N41', 'N66', 'N71',
//                 'N77', 'N78', 'N79'
//             )
//             AND p.session_id IN ({sessionCsv})
//             AND p.lat IS NOT NULL 
//             AND p.lon IS NOT NULL
//         ORDER BY p.session_id, p.timestamp;
//     ";

//     // ================= DB EXECUTION =================
//     var data = await db.LTE5GNeighbourDto
//         .FromSqlRaw(sql)
//         .AsNoTracking()
//         .ToListAsync();

//     // ================= REDIS WRITE =================
//     if (_redis != null && _redis.IsConnected)
//     {
//         try
//         {
//             await _redis.SetObjectAsync(cacheKey, data, ttlSeconds: 300);
//         }
//         catch { }
//     }

//     Response.Headers["X-Cache"] = "MISS";

//     return Ok(new
//     {
//         Status = 1,
//         Cached = false,
//         SessionCount = parsedIds.Count,
//         RecordCount = data.Count,
//         Data = data
//     });
// }









[HttpGet, Route("GetProviderWiseVolume")]
public async Task<JsonResult> GetProviderWiseVolume([FromQuery] MapFilter filters)
{
    string sessionIdsParam = HttpContext.Request.Query["session_ids"].ToString();
    if (string.IsNullOrWhiteSpace(sessionIdsParam))
        return Json(new { status = 0, message = "Invalid session_id" });

    var sessionIds = _networkLogData.ParseSessionIds(sessionIdsParam).ToList();

    if (!sessionIds.Any())
        return Json(new { status = 0, message = "Invalid session_id" });

    try
    {
        var cacheKey = BuildMapViewCacheKey(
            "provider-wise-volume-v19",
            sessionIdsParam,
            filters?.StartDate,
            filters?.EndDate,
            filters?.NetworkType ?? "all",
            filters?.project_id?.ToString(CultureInfo.InvariantCulture) ?? "no_project");
        var cached = await TryGetMapViewCacheAsync<object>(cacheKey);
        if (cached != null)
            return Json(cached);

        string? providerNormalized = _networkLogData.NormalizeProvider(filters?.NetworkType);
        var networkLogFilters = new MapFilter1
        {
            session_ids = sessionIdsParam,
            NetworkType = "ALL",
            StartDate = filters?.StartDate,
            EndDate = filters?.EndDate,
            project_id = filters?.project_id
        };
        var (whereClause, parameters) = await BuildSqlWhereAsync(sessionIds, providerNormalized, networkLogFilters);

        using var conn = db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync();

        string sql = $@"
WITH base_logs AS (
    SELECT
        id,
        session_id,
        COALESCE(NULLIF(TRIM(m_alpha_long), ''), NULLIF(TRIM(m_alpha_short), '')) AS provider,
        CASE
            WHEN UPPER(TRIM(COALESCE(network, ''))) = '4G(LTE-ANCHOR NSA)'
              OR UPPER(COALESCE(network, '')) LIKE '%LTE ANCHOR%'
              OR UPPER(COALESCE(network, '')) LIKE '%LTE-ANCHOR%'
              OR UPPER(COALESCE(network, '')) LIKE '%LTE_ANCHOR%'
              OR UPPER(COALESCE(network, '')) LIKE '%LTE ANCHORE%'
              OR UPPER(COALESCE(network, '')) LIKE '%LTE-ANCHORE%'
              OR UPPER(COALESCE(network, '')) LIKE '%LTE_ANCHORE%' THEN '4G(LTE-ANCHOR NSA)'
            WHEN (
                    UPPER(CONCAT_WS(' ', COALESCE(network, ''), COALESCE(band, ''))) LIKE '%5G%'
                 OR UPPER(TRIM(COALESCE(network, ''))) LIKE '%NR NSA%'
                 OR UPPER(TRIM(COALESCE(network, ''))) LIKE '%NR SA%'
                 OR UPPER(TRIM(COALESCE(network, ''))) LIKE '%NR-CA%'
                 OR UPPER(TRIM(COALESCE(network, ''))) LIKE '%NR-DC%'
                 OR UPPER(TRIM(COALESCE(network, ''))) LIKE '%VONR%'
                 OR UPPER(COALESCE(network, '')) LIKE '%ENDC%'
                 OR UPPER(COALESCE(network, '')) LIKE '%EN-DC%'
                 OR UPPER(COALESCE(network, '')) LIKE '%NSA%'
                 OR UPPER(CONCAT_WS(' ', COALESCE(network, ''), COALESCE(band, ''))) LIKE '%NRARFCN%'
                 OR UPPER(CONCAT_WS(' ', COALESCE(network, ''), COALESCE(band, ''))) LIKE '%MNR%'
                 OR UPPER(CONCAT_WS(' ', COALESCE(network, ''), COALESCE(band, ''))) LIKE '%NCI%'
                 OR UPPER(CONCAT_WS(' ', COALESCE(network, ''), COALESCE(band, ''))) REGEXP '(^|[^A-Z0-9])NR([^A-Z0-9]|$)'
                 OR UPPER(CONCAT_WS(' ', COALESCE(network, ''), COALESCE(band, ''))) REGEXP '(^|[^A-Z0-9])N[0-9]{{1,3}}([^A-Z0-9]|$)'
                 OR UPPER(TRIM(COALESCE(network, ''))) = 'SA'
                 OR UPPER(TRIM(COALESCE(network, ''))) LIKE '% SA%'
                ) THEN '5G'
            WHEN UPPER(TRIM(COALESCE(network, ''))) LIKE '%4G%'
              OR UPPER(TRIM(COALESCE(network, ''))) LIKE '%LTE%'
              OR UPPER(TRIM(COALESCE(network, ''))) LIKE '%LTE-A%'
              OR UPPER(TRIM(COALESCE(network, ''))) LIKE '%LTE A%'
              OR UPPER(TRIM(COALESCE(network, ''))) LIKE '%LTE CA%'
              OR UPPER(TRIM(COALESCE(network, ''))) LIKE '%VOLTE%'
              OR UPPER(TRIM(COALESCE(network, ''))) LIKE '%NB-IOT%'
              OR UPPER(TRIM(COALESCE(network, ''))) LIKE '%LTE-M%' THEN '4G'
            WHEN UPPER(TRIM(COALESCE(network, ''))) LIKE '%3G%'
              OR UPPER(TRIM(COALESCE(network, ''))) LIKE '%WCDMA%'
              OR UPPER(TRIM(COALESCE(network, ''))) LIKE '%UMTS%'
              OR UPPER(TRIM(COALESCE(network, ''))) LIKE '%HSPA%'
              OR UPPER(TRIM(COALESCE(network, ''))) LIKE '%DC-HSPA+%' THEN '3G'
            WHEN UPPER(TRIM(COALESCE(network, ''))) LIKE '%2G%'
              OR UPPER(TRIM(COALESCE(network, ''))) LIKE '%GSM%'
              OR UPPER(TRIM(COALESCE(network, ''))) LIKE '%EDGE%'
              OR UPPER(TRIM(COALESCE(network, ''))) LIKE '%GPRS%' THEN '2G'
            ELSE 'Unknown'
        END AS tech,
        timestamp,
        CASE
            WHEN total_rx_kb IS NOT NULL
              AND TRIM(CAST(total_rx_kb AS CHAR)) REGEXP '^[0-9]+(\\.[0-9]+)?$'
            THEN CAST(total_rx_kb AS DECIMAL(18,4))
            ELSE NULL
        END AS rx_counter_bytes,
        CASE
            WHEN total_tx_kb IS NOT NULL
              AND TRIM(CAST(total_tx_kb AS CHAR)) REGEXP '^[0-9]+(\\.[0-9]+)?$'
            THEN CAST(total_tx_kb AS DECIMAL(18,4))
            ELSE NULL
        END AS tx_counter_bytes,
        CASE
            WHEN dl_tpt IS NOT NULL
              AND TRIM(CAST(dl_tpt AS CHAR)) REGEXP '^-?[0-9]+(\\.[0-9]+)?$'
            THEN CAST(dl_tpt AS DECIMAL(18,4))
            ELSE NULL
        END AS dl_tpt_mbps,
        CASE
            WHEN ul_tpt IS NOT NULL
              AND TRIM(CAST(ul_tpt AS CHAR)) REGEXP '^-?[0-9]+(\\.[0-9]+)?$'
            THEN CAST(ul_tpt AS DECIMAL(18,4))
            ELSE NULL
        END AS ul_tpt_mbps
    FROM tbl_network_log
    WHERE {whereClause}
),
filtered_logs AS (
    SELECT *
    FROM base_logs
    WHERE provider IS NOT NULL
      AND TRIM(provider) <> ''
      AND LOWER(TRIM(provider)) <> 'unknown'
      AND tech <> 'Unknown'
),
ordered_logs AS (
    SELECT
        id,
        session_id,
        provider,
        tech,
        timestamp,
        dl_tpt_mbps,
        ul_tpt_mbps,
        rx_counter_bytes,
        tx_counter_bytes,
        LAG(rx_counter_bytes) OVER (
            PARTITION BY session_id, provider, tech
            ORDER BY timestamp, id
        ) AS prev_rx_counter_bytes,
        LAG(tx_counter_bytes) OVER (
            PARTITION BY session_id, provider, tech
            ORDER BY timestamp, id
        ) AS prev_tx_counter_bytes,
        UNIX_TIMESTAMP(timestamp)
        - UNIX_TIMESTAMP(
            LAG(timestamp) OVER (
                PARTITION BY session_id, provider, tech
                ORDER BY timestamp, id
            )
        ) AS gap_sec
    FROM filtered_logs
),
ranked_logs AS (
    SELECT
        ordered_logs.*,
        CASE
            WHEN rx_counter_bytes IS NULL OR prev_rx_counter_bytes IS NULL THEN 0
            WHEN rx_counter_bytes >= prev_rx_counter_bytes THEN rx_counter_bytes - prev_rx_counter_bytes
            ELSE 0
        END AS rx_delta_bytes,
        CASE
            WHEN tx_counter_bytes IS NULL OR prev_tx_counter_bytes IS NULL THEN 0
            WHEN tx_counter_bytes >= prev_tx_counter_bytes THEN tx_counter_bytes - prev_tx_counter_bytes
            ELSE 0
        END AS tx_delta_bytes,
        ROW_NUMBER() OVER (
            PARTITION BY session_id, provider, tech
            ORDER BY CASE WHEN NULLIF(dl_tpt_mbps, 0) IS NULL THEN 1 ELSE 0 END, dl_tpt_mbps
        ) AS dl_rn,
        COUNT(NULLIF(dl_tpt_mbps, 0)) OVER (
            PARTITION BY session_id, provider, tech
        ) AS dl_cnt,
        ROW_NUMBER() OVER (
            PARTITION BY session_id, provider, tech
            ORDER BY CASE WHEN NULLIF(ul_tpt_mbps, 0) IS NULL THEN 1 ELSE 0 END, ul_tpt_mbps
        ) AS ul_rn,
        COUNT(NULLIF(ul_tpt_mbps, 0)) OVER (
            PARTITION BY session_id, provider, tech
        ) AS ul_cnt
    FROM ordered_logs
)
SELECT
    rl.session_id,
    rl.provider,
    rl.tech,
    COUNT(*) AS sample_count,
    ROUND(COALESCE(SUM(rl.rx_delta_bytes), 0) / 1024 / 1024 / 1024, 2) AS dl_gb,
    ROUND(COALESCE(SUM(rl.tx_delta_bytes), 0) / 1024 / 1024 / 1024, 2) AS ul_gb,
    COALESCE(SUM(CASE WHEN rl.gap_sec > 0 AND rl.gap_sec <= 120 THEN rl.gap_sec ELSE 0 END), 0) AS duration_sec,
    ROUND(MIN(NULLIF(rl.dl_tpt_mbps, 0)), 3) AS min_dl_mbps,
    ROUND(MAX(NULLIF(rl.dl_tpt_mbps, 0)), 3) AS max_dl_mbps,
    ROUND(AVG(NULLIF(rl.dl_tpt_mbps, 0)), 3) AS avg_dl_mbps,
    ROUND(STDDEV_SAMP(NULLIF(rl.dl_tpt_mbps, 0)), 3) AS stddev_dl_mbps,
    ROUND(AVG(
        CASE
            WHEN rl.dl_cnt > 0
             AND rl.dl_rn IN (FLOOR((rl.dl_cnt + 1) / 2), FLOOR((rl.dl_cnt + 2) / 2))
            THEN NULLIF(rl.dl_tpt_mbps, 0)
            ELSE NULL
        END
    ), 3) AS median_dl_mbps,
    COUNT(DISTINCT NULLIF(rl.dl_tpt_mbps, 0)) AS distinct_dl_count,

    ROUND(MIN(NULLIF(rl.ul_tpt_mbps, 0)), 3) AS min_ul_mbps,
    ROUND(MAX(NULLIF(rl.ul_tpt_mbps, 0)), 3) AS max_ul_mbps,
    ROUND(AVG(NULLIF(rl.ul_tpt_mbps, 0)), 3) AS avg_ul_mbps,
    ROUND(STDDEV_SAMP(NULLIF(rl.ul_tpt_mbps, 0)), 3) AS stddev_ul_mbps,
    ROUND(AVG(
        CASE
            WHEN rl.ul_cnt > 0
             AND rl.ul_rn IN (FLOOR((rl.ul_cnt + 1) / 2), FLOOR((rl.ul_cnt + 2) / 2))
            THEN NULLIF(rl.ul_tpt_mbps, 0)
            ELSE NULL
        END
    ), 3) AS median_ul_mbps,
    COUNT(DISTINCT NULLIF(rl.ul_tpt_mbps, 0)) AS distinct_ul_count,
    MAX(rl.dl_cnt) AS dl_sample_count,
    MAX(rl.ul_cnt) AS ul_sample_count

FROM ranked_logs rl
GROUP BY rl.session_id, rl.provider, rl.tech;
";

        var summary = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);

        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;

        foreach (var p in parameters)
            _networkLogData.Add(cmd, p.Key, p.Value);

        using var rd = await cmd.ExecuteReaderAsync();
        while (await rd.ReadAsync())
{
    int sessionId = rd.GetInt32(0);
    
    // Fix: Handle potential DBNull for strings
    string provider = rd.IsDBNull(1) ? "unknown" : rd.GetString(1);
    string tech = rd.IsDBNull(2) ? "unknown" : rd.GetString(2);

    if (string.IsNullOrWhiteSpace(provider) ||
        provider.Equals("unknown", StringComparison.OrdinalIgnoreCase) ||
        string.IsNullOrWhiteSpace(tech) ||
        tech.Equals("unknown", StringComparison.OrdinalIgnoreCase))
    {
        continue;
    }

    int sampleCount = rd.IsDBNull(3) ? 0 : Convert.ToInt32(rd.GetValue(3));

    double dlGb = rd.IsDBNull(4) ? 0 : Convert.ToDouble(rd.GetValue(4));
    double ulGb = rd.IsDBNull(5) ? 0 : Convert.ToDouble(rd.GetValue(5));

    // Also verify your duration cast; if it's MySQL, it might be a Decimal/Double
    long duration = rd.IsDBNull(6) ? 0L : Convert.ToInt64(rd.GetValue(6));

    double minDlMbps = rd.IsDBNull(7) ? 0 : Convert.ToDouble(rd.GetValue(7));
    double maxDlMbps = rd.IsDBNull(8) ? 0 : Convert.ToDouble(rd.GetValue(8));
    double avgDlMbps = rd.IsDBNull(9) ? 0 : Convert.ToDouble(rd.GetValue(9));
    double stddevDlMbps = rd.IsDBNull(10) ? 0 : Convert.ToDouble(rd.GetValue(10));
    double medianDlMbps = rd.IsDBNull(11) ? 0 : Convert.ToDouble(rd.GetValue(11));
    int distinctDlCount = rd.IsDBNull(12) ? 0 : Convert.ToInt32(rd.GetValue(12));

    double minUlMbps = rd.IsDBNull(13) ? 0 : Convert.ToDouble(rd.GetValue(13));
    double maxUlMbps = rd.IsDBNull(14) ? 0 : Convert.ToDouble(rd.GetValue(14));
    double avgUlMbps = rd.IsDBNull(15) ? 0 : Convert.ToDouble(rd.GetValue(15));
    double stddevUlMbps = rd.IsDBNull(16) ? 0 : Convert.ToDouble(rd.GetValue(16));
    double medianUlMbps = rd.IsDBNull(17) ? 0 : Convert.ToDouble(rd.GetValue(17));
    int distinctUlCount = rd.IsDBNull(18) ? 0 : Convert.ToInt32(rd.GetValue(18));
    int dlSampleCount = rd.IsDBNull(19) ? 0 : Convert.ToInt32(rd.GetValue(19));
    int ulSampleCount = rd.IsDBNull(20) ? 0 : Convert.ToInt32(rd.GetValue(20));

            string sessionKey = sessionId.ToString();

            if (!summary.ContainsKey(sessionKey))
                summary[sessionKey] = new Dictionary<string, object>();

            var sessionDict = (Dictionary<string, object>)summary[sessionKey];

            if (!sessionDict.ContainsKey(provider))
                sessionDict[provider] = new Dictionary<string, object>();

            var providerDict = (Dictionary<string, object>)sessionDict[provider];

            providerDict[tech] = new
            {
                sample_count = sampleCount,
                dl_gb = dlGb,
                ul_gb = ulGb,
                duration_sec = duration,
                min_dl_mbps = minDlMbps,
                max_dl_mbps = maxDlMbps,
                avg_dl_mbps = avgDlMbps,
                stddev_dl_mbps = stddevDlMbps,
                median_dl_mbps = medianDlMbps,
                distinct_dl_count = distinctDlCount,
                dl_sample_count = dlSampleCount,
                is_constant_dl_tpt = sampleCount > 1 && distinctDlCount == 1,
                min_ul_mbps = minUlMbps,
                max_ul_mbps = maxUlMbps,
                avg_ul_mbps = avgUlMbps,
                stddev_ul_mbps = stddevUlMbps,
                median_ul_mbps = medianUlMbps,
                distinct_ul_count = distinctUlCount,
                ul_sample_count = ulSampleCount,
                is_constant_ul_tpt = sampleCount > 1 && distinctUlCount == 1,
                is_constant_tpt = sampleCount > 1 && distinctDlCount == 1 && distinctUlCount == 1
            };
        }

        var response = new
        {
            status = 1,
            tpt_provider_summary = summary
        };
        await SetMapViewCacheAsync(cacheKey, response);
        return Json(response);
    }
    catch (Exception ex)
    {
        return Json(new { status = 0, message = SafeException.Get(ex) });
    }
}


// add the sessions dataa in thiss 


[HttpGet("sessionsDistance")]
public async Task<IActionResult> GetTotalSessionDistance(
    [FromQuery] string sessionIds
)
{
    if (string.IsNullOrEmpty(sessionIds))
        return BadRequest("SessionIds required");

    var ids = sessionIds
        .Split(',')
        .Select(int.Parse)
        .ToList();

    var cacheKey = BuildMapViewCacheKey("sessions-distance", sessionIds);
    var cached = await TryGetMapViewCacheAsync<object>(cacheKey);
    if (cached != null)
        return Ok(cached);

    double totalDistance = 0;
    await using (var conn = new MySqlConnection(_connectionProvider.GetConnectionString()))
    {
        await conn.OpenAsync(HttpContext.RequestAborted);
        await using var cmd = conn.CreateCommand();
        var idParams = ids.Select((_, index) => $"@id{index}").ToArray();
        cmd.CommandText = $@"
            SELECT COALESCE(SUM(distance), 0)
            FROM tbl_session
            WHERE id IN ({string.Join(", ", idParams)})
              AND distance IS NOT NULL;";

        for (var i = 0; i < ids.Count; i++)
        {
            Add(cmd, idParams[i], ids[i]);
        }

        var totalDistanceObj = await cmd.ExecuteScalarAsync(HttpContext.RequestAborted);
        if (totalDistanceObj != null && totalDistanceObj != DBNull.Value)
        {
            totalDistance = Convert.ToDouble(totalDistanceObj, CultureInfo.InvariantCulture);
        }
    }

    var response = new
    {
        Status = 1,
        SessionCount = ids.Count,
        TotalDistanceKm = Math.Round(totalDistance, 2)
    };
    await SetMapViewCacheAsync(cacheKey, response);
    return Ok(response);
}

private (double? lat, double? lon) ApplyMeterOffset(double? lat, double? lon, double meters)
{
    if (!lat.HasValue || !lon.HasValue)
        return (lat, lon);

    const double METERS_PER_DEG_LAT = 111320.0;

    double latOffset = meters / METERS_PER_DEG_LAT;
    double lonOffset = meters / (METERS_PER_DEG_LAT * Math.Cos(lat.Value * Math.PI / 180));

    return (
        lat.Value + latOffset,
        lon.Value + lonOffset
    );
}

[HttpGet, Route("GetNeighbourLogsByDateRange")]
public async Task<IActionResult> GetNeighbourLogsByDateRange(
    [FromQuery] LogFilterModel filters,
    [FromQuery] int? company_id = null)
{
    var sw = System.Diagnostics.Stopwatch.StartNew();

    try
    {
        const int PAGE_SIZE = 150000;
        const int MaxGapSeconds = 300;
        const double OFFSET_METERS = 0;

        filters ??= new LogFilterModel();

        // =========================================================
        // 1. STRICT SECURITY: RESOLVE COMPANY ID
        // =========================================================
        bool isSuperAdmin = _userScope.IsSuperAdmin(User);
        int targetCompanyId = GetTargetCompanyId(company_id);
        int currentUserId = GetCurrentUserId();
        bool useUserScope = !isSuperAdmin && targetCompanyId == 0 && currentUserId > 0;

        if (!isSuperAdmin && targetCompanyId == 0 && !useUserScope)
            return StatusCode(StatusCodes.Status403Forbidden, new { Status = 0, Message = "Unable to resolve company context.", Code = "INVALID_COMPANY_CONTEXT" });

        var cacheKey = BuildMapViewCacheKey(
            "neighbour-logs-date-range",
            targetCompanyId,
            useUserScope ? currentUserId : 0,
            filters.StartDate,
            filters.StartTime,
            filters.EndDate,
            filters.EndTime,
            filters.Provider,
            filters.PolygonId,
            filters.CursorTs);

        var cached = await TryGetMapViewCacheAsync<DateRangeLogResponse>(cacheKey);
        if (cached != null)
        {
            sw.Stop();
            Response.Headers["X-Cache"] = "HIT";
            Response.Headers["X-Total-Ms"] = sw.ElapsedMilliseconds.ToString();
            Response.Headers["X-Row-Count"] = cached.data.Count.ToString();
            return Json(cached);
        }

        // ==============================
        // 2. MERGE DATE + TIME
        // ==============================
        DateTime? startDateTime = null;
        DateTime? endDateTime = null;

        if (filters.StartDate.HasValue)
            startDateTime = filters.StartDate.Value.Date.Add(filters.StartTime ?? TimeSpan.Zero);

        if (filters.EndDate.HasValue)
            endDateTime = filters.EndDate.Value.Date.Add(filters.EndTime ?? new TimeSpan(23, 59, 59));

        // ==============================
        // 3. OPTIMIZED QUERY CONSTRUCTION
        // ==============================
        IQueryable<tbl_network_log_neighbour> baseQuery;

        if (targetCompanyId == 0 && !useUserScope)
        {
            // PATH A: Super Admin (Global) - Direct Table Access
            baseQuery = db.tbl_network_log_neighbour
                .AsNoTracking()
                .Where(x => x.timestamp != null);
        }
        else
        {
            // PATH B: Company/User scoped - Secure Join
            baseQuery = from n in db.tbl_network_log_neighbour.AsNoTracking()
                        join s in db.tbl_session.AsNoTracking() on n.session_id equals s.id
                        join u in db.tbl_user.AsNoTracking() on s.user_id equals u.id
                        where (useUserScope ? s.user_id == currentUserId : u.company_id == targetCompanyId)
                              && n.timestamp != null
                        select n;
        }

        // ==============================
        // 4. APPLY FILTERS
        // ==============================
        if (startDateTime.HasValue)
            baseQuery = baseQuery.Where(x => x.timestamp >= startDateTime.Value);

        if (endDateTime.HasValue)
            baseQuery = baseQuery.Where(x => x.timestamp <= endDateTime.Value);

        // Ã°Å¸â€â€˜ KEYSET PAGINATION
        if (filters.CursorTs.HasValue)
            baseQuery = baseQuery.Where(x => x.timestamp > filters.CursorTs.Value);

        // Ã°Å¸â€â€™ 5G NR BAND FILTER (n78 / n*)
        baseQuery = baseQuery.Where(x => x.band != null && EF.Functions.Like(x.band.ToLower(), "n%"));

        if (!string.IsNullOrWhiteSpace(filters.Provider))
        {
            string provider = filters.Provider.Trim();
            // Using Like often performs better with indexes than Contains in some SQL configs
            baseQuery = baseQuery.Where(x => x.m_alpha_long != null && EF.Functions.Like(x.m_alpha_long, $"%{provider}%"));
        }

        if (filters.PolygonId.HasValue)
            baseQuery = baseQuery.Where(x => x.polygon_id == filters.PolygonId.Value);

        // ==============================
        // 5. EXECUTE & PROJECT
        // ==============================
        var rows = await baseQuery
            .OrderBy(x => x.timestamp)
            .Take(PAGE_SIZE)
            .Select(l => new
            {
                l.id,
                session_id = l.session_id,
                l.lat,
                l.lon,
                l.rsrp,
                l.rsrq,
                l.sinr,
                l.network,
                l.band,
                l.pci,
                l.timestamp,
                provider = l.m_alpha_long,
                l.dl_tpt,
                l.ul_tpt,
                l.mos,
                l.polygon_id,
                l.image_path,
                l.nodeb_id,
                l.apps,
                l.Speed,
                neighbour_count = 1
            })
            .ToListAsync();

        if (rows.Count == 0)
        {
            var emptyResponse = new DateRangeLogResponse
            {
                data = new List<DateRangeLogItem>(),
                app_summary = new Dictionary<string, object>(),
                next_cursor = null
            };

            await SetMapViewCacheAsync(cacheKey, emptyResponse, 60);

            Response.Headers["X-Cache"] = "MISS";
            Response.Headers["X-Total-Ms"] = sw.ElapsedMilliseconds.ToString();
            Response.Headers["X-Row-Count"] = "0";
            return Json(emptyResponse);
        }

        // ==============================
        // 6. APP SUMMARY (IN-MEMORY)
        // ==============================
        var aggByApp = new Dictionary<string, AppAgg>(StringComparer.OrdinalIgnoreCase);

        foreach (var l in rows)
        {
            var appName = DetectAppName(l.apps);
            if (string.IsNullOrEmpty(appName) || !l.timestamp.HasValue)
                continue;

            if (!aggByApp.TryGetValue(appName, out var agg))
                aggByApp[appName] = agg = new AppAgg(appName);

            agg.SampleCount++;

            var v1 = AsDouble(l.rsrp); if (v1.HasValue) { agg.RsrpSum += v1.Value; agg.RsrpCnt++; }
            var v2 = AsDouble(l.rsrq); if (v2.HasValue) { agg.RsrqSum += v2.Value; agg.RsrqCnt++; }
            var v3 = AsDouble(l.sinr); if (v3.HasValue) { agg.SinrSum += v3.Value; agg.SinrCnt++; }
            var v4 = AsDouble(l.mos);  if (v4.HasValue) { agg.MosSum += v4.Value; agg.MosCnt++; }
            var v5 = AsDouble(l.dl_tpt); if (v5.HasValue) { agg.DlSum += v5.Value; agg.DlCnt++; }
            var v6 = AsDouble(l.ul_tpt); if (v6.HasValue) { agg.UlSum += v6.Value; agg.UlCnt++; }

            if (agg.PreviousTimestamp.HasValue)
            {
                var delta = (l.timestamp.Value - agg.PreviousTimestamp.Value).TotalSeconds;
                if (delta > 0 && delta <= MaxGapSeconds)
                    agg.ActiveDurationSeconds += (int)delta;
            }

            agg.PreviousTimestamp = l.timestamp;
        }

        var appSummary = aggByApp.ToDictionary(k => k.Key, v =>
        {
            var a = v.Value;
            return (object)new AppSummaryResult
            {
                appName = a.AppName,
                SampleCount = a.SampleCount,
                avgRsrp = a.RsrpCnt > 0 ? Math.Round(a.RsrpSum / a.RsrpCnt, 2) : 0,
                avgRsrq = a.RsrqCnt > 0 ? Math.Round(a.RsrqSum / a.RsrqCnt, 2) : 0,
                avgSinr = a.SinrCnt > 0 ? Math.Round(a.SinrSum / a.SinrCnt, 2) : 0,
                avgMos = a.MosCnt > 0 ? Math.Round(a.MosSum / a.MosCnt, 2) : 0,
                avgDl = a.DlCnt > 0 ? Math.Round(a.DlSum / a.DlCnt, 2) : 0,
                avgUl = a.UlCnt > 0 ? Math.Round(a.UlSum / a.UlCnt, 2) : 0,
                durationSeconds = a.ActiveDurationSeconds,
                durationHHMMSS = TimeSpan.FromSeconds(a.ActiveDurationSeconds).ToString(@"hh\:mm\:ss")
            };
        });

        // ==============================
        // 7. BUILD RESPONSE DATA
        // ==============================
        var dataItems = rows.Select(l =>
        {
            var tech = TechClassifier.Classify(l.band, l.network, null, null);
            var offset = ApplyMeterOffset(l.lat, l.lon, OFFSET_METERS);

            return new DateRangeLogItem
            {
                id = l.id,
                session_id = l.session_id,
                lat = offset.lat,
                lon = offset.lon,
                rsrp = l.rsrp,
                rsrq = l.rsrq,
                sinr = l.sinr,
                network = l.network,
                band = l.band,
                pci = l.pci,
                timestamp = l.timestamp,
                provider = l.provider,
                dl_tpt = l.dl_tpt,
                ul_tpt = l.ul_tpt,
                mos = l.mos,
                polygon_id = l.polygon_id,
                image_path = l.image_path,
                nodeb_id = l.nodeb_id,
                neighbour_count = l.neighbour_count,
                apps = l.apps,
                app_name = DetectAppName(l.apps),
                radio = tech.Radio,
                mode = tech.Mode,
                is4g = tech.Is4G,
                is5g = tech.Is5G,
                isNsa = tech.IsNsa,
                Speed = l.Speed
            };
        }).ToList();

        // ==============================
        // 8. FINAL RESPONSE
        // ==============================
        var response = new DateRangeLogResponse
        {
            data = dataItems,
            app_summary = appSummary,
            next_cursor = rows.Last().timestamp
        };

        await SetMapViewCacheAsync(cacheKey, response);

        Response.Headers["X-Total-Ms"] = sw.ElapsedMilliseconds.ToString();
        Response.Headers["X-Row-Count"] = rows.Count.ToString();
        Response.Headers["X-Cache"] = "MISS";

        return Json(response);
    }
    catch (Exception ex)
    {
        return StatusCode(500, new
        {
            error = SafeException.Get(ex),
            inner = SafeException.Get(ex?.InnerException)
        });
    }
}
[HttpGet, Route("GetLogsByDateRange")]
public async Task<IActionResult> GetLogsByDateRange(
    [FromQuery] LogFilterModel filters,
    [FromQuery] int? company_id = null
)
{
    var totalStopwatch = System.Diagnostics.Stopwatch.StartNew();

    try
    {
        const int MaxRows = 50000;
        const int MaxGapSeconds = 300;
        filters ??= new LogFilterModel();

        // =========================================================
        // 1. ROBUST SECURITY: RESOLVE COMPANY ID
        // =========================================================
        bool isSuperAdmin = _userScope.IsSuperAdmin(User);
        int targetCompanyId = GetTargetCompanyId(company_id);
        int currentUserId = GetCurrentUserId();
        bool useUserScope = !isSuperAdmin && targetCompanyId == 0 && currentUserId > 0;

        if (!isSuperAdmin && targetCompanyId == 0 && !useUserScope)
            return StatusCode(StatusCodes.Status403Forbidden, new { Status = 0, Message = "Unable to resolve company context.", Code = "INVALID_COMPANY_CONTEXT" });

        // =========================================================
        // 2. BUILD DATES & CACHE KEY
        // =========================================================
        DateTime? startDateTime = null;
        DateTime? endDateTime = null;

        if (filters.StartDate.HasValue)
            startDateTime = filters.StartDate.Value.Date.Add(filters.StartTime ?? TimeSpan.Zero);

        if (filters.EndDate.HasValue)
            endDateTime = filters.EndDate.Value.Date.Add(filters.EndTime ?? new TimeSpan(23, 59, 59));

        string cacheKey = BuildDateRangeCacheKey(filters, targetCompanyId, useUserScope ? currentUserId : 0);

        // =========================================================
        // 3. TRY REDIS CACHE
        // =========================================================
        if (_redis != null && _redis.IsConnected)
        {
            try
            {
                var cached = await _redis.GetObjectAsync<DateRangeLogResponse>(cacheKey);
                if (cached != null)
                {
                    totalStopwatch.Stop();
                    Response.Headers["X-Cache"] = "HIT";
                    return Json(cached);
                }
            }
            catch { }
        }

        // =========================================================
        // 4. QUERY CONSTRUCTION (OPTIMIZED SPLIT PATH)
        // =========================================================
        IQueryable<tbl_network_log> query;

        if (targetCompanyId == 0 && !useUserScope)
        {
            // PATH A: SUPER ADMIN (Global View) - Fast Path (No Joins)
            // Fastest possible query directly on the log table
            query = db.tbl_network_log.AsNoTracking();
        }
        else
        {
            // PATH B: Company/User scoped - Secure Path (Joins)
            query = from l in db.tbl_network_log.AsNoTracking()
                    join s in db.tbl_session.AsNoTracking() on l.session_id equals s.id
                    join u in db.tbl_user.AsNoTracking() on s.user_id equals u.id
                    where useUserScope ? s.user_id == currentUserId : u.company_id == targetCompanyId
                    select l;
        }

        // Apply Filters
        if (startDateTime.HasValue) 
            query = query.Where(x => x.timestamp >= startDateTime.Value);
        
        if (endDateTime.HasValue) 
            query = query.Where(x => x.timestamp <= endDateTime.Value);

        if (!string.IsNullOrWhiteSpace(filters.Provider))
        {
            var provider = filters.Provider.Trim();
            // Use LIKE for better index usage
            query = query.Where(x => x.m_alpha_long != null && EF.Functions.Like(x.m_alpha_long, $"%{provider}%"));
        }

        if (filters.PolygonId.HasValue)
            query = query.Where(x => x.polygon_id == filters.PolygonId.Value);

        // Filter for Registered points only (Optimize Index Usage)
        query = query.Where(x => x.primary_cell_info_1 != null && x.primary_cell_info_1.Contains("mRegistered=YES"));

        // =========================================================
        // 5. FAST PROJECTION (NO N+1 SUBQUERIES)
        // =========================================================
        var rawData = await query
            .OrderBy(x => x.timestamp)
            .Take(MaxRows)
            .Select(log => new
            {
                log.id,
                log.session_id,
                log.lat,
                log.lon,
                log.rsrp,
                log.rsrq,
                log.sinr,
                log.network,
                log.band,
                log.pci,
                log.timestamp,
                provider = log.m_alpha_long,
                log.dl_tpt,
                log.ul_tpt,
                log.mos,
                log.polygon_id,
                log.image_path,
                log.dls,
                log.uls,
                log.primary_cell_info_1,
                log.all_neigbor_cell_info,
                log.nodeb_id,
                log.apps,
                log.Speed
            })
            .ToListAsync();

        if (rawData.Count == 0)
        {
            var empty = new DateRangeLogResponse { data = new List<DateRangeLogItem>(), app_summary = new Dictionary<string, object>() };
            if (_redis != null && _redis.IsConnected) await _redis.SetObjectAsync(cacheKey, empty, 60);
            return Json(empty);
        }

        // =========================================================
        // 6. IN-MEMORY PROCESSING (Fast CPU work)
        // =========================================================
        var aggByApp = new Dictionary<string, AppAgg>(StringComparer.OrdinalIgnoreCase);
        var finalResultList = new List<DateRangeLogItem>(rawData.Count);

        foreach (var l in rawData)
        {
            // A. Detect App Name
            var appName = DetectAppName(l.apps);
            if (!string.IsNullOrEmpty(appName) && l.timestamp.HasValue)
            {
                if (!aggByApp.TryGetValue(appName, out var agg))
                {
                    agg = new AppAgg(appName);
                    aggByApp[appName] = agg;
                }
                agg.SampleCount++;
                agg.AddSample(l.timestamp.Value, l.rsrp, l.rsrq, l.sinr, l.mos, l.dl_tpt, l.ul_tpt);
            }

            // B. Classify Technology
            var tech = TechClassifier.Classify(l.band, l.network, l.primary_cell_info_1, l.all_neigbor_cell_info);

            // C. Build Item
            finalResultList.Add(new DateRangeLogItem
            {
                id = l.id,
                session_id = l.session_id.GetValueOrDefault(),
                lat = l.lat,
                lon = l.lon,
                rsrp = l.rsrp,
                rsrq = l.rsrq,
                sinr = l.sinr,
                network = l.network,
                band = l.band,
                pci = l.pci,
                timestamp = l.timestamp,
                provider = l.provider,
                dl_tpt = l.dl_tpt,
                ul_tpt = l.ul_tpt,
                mos = l.mos,
                polygon_id = l.polygon_id,
                image_path = l.image_path,
                nodeb_id = l.nodeb_id,
                neighbour_count = 0, // Disabled for performance (Saves 50k DB calls)
                apps = l.apps,
                app_name = appName,
                radio = tech.Radio,
                mode = tech.Mode,
                is4g = tech.Is4G,
                is5g = tech.Is5G,
                isNsa = tech.IsNsa,
                Speed = l.Speed
            });
        }

        var appSummary = aggByApp.ToDictionary(x => x.Key, x => (object)x.Value.ToResult(MaxGapSeconds));

        // =========================================================
        // 7. BUILD RESPONSE & CACHE
        // =========================================================
        var response = new DateRangeLogResponse
        {
            data = finalResultList,
            app_summary = appSummary
        };

        if (_redis != null && _redis.IsConnected)
            await _redis.SetObjectAsync(cacheKey, response, 300);

        totalStopwatch.Stop();
        Response.Headers["X-Cache"] = "MISS";
        Response.Headers["X-Total-Ms"] = totalStopwatch.ElapsedMilliseconds.ToString();
        Response.Headers["X-Row-Count"] = finalResultList.Count.ToString();

        return Json(response);
    }
    catch (Exception)
    {
        Console.WriteLine("Stack trace available in server logs.");
        return StatusCode(500, new { error = "An internal server error occurred." });
    }
}

       private int GetTargetCompanyId(int? company_id)
{
    
    return _userScope.GetTargetCompanyId(User, company_id);
}

        private int GetCurrentUserId()
        {
            return TryParseInt(User?.FindFirst("UserId")?.Value)
                ?? TryParseInt(User?.FindFirst("user_id")?.Value)
                ?? HttpContext?.Session?.GetInt32("UserID")
                ?? TryParseInt(HttpContext?.Session?.GetString("UserID"))
                ?? 0;
        }

        private static int? TryParseInt(string? value)
        {
            return int.TryParse(value, out var parsed) ? parsed : null;
        }

        private async Task TryUpdateProjectGridSizeAsync(int projectId, string? gridSize)
        {
            if (projectId <= 0 || string.IsNullOrWhiteSpace(gridSize))
                return;

            var conn = db.Database.GetDbConnection();
            var shouldClose = false;
            try
            {
                if (conn.State != ConnectionState.Open)
                {
                    await conn.OpenAsync();
                    shouldClose = true;
                }

                var projectColumns = await GetTableColumnSetAsync(conn, "tbl_project");
                if (!projectColumns.Contains("grid_size"))
                {
                    await using var alter = conn.CreateCommand();
                    alter.CommandText = "ALTER TABLE tbl_project ADD COLUMN grid_size VARCHAR(50) NULL;";
                    if (db.Database.CurrentTransaction != null)
                        alter.Transaction = db.Database.CurrentTransaction.GetDbTransaction();
                    await alter.ExecuteNonQueryAsync();
                }

                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE tbl_project SET grid_size = @gridSize WHERE id = @projectId;";
                if (db.Database.CurrentTransaction != null)
                    cmd.Transaction = db.Database.CurrentTransaction.GetDbTransaction();

                AddParam(cmd, "@gridSize", gridSize);
                AddParam(cmd, "@projectId", projectId);
                await cmd.ExecuteNonQueryAsync();
            }
            catch
            {
                // Older deployments may not allow this optional column update; project creation should still succeed.
            }
            finally
            {
                if (shouldClose && conn.State == ConnectionState.Open)
                    await conn.CloseAsync();
            }
        }

        private async Task TryUpdateProjectLogGridAsync(int projectId, string? logGrid)
        {
            if (projectId <= 0 || string.IsNullOrWhiteSpace(logGrid))
                return;

            var conn = db.Database.GetDbConnection();
            var shouldClose = false;
            try
            {
                if (conn.State != ConnectionState.Open)
                {
                    await conn.OpenAsync();
                    shouldClose = true;
                }

                var projectColumns = await GetTableColumnSetAsync(conn, "tbl_project");
                if (!projectColumns.Contains("log_grid"))
                {
                    await using var alter = conn.CreateCommand();
                    alter.CommandText = "ALTER TABLE tbl_project ADD COLUMN log_grid VARCHAR(50) NULL;";
                    if (db.Database.CurrentTransaction != null)
                        alter.Transaction = db.Database.CurrentTransaction.GetDbTransaction();
                    await alter.ExecuteNonQueryAsync();
                }

                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE tbl_project SET log_grid = @logGrid WHERE id = @projectId;";
                if (db.Database.CurrentTransaction != null)
                    cmd.Transaction = db.Database.CurrentTransaction.GetDbTransaction();

                AddParam(cmd, "@logGrid", logGrid);
                AddParam(cmd, "@projectId", projectId);
                await cmd.ExecuteNonQueryAsync();
            }
            catch
            {
                // Optional preference column; project creation should still succeed.
            }
            finally
            {
                if (shouldClose && conn.State == ConnectionState.Open)
                    await conn.CloseAsync();
            }
        }

        private async Task TryUpdateProjectSiteSizeAsync(int projectId, decimal siteSize)
        {
            if (projectId <= 0 || siteSize <= 0)
                return;

            var conn = db.Database.GetDbConnection();
            var shouldClose = false;
            try
            {
                if (conn.State != ConnectionState.Open)
                {
                    await conn.OpenAsync();
                    shouldClose = true;
                }

                var projectColumns = await GetTableColumnSetAsync(conn, "tbl_project");
                if (!projectColumns.Contains("sitesize"))
                    return;

                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE tbl_project SET sitesize = @siteSize WHERE id = @projectId;";
                if (db.Database.CurrentTransaction != null)
                    cmd.Transaction = db.Database.CurrentTransaction.GetDbTransaction();

                AddParam(cmd, "@siteSize", siteSize);
                AddParam(cmd, "@projectId", projectId);
                await cmd.ExecuteNonQueryAsync();
            }
            catch
            {
                // Older deployments may not have sitesize yet; project creation should still succeed.
            }
            finally
            {
                if (shouldClose && conn.State == ConnectionState.Open)
                    await conn.CloseAsync();
            }
        }

        private string BuildDateRangeCacheKey(LogFilterModel filters, int companyId, int userId = 0)
{
    string provider = string.IsNullOrWhiteSpace(filters.Provider)
        ? "all"
        : filters.Provider.Trim().ToLower();

    string fromDate = filters.StartDate?.ToString("yyyyMMdd") ?? "null";
    string toDate = filters.EndDate?.ToString("yyyyMMdd") ?? "null";
    string polygonId = filters.PolygonId?.ToString() ?? "null";

    return $"daterangelog:company:{companyId}:user:{userId}:{provider}:{fromDate}:{toDate}:{polygonId}";
}
/// <summary>
/// 
/// </summary>
// ========================================
//  RESPONSE DTOs FOR CACHING
// ========================================
public class DateRangeLogResponse
{
            internal DateTime? next_cursor;

            public List<DateRangeLogItem> data { get; set; } = new();
    public Dictionary<string, object> app_summary { get; set; } = new();
}

public class DateRangeLogItem
{
    public int id { get; set; }
    public int session_id { get; set; }
    public double? lat { get; set; }
    public double? lon { get; set; }
    public double? rsrp { get; set; }
    public double? rsrq { get; set; }
    public double? sinr { get; set; }
    public string? network { get; set; }
    public string? band { get; set; }
    public string? pci { get; set; }
    public DateTime? timestamp { get; set; }
    public string? provider { get; set; }
    public string? dl_tpt { get; set; }
    public string? ul_tpt { get; set; }
    public double? mos { get; set; }
    public int? polygon_id { get; set; }
    public string? image_path { get; set; }
    public string? nodeb_id { get; set; }
    public int neighbour_count { get; set; }
    public string? apps { get; set; }
    public string? app_name { get; set; }
    public string? radio { get; set; }
    public string? mode { get; set; }
    public bool is4g { get; set; }
    public bool is5g { get; set; }
    public bool isNsa { get; set; }
            public float? Speed { get; internal set; }
        }

public class AppSummaryResult
{
    public string appName { get; set; } = "";
    public int SampleCount { get; set; }
    public double avgRsrp { get; set; }
    public double avgRsrq { get; set; }
    public double avgSinr { get; set; }
    public double avgMos { get; set; }
    public double avgDl { get; set; }
    public double avgUl { get; set; }
    public int durationSeconds { get; set; }
    public string durationHHMMSS { get; set; } = "00:00:00";
}

public class OperatorTechTimeFilter
{
    public DateTime StartDate { get; set; }
    public DateTime EndDate { get; set; }

    public TimeSpan? StartTime { get; set; }
    public TimeSpan? EndTime { get; set; }

    public string? Operator { get; set; }      // Airtel / Jio / etc
    public string? Technology { get; set; }    // 4G / 5G / NSA / SA
}



[HttpGet]
[Route("GetTotalUsageTime")]
public async Task<IActionResult> GetTotalUsageTime(
    [FromQuery] OperatorTechTimeFilter filter)
{
    try
    {
        const int MAX_GAP_SECONDS = 300;

        // =====================================
        // 1Ã¯Â¸Â Date + Time combine
        // =====================================
        var startDateTime = filter.StartDate.Date
            .Add(filter.StartTime ?? TimeSpan.Zero);

        var endDateTime = filter.EndDate.Date
            .Add(filter.EndTime ?? new TimeSpan(23, 59, 59));

        var cacheKey = BuildMapViewCacheKey(
            "total-usage-time",
            filter.StartDate,
            filter.EndDate,
            filter.StartTime,
            filter.EndTime,
            filter.Operator,
            filter.Technology);
        var cached = await TryGetMapViewCacheAsync<object>(cacheKey);
        if (cached != null)
            return Ok(cached);

        // =====================================
        // 2Ã¯Â¸Â Base query (PRIMARY only)
        // =====================================
        var baseQuery = db.tbl_network_log
            .AsNoTracking()
            .Where(x =>
                x.timestamp >= startDateTime &&
                x.timestamp <= endDateTime &&
                x.primary_cell_info_1 != null &&
                x.primary_cell_info_1.Contains("mRegistered=YES"));

        // OPTIONAL operator filter
        if (!string.IsNullOrWhiteSpace(filter.Operator))
        {
            baseQuery = baseQuery.Where(x =>
                x.m_alpha_long != null &&
                x.m_alpha_long.Contains(filter.Operator));
        }

        var logs = await baseQuery
            .OrderBy(x => x.session_id)
            .ThenBy(x => x.timestamp)
            .Select(x => new
            {
                x.session_id,
                x.timestamp,
                Operator = x.m_alpha_long,
                x.band,
                x.network,
                x.primary_cell_info_1,
                x.all_neigbor_cell_info
            })
            .ToListAsync();

        if (logs.Count < 2)
        {
            var empty = new
            {
                StartDateTime = startDateTime,
                EndDateTime = endDateTime,
                TotalSeconds = 0,
                TotalTime = "00:00:00",
                Breakdown = new List<object>()
            };
            await SetMapViewCacheAsync(cacheKey, empty);
            return Ok(empty);
        }

        // =====================================
        // 3Ã¯Â¸Â TIME CALCULATION
        // =====================================
        double totalSeconds = 0;
        var breakdown = new Dictionary<string, double>();

        foreach (var session in logs.GroupBy(x => x.session_id))
        {
            DateTime? prevTs = null;
            string? prevKey = null;

            foreach (var row in session)
            {
                var tech = TechClassifier.Classify(
                    row.band,
                    row.network,
                    row.primary_cell_info_1,
                    row.all_neigbor_cell_info
                );

                string technology =
                    tech.Is5G ? "5G" :
                    tech.Is4G ? "4G" :
                    "UNKNOWN";

                // OPTIONAL technology filter
                if (!string.IsNullOrWhiteSpace(filter.Technology))
                {
                    if (!technology.Equals(filter.Technology,
                        StringComparison.OrdinalIgnoreCase))
                    {
                        prevTs = null;
                        prevKey = null;
                        continue;
                    }
                }

                string operatorName =
                    string.IsNullOrWhiteSpace(row.Operator)
                        ? "UNKNOWN"
                        : row.Operator;

                string key = $"{operatorName}||{technology}";

                if (row.timestamp.HasValue && prevTs.HasValue && prevKey == key)
                {
                    var diff =
                        (row.timestamp.Value - prevTs.Value).TotalSeconds;

                    if (diff > 0 && diff <= MAX_GAP_SECONDS)
                    {
                        totalSeconds += diff;

                        if (!breakdown.ContainsKey(key))
                            breakdown[key] = 0;

                        breakdown[key] += diff;
                    }
                }

                prevTs = row.timestamp;
                prevKey = key;
            }
        }

        // =====================================
        // 4Ã¯Â¸Â FORMAT BREAKDOWN RESPONSE
        // =====================================
        var breakdownList = breakdown.Select(kv =>
        {
            var parts = kv.Key.Split("||");
            int sec = (int)kv.Value;

            return new
            {
                Operator = parts[0],
                Technology = parts[1],
                Seconds = sec,
                Time = $"{sec / 3600:D2}:{(sec % 3600) / 60:D2}:{sec % 60:D2}"
            };
        }).OrderByDescending(x => x.Seconds)
          .ToList();

        int totalSec = (int)totalSeconds;

        var response = new
        {
            StartDateTime = startDateTime,
            EndDateTime = endDateTime,
            TotalSeconds = totalSec,
            TotalTime = $"{totalSec / 3600:D2}:{(totalSec % 3600) / 60:D2}:{totalSec % 60:D2}",
            Breakdown = breakdownList
        };
        await SetMapViewCacheAsync(cacheKey, response);
        return Ok(response);
    }
    catch (Exception)
    {
        Console.WriteLine("Stack trace available in server logs.");
        return StatusCode(500, new { error = "An internal server error occurred." });
    }
}




private object BuildResponse(
    OperatorTechTimeFilter filter,
    DateTime start,
    DateTime end,
    double totalSeconds)
{
    int sec = (int)totalSeconds;

    return new
    {
        StartDateTime = start,
        EndDateTime = end,

        Operator = string.IsNullOrWhiteSpace(filter.Operator)
            ? "ALL"
            : filter.Operator,

        Technology = string.IsNullOrWhiteSpace(filter.Technology)
            ? "ALL"
            : filter.Technology,

        TotalSeconds = sec,
        TotalTime = $"{sec / 3600:D2}:{(sec % 3600) / 60:D2}:{sec % 60:D2}"
    };
}






// indoor outdoor main work




  
private static string DetectTechnology(string? network)
{
    if (string.IsNullOrWhiteSpace(network))
        return "UNKNOWN";

    var n = network.Trim().ToUpper();

    // 5G
    if (n.Contains("NR") || n.Contains("5G"))
    {
        if (n.Contains("NSA"))
            return "5G NSA";
        if (n.Contains("SA"))
            return "5G SA";

        return "5G";
    }

    // 4G
    if (n.Contains("LTE"))
    {
        if (n.Contains("CA") || n.Contains("ADV"))
            return "4G LTE-A";

        return "4G";
    }

    // 3G
    if (n.Contains("WCDMA") || n.Contains("UMTS") || n.Contains("HSPA"))
        return "3G";

    // 2G
    if (n.Contains("GSM") || n.Contains("EDGE") || n.Contains("GPRS"))
        return "2G";

    // Future-safe fallback
    return n;
}

[HttpGet]
[Route("GetIndoorOutdoorSessionAnalytics")]
public Task<IActionResult> GetIndoorOutdoorSessionAnalytics(
    [FromQuery] IndoorOutdoorSessionFilter filter)
    => GetIndoorOutdoorSessionAnalyticsCore(filter);

[HttpPost]
[Route("GetIndoorOutdoorSessionAnalytics")]
public Task<IActionResult> GetIndoorOutdoorSessionAnalyticsPost(
    [FromBody] IndoorOutdoorSessionFilter filter)
    => GetIndoorOutdoorSessionAnalyticsCore(filter);

private async Task<IActionResult> GetIndoorOutdoorSessionAnalyticsCore(IndoorOutdoorSessionFilter filter)
{
    try
    {
        const int MAX_GAP_SECONDS = 300;

        // =============================
        // 1Ã¯Â¸Â VALIDATION
        // =============================
        if (filter == null)
            return BadRequest("SessionIds are required");

        var rawSessionIds = filter.GetRawSessionIds();
        if (string.IsNullOrWhiteSpace(rawSessionIds))
            return BadRequest("SessionIds are required");

        var sessionIds = rawSessionIds
            .Split(new[] { ',', ';', '|' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => int.TryParse(s.Trim(), out var id) ? id : 0)
            .Where(id => id > 0)
            .ToList();

        if (sessionIds.Count == 0)
            return BadRequest("Valid SessionIds are required");

        string? indoorFilter = filter.IndoorOutdoor?.Trim().ToUpper();
        string? operatorFilter = filter.Operator?.Trim().ToLower();
        string? techFilter = filter.Technology?.Trim().ToUpper();

        var cacheKey = BuildMapViewCacheKey(
            "indoor-outdoor-session-analytics",
            rawSessionIds,
            indoorFilter ?? "all",
            operatorFilter ?? "all",
            techFilter ?? "all");
        var cached = await TryGetMapViewCacheAsync<object>(cacheKey);
        if (cached != null)
            return Ok(cached);

        // =============================
        // 2Ã¯Â¸Â BASE QUERY (PRIMARY ONLY)
        // =============================
        var query = db.tbl_network_log
            .AsNoTracking()
            .Where(x =>
                x.session_id.HasValue && sessionIds.Contains(x.session_id.Value) &&
                x.primary_cell_info_1 != null &&
                x.primary_cell_info_1.Contains("mRegistered=YES"));

        if (!string.IsNullOrWhiteSpace(indoorFilter))
        {
            query = query.Where(x =>
                x.indoor_outdoor != null &&
                x.indoor_outdoor.ToUpper() == indoorFilter);
        }

        if (!string.IsNullOrWhiteSpace(operatorFilter))
        {
            query = query.Where(x =>
                x.m_alpha_long != null &&
                x.m_alpha_long.ToLower().Contains(operatorFilter));
        }

        // =============================
        // 3Ã¯Â¸Â FETCH PRIMARY DATA
        // =============================
        var logs = await query
            .OrderBy(x => x.session_id)
            .ThenBy(x => x.timestamp)
            .Select(x => new IndoorOutdoorLogDto
            {
                session_id = x.session_id.GetValueOrDefault(),
                timestamp = x.timestamp,

                indoor_outdoor = x.indoor_outdoor,
                operator_name = x.m_alpha_long,

                rsrp = x.rsrp,
                rsrq = x.rsrq,
                sinr = x.sinr,
                mos = x.mos,

                dl_tpt = x.dl_tpt,
                ul_tpt = x.ul_tpt,

                apps = x.apps,
                network = x.network,

                primary_cell_info_1 = x.primary_cell_info_1
            })
            .ToListAsync();

        if (!logs.Any())
        {
            var empty = new { Message = "No data found" };
            await SetMapViewCacheAsync(cacheKey, empty);
            return Ok(empty);
        }

        // =============================
        // 4Ã¯Â¸Â HELPERS
        // =============================
        float? ParseFloat(string? v)
            => float.TryParse(v, out var f) ? f : null;

        double Avg(IEnumerable<float?> v)
        {
            var list = v.OfType<float>().ToList();
            return list.Any() ? Math.Round(list.Average(), 2) : 0;
        }

        // =============================
        // 5Ã¯Â¸Â RESULT STRUCTURE
        // =============================
        var result = new
        {
            SessionIds = sessionIds,
            Indoor = new List<object>(),
            Outdoor = new List<object>()
        };

        // =============================
        // 6Ã¯Â¸Â GROUP BY INDOOR / OUTDOOR
        // =============================
        var ioGroups = logs
            .Where(x => !string.IsNullOrWhiteSpace(x.indoor_outdoor))
            .GroupBy(x => x.indoor_outdoor!.ToUpper());

        foreach (var ioGroup in ioGroups)
        {
            var ioList = new List<object>();

            // =============================
            // 7Ã¯Â¸Â GROUP BY OPERATOR + TECHNOLOGY
            // =============================
            var opTechGroups = ioGroup.GroupBy(x =>
            {
                string tech = DetectTechnology(x.network);

                if (!string.IsNullOrWhiteSpace(techFilter) &&
                    !tech.StartsWith(techFilter))
                {
                    return null;
                }

                string op =
                    string.IsNullOrWhiteSpace(x.operator_name) ||
                    x.operator_name == "000 000"
                        ? "UNKNOWN"
                        : x.operator_name.Trim();

                return new
                {
                    Operator = op,
                    Technology = tech
                };
            })
            .Where(g => g.Key != null);

            foreach (var group in opTechGroups)
            {
                if (group.Key == null) continue;
                // =============================
                // KPI CALCULATION
                // =============================
                var kpis = new
                {
                    avg_rsrp = Avg(group.Select(x => x.rsrp)),
                    avg_rsrq = Avg(group.Select(x => x.rsrq)),
                    avg_sinr = Avg(group.Select(x => x.sinr)),
                    avg_mos = Avg(group.Select(x => x.mos)),
                    avg_dl_tpt = Avg(group.Select(x => ParseFloat(x.dl_tpt))),
                    avg_ul_tpt = Avg(group.Select(x => ParseFloat(x.ul_tpt)))
                };

                // =============================
                // APP USAGE TIME
                // =============================
                var appTime = new Dictionary<string, double>();

                foreach (var session in group.GroupBy(x => x.session_id))
                {
                    DateTime? prevTs = null;
                    string? prevApp = null;

                    foreach (var row in session)
                    {
                        if (!row.timestamp.HasValue) continue;

                        var app = DetectAppName(row.apps);
                        if (string.IsNullOrEmpty(app))
                        {
                            prevTs = null;
                            prevApp = null;
                            continue;
                        }

                        if (prevTs.HasValue && prevApp == app)
                        {
                            var diff =
                                (row.timestamp.Value - prevTs.Value).TotalSeconds;

                            if (diff > 0 && diff <= MAX_GAP_SECONDS)
                            {
                                appTime.TryAdd(app, 0);
                                appTime[app] += diff;
                            }
                        }

                        prevTs = row.timestamp;
                        prevApp = app;
                    }
                }

                var appUsage = appTime.Select(x =>
                {
                    int sec = (int)x.Value;
                    return new
                    {
                        appName = x.Key,
                        seconds = sec,
                        time = $"{sec / 3600:D2}:{(sec % 3600) / 60:D2}:{sec % 60:D2}"
                    };
                }).OrderByDescending(x => x.seconds).ToList();

                ioList.Add(new
                {
                    group.Key.Operator,
                    group.Key.Technology,
                    KPIs = kpis,
                    AppUsage = appUsage
                });
            }

            if (ioGroup.Key == "INDOOR")
                result.Indoor.AddRange(ioList);
            else if (ioGroup.Key == "OUTDOOR")
                result.Outdoor.AddRange(ioList);
        }

        // =============================
        // 8Ã¯Â¸Â FINAL RESPONSE
        // =============================
        await SetMapViewCacheAsync(cacheKey, result);
        return Ok(result);
    }
    catch (Exception)
    {
        Console.WriteLine("Stack trace available in server logs.");
        return StatusCode(500, new { error = "An internal server error occurred." });
    }
}

        [HttpGet, Route("GetProviders")]
        public JsonResult GetProviders()
        {
            var cacheKey = BuildMapViewCacheKey("providers");
            var cached = TryGetMapViewCacheAsync<object>(cacheKey).GetAwaiter().GetResult();
            if (cached != null)
                return Json(cached);

            var providerNames = db.tbl_network_log
                .AsNoTracking()
                .Where(p => !string.IsNullOrEmpty(p.m_alpha_long))
                .Select(p => p.m_alpha_long)
                .Distinct()
                .ToList();

            var providers = providerNames
                .Select((name, index) => new { id = index + 1, name })
                .ToList();

            SetMapViewCacheAsync(cacheKey, providers, 600).GetAwaiter().GetResult();
            return Json(providers);
        }

        [HttpGet, Route("GetTechnologies")]
        public JsonResult GetTechnologies()
        {
            var cacheKey = BuildMapViewCacheKey("technologies");
            var cached = TryGetMapViewCacheAsync<object>(cacheKey).GetAwaiter().GetResult();
            if (cached != null)
                return Json(cached);

            var technologyNames = db.tbl_network_log
                .AsNoTracking()
                .Where(t => !string.IsNullOrEmpty(t.network))
                .Select(t => t.network)
                .Distinct()
                .ToList();

            var technologies = technologyNames
                .Select((name, index) => new { id = name, name })
                .ToList();

            SetMapViewCacheAsync(cacheKey, technologies, 600).GetAwaiter().GetResult();
            return Json(technologies);
        }

        [HttpGet, Route("GetBands")]
        public JsonResult GetBands()
        {
            try
            {
                var cacheKey = BuildMapViewCacheKey("bands");
                var cached = TryGetMapViewCacheAsync<object>(cacheKey).GetAwaiter().GetResult();
                if (cached != null)
                    return Json(cached);

                var bandNames = db.tbl_network_log
                    .AsNoTracking()
                    .Where(b => !string.IsNullOrEmpty(b.band))
                    .Select(b => b.band)
                    .Distinct()
                    .ToList();

                var bands = bandNames
                    .Select((name, index) => new { id = index + 1, name })
                    .ToList();

                SetMapViewCacheAsync(cacheKey, bands, 600).GetAwaiter().GetResult();
                return Json(bands);
            }
            catch (Exception ex)
            {
                return new JsonResult(new
                {
                    status = 0,
                    message = "Error fetching bands data",
                    error = SafeException.Get(ex)
                })
                { StatusCode = 500 };
            }
        }

        // =========================================================
        // ==================== Prediction Log =====================
        // =========================================================

        public class PredictionLogQueryDto
        {
            public int? projectId { get; set; }
            public string? Band { get; set; }
            public string? EARFCN { get; set; }
            public DateTime? fromDate { get; set; }
            public DateTime? toDate { get; set; }
            public string? metric { get; set; } = "RSRP";
            public int pointsInsideBuilding { get; set; } = 0;
            public System.Text.Json.JsonElement? coverageHoleJson { get; set; }
            public double? coverageHole { get; set; }
        }

        private static List<SettingReangeColor>? ParseRangeList(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;

            try
            {
                var asList = JsonConvert.DeserializeObject<List<SettingReangeColor>>(raw);
                if (asList != null) return asList;
            }
            catch { }

            try
            {
                var techDict = JsonConvert.DeserializeObject<Dictionary<string, List<SettingReangeColor>>>(raw);
                if (techDict != null && techDict.Count > 0)
                {
                    foreach (var key in new[] { "default", "Default", "5g", "5G", "4g", "4G", "3g", "3G", "2g", "2G" })
                    {
                        if (techDict.TryGetValue(key, out var ranges) && ranges != null && ranges.Count > 0)
                            return ranges;
                    }

                    return techDict.Values.FirstOrDefault(v => v != null && v.Count > 0);
                }
            }
            catch { }

            try
            {
                var dict = JsonConvert.DeserializeObject<Dictionary<string, SettingReangeColor>>(raw);
                if (dict != null) return dict.Values.ToList();
            }
            catch { }

            try
            {
                var single = JsonConvert.DeserializeObject<SettingReangeColor>(raw);
                if (single != null) return new List<SettingReangeColor> { single };
            }
            catch { }

            return null;
        }

        [HttpPost, Route("GetPredictionLog"), Consumes("application/json")]
public JsonResult GetPredictionLog([FromBody] PredictionLogQueryDto q)
{
    var message = new ReturnAPIResponse();
    try
    {
        cf.SessionCheck();

        string? coverageHoleRaw = null;
        double? coverageHoleValue = null;

        var th = db.thresholds.FirstOrDefault(x => x.user_id == cf.UserId);
        if (th == null)
        {
            th = new Thresholds { user_id = cf.UserId, is_default = 0 };
            db.thresholds.Add(th);
            db.SaveChanges();
        }

        if (q.coverageHoleJson.HasValue)
        {
            coverageHoleRaw = q.coverageHoleJson.Value.GetRawText();
            th.coveragehole_json = coverageHoleRaw;
        }
        if (q.coverageHole.HasValue)
        {
            coverageHoleValue = q.coverageHole.Value;
            th.coveragehole_value = coverageHoleValue;
        }
        if (q.coverageHoleJson.HasValue || q.coverageHole.HasValue)
            db.SaveChanges();

        if (!q.coverageHoleJson.HasValue)
            coverageHoleRaw = th.coveragehole_json;
        if (!q.coverageHole.HasValue)
            coverageHoleValue = th.coveragehole_value;

        List<SettingReangeColor>? coverageHoleSetting = ParseRangeList(coverageHoleRaw);

        IQueryable<tbl_prediction_data> query = db.tbl_prediction_data.AsNoTracking();
        message.Status = 1;

        if (q.projectId.HasValue && q.projectId.Value != 0)
            query = query.Where(e => e.tbl_project_id == q.projectId.Value);

        if (!string.IsNullOrEmpty(q.Band))
            query = query.Where(e => e.band == q.Band);

        if (!string.IsNullOrEmpty(q.EARFCN))
            query = query.Where(e => e.earfcn == q.EARFCN);

        if (q.fromDate.HasValue)
            query = query.Where(e => e.timestamp >= q.fromDate);

        if (q.toDate.HasValue)
            query = query.Where(e => e.timestamp < q.toDate.Value.AddDays(1));

        var metricKey = (q.metric ?? "RSRP").Trim().ToUpperInvariant();

        // Include band & network
        var data = query.Select(a => new
        {
            a.lat,
            a.lon,
            a.band,
            a.network,
            rsrp = a.rsrp,

            rsrq = a.rsrq,
            sinr = a.sinr,
            
            prm = metricKey == "RSRP" ? a.rsrp
                : (metricKey == "RSRQ" ? a.rsrq : a.sinr)
        }).ToList();

        double? averageRsrp = query.Where(x => x.rsrp != null).Average(x => (double?)x.rsrp);
        double? averageRsrq = query.Where(x => x.rsrq != null).Average(x => (double?)x.rsrq);
        double? averageSinr = query.Where(x => x.sinr != null).Average(x => (double?)x.sinr);

        GraphStruct CoveragePerfGraph = new GraphStruct();
        var setting = db.thresholds
            .AsNoTracking()
            .FirstOrDefault(x => x.user_id == cf.UserId)
            ?? db.thresholds
                .AsNoTracking()
                .FirstOrDefault(x => x.is_default == 1);

        List<SettingReangeColor>? colorSetting = null;
        if (setting != null && data.Count > 0)
        {
            if (metricKey == "RSRP")
                colorSetting = ParseRangeList(setting.rsrp_json);
            else if (metricKey == "RSRQ")
                colorSetting = ParseRangeList(setting.rsrq_json);
            else if (metricKey == "SINR" || metricKey == "SNR")
                colorSetting = ParseRangeList(setting.sinr_json);

            if (colorSetting != null && colorSetting.Count > 0)
            {
                int total = data.Count;
                var series = new GrapSeries();
                foreach (var s in colorSetting)
                {
                    CoveragePerfGraph.Category.Add(s.range);
                    int matched = data.Count(a => a.prm >= s.min && a.prm <= s.max);
                    float per = total > 0 ? (matched * 100f / total) : 0f;
                    series.data.Add(new { y = Math.Round(per, 2), color = s.color });
                }
                CoveragePerfGraph.series.Add(series);
            }
        }

        message.Data = new
        {
            dataList = data,
            avgRsrp = averageRsrp,
            avgRsrq = averageRsrq,
            avgSinr = averageSinr,
            coverageHole = coverageHoleValue,
            coverageHoleSetting = coverageHoleSetting,
            coverageHoleRaw = coverageHoleRaw,
            colorSetting = colorSetting,
            coveragePerfGraph = CoveragePerfGraph
        };
    }
    catch (Exception ex)
    {
        message.Status = 0;
        message.Message = DisplayMessage.ErrorMessage + " " + SafeException.Get(ex);
    }
    return Json(message);
}

[HttpGet, Route("GetPredictionLog")]
public JsonResult GetPredictionLog(
    int? projectId = null,
    string? token = null,
    DateTime? fromDate = null,
    DateTime? toDate = null,
    string? providers = null,
    string? technology = null,
    string? metric = "RSRP",
    bool isBestTechnology = false,
    string? Band = null,
    string? EARFCN = null,
    string? State = null,
    int pointsInsideBuilding = 0,
    bool loadFilters = false,
    string? coverageHoleJson = null,
    double? coverageHole = null)
{
    var message = new ReturnAPIResponse();
    try
    {
        Thresholds? th = db.thresholds.FirstOrDefault(x => x.user_id == cf.UserId);
        if (th == null)
        {
            th = new Thresholds { user_id = cf.UserId, is_default = 0 };
            db.thresholds.Add(th);
            db.SaveChanges();
        }

        if (!string.IsNullOrWhiteSpace(coverageHoleJson))
            th.coveragehole_json = coverageHoleJson;
        if (coverageHole.HasValue)
            th.coveragehole_value = coverageHole;
        if (!string.IsNullOrWhiteSpace(coverageHoleJson) || coverageHole.HasValue)
            db.SaveChanges();

        string? coverageHoleRaw = !string.IsNullOrWhiteSpace(coverageHoleJson) ? coverageHoleJson : th.coveragehole_json;
        double? coverageHoleValue = coverageHole.HasValue ? coverageHole.Value : th.coveragehole_value;

        IQueryable<tbl_prediction_data> query = db.tbl_prediction_data.AsNoTracking();

        if (projectId.HasValue && projectId != 0)
            query = query.Where(e => e.tbl_project_id == projectId);

        if (!string.IsNullOrEmpty(Band))
            query = query.Where(e => e.band == Band);

        if (!string.IsNullOrEmpty(EARFCN))
            query = query.Where(e => e.earfcn == EARFCN);

        if (fromDate.HasValue)
            query = query.Where(e => e.timestamp >= fromDate);

        if (toDate.HasValue)
            query = query.Where(e => e.timestamp < toDate.Value.AddDays(1));

        var metricKey = (metric ?? "RSRP").ToUpperInvariant();

        // include band & network in result
        var baseRows = query
            .Select(a => new
            {
                a.lat,
                a.lon,
                a.band,
                a.network,
                a.rsrp,
                a.rsrq,
                a.sinr
            })
            .ToList();

        var dataList = baseRows.Select(a => new
        {
            a.lat,
            a.lon,
            a.band,
            a.network,
            a.rsrp,
            a.rsrq,
            a.sinr,
            prm = metricKey == "RSRP"
                ? a.rsrp
                : (metricKey == "RSRQ" ? a.rsrq : a.sinr)
        }).ToList();

        double? averageRsrp = baseRows.Average(x => (double?)x.rsrp);
        double? averageRsrq = baseRows.Average(x => (double?)x.rsrq);
        double? averageSinr = baseRows.Average(x => (double?)x.sinr);

        GraphStruct coveragePerfGraph = new GraphStruct();
        var setting = db.thresholds
            .AsNoTracking()
            .FirstOrDefault(x => x.user_id == cf.UserId)
            ?? db.thresholds
                .AsNoTracking()
                .FirstOrDefault(x => x.is_default == 1);

        List<SettingReangeColor>? settingObj = null;
        if (setting != null && dataList.Count > 0)
        {
            if (metricKey == "RSRP")
                settingObj = ParseRangeList(setting.rsrp_json);
            else if (metricKey == "RSRQ")
                settingObj = ParseRangeList(setting.rsrq_json);
            else if (metricKey == "SINR")
                settingObj = ParseRangeList(setting.sinr_json);

            if (settingObj != null && settingObj.Count > 0)
            {
                int totalCount = dataList.Count;
                GrapSeries seriesObj = new GrapSeries();
                foreach (var s in settingObj)
                {
                    coveragePerfGraph.Category.Add(s.range);
                    int matchedCount = dataList.Count(a => a.prm >= s.min && a.prm <= s.max);
                    float per = totalCount > 0 ? (matchedCount * 100f / totalCount) : 0f;
                    seriesObj.data.Add(new { y = Math.Round(per, 2), color = s.color });
                }
                coveragePerfGraph.series.Add(seriesObj);
            }
        }

        message.Status = 1;
        message.Data = new
        {
            dataList,
            avgRsrp = averageRsrp,
            avgRsrq = averageRsrq,
            avgSinr = averageSinr,
            colorSetting = settingObj,
            coveragePerfGraph = coveragePerfGraph,
            coverageHole = coverageHoleValue,
            coverageHoleRaw = coverageHoleRaw,
            coverageHoleSetting = ParseRangeList(coverageHoleRaw)
        };
    }
    catch (Exception ex)
    {
        message.Status = 0;
        message.Message = DisplayMessage.ErrorMessage + " " + SafeException.Get(ex);
    }
    return Json(message);
}

        [HttpGet, Route("GetPredictionDataForSelectedBuildingPolygonsRaw")]
        public async Task<JsonResult> GetPredictionDataForSelectedBuildingPolygonsRaw(int projectId, string metric)
        {
            try
            {
                var cacheKey = BuildMapViewCacheKey("prediction-building-polygons-raw", projectId, metric ?? "RSRP");
                var cached = await TryGetMapViewCacheAsync<object>(cacheKey);
                if (cached != null)
                    return Json(cached);

                string sqlQuery = @"
                    SELECT
                        tpd.tbl_project_id,
                        tpd.lat, tpd.lon,
                        tpd.rsrp, tpd.rsrq, tpd.sinr,
                        tpd.band, tpd.earfcn
                    FROM tbl_prediction_data AS tpd
                    JOIN map_regions AS mr
                      ON tpd.tbl_project_id = mr.tbl_project_id
                    WHERE tpd.tbl_project_id = {0}
                      AND ST_Contains(
                            mr.region,
                            ST_PointFromText(CONCAT('POINT(', tpd.lon, ' ', tpd.lat, ')'), 4326)
                          );";

                var rows = await db.Set<TempPoint>()
                    .FromSqlRaw(sqlQuery, projectId)
                    .AsNoTracking()
                    .ToListAsync();

                var metricKey = (metric ?? "RSRP").ToUpperInvariant();

                var data = rows.Select(a => new
                {
                    a.lat,
                    a.lon,
                    Prm = metricKey == "RSRP"
                        ? a.rsrp
                        : (metricKey == "RSRQ" ? a.rsrq : a.sinr)
                }).ToList();

                await SetMapViewCacheAsync(cacheKey, data);
                return Json(data);
            }
            catch (Exception ex)
            {
                return Json(new { error = "An error occurred while fetching data.", details = SafeException.Get(ex) });
            }
        }

        // =========================================================
        // ===================== Image Upload ======================
        // =========================================================

        [HttpPost, AllowAnonymous, PublicApiKey, Route("UploadImage")]
        [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("Upload")]
        public async Task<IActionResult> UploadImage(IFormFile file)
        {
            if (file == null || file.Length == 0)
                return BadRequest("No file uploaded.");

            var allowedExts = new[] { ".jpg", ".jpeg", ".png", ".gif" };
            var ext = Path.GetExtension(file.FileName);
            if (string.IsNullOrWhiteSpace(ext) || !allowedExts.Contains(ext.ToLowerInvariant()))
                return BadRequest("Only image files are allowed.");

            var webRootPath = _env.WebRootPath ?? Path.Combine(Directory.GetCurrentDirectory(), "wwwroot");
            var uploadFolder = Path.Combine(webRootPath, "uploaded_images");
            if (!Directory.Exists(uploadFolder)) Directory.CreateDirectory(uploadFolder);

            var fileName = $"{Guid.NewGuid():N}{ext}";
            var filePath = Path.Combine(uploadFolder, fileName);

            await using (var stream = new FileStream(filePath, FileMode.Create))
                await file.CopyToAsync(stream);

            var publicUrl = $"/uploaded_images/{fileName}";
            return Ok(new
            {
                message = "Image uploaded successfully.",
                filename = fileName,
                url = publicUrl
            });
        }

        [HttpPost, AllowAnonymous, PublicApiKey, Route("UploadImageLegacy")]
        [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("Upload")]
        public async Task<IActionResult> UploadImageLegacy(IFormFile file)
        {
            if (file == null || file.Length == 0)
                return BadRequest("No file uploaded.");

            var allowedTypes = new[] { "image/jpeg", "image/png", "image/gif" };
            if (!allowedTypes.Contains(file.ContentType))
                return BadRequest("Only image files are allowed.");

            var webRootPath = _env.WebRootPath ?? Path.Combine(Directory.GetCurrentDirectory(), "wwwroot");
            var uploadFolder = Path.Combine(webRootPath, "uploaded_images");
            if (!Directory.Exists(uploadFolder)) Directory.CreateDirectory(uploadFolder);

            var filePath = Path.Combine(uploadFolder, Path.GetFileName(file.FileName));
            using (var stream = new FileStream(filePath, FileMode.Create))
                await file.CopyToAsync(stream);

            return Ok(new
            {
                message = "Image uploaded successfully.",
                filename = file.FileName
            });
        }

        // =========================================================
        // ==================== Log ingestion ======================
        // =========================================================

        public class NetworkLogPostModel
        {
            [JsonPropertyName("sessionid")]
            public int sessionid { get; set; }

            [JsonPropertyName("data")]
            public List<log_network> data { get; set; } = new();
        }

        [HttpPost, AllowAnonymous, PublicApiKey, Route("log_networkAsync")]
        [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("MobileIngestion")]
        public async Task<JsonResult> log_networkAsync([FromBody] NetworkLogPostModel model)
        {
            var message = new ReturnMessage();
            var ci = CultureInfo.InvariantCulture;

            try
            {
                if (model?.data == null || !model.data.Any())
                {
                    message.Status = 0; message.Message = "No data received.";
                    return Json(message);
                }

                var conn = db.Database.GetDbConnection();
                if (conn.State != System.Data.ConnectionState.Open)
                    await conn.OpenAsync();

                // Mobile ingestion can run before the CSV upload schema setup.
                // Keep older databases compatible with the current EF model.
                await using (var networkSchemaCmd = conn.CreateCommand())
                {
                    networkSchemaCmd.CommandText = @"
                        ALTER TABLE tbl_network_log
                            ADD COLUMN IF NOT EXISTS channel VARCHAR(128) NULL,
                            ADD COLUMN IF NOT EXISTS hotspot LONGTEXT NULL,
                            ADD COLUMN IF NOT EXISTS hotspot_symbol VARCHAR(100) NULL,
                            ADD COLUMN IF NOT EXISTS hotspot_line_json LONGTEXT NULL;";
                    await networkSchemaCmd.ExecuteNonQueryAsync();
                }
                await using (var neighbourSchemaCmd = conn.CreateCommand())
                {
                    neighbourSchemaCmd.CommandText = "ALTER TABLE tbl_network_log_neighbour ADD COLUMN IF NOT EXISTS channel VARCHAR(128) NULL;";
                    await neighbourSchemaCmd.ExecuteNonQueryAsync();
                }

                // Pre-prepare polygon lookup command
                await using var polyCmd = conn.CreateCommand();
                polyCmd.CommandText = @"
                    SELECT id
                    FROM map_regions
                    WHERE ST_Contains(
                            region,
                            ST_GeomFromText(CONCAT('POINT(', @lon, ' ', @lat, ')'), 4326)
                          )
                    LIMIT 1;";

                var pLon = polyCmd.CreateParameter(); pLon.ParameterName = "@lon"; polyCmd.Parameters.Add(pLon);
                var pLat = polyCmd.CreateParameter(); pLat.ParameterName = "@lat"; polyCmd.Parameters.Add(pLat);

                var logsToInsert = new List<tbl_network_log>(model.data.Count);

                foreach (var item in model.data)
                {
                    var log = new tbl_network_log
                    {
                        session_id = model.sessionid,
                        timestamp = DateTime.TryParse(item.timestamp, ci, DateTimeStyles.RoundtripKind, out var ts)
                            ? ts : (DateTime?)null,

                        lat = float.TryParse(item.lat, NumberStyles.Float, ci, out var latVal)
                            ? latVal : (float?)null,

                        lon = float.TryParse(item.lon, NumberStyles.Float, ci, out var lonVal)
                            ? lonVal : (float?)null,

                        battery = int.TryParse(item.battery, out var batVal)
                            ? batVal : (int?)null,

                        dls = item.dls,
                        uls = item.uls,
                        call_state = item.call_state,
                        hotspot = item.hotspot,
                        apps = item.apps,

                        num_cells = int.TryParse(item.num_cells, out var ncVal)
                            ? ncVal : (int?)null,

                        network = item.network,
                        m_mcc = int.TryParse(item.m_mcc, out var mccVal)
                            ? mccVal : (int?)null,

                        m_mnc = int.TryParse(item.m_mnc, out var mncVal)
                            ? mncVal : (int?)null,

                        m_alpha_long = item.m_alpha_long,
                        m_alpha_short = item.m_alpha_short,
                        mci = item.mci,
                        pci = item.pci,
                        tac = item.tac,
                        earfcn = item.earfcn,
                        direction = item.direction,
                        channel = string.IsNullOrWhiteSpace(item.channel) ? item.earfcn : item.channel,

                        rssi = float.TryParse(item.rssi, NumberStyles.Float, ci, out var rssiVal)
                            ? rssiVal : (float?)null,

                        rsrp = NetworkLogRadioMetrics.ParseRsrp(item.rsrp, NumberStyles.Float),

                        rsrq = float.TryParse(item.rsrq, NumberStyles.Float, ci, out var rsrqVal)
                            ? rsrqVal : (float?)null,

                        sinr = float.TryParse(item.sinr, NumberStyles.Float, ci, out var sinrVal)
                            ? sinrVal : (float?)null,

                        total_rx_kb = item.total_rx_kb,
                        total_tx_kb = item.total_tx_kb,
                        mos = float.TryParse(item.mos, NumberStyles.Float, ci, out var mosVal)
                            ? mosVal : (float?)null,

                        jitter = float.TryParse(item.jitter, NumberStyles.Float, ci, out var jitterVal)
                            ? jitterVal : (float?)null,

                        latency = float.TryParse(item.latency, NumberStyles.Float, ci, out var latnVal)
                            ? latnVal : (float?)null,

                        packet_loss = float.TryParse(item.packet_loss, NumberStyles.Float, ci, out var lossVal)
                            ? lossVal : (float?)null,

                        dl_tpt = item.dl_tpt,
                        ul_tpt = item.ul_tpt,
                        volte_call = item.volte_call,
                        band = item.band,

                        cqi = float.TryParse(item.cqi, NumberStyles.Float, ci, out var cqiVal)
                            ? cqiVal : (float?)null,

                        bler = item.bler,
                        primary_cell_info_1 = item.primary_cell_info_1,
                        primary_cell_info_2 = item.primary_cell_info_2,
                        all_neigbor_cell_info = item.all_neigbor_cell_info,
                        image_path = item.image_path
                    };

                    if (log.lat.HasValue && log.lon.HasValue)
                    {
                        pLon.Value = log.lon.Value;
                        pLat.Value = log.lat.Value;

                        var obj = await polyCmd.ExecuteScalarAsync();
                        log.polygon_id = (obj == null || obj == DBNull.Value)
                            ? null
                            : (int?)Convert.ToInt32(obj);
                    }

                    logsToInsert.Add(log);
                }

                await db.tbl_network_log.AddRangeAsync(logsToInsert);
                await db.SaveChangesAsync();
                await InvalidateMapViewCachesAsync();

                message.Status = 1;
                message.Message = "Data saved successfully.";
            }
            catch (Exception ex)
            {
                message.Status = 0;
                message.Message = "Error: " + SafeException.Get(ex);
            }
            return Json(message);
        }

        // =========================================================
        // =================== site_prediction CSV =================
        // =========================================================

        public class UploadSitePredictionRequest
        {
            public long ProjectId { get; set; }
            public IFormFile File { get; set; } = default!;
        }

       [HttpPost, Route("UploadSitePredictionCsv")]
[Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("Upload")]
[RequestSizeLimit(200_000_000)]
public async Task<IActionResult> UploadSitePredictionCsv([FromForm] UploadSitePredictionRequest req)
{
    if (req == null || req.ProjectId <= 0 || req.File == null || req.File.Length == 0)
        return BadRequest(new { Status = 0, Message = "ProjectId and CSV file are required." });

    var inserted = 0;
    using var reader = new StreamReader(req.File.OpenReadStream());
    var headerLine = SiteCsvSchema.ReadBoundedHeader(reader);
    var headerError = SiteCsvSchema.ValidateHeader(headerLine, out var headers);
    if (headerError != null)
        return BadRequest(new { Status = 0, Message = headerError });

    if (!await ResourceAccess.Projects(db.tbl_project, User)
        .AnyAsync(project => project.id == req.ProjectId, HttpContext.RequestAborted))
        return NotFound(new { Status = 0, Message = "Project not found." });

    int Col(string name) =>
        Array.FindIndex(headers, h =>
            string.Equals(h.Trim().Trim('"'), name, StringComparison.OrdinalIgnoreCase));

    var idxSite     = Col("site");
    var idxSector   = Col("sector");
    var idxCellId   = Col("cell_id");
    var idxLon      = Col("longitude");
    var idxLat      = Col("latitude");
    var idxPci      = Col("pci");
    var idxAz       = Col("azimuth");
    var idxBand     = Col("band");
    var idxEarfcn   = Col("earfcn");
    var idxFrequency = Col("frequency");
    var idxCluster  = Col("cluster");
    var idxTech     = Col("technology");
    var idxSiteName = Col("site_name");
    var idxTac      = Col("tac");
    var idxBw       = Col("bw");
    var idxTxPower  = Col("maximum_transmission_power_of_resource");
    if (idxTxPower < 0) idxTxPower = Col("tx_power");
    if (idxTxPower < 0) idxTxPower = Col("transmit power");
    var idxRealTxPower = Col("real_transmit_power_of_resource");
    var idxReferenceSignalPower = Col("reference_signal_power");

    var idxMTilt    = Col("m_tilt");     // Ã¢Å“â€¦ ADDED
    var idxETilt    = Col("e_tilt");     // Ã¢Å“â€¦ ADDED
    var idxHeight   = Col("height");     // Ã¢Å“â€¦ ADDED

    var conn = db.Database.GetDbConnection();
    if (conn.State != System.Data.ConnectionState.Open)
        await conn.OpenAsync();

    await EnsureSitePredictionNameColumnsAsync(conn);
    await EnsureSitePredictionCellIdColumnsAsync(conn);
    await EnsureSitePredictionFrequencyColumnsAsync(conn);
    await EnsureSitePredictionBandColumnsAsync(conn);

    var table = new DataTable();
    table.Columns.Add("site", typeof(string));
    table.Columns.Add("sector", typeof(string));
    table.Columns.Add("cell_id", typeof(string));
    table.Columns.Add("site_name", typeof(string));
    table.Columns.Add("longitude", typeof(double));
    table.Columns.Add("latitude", typeof(double));
    table.Columns.Add("tac", typeof(int));
    table.Columns.Add("pci", typeof(int));
    table.Columns.Add("azimuth", typeof(int));
    table.Columns.Add("band", typeof(string));
    table.Columns.Add("earfcn", typeof(int));
    table.Columns.Add("bw", typeof(int));
    table.Columns.Add("tx_power", typeof(double));
    table.Columns.Add("real_transmit_power_of_resource", typeof(double));
    table.Columns.Add("reference_signal_power", typeof(double));
    table.Columns.Add("frequency", typeof(string));
    table.Columns.Add("cluster", typeof(string));
    table.Columns.Add("Technology", typeof(string));
    table.Columns.Add("m_tilt", typeof(int));
    table.Columns.Add("e_tilt", typeof(int));
    table.Columns.Add("height", typeof(double));
    table.Columns.Add("tbl_project_id", typeof(int));

    var skipped = 0;
    string? line;
    while ((line = await reader.ReadLineAsync()) != null)
    {
        if (string.IsNullOrWhiteSpace(line)) continue;

        var cols = SplitCsv(line, headers.Length);
        if (cols.Length != headers.Length)
        {
            skipped++;
            continue;
        }

        if (string.IsNullOrWhiteSpace(cols[idxSite])     ||
            string.IsNullOrWhiteSpace(cols[idxSector])   ||
            string.IsNullOrWhiteSpace(cols[idxCellId])   ||
            string.IsNullOrWhiteSpace(cols[idxLon])      ||
            string.IsNullOrWhiteSpace(cols[idxLat])      ||
            string.IsNullOrWhiteSpace(cols[idxPci])      ||
            string.IsNullOrWhiteSpace(cols[idxAz])       ||
            string.IsNullOrWhiteSpace(cols[idxBand])     ||
            string.IsNullOrWhiteSpace(cols[idxEarfcn])   ||
            string.IsNullOrWhiteSpace(cols[idxCluster])  ||
            string.IsNullOrWhiteSpace(cols[idxTech]))
        {
            skipped++;
            continue;
        }

        table.Rows.Add(
            ToDbText(cols[idxSite]),
            ToDbText(cols[idxSector]),
            ToDbText(cols[idxCellId]),
            idxSiteName >= 0 ? ToDbText(cols[idxSiteName]) : DBNull.Value,
            ToDbValue(ToDouble(cols[idxLon])),
            ToDbValue(ToDouble(cols[idxLat])),
            idxTac >= 0 ? ToDbValue(ToInt(cols[idxTac])) : DBNull.Value,
            ToDbValue(ToInt(cols[idxPci])),
            ToDbValue(ToInt(cols[idxAz])),
            ToDbText(NormalizeSitePredictionBand(cols[idxBand], cols[idxTech])),
            ToDbValue(ToInt(cols[idxEarfcn])),
            idxBw >= 0 ? ToDbValue(ToInt(cols[idxBw])) : DBNull.Value,
            idxTxPower >= 0 ? ToDbValue(ToDouble(cols[idxTxPower])) : DBNull.Value,
            idxRealTxPower >= 0 ? ToDbValue(ToDouble(cols[idxRealTxPower])) : DBNull.Value,
            idxReferenceSignalPower >= 0 ? ToDbValue(ToDouble(cols[idxReferenceSignalPower])) : DBNull.Value,
            idxFrequency >= 0 ? ToDbText(cols[idxFrequency]) : DBNull.Value,
            ToDbText(cols[idxCluster]),
            ToDbText(cols[idxTech]),
            ToDbValue(ToInt(cols[idxMTilt])),
            ToDbValue(ToInt(cols[idxETilt])),
            ToDbValue(ToDouble(cols[idxHeight])),
            req.ProjectId);
        inserted++;
    }

    if (table.Rows.Count > 0)
    {
        await InsertSitePredictionRowsInBatchesAsync(conn, table);
    }

    await InvalidateMapViewCachesAsync();

    return Ok(new
    {
        Status = 1,
        Message = "Uploaded.",
        Inserted = inserted,
        Skipped = skipped,
        FrequencyColumnFound = idxFrequency >= 0
    });
}

        private static readonly Dictionary<string, string> SitePredictionColumnMap = new(StringComparer.OrdinalIgnoreCase)
        {
            ["site"] = "site",
            ["site_id"] = "site",
            ["siteId"] = "site",
            ["site_name"] = "site_name",
            ["node_id"] = "node_id",
            ["nodeId"] = "node_id",
            ["node_b_id"] = "node_id",
            ["nodeb_id"] = "node_id",
            ["nodebId"] = "node_id",
            ["sector"] = "sector",
            ["sector_id"] = "sector",
            ["sectorId"] = "sector",
            ["cell_id"] = "cell_id",
            ["cellId"] = "cell_id",
            ["longitude"] = "longitude",
            ["lng"] = "longitude",
            ["lon"] = "longitude",
            ["latitude"] = "latitude",
            ["lat"] = "latitude",
            ["tac"] = "tac",
            ["pci"] = "pci",
            ["azimuth"] = "azimuth",
            ["height"] = "height",
            ["bw"] = "bw",
            ["beamwidth"] = "bw",
            ["bandwidth"] = "bw",
            ["m_tilt"] = "m_tilt",
            ["e_tilt"] = "e_tilt",
            ["maximum_transmission_power_of_resource"] = "tx_power",
            ["maximumTransmissionPowerOfResource"] = "tx_power",
            ["tx_power"] = "tx_power",
            ["txPower"] = "tx_power",
            ["real_transmit_power_of_resource"] = "real_transmit_power_of_resource",
            ["realTransmitPowerOfResource"] = "real_transmit_power_of_resource",
            ["reference_signal_power"] = "reference_signal_power",
            ["referenceSignalPower"] = "reference_signal_power",
            ["rs_power"] = "reference_signal_power",
            ["rsPower"] = "reference_signal_power",
            ["frequency"] = "frequency",
            ["band"] = "band",
            ["earfcn"] = "earfcn",
            ["cluster"] = "cluster",
            ["provider"] = "cluster",
            ["operator_name"] = "cluster",
            ["operatorName"] = "cluster",
            ["network"] = "cluster",
            ["operator"] = "cluster",
            ["Technology"] = "Technology",
            ["technology"] = "Technology"
        };

        private static string? ResolveSitePredictionProviderInput(
            string? provider,
            string? operatorName,
            string? operatorNameSnake,
            string? operatorAlias,
            string? cluster)
        {
            foreach (var candidate in new[] { provider, operatorName, operatorNameSnake, operatorAlias, cluster })
            {
                if (!string.IsNullOrWhiteSpace(candidate))
                    return candidate.Trim();
            }
            return null;
        }

        private static string BuildSitePredictionFilterClause(
            int? site,
            string? cellId,
            string? cluster,
            string? technology,
            string? band,
            int? pci,
            string siteExpr,
            string cellExpr,
            string clusterExpr,
            string projectProviderExpr,
            string technologyExpr,
            string bandExpr,
            string pciExpr)
        {
            var filters = new List<string>();

            if (site.HasValue) filters.Add($"{siteExpr} = @site");
            if (!string.IsNullOrWhiteSpace(cellId)) filters.Add($"CONVERT({cellExpr} USING utf8mb4) COLLATE utf8mb4_unicode_ci = @cell");
            if (!string.IsNullOrWhiteSpace(cluster)) filters.Add($"((CONVERT({clusterExpr} USING utf8mb4) COLLATE utf8mb4_unicode_ci = @clus) OR (CONVERT({projectProviderExpr} USING utf8mb4) COLLATE utf8mb4_unicode_ci = @clus))");
            if (!string.IsNullOrWhiteSpace(technology)) filters.Add($"CONVERT({technologyExpr} USING utf8mb4) COLLATE utf8mb4_unicode_ci = @tech");
            if (!string.IsNullOrWhiteSpace(band)) filters.Add($"CONVERT({bandExpr} USING utf8mb4) COLLATE utf8mb4_unicode_ci = CONVERT(@band USING utf8mb4) COLLATE utf8mb4_unicode_ci");
            if (pci.HasValue) filters.Add($"{pciExpr} = @pci");

            return filters.Count == 0 ? string.Empty : " AND " + string.Join(" AND ", filters);
        }

        private static string BuildSitePredictionDualFilterClause(
            int? site,
            string? cellId,
            string? cluster,
            string? technology,
            string? band,
            int? pci,
            string originalSiteExpr,
            string updatedSiteExpr,
            string originalCellExpr,
            string updatedCellExpr,
            string originalClusterExpr,
            string updatedClusterExpr,
            string originalProjectProviderExpr,
            string updatedProjectProviderExpr,
            string originalTechnologyExpr,
            string updatedTechnologyExpr,
            string originalBandExpr,
            string updatedBandExpr,
            string originalPciExpr,
            string updatedPciExpr)
        {
            var filters = new List<string>();

            if (site.HasValue)
            {
                filters.Add($"(({updatedSiteExpr} = @site) OR ({originalSiteExpr} = @site))");
            }

            if (!string.IsNullOrWhiteSpace(cellId))
            {
                filters.Add($"((CONVERT({updatedCellExpr} USING utf8mb4) COLLATE utf8mb4_unicode_ci = @cell) OR (CONVERT({originalCellExpr} USING utf8mb4) COLLATE utf8mb4_unicode_ci = @cell))");
            }

            if (!string.IsNullOrWhiteSpace(cluster))
            {
                filters.Add($@"(
                    (CONVERT({updatedClusterExpr} USING utf8mb4) COLLATE utf8mb4_unicode_ci = @clus)
                    OR (CONVERT({originalClusterExpr} USING utf8mb4) COLLATE utf8mb4_unicode_ci = @clus)
                    OR (CONVERT({updatedProjectProviderExpr} USING utf8mb4) COLLATE utf8mb4_unicode_ci = @clus)
                    OR (CONVERT({originalProjectProviderExpr} USING utf8mb4) COLLATE utf8mb4_unicode_ci = @clus)
                )");
            }

            if (!string.IsNullOrWhiteSpace(technology))
            {
                filters.Add($"((CONVERT({updatedTechnologyExpr} USING utf8mb4) COLLATE utf8mb4_unicode_ci = @tech) OR (CONVERT({originalTechnologyExpr} USING utf8mb4) COLLATE utf8mb4_unicode_ci = @tech))");
            }

            if (!string.IsNullOrWhiteSpace(band))
            {
                filters.Add($"((CONVERT({updatedBandExpr} USING utf8mb4) COLLATE utf8mb4_unicode_ci = CONVERT(@band USING utf8mb4) COLLATE utf8mb4_unicode_ci) OR (CONVERT({originalBandExpr} USING utf8mb4) COLLATE utf8mb4_unicode_ci = CONVERT(@band USING utf8mb4) COLLATE utf8mb4_unicode_ci))");
            }

            if (pci.HasValue)
            {
                filters.Add($"(({updatedPciExpr} = @pci) OR ({originalPciExpr} = @pci))");
            }

            return filters.Count == 0 ? string.Empty : " AND " + string.Join(" AND ", filters);
        }

        private static void AddSitePredictionFilterParameters(
            DbCommand cmd,
            int? site,
            string? cellId,
            string? cluster,
            string? technology,
            string? band,
            int? pci)
        {
            if (site.HasValue) Add(cmd, "@site", site.Value);
            if (!string.IsNullOrWhiteSpace(cellId)) Add(cmd, "@cell", cellId.Trim());
            if (!string.IsNullOrWhiteSpace(cluster)) Add(cmd, "@clus", cluster.Trim());
            if (!string.IsNullOrWhiteSpace(technology)) Add(cmd, "@tech", technology.Trim());
            if (!string.IsNullOrWhiteSpace(band)) Add(cmd, "@band", band.Trim());
            if (pci.HasValue) Add(cmd, "@pci", pci.Value);
        }

        private static List<int> ParsePolygonIds(string? polygonIdsCsv)
        {
            var result = new List<int>();
            if (string.IsNullOrWhiteSpace(polygonIdsCsv)) return result;

            foreach (var token in polygonIdsCsv.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                if (int.TryParse(token.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && id > 0)
                {
                    result.Add(id);
                }
            }

            return result.Distinct().ToList();
        }

        private static void AddPolygonIdsParameters(DbCommand cmd, IReadOnlyList<int> polygonIds)
        {
            for (var i = 0; i < polygonIds.Count; i++)
            {
                Add(cmd, $"@poly_{i}", polygonIds[i]);
            }
        }

        private static string BuildPolygonFilterClause(
            IReadOnlyList<int> polygonIds,
            string latExpr,
            string lonExpr)
        {
            if (polygonIds == null || polygonIds.Count == 0) return string.Empty;

            var polyParams = string.Join(", ", polygonIds.Select((_, i) => $"@poly_{i}"));

            // Global-safe handling for MySQL geographic SRID 4326:
            // - Polygons are stored from frontend WKT in lat/lng text order.
            // - Matching points should be built with POINT(lon, lat) via the POINT constructor,
            //   not via ST_GeomFromText('POINT(...)'), which can misinterpret axis order.
            // - Use CASE so MySQL never evaluates an invalid fallback branch.
            return $@"
                AND EXISTS (
                    SELECT 1
                    FROM map_regions mr_filter
                    WHERE mr_filter.tbl_project_id = @pid
                      AND mr_filter.id IN ({polyParams})
                      AND CASE
                        WHEN ({latExpr}) BETWEEN -90 AND 90
                          AND ({lonExpr}) BETWEEN -180 AND 180
                        THEN ST_Contains(
                          mr_filter.region,
                          ST_SRID(POINT({lonExpr}, {latExpr}), 4326)
                        )
                        WHEN ({lonExpr}) BETWEEN -90 AND 90
                          AND ({latExpr}) BETWEEN -180 AND 180
                        THEN ST_Contains(
                          mr_filter.region,
                          ST_SRID(POINT({latExpr}, {lonExpr}), 4326)
                        )
                        ELSE 0
                      END = 1
                )";
        }

        private static string? NormalizeSitePredictionOperator(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return null;

            var s = value.Trim().ToLowerInvariant();
            if (s.Contains("airtel") || s.Contains("bharti")) return "airtel";
            if (s.Contains("jio") || s.Contains("reliance")) return "jio";
            if (s == "vi" || s.StartsWith("vi ") || s.StartsWith("vi-") || s.StartsWith("vi_") ||
                s.Contains("vodafone") || s.Contains("vodaphone") || s.Contains("vodafone idea") || s.Contains("idea"))
                return "vi";
            if (s.Contains("bsnl")) return "bsnl";
            return null;
        }

        private static string? ResolveSitePredictionOperator(string? cluster, string? bandRaw, string? earfcnRaw, string? frequency)
        {
            var normalizedCluster = NormalizeSitePredictionOperator(cluster);
            if (!string.IsNullOrWhiteSpace(normalizedCluster))
                return normalizedCluster;

            if (int.TryParse(earfcnRaw?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var earfcn))
            {
                switch (earfcn)
                {
                    case 315:
                        return "airtel";
                    case 3676:
                        return "vi";
                    case 39150:
                        return "jio";
                }
            }

            if (int.TryParse(bandRaw?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var band))
            {
                switch (band)
                {
                    case 1:
                    case 3:
                    case 41:
                        return "airtel";
                    case 8:
                        return "vi";
                    case 5:
                    case 28:
                    case 40:
                    case 78:
                        return "jio";
                }
            }

            var f = frequency?.Trim().ToLowerInvariant() ?? string.Empty;
            if (f.Contains("1800")) return "airtel";
            if (f.Contains("900")) return "vi";
            if (f.Contains("700")) return "jio";
            if (f.Contains("2300")) return "jio";
            if (f.Contains("3300") || f.Contains("3500")) return "jio";

            return null;
        }

        private static string? ReadSitePredictionText(Dictionary<string, object?> row, params string[] keys)
        {
            foreach (var key in keys)
            {
                if (!row.TryGetValue(key, out var value) || value == null || value is DBNull)
                    continue;

                var text = Convert.ToString(value, CultureInfo.InvariantCulture);
                if (!string.IsNullOrWhiteSpace(text))
                    return text;
            }

            return null;
        }

        private static string BuildSitePredictionIdentityKey(Dictionary<string, object?> row, string? provider)
        {
            static string Part(string? value) => value?.Trim() ?? string.Empty;

            return string.Join("|", new[]
            {
                Part(ReadSitePredictionText(row, "site")),
                Part(ReadSitePredictionText(row, "cell_id")),
                Part(ReadSitePredictionText(row, "sector")),
                Part(ReadSitePredictionText(row, "band")),
                Part(provider)
            });
        }

        private static bool HasCompleteSitePredictionIdentity(Dictionary<string, object?> row)
        {
            return !string.IsNullOrWhiteSpace(ReadSitePredictionText(row, "site"))
                && !string.IsNullOrWhiteSpace(ReadSitePredictionText(row, "cell_id"))
                && !string.IsNullOrWhiteSpace(ReadSitePredictionText(row, "sector"))
                && !string.IsNullOrWhiteSpace(ReadSitePredictionText(row, "band"))
                && !string.IsNullOrWhiteSpace(ReadSitePredictionText(row, "provider", "operator_name", "project_provider", "cluster"));
        }

        private static void EnrichSitePredictionRow(Dictionary<string, object?> row)
        {
            var originalCluster = ReadSitePredictionText(row, "original_cluster");
            var clusterValue = ReadSitePredictionText(row, "cluster");
            var optimizedCluster = ReadSitePredictionText(row, "optimized_cluster");
            var projectProvider = ReadSitePredictionText(row, "project_provider");
            var bandRaw = ReadSitePredictionText(row, "band");
            var earfcnRaw = ReadSitePredictionText(row, "earfcn");
            var frequency = ReadSitePredictionText(row, "frequency");

            var rawCluster = originalCluster ?? clusterValue ?? optimizedCluster ?? projectProvider;
            row["raw_cluster"] = rawCluster;

            var normalizedProvider =
                NormalizeSitePredictionOperator(originalCluster)
                ?? NormalizeSitePredictionOperator(clusterValue)
                ?? NormalizeSitePredictionOperator(optimizedCluster)
                ?? NormalizeSitePredictionOperator(projectProvider);

            var provider =
                normalizedProvider
                ?? rawCluster
                ?? ResolveSitePredictionOperator(rawCluster, bandRaw, earfcnRaw, frequency)
                ?? projectProvider;
            if (!string.IsNullOrWhiteSpace(provider))
            {
                row["provider"] = provider;
                row["operator_name"] = provider;
            }
            else if (!string.IsNullOrWhiteSpace(rawCluster))
            {
                row["provider"] = rawCluster;
                row["operator_name"] = rawCluster;
            }

            var identityProvider =
                ReadSitePredictionText(row, "provider")
                ?? ReadSitePredictionText(row, "operator_name")
                ?? projectProvider
                ?? rawCluster;
            var identityKey = BuildSitePredictionIdentityKey(row, identityProvider);
            row["site_prediction_key"] = identityKey;
            row["site_cell_sector_band_operator_key"] = identityKey;
        }

        private async Task EnsureSitePredictionOptimizedTableAsync(DbConnection conn)
        {
            await using (var createCmd = conn.CreateCommand())
            {
                createCmd.CommandText = "CREATE TABLE IF NOT EXISTS site_prediction_optimized LIKE site_prediction;";
                await createCmd.ExecuteNonQueryAsync();
            }

            await EnsureSitePredictionOptimizedScenarioColumnAsync(conn);
            await EnsureSitePredictionOptimizedIdentityAsync(conn);

            var requiredColumns = new (string Name, string Definition)[]
            {
                ("site_prediction_id", "INT NULL"),
                ("is_updated", "TINYINT(1) NOT NULL DEFAULT 1"),
                ("version", "INT NOT NULL DEFAULT 1"),
                ("status", "VARCHAR(20) NULL DEFAULT 'updated'"),
                ("created_at", "DATETIME NULL"),
                ("updated_at", "DATETIME NULL"),
                ("updated_by", "VARCHAR(255) NULL")
            };

            foreach (var column in requiredColumns)
            {
                await using var existsCmd = conn.CreateCommand();
                existsCmd.CommandText = @"
                    SELECT COUNT(*)
                    FROM INFORMATION_SCHEMA.COLUMNS
                    WHERE TABLE_SCHEMA = DATABASE()
                      AND TABLE_NAME = 'site_prediction_optimized'
                      AND COLUMN_NAME = @columnName;";
                Add(existsCmd, "@columnName", column.Name);

                var existsObj = await existsCmd.ExecuteScalarAsync();
                var exists = existsObj != null && existsObj != DBNull.Value && Convert.ToInt32(existsObj) > 0;
                if (exists)
                {
                    continue;
                }

                await using var alterCmd = conn.CreateCommand();
                alterCmd.CommandText = $"ALTER TABLE `site_prediction_optimized` ADD COLUMN `{column.Name}` {column.Definition};";
                await alterCmd.ExecuteNonQueryAsync();
            }

            // Keep one optimized row per source row (sector-level from site_prediction row id).
            await using (var dedupeCmd = conn.CreateCommand())
            {
                dedupeCmd.CommandText = @"
                    DELETE dup
                    FROM site_prediction_optimized dup
                    INNER JOIN site_prediction_optimized keep
                        ON keep.site_prediction_id = dup.site_prediction_id
                       AND keep.scenario = dup.scenario
                       AND keep.id > dup.id
                    WHERE dup.site_prediction_id IS NOT NULL;";
                await dedupeCmd.ExecuteNonQueryAsync();
            }

            await using (var oldUniqueExistsCmd = conn.CreateCommand())
            {
                oldUniqueExistsCmd.CommandText = @"
                    SELECT COUNT(*)
                    FROM INFORMATION_SCHEMA.STATISTICS
                    WHERE TABLE_SCHEMA = DATABASE()
                      AND TABLE_NAME = 'site_prediction_optimized'
                      AND INDEX_NAME = 'uq_spo_site_prediction_id';";
                var oldUniqueExistsObj = await oldUniqueExistsCmd.ExecuteScalarAsync();
                var oldUniqueExists = oldUniqueExistsObj != null &&
                                      oldUniqueExistsObj != DBNull.Value &&
                                      Convert.ToInt32(oldUniqueExistsObj) > 0;
                if (oldUniqueExists)
                {
                    await using var dropOldUniqueCmd = conn.CreateCommand();
                    dropOldUniqueCmd.CommandText = "ALTER TABLE site_prediction_optimized DROP INDEX uq_spo_site_prediction_id;";
                    await dropOldUniqueCmd.ExecuteNonQueryAsync();
                }
            }

            await using (var uniqueExistsCmd = conn.CreateCommand())
            {
                uniqueExistsCmd.CommandText = @"
                    SELECT COUNT(*)
                    FROM INFORMATION_SCHEMA.STATISTICS
                    WHERE TABLE_SCHEMA = DATABASE()
                      AND TABLE_NAME = 'site_prediction_optimized'
                      AND INDEX_NAME = 'uq_spo_site_prediction_scenario';";
                var uniqueExistsObj = await uniqueExistsCmd.ExecuteScalarAsync();
                var uniqueExists = uniqueExistsObj != null &&
                                   uniqueExistsObj != DBNull.Value &&
                                   Convert.ToInt32(uniqueExistsObj) > 0;
                if (!uniqueExists)
                {
                    await using var addUniqueCmd = conn.CreateCommand();
                    addUniqueCmd.CommandText =
                        "ALTER TABLE site_prediction_optimized ADD UNIQUE INDEX uq_spo_site_prediction_scenario (site_prediction_id, scenario);";
                    await addUniqueCmd.ExecuteNonQueryAsync();
                }
            }
        }

        private async Task EnsureSitePredictionOptimizedIdentityAsync(DbConnection conn)
        {
            await using (var createCmd = conn.CreateCommand())
            {
                createCmd.CommandText = "CREATE TABLE IF NOT EXISTS `site_prediction_optimized` LIKE `site_prediction`;";
                await createCmd.ExecuteNonQueryAsync();
            }

            var hasIdColumn = false;
            var idIsAutoIncrement = false;
            var idHasKey = false;
            var idHasUniqueKey = false;
            await using (var idColumnCmd = conn.CreateCommand())
            {
                idColumnCmd.CommandText = @"
                    SELECT EXTRA, COLUMN_KEY
                    FROM INFORMATION_SCHEMA.COLUMNS
                    WHERE TABLE_SCHEMA = DATABASE()
                      AND TABLE_NAME = 'site_prediction_optimized'
                      AND COLUMN_NAME = 'id'
                    LIMIT 1;";

                await using var reader = await idColumnCmd.ExecuteReaderAsync();
                if (await reader.ReadAsync())
                {
                    hasIdColumn = true;
                    var extra = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
                    var columnKey = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
                    idIsAutoIncrement = extra.Contains("auto_increment", StringComparison.OrdinalIgnoreCase);
                    idHasKey = !string.IsNullOrWhiteSpace(columnKey);
                    idHasUniqueKey = columnKey.Equals("PRI", StringComparison.OrdinalIgnoreCase) ||
                                     columnKey.Equals("UNI", StringComparison.OrdinalIgnoreCase);
                }
            }

            if (!hasIdColumn)
            {
                await using var addIdCmd = conn.CreateCommand();
                addIdCmd.CommandText = @"
                    ALTER TABLE `site_prediction_optimized`
                    ADD COLUMN `id` INT NOT NULL AUTO_INCREMENT PRIMARY KEY FIRST;";
                await addIdCmd.ExecuteNonQueryAsync();
                return;
            }

            await using (var normalizeRequiredCmd = conn.CreateCommand())
            {
                normalizeRequiredCmd.CommandText = @"
                    SELECT COUNT(1)
                    FROM (
                        SELECT id
                        FROM `site_prediction_optimized`
                        GROUP BY id
                        HAVING id IS NULL OR id <= 0 OR COUNT(1) > 1
                    ) bad_ids;";
                var normalizeObj = await normalizeRequiredCmd.ExecuteScalarAsync();
                var normalizeRequired = normalizeObj != null &&
                                        normalizeObj != DBNull.Value &&
                                        Convert.ToInt32(normalizeObj) > 0;
                if (normalizeRequired)
                {
                    await using (var seedSequenceCmd = conn.CreateCommand())
                    {
                        seedSequenceCmd.CommandText = "SET @spo_next_id := 0;";
                        await seedSequenceCmd.ExecuteNonQueryAsync();
                    }

                    await using (var normalizeCmd = conn.CreateCommand())
                    {
                        normalizeCmd.CommandText = @"
                        UPDATE `site_prediction_optimized`
                        SET `id` = (@spo_next_id := @spo_next_id + 1)
                        ORDER BY COALESCE(`id`, 0), COALESCE(`site_prediction_id`, 0), COALESCE(`scenario`, 0);";
                        await normalizeCmd.ExecuteNonQueryAsync();
                    }
                }
            }

            if (!idHasUniqueKey)
            {
                await using var addIdUniqueCmd = conn.CreateCommand();
                addIdUniqueCmd.CommandText =
                    "ALTER TABLE `site_prediction_optimized` ADD UNIQUE INDEX `uq_spo_id` (`id`);";
                await addIdUniqueCmd.ExecuteNonQueryAsync();
                idHasKey = true;
                idHasUniqueKey = true;
            }

            if (!idIsAutoIncrement)
            {
                await using var modifyIdCmd = conn.CreateCommand();
                modifyIdCmd.CommandText =
                    "ALTER TABLE `site_prediction_optimized` MODIFY COLUMN `id` INT NOT NULL AUTO_INCREMENT;";
                await modifyIdCmd.ExecuteNonQueryAsync();
            }
        }

        private async Task<bool> EnsureSitePredictionOptimizedScenarioColumnAsync(DbConnection conn)
        {
            await using (var createCmd = conn.CreateCommand())
            {
                createCmd.CommandText = "CREATE TABLE IF NOT EXISTS `site_prediction_optimized` LIKE `site_prediction`;";
                await createCmd.ExecuteNonQueryAsync();
            }

            await using var existsCmd = conn.CreateCommand();
            existsCmd.CommandText = @"
                SELECT COUNT(*)
                FROM INFORMATION_SCHEMA.COLUMNS
                WHERE TABLE_SCHEMA = DATABASE()
                  AND TABLE_NAME = 'site_prediction_optimized'
                  AND COLUMN_NAME = 'scenario';";

            var existsObj = await existsCmd.ExecuteScalarAsync();
            var exists = existsObj != null && existsObj != DBNull.Value && Convert.ToInt32(existsObj) > 0;
            if (exists)
                return false;

            await using var alterCmd = conn.CreateCommand();
            alterCmd.CommandText = @"
                ALTER TABLE `site_prediction_optimized`
                ADD COLUMN `scenario` INT NOT NULL DEFAULT 1 AFTER `site_prediction_id`;";
            await alterCmd.ExecuteNonQueryAsync();
            return true;
        }

        [HttpPost, Route("EnsureSitePredictionOptimizedScenarioColumn")]
        public async Task<IActionResult> EnsureSitePredictionOptimizedScenarioColumn()
        {
            try
            {
                var conn = db.Database.GetDbConnection();
                if (conn.State != ConnectionState.Open)
                    await conn.OpenAsync();

                var created = await EnsureSitePredictionOptimizedScenarioColumnAsync(conn);
                return Ok(new
                {
                    Status = 1,
                    Message = created
                        ? "scenario column created in site_prediction_optimized."
                        : "scenario column already exists in site_prediction_optimized.",
                    Table = "site_prediction_optimized",
                    Column = "scenario",
                    Created = created
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new
                {
                    Status = 0,
                    Message = "Error creating scenario column in site_prediction_optimized.",
                    Details = SafeException.Get(ex)
                });
            }
        }

        private static async Task<HashSet<string>> GetTableColumnSetAsync(DbConnection conn, string tableName)
        {
            var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                SELECT COLUMN_NAME
                FROM INFORMATION_SCHEMA.COLUMNS
                WHERE TABLE_SCHEMA = DATABASE()
                  AND TABLE_NAME = @tableName;";
            Add(cmd, "@tableName", tableName);

            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var name = reader.IsDBNull(0) ? null : reader.GetString(0);
                if (!string.IsNullOrWhiteSpace(name))
                {
                    columns.Add(name);
                }
            }
            return columns;
        }

        private async Task<long?> ResolveSitePredictionProjectIdAsync(
            DbConnection conn,
            DbTransaction? tx,
            IReadOnlyList<Newtonsoft.Json.Linq.JObject> items)
        {
            var explicitProjectIds = new HashSet<long>();
            foreach (var item in items)
            {
                if (TryGetLongToken(item, "project_id", out var projectId) ||
                    TryGetLongToken(item, "projectId", out projectId))
                {
                    if (projectId > 0)
                        explicitProjectIds.Add(projectId);
                }
            }

            if (explicitProjectIds.Count == 1)
                return explicitProjectIds.First();
            if (explicitProjectIds.Count > 1)
                throw new InvalidOperationException("All rows in one scenario must belong to the same project.");

            foreach (var item in items)
            {
                long sourceId = 0;
                if (TryGetLongToken(item, "source_id", out var explicitSourceId))
                {
                    sourceId = explicitSourceId;
                }
                else if (TryGetLongToken(item, "id", out var idValue))
                {
                    sourceId = idValue;
                }

                if (sourceId <= 0)
                    continue;

                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "SELECT tbl_project_id FROM site_prediction WHERE id = @id LIMIT 1;";
                Add(cmd, "@id", sourceId);
                var obj = await cmd.ExecuteScalarAsync();
                if (obj != null &&
                    obj != DBNull.Value &&
                    long.TryParse(Convert.ToString(obj, CultureInfo.InvariantCulture), out var projectId) &&
                    projectId > 0)
                {
                    return projectId;
                }
            }

            return null;
        }

        private async Task<int> ResolveSitePredictionScenarioAsync(
            DbConnection conn,
            DbTransaction tx,
            long projectId,
            IReadOnlyList<Newtonsoft.Json.Linq.JObject> items)
        {
            int requestedScenario = 0;
            foreach (var item in items)
            {
                if (TryGetIntToken(item, "scenario", out var scenario) ||
                    TryGetIntToken(item, "scenario_id", out scenario))
                {
                    if (scenario <= 0 || scenario > 6)
                        throw new InvalidOperationException("Scenario must be between 1 and 6.");

                    if (requestedScenario > 0 && requestedScenario != scenario)
                        throw new InvalidOperationException("All rows in one request must use the same scenario.");

                    requestedScenario = scenario;
                }
            }

            if (requestedScenario > 0)
                return requestedScenario;

            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"
                SELECT DISTINCT scenario
                FROM site_prediction_optimized
                WHERE tbl_project_id = @pid
                  AND scenario BETWEEN 1 AND 6
                ORDER BY scenario;";
            Add(cmd, "@pid", projectId);

            var used = new HashSet<int>();
            await using (var reader = await cmd.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                {
                    if (!reader.IsDBNull(0))
                        used.Add(Convert.ToInt32(reader.GetValue(0)));
                }
            }

            for (var scenario = 1; scenario <= 6; scenario++)
            {
                if (!used.Contains(scenario))
                    return scenario;
            }

            await using var latestCmd = conn.CreateCommand();
            latestCmd.Transaction = tx;
            latestCmd.CommandText = @"
                SELECT scenario
                FROM site_prediction_optimized
                WHERE tbl_project_id = @pid
                  AND scenario BETWEEN 1 AND 6
                GROUP BY scenario
                ORDER BY MAX(COALESCE(updated_at, created_at)) DESC, scenario DESC
                LIMIT 1;";
            Add(latestCmd, "@pid", projectId);

            var latestScenario = await latestCmd.ExecuteScalarAsync();
            if (latestScenario != null && latestScenario != DBNull.Value)
                return Convert.ToInt32(latestScenario);

            throw new InvalidOperationException("No available scenario slot. Please delete an old scenario or send scenario/scenario_id between 1 and 6.");
        }

        // Lowest site scenario slot (1..6) the project does not use yet; null when all are used.
        private static async Task<int?> FindFreeSitePredictionScenarioAsync(DbConnection conn, long projectId)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                SELECT DISTINCT scenario
                FROM site_prediction_optimized
                WHERE tbl_project_id = @pid
                  AND scenario BETWEEN 1 AND 6;";
            Add(cmd, "@pid", projectId);
            var used = new HashSet<int>();
            await using (var reader = await cmd.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                {
                    if (!reader.IsDBNull(0))
                        used.Add(Convert.ToInt32(reader.GetValue(0)));
                }
            }
            for (var scenario = 1; scenario <= 6; scenario++)
            {
                if (!used.Contains(scenario))
                    return scenario;
            }
            return null;
        }

        private static bool TryGetLongToken(Newtonsoft.Json.Linq.JObject item, string key, out long value)
        {
            value = 0;
            return item.TryGetValue(key, StringComparison.OrdinalIgnoreCase, out var token) &&
                   long.TryParse(token?.ToString(), out value);
        }

        private static bool TryGetIntToken(Newtonsoft.Json.Linq.JObject item, string key, out int value)
        {
            value = 0;
            return item.TryGetValue(key, StringComparison.OrdinalIgnoreCase, out var token) &&
                   int.TryParse(token?.ToString(), out value);
        }

        private static bool IsBaselineSaveRequest(IReadOnlyList<Newtonsoft.Json.Linq.JObject> items)
        {
            foreach (var item in items)
            {
                foreach (var key in new[]
                {
                    "save_target",
                    "saveTarget",
                    "target_table",
                    "targetTable",
                    "version",
                    "data_version",
                    "dataVersion",
                    "selected_version",
                    "selectedVersion",
                    "prediction_version",
                    "predictionVersion",
                    "mode",
                    "viewMode"
                })
                {
                    if (!item.TryGetValue(key, StringComparison.OrdinalIgnoreCase, out var token))
                        continue;

                    var value = token?.ToString()?.Trim();
                    if (string.IsNullOrWhiteSpace(value))
                        continue;

                    if (value.Equals("baseline", StringComparison.OrdinalIgnoreCase) ||
                        value.Equals("base", StringComparison.OrdinalIgnoreCase) ||
                        value.Equals("original", StringComparison.OrdinalIgnoreCase) ||
                        value.Equals("site_prediction", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private string ResolveSitePredictionUpdatedBy()
        {
            return User?.FindFirst("UserId")?.Value
                ?? User?.Identity?.Name
                ?? HttpContext?.Session?.GetInt32("UserID")?.ToString()
                ?? "system";
        }

        private static object NormalizeSitePredictionValue(Newtonsoft.Json.Linq.JToken val)
        {
            if (val == null || val.Type == Newtonsoft.Json.Linq.JTokenType.Null)
                return DBNull.Value;

            if (val.Type == Newtonsoft.Json.Linq.JTokenType.Integer)
                return (long)val;

            if (val.Type == Newtonsoft.Json.Linq.JTokenType.Float)
                return (double)val;

            if (val.Type == Newtonsoft.Json.Linq.JTokenType.Boolean)
                return (bool)val;

            var raw = val.ToString();
            return string.IsNullOrWhiteSpace(raw) ? DBNull.Value : raw.Trim();
        }

        private static object NormalizeSitePredictionBandValue(Newtonsoft.Json.Linq.JToken val) =>
            NormalizeSitePredictionValue(val);

        [HttpGet, Route("GetUpdatedSitePrediction")]
        public Task<IActionResult> GetUpdatedSitePrediction(
            [FromQuery] long projectId,
            [FromQuery] int? site = null,
            [FromQuery] string? cell_id = null,
            [FromQuery] string? cluster = null,
            [FromQuery] string? provider = null,
            [FromQuery] string? technology = null,
            [FromQuery] string? band = null,
            [FromQuery] int? pci = null,
            [FromQuery] int limit = 50000,
            [FromQuery] int offset = 0,
            [FromQuery] int? scenario = null)
        {
            return GetSitePrediction(projectId, site, cell_id, cluster, provider, technology, band, pci, limit, offset, "combined", 0, scenario);
        }

        [HttpPost, Route("SaveSitePredictionClusterColor")]
        public async Task<IActionResult> SaveSitePredictionClusterColor([FromBody] SitePredictionClusterColorRequest request)
        {
            var cluster = FirstNonBlank(
                request?.Cluster,
                GetExtraString(request, "cluster", "Cluster"))?.Trim();
            var siteColor = FirstNonBlank(
                request?.ColorCode,
                request?.SiteColorCode,
                request?.SiteColor,
                request?.Color,
                GetExtraString(
                    request,
                    "colorCode",
                    "siteColorCode",
                    "site_color_code",
                    "siteColor",
                    "site_color",
                    "color"))?.Trim();
            var projectId = request?.ProjectId ?? TryParseLong(GetExtraString(request, "projectId", "project_id"));

            if (string.IsNullOrWhiteSpace(cluster))
                return BadRequest(new { Status = 0, Message = "Cluster is required." });

            if (string.IsNullOrWhiteSpace(siteColor))
                return BadRequest(new { Status = 0, Message = "Color code is required." });

            if (!IsSupportedColorCode(siteColor))
                return BadRequest(new { Status = 0, Message = "Send a valid color code like #ff0000, rgb(255,0,0), or hsl(0,100%,50%). Do not send color names like Red." });

            var conn = db.Database.GetDbConnection();
            if (conn.State != ConnectionState.Open)
                await conn.OpenAsync();

            try
            {
                await EnsureSitePredictionColorColumnAsync(conn);

                await using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    UPDATE site_prediction
                    SET site_color = @siteColor
                    WHERE cluster IS NOT NULL
                      AND TRIM(cluster) <> ''
                      AND LOWER(TRIM(cluster)) = LOWER(TRIM(@cluster))
                      AND (@projectId IS NULL OR tbl_project_id = @projectId);";
                AddParam(cmd, "@siteColor", siteColor);
                AddParam(cmd, "@cluster", cluster);
                AddParam(cmd, "@projectId", projectId.HasValue && projectId.Value > 0 ? projectId.Value : DBNull.Value);

                var updated = await cmd.ExecuteNonQueryAsync();
                if (updated <= 0)
                {
                    return NotFound(new
                    {
                        Status = 0,
                        Message = "No site prediction rows found for the supplied cluster.",
                        Data = new { cluster, site_color = siteColor, projectId }
                    });
                }

                return Ok(new
                {
                    Status = 1,
                    Message = "Site prediction cluster color saved.",
                    Data = new
                    {
                        cluster,
                        site_color = siteColor,
                        projectId,
                        rowsUpdated = updated
                    }
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { Status = 0, Message = SafeException.Get(ex) });
            }
        }

        [HttpGet, Route("GetSitePredictionClusterColors")]
        public async Task<IActionResult> GetSitePredictionClusterColors([FromQuery] long? projectId = null)
        {
            var conn = db.Database.GetDbConnection();
            if (conn.State != ConnectionState.Open)
                await conn.OpenAsync();

            try
            {
                await EnsureSitePredictionColorColumnAsync(conn);

                await using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    SELECT
                        TRIM(cluster) AS cluster,
                        MAX(NULLIF(TRIM(site_color), '')) AS site_color,
                        COUNT(*) AS row_count
                    FROM site_prediction
                    WHERE cluster IS NOT NULL
                      AND TRIM(cluster) <> ''
                      AND (@projectId IS NULL OR tbl_project_id = @projectId)
                    GROUP BY TRIM(cluster)
                    ORDER BY TRIM(cluster);";
                AddParam(cmd, "@projectId", projectId.HasValue && projectId.Value > 0 ? projectId.Value : DBNull.Value);

                var rows = new List<object>();
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    rows.Add(new
                    {
                        cluster = reader.IsDBNull(0) ? "" : reader.GetString(0),
                        site_color = reader.IsDBNull(1) ? null : reader.GetString(1),
                        row_count = reader.IsDBNull(2) ? 0 : Convert.ToInt32(reader.GetValue(2))
                    });
                }

                return Ok(new
                {
                    Status = 1,
                    Data = rows
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { Status = 0, Message = SafeException.Get(ex) });
            }
        }

        [HttpGet, Route("GetSitePrediction")]
        public async Task<IActionResult> GetSitePrediction(
            [FromQuery] long projectId,
            [FromQuery] int? site = null,
            [FromQuery] string? cell_id = null,
            [FromQuery] string? cluster = null,
            [FromQuery] string? provider = null,
            [FromQuery] string? technology = null,
            [FromQuery] string? band = null,
            [FromQuery] int? pci = null,
            [FromQuery] int limit = 50000,
            [FromQuery] int offset = 0,
            [FromQuery] string version = "combined",
            [FromQuery] int simple = 0,
            [FromQuery] int? scenario = null,
            [FromQuery(Name = "polygon_ids")] string? polygonIdsCsv = null)
        {
            if (projectId <= 0)
                return BadRequest(new { Status = 0, Message = "projectId is required" });

            var effectiveProviderFilter = string.IsNullOrWhiteSpace(provider) ? cluster : provider;
            var requestedVersion = (version ?? "original").Trim().ToLowerInvariant();
            if (requestedVersion == "updated")
            {
                requestedVersion = "combined";
            }
            if (requestedVersion == "baseline")
            {
                requestedVersion = "original";
            }
            if (requestedVersion == "optimized" || requestedVersion == "optimised" || requestedVersion == "delta")
            {
                requestedVersion = "combined";
            }

            if (requestedVersion != "original" && requestedVersion != "combined")
            {
                return BadRequest(new { Status = 0, Message = "version must be 'original' or 'combined'" });
            }

            var conn = db.Database.GetDbConnection();
            if (conn.State != System.Data.ConnectionState.Open)
                await conn.OpenAsync();

            await EnsureSitePredictionBandColumnsAsync(conn);

            if (requestedVersion == "combined")
            {
                await EnsureSitePredictionOptimizedTableAsync(conn);
            }

            var sourceColumns = await GetTableColumnSetAsync(conn, "site_prediction");
            var optimizedColumns = requestedVersion == "combined"
                ? await GetTableColumnSetAsync(conn, "site_prediction_optimized")
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var sourceNodeColumn = new[] { "node_id", "nodeb_id", "node_b_id" }
                .FirstOrDefault(candidate => sourceColumns.Contains(candidate));
            var optimizedNodeColumn = new[] { "node_id", "nodeb_id", "node_b_id" }
                .FirstOrDefault(candidate => optimizedColumns.Contains(candidate));
            var combinedNodeExpr = !string.IsNullOrWhiteSpace(sourceNodeColumn) || !string.IsNullOrWhiteSpace(optimizedNodeColumn)
                ? $"CONVERT(COALESCE({(string.IsNullOrWhiteSpace(optimizedNodeColumn) ? "NULL" : $"spo.{optimizedNodeColumn}")}, {(string.IsNullOrWhiteSpace(sourceNodeColumn) ? "NULL" : $"sp.{sourceNodeColumn}")}) USING utf8mb4) COLLATE utf8mb4_unicode_ci"
                : "NULL";
            var sourceNodeExpr = !string.IsNullOrWhiteSpace(sourceNodeColumn)
                ? $"CONVERT(sp.{sourceNodeColumn} USING utf8mb4) COLLATE utf8mb4_unicode_ci"
                : "NULL";

            if (scenario.HasValue && scenario.Value > 6)
            {
                return BadRequest(new
                {
                    Status = 0,
                    Message = "Scenario must be between 1 and 6. Please delete an old scenario before creating another one."
                });
            }

            if (scenario.HasValue && scenario.Value <= 0)
            {
                return BadRequest(new { Status = 0, Message = "scenario must be between 1 and 6" });
            }

            await using var cmd = conn.CreateCommand();
            var polygonIds = ParsePolygonIds(polygonIdsCsv);
            var polygonFilterCombined = BuildPolygonFilterClause(
                polygonIds,
                "COALESCE(spo.latitude, sp.latitude)",
                "COALESCE(spo.longitude, sp.longitude)");
            var polygonFilterOriginal = BuildPolygonFilterClause(
                polygonIds,
                "sp.latitude",
                "sp.longitude");
            var filterClause = requestedVersion == "combined"
                ? BuildSitePredictionDualFilterClause(
                    site,
                    cell_id,
                    effectiveProviderFilter,
                    technology,
                    band,
                    pci,
                    "sp.site",
                    "spo.site",
                    "sp.cell_id",
                    "spo.cell_id",
                    "sp.cluster",
                    "spo.cluster",
                    "p.provider",
                    "p.provider",
                    "sp.Technology",
                    "spo.Technology",
                    "sp.band",
                    "spo.band",
                    "sp.pci",
                    "spo.pci")
                : BuildSitePredictionFilterClause(
                    site,
                    cell_id,
                    effectiveProviderFilter,
                    technology,
                    band,
                    pci,
                    "sp.site",
                    "sp.cell_id",
                    "sp.cluster",
                    "p.provider",
                    "sp.Technology",
                    "sp.band",
                    "sp.pci");

            int? activeScenario = null;
            var hasScenarioData = false;
            var hasAnyScenarioData = false;
            if (requestedVersion == "combined" && optimizedColumns.Contains("scenario"))
            {
                if (scenario.HasValue)
                {
                    activeScenario = scenario.Value;
                    await using (var anyScenarioCmd = conn.CreateCommand())
                    {
                        anyScenarioCmd.CommandText = @"
                            SELECT COUNT(1)
                            FROM site_prediction_optimized
                            WHERE tbl_project_id = @pid
                              AND scenario BETWEEN 1 AND 6;";
                        Add(anyScenarioCmd, "@pid", projectId);
                        hasAnyScenarioData = Convert.ToInt32(await anyScenarioCmd.ExecuteScalarAsync() ?? 0) > 0;
                    }

                    await using (var existsScenarioCmd = conn.CreateCommand())
                    {
                        existsScenarioCmd.CommandText = @"
                            SELECT COUNT(1)
                            FROM site_prediction_optimized
                            WHERE tbl_project_id = @pid
                              AND scenario = @scenario;";
                        Add(existsScenarioCmd, "@pid", projectId);
                        Add(existsScenarioCmd, "@scenario", activeScenario.Value);
                        hasScenarioData = Convert.ToInt32(await existsScenarioCmd.ExecuteScalarAsync() ?? 0) > 0;
                    }
                }
                else
                {
                    await using var scenarioCmd = conn.CreateCommand();
                    scenarioCmd.CommandText = @"
                        SELECT scenario
                        FROM site_prediction_optimized
                        WHERE tbl_project_id = @pid
                          AND scenario BETWEEN 1 AND 6
                        GROUP BY scenario
                        ORDER BY scenario
                        LIMIT 1;";
                    Add(scenarioCmd, "@pid", projectId);
                    var scenarioObj = await scenarioCmd.ExecuteScalarAsync();
                    if (scenarioObj != null && scenarioObj != DBNull.Value)
                    {
                        activeScenario = Convert.ToInt32(scenarioObj);
                        hasScenarioData = true;
                        hasAnyScenarioData = true;
                    }
                }
            }

            if (scenario.HasValue && hasAnyScenarioData && !hasScenarioData)
            {
                return Json(new
                {
                    Status = 1,
                    Version = requestedVersion,
                    Scenario = activeScenario,
                    ScenarioName = $"Scenario {activeScenario}",
                    Message = $"Scenario {activeScenario} has no data.",
                    Count = 0,
                    TotalCount = 0,
                    Data = Array.Empty<object>()
                });
            }

            var scenarioFilterClause = hasScenarioData && activeScenario.HasValue
                ? "AND spo.scenario = @scenario"
                : string.Empty;
            var optimizedHasScenarioSelect = optimizedColumns.Contains("scenario") ? "spo.scenario" : "NULL";
            var scenarioSelectExpr = requestedVersion == "combined"
                ? $"{optimizedHasScenarioSelect} AS scenario,"
                : "NULL AS scenario,";

            static string ResolveTxPowerExpr(string alias, HashSet<string> columns)
            {
                if (columns.Contains("tx_power"))
                    return $"{alias}.`tx_power`";
                if (columns.Contains("maximum_transmission_power_of_resource"))
                    return $"{alias}.`maximum_transmission_power_of_resource`";
                return "NULL";
            }

            var baselineTxPowerExpr = ResolveTxPowerExpr("sp", sourceColumns);
            var optimizedTxPowerExpr = ResolveTxPowerExpr("spo", optimizedColumns);
            var mergedTxPowerExpr = requestedVersion == "combined"
                ? $"COALESCE({optimizedTxPowerExpr}, {baselineTxPowerExpr})"
                : baselineTxPowerExpr;

            static string ColumnExpr(string alias, HashSet<string> columns, string column)
                => columns.Contains(column) ? $"{alias}.`{column}`" : "NULL";

            var baselineSecIdExpr = ColumnExpr("sp", sourceColumns, "sec_id");
            var baselineCellSizeExpr = ColumnExpr("sp", sourceColumns, "cellsize");
            var baselineUplinkExpr = ColumnExpr("sp", sourceColumns, "uplink_center_frequency");
            var baselineDownlinkExpr = ColumnExpr("sp", sourceColumns, "downlink_frequency");
            var optimizedSecIdExpr = ColumnExpr("spo", optimizedColumns, "sec_id");
            var optimizedCellSizeExpr = ColumnExpr("spo", optimizedColumns, "cellsize");
            var optimizedUplinkExpr = ColumnExpr("spo", optimizedColumns, "uplink_center_frequency");
            var optimizedDownlinkExpr = ColumnExpr("spo", optimizedColumns, "downlink_frequency");

            cmd.CommandText = requestedVersion == "combined"
                ? $@"
                WITH optimized_rows AS (
                    SELECT
                        original_id,
                        optimized_id,
                        is_updated,
                        version,
                        status,
                        created_at,
                        updated_at,
                        updated_by,
                        scenario,
                        site,
                        site_name,
                        node_id,
                        sector,
                        cell_id,
                        sec_id,
                        longitude,
                        latitude,
                        tac,
                        pci,
                        azimuth,
                        height,
                        bw,
                        m_tilt,
                        e_tilt,
                        maximum_transmission_power_of_resource,
                        real_transmit_power_of_resource,
                        reference_signal_power,
                        cellsize,
                        frequency,
                        band,
                        uplink_center_frequency,
                        downlink_frequency,
                        earfcn,
                        project_provider,
                        original_cluster,
                        optimized_cluster,
                        cluster,
                        tbl_project_id,
                        tbl_upload_id,
                        Technology
                    FROM (
                    SELECT
                        COALESCE(spo.site_prediction_id, sp.id) AS original_id,
                        spo.id AS optimized_id,
                        1 AS is_updated,
                        COALESCE(spo.version, 1) AS version,
                        CONVERT(COALESCE(spo.status, 'updated') USING utf8mb4) COLLATE utf8mb4_unicode_ci AS status,
                        spo.created_at,
                        spo.updated_at,
                        CONVERT(spo.updated_by USING utf8mb4) COLLATE utf8mb4_unicode_ci AS updated_by,
                        {scenarioSelectExpr}
                        CONVERT(COALESCE(spo.site, sp.site) USING utf8mb4) COLLATE utf8mb4_unicode_ci AS site,
                        CONVERT(COALESCE(spo.site_name, sp.site_name) USING utf8mb4) COLLATE utf8mb4_unicode_ci AS site_name,
                        {combinedNodeExpr} AS node_id,
                        CONVERT(COALESCE(spo.sector, sp.sector) USING utf8mb4) COLLATE utf8mb4_unicode_ci AS sector,
                        CONVERT(COALESCE(spo.cell_id, sp.cell_id) USING utf8mb4) COLLATE utf8mb4_unicode_ci AS cell_id,
                        CONVERT(COALESCE({optimizedSecIdExpr}, {baselineSecIdExpr}) USING utf8mb4) COLLATE utf8mb4_unicode_ci AS sec_id,
                        COALESCE(spo.longitude, sp.longitude) AS longitude,
                        COALESCE(spo.latitude, sp.latitude) AS latitude,
                        COALESCE(spo.tac, sp.tac) AS tac,
                        COALESCE(spo.pci, sp.pci) AS pci,
                        COALESCE(spo.azimuth, sp.azimuth) AS azimuth,
                        COALESCE(spo.height, sp.height) AS height,
                        COALESCE(spo.bw, sp.bw) AS bw,
                        COALESCE(spo.m_tilt, sp.m_tilt) AS m_tilt,
                        COALESCE(spo.e_tilt, sp.e_tilt) AS e_tilt,
                        {mergedTxPowerExpr} AS maximum_transmission_power_of_resource,
                        COALESCE(spo.real_transmit_power_of_resource, sp.real_transmit_power_of_resource) AS real_transmit_power_of_resource,
                        COALESCE(spo.reference_signal_power, sp.reference_signal_power) AS reference_signal_power,
                        CONVERT(COALESCE({optimizedCellSizeExpr}, {baselineCellSizeExpr}) USING utf8mb4) COLLATE utf8mb4_unicode_ci AS cellsize,
                        CONVERT(COALESCE(spo.frequency, sp.frequency) USING utf8mb4) COLLATE utf8mb4_unicode_ci AS frequency,
                        CONVERT(COALESCE(spo.band, sp.band) USING utf8mb4) COLLATE utf8mb4_unicode_ci AS band,
                        CONVERT(COALESCE({optimizedUplinkExpr}, {baselineUplinkExpr}) USING utf8mb4) COLLATE utf8mb4_unicode_ci AS uplink_center_frequency,
                        CONVERT(COALESCE({optimizedDownlinkExpr}, {baselineDownlinkExpr}) USING utf8mb4) COLLATE utf8mb4_unicode_ci AS downlink_frequency,
                        COALESCE(spo.earfcn, sp.earfcn) AS earfcn,
                        CONVERT(p.provider USING utf8mb4) COLLATE utf8mb4_unicode_ci AS project_provider,
                        CONVERT(sp.cluster USING utf8mb4) COLLATE utf8mb4_unicode_ci AS original_cluster,
                        CONVERT(spo.cluster USING utf8mb4) COLLATE utf8mb4_unicode_ci AS optimized_cluster,
                        CONVERT(COALESCE(spo.cluster, sp.cluster) USING utf8mb4) COLLATE utf8mb4_unicode_ci AS cluster,
                        COALESCE(spo.tbl_project_id, sp.tbl_project_id) AS tbl_project_id,
                        COALESCE(spo.tbl_upload_id, sp.tbl_upload_id) AS tbl_upload_id,
                        CONVERT(COALESCE(spo.Technology, sp.Technology) USING utf8mb4) COLLATE utf8mb4_unicode_ci AS Technology,
                        ROW_NUMBER() OVER (
                            PARTITION BY
                                COALESCE(spo.site_prediction_id, 0),
                                CONVERT(COALESCE(spo.site, sp.site, '') USING utf8mb4) COLLATE utf8mb4_unicode_ci,
                                CONVERT(COALESCE(spo.sector, sp.sector, '') USING utf8mb4) COLLATE utf8mb4_unicode_ci,
                                CONVERT(COALESCE(spo.cell_id, sp.cell_id, '') USING utf8mb4) COLLATE utf8mb4_unicode_ci
                            ORDER BY spo.id DESC
                        ) AS rn
                    FROM site_prediction_optimized spo
                    LEFT JOIN site_prediction sp ON sp.id = spo.site_prediction_id
                    LEFT JOIN tbl_project p ON p.id = COALESCE(spo.tbl_project_id, sp.tbl_project_id)
                    WHERE COALESCE(spo.tbl_project_id, sp.tbl_project_id) = @pid
                    {scenarioFilterClause}
                    {filterClause}
                    {polygonFilterCombined}
                      AND NOT (
                          (
                              spo.sector IS NULL
                              OR TRIM(CONVERT(spo.sector USING utf8mb4)) = ''
                          )
                          AND COALESCE(spo.cell_id, sp.cell_id) IS NOT NULL
                          AND EXISTS (
                              SELECT 1
                              FROM site_prediction_optimized spo2
                              LEFT JOIN site_prediction sp2 ON sp2.id = spo2.site_prediction_id
                              WHERE COALESCE(spo2.tbl_project_id, sp2.tbl_project_id) = COALESCE(spo.tbl_project_id, sp.tbl_project_id)
                                AND spo2.scenario = spo.scenario
                                AND CONVERT(COALESCE(spo2.site, sp2.site, '') USING utf8mb4) COLLATE utf8mb4_unicode_ci =
                                    CONVERT(COALESCE(spo.site, sp.site, '') USING utf8mb4) COLLATE utf8mb4_unicode_ci
                                AND CONVERT(COALESCE(spo2.cell_id, sp2.cell_id, '') USING utf8mb4) COLLATE utf8mb4_unicode_ci =
                                    CONVERT(COALESCE(spo.cell_id, sp.cell_id, '') USING utf8mb4) COLLATE utf8mb4_unicode_ci
                                AND spo2.id <> spo.id
                                AND spo2.sector IS NOT NULL
                                AND TRIM(CONVERT(spo2.sector USING utf8mb4)) <> ''
                          )
                      )
                    ) ranked_optimized
                    WHERE rn = 1
                ),
                baseline_rows AS (
                    SELECT
                        sp.id AS original_id,
                        NULL AS optimized_id,
                        0 AS is_updated,
                        0 AS version,
                        CONVERT('original' USING utf8mb4) COLLATE utf8mb4_unicode_ci AS status,
                        NULL AS created_at,
                        NULL AS updated_at,
                        NULL AS updated_by,
                        NULL AS scenario,
                        CONVERT(sp.site USING utf8mb4) COLLATE utf8mb4_unicode_ci AS site,
                        CONVERT(sp.site_name USING utf8mb4) COLLATE utf8mb4_unicode_ci AS site_name,
                        {sourceNodeExpr} AS node_id,
                        CONVERT(sp.sector USING utf8mb4) COLLATE utf8mb4_unicode_ci AS sector,
                        CONVERT(sp.cell_id USING utf8mb4) COLLATE utf8mb4_unicode_ci AS cell_id,
                        CONVERT({baselineSecIdExpr} USING utf8mb4) COLLATE utf8mb4_unicode_ci AS sec_id,
                        sp.longitude,
                        sp.latitude,
                        sp.tac,
                        sp.pci,
                        sp.azimuth,
                        sp.height,
                        sp.bw,
                        sp.m_tilt,
                        sp.e_tilt,
                        {baselineTxPowerExpr} AS maximum_transmission_power_of_resource,
                        sp.real_transmit_power_of_resource,
                        sp.reference_signal_power,
                        CONVERT({baselineCellSizeExpr} USING utf8mb4) COLLATE utf8mb4_unicode_ci AS cellsize,
                        CONVERT(sp.frequency USING utf8mb4) COLLATE utf8mb4_unicode_ci AS frequency,
                        CONVERT(sp.band USING utf8mb4) COLLATE utf8mb4_unicode_ci AS band,
                        CONVERT({baselineUplinkExpr} USING utf8mb4) COLLATE utf8mb4_unicode_ci AS uplink_center_frequency,
                        CONVERT({baselineDownlinkExpr} USING utf8mb4) COLLATE utf8mb4_unicode_ci AS downlink_frequency,
                        sp.earfcn,
                        CONVERT(p.provider USING utf8mb4) COLLATE utf8mb4_unicode_ci AS project_provider,
                        CONVERT(sp.cluster USING utf8mb4) COLLATE utf8mb4_unicode_ci AS original_cluster,
                        NULL AS optimized_cluster,
                        CONVERT(sp.cluster USING utf8mb4) COLLATE utf8mb4_unicode_ci AS cluster,
                        sp.tbl_project_id,
                        sp.tbl_upload_id,
                        CONVERT(sp.Technology USING utf8mb4) COLLATE utf8mb4_unicode_ci AS Technology
                    FROM site_prediction sp
                    LEFT JOIN tbl_project p ON p.id = sp.tbl_project_id
                    LEFT JOIN site_prediction_optimized spo ON 1 = 0
                    WHERE sp.tbl_project_id = @pid
                    {filterClause}
                    {polygonFilterOriginal}
                      AND NOT EXISTS (
                          SELECT 1
                          FROM optimized_rows `orw`
                          WHERE
                              CONVERT(COALESCE(`orw`.site, '') USING utf8mb4) COLLATE utf8mb4_unicode_ci =
                                  CONVERT(COALESCE(sp.site, '') USING utf8mb4) COLLATE utf8mb4_unicode_ci
                              AND CONVERT(COALESCE(`orw`.sector, '') USING utf8mb4) COLLATE utf8mb4_unicode_ci =
                                  CONVERT(COALESCE(sp.sector, '') USING utf8mb4) COLLATE utf8mb4_unicode_ci
                      )
                )
                SELECT
                    *
                FROM optimized_rows
                UNION ALL
                SELECT
                    *
                FROM baseline_rows
                ORDER BY is_updated DESC, original_id DESC;"
                : $@"
                SELECT
                    sp.id AS original_id,
                    NULL AS optimized_id,
                    0 AS is_updated,
                    0 AS version,
                    'original' AS status,
                    NULL AS created_at,
                    NULL AS updated_at,
                    NULL AS updated_by,
                    NULL AS scenario,
                    sp.site,
                    sp.site_name,
                    {sourceNodeExpr} AS node_id,
                    sp.sector,
                    sp.cell_id,
                    {baselineSecIdExpr} AS sec_id,
                    sp.longitude,
                    sp.latitude,
                    sp.tac,
                    sp.pci,
                    sp.azimuth,
                    sp.height,
                    sp.bw,
                    sp.m_tilt,
                    sp.e_tilt,
                    {mergedTxPowerExpr} AS maximum_transmission_power_of_resource,
                    sp.real_transmit_power_of_resource,
                    sp.reference_signal_power,
                    {baselineCellSizeExpr} AS cellsize,
                    sp.frequency,
                    sp.band,
                    {baselineUplinkExpr} AS uplink_center_frequency,
                    {baselineDownlinkExpr} AS downlink_frequency,
                    sp.earfcn,
                    CONVERT(p.provider USING utf8mb4) COLLATE utf8mb4_unicode_ci AS project_provider,
                    sp.cluster AS original_cluster,
                    NULL AS optimized_cluster,
                    sp.cluster AS cluster,
                    sp.tbl_project_id,
                    sp.tbl_upload_id,
                    sp.Technology
                FROM site_prediction sp
                LEFT JOIN tbl_project p ON p.id = sp.tbl_project_id
                WHERE sp.tbl_project_id = @pid
                {filterClause}
                {polygonFilterOriginal}
                ORDER BY sp.id DESC;";

            Add(cmd, "@pid", projectId);
            if (hasScenarioData && activeScenario.HasValue)
            {
                Add(cmd, "@scenario", activeScenario.Value);
            }
            AddSitePredictionFilterParameters(cmd, site, cell_id, effectiveProviderFilter, technology, band, pci);
            AddPolygonIdsParameters(cmd, polygonIds);

            var list = new List<Dictionary<string, object?>>();
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < r.FieldCount; i++)
                {
                    row[r.GetName(i)] = await r.IsDBNullAsync(i) ? null : r.GetValue(i);
                }
                EnrichSitePredictionRow(row);
                row["has_complete_identity"] = HasCompleteSitePredictionIdentity(row);
                list.Add(row);
            }

            var pageSize = Math.Clamp(limit, 1, 50000);
            var safeOffset = Math.Max(offset, 0);
            var pagedRows = SliceCachedPage(list, pageSize, safeOffset);
            var simplified = simple == 1;
            List<object> resultRows = simplified
                ? pagedRows.Select(ToSimpleSitePredictionRow).ToList<object>()
                : pagedRows.Cast<object>().ToList();
            var response = new
            {
                Status = 1,
                Version = requestedVersion,
                Scenario = activeScenario,
                ScenarioName = activeScenario.HasValue ? $"Scenario {activeScenario.Value}" : null,
                ScenarioMode = hasScenarioData ? "scenario" : "full_project",
                Count = resultRows.Count,
                TotalCount = list.Count,
                Data = resultRows
            };

            return Json(response);
        }

        private static object ToSimpleSitePredictionRow(Dictionary<string, object?> row)
        {
            static string? ReadString(Dictionary<string, object?> source, params string[] keys)
            {
                foreach (var key in keys)
                {
                    if (!source.TryGetValue(key, out var value) || value == null) continue;
                    var text = Convert.ToString(value)?.Trim();
                    if (!string.IsNullOrWhiteSpace(text)) return text;
                }
                return null;
            }

            static double? ReadDouble(Dictionary<string, object?> source, params string[] keys)
            {
                foreach (var key in keys)
                {
                    if (!source.TryGetValue(key, out var value) || value == null) continue;
                    try
                    {
                        if (value is IConvertible) return Convert.ToDouble(value);
                    }
                    catch { }
                }
                return null;
            }

            static int? ReadInt(Dictionary<string, object?> source, params string[] keys)
            {
                foreach (var key in keys)
                {
                    if (!source.TryGetValue(key, out var value) || value == null) continue;
                    try
                    {
                        if (value is IConvertible) return Convert.ToInt32(value);
                    }
                    catch { }
                }
                return null;
            }

            return new
            {
                id = ReadInt(row, "original_id", "id"),
                optimizedId = ReadInt(row, "optimized_id"),
                scenario = ReadInt(row, "scenario"),
                isUpdated = ReadInt(row, "is_updated") ?? 0,
                status = ReadString(row, "status") ?? "original",
                version = ReadInt(row, "version") ?? 0,
                projectId = ReadInt(row, "tbl_project_id"),
                site = ReadString(row, "site"),
                siteName = ReadString(row, "site_name"),
                nodeId = ReadString(row, "node_id", "nodeb_id", "node_b_id"),
                sector = ReadString(row, "sector"),
                secId = ReadString(row, "sec_id"),
                cellId = ReadString(row, "cell_id"),
                lat = ReadDouble(row, "latitude", "lat"),
                lng = ReadDouble(row, "longitude", "lon", "lng"),
                azimuth = ReadDouble(row, "azimuth"),
                height = ReadDouble(row, "height"),
                bw = ReadDouble(row, "bw"),
                mTilt = ReadDouble(row, "m_tilt"),
                eTilt = ReadDouble(row, "e_tilt"),
                band = ReadString(row, "band"),
                earfcn = ReadString(row, "earfcn"),
                pci = ReadInt(row, "pci"),
                tac = ReadString(row, "tac"),
                technology = ReadString(row, "Technology", "technology"),
                provider = ReadString(row, "provider", "operator_name", "project_provider", "cluster"),
                operatorName = ReadString(row, "operator_name", "provider", "project_provider", "cluster"),
                sitePredictionKey = ReadString(row, "site_prediction_key", "site_cell_sector_band_operator_key"),
                siteCellSectorBandOperatorKey = ReadString(row, "site_cell_sector_band_operator_key", "site_prediction_key"),
                cellsize = ReadString(row, "cellsize", "cell_size", "cellSize"),
                frequency = ReadString(row, "frequency"),
                uplink_center_frequency = ReadString(row, "uplink_center_frequency", "uplink_frequency", "uplinkCenterFrequency", "uplinkFrequency"),
                downlink_frequency = ReadString(row, "downlink_frequency", "download_frequency", "downlinkFrequency", "downloadFrequency"),
                real_transmit_power_of_resource = ReadDouble(row, "real_transmit_power_of_resource", "realTransmitPowerOfResource"),
                txPower = ReadDouble(row, "maximum_transmission_power_of_resource", "tx_power"),
                rsPower = ReadDouble(row, "reference_signal_power")
            };
        }

        [HttpGet, Route("CompareSitePrediction")]
        public async Task<IActionResult> CompareSitePrediction(
            [FromQuery] long projectId,
            [FromQuery] int? site = null,
            [FromQuery] string? cell_id = null,
            [FromQuery] string? cluster = null,
            [FromQuery] string? technology = null,
            [FromQuery] string? band = null,
            [FromQuery] int? pci = null,
            [FromQuery] int limit = 50000,
            [FromQuery] int offset = 0,
            [FromQuery] int? scenario = null)
        {
            if (projectId <= 0)
                return BadRequest(new { Status = 0, Message = "projectId is required" });
            if (scenario.HasValue && (scenario.Value <= 0 || scenario.Value > 6))
                return BadRequest(new { Status = 0, Message = "scenario must be between 1 and 6" });

            var conn = db.Database.GetDbConnection();
            if (conn.State != System.Data.ConnectionState.Open)
                await conn.OpenAsync();

            var sourceColumns = await GetTableColumnSetAsync(conn, "site_prediction");
            var optimizedColumns = await GetTableColumnSetAsync(conn, "site_prediction_optimized");
            var compareScenarioClause = scenario.HasValue && optimizedColumns.Contains("scenario")
                ? "AND spo.scenario = @scenario"
                : string.Empty;
            var optimizedOnlyColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "site_prediction_id",
                "is_updated",
                "version",
                "status",
                "created_at",
                "updated_at",
                "updated_by"
            };
            var commonColumns = sourceColumns
                .Where(col => optimizedColumns.Contains(col) && !optimizedOnlyColumns.Contains(col))
                .OrderBy(col => col.Equals("id", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(col => col, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (commonColumns.Count == 0)
            {
                return StatusCode(500, new
                {
                    Status = 0,
                    Message = "No common columns found between site_prediction and site_prediction_optimized."
                });
            }

            await using var cmd = conn.CreateCommand();
            var filterClause = BuildSitePredictionDualFilterClause(
                site,
                cell_id,
                cluster,
                technology,
                band,
                pci,
                "sp.site",
                "spo.site",
                "sp.cell_id",
                "spo.cell_id",
                "sp.cluster",
                "spo.cluster",
                "p.provider",
                "p.provider",
                "sp.Technology",
                "spo.Technology",
                "sp.band",
                "spo.band",
                "sp.pci",
                "spo.pci");
            var compareSelectColumns = string.Join(
                ",\n                    ",
                commonColumns.SelectMany(col => new[]
                {
                    $"sp.`{col}` AS `original_{col}`",
                    $"spo.`{col}` AS `updated_{col}`"
                }));

            cmd.CommandText = $@"
                SELECT
                    {compareSelectColumns}
                FROM site_prediction_optimized spo
                LEFT JOIN site_prediction sp
                    ON sp.id = spo.site_prediction_id
                LEFT JOIN tbl_project p ON p.id = COALESCE(sp.tbl_project_id, spo.tbl_project_id)
                WHERE spo.tbl_project_id = @pid
                {compareScenarioClause}
                {filterClause}
                ORDER BY COALESCE(sp.id, spo.site_prediction_id, spo.id) DESC
                LIMIT @limit OFFSET @offset;";

            Add(cmd, "@pid", projectId);
            Add(cmd, "@limit", Math.Clamp(limit, 1, 5000));
            Add(cmd, "@offset", Math.Max(offset, 0));
            if (scenario.HasValue && optimizedColumns.Contains("scenario"))
            {
                Add(cmd, "@scenario", scenario.Value);
            }
            AddSitePredictionFilterParameters(cmd, site, cell_id, cluster, technology, band, pci);

            var allRows = new List<CompareSitePredictionCacheRow>();

            await using var r = await cmd.ExecuteReaderAsync();
            var baselineOrdinals = commonColumns.ToDictionary(
                col => col,
                col => r.GetOrdinal($"original_{col}"),
                StringComparer.OrdinalIgnoreCase);
            var optimizedOrdinals = commonColumns.ToDictionary(
                col => col,
                col => r.GetOrdinal($"updated_{col}"),
                StringComparer.OrdinalIgnoreCase);

            while (await r.ReadAsync())
            {
                var baselineRow = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                var optimizedRow = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

                foreach (var col in commonColumns)
                {
                    var baselineOrdinal = baselineOrdinals[col];
                    var optimizedOrdinal = optimizedOrdinals[col];
                    baselineRow[col] = await r.IsDBNullAsync(baselineOrdinal) ? null : r.GetValue(baselineOrdinal);
                    optimizedRow[col] = await r.IsDBNullAsync(optimizedOrdinal) ? null : r.GetValue(optimizedOrdinal);
                }

                allRows.Add(new CompareSitePredictionCacheRow
                {
                    baseline = baselineRow,
                    optimized = optimizedRow
                });
            }

            var pagedRows = SliceCachedPage(allRows, Math.Clamp(limit, 1, 50000), Math.Max(offset, 0));
            var response = new
            {
                Status = 1,
                baseline = pagedRows.Select(x => new { baseline = x.baseline }).ToList(),
                optimized = pagedRows.Select(x => new { optimized = x.optimized }).ToList()
            };

            return Json(response);
        }

        [HttpPost, Route("UpdateSitePrediction")]
        public async Task<IActionResult> UpdateSitePrediction()
        {
            long currentItemId = 0;
            try
            {
                using var reader = new System.IO.StreamReader(Request.Body);
                var body = await reader.ReadToEndAsync();
                if (string.IsNullOrWhiteSpace(body))
                    return BadRequest(new { Status = 0, Message = "Empty payload" });

                var payloadTokens = Newtonsoft.Json.JsonConvert.DeserializeObject<Newtonsoft.Json.Linq.JToken>(body);
                if (payloadTokens == null)
                    return BadRequest(new { Status = 0, Message = "Invalid JSON" });

                var items = new List<Newtonsoft.Json.Linq.JObject>();
                if (payloadTokens is Newtonsoft.Json.Linq.JArray arr)
                {
                    foreach (var token in arr)
                    {
                        if (token is Newtonsoft.Json.Linq.JObject obj) items.Add(obj);
                    }
                }
                else if (payloadTokens is Newtonsoft.Json.Linq.JObject obj)
                { 
                    items.Add(obj);
                }
                else
                {
                    return BadRequest(new { Status = 0, Message = "Expected JSON object or array" });
                }

                if (items.Count == 0)
                    return Ok(new { Status = 1, Message = "No items to update" });

                await using var conn = new MySqlConnection(_connectionProvider.GetConnectionString());
                await conn.OpenAsync(HttpContext.RequestAborted);

                await EnsureSitePredictionNameColumnsAsync(conn);
                await EnsureSitePredictionOptimizedTableAsync(conn);
                var sourceColumns = await GetTableColumnSetAsync(conn, "site_prediction");
                var optimizedColumns = await GetTableColumnSetAsync(conn, "site_prediction_optimized");
                var saveToBaseline = IsBaselineSaveRequest(items);
                var reservedOptimizedColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "id",
                    "site_prediction_id",
                    "scenario",
                    "scenario_id",
                    "is_updated",
                    "version",
                    "status",
                    "created_at",
                    "updated_at",
                    "updated_by"
                };
                var copyColumns = sourceColumns
                    .Where(col => optimizedColumns.Contains(col) && !reservedOptimizedColumns.Contains(col))
                    .ToList();

                if (copyColumns.Count == 0)
                {
                    throw new InvalidOperationException("No common columns found between site_prediction and site_prediction_optimized.");
                }

                var insertColumnList = string.Join(
                    ",\n                                    ",
                    copyColumns.Select(col => $"`{col}`"));
                var selectColumnList = string.Join(
                    ",\n                                    ",
                    copyColumns.Select(col => $"sp.`{col}`"));

                int totalUpdated = 0;
                var requestedIds = new List<long>();
                var updatedIds = new List<long>();
                var skippedIds = new List<long>();
                var updatedBy = ResolveSitePredictionUpdatedBy();

                await using var tx = await conn.BeginTransactionAsync();
                var scenarioProjectId = await ResolveSitePredictionProjectIdAsync(conn, tx, items);
                if (!scenarioProjectId.HasValue || scenarioProjectId.Value <= 0)
                {
                    await tx.RollbackAsync();
                    return BadRequest(new
                    {
                        Status = 0,
                        Message = saveToBaseline
                            ? "project_id is required to save baseline site prediction changes."
                            : "project_id is required to save an optimized scenario."
                    });
                }

                if (saveToBaseline)
                {
                    var reservedSourceColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    {
                        "id",
                        "tbl_project_id",
                        "project_id",
                        "projectId",
                        "scenario",
                        "scenario_id",
                        "save_target",
                        "saveTarget",
                        "target_table",
                        "targetTable",
                        "move_entire_site",
                        "site_id_selector",
                        "site_selector",
                        "sector_selector"
                    };

                    var baselineItemIndex = 0;
                    foreach (var item in items)
                    {
                        baselineItemIndex++;
                        long parsedLookupId = 0;
                        var hasLookupId =
                            item.TryGetValue("id", StringComparison.OrdinalIgnoreCase, out var idToken) &&
                            long.TryParse(idToken.ToString(), out parsedLookupId) &&
                            parsedLookupId > 0;
                        var lookupId = hasLookupId ? parsedLookupId : baselineItemIndex;

                        if (hasLookupId)
                        {
                            currentItemId = lookupId;
                            requestedIds.Add(lookupId);
                        }

                        long? explicitSourceId = null;
                        if (item.TryGetValue("source_id", StringComparison.OrdinalIgnoreCase, out var sourceIdToken) &&
                            long.TryParse(sourceIdToken.ToString(), out var parsedSourceId) &&
                            parsedSourceId > 0)
                        {
                            explicitSourceId = parsedSourceId;
                        }

                        long? explicitSiteId = null;
                        string? explicitSiteSelectorText = null;
                        if (item.TryGetValue("site_id_selector", StringComparison.OrdinalIgnoreCase, out var siteIdToken) &&
                            long.TryParse(siteIdToken.ToString(), out var parsedSiteId))
                        {
                            explicitSiteId = parsedSiteId;
                        }
                        if (item.TryGetValue("site_id_selector", StringComparison.OrdinalIgnoreCase, out var siteSelectorToken))
                        {
                            var rawSiteSelector = siteSelectorToken?.ToString()?.Trim();
                            if (!string.IsNullOrWhiteSpace(rawSiteSelector))
                                explicitSiteSelectorText = rawSiteSelector;
                        }
                        if (string.IsNullOrWhiteSpace(explicitSiteSelectorText) &&
                            item.TryGetValue("site_selector", StringComparison.OrdinalIgnoreCase, out var altSiteSelectorToken))
                        {
                            var rawAltSiteSelector = altSiteSelectorToken?.ToString()?.Trim();
                            if (!string.IsNullOrWhiteSpace(rawAltSiteSelector))
                                explicitSiteSelectorText = rawAltSiteSelector;
                        }

                        string? explicitSectorSelectorText = null;
                        if (item.TryGetValue("sector_selector", StringComparison.OrdinalIgnoreCase, out var sectorSelectorToken))
                        {
                            var rawSectorSelector = sectorSelectorToken?.ToString()?.Trim();
                            if (!string.IsNullOrWhiteSpace(rawSectorSelector))
                                explicitSectorSelectorText = rawSectorSelector;
                        }

                        var hasSiteSectorSelector =
                            !string.IsNullOrWhiteSpace(explicitSiteSelectorText) &&
                            !string.IsNullOrWhiteSpace(explicitSectorSelectorText);
                        var moveEntireSite =
                            item.TryGetValue("move_entire_site", StringComparison.OrdinalIgnoreCase, out var moveEntireSiteToken) &&
                            bool.TryParse(moveEntireSiteToken.ToString(), out var parsedMoveEntireSite) &&
                            parsedMoveEntireSite;
                        var hasWholeSiteSelector =
                            moveEntireSite &&
                            !string.IsNullOrWhiteSpace(explicitSiteSelectorText);

                        long? sourceId = explicitSourceId;
                        long? siteId = explicitSiteId;

                        if (!sourceId.HasValue && !siteId.HasValue && hasLookupId)
                        {
                            await using var existsCmd = conn.CreateCommand();
                            existsCmd.Transaction = tx;
                            existsCmd.CommandText = "SELECT COUNT(*) FROM site_prediction WHERE id = @id;";
                            Add(existsCmd, "@id", lookupId);
                            var existsObj = await existsCmd.ExecuteScalarAsync();
                            var rowExists = existsObj != null && existsObj != DBNull.Value && Convert.ToInt32(existsObj) > 0;

                            if (rowExists) sourceId = lookupId;
                            else siteId = lookupId;
                        }

                        if (!sourceId.HasValue && !siteId.HasValue && !hasSiteSectorSelector && !hasWholeSiteSelector)
                        {
                            skippedIds.Add(lookupId);
                            continue;
                        }

                        var updates = new List<string>();
                        var parameters = new Dictionary<string, object?>();
                        var seenDbColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                        foreach (var prop in item.Properties())
                        {
                            var key = prop.Name;
                            if (key.Equals("id", StringComparison.OrdinalIgnoreCase)) continue;
                            if (key.Equals("source_id", StringComparison.OrdinalIgnoreCase)) continue;
                            if (reservedSourceColumns.Contains(key)) continue;

                            string? dbColumn = null;
                            if (key.Equals("node_id", StringComparison.OrdinalIgnoreCase) ||
                                key.Equals("nodeId", StringComparison.OrdinalIgnoreCase) ||
                                key.Equals("node_b_id", StringComparison.OrdinalIgnoreCase) ||
                                key.Equals("nodeb_id", StringComparison.OrdinalIgnoreCase) ||
                                key.Equals("nodebId", StringComparison.OrdinalIgnoreCase))
                            {
                                dbColumn = new[] { "node_id", "nodeb_id", "node_b_id" }
                                    .FirstOrDefault(candidate => sourceColumns.Contains(candidate));
                            }
                            else if (SitePredictionColumnMap.TryGetValue(key, out var mappedColumn))
                            {
                                dbColumn = mappedColumn;
                            }
                            else if (!string.IsNullOrWhiteSpace(key) &&
                                     sourceColumns.Contains(key) &&
                                     !reservedSourceColumns.Contains(key))
                            {
                                dbColumn = key;
                            }

                            if (!string.IsNullOrWhiteSpace(dbColumn) && sourceColumns.Contains(dbColumn))
                            {
                                if (!seenDbColumns.Add(dbColumn)) continue;
                                string paramName = "@" + key + "_" + lookupId;
                                updates.Add($"sp.`{dbColumn}` = {paramName}");
                                parameters[paramName] = dbColumn.Equals("band", StringComparison.OrdinalIgnoreCase)
                                    ? NormalizeSitePredictionBandValue(prop.Value)
                                    : NormalizeSitePredictionValue(prop.Value);
                            }
                        }

                        if (updates.Count == 0)
                        {
                            skippedIds.Add(lookupId);
                            continue;
                        }

                        var sql = sourceId.HasValue
                            ? $@"
                                UPDATE site_prediction sp
                                SET {string.Join(", ", updates)}
                                WHERE sp.id = @sourceId_{lookupId}
                                  AND sp.tbl_project_id = @scenarioProjectId_{lookupId};"
                            : hasWholeSiteSelector
                                ? $@"
                                UPDATE site_prediction sp
                                SET {string.Join(", ", updates)}
                                WHERE CONVERT(sp.site USING utf8mb4) COLLATE utf8mb4_unicode_ci = @targetSiteText_{lookupId}
                                  AND sp.tbl_project_id = @scenarioProjectId_{lookupId};"
                                : hasSiteSectorSelector
                                    ? $@"
                                UPDATE site_prediction sp
                                SET {string.Join(", ", updates)}
                                WHERE CONVERT(sp.site USING utf8mb4) COLLATE utf8mb4_unicode_ci = @targetSiteText_{lookupId}
                                  AND CONVERT(sp.sector USING utf8mb4) COLLATE utf8mb4_unicode_ci = @targetSectorText_{lookupId}
                                  AND sp.tbl_project_id = @scenarioProjectId_{lookupId};"
                                    : $@"
                                UPDATE site_prediction sp
                                SET {string.Join(", ", updates)}
                                WHERE sp.site = @targetSite_{lookupId}
                                  AND sp.tbl_project_id = @scenarioProjectId_{lookupId};";

                        await using var cmd = conn.CreateCommand();
                        cmd.Transaction = tx;
                        cmd.CommandText = sql;
                        Add(cmd, $"@scenarioProjectId_{lookupId}", scenarioProjectId.Value);
                        if (sourceId.HasValue) Add(cmd, $"@sourceId_{lookupId}", sourceId.Value);
                        else if (hasWholeSiteSelector)
                        {
                            Add(cmd, $"@targetSiteText_{lookupId}", explicitSiteSelectorText!);
                        }
                        else if (hasSiteSectorSelector)
                        {
                            Add(cmd, $"@targetSiteText_{lookupId}", explicitSiteSelectorText!);
                            Add(cmd, $"@targetSectorText_{lookupId}", explicitSectorSelectorText!);
                        }
                        else Add(cmd, $"@targetSite_{lookupId}", siteId!.Value);

                        foreach (var kvp in parameters)
                        {
                            Add(cmd, kvp.Key, kvp.Value ?? DBNull.Value);
                        }

                        int rows = await cmd.ExecuteNonQueryAsync();
                        totalUpdated += rows;
                        if (rows > 0) updatedIds.Add(lookupId);
                        else skippedIds.Add(lookupId);
                    }

                    await tx.CommitAsync();
                    await InvalidateMapViewCachesAsync();

                    return Ok(new
                    {
                        Status = 1,
                        Message = $"Successfully updated {totalUpdated} baseline prediction(s)",
                        SavedTable = "site_prediction",
                        BaseTable = "site_prediction",
                        BaseTableUpdated = true,
                        Scenario = (int?)null,
                        ScenarioName = "Baseline",
                        RowsAffected = totalUpdated,
                        Requested = requestedIds.Count,
                        UpdatedIds = updatedIds.Distinct().ToArray(),
                        SkippedIds = skippedIds.Distinct().ToArray()
                    });
                }

                var scenario = await ResolveSitePredictionScenarioAsync(conn, tx, scenarioProjectId.Value, items);

                var itemIndex = 0;
                foreach (var item in items)
                {
                    itemIndex++;
                    long parsedLookupId = 0;
                    var hasLookupId =
                        item.TryGetValue("id", StringComparison.OrdinalIgnoreCase, out var idToken) &&
                        long.TryParse(idToken.ToString(), out parsedLookupId) &&
                        parsedLookupId > 0;
                    var lookupId = hasLookupId ? parsedLookupId : itemIndex;

                    if (hasLookupId)
                    {
                        currentItemId = lookupId;
                        requestedIds.Add(lookupId);
                    }

                    long? explicitSourceId = null;
                    if (item.TryGetValue("source_id", StringComparison.OrdinalIgnoreCase, out var sourceIdToken) &&
                        long.TryParse(sourceIdToken.ToString(), out var parsedSourceId))
                    {
                        explicitSourceId = parsedSourceId;
                    }

                    long? explicitSiteId = null;
                    string? explicitSiteSelectorText = null;
                    if (item.TryGetValue("site_id_selector", StringComparison.OrdinalIgnoreCase, out var siteIdToken) &&
                        long.TryParse(siteIdToken.ToString(), out var parsedSiteId))
                    {
                        explicitSiteId = parsedSiteId;
                    }
                    if (item.TryGetValue("site_id_selector", StringComparison.OrdinalIgnoreCase, out var siteSelectorToken))
                    {
                        var rawSiteSelector = siteSelectorToken?.ToString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(rawSiteSelector))
                        {
                            explicitSiteSelectorText = rawSiteSelector;
                        }
                    }
                    if (string.IsNullOrWhiteSpace(explicitSiteSelectorText) &&
                        item.TryGetValue("site_selector", StringComparison.OrdinalIgnoreCase, out var altSiteSelectorToken))
                    {
                        var rawAltSiteSelector = altSiteSelectorToken?.ToString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(rawAltSiteSelector))
                        {
                            explicitSiteSelectorText = rawAltSiteSelector;
                        }
                    }

                    string? explicitSectorSelectorText = null;
                    if (item.TryGetValue("sector_selector", StringComparison.OrdinalIgnoreCase, out var sectorSelectorToken))
                    {
                        var rawSectorSelector = sectorSelectorToken?.ToString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(rawSectorSelector))
                        {
                            explicitSectorSelectorText = rawSectorSelector;
                        }
                    }
                    var hasSiteSectorSelector =
                        !string.IsNullOrWhiteSpace(explicitSiteSelectorText) &&
                        !string.IsNullOrWhiteSpace(explicitSectorSelectorText);
                    var moveEntireSite =
                        item.TryGetValue("move_entire_site", StringComparison.OrdinalIgnoreCase, out var moveEntireSiteToken) &&
                        bool.TryParse(moveEntireSiteToken.ToString(), out var parsedMoveEntireSite) &&
                        parsedMoveEntireSite;
                    var hasWholeSiteSelector =
                        moveEntireSite &&
                        !string.IsNullOrWhiteSpace(explicitSiteSelectorText);

                    long? sourceId = explicitSourceId;
                    long? siteId = explicitSiteId;

                    if (!sourceId.HasValue && !siteId.HasValue && hasLookupId)
                    {
                        // Backward-compatible resolution:
                        // 1) if id exists as site_prediction.id -> treat as source row id
                        // 2) else treat id as site id
                        await using var existsCmd = conn.CreateCommand();
                        existsCmd.Transaction = tx;
                        existsCmd.CommandText = "SELECT COUNT(*) FROM site_prediction WHERE id = @id;";
                        Add(existsCmd, "@id", lookupId);
                        var existsObj = await existsCmd.ExecuteScalarAsync();
                        var rowExists = existsObj != null && existsObj != DBNull.Value && Convert.ToInt32(existsObj) > 0;

                        if (rowExists) sourceId = lookupId;
                        else siteId = lookupId;
                    }

                    if (!sourceId.HasValue && !siteId.HasValue && !hasSiteSectorSelector && !hasWholeSiteSelector)
                    {
                        skippedIds.Add(lookupId);
                        continue;
                    }

                    var updates = new List<string>();
                    var parameters = new Dictionary<string, object?>();
                    var seenDbColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    foreach (var prop in item.Properties())
                    {
                        var key = prop.Name;
                        if (key.Equals("id", StringComparison.OrdinalIgnoreCase)) continue;
                        if (key.Equals("source_id", StringComparison.OrdinalIgnoreCase)) continue;
                        if (key.Equals("project_id", StringComparison.OrdinalIgnoreCase)) continue;
                        if (key.Equals("projectId", StringComparison.OrdinalIgnoreCase)) continue;
                        if (key.Equals("scenario", StringComparison.OrdinalIgnoreCase)) continue;
                        if (key.Equals("scenario_id", StringComparison.OrdinalIgnoreCase)) continue;
                        if (key.Equals("save_target", StringComparison.OrdinalIgnoreCase)) continue;
                        if (key.Equals("saveTarget", StringComparison.OrdinalIgnoreCase)) continue;
                        if (key.Equals("target_table", StringComparison.OrdinalIgnoreCase)) continue;
                        if (key.Equals("targetTable", StringComparison.OrdinalIgnoreCase)) continue;
                        if (key.Equals("move_entire_site", StringComparison.OrdinalIgnoreCase)) continue;
                        if (key.Equals("site_id_selector", StringComparison.OrdinalIgnoreCase)) continue;
                        if (key.Equals("site_selector", StringComparison.OrdinalIgnoreCase)) continue;
                        if (key.Equals("sector_selector", StringComparison.OrdinalIgnoreCase)) continue;

                        string? dbColumn = null;
                        if (key.Equals("node_id", StringComparison.OrdinalIgnoreCase) ||
                            key.Equals("nodeId", StringComparison.OrdinalIgnoreCase) ||
                            key.Equals("node_b_id", StringComparison.OrdinalIgnoreCase) ||
                            key.Equals("nodeb_id", StringComparison.OrdinalIgnoreCase) ||
                            key.Equals("nodebId", StringComparison.OrdinalIgnoreCase))
                        {
                            dbColumn = new[] { "node_id", "nodeb_id", "node_b_id" }
                                .FirstOrDefault(candidate => optimizedColumns.Contains(candidate));
                        }
                        else if (SitePredictionColumnMap.TryGetValue(key, out var mappedColumn))
                        {
                            dbColumn = mappedColumn;
                        }
                        else if (!string.IsNullOrWhiteSpace(key) &&
                                 optimizedColumns.Contains(key) &&
                                 !reservedOptimizedColumns.Contains(key))
                        {
                            // Allow direct column updates for fields that exist in DB but are
                            // not explicitly listed in SitePredictionColumnMap.
                            dbColumn = key;
                        }

                        if (!string.IsNullOrWhiteSpace(dbColumn))
                        {
                            if (!seenDbColumns.Add(dbColumn)) continue;
                            string paramName = "@" + key + "_" + lookupId;
                            updates.Add($"spo.`{dbColumn}` = {paramName}");
                            parameters[paramName] = dbColumn.Equals("band", StringComparison.OrdinalIgnoreCase)
                                ? NormalizeSitePredictionBandValue(prop.Value)
                                : NormalizeSitePredictionValue(prop.Value);
                        }
                    }

                    if (updates.Count == 0)
                    {
                        skippedIds.Add(lookupId);
                        continue;
                    }

                    await using (var seedCmd = conn.CreateCommand())
                    {
                        seedCmd.Transaction = tx;
                        seedCmd.CommandText = sourceId.HasValue
                            ? $@"
                                INSERT INTO site_prediction_optimized (
                                    site_prediction_id,
                                    scenario,
                                    {insertColumnList},
                                    is_updated,
                                    version,
                                    status,
                                    created_at,
                                    updated_at,
                                    updated_by
                                )
                                SELECT
                                    sp.id,
                                    @scenario,
                                    {selectColumnList},
                                    1,
                                    0,
                                    'updated',
                                    UTC_TIMESTAMP(),
                                    UTC_TIMESTAMP(),
                                    @updatedBy
                                FROM site_prediction sp
                                WHERE sp.id = @sourceId
                                  AND sp.tbl_project_id = @scenarioProjectId
                                  AND NOT EXISTS (
                                      SELECT 1
                                      FROM site_prediction_optimized spo
                                      WHERE spo.site_prediction_id = sp.id
                                        AND spo.scenario = @scenario
                                  );"
                            : hasWholeSiteSelector
                                ? $@"
                                INSERT INTO site_prediction_optimized (
                                    site_prediction_id,
                                    scenario,
                                    {insertColumnList},
                                    is_updated,
                                    version,
                                    status,
                                    created_at,
                                    updated_at,
                                    updated_by
                                )
                                SELECT
                                    sp.id,
                                    @scenario,
                                    {selectColumnList},
                                    1,
                                    0,
                                    'updated',
                                    UTC_TIMESTAMP(),
                                    UTC_TIMESTAMP(),
                                    @updatedBy
                                FROM site_prediction sp
                                WHERE CONVERT(sp.site USING utf8mb4) COLLATE utf8mb4_unicode_ci = @targetSiteText
                                  AND sp.tbl_project_id = @scenarioProjectId
                                  AND NOT EXISTS (
                                      SELECT 1
                                      FROM site_prediction_optimized spo
                                      WHERE spo.site_prediction_id = sp.id
                                        AND spo.scenario = @scenario
                                  );"
                            : hasSiteSectorSelector
                                ? $@"
                                INSERT INTO site_prediction_optimized (
                                    site_prediction_id,
                                    scenario,
                                    {insertColumnList},
                                    is_updated,
                                    version,
                                    status,
                                    created_at,
                                    updated_at,
                                    updated_by
                                )
                                SELECT
                                    sp.id,
                                    @scenario,
                                    {selectColumnList},
                                    1,
                                    0,
                                    'updated',
                                    UTC_TIMESTAMP(),
                                    UTC_TIMESTAMP(),
                                    @updatedBy
                                FROM site_prediction sp
                                WHERE CONVERT(sp.site USING utf8mb4) COLLATE utf8mb4_unicode_ci = @targetSiteText
                                  AND CONVERT(sp.sector USING utf8mb4) COLLATE utf8mb4_unicode_ci = @targetSectorText
                                  AND sp.tbl_project_id = @scenarioProjectId
                                  AND NOT EXISTS (
                                      SELECT 1
                                      FROM site_prediction_optimized spo
                                      WHERE spo.site_prediction_id = sp.id
                                        AND spo.scenario = @scenario
                                  );"
                            : $@"
                                INSERT INTO site_prediction_optimized (
                                    site_prediction_id,
                                    scenario,
                                    {insertColumnList},
                                    is_updated,
                                    version,
                                    status,
                                    created_at,
                                    updated_at,
                                    updated_by
                                )
                                SELECT
                                    sp.id,
                                    @scenario,
                                    {selectColumnList},
                                    1,
                                    0,
                                    'updated',
                                    UTC_TIMESTAMP(),
                                    UTC_TIMESTAMP(),
                                    @updatedBy
                                FROM site_prediction sp
                                WHERE sp.site = @targetSite
                                  AND sp.tbl_project_id = @scenarioProjectId
                                  AND NOT EXISTS (
                                      SELECT 1
                                      FROM site_prediction_optimized spo
                                      WHERE spo.site_prediction_id = sp.id
                                        AND spo.scenario = @scenario
                                  );";

                        Add(seedCmd, "@updatedBy", updatedBy);
                        Add(seedCmd, "@scenario", scenario);
                        Add(seedCmd, "@scenarioProjectId", scenarioProjectId.Value);
                        if (sourceId.HasValue) Add(seedCmd, "@sourceId", sourceId.Value);
                        else if (hasWholeSiteSelector)
                        {
                            Add(seedCmd, "@targetSiteText", explicitSiteSelectorText!);
                        }
                        else if (hasSiteSectorSelector)
                        {
                            Add(seedCmd, "@targetSiteText", explicitSiteSelectorText!);
                            Add(seedCmd, "@targetSectorText", explicitSectorSelectorText!);
                        }
                        else Add(seedCmd, "@targetSite", siteId!.Value);
                        await seedCmd.ExecuteNonQueryAsync();
                    }

                    var sql = sourceId.HasValue
                        ? $@"
                            UPDATE site_prediction_optimized spo
                            SET {string.Join(", ", updates)},
                                spo.is_updated = 1,
                                spo.status = 'updated',
                                spo.version = COALESCE(spo.version, 0) + 1,
                                spo.updated_at = UTC_TIMESTAMP(),
                                spo.updated_by = @updatedBy_{lookupId}
                            WHERE spo.site_prediction_id = @sourceId_{lookupId}
                              AND spo.scenario = @scenario_{lookupId}
                              AND COALESCE(spo.tbl_project_id, 0) = @scenarioProjectId_{lookupId};"
                        : hasWholeSiteSelector
                            ? $@"
                            UPDATE site_prediction_optimized spo
                            LEFT JOIN site_prediction sp ON sp.id = spo.site_prediction_id
                            SET {string.Join(", ", updates)},
                                spo.is_updated = 1,
                                spo.status = 'updated',
                                spo.version = COALESCE(spo.version, 0) + 1,
                                spo.updated_at = UTC_TIMESTAMP(),
                                spo.updated_by = @updatedBy_{lookupId}
                            WHERE (
                                    CONVERT(spo.site USING utf8mb4) COLLATE utf8mb4_unicode_ci = @targetSiteText_{lookupId}
                                    OR CONVERT(sp.site USING utf8mb4) COLLATE utf8mb4_unicode_ci = @targetSiteText_{lookupId}
                                  )
                              AND spo.scenario = @scenario_{lookupId}
                              AND COALESCE(spo.tbl_project_id, sp.tbl_project_id) = @scenarioProjectId_{lookupId};"
                        : hasSiteSectorSelector
                            ? $@"
                            UPDATE site_prediction_optimized spo
                            LEFT JOIN site_prediction sp ON sp.id = spo.site_prediction_id
                            SET {string.Join(", ", updates)},
                                spo.is_updated = 1,
                                spo.status = 'updated',
                                spo.version = COALESCE(spo.version, 0) + 1,
                                spo.updated_at = UTC_TIMESTAMP(),
                                spo.updated_by = @updatedBy_{lookupId}
                            WHERE (
                                    (
                                        CONVERT(spo.site USING utf8mb4) COLLATE utf8mb4_unicode_ci = @targetSiteText_{lookupId}
                                        AND CONVERT(spo.sector USING utf8mb4) COLLATE utf8mb4_unicode_ci = @targetSectorText_{lookupId}
                                    )
                                    OR (
                                        CONVERT(sp.site USING utf8mb4) COLLATE utf8mb4_unicode_ci = @targetSiteText_{lookupId}
                                        AND CONVERT(sp.sector USING utf8mb4) COLLATE utf8mb4_unicode_ci = @targetSectorText_{lookupId}
                                    )
                                  )
                              AND spo.scenario = @scenario_{lookupId}
                              AND COALESCE(spo.tbl_project_id, sp.tbl_project_id) = @scenarioProjectId_{lookupId};"
                        : $@"
                            UPDATE site_prediction_optimized spo
                            LEFT JOIN site_prediction sp ON sp.id = spo.site_prediction_id
                            SET {string.Join(", ", updates)},
                                spo.is_updated = 1,
                                spo.status = 'updated',
                                spo.version = COALESCE(spo.version, 0) + 1,
                                spo.updated_at = UTC_TIMESTAMP(),
                                spo.updated_by = @updatedBy_{lookupId}
                            WHERE (
                                    spo.site = @targetSite_{lookupId}
                                    OR sp.site = @targetSite_{lookupId}
                                  )
                              AND spo.scenario = @scenario_{lookupId}
                              AND COALESCE(spo.tbl_project_id, sp.tbl_project_id) = @scenarioProjectId_{lookupId};";

                    await using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = sql;
                    Add(cmd, $"@updatedBy_{lookupId}", updatedBy);
                    Add(cmd, $"@scenario_{lookupId}", scenario);
                    Add(cmd, $"@scenarioProjectId_{lookupId}", scenarioProjectId.Value);
                    if (sourceId.HasValue) Add(cmd, $"@sourceId_{lookupId}", sourceId.Value);
                    else if (hasWholeSiteSelector)
                    {
                        Add(cmd, $"@targetSiteText_{lookupId}", explicitSiteSelectorText!);
                    }
                    else if (hasSiteSectorSelector)
                    {
                        Add(cmd, $"@targetSiteText_{lookupId}", explicitSiteSelectorText!);
                        Add(cmd, $"@targetSectorText_{lookupId}", explicitSectorSelectorText!);
                    }
                    else Add(cmd, $"@targetSite_{lookupId}", siteId!.Value);

                    foreach (var kvp in parameters)
                    {
                        Add(cmd, kvp.Key, kvp.Value ?? DBNull.Value);
                    }

                    int rows = await cmd.ExecuteNonQueryAsync();
                    totalUpdated += rows;
                    if (rows > 0) updatedIds.Add(lookupId);
                    else skippedIds.Add(lookupId);
                }

                await tx.CommitAsync();
                await InvalidateMapViewCachesAsync();

                return Ok(new
                {
                    Status = 1,
                    Message = $"Successfully updated {totalUpdated} prediction(s)",
                    SavedTable = "site_prediction_optimized",
                    BaseTable = "site_prediction",
                    BaseTableUpdated = false,
                    Scenario = scenario,
                    ScenarioName = $"Scenario {scenario}",
                    RowsAffected = totalUpdated,
                    Requested = requestedIds.Count,
                    UpdatedIds = updatedIds.Distinct().ToArray(),
                    SkippedIds = skippedIds.Distinct().ToArray()
                });
            }
            catch (Exception ex)
            {
                if (ex is InvalidOperationException &&
                    (SafeException.Get(ex).Contains("scenario", StringComparison.OrdinalIgnoreCase) ||
                     SafeException.Get(ex).Contains("project", StringComparison.OrdinalIgnoreCase)))
                {
                    return BadRequest(new
                    {
                        Status = 0,
                        Message = SafeException.Get(ex)
                    });
                }

                return StatusCode(500, new
                {
                    Status = 0,
                    Message = "Error updating site prediction.",
                    FailedId = currentItemId > 0 ? (long?)currentItemId : null,
                    Details = SafeException.Get(ex)
                });
            }
        }

        public class DeleteSitePredictionRequest
        {
            public long ProjectId { get; set; }
            public long? SourceId { get; set; }
            public string? Site { get; set; }
            public string? Sector { get; set; }
            public bool DeleteEntireSite { get; set; }
            public bool OptimizedOnly { get; set; }
        }

        public class DeleteSitePredictionScenarioRequest
        {
            public long ProjectId { get; set; }
            public int Scenario { get; set; }
        }

public class DeleteLtePredictionOptimisedScenarioRequest
{
    public long ProjectId { get; set; }
    public long ScenarioId { get; set; }
}

public class RenameLtePredictionOptimisedScenarioRequest
{
    public long ProjectId { get; set; }
    public long ScenarioId { get; set; }
    public string? ScenarioName { get; set; }
}

[HttpGet, Route("GetSitePredictionScenarios")]
public async Task<IActionResult> GetSitePredictionScenarios([FromQuery] long projectId)
{
    if (projectId <= 0)
        return BadRequest(new { Status = 0, Message = "projectId is required." });

    try
    {
        var conn = db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync();

        await EnsureSitePredictionOptimizedTableAsync(conn);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT
                scenario,
                MAX(COALESCE(updated_at, created_at)) AS latest_at,
                COUNT(*) AS row_count
            FROM site_prediction_optimized
            WHERE tbl_project_id = @pid
              AND scenario BETWEEN 1 AND 6
            GROUP BY scenario
            ORDER BY scenario;";
        Add(cmd, "@pid", projectId);

        var rows = new List<object>();
        await using var reader = await cmd.ExecuteReaderAsync();

        while (await reader.ReadAsync())
        {
            var scenario = reader.IsDBNull(0) ? 0 : Convert.ToInt32(reader.GetValue(0));
            if (scenario <= 0) continue;

            var latestAt = reader.IsDBNull(1) ? null : Convert.ToString(reader.GetValue(1));
            var rowCount = reader.IsDBNull(2) ? 0 : Convert.ToInt32(reader.GetValue(2));

            rows.Add(new
            {
                scenario_id = scenario,
                scenario_name = $"Scenario {scenario}",
                status = "updated",
                row_count = rowCount,
                updated_at = latestAt
            });
        }

        return Ok(new
        {
            Status = 1,
            Message = "Site prediction scenarios fetched.",
            Data = rows
        });
    }
    catch (Exception ex)
    {
        return StatusCode(500, new
        {
            Status = 0,
            Message = "Error fetching site prediction scenarios.",
            Details = SafeException.Get(ex)
        });
    }
}

        [HttpPost, Route("DeleteSitePredictionScenario")]
        public async Task<IActionResult> DeleteSitePredictionScenario([FromBody] DeleteSitePredictionScenarioRequest? model)
        {
            if (model == null)
                return BadRequest(new { Status = 0, Message = "Invalid payload." });

            if (model.ProjectId <= 0)
                return BadRequest(new { Status = 0, Message = "ProjectId is required." });

            if (model.Scenario <= 0 || model.Scenario > 6)
            {
                return BadRequest(new
                {
                    Status = 0,
                    Message = "scenario must be between 1 and 6"
                });
            }

            try
            {
                var conn = db.Database.GetDbConnection();
                if (conn.State != ConnectionState.Open)
                    await conn.OpenAsync();

                await EnsureSitePredictionOptimizedTableAsync(conn);

                await using var tx = await conn.BeginTransactionAsync();
                await using var deleteCmd = conn.CreateCommand();
                deleteCmd.Transaction = tx;
                deleteCmd.CommandText = @"
                    DELETE FROM site_prediction_optimized
                    WHERE tbl_project_id = @pid
                      AND scenario = @scenario;";
                Add(deleteCmd, "@pid", model.ProjectId);
                Add(deleteCmd, "@scenario", model.Scenario);

                var deletedRows = await deleteCmd.ExecuteNonQueryAsync();
                await tx.CommitAsync();
                await InvalidateMapViewCachesAsync();

                return Ok(new
                {
                    Status = 1,
                    Message = deletedRows > 0
                        ? $"Scenario {model.Scenario} deleted successfully."
                        : $"No rows found for Scenario {model.Scenario}.",
                    ProjectId = model.ProjectId,
                    Scenario = model.Scenario,
                    ScenarioName = $"Scenario {model.Scenario}",
                    RowsAffected = deletedRows,
                    DeletedOptimizedRows = deletedRows
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new
                {
                    Status = 0,
                    Message = "Error deleting site prediction scenario.",
                    Details = SafeException.Get(ex)
                });
            }
        }

        // Renames an optimized scenario (the name shown in the map's scenario list).
        // The public number stays: it is what results and grids are keyed on.
        [HttpPost, Route("RenameLtePredictionOptimisedScenario")]
        public async Task<IActionResult> RenameLtePredictionOptimisedScenario([FromBody] RenameLtePredictionOptimisedScenarioRequest? model)
        {
            if (model == null)
                return BadRequest(new { Status = 0, Message = "Invalid payload." });
            if (model.ProjectId <= 0)
                return BadRequest(new { Status = 0, Message = "ProjectId is required." });
            if (model.ScenarioId <= 0)
                return BadRequest(new { Status = 0, Message = "scenario_id must be greater than 0" });

            var name = (model.ScenarioName ?? string.Empty).Trim();
            if (name.Length == 0)
                return BadRequest(new { Status = 0, Message = "Scenario name is required." });
            if (name.Length > 200)
                return BadRequest(new { Status = 0, Message = "Scenario name must be 200 characters or fewer." });

            try
            {
                var conn = db.Database.GetDbConnection();
                if (conn.State != ConnectionState.Open)
                    await conn.OpenAsync();

                await using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    UPDATE lte_optimization_scenarios
                    SET scenario_name = @name,
                        updated_at = CURRENT_TIMESTAMP
                    WHERE project_id = @pid
                      AND scenario_id = @scenarioId;";
                Add(cmd, "@name", name);
                Add(cmd, "@pid", model.ProjectId);
                Add(cmd, "@scenarioId", model.ScenarioId);
                var updated = await cmd.ExecuteNonQueryAsync();
                await InvalidateMapViewCachesAsync();

                if (updated == 0)
                    return NotFound(new { Status = 0, Message = $"Scenario {model.ScenarioId} not found." });

                return Ok(new
                {
                    Status = 1,
                    Message = $"Scenario {model.ScenarioId} renamed.",
                    ProjectId = model.ProjectId,
                    ScenarioId = model.ScenarioId,
                    ScenarioName = name
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new
                {
                    Status = 0,
                    Message = "Error renaming LTE optimized scenario.",
                    Details = SafeException.Get(ex)
                });
            }
        }

        [HttpPost, Route("DeleteLtePredictionOptimisedScenario")]
        public async Task<IActionResult> DeleteLtePredictionOptimisedScenario([FromBody] DeleteLtePredictionOptimisedScenarioRequest? model)
        {
            if (model == null)
                return BadRequest(new { Status = 0, Message = "Invalid payload." });

            if (model.ProjectId <= 0)
                return BadRequest(new { Status = 0, Message = "ProjectId is required." });

            if (model.ScenarioId <= 0)
            {
                return BadRequest(new
                {
                    Status = 0,
                    Message = "scenario_id must be greater than 0"
                });
            }

            try
            {
                var conn = db.Database.GetDbConnection();
                if (conn.State != ConnectionState.Open)
                    await conn.OpenAsync();

                var optimizedColumns = await GetTableColumnSetAsync(conn, "lte_prediction_optimised_results");
                var scenarioDeleteClause = optimizedColumns.Contains("public_scenario_id")
                    ? "(public_scenario_id = @scenarioId OR (public_scenario_id IS NULL AND scenario_id = @scenarioId))"
                    : "scenario_id = @scenarioId";

                await using var tx = await conn.BeginTransactionAsync();
                await using var deleteCmd = conn.CreateCommand();
                deleteCmd.Transaction = tx;
                deleteCmd.CommandText = $@"
                    DELETE FROM lte_prediction_optimised_results
                    WHERE project_id = @pid
                      AND {scenarioDeleteClause};";
                Add(deleteCmd, "@pid", model.ProjectId);
                Add(deleteCmd, "@scenarioId", model.ScenarioId);

                var deletedRows = await deleteCmd.ExecuteNonQueryAsync();
                await using var deleteScenarioCmd = conn.CreateCommand();
                deleteScenarioCmd.Transaction = tx;
                deleteScenarioCmd.CommandText = @"
                    DELETE FROM lte_optimization_scenarios
                    WHERE project_id = @pid
                      AND scenario_id = @scenarioId;";
                Add(deleteScenarioCmd, "@pid", model.ProjectId);
                Add(deleteScenarioCmd, "@scenarioId", model.ScenarioId);
                var deletedScenarioRows = await deleteScenarioCmd.ExecuteNonQueryAsync();
                await tx.CommitAsync();
                await InvalidateMapViewCachesAsync();

                return Ok(new
                {
                    Status = 1,
                    Message = deletedRows > 0 || deletedScenarioRows > 0
                        ? $"LTE optimized Scenario {model.ScenarioId} deleted successfully."
                        : $"No LTE optimized rows found for Scenario {model.ScenarioId}.",
                    ProjectId = model.ProjectId,
                    ScenarioId = model.ScenarioId,
                    ScenarioName = $"Scenario {model.ScenarioId}",
                    RowsAffected = deletedRows,
                    DeletedOptimisedRows = deletedRows,
                    DeletedScenarioRows = deletedScenarioRows,
                    Table = "lte_prediction_optimised_results"
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new
                {
                    Status = 0,
                    Message = "Error deleting LTE optimized scenario.",
                    Details = SafeException.Get(ex)
                });
            }
        }

        [HttpPost, Route("DeleteSitePrediction")]
        public async Task<IActionResult> DeleteSitePrediction([FromBody] DeleteSitePredictionRequest? model)
        {
            if (model == null)
                return BadRequest(new { Status = 0, Message = "Invalid payload." });

            if (model.ProjectId <= 0)
                return BadRequest(new { Status = 0, Message = "ProjectId is required." });

            var siteValue = (model.Site ?? string.Empty).Trim();
            var sectorValue = (model.Sector ?? string.Empty).Trim();
            var deleteBySourceId = model.SourceId.HasValue && model.SourceId.Value > 0;
            var deleteEntireSite = model.DeleteEntireSite;
            var optimizedOnly = model.OptimizedOnly;

            if (!deleteBySourceId && string.IsNullOrWhiteSpace(siteValue))
                return BadRequest(new { Status = 0, Message = "Either SourceId or Site is required." });

            if (!deleteBySourceId && !deleteEntireSite && string.IsNullOrWhiteSpace(sectorValue))
                return BadRequest(new { Status = 0, Message = "Sector is required when deleting a single sector." });

            try
            {
                var conn = db.Database.GetDbConnection();
                if (conn.State != ConnectionState.Open)
                    await conn.OpenAsync();

                await EnsureSitePredictionOptimizedTableAsync(conn);

                if (optimizedOnly)
                {
                    await using var txOptimizedOnly = await conn.BeginTransactionAsync();
                    await using var deleteOptimizedOnlyCmd = conn.CreateCommand();
                    deleteOptimizedOnlyCmd.Transaction = txOptimizedOnly;

                    var optimizedWhereParts = new List<string> { "spo.tbl_project_id = @pid" };
                    if (deleteBySourceId)
                    {
                        optimizedWhereParts.Add("spo.site_prediction_id = @sourceId");
                    }
                    else
                    {
                        optimizedWhereParts.Add(
                            "CONVERT(spo.site USING utf8mb4) COLLATE utf8mb4_unicode_ci = @site");
                        if (!deleteEntireSite)
                        {
                            optimizedWhereParts.Add(
                                "CONVERT(spo.sector USING utf8mb4) COLLATE utf8mb4_unicode_ci = @sector");
                        }
                    }

                    deleteOptimizedOnlyCmd.CommandText = $@"
                        DELETE FROM site_prediction_optimized spo
                        WHERE {string.Join(" AND ", optimizedWhereParts)};";

                    Add(deleteOptimizedOnlyCmd, "@pid", model.ProjectId);
                    if (deleteBySourceId) Add(deleteOptimizedOnlyCmd, "@sourceId", model.SourceId!.Value);
                    if (!deleteBySourceId) Add(deleteOptimizedOnlyCmd, "@site", siteValue);
                    if (!deleteBySourceId && !deleteEntireSite) Add(deleteOptimizedOnlyCmd, "@sector", sectorValue);

                    var deletedOptimizedOnlyRows = await deleteOptimizedOnlyCmd.ExecuteNonQueryAsync();
                    await txOptimizedOnly.CommitAsync();
                    await InvalidateMapViewCachesAsync();

                    return Ok(new
                    {
                        Status = 1,
                        Message = deletedOptimizedOnlyRows > 0
                            ? "Optimized rows deleted successfully."
                            : "No optimized rows matched the request.",
                        RowsAffected = deletedOptimizedOnlyRows,
                        DeletedSourceRows = 0,
                        DeletedOptimizedRows = deletedOptimizedOnlyRows,
                        OptimizedOnly = true
                    });
                }

                await using var tx = await conn.BeginTransactionAsync();

                var sourceLookupParts = new List<string>();
                if (deleteBySourceId)
                {
                    sourceLookupParts.Add("sp.id = @sourceId");
                }

                if (!string.IsNullOrWhiteSpace(siteValue))
                {
                    var siteLookupParts = new List<string>
                    {
                        "CONVERT(sp.site USING utf8mb4) COLLATE utf8mb4_unicode_ci = @site"
                    };
                    if (!deleteEntireSite)
                    {
                        siteLookupParts.Add("CONVERT(sp.sector USING utf8mb4) COLLATE utf8mb4_unicode_ci = @sector");
                    }
                    sourceLookupParts.Add($"({string.Join(" AND ", siteLookupParts)})");
                }

                var selectSql = $@"
                    SELECT sp.id
                    FROM site_prediction sp
                    WHERE sp.tbl_project_id = @pid
                      AND ({string.Join(" OR ", sourceLookupParts)});";

                var sourceIds = new List<long>();
                await using (var selectCmd = conn.CreateCommand())
                {
                    selectCmd.Transaction = tx;
                    selectCmd.CommandText = selectSql;
                    Add(selectCmd, "@pid", model.ProjectId);
                    if (deleteBySourceId) Add(selectCmd, "@sourceId", model.SourceId!.Value);
                    if (!string.IsNullOrWhiteSpace(siteValue)) Add(selectCmd, "@site", siteValue);
                    if (!string.IsNullOrWhiteSpace(siteValue) && !deleteEntireSite) Add(selectCmd, "@sector", sectorValue);

                    await using var reader = await selectCmd.ExecuteReaderAsync();
                    while (await reader.ReadAsync())
                    {
                        if (!await reader.IsDBNullAsync(0))
                        {
                            sourceIds.Add(Convert.ToInt64(reader.GetValue(0)));
                        }
                    }
                }

                var sourceIdParamNames = sourceIds.Select((_, idx) => $"@id{idx}").ToList();
                var sourceIdInClause = string.Join(", ", sourceIdParamNames);

                int deletedSourceRows = 0;
                if (sourceIds.Count > 0)
                {
                    await using var deleteSourceCmd = conn.CreateCommand();
                    {
                        deleteSourceCmd.Transaction = tx;
                        deleteSourceCmd.CommandText = $@"
                            DELETE FROM site_prediction
                            WHERE id IN ({sourceIdInClause});";

                        for (int i = 0; i < sourceIds.Count; i += 1)
                        {
                            Add(deleteSourceCmd, sourceIdParamNames[i], sourceIds[i]);
                        }

                        deletedSourceRows = await deleteSourceCmd.ExecuteNonQueryAsync();
                    }
                }

                int deletedOptimizedRows = 0;
                var optimizedWhere = new List<string>();
                if (sourceIds.Count > 0)
                {
                    optimizedWhere.Add($"spo.site_prediction_id IN ({sourceIdInClause})");
                }
                if (!string.IsNullOrWhiteSpace(siteValue))
                {
                    var optimizedSiteParts = new List<string>
                    {
                        "spo.tbl_project_id = @pid",
                        "CONVERT(spo.site USING utf8mb4) COLLATE utf8mb4_unicode_ci = @site"
                    };
                    if (!deleteEntireSite)
                    {
                        optimizedSiteParts.Add("CONVERT(spo.sector USING utf8mb4) COLLATE utf8mb4_unicode_ci = @sector");
                    }
                    optimizedWhere.Add($"({string.Join(" AND ", optimizedSiteParts)})");
                }

                if (optimizedWhere.Count > 0)
                {
                    await using var deleteOptimizedCmd = conn.CreateCommand();
                    deleteOptimizedCmd.Transaction = tx;
                    deleteOptimizedCmd.CommandText = $@"
                        DELETE FROM site_prediction_optimized spo
                        WHERE {string.Join(" OR ", optimizedWhere)};";

                    for (int i = 0; i < sourceIds.Count; i += 1)
                    {
                        Add(deleteOptimizedCmd, sourceIdParamNames[i], sourceIds[i]);
                    }
                    if (!string.IsNullOrWhiteSpace(siteValue))
                    {
                        Add(deleteOptimizedCmd, "@pid", model.ProjectId);
                        Add(deleteOptimizedCmd, "@site", siteValue);
                        if (!deleteEntireSite)
                        {
                            Add(deleteOptimizedCmd, "@sector", sectorValue);
                        }
                    }

                    deletedOptimizedRows = await deleteOptimizedCmd.ExecuteNonQueryAsync();
                }

                await tx.CommitAsync();
                await InvalidateMapViewCachesAsync();

                return Ok(new
                {
                    Status = 1,
                    Message = deletedSourceRows > 0 || deletedOptimizedRows > 0
                        ? "Deleted successfully."
                        : "No matching rows found.",
                    RowsAffected = deletedSourceRows + deletedOptimizedRows,
                    DeletedSourceRows = deletedSourceRows,
                    DeletedOptimizedRows = deletedOptimizedRows,
                    DeletedSourceIds = sourceIds
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new
                {
                    Status = 0,
                    Message = "Error deleting site prediction rows.",
                    Details = SafeException.Get(ex)
                });
            }
        }


[HttpPost, Route("createProject")]
public async Task<IActionResult> CreateSimpleProject([FromBody] CreateProjectModel model)
{
    var response = new ReturnAPIResponse();

    // 1. Validation: Project Name is the absolute minimum requirement
    if (model == null || string.IsNullOrWhiteSpace(model.ProjectName))
    {
        return BadRequest(new { Status = 0, Message = "Project Name is required." });
    }

    try
    {
        await EnsureProjectRefSessionIdColumnAsync();

        // 2. Security: Resolve the Company ID from the authenticated user context
        var companyResolution = await ResolveProjectCompanyIdAsync(model);
        if (!companyResolution.CompanyId.HasValue)
        {
            return BadRequest(new { Status = 0, Message = companyResolution.Error });
        }
        var mappableSessionIds = await FilterSessionIdsWithMappableLogsAsync(model.SessionIds);

        // 3. Initialize the Project Entity
        var newProject = new tbl_project
        {
            project_name = model.ProjectName,
            created_on = DateTime.UtcNow,
            status = 1,
            company_id = companyResolution.CompanyId.Value,
            
            // Store the Session IDs as a comma-separated string
            ref_session_id = mappableSessionIds.Any()
                ? string.Join(",", mappableSessionIds)
                : null,

            // Optional: Map other fields if they happen to be provided, else they remain null
            provider = model.Provider,
            tech = model.Tech,
            band = model.Band,
            earfcn = model.EarFcn,
            apps = model.Apps,
            from_date = model.FromDate?.ToString("yyyy-MM-dd"),
            to_date = model.ToDate?.ToString("yyyy-MM-dd")
        };

        // 4. Save to Database
        db.tbl_project.Add(newProject);
        await db.SaveChangesAsync();
        await RefreshProjectL3FlagFromSessionsAsync(newProject.id);
        await TryUpdateProjectGridSizeAsync(newProject.id, model.GridSize ?? model.grid_size);
        await TryUpdateProjectLogGridAsync(newProject.id, model.LogGrid ?? model.log_grid);
        await TryUpdateProjectSiteSizeAsync(newProject.id, 1m);
        await ProjectListCache.InvalidateAsync(_redis);

        response.Status = 1;
        response.Message = "Project created successfully with associated sessions.";
        response.Data = new { projectId = newProject.id };

        return Ok(response);
    }
    catch (Exception ex)
    {
        string details = SafeException.Get(ex?.InnerException) ?? SafeException.Get(ex);
        return StatusCode(500, new
        {
            Status = 0,
            Message = "Internal Server Error while creating project.",
            Details = details
        });
    }





    
}













// get the site  from the ml part 

        [HttpGet, Route("GetSiteNoMl")]
public async Task<IActionResult> GetSiteNoMl(
    [FromQuery] long projectId,
    [FromQuery] string? network = null,
    [FromQuery] int? site_key_inferred = null,
    [FromQuery] double? pci_or_psi = null,
    [FromQuery] double? earfcn_or_narfcn = null,
    [FromQuery] int limit = 200,
    [FromQuery] int offset = 0)
{
    if (projectId <= 0)
        return BadRequest(new { Status = 0, Message = "projectId is required" });

    var cacheKey = BuildMapViewCacheKey(
        "site-no-ml",
        projectId,
        network ?? "all",
        site_key_inferred,
        pci_or_psi,
        earfcn_or_narfcn);
    var cachedRows = await TryGetMapViewCacheAsync<List<Dictionary<string, object?>>>(cacheKey);
    if (cachedRows != null)
    {
        var cachedPageRows = SliceCachedPage(cachedRows, Math.Clamp(limit, 1, 20000), Math.Max(offset, 0));
        return Json(new
        {
            Status = 1,
            Count = cachedPageRows.Count,
            Data = cachedPageRows
        });
    }

	    var sql = @"
	    SELECT
	        s.*
	    FROM site_noMl s
	    WHERE s.project_id = @pid
	    /**n**/ /**s**/ /**p**/ /**e**/
	    ORDER BY s.id DESC;
	";


    sql = sql.Replace("/**n**/", string.IsNullOrWhiteSpace(network) ? "" : "AND s.network = @n");
    sql = sql.Replace("/**s**/", site_key_inferred.HasValue ? "AND s.site_key_inferred = @s" : "");
    sql = sql.Replace("/**p**/", pci_or_psi.HasValue ? "AND s.pci_or_psi = @p" : "");
    sql = sql.Replace("/**e**/", earfcn_or_narfcn.HasValue ? "AND s.earfcn_or_narfcn = @e" : "");

    var conn = db.Database.GetDbConnection();
    if (conn.State != System.Data.ConnectionState.Open)
        await conn.OpenAsync();

    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;

    Add(cmd, "@pid", projectId);
    if (!string.IsNullOrWhiteSpace(network)) Add(cmd, "@n", network);
    if (site_key_inferred.HasValue) Add(cmd, "@s", site_key_inferred.Value);
    if (pci_or_psi.HasValue) Add(cmd, "@p", pci_or_psi.Value);
    if (earfcn_or_narfcn.HasValue) Add(cmd, "@e", earfcn_or_narfcn.Value);

    var list = new List<Dictionary<string, object?>>();
    await using var r = await cmd.ExecuteReaderAsync();
    while (await r.ReadAsync())
    {
        var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < r.FieldCount; i++)
            row[r.GetName(i)] = await r.IsDBNullAsync(i) ? null : r.GetValue(i);
        list.Add(row);
    }

    var pagedRows = SliceCachedPage(list, Math.Clamp(limit, 1, 20000), Math.Max(offset, 0));
    var response = new
    {
        Status = 1,
        Count = pagedRows.Count,
        Data = pagedRows
    };
    await SetMapViewCacheAsync(cacheKey, list);
    return Json(response);
}
[HttpGet, Route("GetSiteMl")]
public async Task<IActionResult> GetSiteMl(
    [FromQuery] long projectId,
    [FromQuery] string? network = null,
    [FromQuery] int? site_key_inferred = null,
    [FromQuery] double? pci_or_psi = null,
    [FromQuery] double? earfcn_or_narfcn = null,
    [FromQuery] int limit = 200,
    [FromQuery] int offset = 0)
{
    if (projectId <= 0)
        return BadRequest(new { Status = 0, Message = "projectId is required" });

    var cacheKey = BuildMapViewCacheKey(
        "site-ml",
        projectId,
        network ?? "all",
        site_key_inferred,
        pci_or_psi,
        earfcn_or_narfcn);
    var cachedRows = await TryGetMapViewCacheAsync<List<Dictionary<string, object?>>>(cacheKey);
    if (cachedRows != null)
    {
        var cachedPageRows = SliceCachedPage(cachedRows, Math.Clamp(limit, 1, 20000), Math.Max(offset, 0));
        return Json(new
        {
            Status = 1,
            Count = cachedPageRows.Count,
            Data = cachedPageRows
        });
    }

    var sql = @"
    SELECT
        s.id, s.network, s.earfcn_or_narfcn,
        s.site_key_inferred, s.pci_or_psi, s.samples,
        s.lat_pred, s.lon_pred,
        s.azimuth_deg_5, s.azimuth_deg_5_soft, s.azimuth_deg_label_soft,
        s.azimuth_adjustment_deg, s.template_spacing_deg,
        s.beamwidth_deg_est, 
        -- s.median_sample_distance_m,  <--- REMOVED THIS COLUMN TO FIX ERROR
        s.cell_id_representative, s.sector_count,
        s.azimuth_reliability, s.spacing_used
    FROM site_ml s  -- Ensure this matches your actual table name (lowercase usually)
    JOIN map_regions mr
      ON mr.tbl_project_id = @pid
     AND ST_Contains(
           mr.region,
           CASE
               WHEN s.lat_pred BETWEEN -90 AND 90
                AND s.lon_pred BETWEEN -180 AND 180
               THEN ST_PointFromText(
                       CONCAT('POINT(', s.lat_pred, ' ', s.lon_pred, ')'), -- Lat first
                       4326
                   )
               ELSE NULL
           END
         )
    WHERE 1=1
      /**n**/ /**s**/ /**p**/ /**e**/
    ORDER BY s.id DESC;
";

    // ... (rest of the function remains the same)
    sql = sql.Replace("/**n**/", string.IsNullOrWhiteSpace(network) ? "" : "AND s.network = @n");
    sql = sql.Replace("/**s**/", site_key_inferred.HasValue ? "AND s.site_key_inferred = @s" : "");
    sql = sql.Replace("/**p**/", pci_or_psi.HasValue ? "AND s.pci_or_psi = @p" : "");
    sql = sql.Replace("/**e**/", earfcn_or_narfcn.HasValue ? "AND s.earfcn_or_narfcn = @e" : "");

    var conn = db.Database.GetDbConnection();
    if (conn.State != System.Data.ConnectionState.Open)
        await conn.OpenAsync();

    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;

    Add(cmd, "@pid", projectId);
    if (!string.IsNullOrWhiteSpace(network)) Add(cmd, "@n", network);
    if (site_key_inferred.HasValue) Add(cmd, "@s", site_key_inferred.Value);
    if (pci_or_psi.HasValue) Add(cmd, "@p", pci_or_psi.Value);
    if (earfcn_or_narfcn.HasValue) Add(cmd, "@e", earfcn_or_narfcn.Value);

    var list = new List<Dictionary<string, object?>>();
    await using var r = await cmd.ExecuteReaderAsync();
    while (await r.ReadAsync())
    {
        var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < r.FieldCount; i++)
            row[r.GetName(i)] = await r.IsDBNullAsync(i) ? null : r.GetValue(i);
        list.Add(row);
    }

    var pagedRows = SliceCachedPage(list, Math.Clamp(limit, 1, 20000), Math.Max(offset, 0));
    var response = new
    {
        Status = 1,
        Count = pagedRows.Count,
        Data = pagedRows
    };
    await SetMapViewCacheAsync(cacheKey, list);
    return Json(response);
}

[HttpPost, Route("AddSitePrediction")]
public async Task<IActionResult> AddSitePrediction([FromBody] AddSitePredictionModel model)
{
    if (model == null) return BadRequest("Invalid payload.");
    if (model.ProjectId <= 0) return BadRequest("ProjectId required.");
    if (string.IsNullOrWhiteSpace(model.Site)) return BadRequest("Site is required.");
    if (double.IsNaN(model.Latitude) || double.IsInfinity(model.Latitude) || model.Latitude < -90 || model.Latitude > 90)
        return BadRequest("Latitude must be between -90 and 90.");
    if (double.IsNaN(model.Longitude) || double.IsInfinity(model.Longitude) || model.Longitude < -180 || model.Longitude > 180)
        return BadRequest("Longitude must be between -180 and 180.");
    if (model.Bands == null || !model.Bands.Any(b => !string.IsNullOrWhiteSpace(b)))
        return BadRequest("At least one band is required.");

    // Validate that all arrays have the same length based on Sectors
    int sectorCount = model.Sectors?.Count ?? 0;
    
    if (model.Sectors == null || sectorCount == 0)
        return BadRequest("At least one sector is required.");

    if (model.Azimuths?.Count != sectorCount)
        return BadRequest($"Azimuths count ({model.Azimuths?.Count}) must match sectors count ({sectorCount}).");

    var cellIds = model.CellIds != null && model.CellIds.Count > 0
        ? model.CellIds
        : model.CellIdsSnake;
    if (cellIds != null && cellIds.Count > 0 && cellIds.Count != sectorCount)
        return BadRequest($"cellIds count ({cellIds.Count}) must match sectors count ({sectorCount}).");

    if (model.Technologies == null || !model.Technologies.Any())
        return BadRequest("At least one Technology required.");

    var requestedBands = (model.Bands ?? new List<string>())
        .Where(raw => !string.IsNullOrWhiteSpace(raw))
        .Select(raw => raw.Trim())
        .Where(raw => !string.IsNullOrWhiteSpace(raw))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();

    if (requestedBands.Count == 0)
        return BadRequest("At least one valid band is required.");

    try
    {
        var conn = db.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open)
            await conn.OpenAsync();

        await EnsureSitePredictionBandColumnsAsync(conn);

        // Save target: baseline (default) or a site scenario.
        var saveTarget = (model.SaveTarget ?? "baseline").Trim().ToLowerInvariant();
        var saveToNewScenario = saveTarget is "new_scenario" or "new-scenario" or "newscenario" or "new";
        var saveToScenario = saveToNewScenario || saveTarget == "scenario";
        int? targetScenario = null;
        HashSet<string>? optimizedColumnSet = null;
        if (saveToScenario)
        {
            await EnsureSitePredictionOptimizedTableAsync(conn);
            optimizedColumnSet = new HashSet<string>(
                await GetTableColumnSetAsync(conn, "site_prediction_optimized"),
                StringComparer.OrdinalIgnoreCase);
            if (saveToNewScenario)
            {
                targetScenario = await FindFreeSitePredictionScenarioAsync(conn, model.ProjectId);
                if (!targetScenario.HasValue)
                    return BadRequest("All 6 scenarios are in use. Delete a scenario first, or save to an existing one.");
            }
            else
            {
                if (!model.Scenario.HasValue || model.Scenario.Value < 1 || model.Scenario.Value > 6)
                    return BadRequest("Scenario must be between 1 and 6.");
                targetScenario = model.Scenario.Value;
            }
        }
        var targetTable = saveToScenario ? "site_prediction_optimized" : "site_prediction";

        var nodeId = string.IsNullOrWhiteSpace(model.NodeId)
            ? string.IsNullOrWhiteSpace(model.NodeIdSnake)
                ? model.NodeBId
                : model.NodeIdSnake
            : model.NodeId;
        nodeId = string.IsNullOrWhiteSpace(nodeId) ? null : nodeId.Trim();
        var siteName = string.IsNullOrWhiteSpace(model.SiteName)
            ? model.SiteNameSnake
            : model.SiteName;
        siteName = string.IsNullOrWhiteSpace(siteName) ? null : siteName.Trim();
        var providerValue = ResolveSitePredictionProviderInput(
            model.Provider,
            model.OperatorName,
            model.OperatorNameSnake,
            model.Operator,
            model.Cluster);
        var nodeColumnInfo = nodeId == null
            ? null
            : await GetFirstExistingColumnInfoAsync(conn, targetTable, "node_id", "nodeb_id", "node_b_id");

        object? nodeInsertParamValue = null;
        string? nodeColumn = null;
        if (nodeColumnInfo != null)
        {
            if (IsTextColumnType(nodeColumnInfo.DataType))
            {
                nodeColumn = nodeColumnInfo.Name;
                nodeInsertParamValue = nodeId;
            }
            else if (IsNumericColumnType(nodeColumnInfo.DataType))
            {
                if (!TryParseNodeIdForNumericColumn(nodeId, out var parsedNodeId))
                {
                    return BadRequest(
                        $"Node B ID '{nodeId}' must be numeric because {targetTable}.{nodeColumnInfo.Name} is stored as {nodeColumnInfo.ColumnType}.");
                }

                nodeColumn = nodeColumnInfo.Name;
                nodeInsertParamValue = parsedNodeId;
            }
        }

        var insertPairs = new List<(string Column, string Value)>
        {
            ("tbl_project_id", "@pid"), ("site", "@site"), ("site_name", "@siteName"),
            ("cluster", "@cluster"), ("sector", "@sec"), ("cell_id", "@cid"),
            ("latitude", "@lat"), ("longitude", "@lon"), ("pci", "@pci"),
            ("azimuth", "@azi"), ("band", "@band"), ("earfcn", "@earfcn"),
            ("Technology", "@tech"), ("height", "@h"), ("m_tilt", "@mt"), ("e_tilt", "@et"),
        };
        if (!string.IsNullOrWhiteSpace(nodeColumn))
            insertPairs.Add((nodeColumn, "@nodeId"));
        if (saveToScenario)
        {
            // Scenario-only site: no baseline row behind it (site_prediction_id NULL).
            insertPairs = insertPairs.Where(p => optimizedColumnSet!.Contains(p.Column)).ToList();
            insertPairs.Add(("site_prediction_id", "NULL"));
            insertPairs.Add(("scenario", "@scenario"));
            insertPairs.Add(("is_updated", "1"));
            insertPairs.Add(("version", "0"));
            insertPairs.Add(("status", "'added'"));
            insertPairs.Add(("created_at", "UTC_TIMESTAMP()"));
            insertPairs.Add(("updated_at", "UTC_TIMESTAMP()"));
            insertPairs.Add(("updated_by", "@updatedBy"));
        }
        var updatedBy = saveToScenario ? ResolveSitePredictionUpdatedBy() : null;

        string sql = $@"
        INSERT INTO `{targetTable}` (
            {string.Join(", ", insertPairs.Select(p => $"`{p.Column}`"))}
        ) VALUES (
            {string.Join(", ", insertPairs.Select(p => p.Value))}
        );";

        foreach (var tech in model.Technologies)
        {
            if (string.IsNullOrWhiteSpace(tech.Technology))
                return BadRequest("Technology type is required.");

            // Validate that the nested idValues array matches the sectors length
            if (tech.IdValues == null || tech.IdValues.Count != sectorCount)
                return BadRequest($"idValues count ({tech.IdValues?.Count}) must match sector count ({sectorCount}) for {tech.Technology}");

            foreach (var requestedBand in requestedBands)
            {
                for (int i = 0; i < sectorCount; i++)
                {
                    await using var cmd = conn.CreateCommand();
                    cmd.CommandText = sql;

                    // 3. Correctly extract the current index [i] from arrays
                    string sector = model.Sectors[i].ToString(CultureInfo.InvariantCulture);
                    int azimuth = model.Azimuths[i];
                    int pciValue = tech.IdValues[i];
                    int cellIdValue = cellIds != null && cellIds.Count > i ? cellIds[i] : pciValue;
                    
                    double? height = model.Heights != null && model.Heights.Count > i ? model.Heights[i] : (double?)null;
                    double? mTilt = model.MechanicalTilts != null && model.MechanicalTilts.Count > i ? model.MechanicalTilts[i] : (double?)null;
                    double? eTilt = model.ElectricalTilts != null && model.ElectricalTilts.Count > i ? model.ElectricalTilts[i] : (double?)null;

                    AddParam(cmd, "@pid", model.ProjectId);
                    AddParam(cmd, "@site", model.Site);
                    AddParam(cmd, "@siteName", siteName ?? (object)DBNull.Value);
                    AddParam(cmd, "@cluster", string.IsNullOrWhiteSpace(providerValue) ? DBNull.Value : providerValue);
                    AddParam(cmd, "@sec", sector);
                    AddParam(cmd, "@cid", cellIdValue);
                    AddParam(cmd, "@lat", model.Latitude);
                    AddParam(cmd, "@lon", model.Longitude);
                    AddParam(cmd, "@pci", tech.Technology == "4G" ? pciValue : DBNull.Value);
                    AddParam(cmd, "@azi", azimuth);
                    AddParam(cmd, "@band", NormalizeSitePredictionBand(requestedBand, tech.Technology));
                    AddParam(cmd, "@earfcn", string.IsNullOrWhiteSpace(tech.Earfcn) ? DBNull.Value : tech.Earfcn);
                    AddParam(cmd, "@tech", tech.Technology);
                    
                    // Assign extracted array variables
                    AddParam(cmd, "@h", height ?? (object)DBNull.Value);
                    AddParam(cmd, "@mt", mTilt ?? (object)DBNull.Value);
                    AddParam(cmd, "@et", eTilt ?? (object)DBNull.Value);
                    if (!string.IsNullOrWhiteSpace(nodeColumn) && nodeInsertParamValue != null)
                    {
                        AddParam(cmd, "@nodeId", nodeInsertParamValue);
                    }
                    if (saveToScenario)
                    {
                        AddParam(cmd, "@scenario", targetScenario!.Value);
                        AddParam(cmd, "@updatedBy", (object?)updatedBy ?? DBNull.Value);
                    }

                    await cmd.ExecuteNonQueryAsync();
                }
            }
        }

        await InvalidateMapViewCachesAsync();
        return Ok(new
        {
            Status = 1,
            Message = saveToScenario ? $"Inserted into scenario {targetScenario}." : "Inserted successfully.",
            SaveTarget = saveToScenario ? "scenario" : "baseline",
            Scenario = targetScenario,
        });
    }
    catch (Exception ex)
    {
        return StatusCode(500, new { Status = 0, Message = SafeException.Get(ex) });
    }
}
    // =========================================================
        // =========== Saved polygons list (tbl_savepolygon) =======
        // =========================================================

        [HttpGet, Route("ListSavedPolygons")]
        public async Task<IActionResult> ListSavedPolygons(
            [FromQuery] long projectId,
            [FromQuery] int limit = 200,
            [FromQuery] int offset = 0)
        {
            if (projectId <= 0)
                return BadRequest(new { Status = 0, Message = "projectId is required" });

            var cacheKey = BuildMapViewCacheKey("saved-polygons", projectId);
            var cachedRows = await TryGetMapViewCacheAsync<List<Dictionary<string, object?>>>(cacheKey);
            if (cachedRows != null)
            {
                var cachedPageRows = SliceCachedPage(cachedRows, Math.Clamp(limit, 1, 50000), Math.Max(offset, 0));
                return Json(new
                {
                    Status = 1,
                    Data = cachedPageRows
                });
            }

            var rows = new List<Dictionary<string, object?>>();
            var conn = db.Database.GetDbConnection();
            if (conn.State != System.Data.ConnectionState.Open)
                await conn.OpenAsync();

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                SELECT
                    id,
                    name,
                    ST_AsText(region) AS wkt,
                    project_id,
                    area
                FROM tbl_savepolygon
                WHERE project_id = @pid
                ORDER BY id DESC;";

            Add(cmd, "@pid", projectId);

            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                rows.Add(new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["id"] = r.GetFieldValue<long>(0),
                    ["name"] = r.IsDBNull(1) ? null : r.GetString(1),
                    ["wkt"] = r.IsDBNull(2) ? null : r.GetString(2),
                    ["project_id"] = r.IsDBNull(3) ? (long?)null : r.GetFieldValue<long>(3),
                    ["area"] = r.IsDBNull(4) ? (double?)null : Convert.ToDouble(r.GetDecimal(4))
                });
            }

            var pagedRows = SliceCachedPage(rows, Math.Clamp(limit, 1, 50000), Math.Max(offset, 0));
            var response = new
            {
                Status = 1,
                Data = pagedRows
            };
            await SetMapViewCacheAsync(cacheKey, rows);
            return Json(response);
        }

        public class CopySitePredictionFromProjectRequest
        {
            public long SourceProjectId { get; set; }
            public long TargetProjectId { get; set; }
            // false: add the source sites, skipping cells the target already has.
            // true: delete the target's sites first, then copy.
            public bool ReplaceExisting { get; set; }
            public int? CompanyId { get; set; }
        }

        // Projects (in the caller's company) that have sites, for the
        // "Import sites from another project" picker. The target is excluded.
        [HttpGet, Route("GetSitePredictionSourceProjects")]
        public async Task<IActionResult> GetSitePredictionSourceProjects(
            [FromQuery] long targetProjectId,
            [FromQuery] int? company_id = null)
        {
            bool isSuperAdmin = _userScope.IsSuperAdmin(User);
            int companyId = GetTargetCompanyId(company_id);
            if (!isSuperAdmin && companyId == 0)
                return StatusCode(StatusCodes.Status403Forbidden, new { Status = 0, Message = "Unable to resolve company context." });

            try
            {
                var conn = db.Database.GetDbConnection();
                if (conn.State != System.Data.ConnectionState.Open)
                    await conn.OpenAsync();

                await using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    SELECT p.id, p.project_name, COUNT(s.id) AS site_rows,
                           COUNT(DISTINCT s.site) AS sites, p.created_on
                    FROM tbl_project p
                    JOIN site_prediction s ON s.tbl_project_id = p.id
                    WHERE p.id <> @target
                      AND (@cid = 0 OR p.company_id = @cid)
                    GROUP BY p.id, p.project_name, p.created_on
                    ORDER BY p.id DESC;";
                Add(cmd, "@target", targetProjectId);
                Add(cmd, "@cid", companyId);

                var rows = new List<object>();
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    rows.Add(new
                    {
                        project_id = Convert.ToInt64(reader.GetValue(0)),
                        project_name = reader.IsDBNull(1) ? null : reader.GetValue(1)?.ToString(),
                        site_rows = Convert.ToInt32(reader.GetValue(2)),
                        sites = Convert.ToInt32(reader.GetValue(3)),
                        created_on = reader.IsDBNull(4) ? null : reader.GetValue(4)?.ToString(),
                    });
                }
                return Ok(new { Status = 1, Data = rows });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { Status = 0, Message = "Error loading projects with sites.", Details = SafeException.Get(ex) });
            }
        }

        // Copies site rows from one project to another (the source keeps its sites,
        // unlike AssignExistingSitePredictionToProject, which moves them).
        [HttpPost, Route("CopySitePredictionFromProject")]
        public async Task<IActionResult> CopySitePredictionFromProject([FromBody] CopySitePredictionFromProjectRequest? model)
        {
            if (model == null || model.SourceProjectId <= 0 || model.TargetProjectId <= 0)
                return BadRequest(new { Status = 0, Message = "SourceProjectId and TargetProjectId are required." });
            if (model.SourceProjectId == model.TargetProjectId)
                return BadRequest(new { Status = 0, Message = "Source and target project must be different." });

            bool isSuperAdmin = _userScope.IsSuperAdmin(User);
            int companyId = GetTargetCompanyId(model.CompanyId);
            if (!isSuperAdmin && companyId == 0)
                return StatusCode(StatusCodes.Status403Forbidden, new { Status = 0, Message = "Unable to resolve company context." });
            if (companyId > 0)
            {
                if (!await CheckProjectAccessAsync((int)model.SourceProjectId, companyId) ||
                    !await CheckProjectAccessAsync((int)model.TargetProjectId, companyId))
                    return StatusCode(StatusCodes.Status403Forbidden, new { Status = 0, Message = "Project does not belong to your company." });
            }

            try
            {
                var conn = db.Database.GetDbConnection();
                if (conn.State != System.Data.ConnectionState.Open)
                    await conn.OpenAsync();

                // Copy every column except the key, so columns added later are copied too.
                var columns = new List<string>();
                await using (var colCmd = conn.CreateCommand())
                {
                    colCmd.CommandText = @"
                        SELECT column_name FROM information_schema.columns
                        WHERE table_schema = DATABASE() AND table_name = 'site_prediction'
                          AND column_name <> 'id'
                          AND extra NOT LIKE '%GENERATED%'
                        ORDER BY ordinal_position;";
                    await using var colReader = await colCmd.ExecuteReaderAsync();
                    while (await colReader.ReadAsync())
                        columns.Add(colReader.GetString(0));
                }
                if (!columns.Contains("tbl_project_id"))
                    return StatusCode(500, new { Status = 0, Message = "site_prediction has no tbl_project_id column." });

                string Q(string c) => "`" + c.Replace("`", "``") + "`";
                var insertList = string.Join(", ", columns.Select(Q));
                var selectList = string.Join(", ", columns.Select(c =>
                    c == "tbl_project_id" ? "@target" : "src." + Q(c)));

                // A cell is the same when site, cell, sector and band match (null-safe).
                var keyColumns = new[] { "site", "cell_id", "sector", "band" }.Where(columns.Contains).ToList();
                var duplicateFilter = keyColumns.Count == 0
                    ? ""
                    : $@"
                      AND NOT EXISTS (
                          SELECT 1 FROM site_prediction dst
                          WHERE dst.tbl_project_id = @target
                            AND {string.Join(" AND ", keyColumns.Select(c => $"dst.{Q(c)} <=> src.{Q(c)}"))}
                      )";

                await using var tx = await conn.BeginTransactionAsync();
                int deleted = 0;
                if (model.ReplaceExisting)
                {
                    await using var del = conn.CreateCommand();
                    del.Transaction = tx;
                    del.CommandText = "DELETE FROM site_prediction WHERE tbl_project_id = @target;";
                    Add(del, "@target", model.TargetProjectId);
                    deleted = await del.ExecuteNonQueryAsync();
                }

                int sourceRows;
                await using (var count = conn.CreateCommand())
                {
                    count.Transaction = tx;
                    count.CommandText = "SELECT COUNT(*) FROM site_prediction WHERE tbl_project_id = @source;";
                    Add(count, "@source", model.SourceProjectId);
                    sourceRows = Convert.ToInt32(await count.ExecuteScalarAsync());
                }

                int inserted;
                await using (var ins = conn.CreateCommand())
                {
                    ins.Transaction = tx;
                    ins.CommandText = $@"
                        INSERT INTO site_prediction ({insertList})
                        SELECT {selectList}
                        FROM site_prediction src
                        WHERE src.tbl_project_id = @source{duplicateFilter}
                        ORDER BY src.id;";
                    Add(ins, "@source", model.SourceProjectId);
                    Add(ins, "@target", model.TargetProjectId);
                    inserted = await ins.ExecuteNonQueryAsync();
                }

                await tx.CommitAsync();
                await InvalidateMapViewCachesAsync();

                return Ok(new
                {
                    Status = 1,
                    Message = $"{inserted} site rows copied from project {model.SourceProjectId}.",
                    SourceProjectId = model.SourceProjectId,
                    TargetProjectId = model.TargetProjectId,
                    SourceRows = sourceRows,
                    Inserted = inserted,
                    SkippedExisting = sourceRows - inserted,
                    DeletedExisting = deleted
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { Status = 0, Message = "Error copying sites.", Details = SafeException.Get(ex) });
            }
        }

        [HttpPost, Route("AssignExistingSitePredictionToProject")]
        public async Task<IActionResult> AssignExistingSitePredictionToProject(
            [FromQuery] long projectId,
            [FromQuery] int[] siteIds)
        {
            if (projectId <= 0 || siteIds == null || siteIds.Length == 0)
                return BadRequest(new { Status = 0, Message = "projectId and siteIds[] required" });

            var conn = db.Database.GetDbConnection();
            if (conn.State != System.Data.ConnectionState.Open)
                await conn.OpenAsync();

            await using var tx = await db.Database.BeginTransactionAsync();

            int affected = 0;
            foreach (var id in siteIds)
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    UPDATE site_prediction
                    SET tbl_project_id = @pid
                    WHERE id = @id;";
                Add(cmd, "@pid", projectId);
                Add(cmd, "@id", id);

                affected += await cmd.ExecuteNonQueryAsync();
            }

            await tx.CommitAsync();
            await InvalidateMapViewCachesAsync();

            return Ok(new
            {
                Status = 1,
                Updated = affected
            });
        }

        [HttpGet, Route("GetProjectPolygonsV2")]
        public async Task<IActionResult> GetProjectPolygonsV2([FromQuery] long projectId, [FromQuery] string? source)
        {
            if (projectId <= 0)
            {
                return BadRequest(new { Status = 0, Message = "projectId is required" });
            }

            var src = (source ?? "map").Trim().ToLowerInvariant();
            if (src != "map" && src != "save")
            {
                return BadRequest(new { Status = 0, Message = "source must be 'map' or 'save'" });
            }

            try
            {
                var cacheKey = BuildMapViewCacheKey("project-polygons-v2", projectId, src);
                var cached = await TryGetMapViewCacheAsync<object>(cacheKey);
                if (cached != null)
                    return Ok(cached);

                var conn = db.Database.GetDbConnection();
                if (conn.State != System.Data.ConnectionState.Open)
                    await conn.OpenAsync();

                var savedPolyList = new List<object>();
                var mapRegionList = new List<object>();

                if (src == "save")
                {
                    await using (var cmd1 = conn.CreateCommand())
                    {
                        cmd1.CommandText = @"
                            SELECT 
                                id,
                                name,
                                ST_AsText(region) AS wkt,
                                project_id,
                                area
                            FROM tbl_savepolygon
                            WHERE project_id = @pid
                            ORDER BY id DESC;";

                        Add(cmd1, "@pid", projectId);

                        await using var r1 = await cmd1.ExecuteReaderAsync();
                        while (await r1.ReadAsync())
                        {
                            var idVal = r1.GetFieldValue<long>(0);
                            var nameVal = r1.IsDBNull(1) ? null : r1.GetString(1);
                            var wktVal = r1.IsDBNull(2) ? null : r1.GetString(2);

                            long projIdVal = r1.IsDBNull(3) ? projectId : r1.GetFieldValue<long>(3);
                            var areaVal = r1.IsDBNull(4) ? (double?)null : Convert.ToDouble(r1.GetValue(4));

                            savedPolyList.Add(new
                            {
                                Id = idVal,
                                Name = nameVal,
                                Source = "tbl_savepolygon",
                                ProjectId = projIdVal,
                                Wkt = wktVal,
                                Area = areaVal
                            });
                        }
                    }
                }

                if (src == "map")
                {
                    await using (var cmd2 = conn.CreateCommand())
                    {
                        cmd2.CommandText = @"
                            SELECT 
                                id,
                                name,
                                ST_AsText(region) AS wkt,
                                tbl_project_id,
                                area
                            FROM map_regions
                            WHERE status = 1
                              AND tbl_project_id = @pid
                            ORDER BY id DESC;";

                        Add(cmd2, "@pid", projectId);

                        await using var r2 = await cmd2.ExecuteReaderAsync();
                        while (await r2.ReadAsync())
                        {
                            long idVal = Convert.ToInt64(r2.GetInt32(0));
                            var nameVal = r2.IsDBNull(1) ? null : r2.GetString(1);
                            var wktVal = r2.IsDBNull(2) ? null : r2.GetString(2);
                            long projIdVal = r2.IsDBNull(3) ? projectId : Convert.ToInt64(r2.GetInt32(3));
                            var areaVal = r2.IsDBNull(4) ? (double?)null : Convert.ToDouble(r2.GetValue(4));

                            mapRegionList.Add(new
                            {
                                Id = idVal,
                                Name = nameVal,
                                Source = "map_regions",
                                ProjectId = projIdVal,
                                Wkt = wktVal,
                                Area = areaVal
                            });
                        }
                    }
                }

                List<object> finalList = (src == "save") ? savedPolyList : mapRegionList;

                var response = new
                {
                    Status = 1,
                    ProjectId = projectId,
                    SourceRequested = src,
                    CountFromSavePolygon = savedPolyList.Count,
                    CountFromMapRegions = mapRegionList.Count,
                    Data = finalList
                };
                await SetMapViewCacheAsync(cacheKey, response);
                return Ok(response);
            }
            catch (Exception ex)
            {
                return StatusCode(500, new
                {
                    Status = 0,
                    Message = "Error fetching polygons.",
                    Details = SafeException.Get(ex)
                });
            }
        }
       
[HttpGet, Route("GetNeighboursForPrimary")]
public async Task<IActionResult> GetNeighboursForPrimary(
    [FromQuery] long sessionId,
    [FromQuery] string? dls = null,
    [FromQuery] string? uls = null)
{
    if (sessionId <= 0)
        return BadRequest(new { Status = 0, Message = "sessionId is required" });

    try
    {
        var cacheKey = BuildMapViewCacheKey("neighbours-for-primary", sessionId, dls ?? "all", uls ?? "all");
        var cached = await TryGetMapViewCacheAsync<object>(cacheKey);
        if (cached != null)
            return Ok(cached);

        var conn = db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync();

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT *
            FROM tbl_network_log
            WHERE session_id = @sid
              AND (@dls IS NULL OR TRIM(@dls) = '' OR dls = @dls)
              AND (@uls IS NULL OR TRIM(@uls) = '' OR uls = @uls)
            ORDER BY `timestamp` ASC;";

        AddParam(cmd, "@sid", sessionId);
        AddParam(cmd, "@dls", string.IsNullOrWhiteSpace(dls) ? DBNull.Value : dls);
        AddParam(cmd, "@uls", string.IsNullOrWhiteSpace(uls) ? DBNull.Value : uls);

        var rows = new List<Dictionary<string, object?>>();
        await using (var r = await cmd.ExecuteReaderAsync())
        {
            while (await r.ReadAsync())
            {
                var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < r.FieldCount; i++)
                    row[r.GetName(i)] = await r.IsDBNullAsync(i) ? null : r.GetValue(i);
                rows.Add(row);
            }
        }

        if (rows.Count == 0)
        {
            var empty = new { Status = 1, sessionId, primaries = Array.Empty<object>() };
            await SetMapViewCacheAsync(cacheKey, empty);
            return Ok(empty);
        }

        // --------------------------------------------------------------------
        // Helper functions
        // --------------------------------------------------------------------

        static string GS(Dictionary<string, object?> d, string k)
            => d.TryGetValue(k, out var v) && v != null ? Convert.ToString(v) ?? "" : "";

        static object? G(Dictionary<string, object?> d, string k)
            => d.TryGetValue(k, out var v) ? v : null;

        static string ExtractValue(string input, string key)
        {
            if (string.IsNullOrWhiteSpace(input)) return "";
            var match = Regex.Match(input, key + @"\s*=\s*([A-Za-z0-9]+)", RegexOptions.IgnoreCase);
            return match.Success ? match.Groups[1].Value : "";
        }

        static bool IsPrimary(Dictionary<string, object?> d)
        {
            var p = GS(d, "primary_cell_info_1");
            return !string.IsNullOrWhiteSpace(p)
                   && p.Contains("mRegistered=YES", StringComparison.OrdinalIgnoreCase);
        }

        // Group rows by timestamp
        var groups = rows
            .GroupBy(row => GS(row, "timestamp"))
            .Where(g => g.Any(IsPrimary))
            .OrderBy(g => g.Key)
            .ToList();

        var primaries = new List<object>();
        var allPrimaryList = new List<(string primaryCellId, string pci, string id, string lat, string lon)>();

        foreach (var g in groups)
        {
            var primary = g.First(IsPrimary);
            var pInfo = GS(primary, "primary_cell_info_1");

            var nrId = ExtractValue(pInfo, "mNci");
            var lteId = ExtractValue(pInfo, "mCi");

            string primaryCellId =
                !string.IsNullOrWhiteSpace(nrId) ? nrId :
                !string.IsNullOrWhiteSpace(lteId) ? lteId :
                GS(primary, "cell_id");

            string primaryPci = ExtractValue(pInfo, "mPci");
            if (string.IsNullOrWhiteSpace(primaryPci))
                primaryPci = GS(primary, "pci");

            var lat = GS(primary, "lat");
            var lon = GS(primary, "lon");

            allPrimaryList.Add((primaryCellId, primaryPci, GS(primary, "id"), lat, lon));

            var neighbours = g.Where(x => !IsPrimary(x)).Select(n =>
            {
                var txt = GS(n, "neighbour_cell_info_1");
                var nr = ExtractValue(txt, "mNci");
                var lte = ExtractValue(txt, "mCi");

                string cellId =
                    !string.IsNullOrWhiteSpace(nr) ? nr :
                    !string.IsNullOrWhiteSpace(lte) ? lte :
                    primaryCellId;

                return new
                {
                    id = GS(n, "id"),
                    cell_id = cellId,
                    pci = GS(n, "pci"),
                    rsrq = G(n, "rsrq"),
                    rsrp = G(n, "rsrp"),
                    sinr = G(n, "sinr"),
                    mos = G(n, "mos"),
                    jitter = G(n, "jitter"),
                    dl_tpt = G(n, "dl_tpt"),
                    ul_tpt = G(n, "ul_tpt"),
                    lat = G(n, "lat"),
                    lon = G(n, "lon"),
                    band = G(n, "band"),
                    latency = G(n, "latency")
                };
            }).ToList();

            primaries.Add(new
            {
                primary_id = GS(primary, "id"),
                primary_cell_id = primaryCellId,
                primary_pci = primaryPci,
                neighbours_data = neighbours
            });
        }

        // --------------------------------------------------------------------
        // PCI COLLISION BASED ON PRIMARY + SAME LAT/LON CONDITION
        // --------------------------------------------------------------------

        var primaryPciCollision =
            allPrimaryList
            .GroupBy(x => x.pci)
            .Where(g => g.Select(z => z.primaryCellId).Distinct().Count() > 1) // PCI repeated on different cell IDs
            .Select(g =>
            {
                // Group by lat+lon (same location)
                var latLonGroups = g
                    .GroupBy(z => new { z.lat, z.lon })
                    .Where(gl => gl.Count() > 1) // same lat+lon
                    .ToList();

                if (!latLonGroups.Any())
                    return null; // no lat/lon match Ã¢â€ â€™ no collision

                return new
                {
                    pci = g.Key,
                    locations = latLonGroups.Select(gl => new
                    {
                        lat = gl.Key.lat,
                        lon = gl.Key.lon,
                        cells = gl.Select(c => new
                        {
                            cell_id = c.primaryCellId,
                            id = c.id
                        }).ToList()
                    }).ToList()
                };
            })
            .Where(x => x != null)
            .ToList();

        var response = new
        {
            Status = 1,
            sessionId,
            pci_collision_primary = primaryPciCollision,
            primaries
        };
        await SetMapViewCacheAsync(cacheKey, response);
        return Ok(response);
    }
    catch (Exception ex)
    {
        return StatusCode(500, new
        {
            Status = 0,
            Message = SafeException.Get(ex)
        });
    }
}



[HttpGet, Route("GetProjects")]
public async Task<IActionResult> GetProjects([FromQuery] int? company_id = null)
{
    var message = new ReturnAPIResponse();
    int targetCompanyId = 0;
    bool isSuperAdmin = false;
    int currentUserId = 0;
    bool useUserScope = false;

    try
    {
        cf.SessionCheck();

        // 1. Resolve company securely (same pattern)
        targetCompanyId = GetTargetCompanyId(company_id);
        isSuperAdmin = _userScope.IsSuperAdmin(User);
        currentUserId = GetCurrentUserId();
        useUserScope = !isSuperAdmin && targetCompanyId == 0 && currentUserId > 0;

        // Super admin check
        if (targetCompanyId == 0 && !isSuperAdmin && !useUserScope)
        {
            return Unauthorized(new
            {
                Status = 0,
                Message = "Unauthorized. Invalid Company."
            });
        }

        var cacheVersion = await ProjectListCache.GetVersionAsync(_redis);
        var cacheKey = cacheVersion == null ? null : BuildMapViewCacheKey(
            ProjectListCache.KeyPrefix, GetProjectListCacheScope(), targetCompanyId, useUserScope ? currentUserId : 0, cacheVersion);
        if (cacheKey != null)
        {
            var cached = await TryGetMapViewCacheAsync<object>(cacheKey);
            if (cached != null)
                return Json(cached);
        }

        // 2. Query with company filter + joined region geometry.
        List<object> projects;
        try
        {
            projects = await GetProjectsFromRawSqlAsync(
                targetCompanyId,
                isSuperAdmin,
                useUserScope,
                currentUserId);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Defensive fallback for schema/driver/cache inconsistencies across DBs (main/TW).
            Console.WriteLine($"[GetProjects] Raw SQL path failed, using fallback. Error: {ex}");
            projects = await GetProjectsFallbackAsync(targetCompanyId, isSuperAdmin, useUserScope, currentUserId);
        }

        message.Status = 1;
        message.Data = projects;
        // A refresh that started before a project change can only fill its old cache key.
        if (cacheKey != null)
            await SetMapViewCacheAsync(cacheKey, message);
    }
    catch (OperationCanceledException)
    {
        throw;
    }
    catch (Exception ex)
    {
        if (ex is KeyNotFoundException ||
            SafeException.Get(ex).Contains("not present in the dictionary", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var safeProjects = await GetProjectsFallbackAsync(targetCompanyId, isSuperAdmin, useUserScope, currentUserId);
                message.Status = 1;
                message.Data = safeProjects;
                message.Message = "Project list returned with fallback.";
                return Json(message);
            }
            catch (Exception fallbackEx) when (fallbackEx is not OperationCanceledException)
            {
                Console.WriteLine($"[GetProjects] Outer fallback failed: {fallbackEx}");
            }
        }

        message.Status = 0;
        message.Message = DisplayMessage.ErrorMessage + " " + SafeException.Get(ex);
    }

    return Json(message);
}

private async Task<List<object>> GetProjectsFromRawSqlAsync(
    int targetCompanyId,
    bool isSuperAdmin,
    bool useUserScope,
    int currentUserId)
{
    var projects = new List<object>();
    string connString = db.Database.GetConnectionString() ?? throw new InvalidOperationException("Database connection is not configured.");

    using var conn = new MySqlConnection(connString);
    await conn.OpenAsync(HttpContext.RequestAborted);
    var projectColumns = await GetTableColumnSetAsync(conn, "tbl_project");
    var gridSizeSelect = projectColumns.Contains("grid_size")
        ? "p.grid_size"
        : "NULL AS grid_size";
    var logGridSelect = projectColumns.Contains("log_grid")
        ? "p.log_grid"
        : "NULL AS log_grid";
    var siteSizeSelect = projectColumns.Contains("sitesize")
        ? "p.sitesize"
        : "1.00 AS sitesize";
    var l3Select = projectColumns.Contains("l3")
        ? "COALESCE(p.l3, FALSE) AS l3"
        : "FALSE AS l3";
    var eventSelect = projectColumns.Contains("event")
        ? "COALESCE(p.`event`, FALSE) AS event"
        : "FALSE AS event";
    var createdByUserFilter = projectColumns.Contains("created_by_user_id")
        ? "OR (@uid > 0 AND p.created_by_user_id = @uid)"
        : string.Empty;

    using var cmd = conn.CreateCommand();
    cmd.CommandText = $@"
        SELECT
            p.id,
            p.project_name,
            p.ref_session_id,
            p.from_date,
            p.to_date,
            p.provider,
            p.tech,
            p.band,
            p.earfcn,
            p.apps,
            {gridSizeSelect},
            {logGridSelect},
            {siteSizeSelect},
            {l3Select},
            {eventSelect},
            p.created_on,
            p.Download_path,
            ST_AsText(p.polygon) AS project_polygon_wkt,
            mr.region_wkt,
            mr.region_blob_b64,
            COALESCE(ST_AsText(p.polygon), mr.region_wkt) AS geometry_wkt
        FROM tbl_project p
        LEFT JOIN (
            SELECT
                mr1.tbl_project_id,
                ST_AsText(mr1.region) AS region_wkt,
                TO_BASE64(mr1.region) AS region_blob_b64
            FROM map_regions mr1
            INNER JOIN (
                SELECT tbl_project_id, MAX(id) AS max_id
                FROM map_regions
                WHERE tbl_project_id IS NOT NULL
                GROUP BY tbl_project_id
            ) picked
              ON picked.tbl_project_id = mr1.tbl_project_id
             AND picked.max_id = mr1.id
        ) mr
          ON mr.tbl_project_id = p.id
        WHERE (p.status IS NULL OR p.status <> 0)
          AND (
                @global = 1
                OR p.company_id = @cid
                {createdByUserFilter}
              )
        ORDER BY p.id DESC;";

    cmd.Parameters.AddWithValue("@global", isSuperAdmin && targetCompanyId == 0 ? 1 : 0);
    cmd.Parameters.AddWithValue("@cid", targetCompanyId);
    cmd.Parameters.AddWithValue("@uid", useUserScope ? currentUserId : 0);

    using (var reader = await cmd.ExecuteReaderAsync(HttpContext.RequestAborted))
    {
        while (await reader.ReadAsync(HttpContext.RequestAborted))
            projects.Add(ReadProjectListRow(reader, includeGeometry: true));
    }

    await SanitizeProjectListSessionsAsync(projects);
    return projects;
}

private async Task<List<object>> GetProjectsFallbackAsync(
    int targetCompanyId,
    bool isSuperAdmin,
    bool useUserScope,
    int currentUserId)
{
    var projects = new List<object>();
    string connString = db.Database.GetConnectionString() ?? throw new InvalidOperationException("Database connection is not configured.");

    using var conn = new MySqlConnection(connString);
    await conn.OpenAsync(HttpContext.RequestAborted);

    var projectColumns = await GetTableColumnSetAsync(conn, "tbl_project");
    var gridSizeSelect = projectColumns.Contains("grid_size")
        ? "p.grid_size"
        : "NULL AS grid_size";
    var logGridSelect = projectColumns.Contains("log_grid")
        ? "p.log_grid"
        : "NULL AS log_grid";
    var siteSizeSelect = projectColumns.Contains("sitesize")
        ? "p.sitesize"
        : "1.00 AS sitesize";
    var l3Select = projectColumns.Contains("l3")
        ? "COALESCE(p.l3, FALSE) AS l3"
        : "FALSE AS l3";
    var eventSelect = projectColumns.Contains("event")
        ? "COALESCE(p.`event`, FALSE) AS event"
        : "FALSE AS event";
    var createdByUserFilter = projectColumns.Contains("created_by_user_id")
        ? "OR (@uid > 0 AND p.created_by_user_id = @uid)"
        : string.Empty;

    using var cmd = conn.CreateCommand();
    cmd.CommandText = $@"
        SELECT
            p.id,
            p.project_name,
            p.ref_session_id,
            p.from_date,
            p.to_date,
            p.provider,
            p.tech,
            p.band,
            p.earfcn,
            p.apps,
            {gridSizeSelect},
            {logGridSelect},
            {siteSizeSelect},
            {l3Select},
            {eventSelect},
            p.created_on,
            p.Download_path
        FROM tbl_project p
        WHERE (p.status IS NULL OR p.status <> 0)
          AND (
                @global = 1
                OR p.company_id = @cid
                {createdByUserFilter}
              )
        ORDER BY p.id DESC;";

    cmd.Parameters.AddWithValue("@global", isSuperAdmin && targetCompanyId == 0 ? 1 : 0);
    cmd.Parameters.AddWithValue("@cid", targetCompanyId);
    cmd.Parameters.AddWithValue("@uid", useUserScope ? currentUserId : 0);

    using (var reader = await cmd.ExecuteReaderAsync(HttpContext.RequestAborted))
    {
        while (await reader.ReadAsync(HttpContext.RequestAborted))
            projects.Add(ReadProjectListRow(reader, includeGeometry: false));
    }

    await SanitizeProjectListSessionsAsync(projects);
    return projects;
}


[HttpGet, Route("GetDominanceDetails")]
public async Task<JsonResult> GetDominanceDetails([FromQuery] MapFilter1 filters)
{
    var sessionIds = filters?.GetSessionIds() ?? new List<long>();
    if (sessionIds.Count == 0)
        return Json(new { success = false, message = "No valid session IDs provided" });

    try
    {
        var cacheKey = BuildMapViewCacheKey("dominance-details-v2", sessionIds, filters?.NetworkType ?? "all");
        var cached = await TryGetMapViewCacheAsync<object>(cacheKey);
        if (cached != null)
            return Json(cached);

        string connString = db.Database.GetConnectionString() ?? throw new InvalidOperationException("Database connection is not configured.");
        using var conn = new MySqlConnection(connString);
        await conn.OpenAsync();

        using var cmdConfig = new MySqlCommand("SET SESSION TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;", conn);
        await cmdConfig.ExecuteNonQueryAsync();

        // 1. Build Parameters
        var idParams = new List<string>();
        var p = new Dictionary<string, object>();
        for (int i = 0; i < sessionIds.Count; i++)
        {
            string pname = $"@sid{i}";
            idParams.Add(pname);
            p.Add(pname, sessionIds[i]);
        }

        string sessionWhereClause = idParams.Any() 
            ? $"t1.session_id IN ({string.Join(",", idParams)})" 
            : "1=0";

        // network type filter for dominance query
        string networkClause = "";
        if (!string.IsNullOrWhiteSpace(filters?.NetworkType) &&
            !filters.NetworkType.Equals("All", StringComparison.OrdinalIgnoreCase))
        {
            var nt = filters.NetworkType.Trim();
            if (nt.Equals("5G", StringComparison.OrdinalIgnoreCase) ||
                nt.Equals("4G", StringComparison.OrdinalIgnoreCase) ||
                nt.Equals("3G", StringComparison.OrdinalIgnoreCase) ||
                nt.Equals("2G", StringComparison.OrdinalIgnoreCase))
            {
                // use parameter to avoid SQL injection
                networkClause = " AND t1.network LIKE @netPattern";
                p.Add("@netPattern", $"%{nt}%");
            }
        }

        // 2. The SQL Query
        string sql = $@"
            SELECT 
                t1.session_id,
                t1.id AS LogId,
                t1.lat,
                t1.lon,
                t1.rsrp AS PrimaryRsrp,
                t2.pci AS NeighbourPci,
                t2.rsrp AS NeighbourRsrp,
                (t1.rsrp - t2.rsrp) AS DominanceValue
            FROM tbl_network_log t1
            JOIN tbl_network_log_neighbour t2 
                ON t1.session_id = t2.session_id 
                AND t1.timestamp = t2.timestamp
            WHERE {sessionWhereClause}
                AND t1.primary_cell_info_1 LIKE '%mRegistered=YES%'
                AND t1.rsrp IS NOT NULL 
                AND t2.rsrp IS NOT NULL
                {networkClause}
            ORDER BY t1.id, DominanceValue ASC
            ";

        // 3. Grouping Logic
        var groupedData = new Dictionary<string, Dictionary<string, object>>();

        using var cmd = new MySqlCommand(sql, conn);
        foreach (var param in p) cmd.Parameters.AddWithValue(param.Key, param.Value);

        using var rd = await cmd.ExecuteReaderAsync();
        while (await rd.ReadAsync())
        {
            string logId = rd.GetInt64(1).ToString();
            
            // Format as number or string depending on your preference. 
            // Using double here so it appears as number in JSON [ -12.5, 5.0 ]
            double primaryRsrp = Math.Round(Convert.ToDouble(rd.GetValue(4)), 2);
            string? neighbourPci = rd.IsDBNull(5) ? null : rd.GetString(5);
            double neighbourRsrp = Math.Round(Convert.ToDouble(rd.GetValue(6)), 2);
            double domVal = Math.Round(Convert.ToDouble(rd.GetValue(7)), 2); 

            // If new LogId, create the row structure
            if (!groupedData.ContainsKey(logId))
            {
                var row = new Dictionary<string, object>();
                row["session_id"] = rd.GetInt64(0).ToString();
                row["LogId"] = logId;
                row["lat"] = rd.IsDBNull(2) ? 0.0 : rd.GetDouble(2);
                row["lon"] = rd.IsDBNull(3) ? 0.0 : rd.GetDouble(3);
                
                // Initialize the simple list
                row["dominance"] = new List<double>(); 
                row["dominanceDetails"] = new List<Dictionary<string, object?>>(); 

                groupedData[logId] = row;
            }

            // Add value to the array
            var domList = groupedData[logId]["dominance"] as List<double> ?? throw new InvalidOperationException("Dominance list is missing.");
            domList.Add(domVal);

            var detailList = groupedData[logId]["dominanceDetails"] as List<Dictionary<string, object?>> ?? throw new InvalidOperationException("Dominance details are missing.");
            detailList.Add(new Dictionary<string, object?>
            {
                ["dominance"] = domVal,
                ["primaryRsrp"] = primaryRsrp,
                ["neighbourPci"] = neighbourPci,
                ["neighbourRsrp"] = neighbourRsrp
            });
        }

        var response = new 
        { 
            success = true, 
            count = groupedData.Count, 
            data = groupedData.Values 
        };
        await SetMapViewCacheAsync(cacheKey, response);
        return Json(response);
    }
    catch (Exception ex)
    {
        return Json(new { success = false, message = "Server Error", details = SafeException.Get(ex) });
    }
}

[HttpGet, Route("Get2GCiAnalysis")]
public Task<JsonResult> Get2GCiAnalysis([FromQuery] MapFilter1 filters)
    => Get2GCiAnalysisCore(filters);

[HttpPost, Route("Get2GCiAnalysis")]
public Task<JsonResult> Get2GCiAnalysisPost([FromBody] MapFilter1 filters)
    => Get2GCiAnalysisCore(filters);

private async Task<JsonResult> Get2GCiAnalysisCore(MapFilter1 filters)
{
    var sessionIds = filters?.GetSessionIds() ?? new List<long>();
    if (sessionIds.Count == 0)
        return Json(new { status = 0, success = false, message = "No valid session IDs provided." });

    try
    {
        var limit = Math.Clamp(filters?.limit ?? 20000, 1, 50000);
        var cacheKey = BuildMapViewCacheKey(
            "2g-ci-analysis-v16",
            sessionIds,
            filters?.StartDate,
            filters?.EndDate,
            limit);
        if (filters?.force_refresh != true && filters?.ForceRefresh != true)
        {
            var cached = await TryGetMapViewCacheAsync<object>(cacheKey);
            if (cached != null)
                return Json(cached);
        }

        await using var conn = new MySqlConnection(db.Database.GetConnectionString());
        await conn.OpenAsync();
        await using (var isolation = new MySqlCommand("SET SESSION TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;", conn))
            await isolation.ExecuteNonQueryAsync();

        await using var cmd = conn.CreateCommand();
        var idParams = new List<string>();
        for (var i = 0; i < sessionIds.Count; i++)
        {
            var name = $"@sid{i}";
            idParams.Add(name);
            Add(cmd, name, sessionIds[i]);
        }

        var dateFilter = string.Empty;
        if (filters?.StartDate.HasValue == true)
        {
            dateFilter += " AND t1.timestamp >= @startDate";
            Add(cmd, "@startDate", filters.StartDate.Value);
        }
        if (filters?.EndDate.HasValue == true)
        {
            dateFilter += " AND t1.timestamp <= @endDate";
            Add(cmd, "@endDate", filters.EndDate.Value);
        }

        Add(cmd, "@limit", limit);
        cmd.CommandTimeout = 180;
        cmd.CommandText = $@"
            WITH base_serving AS (
                SELECT
                    t1.session_id,
                    t1.id AS log_id,
                    t1.timestamp,
                    t1.lat,
                    t1.lon,
                    COALESCE(NULLIF(t1.m_alpha_short, ''), NULLIF(t1.m_alpha_long, '')) AS provider,
                    t1.network,
                    t1.cell_id AS serving_cell_id,
                    t1.pci AS serving_pci,
                    t1.all_neigbor_cell_info,
                    CASE
                        WHEN COALESCE(
                            CASE
                                WHEN LOCATE('CellSignalStrengthGsm:', COALESCE(t1.primary_cell_info_1, '')) > 0
                                     AND LOCATE('rssi=', SUBSTRING(t1.primary_cell_info_1, LOCATE('CellSignalStrengthGsm:', t1.primary_cell_info_1))) > 0
                                THEN CAST(SUBSTRING_INDEX(SUBSTRING_INDEX(SUBSTRING(t1.primary_cell_info_1, LOCATE('CellSignalStrengthGsm:', t1.primary_cell_info_1)), 'rssi=', -1), ' ', 1) AS DECIMAL(10,2))
                                ELSE NULL
                            END,
                            t1.rssi,
                            t1.rsrp
                        ) BETWEEN 0 AND 63
                        THEN COALESCE(
                            CASE
                                WHEN LOCATE('CellSignalStrengthGsm:', COALESCE(t1.primary_cell_info_1, '')) > 0
                                     AND LOCATE('rssi=', SUBSTRING(t1.primary_cell_info_1, LOCATE('CellSignalStrengthGsm:', t1.primary_cell_info_1))) > 0
                                THEN CAST(SUBSTRING_INDEX(SUBSTRING_INDEX(SUBSTRING(t1.primary_cell_info_1, LOCATE('CellSignalStrengthGsm:', t1.primary_cell_info_1)), 'rssi=', -1), ' ', 1) AS DECIMAL(10,2))
                                ELSE NULL
                            END,
                            t1.rssi,
                            t1.rsrp
                        ) - 110
                        ELSE COALESCE(
                            CASE
                                WHEN LOCATE('CellSignalStrengthGsm:', COALESCE(t1.primary_cell_info_1, '')) > 0
                                     AND LOCATE('rssi=', SUBSTRING(t1.primary_cell_info_1, LOCATE('CellSignalStrengthGsm:', t1.primary_cell_info_1))) > 0
                                THEN CAST(SUBSTRING_INDEX(SUBSTRING_INDEX(SUBSTRING(t1.primary_cell_info_1, LOCATE('CellSignalStrengthGsm:', t1.primary_cell_info_1)), 'rssi=', -1), ' ', 1) AS DECIMAL(10,2))
                                ELSE NULL
                            END,
                            t1.rssi,
                            t1.rsrp
                        )
                    END AS serving_rssi_dbm
                FROM tbl_network_log t1
                WHERE t1.session_id IN ({string.Join(",", idParams)})
                  AND (
                      (
                          LOWER(COALESCE(t1.`primary`, '')) = 'yes'
                          AND (
                              UPPER(COALESCE(t1.network, '')) LIKE '%GSM%'
                              OR UPPER(COALESCE(t1.network, '')) LIKE '%2G%'
                              OR UPPER(COALESCE(t1.network, '')) LIKE '%EDGE%'
                              OR UPPER(COALESCE(t1.network, '')) LIKE '%GPRS%'
                              OR UPPER(CONCAT_WS(' ', COALESCE(t1.band, ''), COALESCE(t1.primary_cell_info_1, ''))) LIKE '%GSM%'
                              OR UPPER(CONCAT_WS(' ', COALESCE(t1.band, ''), COALESCE(t1.primary_cell_info_1, ''))) LIKE '%GERAN%'
                          )
                      )
                      OR (
                          t1.primary_cell_info_1 LIKE '%CellInfoGsm:%'
                          AND t1.primary_cell_info_1 LIKE '%mRegistered=YES%'
                      )
                  )
                  AND COALESCE(
                      CASE
                          WHEN LOCATE('CellSignalStrengthGsm:', COALESCE(t1.primary_cell_info_1, '')) > 0
                               AND LOCATE('rssi=', SUBSTRING(t1.primary_cell_info_1, LOCATE('CellSignalStrengthGsm:', t1.primary_cell_info_1))) > 0
                          THEN CAST(SUBSTRING_INDEX(SUBSTRING_INDEX(SUBSTRING(t1.primary_cell_info_1, LOCATE('CellSignalStrengthGsm:', t1.primary_cell_info_1)), 'rssi=', -1), ' ', 1) AS DECIMAL(10,2))
                          ELSE NULL
                      END,
                      t1.rssi,
                      t1.rsrp
                  ) IS NOT NULL
                  AND (
                      UPPER(COALESCE(t1.network, '')) LIKE '%GSM%'
                      OR UPPER(COALESCE(t1.network, '')) LIKE '%2G%'
                      OR UPPER(COALESCE(t1.network, '')) LIKE '%EDGE%'
                      OR UPPER(COALESCE(t1.network, '')) LIKE '%GPRS%'
                      OR UPPER(CONCAT_WS(' ', COALESCE(t1.band, ''), COALESCE(t1.primary_cell_info_1, ''))) LIKE '%GSM%'
                      OR UPPER(CONCAT_WS(' ', COALESCE(t1.band, ''), COALESCE(t1.primary_cell_info_1, ''))) LIKE '%GERAN%'
                  )
                  {dateFilter}
                ORDER BY t1.session_id, t1.timestamp, t1.id
                LIMIT @limit
            ),
            filtered_neighbours AS (
                SELECT
                    t2.id,
                    t2.session_id,
                    t2.timestamp,
                    t2.lat,
                    t2.lon,
                    CASE
                        WHEN COALESCE(
                            CASE
                                WHEN LOCATE('CellSignalStrengthGsm:', COALESCE(t2.primary_cell_info_1, '')) > 0
                                     AND LOCATE('rssi=', SUBSTRING(t2.primary_cell_info_1, LOCATE('CellSignalStrengthGsm:', t2.primary_cell_info_1))) > 0
                                THEN CAST(SUBSTRING_INDEX(SUBSTRING_INDEX(SUBSTRING(t2.primary_cell_info_1, LOCATE('CellSignalStrengthGsm:', t2.primary_cell_info_1)), 'rssi=', -1), ' ', 1) AS DECIMAL(10,2))
                                ELSE NULL
                            END,
                            t2.rsrp
                        ) BETWEEN 0 AND 63
                        THEN COALESCE(
                            CASE
                                WHEN LOCATE('CellSignalStrengthGsm:', COALESCE(t2.primary_cell_info_1, '')) > 0
                                     AND LOCATE('rssi=', SUBSTRING(t2.primary_cell_info_1, LOCATE('CellSignalStrengthGsm:', t2.primary_cell_info_1))) > 0
                                THEN CAST(SUBSTRING_INDEX(SUBSTRING_INDEX(SUBSTRING(t2.primary_cell_info_1, LOCATE('CellSignalStrengthGsm:', t2.primary_cell_info_1)), 'rssi=', -1), ' ', 1) AS DECIMAL(10,2))
                                ELSE NULL
                            END,
                            t2.rsrp
                        ) - 110
                        ELSE COALESCE(
                            CASE
                                WHEN LOCATE('CellSignalStrengthGsm:', COALESCE(t2.primary_cell_info_1, '')) > 0
                                     AND LOCATE('rssi=', SUBSTRING(t2.primary_cell_info_1, LOCATE('CellSignalStrengthGsm:', t2.primary_cell_info_1))) > 0
                                THEN CAST(SUBSTRING_INDEX(SUBSTRING_INDEX(SUBSTRING(t2.primary_cell_info_1, LOCATE('CellSignalStrengthGsm:', t2.primary_cell_info_1)), 'rssi=', -1), ' ', 1) AS DECIMAL(10,2))
                                ELSE NULL
                            END,
                            t2.rsrp
                        )
                    END AS neighbour_rssi_dbm,
                    NULLIF(TRIM(t2.cell_id), '') AS neighbour_cell_id
                FROM tbl_network_log_neighbour t2
                WHERE t2.session_id IN ({string.Join(",", idParams)})
                  AND COALESCE(
                      CASE
                          WHEN LOCATE('CellSignalStrengthGsm:', COALESCE(t2.primary_cell_info_1, '')) > 0
                               AND LOCATE('rssi=', SUBSTRING(t2.primary_cell_info_1, LOCATE('CellSignalStrengthGsm:', t2.primary_cell_info_1))) > 0
                          THEN CAST(SUBSTRING_INDEX(SUBSTRING_INDEX(SUBSTRING(t2.primary_cell_info_1, LOCATE('CellSignalStrengthGsm:', t2.primary_cell_info_1)), 'rssi=', -1), ' ', 1) AS DECIMAL(10,2))
                          ELSE NULL
                      END,
                      t2.rsrp
                  ) IS NOT NULL
                  AND (
                      UPPER(COALESCE(t2.network, '')) LIKE '%GSM%'
                      OR UPPER(COALESCE(t2.network, '')) LIKE '%2G%'
                      OR UPPER(COALESCE(t2.network, '')) LIKE '%EDGE%'
                      OR UPPER(COALESCE(t2.network, '')) LIKE '%GPRS%'
                      OR UPPER(CONCAT_WS(' ', COALESCE(t2.band, ''), COALESCE(t2.primary_cell_info_1, ''), COALESCE(t2.all_neigbor_cell_info, ''))) LIKE '%GSM%'
                      OR UPPER(CONCAT_WS(' ', COALESCE(t2.band, ''), COALESCE(t2.primary_cell_info_1, ''), COALESCE(t2.all_neigbor_cell_info, ''))) LIKE '%GERAN%'
                  )
                UNION ALL
                SELECT
                    t2.id,
                    t2.session_id,
                    t2.timestamp,
                    t2.lat,
                    t2.lon,
                    CASE
                        WHEN COALESCE(
                            CASE
                                WHEN LOCATE('CellSignalStrengthGsm:', COALESCE(t2.primary_cell_info_1, '')) > 0
                                     AND LOCATE('rssi=', SUBSTRING(t2.primary_cell_info_1, LOCATE('CellSignalStrengthGsm:', t2.primary_cell_info_1))) > 0
                                THEN CAST(SUBSTRING_INDEX(SUBSTRING_INDEX(SUBSTRING(t2.primary_cell_info_1, LOCATE('CellSignalStrengthGsm:', t2.primary_cell_info_1)), 'rssi=', -1), ' ', 1) AS DECIMAL(10,2))
                                ELSE NULL
                            END,
                            t2.rssi,
                            t2.rsrp
                        ) BETWEEN 0 AND 63
                        THEN COALESCE(
                            CASE
                                WHEN LOCATE('CellSignalStrengthGsm:', COALESCE(t2.primary_cell_info_1, '')) > 0
                                     AND LOCATE('rssi=', SUBSTRING(t2.primary_cell_info_1, LOCATE('CellSignalStrengthGsm:', t2.primary_cell_info_1))) > 0
                                THEN CAST(SUBSTRING_INDEX(SUBSTRING_INDEX(SUBSTRING(t2.primary_cell_info_1, LOCATE('CellSignalStrengthGsm:', t2.primary_cell_info_1)), 'rssi=', -1), ' ', 1) AS DECIMAL(10,2))
                                ELSE NULL
                            END,
                            t2.rssi,
                            t2.rsrp
                        ) - 110
                        ELSE COALESCE(
                            CASE
                                WHEN LOCATE('CellSignalStrengthGsm:', COALESCE(t2.primary_cell_info_1, '')) > 0
                                     AND LOCATE('rssi=', SUBSTRING(t2.primary_cell_info_1, LOCATE('CellSignalStrengthGsm:', t2.primary_cell_info_1))) > 0
                                THEN CAST(SUBSTRING_INDEX(SUBSTRING_INDEX(SUBSTRING(t2.primary_cell_info_1, LOCATE('CellSignalStrengthGsm:', t2.primary_cell_info_1)), 'rssi=', -1), ' ', 1) AS DECIMAL(10,2))
                                ELSE NULL
                            END,
                            t2.rssi,
                            t2.rsrp
                        )
                    END AS neighbour_rssi_dbm,
                    NULLIF(TRIM(t2.cell_id), '') AS neighbour_cell_id
                FROM tbl_network_log t2
                WHERE t2.session_id IN ({string.Join(",", idParams)})
                  AND (
                      LOWER(COALESCE(t2.`primary`, '')) = 'no'
                      OR t2.primary_cell_info_1 LIKE '%mRegistered=NO%'
                  )
                  AND COALESCE(
                      CASE
                          WHEN LOCATE('CellSignalStrengthGsm:', COALESCE(t2.primary_cell_info_1, '')) > 0
                               AND LOCATE('rssi=', SUBSTRING(t2.primary_cell_info_1, LOCATE('CellSignalStrengthGsm:', t2.primary_cell_info_1))) > 0
                          THEN CAST(SUBSTRING_INDEX(SUBSTRING_INDEX(SUBSTRING(t2.primary_cell_info_1, LOCATE('CellSignalStrengthGsm:', t2.primary_cell_info_1)), 'rssi=', -1), ' ', 1) AS DECIMAL(10,2))
                          ELSE NULL
                      END,
                      t2.rssi,
                      t2.rsrp
                  ) IS NOT NULL
                  AND (
                      UPPER(COALESCE(t2.network, '')) LIKE '%GSM%'
                      OR UPPER(COALESCE(t2.network, '')) LIKE '%2G%'
                      OR UPPER(COALESCE(t2.network, '')) LIKE '%EDGE%'
                      OR UPPER(COALESCE(t2.network, '')) LIKE '%GPRS%'
                      OR UPPER(CONCAT_WS(' ', COALESCE(t2.band, ''), COALESCE(t2.primary_cell_info_1, ''), COALESCE(t2.all_neigbor_cell_info, ''))) LIKE '%GSM%'
                      OR UPPER(CONCAT_WS(' ', COALESCE(t2.band, ''), COALESCE(t2.primary_cell_info_1, ''), COALESCE(t2.all_neigbor_cell_info, ''))) LIKE '%GERAN%'
                  )
            )
            SELECT
                q.session_id,
                q.log_id,
                q.timestamp,
                q.lat,
                q.lon,
                q.provider,
                q.network,
                q.serving_cell_id,
                q.serving_pci,
                q.serving_rssi_dbm,
                q.neighbour_count,
                q.strongest_neighbour_rssi_dbm,
                q.total_interference_dbm,
                CASE
                    WHEN q.strongest_neighbour_rssi_dbm IS NULL THEN NULL
                    ELSE q.serving_rssi_dbm - q.strongest_neighbour_rssi_dbm
                END AS ci_db,
                q.all_neigbor_cell_info
            FROM (
                SELECT
                    b.session_id,
                    b.log_id,
                    b.timestamp,
                    b.lat,
                    b.lon,
                    b.provider,
                    b.network,
                    b.serving_cell_id,
                    b.serving_pci,
                    b.all_neigbor_cell_info,
                    b.serving_rssi_dbm,
                    COUNT(t2.id) AS neighbour_count,
                    MAX(t2.neighbour_rssi_dbm) AS strongest_neighbour_rssi_dbm,
                    MAX(t2.neighbour_rssi_dbm) AS total_interference_dbm
                FROM base_serving b
                LEFT JOIN filtered_neighbours t2
                    ON t2.session_id = b.session_id
                   AND t2.timestamp >= DATE_SUB(b.timestamp, INTERVAL 2 SECOND)
                   AND t2.timestamp <= DATE_ADD(b.timestamp, INTERVAL 2 SECOND)
                   AND (
                       (t2.lat IS NULL AND b.lat IS NULL)
                       OR ROUND(t2.lat, 6) = ROUND(b.lat, 6)
                   )
                   AND (
                       (t2.lon IS NULL AND b.lon IS NULL)
                       OR ROUND(t2.lon, 6) = ROUND(b.lon, 6)
                   )
                   AND (
                       t2.neighbour_cell_id IS NULL
                       OR NULLIF(TRIM(b.serving_cell_id), '') IS NULL
                       OR t2.neighbour_cell_id <> NULLIF(TRIM(b.serving_cell_id), '')
                   )
                GROUP BY
                    b.session_id, b.log_id, b.timestamp, b.lat, b.lon,
                    b.provider, b.network, b.serving_cell_id, b.serving_pci, b.all_neigbor_cell_info, b.serving_rssi_dbm
            ) q
            ORDER BY q.session_id, q.timestamp, q.log_id
            ;";

        var rows = new List<Dictionary<string, object?>>();
        var ciValues = new List<double>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var servingRssi = reader.IsDBNull(9) ? (double?)null : Math.Round(Convert.ToDouble(reader.GetValue(9), CultureInfo.InvariantCulture), 2);
            var neighbourCount = reader.IsDBNull(10) ? 0 : Convert.ToInt32(reader.GetValue(10), CultureInfo.InvariantCulture);
            var strongestNeighbour = reader.IsDBNull(11) ? (double?)null : Math.Round(Convert.ToDouble(reader.GetValue(11), CultureInfo.InvariantCulture), 2);
            var neighbourInfoText = reader.IsDBNull(14) ? null : reader.GetString(14);
            var embeddedNeighbours = Extract2GGsmNeighbourRssiValues(neighbourInfoText, reader.IsDBNull(7) ? null : reader.GetString(7));
            if (embeddedNeighbours.Count > 0)
            {
                neighbourCount = embeddedNeighbours.Count;
                strongestNeighbour = Math.Round(embeddedNeighbours.Max(), 2);
            }

            var totalInterference = strongestNeighbour;
            var ci = servingRssi.HasValue && strongestNeighbour.HasValue
                ? Math.Round(servingRssi.Value - strongestNeighbour.Value, 2)
                : (double?)null;
            if (ci.HasValue)
                ciValues.Add(ci.Value);

            rows.Add(new Dictionary<string, object?>
            {
                ["session_id"] = reader.IsDBNull(0) ? null : reader.GetValue(0),
                ["log_id"] = reader.IsDBNull(1) ? null : reader.GetValue(1),
                ["timestamp"] = reader.IsDBNull(2) ? null : reader.GetValue(2),
                ["latitude"] = reader.IsDBNull(3) ? null : reader.GetValue(3),
                ["longitude"] = reader.IsDBNull(4) ? null : reader.GetValue(4),
                ["provider"] = reader.IsDBNull(5) ? null : reader.GetString(5),
                ["network"] = reader.IsDBNull(6) ? null : reader.GetString(6),
                ["serving_cell_id"] = reader.IsDBNull(7) ? null : reader.GetString(7),
                ["serving_pci"] = reader.IsDBNull(8) ? null : reader.GetString(8),
                ["serving_rssi_dbm"] = servingRssi,
                ["neighbour_count"] = neighbourCount,
                ["strongest_neighbour_rssi_dbm"] = strongestNeighbour,
                ["total_interference_dbm"] = totalInterference,
                ["ci_db"] = ci,
                ["quality"] = Classify2GCiQuality(ci)
            });
        }

        var summary = new
        {
            average_ci_db = ciValues.Count > 0 ? Math.Round(ciValues.Average(), 2) : (double?)null,
            minimum_ci_db = ciValues.Count > 0 ? Math.Round(ciValues.Min(), 2) : (double?)null,
            maximum_ci_db = ciValues.Count > 0 ? Math.Round(ciValues.Max(), 2) : (double?)null,
            good = rows.Count(x => string.Equals(Convert.ToString(x["quality"], CultureInfo.InvariantCulture), "Good", StringComparison.OrdinalIgnoreCase)),
            fair = rows.Count(x => string.Equals(Convert.ToString(x["quality"], CultureInfo.InvariantCulture), "Fair", StringComparison.OrdinalIgnoreCase)),
            poor = rows.Count(x => string.Equals(Convert.ToString(x["quality"], CultureInfo.InvariantCulture), "Poor", StringComparison.OrdinalIgnoreCase)),
            bad = rows.Count(x => string.Equals(Convert.ToString(x["quality"], CultureInfo.InvariantCulture), "Bad", StringComparison.OrdinalIgnoreCase))
        };

        var response = new
        {
            status = 1,
            success = true,
            session_count = sessionIds.Count,
            count = rows.Count,
            summary,
            data = rows
        };
        await SetMapViewCacheAsync(cacheKey, response);
        return Json(response);
    }
    catch (Exception ex)
    {
        return Json(new { status = 0, success = false, message = "Server Error", details = SafeException.Get(ex) });
    }
}

private static string Classify2GCiQuality(double? ciDb)
{
    if (!ciDb.HasValue)
        return "Unknown";
    if (ciDb.Value >= 18)
        return "Good";
    if (ciDb.Value >= 12)
        return "Fair";
    if (ciDb.Value >= 9)
        return "Poor";
    return "Bad";
}

private static List<double> Extract2GGsmNeighbourRssiValues(string? neighbourInfoText, string? servingCellId)
{
    var values = new List<double>();
    if (string.IsNullOrWhiteSpace(neighbourInfoText))
        return values;

    var serving = (servingCellId ?? "").Trim();
    var blocks = Regex.Matches(
        neighbourInfoText,
        @"CellInfoGsm:\{.*?(?=,\s*CellInfo[A-Za-z]+:\{|]$)",
        RegexOptions.IgnoreCase | RegexOptions.Singleline);

    foreach (Match blockMatch in blocks)
    {
        var block = blockMatch.Value;
        if (!Regex.IsMatch(block, @"mRegistered\s*=\s*NO", RegexOptions.IgnoreCase))
            continue;

        var cid = Regex.Match(block, @"\bmCid\s*=\s*(?<cid>[-\w*]+)", RegexOptions.IgnoreCase);
        if (cid.Success && !string.IsNullOrWhiteSpace(serving) && cid.Groups["cid"].Value.Trim() == serving)
            continue;

        var rssi = Regex.Match(block, @"\brssi\s*=\s*(?<rssi>-?\d+(?:\.\d+)?)", RegexOptions.IgnoreCase);
        if (!rssi.Success || !double.TryParse(rssi.Groups["rssi"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            continue;

        if (parsed >= 0 && parsed <= 63)
            parsed -= 110;

        if (parsed > -130 && parsed < -20)
            values.Add(parsed);
    }

    return values;
}

[HttpGet, Route("GetPciDistribution")]
public Task<JsonResult> GetPciDistribution([FromQuery] MapFilter1 filters)
    => GetPciDistributionCore(filters);

[HttpPost, Route("GetPciDistribution")]
public Task<JsonResult> GetPciDistributionPost([FromBody] MapFilter1 filters)
    => GetPciDistributionCore(filters);

private async Task<JsonResult> GetPciDistributionCore(MapFilter1 filters)
{
    var sessionIds = filters?.GetSessionIds() ?? new List<long>();
    
    if (filters == null || sessionIds.Count == 0)
        return Json(new { message = "No valid session IDs provided" });

    try
    {
        var cacheKey = BuildMapViewCacheKey("pci-distribution", sessionIds);
        var cached = await TryGetMapViewCacheAsync<object>(cacheKey);
        if (cached != null)
            return Json(cached);

        string connString = db.Database.GetConnectionString() ?? throw new InvalidOperationException("Database connection is not configured.");

        // Task 1: Primary YES (Normalized by Total Primary Count)
        var taskPrimary = GetPciDistributionGlobal(
            connString, 
            "tbl_network_log", 
            sessionIds, 
            isPrimaryTable: true
        );

        // Task 2: Neighbor NO (Normalized by Total Neighbor Count)
        var taskNeighbor = GetPciDistributionGlobal(
            connString, 
            "tbl_network_log_neighbour", 
            sessionIds, 
            isPrimaryTable: false
        );

        await Task.WhenAll(taskPrimary, taskNeighbor);

        var response = new
        {
            success = true,
            primary_yes = taskPrimary.Result,
            primary_no = taskNeighbor.Result
        };
        await SetMapViewCacheAsync(cacheKey, response);
        return Json(response);
    }
    catch (Exception ex)
    {
        return Json(new { success = false, message = "Server Error", details = SafeException.Get(ex) });
    }
}

// ---------------------------------------------------------
// HELPER: GLOBAL PERCENTAGE CALCULATION (Matches Excel Pivot)
// ---------------------------------------------------------
private async Task<Dictionary<int, Dictionary<int, double>>> GetPciDistributionGlobal(
    string connString, 
    string tableName, 
    List<long> sessionIds, 
    bool isPrimaryTable)
{
    using var conn = new MySqlConnection(connString);
    await conn.OpenAsync();

    // 1. Build Parameters & WHERE Clause
    var p = new Dictionary<string, object>();
    var clauses = new List<string>();
    var idParams = new List<string>();

    for (int i = 0; i < sessionIds.Count; i++)
    {
        string pname = $"@sid{i}";
        idParams.Add(pname);
        p.Add(pname, sessionIds[i]);
    }
    
    if (idParams.Any()) 
        clauses.Add($"session_id IN ({string.Join(",", idParams)})");
    else 
        return new Dictionary<int, Dictionary<int, double>>();

    if (isPrimaryTable)
    {
        clauses.Add("primary_cell_info_1 LIKE '%mRegistered=YES%'");
    }

    string whereClause = string.Join(" AND ", clauses);

    // 2. Aggregate Query (Raw Counts)
    string sql = $@"
        SELECT pci, num_cells, COUNT(*) as cell_count
        FROM {tableName}
        WHERE {whereClause}
        GROUP BY pci, num_cells";

    var rawData = new List<(int pci, int num_cells, int count)>();

    using var cmd = new MySqlCommand(sql, conn);
    foreach (var param in p) cmd.Parameters.AddWithValue(param.Key, param.Value);

    using var rd = await cmd.ExecuteReaderAsync();
    while (await rd.ReadAsync())
    {
        if (!rd.IsDBNull(0) && !rd.IsDBNull(1))
        {
            int pci = rd.GetInt32(0);
            int numCells = Convert.ToInt32(rd.GetValue(1)); 
            int count = rd.GetInt32(2);
            rawData.Add((pci, numCells, count));
        }
    }

    // 3. Ã°Å¸Â§Â® CALCULATE GLOBAL PERCENTAGE (The "Excel" Logic)
    var result = new Dictionary<int, Dictionary<int, double>>();

    // Step A: Calculate Grand Total (Total rows in this session filter)
    double grandTotal = rawData.Sum(x => x.count);

    if (grandTotal == 0) return result;

    var groupedByPci = rawData.GroupBy(x => x.pci);

    foreach (var group in groupedByPci)
    {
        int pci = group.Key;
        var pciDistribution = new Dictionary<int, double>();

        // Pre-fill keys 1-16 with 0.0
        for(int i=1; i<=16; i++) pciDistribution[i] = 0.0;

        foreach (var row in group)
        {
            // Step B: Divide by GRAND TOTAL (Not PCI Total)
            // This ensures the percentages represent the density across the entire drive test.
            if (row.num_cells <= 0)
            {
                continue;
            }

            // Defensive guard: source data can occasionally contain outlier values
            // beyond the usual 1..16 range; avoid KeyNotFound exceptions.
            if (!pciDistribution.ContainsKey(row.num_cells))
            {
                pciDistribution[row.num_cells] = 0.0;
            }

            pciDistribution[row.num_cells] = Math.Round(row.count / grandTotal, 4);
        }
        
        result[pci] = pciDistribution;
    }

    return result;
}




[HttpGet, Route("GetLtePredictionStats")]
public async Task<IActionResult> GetLtePredictionStats([FromQuery] long projectId, [FromQuery] string metric)
{
    if (projectId <= 0)
        return BadRequest(new { Status = 0, Message = "A valid projectId is required." });

    if (string.IsNullOrWhiteSpace(metric))
        return BadRequest(new { Status = 0, Message = "A metric (RSRP, RSRQ, SINR) is required." });

    metric = metric.Trim().ToUpperInvariant();

    try
    {
        var cacheKey = BuildMapViewCacheKey("lte-prediction-stats", projectId, metric);
        var cached = await TryGetMapViewCacheAsync<object>(cacheKey);
        if (cached != null)
            return Ok(cached);

        List<double> valuesList;

        // FIX: Using db.Set<T>() explicitly resolves the CS0411 and CS1061 compiler errors
        var baseQuery = db.Set<tbl_lte_prediction_results>()
                          .AsNoTracking()
                          .Where(x => x.ProjectId == projectId);

        if (metric == "RSRP")
        {
            valuesList = await baseQuery
                .Where(x => x.PredRsrp.HasValue)
                .Select(x => x.PredRsrp!.Value)
                .ToListAsync();
        }
        else if (metric == "RSRQ")
        {
            valuesList = await baseQuery
                .Where(x => x.PredRsrq.HasValue)
                .Select(x => x.PredRsrq!.Value)
                .ToListAsync();
        }
        else if (metric == "SINR" || metric == "SNR")
        {
            valuesList = await baseQuery
                .Where(x => x.PredSinr.HasValue)
                .Select(x => x.PredSinr!.Value)
                .ToListAsync();
        }
        else
        {
            return BadRequest(new { Status = 0, Message = "Invalid metric. Please pass RSRP, RSRQ, or SINR." });
        }

        if (valuesList.Count == 0)
        {
            var empty = new { Status = 0, Message = $"No {metric} prediction data found for this project." };
            await SetMapViewCacheAsync(cacheKey, empty);
            return Ok(empty);
        }

        var response = new
        {
            Status = 1,
            ProjectId = projectId,
            Metric = metric,
            Data = CalculateMetrics(valuesList)
        };
        await SetMapViewCacheAsync(cacheKey, response);
        return Ok(response);
    }
    catch (Exception ex)
    {
        return StatusCode(500, new { Status = 0, Message = "Error calculating stats: " + SafeException.Get(ex) });
    }
}

// Helper method to compute the statistics
private object? CalculateMetrics(List<double> values)
{
    if (values == null || values.Count == 0) return null;

    // Sort the array (required for Median)
    values.Sort();
    int count = values.Count;

    double mean = values.Average();
    
    // For RSRP, RSRQ, and SINR: Higher values indicate a better signal.
    double best = values.Max();   
    double worst = values.Min();

    // Median: Middle value of the sorted array
    double median = (count % 2 == 0)
        ? (values[(count / 2) - 1] + values[count / 2]) / 2.0
        : values[count / 2];

    // Mode: Most frequent value. 
    // We round to 1 decimal place before grouping so continuous RF data actually forms sensible clusters.
    double? mode = values
        .GroupBy(v => Math.Round(v, 1))
        .OrderByDescending(g => g.Count())
        .FirstOrDefault()?.Key;

    return new
    {
        SampleCount = count,
        Average = Math.Round(mean, 2),
        Mean = Math.Round(mean, 2),        // Included as requested, though mathematically identical to Average
        Median = Math.Round(median, 2),
        Mode = mode,
        Best = Math.Round(best, 2),
        Worst = Math.Round(worst, 2)
    };
}

[HttpGet, Route("GetLtePredictionLocationStats")]
public async Task<IActionResult> GetLtePredictionLocationStats(
    [FromQuery] long projectId, 
    [FromQuery] string metric, 
    [FromQuery] string statType = "avg",
    [FromQuery] string? siteId = null) // 1. ADDED SITE ID PARAMETER HERE
{
    if (projectId <= 0)
        return BadRequest(new { Status = 0, Message = "A valid projectId is required." });

    if (string.IsNullOrWhiteSpace(metric))
        return BadRequest(new { Status = 0, Message = "A metric (RSRP, RSRQ, SINR) is required." });

    metric = metric.Trim().ToUpperInvariant();
    statType = statType.Trim().ToLowerInvariant(); 

    try
    {
        var cacheKey = BuildMapViewCacheKey("lte-prediction-location-stats", projectId, metric, statType, siteId ?? "all");
        var cached = await TryGetMapViewCacheAsync<object>(cacheKey);
        if (cached != null)
            return Ok(cached);

        var baseQuery = db.Set<tbl_lte_prediction_results>()
                          .AsNoTracking()
                          .Where(x => x.ProjectId == projectId);

        // 2. FILTER BY SITE ID IF PROVIDED
        if (!string.IsNullOrWhiteSpace(siteId))
        {
            baseQuery = baseQuery.Where(x => x.SiteId == siteId);
        }

        var rawData = new List<dynamic>();

        // 3. FETCH SITE ID FROM THE DATABASE
        if (metric == "RSRP")
        {
            rawData = await baseQuery.Where(x => x.PredRsrp.HasValue)
                .Select(x => new { Lat = Math.Round(x.Lat, 6), Lon = Math.Round(x.Lon, 6), SiteId = x.SiteId, Value = x.PredRsrp!.Value })
                .ToListAsync<dynamic>();
        }
        else if (metric == "RSRQ")
        {
            rawData = await baseQuery.Where(x => x.PredRsrq.HasValue)
                .Select(x => new { Lat = Math.Round(x.Lat, 6), Lon = Math.Round(x.Lon, 6), SiteId = x.SiteId, Value = x.PredRsrq!.Value })
                .ToListAsync<dynamic>();
        }
        else if (metric == "SINR" || metric == "SNR")
        {
            rawData = await baseQuery.Where(x => x.PredSinr.HasValue)
                .Select(x => new { Lat = Math.Round(x.Lat, 6), Lon = Math.Round(x.Lon, 6), SiteId = x.SiteId, Value = x.PredSinr!.Value })
                .ToListAsync<dynamic>();
        }
        else
        {
            return BadRequest(new { Status = 0, Message = "Invalid metric. Please pass RSRP, RSRQ, or SINR." });
        }

        if (rawData.Count == 0)
        {
            string msg = $"No {metric} prediction data found for this project";
            msg += string.IsNullOrWhiteSpace(siteId) ? "." : $" and site ID '{siteId}'.";
            var empty = new { Status = 0, Message = msg };
            await SetMapViewCacheAsync(cacheKey, empty);
            return Ok(empty);
        }

        // 4. GROUP BY LAT, LON, AND SITE ID
        var groupedData = rawData
            .GroupBy(x => new { x.Lat, x.Lon, x.SiteId })
            .Select(g => 
            {
                var values = g.Select(v => (double)v.Value).ToList();
                double requestedValue = CalculateSingleStat(values, statType);

                return new 
                {
                    lat = g.Key.Lat,
                    lon = g.Key.Lon,
                    siteId = g.Key.SiteId, // 5. RETURN SITE ID IN THE JSON DATA
                    sampleCount = values.Count,
                    value = requestedValue 
                };
            })
            .ToList();

        var response = new
        {
            Status = 1,
            ProjectId = projectId,
            SiteIdFiltered = siteId ?? "All", 
            Metric = metric,
            StatRequested = statType,
            TotalLocations = groupedData.Count,
            Data = groupedData
        };
        await SetMapViewCacheAsync(cacheKey, response);
        return Ok(response);
    }
    catch (Exception ex)
    {
        return StatusCode(500, new { Status = 0, Message = "Error calculating location stats: " + SafeException.Get(ex) });
    }
}

[HttpGet, Route("GetLtePredictionLocationStatsRefined")]
public async Task<IActionResult> GetLtePredictionLocationStatsRefined(
    [FromQuery] long projectId, 
    [FromQuery] string metric, 
    [FromQuery] string statType = "avg",
    [FromQuery] string? siteId = null)
{
    if (projectId <= 0)
        return BadRequest(new { Status = 0, Message = "A valid projectId is required." });

    if (string.IsNullOrWhiteSpace(metric))
        return BadRequest(new { Status = 0, Message = "A metric (TOP2, TOP3, MEASURED) is required." });

    metric = metric.Trim().ToUpperInvariant();
    statType = statType.Trim().ToLowerInvariant(); 

    try
    {
        var cacheKey = BuildMapViewCacheKey("lte-prediction-location-stats-refined", projectId, metric, statType, siteId ?? "all");
        var cached = await TryGetMapViewCacheAsync<object>(cacheKey);
        if (cached != null)
            return Ok(cached);

        var baseQuery = db.Set<tbl_lte_prediction_results_refined>()
                          .AsNoTracking()
                          .Where(x => x.project_id == projectId);

        if (!string.IsNullOrWhiteSpace(siteId))
        {
            baseQuery = baseQuery.Where(x => x.site_id == siteId);
        }

        var rawData = new List<dynamic>();

        if (metric == "TOP2" || metric == "PRED_RSRP_TOP2_AVG")
        {
            rawData = await baseQuery.Where(x => x.pred_rsrp_top2_avg.HasValue)
                .Select(x => new { Lat = Math.Round(x.lat, 6), Lon = Math.Round(x.lon, 6), SiteId = x.site_id, Value = x.pred_rsrp_top2_avg!.Value })
                .ToListAsync<dynamic>();
        }
        else if (metric == "TOP3" || metric == "PRED_RSRP_TOP3_AVG")
        {
            rawData = await baseQuery.Where(x => x.pred_rsrp_top3_avg.HasValue)
                .Select(x => new { Lat = Math.Round(x.lat, 6), Lon = Math.Round(x.lon, 6), SiteId = x.site_id, Value = x.pred_rsrp_top3_avg!.Value })
                .ToListAsync<dynamic>();
        }
        else if (metric == "MEASURED" || metric == "MEASURED_DT_RSRP")
        {
            rawData = await baseQuery.Where(x => x.measured_dt_rsrp.HasValue)
                .Select(x => new { Lat = Math.Round(x.lat, 6), Lon = Math.Round(x.lon, 6), SiteId = x.site_id, Value = x.measured_dt_rsrp!.Value })
                .ToListAsync<dynamic>();
        }
        else
        {
            return BadRequest(new { Status = 0, Message = "Invalid metric. Please pass TOP2, TOP3, or MEASURED." });
        }

        if (rawData.Count == 0)
        {
            string msg = $"No {metric} prediction data found for this project";
            msg += string.IsNullOrWhiteSpace(siteId) ? "." : $" and site ID '{siteId}'.";
            var empty = new { Status = 0, Message = msg };
            await SetMapViewCacheAsync(cacheKey, empty);
            return Ok(empty);
        }

        var groupedData = rawData
            .GroupBy(x => new { x.Lat, x.Lon, x.SiteId })
            .Select(g => 
            {
                var values = g.Select(v => (double)v.Value).ToList();
                double requestedValue = CalculateSingleStat(values, statType);

                return new 
                {
                    lat = g.Key.Lat,
                    lon = g.Key.Lon,
                    siteId = g.Key.SiteId,
                    sampleCount = values.Count,
                    value = requestedValue 
                };
            })
            .ToList();

        var response = new
        {
            Status = 1,
            ProjectId = projectId,
            SiteIdFiltered = siteId ?? "All", 
            Metric = metric,
            StatRequested = statType,
            TotalLocations = groupedData.Count,
            Data = groupedData
        };
        await SetMapViewCacheAsync(cacheKey, response);
        return Ok(response);
    }
    catch (Exception ex)
    {
        return StatusCode(500, new { Status = 0, Message = "Error calculating location stats: " + SafeException.Get(ex) });
    }
}

[HttpGet, Route("GetSitePredictionBase")]
public async Task<IActionResult> GetSitePredictionBase(
    [FromQuery(Name = "project_id")] int? projectId = null,
    [FromQuery(Name = "node_b_id")] string? nodeBId = null,
    [FromQuery(Name = "site_id")] string? siteId = null,
    [FromQuery(Name = "cell_id")] string? cellId = null,
    [FromQuery(Name = "sector")] string? sector = null,
    [FromQuery(Name = "sector_id")] string? sectorId = null,
    [FromQuery(Name = "band")] string? band = null,
    [FromQuery(Name = "polygon_ids")] string? polygonIdsCsv = null)
{
    var trimmedNodeBId = string.IsNullOrWhiteSpace(nodeBId) ? null : nodeBId.Trim();
    var trimmedSiteId = string.IsNullOrWhiteSpace(siteId) ? null : siteId.Trim();
    var trimmedCellId = string.IsNullOrWhiteSpace(cellId) ? null : cellId.Trim();
    var trimmedSector = string.IsNullOrWhiteSpace(sector) ? null : sector.Trim();
    var trimmedSectorId = string.IsNullOrWhiteSpace(sectorId) ? null : sectorId.Trim();
    var trimmedBand = string.IsNullOrWhiteSpace(band) ? null : band.Trim();
    var lookupSector = trimmedSectorId ?? trimmedSector;
    var polygonIds = projectId.HasValue ? ParsePolygonIds(polygonIdsCsv) : new List<int>();
    var polygonFilter = BuildPolygonFilterClause(polygonIds, "b.lat", "b.lon");
    var lookupSiteIds = new List<string>();
    var lookupNodeBIds = new List<string>();
    var lookupCellIds = new List<string>();
    var lookupNodeBCellIds = new List<string>();
    void AddLookupValue(List<string> values, string? value)
    {
        var text = (value ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(text)) return;
        if (!values.Any(existing => string.Equals(existing, text, StringComparison.OrdinalIgnoreCase)))
            values.Add(text);
    }
    string? GetPipeExpandedNodeBId(string? value)
    {
        var text = (value ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(text) || text.Contains('|', StringComparison.Ordinal)) return null;
        return $"{text}|{text}";
    }
    IEnumerable<string> GetSiteSelectorNodeBVariants(string? value)
    {
        var text = (value ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(text)) yield break;

        yield return text;

        if (text.StartsWith("s-", StringComparison.OrdinalIgnoreCase))
        {
            var withoutPrefix = text[2..].Trim();
            if (!string.IsNullOrWhiteSpace(withoutPrefix)) yield return withoutPrefix;
        }
        else if (text.All(char.IsDigit))
        {
            yield return $"s-{text}";
        }
    }
    void AddNodeBLookupValue(string? value)
    {
        foreach (var variant in GetSiteSelectorNodeBVariants(value))
        {
            AddLookupValue(lookupNodeBIds, variant);
            AddLookupValue(lookupNodeBIds, GetPipeExpandedNodeBId(variant));
        }
    }
    void AddNodeBCellLookupValues(string? nodeValue, params string?[] cellValues)
    {
        var normalizedNode = (nodeValue ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(normalizedNode)) return;

        foreach (var nodeVariant in GetSiteSelectorNodeBVariants(normalizedNode))
        {
            var expandedNode = GetPipeExpandedNodeBId(nodeVariant);
            foreach (var rawCellValue in cellValues)
            {
                var normalizedCell = (rawCellValue ?? string.Empty).Trim();
                if (string.IsNullOrWhiteSpace(normalizedCell)) continue;

                AddLookupValue(lookupNodeBCellIds, $"{nodeVariant}_{normalizedCell}");
                if (!string.IsNullOrWhiteSpace(expandedNode))
                    AddLookupValue(lookupNodeBCellIds, $"{expandedNode}_{normalizedCell}");
            }
        }
    }
    var combinedNodeBCellId =
        !string.IsNullOrWhiteSpace(trimmedNodeBId) && !string.IsNullOrWhiteSpace(trimmedCellId)
            ? $"{trimmedNodeBId}_{trimmedCellId}"
            : (string.IsNullOrWhiteSpace(trimmedNodeBId) &&
               !string.IsNullOrWhiteSpace(trimmedCellId) &&
               trimmedCellId.Contains("_", StringComparison.Ordinal)
                ? trimmedCellId
                : null);

    AddNodeBLookupValue(trimmedNodeBId);
    AddLookupValue(lookupSiteIds, trimmedSiteId);
    AddLookupValue(lookupCellIds, trimmedCellId);
    AddLookupValue(lookupNodeBCellIds, combinedNodeBCellId);
    AddNodeBCellLookupValues(trimmedNodeBId, trimmedCellId);

    if (!string.IsNullOrWhiteSpace(trimmedCellId) && trimmedCellId.Contains("_", StringComparison.Ordinal))
    {
        var parts = trimmedCellId.Split('_', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length >= 2)
        {
            var inferredNodeBId = parts[0];
            var localCellId = parts[^1];
            var cellWithoutNode = string.Join("_", parts.Skip(1));

            AddNodeBLookupValue(inferredNodeBId);
            AddLookupValue(lookupCellIds, localCellId);
            AddLookupValue(lookupCellIds, cellWithoutNode);
            AddNodeBCellLookupValues(inferredNodeBId, localCellId, cellWithoutNode, trimmedCellId);
        }
    }

    if (!string.IsNullOrWhiteSpace(trimmedNodeBId) && !string.IsNullOrWhiteSpace(trimmedCellId))
    {
        var localCellId = trimmedCellId.Contains("_", StringComparison.Ordinal)
            ? trimmedCellId.Split('_', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault()
            : trimmedCellId;
        AddLookupValue(lookupCellIds, localCellId);
        AddNodeBCellLookupValues(trimmedNodeBId, localCellId, trimmedCellId);
    }

    if (string.IsNullOrWhiteSpace(trimmedNodeBId) &&
        string.IsNullOrWhiteSpace(trimmedSiteId) &&
        string.IsNullOrWhiteSpace(trimmedCellId) &&
        string.IsNullOrWhiteSpace(lookupSector))
    {
        return BadRequest(new
        {
            Status = 0,
            Message = "At least one lookup key is required (node_b_id, site_id, cell_id, sector, or sector_id)."
        });
    }

    try
    {
        const string tableName = "lte_prediction_baseline_results";
        var conn = db.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open)
            await conn.OpenAsync();

        var baselineColumns = await GetTableColumnSetAsync(conn, tableName);
        string? baselineCombinedColumn = null;
        foreach (var candidate in new[] { "node_b_cell_id", "nodeb_id_cell_id" })
        {
            if (baselineColumns.Contains(candidate))
            {
                baselineCombinedColumn = candidate;
                break;
            }
        }
        string? sectorColumn = null;
        foreach (var candidate in new[] { "sector_id", "sector", "sec_id" })
        {
            if (baselineColumns.Contains(candidate))
            {
                sectorColumn = candidate;
                break;
            }
        }
        string? bandColumn = null;
        foreach (var candidate in new[] { "band", "frequency_band", "frequency" })
        {
            if (baselineColumns.Contains(candidate))
            {
                bandColumn = candidate;
                break;
            }
        }

        string Eq(string alias, string column, string paramName) =>
            $"CONVERT(COALESCE({alias}.`{column}`, '') USING utf8mb4) COLLATE utf8mb4_unicode_ci = CONVERT(@{paramName} USING utf8mb4) COLLATE utf8mb4_unicode_ci";
        string InLookup(string alias, string column, string paramPrefix, IReadOnlyList<string> values)
        {
            var names = values
                .Select((_, i) => $"@{paramPrefix}_{i}")
                .ToList();
            return $"CONVERT(COALESCE({alias}.`{column}`, '') USING utf8mb4) COLLATE utf8mb4_unicode_ci IN ({string.Join(", ", names.Select(name => $"CONVERT({name} USING utf8mb4) COLLATE utf8mb4_unicode_ci"))})";
        }

        var andClauses = new List<string>();
        if (projectId.HasValue && baselineColumns.Contains("project_id"))
            andClauses.Add("b.`project_id` = @project_id");

        var lookupClauses = new List<string>();
        var hasNodeLookup = !string.IsNullOrWhiteSpace(trimmedNodeBId);
        var hasSiteLookup = !string.IsNullOrWhiteSpace(trimmedSiteId);
        var hasCellLookup = !string.IsNullOrWhiteSpace(trimmedCellId);

        if (hasNodeLookup && hasCellLookup)
        {
            if (!string.IsNullOrWhiteSpace(baselineCombinedColumn) && lookupNodeBCellIds.Count > 0)
                lookupClauses.Add(InLookup("b", baselineCombinedColumn, "node_b_cell_id", lookupNodeBCellIds));

            if (baselineColumns.Contains("node_b_id") && baselineColumns.Contains("cell_id") && lookupNodeBIds.Count > 0 && lookupCellIds.Count > 0)
                lookupClauses.Add($"({InLookup("b", "node_b_id", "node_b_id", lookupNodeBIds)} AND {InLookup("b", "cell_id", "cell_id", lookupCellIds)})");
            else if (baselineColumns.Contains("site_id") && baselineColumns.Contains("cell_id") && lookupNodeBIds.Count > 0 && lookupCellIds.Count > 0)
                lookupClauses.Add($"({InLookup("b", "site_id", "node_b_id", lookupNodeBIds)} AND {InLookup("b", "cell_id", "cell_id", lookupCellIds)})");
        }
        else
        {
            if (hasNodeLookup)
            {
                if (baselineColumns.Contains("node_b_id") && lookupNodeBIds.Count > 0) lookupClauses.Add(InLookup("b", "node_b_id", "node_b_id", lookupNodeBIds));
                if (baselineColumns.Contains("site_id") && lookupNodeBIds.Count > 0) lookupClauses.Add(InLookup("b", "site_id", "node_b_id", lookupNodeBIds));
                if (!string.IsNullOrWhiteSpace(baselineCombinedColumn) && lookupNodeBIds.Count > 0) lookupClauses.Add(InLookup("b", baselineCombinedColumn, "node_b_id", lookupNodeBIds));
            }
            if (hasCellLookup)
            {
                if (baselineColumns.Contains("cell_id") && lookupCellIds.Count > 0) lookupClauses.Add(InLookup("b", "cell_id", "cell_id", lookupCellIds));
                if (!string.IsNullOrWhiteSpace(baselineCombinedColumn))
                {
                    var combinedLookupValues = lookupNodeBCellIds.Count > 0 ? lookupNodeBCellIds : lookupCellIds;
                    if (combinedLookupValues.Count > 0) lookupClauses.Add(InLookup("b", baselineCombinedColumn, "node_b_cell_id", combinedLookupValues));
                }
            }
        }

        // site_id is a distinct identifier from node_b_id and is looked up independently
        // (OR'd in) so a row with a NULL node_b_id can still be found via its real site_id.
        if (hasSiteLookup && baselineColumns.Contains("site_id") && lookupSiteIds.Count > 0)
        {
            if (hasCellLookup && baselineColumns.Contains("cell_id") && lookupCellIds.Count > 0)
                lookupClauses.Add($"({InLookup("b", "site_id", "site_id", lookupSiteIds)} AND {InLookup("b", "cell_id", "cell_id", lookupCellIds)})");
            else if (!hasCellLookup)
                lookupClauses.Add(InLookup("b", "site_id", "site_id", lookupSiteIds));
        }

        if (!string.IsNullOrWhiteSpace(lookupSector))
        {
            if (!string.IsNullOrWhiteSpace(sectorColumn))
            {
                if (hasNodeLookup || hasSiteLookup || hasCellLookup)
                    andClauses.Add(Eq("b", sectorColumn, "sector_lookup"));
                else
                    lookupClauses.Add(Eq("b", sectorColumn, "sector_lookup"));
            }
            else if (!hasNodeLookup && !hasSiteLookup && !hasCellLookup)
            {
                if (baselineColumns.Contains("cell_id")) lookupClauses.Add(Eq("b", "cell_id", "sector_lookup"));
            }
        }

        if (!string.IsNullOrWhiteSpace(trimmedBand) && !string.IsNullOrWhiteSpace(bandColumn))
        {
            // Co-located cells at the same site/sector (e.g. 900 vs 1800 MHz) share the same
            // node_b_id/cell_id/sector lookup values, so band must be ANDed in whenever the
            // caller knows which band was actually clicked to avoid returning a sibling cell's row.
            andClauses.Add(Eq("b", bandColumn, "band_lookup"));
        }

        if (lookupClauses.Count == 0)
        {
            var empty = new { Status = 1, Table = tableName, Count = 0, Data = Array.Empty<object>() };
            return Ok(empty);
        }

        var whereParts = new List<string>();
        if (andClauses.Count > 0) whereParts.AddRange(andClauses);
        whereParts.Add($"({string.Join(" OR ", lookupClauses)})");

        var selectSector = !string.IsNullOrWhiteSpace(sectorColumn)
            ? $"b.`{sectorColumn}` AS sector_lookup"
            : "NULL AS sector_lookup";
        var selectBand = !string.IsNullOrWhiteSpace(bandColumn)
            ? $"b.`{bandColumn}` AS band"
            : "NULL AS band";

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $@"
SELECT
    b.id,
    b.project_id,
    b.job_id,
    b.site_id,
    b.lat,
    b.lon,
    b.pred_rsrp,
    b.pred_rsrq,
    b.pred_sinr,
    b.node_b_id,
    b.cell_id,
    b.operator AS operator_name,
    b.created_at,
    {(string.IsNullOrWhiteSpace(baselineCombinedColumn) ? "NULL" : $"b.`{baselineCombinedColumn}`")} AS node_b_cell_id,
    {selectSector},
    {selectBand}
FROM {tableName} b
WHERE {string.Join(" AND ", whereParts)}
{polygonFilter}
ORDER BY b.id DESC;";

        if (projectId.HasValue) Add(cmd, "@project_id", projectId.Value);
        if (polygonIds.Count > 0) Add(cmd, "@pid", projectId!.Value);
        AddPolygonIdsParameters(cmd, polygonIds);
        for (var i = 0; i < lookupNodeBIds.Count; i++) Add(cmd, $"@node_b_id_{i}", lookupNodeBIds[i]);
        for (var i = 0; i < lookupSiteIds.Count; i++) Add(cmd, $"@site_id_{i}", lookupSiteIds[i]);
        for (var i = 0; i < lookupCellIds.Count; i++) Add(cmd, $"@cell_id_{i}", lookupCellIds[i]);
        for (var i = 0; i < lookupNodeBCellIds.Count; i++) Add(cmd, $"@node_b_cell_id_{i}", lookupNodeBCellIds[i]);
        if (!string.IsNullOrWhiteSpace(lookupSector)) Add(cmd, "@sector_lookup", lookupSector);
        if (!string.IsNullOrWhiteSpace(trimmedBand) && !string.IsNullOrWhiteSpace(bandColumn)) Add(cmd, "@band_lookup", trimmedBand);

        var items = new List<Dictionary<string, object?>>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < reader.FieldCount; i++)
                row[reader.GetName(i)] = await reader.IsDBNullAsync(i) ? null : reader.GetValue(i);
            items.Add(row);
        }

        var response = new
        {
            Status = 1,
            Table = tableName,
            ProjectIdFiltered = projectId,
            CellIdFiltered = trimmedCellId,
            NodeBIdFiltered = trimmedNodeBId,
            SiteIdFiltered = trimmedSiteId,
            NodeBCellIdFiltered = combinedNodeBCellId,
            NodeBIdLookupValues = lookupNodeBIds,
            SiteIdLookupValues = lookupSiteIds,
            CellIdLookupValues = lookupCellIds,
            NodeBCellIdLookupValues = lookupNodeBCellIds,
            SectorFiltered = lookupSector,
            BandFiltered = trimmedBand,
            Total = items.Count,
            Count = items.Count,
            Data = items
        };
        return Ok(response);
    }
    catch (Exception ex)
    {
        return StatusCode(500, new { Status = 0, Message = "Error fetching site prediction base data: " + SafeException.Get(ex) });
    }
}

[HttpGet, Route("GetSitePredictionOptimised")]
public async Task<IActionResult> GetSitePredictionOptimised(
    [FromQuery(Name = "project_id")] int? projectId = null,
    [FromQuery(Name = "node_b_id")] string? nodeBId = null,
    [FromQuery(Name = "site_id")] string? siteId = null,
    [FromQuery(Name = "cell_id")] string? cellId = null,
    [FromQuery(Name = "sector")] string? sector = null,
    [FromQuery(Name = "sector_id")] string? sectorId = null,
    [FromQuery(Name = "band")] string? band = null,
    [FromQuery(Name = "scenario")] int? scenario = null,
    [FromQuery(Name = "scenario_id")] int? scenarioId = null,
    [FromQuery(Name = "public_scenario_id")] int? publicScenarioId = null,
    [FromQuery(Name = "site_prediction_scenario_id")] int? sitePredictionScenarioId = null,
    [FromQuery(Name = "polygon_ids")] string? polygonIdsCsv = null)
{
    var trimmedNodeBId = string.IsNullOrWhiteSpace(nodeBId) ? null : nodeBId.Trim();
    var trimmedSiteId = string.IsNullOrWhiteSpace(siteId) ? null : siteId.Trim();
    var trimmedCellId = string.IsNullOrWhiteSpace(cellId) ? null : cellId.Trim();
    var trimmedSector = string.IsNullOrWhiteSpace(sector) ? null : sector.Trim();
    var trimmedSectorId = string.IsNullOrWhiteSpace(sectorId) ? null : sectorId.Trim();
    var trimmedBand = string.IsNullOrWhiteSpace(band) ? null : band.Trim();
    var lookupSector = trimmedSectorId ?? trimmedSector;
    var requestedScenario = scenario ?? scenarioId ?? publicScenarioId ?? sitePredictionScenarioId;
    var selectedScenario = requestedScenario.HasValue && requestedScenario.Value > 0
        ? requestedScenario.Value
        : (int?)null;
    var polygonIds = projectId.HasValue ? ParsePolygonIds(polygonIdsCsv) : new List<int>();
    var optimizedPolygonFilter = BuildPolygonFilterClause(polygonIds, "o.lat", "o.lon");
    var baselinePolygonFilter = BuildPolygonFilterClause(polygonIds, "b.lat", "b.lon");
    var lookupSiteIds = new List<string>();
    var lookupNodeBIds = new List<string>();
    var lookupCellIds = new List<string>();
    var lookupNodeBCellIds = new List<string>();
    void AddLookupValue(List<string> values, string? value)
    {
        var text = (value ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(text)) return;
        if (!values.Any(existing => string.Equals(existing, text, StringComparison.OrdinalIgnoreCase)))
            values.Add(text);
    }
    string? GetPipeExpandedNodeBId(string? value)
    {
        var text = (value ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(text) || text.Contains('|', StringComparison.Ordinal)) return null;
        return $"{text}|{text}";
    }
    IEnumerable<string> GetSiteSelectorNodeBVariants(string? value)
    {
        var text = (value ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(text)) yield break;

        yield return text;

        if (text.StartsWith("s-", StringComparison.OrdinalIgnoreCase))
        {
            var withoutPrefix = text[2..].Trim();
            if (!string.IsNullOrWhiteSpace(withoutPrefix)) yield return withoutPrefix;
        }
        else if (text.All(char.IsDigit))
        {
            yield return $"s-{text}";
        }
    }
    void AddNodeBLookupValue(string? value)
    {
        foreach (var variant in GetSiteSelectorNodeBVariants(value))
        {
            AddLookupValue(lookupNodeBIds, variant);
            AddLookupValue(lookupNodeBIds, GetPipeExpandedNodeBId(variant));
        }
    }
    void AddNodeBCellLookupValues(string? nodeValue, params string?[] cellValues)
    {
        var normalizedNode = (nodeValue ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(normalizedNode)) return;

        foreach (var nodeVariant in GetSiteSelectorNodeBVariants(normalizedNode))
        {
            var expandedNode = GetPipeExpandedNodeBId(nodeVariant);
            foreach (var rawCellValue in cellValues)
            {
                var normalizedCell = (rawCellValue ?? string.Empty).Trim();
                if (string.IsNullOrWhiteSpace(normalizedCell)) continue;

                AddLookupValue(lookupNodeBCellIds, $"{nodeVariant}_{normalizedCell}");
                if (!string.IsNullOrWhiteSpace(expandedNode))
                    AddLookupValue(lookupNodeBCellIds, $"{expandedNode}_{normalizedCell}");
            }
        }
    }
    var combinedNodeBCellId =
        !string.IsNullOrWhiteSpace(trimmedNodeBId) && !string.IsNullOrWhiteSpace(trimmedCellId)
            ? $"{trimmedNodeBId}_{trimmedCellId}"
            : (string.IsNullOrWhiteSpace(trimmedNodeBId) &&
               !string.IsNullOrWhiteSpace(trimmedCellId) &&
               trimmedCellId.Contains("_", StringComparison.Ordinal)
                ? trimmedCellId
                : null);

    AddNodeBLookupValue(trimmedNodeBId);
    AddLookupValue(lookupSiteIds, trimmedSiteId);
    AddLookupValue(lookupCellIds, trimmedCellId);
    AddLookupValue(lookupNodeBCellIds, combinedNodeBCellId);
    AddNodeBCellLookupValues(trimmedNodeBId, trimmedCellId);

    if (!string.IsNullOrWhiteSpace(trimmedCellId) && trimmedCellId.Contains("_", StringComparison.Ordinal))
    {
        var parts = trimmedCellId.Split('_', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length >= 2)
        {
            var inferredNodeBId = parts[0];
            var localCellId = parts[^1];
            var cellWithoutNode = string.Join("_", parts.Skip(1));

            AddNodeBLookupValue(inferredNodeBId);
            AddLookupValue(lookupCellIds, localCellId);
            AddLookupValue(lookupCellIds, cellWithoutNode);
            AddNodeBCellLookupValues(inferredNodeBId, localCellId, cellWithoutNode, trimmedCellId);
        }
    }

    if (!string.IsNullOrWhiteSpace(trimmedNodeBId) && !string.IsNullOrWhiteSpace(trimmedCellId))
    {
        var localCellId = trimmedCellId.Contains("_", StringComparison.Ordinal)
            ? trimmedCellId.Split('_', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault()
            : trimmedCellId;
        AddLookupValue(lookupCellIds, localCellId);
        AddNodeBCellLookupValues(trimmedNodeBId, localCellId, trimmedCellId);
    }

    if (string.IsNullOrWhiteSpace(trimmedNodeBId) &&
        string.IsNullOrWhiteSpace(trimmedSiteId) &&
        string.IsNullOrWhiteSpace(trimmedCellId) &&
        string.IsNullOrWhiteSpace(lookupSector))
    {
        return BadRequest(new
        {
            Status = 0,
            Message = "At least one lookup key is required (node_b_id, site_id, cell_id, sector, or sector_id)."
        });
    }

    try
    {
        var conn = db.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open)
            await conn.OpenAsync();

        var optimizedColumns = await GetTableColumnSetAsync(conn, "lte_prediction_optimised_results");
        var baselineColumns = await GetTableColumnSetAsync(conn, "lte_prediction_baseline_results");
        var optimizedSiteColumns = selectedScenario.HasValue
            ? await GetTableColumnSetAsync(conn, "site_prediction_optimized")
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? optimizedCombinedColumn = null;
        foreach (var candidate in new[] { "node_b_cell_id", "nodeb_id_cell_id" })
        {
            if (optimizedColumns.Contains(candidate))
            {
                optimizedCombinedColumn = candidate;
                break;
            }
        }
        string? baselineCombinedColumn = null;
        foreach (var candidate in new[] { "node_b_cell_id", "nodeb_id_cell_id" })
        {
            if (baselineColumns.Contains(candidate))
            {
                baselineCombinedColumn = candidate;
                break;
            }
        }

        string? optimizedSectorColumn = null;
        foreach (var candidate in new[] { "sector_id", "sector", "sec_id" })
        {
            if (optimizedColumns.Contains(candidate))
            {
                optimizedSectorColumn = candidate;
                break;
            }
        }

        string? baselineSectorColumn = null;
        foreach (var candidate in new[] { "sector_id", "sector", "sec_id" })
        {
            if (baselineColumns.Contains(candidate))
            {
                baselineSectorColumn = candidate;
                break;
            }
        }

        string? optimizedBandColumn = null;
        foreach (var candidate in new[] { "band", "frequency_band", "frequency" })
        {
            if (optimizedColumns.Contains(candidate))
            {
                optimizedBandColumn = candidate;
                break;
            }
        }

        string? baselineBandColumn = null;
        foreach (var candidate in new[] { "band", "frequency_band", "frequency" })
        {
            if (baselineColumns.Contains(candidate))
            {
                baselineBandColumn = candidate;
                break;
            }
        }

        string Eq(string alias, string column, string paramName) =>
            $"CONVERT(COALESCE({alias}.`{column}`, '') USING utf8mb4) COLLATE utf8mb4_unicode_ci = CONVERT(@{paramName} USING utf8mb4) COLLATE utf8mb4_unicode_ci";

        string InLookup(string alias, string column, string paramPrefix, IReadOnlyList<string> values)
        {
            var names = values
                .Select((_, i) => $"@{paramPrefix}_{i}")
                .ToList();
            return $"CONVERT(COALESCE({alias}.`{column}`, '') USING utf8mb4) COLLATE utf8mb4_unicode_ci IN ({string.Join(", ", names.Select(name => $"CONVERT({name} USING utf8mb4) COLLATE utf8mb4_unicode_ci"))})";
        }

        string BuildWhereClause(string alias, HashSet<string> columns, string? sectorColumn, string? bandColumn)
        {
            var andClauses = new List<string>();
            if (projectId.HasValue && columns.Contains("project_id"))
                andClauses.Add($"{alias}.`project_id` = @project_id");

            var lookupClauses = new List<string>();
            var hasNodeLookup = !string.IsNullOrWhiteSpace(trimmedNodeBId);
            var hasSiteLookup = !string.IsNullOrWhiteSpace(trimmedSiteId);
            var hasCellLookup = !string.IsNullOrWhiteSpace(trimmedCellId);

            if (hasNodeLookup && hasCellLookup)
            {
                if (lookupNodeBCellIds.Count > 0)
                {
                    if (columns.Contains("node_b_cell_id")) lookupClauses.Add(InLookup(alias, "node_b_cell_id", "node_b_cell_id", lookupNodeBCellIds));
                    if (columns.Contains("nodeb_id_cell_id")) lookupClauses.Add(InLookup(alias, "nodeb_id_cell_id", "node_b_cell_id", lookupNodeBCellIds));
                }

                if (columns.Contains("node_b_id") && columns.Contains("cell_id"))
                    lookupClauses.Add($"({InLookup(alias, "node_b_id", "node_b_id", lookupNodeBIds)} AND {InLookup(alias, "cell_id", "cell_id", lookupCellIds)})");
                else if (columns.Contains("site_id") && columns.Contains("cell_id"))
                    lookupClauses.Add($"({InLookup(alias, "site_id", "node_b_id", lookupNodeBIds)} AND {InLookup(alias, "cell_id", "cell_id", lookupCellIds)})");
            }
            else
            {
                if (hasNodeLookup)
                {
                    if (columns.Contains("node_b_id")) lookupClauses.Add(InLookup(alias, "node_b_id", "node_b_id", lookupNodeBIds));
                    if (columns.Contains("site_id")) lookupClauses.Add(InLookup(alias, "site_id", "node_b_id", lookupNodeBIds));
                    if (columns.Contains("node_b_cell_id")) lookupClauses.Add(InLookup(alias, "node_b_cell_id", "node_b_id", lookupNodeBIds));
                    if (columns.Contains("nodeb_id_cell_id")) lookupClauses.Add(InLookup(alias, "nodeb_id_cell_id", "node_b_id", lookupNodeBIds));
                }
                if (hasCellLookup)
                {
                    if (columns.Contains("cell_id")) lookupClauses.Add(InLookup(alias, "cell_id", "cell_id", lookupCellIds));
                    if (columns.Contains("node_b_cell_id")) lookupClauses.Add(InLookup(alias, "node_b_cell_id", "node_b_cell_id", lookupNodeBCellIds.Count > 0 ? lookupNodeBCellIds : lookupCellIds));
                    if (columns.Contains("nodeb_id_cell_id")) lookupClauses.Add(InLookup(alias, "nodeb_id_cell_id", "node_b_cell_id", lookupNodeBCellIds.Count > 0 ? lookupNodeBCellIds : lookupCellIds));
                }
            }

            // site_id is a distinct identifier from node_b_id and is looked up independently
            // (OR'd in) so a row with a NULL node_b_id can still be found via its real site_id.
            if (hasSiteLookup && columns.Contains("site_id") && lookupSiteIds.Count > 0)
            {
                if (hasCellLookup && columns.Contains("cell_id") && lookupCellIds.Count > 0)
                    lookupClauses.Add($"({InLookup(alias, "site_id", "site_id", lookupSiteIds)} AND {InLookup(alias, "cell_id", "cell_id", lookupCellIds)})");
                else if (!hasCellLookup)
                    lookupClauses.Add(InLookup(alias, "site_id", "site_id", lookupSiteIds));
            }

            if (!string.IsNullOrWhiteSpace(lookupSector))
            {
                if (!string.IsNullOrWhiteSpace(sectorColumn))
                {
                    if (hasNodeLookup || hasSiteLookup || hasCellLookup)
                        andClauses.Add(Eq(alias, sectorColumn, "sector_lookup"));
                    else
                        lookupClauses.Add(Eq(alias, sectorColumn, "sector_lookup"));
                }
                else if (!hasNodeLookup && !hasSiteLookup && !hasCellLookup)
                {
                    if (columns.Contains("cell_id")) lookupClauses.Add(Eq(alias, "cell_id", "sector_lookup"));
                }
            }

            if (!string.IsNullOrWhiteSpace(trimmedBand) && !string.IsNullOrWhiteSpace(bandColumn))
            {
                // Co-located cells at the same site/sector (e.g. 900 vs 1800 MHz) share the same
                // node_b_id/cell_id/sector lookup values, so band must be ANDed in whenever the
                // caller knows which band was actually clicked to avoid returning a sibling cell's row.
                andClauses.Add(Eq(alias, bandColumn, "band_lookup"));
            }

            if (lookupClauses.Count == 0)
                return "1=0";

            var whereParts = new List<string>();
            if (andClauses.Count > 0) whereParts.AddRange(andClauses);
            whereParts.Add($"({string.Join(" OR ", lookupClauses)})");
            return string.Join(" AND ", whereParts);
        }

        var optimizedWhere = BuildWhereClause("o", optimizedColumns, optimizedSectorColumn, optimizedBandColumn);
        if (selectedScenario.HasValue)
        {
            string? scenarioClause = null;
            if (optimizedColumns.Contains("public_scenario_id") && optimizedColumns.Contains("scenario_id"))
            {
                // The UI uses the public scenario number, while older callers and
                // job-status responses can send lte_optimization_scenarios.id.
                // Both columns identify the same optimized result set.
                scenarioClause = "(o.`public_scenario_id` = @scenario_id OR o.`scenario_id` = @scenario_id)";
            }
            else if (optimizedColumns.Contains("public_scenario_id"))
            {
                scenarioClause = "o.`public_scenario_id` = @scenario_id";
            }
            else if (optimizedColumns.Contains("scenario_id"))
            {
                scenarioClause = "o.`scenario_id` = @scenario_id";
            }

            if (!string.IsNullOrWhiteSpace(scenarioClause))
            {
                optimizedWhere = $"({optimizedWhere}) AND {scenarioClause}";
            }
        }
        var baselineWhere = BuildWhereClause("b", baselineColumns, baselineSectorColumn, baselineBandColumn);

        // A scenario can contain a newly added site which has no baseline rows.
        // The old whole-request fallback below would return unrelated baseline
        // rows whenever the optimized lookup missed that site's identity. Track
        // scenario membership separately so a new-site request cannot silently
        // display baseline data as if it were optimized data.
        var scenarioSiteWhere = "1=0";
        var scenarioSiteLookupValues = new List<string>();
        if (selectedScenario.HasValue && optimizedSiteColumns.Count > 0)
        {
            var scenarioSiteAnd = new List<string>();
            if (projectId.HasValue && optimizedSiteColumns.Contains("tbl_project_id"))
                scenarioSiteAnd.Add("s.`tbl_project_id` = @project_id");
            if (optimizedSiteColumns.Contains("scenario"))
                scenarioSiteAnd.Add("s.`scenario` = @scenario_id");

            var scenarioSiteLookups = new List<string>();
            scenarioSiteLookupValues = lookupSiteIds
                .Concat(lookupNodeBIds)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var hasScenarioSiteLookup = scenarioSiteLookupValues.Count > 0 && optimizedSiteColumns.Contains("site");
            var hasScenarioCellLookup = lookupCellIds.Count > 0 && optimizedSiteColumns.Contains("cell_id");

            if (hasScenarioSiteLookup && hasScenarioCellLookup)
            {
                scenarioSiteLookups.Add($"({InLookup("s", "site", "scenario_site_id", scenarioSiteLookupValues)} AND {InLookup("s", "cell_id", "cell_id", lookupCellIds)})");
            }
            else
            {
                if (hasScenarioSiteLookup)
                    scenarioSiteLookups.Add(InLookup("s", "site", "scenario_site_id", scenarioSiteLookupValues));
                if (hasScenarioCellLookup)
                    scenarioSiteLookups.Add(InLookup("s", "cell_id", "cell_id", lookupCellIds));
            }

            // Site+cell is the stable membership key for a newly added site.
            // Do not add sector/band as extra AND conditions here: their display
            // aliases can differ from the scenario table even when the site is
            // valid, which would re-enable the incorrect baseline fallback.
            if (scenarioSiteLookups.Count == 0 &&
                !string.IsNullOrWhiteSpace(lookupSector) &&
                optimizedSiteColumns.Contains("sector"))
                scenarioSiteLookups.Add(Eq("s", "sector", "sector_lookup"));
            if (scenarioSiteLookups.Count == 0 &&
                !string.IsNullOrWhiteSpace(trimmedBand) &&
                optimizedSiteColumns.Contains("band"))
                scenarioSiteLookups.Add(Eq("s", "band", "band_lookup"));

            if (scenarioSiteLookups.Count > 0 && scenarioSiteAnd.Count > 0)
            {
                scenarioSiteAnd.Add($"({string.Join(" OR ", scenarioSiteLookups)})");
                scenarioSiteWhere = string.Join(" AND ", scenarioSiteAnd);
            }
        }

        var optimizedSectorSelect = !string.IsNullOrWhiteSpace(optimizedSectorColumn)
            ? $"o.`{optimizedSectorColumn}` AS sector_lookup"
            : "NULL AS sector_lookup";
        var baselineSectorSelect = !string.IsNullOrWhiteSpace(baselineSectorColumn)
            ? $"b.`{baselineSectorColumn}` AS sector_lookup"
            : "NULL AS sector_lookup";
        var optimizedBandSelect = !string.IsNullOrWhiteSpace(optimizedBandColumn)
            ? $"o.`{optimizedBandColumn}` AS band"
            : "NULL AS band";
        var baselineBandSelect = !string.IsNullOrWhiteSpace(baselineBandColumn)
            ? $"b.`{baselineBandColumn}` AS band"
            : "NULL AS band";

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $@"
WITH optimized_source AS (
    SELECT
        o.id, o.project_id, o.job_id, o.lat, o.lon,
        o.pred_rsrp, o.pred_rsrq, o.pred_sinr,
        o.node_b_id, o.cell_id, o.operator, o.created_at, o.site_id,
        {(string.IsNullOrWhiteSpace(optimizedCombinedColumn) ? "NULL" : $"o.`{optimizedCombinedColumn}`")} AS node_b_cell_id,
        {optimizedSectorSelect},
        {optimizedBandSelect}
    FROM lte_prediction_optimised_results o
    WHERE {optimizedWhere}
    {optimizedPolygonFilter}
),
scenario_site_rows AS (
    SELECT 1 AS present
    FROM site_prediction_optimized s
    WHERE {scenarioSiteWhere}
    LIMIT 1
),
optimized_rows AS (
    SELECT *
    FROM (
        SELECT
            os.*,
            ROW_NUMBER() OVER (
                PARTITION BY
                    COALESCE(os.node_b_cell_id, ''),
                    COALESCE(os.node_b_id, ''),
                    COALESCE(os.cell_id, ''),
                    COALESCE(os.site_id, ''),
                    COALESCE(os.band, ''),
                    os.lat,
                    os.lon
                ORDER BY os.id DESC
            ) AS rn
        FROM optimized_source os
    ) ranked
    WHERE ranked.rn = 1
),
baseline_rows AS (
    SELECT
        b.id, b.project_id, b.job_id, b.lat, b.lon,
        b.pred_rsrp, b.pred_rsrq, b.pred_sinr,
        b.node_b_id, b.cell_id, b.operator, b.created_at, b.site_id,
        {(string.IsNullOrWhiteSpace(baselineCombinedColumn) ? "NULL" : $"b.`{baselineCombinedColumn}`")} AS node_b_cell_id,
        {baselineSectorSelect},
        {baselineBandSelect}
    FROM lte_prediction_baseline_results b
    WHERE {baselineWhere}
    {baselinePolygonFilter}
)
SELECT
    o.id, o.project_id, o.job_id, o.lat, o.lon,
    o.pred_rsrp, o.pred_rsrq, o.pred_sinr,
    o.node_b_id, o.cell_id, o.operator, o.created_at,
    o.site_id, o.node_b_cell_id, o.sector_lookup, o.band,
    'lte_prediction_optimised_results' AS source_table
FROM optimized_rows o

UNION ALL

SELECT
    b.id, b.project_id, b.job_id, b.lat, b.lon,
    b.pred_rsrp, b.pred_rsrq, b.pred_sinr,
    b.node_b_id, b.cell_id, b.operator, b.created_at,
    b.site_id, b.node_b_cell_id, b.sector_lookup, b.band,
    'lte_prediction_baseline_results' AS source_table
FROM baseline_rows b
WHERE NOT EXISTS (SELECT 1 FROM optimized_rows)
  AND NOT EXISTS (SELECT 1 FROM scenario_site_rows);";

        if (projectId.HasValue) Add(cmd, "@project_id", projectId.Value);
        if (polygonIds.Count > 0) Add(cmd, "@pid", projectId!.Value);
        AddPolygonIdsParameters(cmd, polygonIds);
        for (var i = 0; i < lookupNodeBIds.Count; i++) Add(cmd, $"@node_b_id_{i}", lookupNodeBIds[i]);
        for (var i = 0; i < lookupSiteIds.Count; i++) Add(cmd, $"@site_id_{i}", lookupSiteIds[i]);
        for (var i = 0; i < lookupCellIds.Count; i++) Add(cmd, $"@cell_id_{i}", lookupCellIds[i]);
        for (var i = 0; i < lookupNodeBCellIds.Count; i++) Add(cmd, $"@node_b_cell_id_{i}", lookupNodeBCellIds[i]);
        if (!string.IsNullOrWhiteSpace(lookupSector)) Add(cmd, "@sector_lookup", lookupSector);
        if (!string.IsNullOrWhiteSpace(trimmedBand) &&
            (!string.IsNullOrWhiteSpace(optimizedBandColumn) ||
             !string.IsNullOrWhiteSpace(baselineBandColumn) ||
             optimizedSiteColumns.Contains("band")))
            Add(cmd, "@band_lookup", trimmedBand);
        for (var i = 0; i < scenarioSiteLookupValues.Count; i++)
            Add(cmd, $"@scenario_site_id_{i}", scenarioSiteLookupValues[i]);
        if (selectedScenario.HasValue) Add(cmd, "@scenario_id", selectedScenario.Value);

        var rows = new List<Dictionary<string, object?>>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < reader.FieldCount; i++)
                row[reader.GetName(i)] = await reader.IsDBNullAsync(i) ? null : reader.GetValue(i);

            rows.Add(row);
        }

        var response = new
        {
            Status = 1,
            ProjectIdFiltered = projectId,
            NodeBIdFiltered = trimmedNodeBId,
            SiteIdFiltered = trimmedSiteId,
            CellIdFiltered = trimmedCellId,
            NodeBCellIdFiltered = combinedNodeBCellId,
            NodeBIdLookupValues = lookupNodeBIds,
            SiteIdLookupValues = lookupSiteIds,
            CellIdLookupValues = lookupCellIds,
            NodeBCellIdLookupValues = lookupNodeBCellIds,
            SectorFiltered = lookupSector,
            BandFiltered = trimmedBand,
            ScenarioFiltered = selectedScenario,
            Count = rows.Count,
            Data = rows
        };
        return Ok(response);
    }
    catch (Exception ex)
    {
        return StatusCode(500, new { Status = 0, Message = "Error fetching site prediction optimised data: " + SafeException.Get(ex) });
    }
}

// Keep this helper method right below the API!
private double CalculateSingleStat(List<double> values, string statType)
{
    values.Sort();
    int count = values.Count;

    switch (statType)
    {
        case "median":
            double median = (count % 2 == 0)
                ? (values[(count / 2) - 1] + values[count / 2]) / 2.0
                : values[count / 2];
            return Math.Round(median, 2);

        case "mode":
            double? mode = values
                .GroupBy(v => Math.Round(v, 1))
                .OrderByDescending(g => g.Count())
                .FirstOrDefault()?.Key;
            return mode ?? Math.Round(values.Average(), 2);

        case "best":
            return Math.Round(values.Max(), 2);

        case "worst":
            return Math.Round(values.Min(), 2);

        case "avg":
        case "mean":
        default:
            return Math.Round(values.Average(), 2);
    }
}
// Yeh helper function ab sirf wahi calculate karega jo user ne maanga hai

// Is class ko apne controller ke last mein add kar lijiye (helper method ka return type define karne ke liye)
public class LocationStats
{
    public int SampleCount { get; set; }
    public double Average { get; set; }
    public double Mean { get; set; }
    public double Median { get; set; }
    public double? Mode { get; set; }
    public double Best { get; set; }
    public double Worst { get; set; }
}






        // =========================================================
        // ==================== local helpers ======================
        // =========================================================

        private static void Add(DbCommand cmd, string name, object? value)
        {
            var p = cmd.CreateParameter();
            p.ParameterName = name;
            p.Value = value ?? DBNull.Value;
            cmd.Parameters.Add(p);
        }

        private static int? ToInt(string s)
        {
            return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)
                ? v
                : null;
        }

        private static string? NormalizeSitePredictionBand(string? rawBand, string? technology)
        {
            var value = rawBand?.Trim();
            if (string.IsNullOrWhiteSpace(value)) return null;

            var match = Regex.Match(value, @"^(?<prefix>[bBnN])?\s*[-_ ]*\s*(?<number>\d{1,3})$", RegexOptions.CultureInvariant);
            if (!match.Success) return value;

            var number = match.Groups["number"].Value;
            var prefix = match.Groups["prefix"].Value;
            var tech = technology?.Trim().ToUpperInvariant() ?? string.Empty;
            if (tech.Contains("5G", StringComparison.Ordinal) || tech.Contains("NR", StringComparison.Ordinal))
                return $"n{number}";
            if (tech.Contains("4G", StringComparison.Ordinal) || tech.Contains("LTE", StringComparison.Ordinal))
                return $"B{number}";
            if (prefix.Equals("n", StringComparison.OrdinalIgnoreCase)) return $"n{number}";
            if (prefix.Equals("b", StringComparison.OrdinalIgnoreCase)) return $"B{number}";
            return value;
        }

        private static object ToDbValue<T>(T? value) where T : struct
        {
            return value.HasValue ? value.Value : DBNull.Value;
        }

        private static object ToDbText(string? value)
        {
            return string.IsNullOrWhiteSpace(value) ? DBNull.Value : value.Trim();
        }

        private static async Task InsertSitePredictionRowsInBatchesAsync(DbConnection conn, DataTable table)
        {
            const int batchSize = 500;
            var columnNames = table.Columns.Cast<DataColumn>().Select(c => c.ColumnName).ToList();
            var escapedColumns = string.Join(", ", columnNames.Select(c => $"`{c}`"));

            await using var tx = await conn.BeginTransactionAsync();
            try
            {
                for (var start = 0; start < table.Rows.Count; start += batchSize)
                {
                    var count = Math.Min(batchSize, table.Rows.Count - start);
                    await using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;

                    var values = new List<string>(count);
                    for (var rowOffset = 0; rowOffset < count; rowOffset++)
                    {
                        var row = table.Rows[start + rowOffset];
                        var parameterNames = new List<string>(columnNames.Count);

                        for (var colIndex = 0; colIndex < columnNames.Count; colIndex++)
                        {
                            var parameterName = $"@p_{rowOffset}_{colIndex}";
                            parameterNames.Add(parameterName);

                            var parameter = cmd.CreateParameter();
                            parameter.ParameterName = parameterName;
                            parameter.Value = row[colIndex] == DBNull.Value ? DBNull.Value : row[colIndex];
                            cmd.Parameters.Add(parameter);
                        }

                        values.Add($"({string.Join(", ", parameterNames)})");
                    }

                    cmd.CommandText = $@"
                        INSERT INTO site_prediction ({escapedColumns})
                        VALUES {string.Join(", ", values)};";
                    await cmd.ExecuteNonQueryAsync();
                }

                await tx.CommitAsync();
            }
            catch
            {
                await tx.RollbackAsync();
                throw;
            }
        }

        private static double? ToDouble(string s)
        {
            return double.TryParse(
                s,
                NumberStyles.Float | NumberStyles.AllowThousands,
                CultureInfo.InvariantCulture,
                out var v
            )
                ? v
                : null;
        }

        private static string[] SplitCsv(string input, int expect)
        {
            var list = new List<string>(expect);
            var sb = new StringBuilder();
            bool inQ = false;

            for (int i = 0; i < input.Length; i++)
            {
                var ch = input[i];
                if (ch == '"')
                {
                    if (inQ && i + 1 < input.Length && input[i + 1] == '"')
                    {
                        sb.Append('"');
                        i++;
                    }
                    else
                    {
                        inQ = !inQ;
                    }
                }
                else if (ch == ',' && !inQ)
                {
                    list.Add(sb.ToString());
                    sb.Clear();
                }
                else
                {
                    sb.Append(ch);
                }
            }


//nbdbsjcjd

//hello
            list.Add(sb.ToString());
            return list.ToArray();
        }
    }
}























