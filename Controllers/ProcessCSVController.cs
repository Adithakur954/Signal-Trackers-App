using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using SignalTracker.Helper;
using SignalTracker.Models;
using SignalTracker.Services;
using SignalTracker.Security;

using CsvHelper;
using CsvHelper.Configuration;
using CsvHelper.Configuration.Attributes;

using MySqlConnector;

using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

using Newtonsoft.Json;

namespace SignalTracker.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    [Authorize]
    public class ProcessCSVController : Controller
    {
        private const long MaxZipEntryBytes = 200L * 1024 * 1024;
        private const long MaxZipTotalExtractedBytes = 500L * 1024 * 1024;
        private static readonly HashSet<string> AllowedZipExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".csv",
            ".png",
            ".jpg",
            ".jpeg",
            ".gif",
            ".bmp",
            ".webp",
            ".json",
            ".geojson",
            ".txt"
        };

        // =====================================================================
        // CSV row models (for reading files) — not EF entities
        // =====================================================================
        private sealed class NetworkLogModel
        {
            [Name("Timestamp", "timestamp")]
            public string? Timestamp { get; set; }

            [Name("Latitude", "latitude", "lat")]
            public string? Latitude { get; set; }

            [Name("Longitude", "longitude", "lon")]
            public string? Longitude { get; set; }

            [Name("Altitude")]
            public string? Altitude { get; set; }

            [Name("Indoor/Outdoor", "Indoor / Outdoor", "indoor_outdoor")]
            public string? IndoorOutdoor { get; set; }

            [Name("Phone Heading (degrees)", "Phone Heading", "phone_heading")]
            public string? PhoneHeading { get; set; }

            [Name("Battery", "Battery Level")]
            public string? Battery { get; set; }

            [Name("Network", "Network Type")]
            public string? Network { get; set; }

            [Name("dls", "Download Speed (KB/s)")]
            public string? dls { get; set; }

            [Name("uls", "Upload Speed (KB/s)")]
            public string? uls { get; set; }

            [Name("total_rx_kb", "Total Rx (KB)")]
            public string? total_rx_kb { get; set; }

            [Name("total_tx_kb", "Total Tx (KB)")]
            public string? total_tx_kb { get; set; }

            [Name("HotSpot", "HotSpot ", "Hot Spot", "hotspot")]
            public string? HotSpot { get; set; }

            [Name("Apps", "Running Apps")]
            public string? Apps { get; set; }

            [Name("App Name", "app_name")]
            public string? AppName { get; set; }

            [Name("MOS")]
            public string? MOS { get; set; }

            [Name("Jitter")]
            public string? Jitter { get; set; }

            [Name("Latency")]
            public string? Latency { get; set; }

            [Name("packet_loss", "Packet Loss")]
            public string? packet_loss { get; set; }

            [Name("call_state", "Call State")]
            public string? call_state { get; set; }

            [Name("Image Name", "image_name")]
            public string? ImageName { get; set; }

            [Name("unsent_data")]
            public string? UnsentData { get; set; }

            [Name("CI", "ci", "mci", "CI (5G - Nci 4G - Ci 3G - BasestationId 2G - Cid)", "CI  (5G - Nci 4G - Ci 3G - BasestationId 2G - Cid)")]
            public string? CI { get; set; }

            [Name("PCI", "NR-PCI / PCI / PSC")]
            public string? PCI { get; set; }

            [Name("TAC", "TAC (2G/3G - lac 4G/5G - tac)", "TAC  (2G/3G - lac 4G/5G - tac)")]
            public string? TAC { get; set; }

            [Name("RSRP", "ssRSRP / RSRP / RSCP")]
            public string? RSRP { get; set; }

            [Name("RSCP", "rscp", "Disp 3G RSCP (dBm)")]
            public string? RSCP { get; set; }

            [Name("RSRQ", "ssRSRQ / RSRQ / EcNo")]
            public string? RSRQ { get; set; }

            [Name("SINR", "NR-SINR / SINR / RxQual")]
            public string? SINR { get; set; }

            [Name("Disp 3G EcNo (dB)", "EcNo", "ecno")]
            public string? EcNo { get; set; }

            [Name("DL THPT", "dl_tpt")]
            public string? dl_tpt { get; set; }

            [Name("UL THPT", "ul_tpt")]
            public string? ul_tpt { get; set; }

            [Name("EARFCN", "EARFCN (5G - NARFCN 4G - ERAFCN 3G - UARFCN 2G - ARFCN)", "EARFCN (5G - NARFCN 4G - ERAFCN 3G - UARFCN 2G - BCCH)")]
            public string? EARFCN { get; set; }

            [Name("Direction", "direction", "dir", "call_direction")]
            public string? Direction { get; set; }

            [Name("Channel", "channel", "chan", "channel_name", "channel_number") ]
            public string? Channel { get; set; }

            [Name("VOLTE CALL", "volte_call")]
            public string? volte_call { get; set; }

            [Name("BAND", "Band", "band")]
            public string? BAND { get; set; }

            [Name("CQI")]
            public string? CQI { get; set; }

            [Name("BLER", "BLER (2G - bitErrorRate 3G - ber Others - BLER)", "BLER (2G - bitErrorRate 3G - ber  Others - BLER)")]
            public string? BLER { get; set; }

            [Name("Alpha Long", "m_alpha_long")]
            public string? m_alpha_long { get; set; }

            [Name("Alpha Short", "m_alpha_short")]
            public string? m_alpha_short { get; set; }

            [Name("No of Cells", "num_cells")]
            public string? num_cells { get; set; }

            [Name("CellInfo_1", "primary_cell_info_1")]
            public string? primary_cell_info_1 { get; set; }

            [Name("CellInfo_2", "primary_cell_info_2")]
            public string? primary_cell_info_2 { get; set; }

            [Name("CellInfo_3", "primary_cell_info_3")]
            public string? primary_cell_info_3 { get; set; }

            [Name("CellInfo_4")]
            public string? CellInfo_4 { get; set; }

            [Name("CellInfo_5")]
            public string? CellInfo_5 { get; set; }

            [Name("CellInfo_6")]
            public string? CellInfo_6 { get; set; }

            [Name("CellInfo_7")]
            public string? CellInfo_7 { get; set; }

            [Name("CellInfo_8")]
            public string? CellInfo_8 { get; set; }

            [Name("CellInfo_9")]
            public string? CellInfo_9 { get; set; }

            [Name("Throughput Details")]
            public string? ThroughputDetails { get; set; }

            [Name("NodeB Id", "NodeB Id/ Site Id", "nodeb_id")]
            public string? NodeBId { get; set; }

            [Name("Cell Id", "cell_id")]
            public string? CellId { get; set; }

            [Name("Primary", "primary")]
            public string? Primary { get; set; }

            [Name("Network Id", "NetworkId", "network_id")]
            public string? NetworkId { get; set; }

            [Name("MCC", "m_mcc")]
            public string? MCC { get; set; }

            [Name("MNC", "m_mnc")]
            public string? MNC { get; set; }

            [Name("RSSI", "RSSI (2G-RxLEV)", "rssi")]
            public string? RSSI { get; set; }

            [Name("TA", "ta")]
            public string? TA { get; set; }

            [Name("GPS Fix Type", "gps_fix_type")]
            public string? GPSFixType { get; set; }

            [Name("GPS HDOP", "gps_hdop")]
            public string? GPSHDOP { get; set; }

            [Name("GPS VDOP", "gps_vdop")]
            public string? GPSVDOP { get; set; }

            [Name("Phone Antenna Gain", "phone_antenna_gain")]
            public string? PhoneAntennaGain { get; set; }

            [Name("csiRsrp", "csi_rsrp")]
            public string? csiRsrp { get; set; }

            [Name("csiRsrq", "csi_rsrq")]
            public string? csiRsrq { get; set; }

            [Name("csiSinr", "csi_sinr")]
            public string? csiSinr { get; set; }

            [Name("Level")]
            public string? Level { get; set; }

            [Name("Speed", "Speed (km/h)", "speed")]
            public string? Speed { get; set; }

            [Name("bw", "BW")]
            public string? BW { get; set; }

            [Name("tbl_sub_session_ps_id")]
            public string? TblSubSessionPsId { get; set; }

            [Name("tbl_sub_session_cs_id")]
            public string? TblSubSessionCsId { get; set; }

            [Name("Sub Session Id", "sub_session_id")]
            public string? SubSessionId { get; set; }

            [Name("Sub Session Details", "sub_session_details")]
            public string? SubSessionDetails { get; set; }

            [Name("CS")]
            public string? CS { get; set; }

            [Name("PS")]
            public string? PS { get; set; }
        }

        private sealed class PredictionDtatModel
        {
            public string? latitude { get; set; }
            public string? longitude { get; set; }
            public string? RSRP { get; set; }
            public string? RSRQ { get; set; }
            public string? SINR { get; set; }
            public string? ServingCell { get; set; }
            public string? azimuth { get; set; }
            public string? tx_power { get; set; }
            public string? height { get; set; }
            public string? band { get; set; }
            public string? earfcn { get; set; }
            public string? reference_signal_power { get; set; }
            public string? PCI { get; set; }
            public string? Mtilt { get; set; }
            public string? Etilt { get; set; }
        }

        public class SitePredictionCsvModel
{
    // --------- Site prediction fields ----------
    public string? site { get; set; }
    public string? site_name { get; set; }
    public string? sector { get; set; }

    [Name("cell_id", "Cell Id", "cellId")]
    public string? cell_id { get; set; }

    public string? sec_id { get; set; }

    [Name("longitude", "Longitude", "lon", "lng")]
    public string? longitude { get; set; }

    [Name("latitude", "Latitude", "lat")]
    public string? latitude { get; set; }

    public string? tac { get; set; }
    public string? pci { get; set; }
    public string? azimuth { get; set; }
    public string? height { get; set; }
    public string? bw { get; set; }
    public string? m_tilt { get; set; }
    public string? e_tilt { get; set; }
    [Name("maximum_transmission_power_of_resource", "tx_power", "transmit power", "transmit_power")]
    public string? maximum_transmission_power_of_resource { get; set; }
    [Name("real_transmit_power_of_resource", "real transmit power", "real_transmit_power")]
    public string? real_transmit_power_of_resource { get; set; }
    [Name("reference_signal_power", "reference signal power", "rs_power")]
    public string? reference_signal_power { get; set; }
    public string? cellsize { get; set; }
    public string? frequency { get; set; }
    public string? band { get; set; }
    public string? uplink_center_frequency { get; set; }
    public string? downlink_frequency { get; set; }
    public string? earfcn { get; set; }

    // ---------- old network log (IP) columns ----------
    public string? Timestamp { get; set; }
    public string? SourceIP { get; set; }
    public string? DestinationIP { get; set; }
    public string? SourcePort { get; set; }
    public string? DestinationPort { get; set; }
    public string? Protocol { get; set; }
    public string? PacketSize { get; set; }
    public string? Flags { get; set; }
    public string? TimeToLive { get; set; }
    public string? Length { get; set; }
    public string? Info { get; set; }

    // ---------- new phone/network measurement CSV columns ----------
    // note: these are currently only validated, not stored yet
    public string? Latitude { get; set; }
    public string? Longitude { get; set; }
    public string? Battery { get; set; }
    public string? Network { get; set; }
    public string? dls { get; set; }
    public string? uls { get; set; }
    public string? total_rx_kb { get; set; }
    public string? total_tx_kb { get; set; }
    public string? HotSpot { get; set; }
    public string? Apps { get; set; }
    public string? MOS { get; set; }

    [Name("CI  (5G - Nci 4G - Ci 3G - BasestationId 2G - Cid)")]
    public string? CICombined { get; set; }

    [Name("EARFCN (5G - NARFCN 4G - ERAFCN 3G - UARFCN 2G - ARFCN)")]
    public string? EARFCNCombined { get; set; }

    [Name("BLER (2G - bitErrorRate 3G - ber  Others - BLER)")]
    public string? BLERCombined { get; set; }

    public string? CQI { get; set; }
    public string? Latency { get; set; }
    public string? Jitter { get; set; }

    [Name("DL THPT")]
    public string? DL_THPT { get; set; }

    public string? Level { get; set; }
    [Name("Alpha Long")]
    public string? AlphaLong { get; set; }
    [Name("Alpha Short")]
    public string? AlphaShort { get; set; }

    public string? MCC { get; set; }
    public string? MNC { get; set; }

    [Name("TAC  (2G/3G - lac 4G/5G - tac)")]
    public string? TACCombined { get; set; }

    [Name("PCI")]
    public string? PCINetwork { get; set; }

    public string? RSRP { get; set; }
    public string? RSRQ { get; set; }
    public string? SINR { get; set; }
    public string? csiRsrp { get; set; }
    public string? csiRsrq { get; set; }
    public string? csiSinr { get; set; }

    [Name("GPS Fix Type")]
    public string? GPSFixType { get; set; }

    [Name("GPS HDOP")]
    public string? GPSHDOP { get; set; }

    [Name("GPS VDOP")]
    public string? GPSVDOP { get; set; }

    [Name("NodeB Id")]
    public string? NodeBId { get; set; }

    [Name("Phone Antenna Gain")]
    public string? PhoneAntennaGain { get; set; }

    [Name("Cell Id")]
    public string? CellIdNetwork { get; set; }

    public string? Primary { get; set; }

    [Name("Throughput Details", "all_neighbor_cell_info", "all_neigbor_cell_info")]
    public string? ThroughputDetails { get; set; }

    [Name("No of Cells")]
    public string? NoOfCells { get; set; }

    public string? CellInfo_1 { get; set; }
    public string? CellInfo_2 { get; set; }

    // optional extras
    public string? cluster { get; set; }
    public string? Technology { get; set; }
}
        // =====================================================================
        // ctor + services
        // =====================================================================
        private readonly ApplicationDbContext db;
        private readonly CommonFunction cf;
        private readonly RedisService _redis;

        public ProcessCSVController(ApplicationDbContext context, CommonFunction _cf, RedisService redis)
        {
            db = context;
            cf = _cf;
            _redis = redis;
        }

        private void InvalidateNetworkLogCachesBestEffort()
        {
            if (_redis == null || !_redis.IsConnected)
                return;

            var patterns = new[]
            {
                "networklog:v2:*",
                "networklog:v3:*",
                "networklog:v14:*",
                "networklog:v15:*",
                "mapview:*",
                "daterangelog:*",
                "latlon:dist:*",
                "n78_simple_kpi:*",
                "n78_neighbours:*",
                "alllogs:*"
            };

            foreach (var pattern in patterns)
            {
                try
                {
                    _redis.DeleteByPatternAsync(pattern).GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    Console.WriteLine($" Redis invalidation error [{pattern}]: {SafeException.Get(ex)}");
                }
            }
        }

        // =====================================================================
        // Helpers — header normalization & validators
        // =====================================================================
        private static string NormalizeHeader(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return "";
            var t = s.Trim().Trim('\uFEFF').ToLowerInvariant();
            t = t.Replace("_", "").Replace(" ", "").Replace("-", "").Replace("/", "");
            t = t.Replace("(", "").Replace(")", "");
            return t;
        }

        private static IEnumerable<string> SynonymsFor(string canonical) =>
            canonical switch
            {
                "sitename" => new[] { "sitename", "site" },
                "secid" => new[] { "secid", "sectorid" },
                "bw" => new[] { "bw", "bandwidth" },
                "mtilt" => new[] { "mtilt", "mtiltdeg" },
                "etilt" => new[] { "etilt", "etiltdeg" },
                "maximumtransmissionpowerofresource" =>
                    new[] { "maximumtransmissionpowerofresource", "maximumtransmitpowerofresource", "maximumtxpowerofresource" },
                "realtransmitpowerofresource" =>
                    new[] { "realtransmitpowerofresource", "realtransmissionpowerofresource", "realtxpowerofresource" },
                "referencesignalpower" => new[] { "referencesignalpower", "refsignalpower" },
                "uplinkcenterfrequency" => new[] { "uplinkcenterfrequency", "ulcenterfrequency" },
                "downlinkfrequency" => new[] { "downlinkfrequency", "downlinkcenterfrequency", "dlcenterfrequency" },
                "ci" => new[] { "ci", "eci", "cid", "cellidentity", "cellidentifier", "cgi", "ecgi" },
                _ => Array.Empty<string>()
            };

        private static CsvConfiguration CreateLenientCsvConfiguration()
        {
            return new CsvConfiguration(CultureInfo.InvariantCulture)
            {
                PrepareHeaderForMatch = args => args.Header.Trim(),
                MissingFieldFound = null,
                HeaderValidated = null,
                BadDataFound = null,
                ReadingExceptionOccurred = _ => false
            };
        }

        [NonAction]
        private bool ValidateCsvHeadersFlexible(string filePath, string[] expectedHeaders, out string missingHeaders)
        {
            missingHeaders = "";
            var headerLine = System.IO.File.ReadLines(filePath).FirstOrDefault();
            if (headerLine == null)
            {
                missingHeaders = "No header row found";
                return false;
            }

            var actualSet = headerLine
                .Split(',')
                .Select(NormalizeHeader)
                .Where(h => !string.IsNullOrEmpty(h))
                .ToHashSet();

            var missing = new List<string>();

            foreach (var exp in expectedHeaders)
            {
                var canonical = NormalizeHeader(exp);
                bool found = actualSet.Contains(canonical);

                if (!found)
                {
                    foreach (var syn in SynonymsFor(canonical))
                    {
                        if (actualSet.Contains(syn)) { found = true; break; }
                    }
                }

                if (!found) missing.Add(exp);
            }

            if (missing.Count > 0)
            {
                missingHeaders = string.Join(", ", missing);
                return false;
            }

            return true;
        }

        [NonAction]
        public bool ValidateCsvHeadersStrict(string filePath, string[] expectedHeaders, out string missingHeaders)
        {
            bool isValidTemplate = false;
            missingHeaders = "";

            var firstLine = System.IO.File.ReadLines(filePath).FirstOrDefault();
            if (firstLine != null)
            {
                var actualHeaders = firstLine.Split(',').Select(h => h.Trim()).ToArray();
                var missing = expectedHeaders.Where(expected => !actualHeaders.Contains(expected, StringComparer.OrdinalIgnoreCase)).ToList();
                isValidTemplate = missing.Count == 0;
                if (!isValidTemplate)
                    missingHeaders = string.Join(", ", missing);
            }

            return isValidTemplate;
        }

        // =====================================================================
        // Public API
        // =====================================================================
        /// <summary>Upload a Site Prediction CSV (or ZIP of CSVs) and process it (fileType=15).</summary>
        [HttpPost("upload/site-prediction")]
        [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("Upload")]
[Consumes("multipart/form-data")]
public IActionResult UploadSitePrediction(
    IFormFile file,
    [FromForm] int projectId,
    [FromForm] int excelId = 0,
    [FromForm] string? remarks = "")
{
    if (file == null || file.Length == 0)
        return BadRequest(new { success = false, message = "File is required." });

    if (projectId <= 0 || !ResourceAccess.Projects(db.tbl_project, User).Any(project => project.id == projectId))
        return NotFound(new { success = false, message = "Project not found." });
    if (excelId > 0 && !ResourceAccess.IsSuperAdmin(User))
    {
        var userId = ResourceAccess.UserId(User);
        var companyId = ResourceAccess.CompanyId(User);
        var uploadAllowed = db.tbl_upload_history.Any(upload => upload.id == excelId
            && (upload.uploaded_by == userId || (companyId > 0
                && db.tbl_user.Any(owner => owner.id == upload.uploaded_by && owner.company_id == companyId))));
        if (!uploadAllowed) return NotFound(new { success = false, message = "Upload not found." });
    }
    var extension = Path.GetExtension(file.FileName);
    if (!string.Equals(extension, ".csv", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(extension, ".zip", StringComparison.OrdinalIgnoreCase))
        return BadRequest(new { success = false, message = "Only CSV or ZIP files are allowed." });

    string? savedPath = null;
    try
    {
        var incomingRoot = Path.Combine(Directory.GetCurrentDirectory(), "UploadedExcels", "Incoming");
        Directory.CreateDirectory(incomingRoot);

        savedPath = Path.Combine(incomingRoot, $"{Guid.NewGuid()}{extension}");
        using (var fs = new FileStream(savedPath, FileMode.Create))
            file.CopyTo(fs);

        var headerError = SiteCsvSchema.ValidateUpload(savedPath, IsValidZip(savedPath));
        if (headerError != null)
        {
            // if header validation fails, we return a proper error
            return BadRequest(new
            {
                success = false,
                message = headerError
            });
        }

        // 🔹 ORIGINAL LOGIC – unchanged
        string errorMsg;
        bool ok = ProcessFile(
            fileType: 15,
            excelID: excelId,
            directorypath: savedPath,
            originalFileName: file.FileName,
            polygonFilePath: null,
            projectId: projectId,
            Remarks: remarks ?? string.Empty,
            errorMsag: out errorMsg
        );

        if (!ok)
            return BadRequest(new { success = false, message = errorMsg });

        return Ok(new
        {
            success = true,
            message = "Site prediction processed successfully.",
            details = errorMsg
        });
    }
    catch (Exception)
    {
        return StatusCode(500, new { success = false, message = "An internal server error occurred." });
    }
    finally
    {
        // This endpoint processes synchronously; its private staging copy is never a retained upload.
        if (savedPath != null)
        {
            try { System.IO.File.Delete(savedPath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}

        /// <summary>
        /// Fetch paged site prediction rows.
        /// Returns: network (cluster/operator), earfcn, site, latitude, longitude, azimuth, height, band, technology (+ ids).
        /// </summary>
        [HttpGet("site-prediction")]
        public IActionResult GetSitePredictions([FromQuery] int projectId = 0, [FromQuery] int take = 50, [FromQuery] int skip = 0)
        {
            if (take <= 0) take = 50;
            if (skip < 0) skip = 0;

            take = Math.Min(take, 1000);
            var accessibleProjects = ResourceAccess.Projects(db.tbl_project, User).Select(project => project.id);
            var q = db.site_prediction.Where(row => accessibleProjects.Contains(row.tbl_project_id));
            if (projectId > 0) q = q.Where(r => r.tbl_project_id == projectId);

            var total = q.Count();

            var items = q.OrderBy(r => r.id)
                         .Skip(skip)
                         .Take(take)
                         .AsEnumerable()
                         .Select(r => new
                         {
                             r.id,
                             site = r.site ?? r.site_name,   // null-safe site value
                             r.sector,
                             r.cell_id,
                             sec_id = (int?)null,

                             network   = ResolveOperator(r), // operator name
                             r.earfcn,
                             latitude  = r.latitude,
                             longitude = r.longitude,
                             r.azimuth,
                             r.height,
                             r.band,
                             technology = r.technology
                         })
                         .ToList();

            return Ok(new { total, skip, take, count = items.Count(), items });
        }

        // =====================================================================
        // Internal pipeline
        // =====================================================================
        [NonAction]
        public bool Process(
            int ExcelId,
            string directoryPath,
            string originalFileName,
            string? polygonFilePath,
            int fileType,
            int projectId,
            string Remarks,
            out string errorMsag,
            int uploadedByUserId = 0)
        {
            return ProcessFile(
                fileType,
                ExcelId,
                directoryPath,
                originalFileName,
                polygonFilePath,
                projectId,
                Remarks,
                out errorMsag,
                uploadedByUserId);
        }

        [NonAction]
        public bool ProcessFile(
            int fileType,
            int excelID,
            string directorypath,
            string originalFileName,
            string? polygonFilePath,
            int projectId,
            string Remarks,
            out string errorMsag,
            int uploadedByUserId = 0)
        {
            bool IsValidSheet = true;
            List<string> errorList = new();
            List<string> allErrorList = new();
            List<string> uploadedSuccessSheetList = new();
            int rowInserted = 0;
            int rowUpdated = 0;
            errorMsag = "";

            string extractpath = string.Empty;

            try
            {
                if (System.IO.File.Exists(directorypath))
                {
                    // Validate every site CSV before extraction, schema updates or inserts.
                    // This also covers uploads coming through ExcelUploadController.
                    if (fileType == 15)
                    {
                        var headerError = SiteCsvSchema.ValidateUpload(directorypath, IsValidZip(directorypath));
                        if (headerError != null)
                        {
                            errorMsag = headerError;
                            return false;
                        }
                    }

                    extractpath = Path.Combine(Directory.GetCurrentDirectory(), "UploadedExcels", "Extract" + DateTime.Now.ToString("MMddyyyyHmmss"));

                    List<string> files = new();
                    List<string> polygonFiles = new();
                    List<string> imageList = new();
                    List<string> insightFiles = new();

                    var offlineRadioMetrics = fileType == 1 ? new NetworkLogOfflineRadioMetrics() : null;
                    SessionVideoLogImport.VideoImportData? videoSummary = null;
                    bool isZipFile = IsValidZip(directorypath);

                    if (isZipFile)
                    {
                        (files, imageList) = ExtractZipAndSeparateFiles(directorypath, extractpath);
                        if (fileType == 1)
                        {
                            using var videoArchive = ZipFile.OpenRead(directorypath);
                            var videoUserId = uploadedByUserId > 0 ? uploadedByUserId : cf.UserId;
                            var captureRegion = videoArchive.Entries.Any(entry => SessionVideoLogImport.IsVideoFile(entry.Name))
                                ? db.tbl_user.AsNoTracking().Where(user => user.id == videoUserId)
                                    .Select(user => user.country_code).FirstOrDefault()
                                : null;
                            videoSummary = SessionVideoLogImport.Read(videoArchive, captureRegion: captureRegion);
                        }
                        if (offlineRadioMetrics != null)
                            foreach (var payload in Directory.EnumerateFiles(extractpath, "*.ndjson", SearchOption.AllDirectories)
                                .Where(path => NetworkLogOfflineRadioMetrics.IsPayloadFile(Path.GetFileName(path))))
                            {
                                using var payloadReader = System.IO.File.OpenText(payload);
                                offlineRadioMetrics.Read(payloadReader);
                            }
                        insightFiles = Directory.GetFiles(extractpath, "*.*", SearchOption.AllDirectories)
                            .Where(file => Path.GetFileName(file).StartsWith("insights", StringComparison.OrdinalIgnoreCase)
                                && Path.GetExtension(file).Equals(".txt", StringComparison.OrdinalIgnoreCase))
                            .ToList();
                    }
                    else
                    {
                        files.Add(directorypath);
                    }

	                    int sessionId = 0;
	                    int resolvedCompanyId = 0;
	                    var strategy = db.Database.CreateExecutionStrategy();
	                    strategy.Execute(() =>
	                    {
                        // The execution strategy may re-invoke this delegate after a transient
                        // failure (e.g. MySQL "Lock wait timeout exceeded"), so reset every
                        // counter/list mutated below — otherwise a retried attempt would double
                        // up row counts and duplicate error/success messages from the failed try.
                        IsValidSheet = true;
                        allErrorList.Clear();
                        uploadedSuccessSheetList.Clear();
                        rowInserted = 0;
                        rowUpdated = 0;
                        var videoSaved = false;

                        if (fileType == 1)
                            EnsureNetworkLogExtraJsonColumns();

                        // outer transaction only for fileType=1 to keep session + logs atomic
                        using var outerTx = fileType == 1 ? db.Database.BeginTransaction() : null;

                        if (fileType == 1)
                        {
                            var resolvedUserId = uploadedByUserId > 0 ? uploadedByUserId : cf.UserId;
                            if (resolvedUserId <= 0)
                            {
                                allErrorList.Add("Unable to resolve logged-in user for session creation.");
                                IsValidSheet = false;
                            }
	                            else
	                            {
	                                resolvedCompanyId = db.tbl_user
	                                    .AsNoTracking()
	                                    .Where(u => u.id == resolvedUserId)
	                                    .Select(u => u.company_id ?? 0)
	                                    .FirstOrDefault();

	                                var session = new tbl_session
	                                {
	                                    user_id = resolvedUserId,
                                    type = "network",
                                    notes = string.IsNullOrEmpty(Remarks) ? "file upload" : Remarks,
                                    uploaded_on = DateTime.Now,
                                    // tbl_upload_id column is varchar, convert int to string
                                    tbl_upload_id = excelID > 0 ? excelID.ToString() : null
                                };
                                db.tbl_session.Add(session);
                                db.SaveChanges();
                                // session.id is nullable in the model
                                sessionId = session.id ?? 0;
                            }
                        }
                        else if (fileType == 2)
                        {
                            if (!string.IsNullOrEmpty(polygonFilePath))
                            {
                                bool isPolygonZipFile = IsValidZip(polygonFilePath);
                                if (isPolygonZipFile)
                                {
                                    polygonFiles = ExtractJsonFiles(polygonFilePath, extractpath);
                                }
                                else
                                {
                                    polygonFiles.Add(polygonFilePath);
                                }

                                foreach (string file in polygonFiles)
                                {
                                    if (!string.IsNullOrEmpty(file))
                                    {
                                        bool polygonOk = ProcessPredictionPloygonJson(file, excelID, projectId, ref rowInserted, ref rowUpdated, out errorList);
                                        if (!polygonOk) IsValidSheet = false;
                                        if (errorList.Count > 0) allErrorList.AddRange(errorList);
                                    }
                                }
                            }
                            else
                            {
                                allErrorList.Add("Polygon file path is required for fileType 2.");
                                IsValidSheet = false;
                            }
                        }

                        if (fileType == 1 && sessionId > 0 && insightFiles.Count > 0)
                        {
                            UploadInsightStore.StoreFiles(
                                db.Database.GetDbConnection(),
                                outerTx?.GetDbTransaction(),
                                excelID,
                                sessionId,
                                "NetworkLog",
                                insightFiles.Select(file => (file, Path.GetFileName(file))));
                        }

                        foreach (string file in files)
                        {
                            if (fileType == 1)
                            {
	                                if (sessionId <= 0)
	                                {
	                                    IsValidSheet = false;
	                                    allErrorList.Add("Session creation failed. Network logs were not processed.");
	                                    break;
	                                }

	                                // Accumulate (AND), don't overwrite: a zip can contain several CSVs,
	                                // and this decides the whole session's commit/rollback below. Plain
	                                // assignment here meant only the LAST file processed determined the
	                                // outcome — so a valid network-log CSV's already-inserted rows could
	                                // get silently rolled back just because a later, unrelated file in the
	                                // same zip failed (order-dependent data loss).
                                    var uploadCsvName = isZipFile
                                        ? Path.GetFileName(file)
                                        : Path.GetFileName(originalFileName);
                                    if (IsColorSettingsCsv(uploadCsvName) || SessionVideoLogImport.IsVideoFile(uploadCsvName))
                                    {
                                        continue;
                                    }

                                    if (WifiPlotCsv.IsFile(uploadCsvName) || (!isZipFile && WifiPlotCsv.HasHeader(file)))
                                    {
                                        try
                                        {
                                            using var wifiReader = new StreamReader(file, Encoding.UTF8, true);
                                            var wifiImport = WifiPlotImporter.ImportAsync(db.Database.GetDbConnection(),
                                                outerTx?.GetDbTransaction(), wifiReader, sessionId, resolvedCompanyId)
                                                .GetAwaiter().GetResult();
                                            rowInserted += wifiImport.Inserted;
                                            if (wifiImport.InvalidRows > 0)
                                                allErrorList.Add($"{uploadCsvName}: skipped {wifiImport.InvalidRows} rows with invalid timestamps.");
                                            UpdateSessionBoundsFromLogs(sessionId);
                                        }
                                        catch (Exception ex) when (!IsTransientDbException(ex))
                                        {
                                            IsValidSheet = false;
                                            allErrorList.Add($"{uploadCsvName}: {SafeException.GetInnermost(ex)}");
                                        }
                                        continue;
                                    }

	                                if (isZipFile && IsEventDiagnosticFile(uploadCsvName))
	                                {
	                                    bool eventOk = ProcessEventDiagnosticFile(sessionId, excelID, file, ref rowInserted, out errorList);
	                                    IsValidSheet = IsValidSheet && eventOk;
	                                    if (errorList.Count > 0)
	                                        allErrorList.AddRange(errorList);
	                                    continue;
	                                }

	                                if (isZipFile && IsL3DiagnosticFile(uploadCsvName))
	                                {
	                                    bool l3Ok = ProcessL3DiagnosticFile(sessionId, excelID, file, ref rowInserted, out errorList);
	                                    IsValidSheet = IsValidSheet && l3Ok;
	                                    if (errorList.Count > 0)
	                                        allErrorList.AddRange(errorList);
	                                    continue;
	                                }

	                                if (isZipFile && !uploadCsvName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
	                                {
	                                    continue;
	                                }

	                                if (isZipFile && IsNetworkLogCompanionCsv(uploadCsvName))
	                                {
	                                    continue;
	                                }

	                                bool worksheetOk = ProcessNetLogWorkSheet(sessionId, resolvedCompanyId, file, imageList, excelID, ref rowInserted, ref rowUpdated, out errorList, outerTx, offlineRadioMetrics);
	                                IsValidSheet = IsValidSheet && worksheetOk;
	                            }
                            else if (fileType == 2)
                                IsValidSheet = ProcessCtrPredictionSheet(file, excelID, projectId, ref rowInserted, ref rowUpdated, out errorList);
                            else if (fileType == 15)
                            {
                                bool siteOk = ProcessSitePredictionSheet(file, excelID, projectId, ref rowInserted, ref rowUpdated, out errorList, uploadedSuccessSheetList);
                                IsValidSheet = IsValidSheet && siteOk;
                            }

                            if (errorList.Count > 0)
                                allErrorList.AddRange(errorList);
                        }

                        if (fileType == 1 && sessionId > 0)
                        {
                            if (videoSummary != null)
                            {
                                videoSaved = SessionVideoLogImport.SaveAsync(db.Database.GetDbConnection(),
                                    outerTx?.GetDbTransaction(), sessionId,
                                    uploadedByUserId > 0 ? uploadedByUserId : cf.UserId, videoSummary.Summary)
                                    .GetAwaiter().GetResult();
                                if (!videoSaved)
                                    allErrorList.Add("Video testing summary could not be saved for this session.");
                                else
                                    SessionVideoLogImport.SaveNetworkSamplesAsync(db.Database.GetDbConnection(),
                                        outerTx?.GetDbTransaction(), sessionId,
                                        uploadedByUserId > 0 ? uploadedByUserId : cf.UserId, videoSummary)
                                        .GetAwaiter().GetResult();
                            }
                            var l3Rows = CountSessionUploadRows("tbl_l3_log", sessionId, excelID);
                            var eventRows = CountSessionUploadRows("tbl_event_log", sessionId, excelID);
                            if (l3Rows > 0 || eventRows > 0)
                            {
                                UpdateSessionDiagnosticFlags(sessionId, l3Rows > 0, eventRows > 0);
                                UpsertL3EventHistory(projectId, excelID, sessionId, originalFileName, l3Rows, eventRows, uploadedByUserId, Remarks);
                            }
                        }

                        if (outerTx != null)
                        {
                            if (fileType == 1)
                            {
                                // For large network-log uploads, keep the created session and
                                // commit valid rows even if another bundled file had validation
                                // errors. Otherwise one bad CSV in the ZIP rolls back all valid
                                // L3/Event/Network rows and the UI shows "Failed" with no data.
                                var hasPersistedRows = sessionId > 0 && (videoSaved || HasSessionUploadRows(sessionId, excelID));
                                if (sessionId > 0 && hasPersistedRows)
                                {
                                    outerTx.Commit();
                                    IsValidSheet = true;
                                }
                                else
                                {
                                    outerTx.Rollback();
                                    IsValidSheet = false;
                                    if (!allErrorList.Any(e => e.Contains("No valid network-log rows", StringComparison.OrdinalIgnoreCase)))
                                        allErrorList.Add("No valid network-log rows were inserted. Please upload the NetworkLog CSV/export ZIP, or check that the file has Timestamp and Latitude/Longitude columns.");
                                }
                            }
                            else
                            {
                                if (IsValidSheet && allErrorList.Count == 0)
                                    outerTx.Commit();
                                else
                                    outerTx.Rollback();
                            }
                        }
                    });


                    if (fileType == 1 && IsValidSheet)
                    {
                        DriveSessionListCache.InvalidateAsync(_redis).GetAwaiter().GetResult();
                        InvalidateNetworkLogCachesBestEffort();
                    }

                    if (IsValidSheet && imageList.Count > 0)
                    {
                        var imgpath = Path.Combine(Directory.GetCurrentDirectory(), "UploadedExcels", "Images_" + sessionId);
                        if (!Directory.Exists(imgpath))
                            Directory.CreateDirectory(imgpath);
                        foreach (var imagePath in imageList)
                        {
                            string fn = Path.GetFileName(imagePath);
                            string destPath = Path.Combine(imgpath, fn);

                            if (System.IO.File.Exists(destPath))
                                System.IO.File.Delete(destPath);

                            System.IO.File.Move(imagePath, destPath);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                IsValidSheet = false;
                errorMsag = "Exception " + GetProcessingExceptionMessage(ex);
            }

            try
            {
                if (!string.IsNullOrEmpty(extractpath) && Directory.Exists(extractpath))
                {
                    Directory.Delete(extractpath, recursive: true);
                }
            }
            catch { }

            if (allErrorList.Count > 0)
            {
                errorMsag = "Errorneous Sheets:" + Environment.NewLine + string.Join(Environment.NewLine, allErrorList);

                if (uploadedSuccessSheetList.Count > 0)
                {
                    errorMsag += Environment.NewLine + "Uploaded Sheets: " + Environment.NewLine + string.Join(Environment.NewLine, uploadedSuccessSheetList);
                }
            }
            else if (fileType == 15 && uploadedSuccessSheetList.Count > 0)
            {
                errorMsag += Environment.NewLine + "Uploaded Sheets: " + Environment.NewLine + string.Join(Environment.NewLine, uploadedSuccessSheetList);
            }

            return IsValidSheet;
        }

        // =====================================================================
        // Zip / JSON helpers
        // =====================================================================
        [NonAction]
        public bool IsValidJson(string filePath)
        {
            try
            {
                string jsonContent = System.IO.File.ReadAllText(filePath);
                using (JsonDocument.Parse(jsonContent))
                    return true;
            }
            catch { return false; }
        }

        [NonAction]
        public bool IsValidZip(string filePath)
        {
            if (!System.IO.File.Exists(filePath))
            {
                return false;
            }

            try
            {
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (fs.Length < 4)
                {
                    return false;
                }

                Span<byte> header = stackalloc byte[4];
                if (fs.Read(header) != header.Length)
                {
                    return false;
                }

                if (!header.SequenceEqual(new byte[] { 0x50, 0x4B, 0x03, 0x04 }) &&
                    !header.SequenceEqual(new byte[] { 0x50, 0x4B, 0x05, 0x06 }) &&
                    !header.SequenceEqual(new byte[] { 0x50, 0x4B, 0x07, 0x08 }))
                {
                    return false;
                }

                fs.Position = 0;
                using var archive = new ZipArchive(fs, ZipArchiveMode.Read, true);
                return archive.Entries.Any(entry => !string.IsNullOrEmpty(entry.Name));
            }
            catch
            {
                return false;
            }
        }

        private static string GetNormalizedDestinationPath(string extractPath, string entryName)
        {
            var destinationPath = Path.GetFullPath(Path.Combine(extractPath, entryName));
            if (!destinationPath.StartsWith(extractPath, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Zip entry escapes the extraction directory.");
            }

            return destinationPath;
        }

        private static void ExtractZipToDirectorySecurely(ZipArchive archive, string extractPath)
        {
            if (!Directory.Exists(extractPath))
            {
                Directory.CreateDirectory(extractPath);
            }

            if (archive.Entries.Count > 1000)
            {
                throw new InvalidOperationException("Zip archive contains too many entries.");
            }

            long totalExtractedBytes = 0;
            foreach (var entry in archive.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name))
                {
                    continue;
                }

                if (entry.Length > MaxZipEntryBytes || entry.CompressedLength > MaxZipEntryBytes)
                {
                    throw new InvalidOperationException(
                        $"Zip entry '{entry.FullName}' exceeds the allowed file size. " +
                        $"Uncompressed={FormatBytes(entry.Length)}, Compressed={FormatBytes(entry.CompressedLength)}, " +
                        $"Limit={FormatBytes(MaxZipEntryBytes)}.");
                }

                if (totalExtractedBytes + entry.Length > MaxZipTotalExtractedBytes)
                {
                    throw new InvalidOperationException(
                        $"Zip archive exceeds the allowed extracted size. " +
                        $"Current={FormatBytes(totalExtractedBytes)}, Entry='{entry.FullName}', " +
                        $"EntrySize={FormatBytes(entry.Length)}, Limit={FormatBytes(MaxZipTotalExtractedBytes)}.");
                }

                var destinationPath = GetNormalizedDestinationPath(extractPath, entry.FullName);
                var extension = Path.GetExtension(destinationPath);
                if (!AllowedZipExtensions.Contains(extension) && !NetworkLogOfflineRadioMetrics.IsPayloadFile(entry.Name))
                {
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(destinationPath) ?? extractPath);

                using var entryStream = entry.Open();
                using var outputStream = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None);
                var copiedBytes = CopyZipEntryToFileWithLimit(
                    entryStream,
                    outputStream,
                    entry.FullName,
                    MaxZipEntryBytes,
                    MaxZipTotalExtractedBytes - totalExtractedBytes);
                totalExtractedBytes += copiedBytes;
            }
        }

        private static long CopyZipEntryToFileWithLimit(
            Stream entryStream,
            Stream outputStream,
            string entryName,
            long maxEntryBytes,
            long remainingTotalBytes)
        {
            var buffer = new byte[128 * 1024];
            long copied = 0;
            int read;

            while ((read = entryStream.Read(buffer, 0, buffer.Length)) > 0)
            {
                copied += read;
                if (copied > maxEntryBytes)
                {
                    throw new InvalidOperationException(
                        $"Zip entry '{entryName}' exceeds the allowed file size while extracting. " +
                        $"Copied={FormatBytes(copied)}, Limit={FormatBytes(maxEntryBytes)}.");
                }

                if (copied > remainingTotalBytes)
                {
                    throw new InvalidOperationException(
                        $"Zip archive exceeds the allowed extracted size while extracting '{entryName}'. " +
                        $"CopiedForEntry={FormatBytes(copied)}, RemainingArchiveLimit={FormatBytes(remainingTotalBytes)}.");
                }

                outputStream.Write(buffer, 0, read);
            }

            return copied;
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes < 0)
            {
                return "unknown";
            }

            string[] units = { "B", "KB", "MB", "GB" };
            double value = bytes;
            var unitIndex = 0;
            while (value >= 1024 && unitIndex < units.Length - 1)
            {
                value /= 1024;
                unitIndex++;
            }

            return $"{value:0.##} {units[unitIndex]}";
        }

        [NonAction]
        public (List<string> CsvFiles, List<string> ImageFiles) ExtractZipAndSeparateFiles(string zipFilePath, string extractPath)
        {
            List<string> csvFiles = new();
            List<string> imageFiles = new();

            using var fs = new FileStream(zipFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var archive = new ZipArchive(fs, ZipArchiveMode.Read, true);

            ExtractZipToDirectorySecurely(archive, extractPath);

            var imageExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                ".png",
                ".jpg",
                ".jpeg",
                ".gif",
                ".bmp",
                ".webp"
            };

            var allFiles = Directory.GetFiles(extractPath, "*.*", SearchOption.AllDirectories);
            foreach (var file in allFiles)
            {
                var extension = Path.GetExtension(file);
                if (string.Equals(extension, ".csv", StringComparison.OrdinalIgnoreCase))
                {
                    csvFiles.Add(file);
                }
                else if (imageExtensions.Contains(extension))
                {
                    imageFiles.Add(file);
                }
            }

            return (csvFiles, imageFiles);
        }

        [NonAction]
        public List<string> ExtractJsonFiles(string zipFilePath, string extractPath)
        {
            using var fs = new FileStream(zipFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var archive = new ZipArchive(fs, ZipArchiveMode.Read, true);

            ExtractZipToDirectorySecurely(archive, extractPath);

            var jsonFilesOut = new List<string>();
            jsonFilesOut.AddRange(Directory.GetFiles(extractPath, "*.json", SearchOption.AllDirectories));
            jsonFilesOut.AddRange(Directory.GetFiles(extractPath, "*.geojson", SearchOption.AllDirectories));

            return jsonFilesOut;
        }

        // =====================================================================
        // Process: Network Log (fileType=1)
        // =====================================================================
        [NonAction]
	public bool ProcessNetLogWorkSheet(
	    int sessionId,
	    int companyId,
	    string filePath,
	    List<string> imageList,
	    int ExcelID,
	    ref int rowInserted,
    ref int rowUpdated,
    out List<string> errorList,
    Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? outerTx = null, NetworkLogOfflineRadioMetrics? offlineRadioMetrics = null)
{
	    bool isColValValid = true;
	    errorList = new();
	    string fileName = Path.GetFileName(filePath);

	    try
	    {
        using var reader = new StreamReader(filePath, Encoding.UTF8);
        // Some handset exports contain malformed quoted fields. Keep processing
        // the row data CsvHelper can read instead of failing the whole upload.
        var config = CreateLenientCsvConfiguration();

        using var csv = new CsvReader(reader, config);

        //  YAHAN KOI expectedHeaders / ValidateCsvHeadersStrict NAHI HAI
        //  Direct records read karenge; mapping [Name(...)] handle karega

        // Session-data zip uploads can legitimately bundle non-network-log CSVs from
        // the same logging session — e.g. "Event_*.csv" / "L3_*.csv" diagnostic logs
        // with columns like timestamp/category/message/severity. Those aren't GPS/
        // signal rows and were never meant to map onto NetworkLogModel; previously
        // CsvHelper would throw "No members are mapped" for them, which (combined
        // with the IsValidSheet bug above) could roll back an otherwise-valid
        // network-log CSV sitting right next to them in the same zip. Peek the
        // header first and skip quietly if it clearly isn't network-log shaped,
        // instead of treating every .csv in the zip as required network-log data.
        csv.Read();
        csv.ReadHeader();
        var headerRecord = csv.HeaderRecord ?? Array.Empty<string>();
        bool hasTimestampColumn = headerRecord.Any(h =>
            string.Equals(h?.Trim(), "Timestamp", StringComparison.OrdinalIgnoreCase));
        bool hasLatOrLonColumn = headerRecord.Any(h =>
            string.Equals(h?.Trim(), "Latitude", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(h?.Trim(), "Longitude", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(h?.Trim(), "lat", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(h?.Trim(), "lon", StringComparison.OrdinalIgnoreCase));

        if (!hasTimestampColumn || !hasLatOrLonColumn)
        {
            errorList.Add(
                $"{fileName}: Skipped — this doesn't look like network-log data (no Timestamp + Latitude/Longitude or lat/lon columns). " +
                "It was ignored so the rest of the upload could still be processed.");
            return true;
        }

        try
        {
            int rowIndex = 0;
            bool hasAnyRecord = false;
            var networkLogsToInsert = new List<tbl_network_log>();
            var neighbourLogsToInsert = new List<tbl_network_log_neighbour>();
            var subSessionsByKey = new Dictionary<string, tbl_sub_session>(StringComparer.Ordinal);
            var existingSubSessionIds = LoadExistingSubSessionIds(sessionId);
            var nextGeneratedSubSessionId = GetNextSubSessionId(sessionId);
            var subSessionUserId = db.tbl_session
                .AsNoTracking()
                .Where(x => x.id == sessionId)
                .Select(x => x.user_id)
                .FirstOrDefault();

            int[]? dashboardFieldIndexes = null;
            foreach (var row in csv.GetRecords<NetworkLogModel>())
            {
                hasAnyRecord = true;
                rowIndex++;

                // --------- TIMESTAMP HANDLING ----------
                string rawDate = (row.Timestamp ?? string.Empty)
                    .Trim()
                    .Trim('\uFEFF');

                if (string.IsNullOrWhiteSpace(rawDate))
                {
                    // khali timestamp row skip
                    continue;
                }

                DateTime timestamp;
                string[] formats =
                {
                    "yyyy-MM-dd HH:mm:ss.fff",
                    "yyyy-MM-dd HH:mm:ss",
                    "dd-MM-yyyy HH:mm:ss",
                    "dd-MM-yyyy HH:mm:ss.fff",
                    "MM/dd/yyyy HH:mm:ss",
                    "MM/dd/yyyy HH:mm:ss.fff"
                };

                bool parsed =
                    DateTime.TryParseExact(rawDate, formats,
                                            CultureInfo.InvariantCulture,
                                            DateTimeStyles.AllowWhiteSpaces,
                                            out timestamp)
                    || DateTime.TryParse(rawDate,
                                         CultureInfo.InvariantCulture,
                                         DateTimeStyles.AllowWhiteSpaces,
                                         out timestamp);

                if (!parsed)
                {
                    if (IsNetworkLogTrailerStart(rawDate))
                    {
                        break;
                    }

                    // Xiaomi MODEL wali metadata row wagaira yahan aa jayegi, usko ignore kar denge
                    if (!char.IsDigit(rawDate.FirstOrDefault()))
                    {
                        // meta row hai, skip without error
                        continue;
                    }

                    // Agar tum bilkul bhi error nahi chahte ho, ye 3 line bhi hata sakte ho
                    errorList.Add($"Row {rowIndex} ({row.Timestamp}): Invalid Timestamp in sheet {fileName}");
                    continue;
                }
                // --------- END TIMESTAMP HANDLING ----------

	                // Upload creates a fresh session, so rows are always inserts.
	                // Avoid per-row DB lookup to keep large uploads fast.
	                var entity = new tbl_network_log();

                entity.session_id = sessionId;
                entity.company_id = companyId;
                entity.timestamp  = timestamp;
                entity.lat        = ParseFloat(row.Latitude);
                entity.lon        = ParseFloat(row.Longitude);
                entity.altitude   = ParseFloat(row.Altitude);
                entity.indoor_outdoor = row.IndoorOutdoor;
                entity.battery    = ParseInt(row.Battery);
                dashboardFieldIndexes ??= (csv.HeaderRecord ?? Array.Empty<string>())
                    .Select((header, index) => (header, index))
                    .Where(h => SignalTracker.Services.NetworkLogDashboardFallback.CapturedHeaders
                        .Any(name => SignalTracker.Services.NetworkLogDashboardFallback.Normalize(name) == SignalTracker.Services.NetworkLogDashboardFallback.Normalize(h.header)))
                    .GroupBy(h => h.header.Trim(), StringComparer.OrdinalIgnoreCase)
                    .Select(group => group.First().index).ToArray();
                entity.extra_json = BuildNetworkLogExtraJson(row, dashboardFieldIndexes.ToDictionary(
                    index => csv.HeaderRecord![index].Trim(), index => csv.GetField(index)));

                entity.dls        = row.dls;
                entity.uls        = row.uls;
                entity.call_state = row.call_state;
                entity.app_name   = row.AppName;
                entity.apps       = string.IsNullOrWhiteSpace(row.Apps) ? row.AppName : row.Apps;

                var parsedMcc = ParseInt(row.MCC);
                var parsedMnc = ParseInt(row.MNC);
                entity.m_mcc = parsedMcc;
                entity.m_mnc = parsedMnc;
                entity.mcc   = parsedMcc;
                entity.mnc   = parsedMnc;

                entity.ta = row.TA;
                entity.level = ParseInt(row.Level);
                entity.Speed = ParseFloat(row.Speed);

                entity.nodeb_id = row.NodeBId;
                entity.cell_id = row.CellId;
                entity.primary = row.Primary;
                entity.network_id = row.NetworkId;
                entity.bw = row.BW;
                entity.gps_fix_type = row.GPSFixType;
                entity.gps_hdop = ParseFloat(row.GPSHDOP);
                entity.gps_vdop = ParseFloat(row.GPSVDOP);
                entity.phone_antenna_gain = row.PhoneAntennaGain;
                entity.csi_rsrp = ParseFloat(row.csiRsrp);
                entity.csi_rsrq = ParseFloat(row.csiRsrq);
                entity.csi_sinr = ParseFloat(row.csiSinr);
                entity.tbl_sub_session_ps_id = ParseLong(row.TblSubSessionPsId);
                entity.tbl_sub_session_cs_id = ParseLong(row.TblSubSessionCsId);

                if (!string.IsNullOrEmpty(row.HotSpot))
                {
                    var f = imageList.FirstOrDefault(a => a == row.HotSpot);
                    if (f != null && System.IO.File.Exists(f))
                        entity.image_path = row.HotSpot;
                    else
                        entity.hotspot = row.HotSpot;
                }

                entity.num_cells = ParseInt(row.num_cells);

                entity.network       = row.Network;
                entity.m_alpha_long  = row.m_alpha_long;
                entity.m_alpha_short = row.m_alpha_short;
                entity.mci           = row.CI;
                entity.pci           = row.PCI;
                entity.tac           = row.TAC;
                entity.earfcn        = row.EARFCN;
                entity.direction    = row.Direction;
                entity.channel      = string.IsNullOrWhiteSpace(row.Channel) ? row.EARFCN : row.Channel;
                bool valid;
                var rsrpSource = string.Equals(row.Network?.Trim(), "3G", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(row.RSCP)
                        ? row.RSCP
                        : row.RSRP;
                entity.rsrp = NetworkLogRadioMetrics.ParseRsrp(rsrpSource);

                entity.rsrq = ValidParseFloat(row.RSRQ, out valid);
                if (!valid && !string.IsNullOrWhiteSpace(row.RSRQ))
                {
                    errorList.Add($"Row {rowIndex} ({row.RSRQ}): Invalid RSRQ");
                    continue;
                }

                var sinrSource = string.Equals(row.Network?.Trim(), "3G", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(row.EcNo)
                        ? row.EcNo
                        : row.SINR;
                entity.sinr = ValidParseFloat(sinrSource, out valid);
                if (!valid && !string.IsNullOrWhiteSpace(sinrSource))
                {
                    errorList.Add($"Row {rowIndex} ({sinrSource}): Invalid SINR");
                    continue;
                }

                entity.total_rx_kb = row.total_rx_kb;
                entity.total_tx_kb = row.total_tx_kb;

                entity.mos = ValidParseFloat(row.MOS, out valid);
                if (!valid && !string.IsNullOrWhiteSpace(row.MOS))
                {
                    errorList.Add($"Row {rowIndex} ({row.MOS}): Invalid MOS");
                    continue;
                }

                entity.jitter = ValidParseFloat(row.Jitter, out valid);
                if (!valid && !string.IsNullOrWhiteSpace(row.Jitter))
                {
                    errorList.Add($"Row {rowIndex} ({row.Jitter}): Invalid Jitter");
                    continue;
                }

                entity.latency = ValidParseFloat(row.Latency, out valid);
                if (!valid && !string.IsNullOrWhiteSpace(row.Latency))
                {
                    errorList.Add($"Row {rowIndex} ({row.Latency}): Invalid Latency");
                    continue;
                }

                entity.packet_loss = ValidParseFloat(row.packet_loss, out valid);
                if (!valid && !string.IsNullOrWhiteSpace(row.packet_loss))
                {
                    errorList.Add($"Row {rowIndex} ({row.packet_loss}): Invalid Packet Loss");
                    continue;
                }

                entity.dl_tpt     = row.dl_tpt;
                entity.ul_tpt     = row.ul_tpt;
                entity.volte_call = row.volte_call;
                entity.band       = row.BAND;

                // An unavailable CQI must not discard an otherwise usable measurement row.
                // The original source value is retained in extra_json for diagnostics.
                entity.cqi = NetworkLogRadioMetrics.ParseCqi(row.CQI);

                entity.bler = row.BLER;

                entity.primary_cell_info_1 = FirstNonBlank(
                    row.primary_cell_info_1,
                    ReadSubSessionJsonValue(row.UnsentData ?? "", "primary_cell_info_1", "CellInfo_1", "cellinfo_1"));
                entity.primary_cell_info_2 = row.primary_cell_info_2;
                entity.primary_cell_info_3 = row.primary_cell_info_3;
                if (!string.IsNullOrWhiteSpace(row.ThroughputDetails))
                    entity.all_neigbor_cell_info = row.ThroughputDetails;

                var csSubSessionId = AddOrUpdateSubSessionCandidate(
                    subSessionsByKey,
                    existingSubSessionIds,
                    row.CS,
                    type: 2,
                    sessionId,
                    subSessionUserId,
                    ref nextGeneratedSubSessionId,
                    row.SubSessionId,
                    timestamp,
                    entity.lat,
                    entity.lon);
                if (csSubSessionId.HasValue)
                    entity.tbl_sub_session_cs_id = csSubSessionId.Value;

                var psSubSessionId = AddOrUpdateSubSessionCandidate(
                    subSessionsByKey,
                    existingSubSessionIds,
                    row.PS,
                    type: 1,
                    sessionId,
                    subSessionUserId,
                    ref nextGeneratedSubSessionId,
                    row.SubSessionId,
                    timestamp,
                    entity.lat,
                    entity.lon);
                if (psSubSessionId.HasValue)
                    entity.tbl_sub_session_ps_id = psSubSessionId.Value;

                if (!IsPrimaryNo(row.Primary))
                    offlineRadioMetrics?.Apply(entity);

                if (IsPrimaryNo(row.Primary))
                    neighbourLogsToInsert.Add(ToNeighbourLog(entity));
                else
                    networkLogsToInsert.Add(entity);

                rowInserted++;
            }

	            if (!hasAnyRecord)
	            {
	                return true;
	            }

	            if (isColValValid)
	            {
                    if (networkLogsToInsert.Count > 0 || neighbourLogsToInsert.Count > 0 || subSessionsByKey.Count > 0)
                    {
                        var previousAutoDetectChanges = db.ChangeTracker.AutoDetectChangesEnabled;
                        try
                        {
                            db.ChangeTracker.AutoDetectChangesEnabled = false;
                            if (networkLogsToInsert.Count > 0)
                                db.tbl_network_log.AddRange(networkLogsToInsert);
                            if (neighbourLogsToInsert.Count > 0)
                                db.tbl_network_log_neighbour.AddRange(neighbourLogsToInsert);
                            if (subSessionsByKey.Count > 0)
                                db.tbl_sub_session.AddRange(subSessionsByKey.Values);
                            db.SaveChanges();
                        }
                        finally
                        {
                            db.ChangeTracker.AutoDetectChangesEnabled = previousAutoDetectChanges;
                        }
                        UpdateSessionBoundsFromLogs(sessionId);
                    }
                    // This 5G backfill runs a heavy self-join update on tbl_network_log.
                    // Running it inline during upload can block the next upload inserts
                    // for minutes and cause MySQL lock wait timeouts. Keep the raw
                    // upload fast and let reports/read APIs handle missing labels.
                    // Apply5GAlphaAndBandFillRules(sessionId);
	                if (outerTx == null)
                        InvalidateNetworkLogCachesBestEffort();
	            }
	            else
	            {
	                // detach changes so caller can rollback or skip invalid rows safely
	                foreach (var e in db.ChangeTracker.Entries()
	                             .Where(e => e.State is EntityState.Added or EntityState.Modified))
	                    e.State = EntityState.Detached;
	            }
	        }
	        catch (Exception ex)
	        {
	            foreach (var e in db.ChangeTracker.Entries()
	                         .Where(e => e.State is EntityState.Added or EntityState.Modified))
	                e.State = EntityState.Detached;

	            // Lock-wait-timeout / deadlock errors are transient: let them bubble up to
	            // the execution strategy in ProcessFile so it can automatically retry the
	            // whole unit of work, instead of swallowing them into a permanent failure.
	            if (IsTransientDbException(ex))
	                throw;

	            errorList.Add($"{fileName} General error: {(SafeException.GetInnermost(ex))}");
	            return false;
        }
    }
    catch (Exception ex)
    {
        if (IsTransientDbException(ex))
            throw;

        errorList.Add($"{fileName} General error: {(SafeException.GetInnermost(ex))}");
        return false;
    }

    return isColValValid;
}

        private static bool IsNetworkLogTrailerStart(string rawTimestamp)
        {
            if (string.IsNullOrWhiteSpace(rawTimestamp))
                return false;

            var value = rawTimestamp.Trim();
            return value.StartsWith("---", StringComparison.Ordinal) ||
                   string.Equals(value, "Seq", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsColorSettingsCsv(string? fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName))
                return false;

            var name = Path.GetFileNameWithoutExtension(fileName).Trim();
            return name.StartsWith("ColorSetting_", StringComparison.OrdinalIgnoreCase) ||
                   name.StartsWith("ColorSettings_", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsEventDiagnosticFile(string? fileName)
        {
            var name = Path.GetFileNameWithoutExtension(fileName ?? string.Empty);
            var extension = Path.GetExtension(fileName ?? string.Empty);
            return (extension.Equals(".csv", StringComparison.OrdinalIgnoreCase) ||
                    extension.Equals(".txt", StringComparison.OrdinalIgnoreCase)) &&
                   (name.StartsWith("Event", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("_Event", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("-Event", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("EventLog", StringComparison.OrdinalIgnoreCase));
        }

        private static bool IsL3DiagnosticFile(string? fileName)
        {
            var name = Path.GetFileNameWithoutExtension(fileName ?? string.Empty);
            var extension = Path.GetExtension(fileName ?? string.Empty);
            return extension.Equals(".csv", StringComparison.OrdinalIgnoreCase) &&
                   (name.StartsWith("L3", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("_L3", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("-L3", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Layer3", StringComparison.OrdinalIgnoreCase));
        }

        private static bool IsNetworkLogCsv(string? fileName)
        {
            var name = Path.GetFileName(fileName ?? string.Empty);
            return name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) &&
                   (name.StartsWith("NetworkLog_", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("NetworkLogUnsent_", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("NetworkLogOffline_", StringComparison.OrdinalIgnoreCase));
        }

        private static bool IsNetworkLogCompanionCsv(string? fileName)
        {
            var name = Path.GetFileNameWithoutExtension(fileName ?? string.Empty);
            var extension = Path.GetExtension(fileName ?? string.Empty);
            if (!extension.Equals(".csv", StringComparison.OrdinalIgnoreCase))
                return false;

            return name.StartsWith("SubSessions", StringComparison.OrdinalIgnoreCase) ||
                   name.StartsWith("SubSession", StringComparison.OrdinalIgnoreCase) ||
                   name.StartsWith("DeviceInfo", StringComparison.OrdinalIgnoreCase) ||
                   name.StartsWith("AppInfo", StringComparison.OrdinalIgnoreCase);
        }

        private bool HasSessionUploadRows(int sessionId, int uploadId)
        {
            if (sessionId <= 0)
                return false;

            using var cmd = db.Database.GetDbConnection().CreateCommand();
            cmd.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
            cmd.CommandText = @"
                SELECT
                    EXISTS(SELECT 1 FROM tbl_network_log WHERE session_id = @sessionId LIMIT 1)
                    OR EXISTS(SELECT 1 FROM tbl_network_log_neighbour WHERE session_id = @sessionId LIMIT 1)
                    OR EXISTS(SELECT 1 FROM tbl_event_log WHERE session_id = @sessionId AND tbl_upload_id = @uploadId LIMIT 1)
                    OR EXISTS(SELECT 1 FROM tbl_l3_log WHERE session_id = @sessionId AND tbl_upload_id = @uploadId LIMIT 1);";
            AddDiagnosticParam(cmd, "@sessionId", sessionId);
            AddDiagnosticParam(cmd, "@uploadId", uploadId);
            var result = cmd.ExecuteScalar();
            return result != null
                && result != DBNull.Value
                && Convert.ToInt32(result, CultureInfo.InvariantCulture) != 0;
        }

        private static string? GetDiagnosticValue(IDictionary<string, object?> row, params string[] names)
        {
            foreach (var name in names)
            {
                foreach (var item in row)
                {
                    if (string.Equals(item.Key, name, StringComparison.OrdinalIgnoreCase))
                    {
                        var value = Convert.ToString(item.Value, CultureInfo.InvariantCulture);
                        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
                    }
                }
            }

            return null;
        }

        private static Dictionary<string, object?> NormalizeDiagnosticRow(IDictionary<string, object?> row)
        {
            return row.ToDictionary(
                x => x.Key,
                x => (object?)Convert.ToString(x.Value, CultureInfo.InvariantCulture),
                StringComparer.OrdinalIgnoreCase);
        }

        private static double? ParseDiagnosticDouble(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return null;

            return double.TryParse(value.Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : null;
        }

        private static string? ExtractEventDiagnosticCause(string? eventName, string? detail)
        {
            if (string.IsNullOrWhiteSpace(detail))
                return null;

            var telecomMatch = Regex.Match(detail, @"\bgetDisconnectCause\s*:\s*cause\s*=\s*(?<cause>\d+)\b", RegexOptions.IgnoreCase);
            if (telecomMatch.Success && int.TryParse(telecomMatch.Groups["cause"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var telecomCause))
                return FormatTelecomDisconnectCause(telecomCause);

            if (string.Equals(eventName?.Trim(), "CALL_DISCONNECT_NONZERO_CAUSE", StringComparison.OrdinalIgnoreCase))
            {
                var causeMatch = Regex.Match(detail, @"(?:^|[^\w])\.?cause\s*[:=]\s*(?<cause>\d+)\b", RegexOptions.IgnoreCase);
                if (causeMatch.Success && int.TryParse(causeMatch.Groups["cause"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var cause))
                    return FormatTelecomDisconnectCause(cause);
            }

            return null;
        }

        private static bool ShouldSkipEventDiagnosticRow(Dictionary<string, object?> row)
        {
            var eventName = GetDiagnosticValue(row, "event", "event_name", "message");
            var detail = GetDiagnosticValue(row, "detail", "description");
            return string.Equals(eventName?.Trim(), "CallState", StringComparison.OrdinalIgnoreCase)
                && Regex.IsMatch(detail ?? string.Empty, @"^\s*Idle\s*\(ended\)\s*$", RegexOptions.IgnoreCase);
        }

        private static string FormatTelecomDisconnectCause(int cause)
        {
            return cause switch
            {
                0 => "0 - NOT_DISCONNECTED",
                1 => "1 - INCOMING_MISSED",
                2 => "2 - NORMAL (Remote hangup)",
                3 => "3 - LOCAL (Local hangup)",
                4 => "4 - BUSY",
                5 => "5 - CONGESTION",
                7 => "7 - INVALID_NUMBER",
                8 => "8 - NUMBER_UNREACHABLE",
                9 => "9 - SERVER_UNREACHABLE",
                13 => "13 - TIMED_OUT",
                14 => "14 - LOST_SIGNAL",
                16 => "16 - INCOMING_REJECTED",
                17 => "17 - POWER_OFF",
                18 => "18 - OUT_OF_SERVICE",
                20 => "20 - CALL_BARRED",
                21 => "21 - FDN_BLOCKED",
                43 => "43 - OUTGOING_FAILURE",
                44 => "44 - OUTGOING_CANCELED",
                65 => "65 - NORMAL_UNSPECIFIED",
                _ => $"{cause} - TELECOM_DISCONNECT_CAUSE"
            };
        }

        private void AddDiagnosticParam(IDbCommand cmd, string name, object? value)
        {
            var param = cmd.CreateParameter();
            param.ParameterName = name;
            param.Value = value ?? DBNull.Value;
            cmd.Parameters.Add(param);
        }

        private bool ProcessEventDiagnosticFile(int sessionId, int excelId, string filePath, ref int rowInserted, out List<string> errorList)
            => ProcessDiagnosticCsvFile(sessionId, excelId, filePath, false, ref rowInserted, out errorList);

        private bool ProcessL3DiagnosticFile(int sessionId, int excelId, string filePath, ref int rowInserted, out List<string> errorList)
        {
            if (string.Equals(Path.GetExtension(filePath), ".txt", StringComparison.OrdinalIgnoreCase))
            {
                // Keep the existing CSV-only import behavior for large text dumps.
                errorList = new List<string>();
                return true;
            }
            return ProcessDiagnosticCsvFile(sessionId, excelId, filePath, true, ref rowInserted, out errorList);
        }

        private bool ProcessDiagnosticCsvFile(int sessionId, int excelId, string filePath, bool isL3, ref int rowInserted, out List<string> errorList)
        {
            errorList = new List<string>();
            var fileName = Path.GetFileName(filePath);
            var kind = isL3 ? "L3" : "Event";
            DiagnosticInsertBatch? batch = null;
            try
            {
                batch = new DiagnosticInsertBatch(db.Database.GetDbConnection(),
                    db.Database.CurrentTransaction?.GetDbTransaction(),
                    isL3 ? "tbl_l3_log" : "tbl_event_log",
                    isL3 ? L3DiagnosticColumns : EventDiagnosticColumns);
                using var reader = new StreamReader(filePath);
                using var csv = new CsvReader(reader, new CsvConfiguration(CultureInfo.InvariantCulture)
                {
                    BadDataFound = null,
                    MissingFieldFound = null,
                    HeaderValidated = null,
                    DetectColumnCountChanges = false
                });
                var rowNo = 0;
                foreach (var record in csv.GetRecords<dynamic>())
                {
                    rowNo++;
                    var row = NormalizeDiagnosticRow((IDictionary<string, object?>)record);
                    if (!isL3 && ShouldSkipEventDiagnosticRow(row)) continue;
                    batch.Add(isL3
                        ? BuildL3DiagnosticValues(sessionId, excelId, fileName, rowNo, "csv", row, null)
                        : BuildEventDiagnosticValues(sessionId, excelId, fileName, rowNo, row));
                }
                batch.Flush();
                if (batch.RowsWritten == 0)
                {
                    // Network-log export ZIPs can include empty Event/L3 companion files.
                    // Treat those as optional metadata instead of surfacing them as
                    // erroneous sheets for an otherwise valid network-log import.
                    return true;
                }
                return true;
            }
            catch (Exception ex)
            {
                // Let the existing upload transaction retry transient database failures.
                if (IsTransientDbException(ex)) throw;
                errorList.Add($"{fileName} {kind} import error: {SafeException.GetInnermost(ex)}");
                return false;
            }
            finally
            {
                // Include only successful batches, even if a later batch failed.
                rowInserted += batch?.RowsWritten ?? 0;
            }
        }

        private static List<(int RowNo, Dictionary<string, object?> Values, string RawText)> ReadL3MessageTextRecords(string filePath)
        {
            var records = new List<(int RowNo, Dictionary<string, object?> Values, string RawText)>();
            var current = new List<string>();

            void Flush()
            {
                if (current.Count == 0)
                    return;

                var first = current[0].Trim();
                if (!Regex.IsMatch(first, @"^\d{6}\s+"))
                {
                    current.Clear();
                    return;
                }

                var raw = string.Join(Environment.NewLine, current);
                var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["timestamp"] = Regex.Match(first, @"^\d{6}\s+(\S+)").Groups[1].Value,
                    ["category"] = Regex.Match(first, @"^\d{6}\s+\S+\s+\S+\s+(\S+)").Groups[1].Value,
                    ["message"] = first
                };

                var latLon = Regex.Match(raw, @"Latitude:\s*([-+]?\d+(?:\.\d+)?),\s*Longitude:\s*([-+]?\d+(?:\.\d+)?)", RegexOptions.IgnoreCase);
                if (latLon.Success)
                {
                    values["latitude"] = latLon.Groups[1].Value;
                    values["longitude"] = latLon.Groups[2].Value;
                }

                var messageName = Regex.Match(raw, "Message Name:\\s*\"([^\"]+)\"", RegexOptions.IgnoreCase);
                if (messageName.Success)
                    values["message"] = messageName.Groups[1].Value;

                records.Add((records.Count + 1, values, raw));
                current.Clear();
            }

            foreach (var line in System.IO.File.ReadLines(filePath))
            {
                if (Regex.IsMatch(line, @"^\d{6}\s+") && current.Count > 0)
                    Flush();

                if (current.Count > 0 || Regex.IsMatch(line, @"^\d{6}\s+"))
                    current.Add(line);
            }

            Flush();
            return records;
        }

        private static readonly string[] EventDiagnosticColumns =
        {
            "tbl_upload_id", "session_id", "source_file_name", "row_no", "timestamp_text", "latitude", "longitude",
            "category", "direction", "channel", "event_name", "detail", "cause", "source", "severity", "raw_json"
        };

        private static readonly string[] L3DiagnosticColumns =
        {
            "tbl_upload_id", "session_id", "source_file_name", "source_file_type", "row_no", "timestamp_text", "latitude", "longitude",
            "category", "direction", "channel", "message", "detail", "cause", "source", "severity", "raw_text", "raw_json"
        };

        private static object?[] BuildEventDiagnosticValues(int sessionId, int excelId, string fileName, int rowNo, Dictionary<string, object?> row)
        {
            var eventName = GetDiagnosticValue(row, "event", "event_name", "message");
            var detail = GetDiagnosticValue(row, "detail", "details", "description", "info", "value", "data");
            var fields = DiagnosticFieldParser.Resolve(row, detail, eventCause: ExtractEventDiagnosticCause(eventName, detail));
            return new object?[]
            {
                excelId, sessionId, fileName, rowNo, GetDiagnosticValue(row, "timestamp", "time"),
                ParseDiagnosticDouble(GetDiagnosticValue(row, "latitude", "lat")),
                ParseDiagnosticDouble(GetDiagnosticValue(row, "longitude", "lon", "lng")),
                GetDiagnosticValue(row, "category"), fields.Direction, fields.Channel, eventName, detail, fields.Cause,
                GetDiagnosticValue(row, "source"), GetDiagnosticValue(row, "severity", "level"), null
            };
        }

        private static object?[] BuildL3DiagnosticValues(int sessionId, int excelId, string fileName, int rowNo, string sourceFileType, Dictionary<string, object?> row, string? rawText)
        {
            var category = GetDiagnosticValue(row, "category");
            var message = GetDiagnosticValue(row, "message", "event", "message_name");
            var detail = GetDiagnosticValue(row, "detail", "details", "description", "decode", "decoded", "decoded_text", "text", "content", "info");
            var fields = DiagnosticFieldParser.Resolve(row, detail, rawText);
            var decodedNrRrcSummary = NrRrcOtaDecoder.TryDecodeSummary(category, message, detail, rawText, sourceFileType);
            var storedDetail = decodedNrRrcSummary ?? detail;
            var storedRawText = decodedNrRrcSummary ?? rawText;
            return new object?[]
            {
                excelId, sessionId, fileName, sourceFileType, rowNo, GetDiagnosticValue(row, "timestamp", "time"),
                ParseDiagnosticDouble(GetDiagnosticValue(row, "latitude", "lat")),
                ParseDiagnosticDouble(GetDiagnosticValue(row, "longitude", "lon", "lng")),
                category, fields.Direction, fields.Channel, message, storedDetail, fields.Cause,
                GetDiagnosticValue(row, "source"), GetDiagnosticValue(row, "severity", "level"), storedRawText, null
            };
        }

        private static bool IsPrimaryNo(string? primary)
        {
            var normalized = (primary ?? string.Empty).Trim();
            return normalized.Equals("No", StringComparison.OrdinalIgnoreCase) ||
                   normalized.Equals("N", StringComparison.OrdinalIgnoreCase) ||
                   normalized.Equals("False", StringComparison.OrdinalIgnoreCase) ||
                   normalized.Equals("0", StringComparison.OrdinalIgnoreCase);
        }

        private Dictionary<string, long> LoadExistingSubSessionIds(int sessionId)
        {
            return db.tbl_sub_session
                .AsNoTracking()
                .Where(x => x.session_id == sessionId && x.type != null && x.json_data != null)
                .Select(x => new { x.session_id, x.type, x.sub_session_id, x.json_data })
                .AsEnumerable()
                .Select(x => new
                {
                    Key = BuildSubSessionImportKey(
                        x.session_id.GetValueOrDefault(),
                        x.type.GetValueOrDefault(),
                        NormalizeSubSessionPayloadJson(x.json_data) ?? string.Empty),
                    Id = (long?)x.sub_session_id
                })
                .Where(x => !string.IsNullOrWhiteSpace(x.Key) && x.Id.HasValue && x.Id.Value > 0)
                .GroupBy(x => x.Key, StringComparer.Ordinal)
                .ToDictionary(x => x.Key, x => x.First().Id!.Value, StringComparer.Ordinal);
        }

        private int GetNextSubSessionId(int sessionId)
        {
            var max = db.tbl_sub_session
                .AsNoTracking()
                .Where(x => x.session_id == sessionId)
                .Select(x => x.sub_session_id)
                .AsEnumerable()
                .Where(x => x.HasValue)
                .Select(x => x!.Value)
                .DefaultIfEmpty(0)
                .Max();

            return Math.Max(1, max + 1);
        }

        private static long? AddOrUpdateSubSessionCandidate(
            Dictionary<string, tbl_sub_session> pending,
            Dictionary<string, long> existingIds,
            string? rawPayload,
            byte type,
            int sessionId,
            int userId,
            ref int nextGeneratedSubSessionId,
            string? rawSubSessionId,
            DateTime timestamp,
            float? lat,
            float? lon)
        {
            var normalizedJson = NormalizeSubSessionPayloadJson(rawPayload);
            if (string.IsNullOrWhiteSpace(normalizedJson))
                return null;

            var key = BuildSubSessionImportKey(sessionId, type, normalizedJson);
            if (existingIds.TryGetValue(key, out var existingId))
                return existingId;

            if (!pending.TryGetValue(key, out var entity))
            {
                var subSessionId = ParsePositiveInt(rawSubSessionId) ?? nextGeneratedSubSessionId++;
                entity = new tbl_sub_session
                {
                    user_id = userId > 0 ? userId : null,
                    session_id = sessionId,
                    sub_session_id = subSessionId,
                    type = type,
                    start_time = timestamp,
                    end_time = ResolveSubSessionEndTime(timestamp, normalizedJson),
                    json_data = normalizedJson,
                    status = ResolveSubSessionStatus(normalizedJson),
                    start_lat = lat,
                    start_lon = lon,
                    end_lat = lat,
                    end_lon = lon
                };
                pending[key] = entity;
            }

            if (!entity.start_time.HasValue || timestamp < entity.start_time.Value)
            {
                entity.start_time = timestamp;
                entity.start_lat = lat;
                entity.start_lon = lon;
            }

            var payloadEndTime = entity.start_time.HasValue
                ? ResolveSubSessionEndTime(entity.start_time.Value, normalizedJson)
                : null;
            if (payloadEndTime.HasValue && (!entity.end_time.HasValue || payloadEndTime.Value > entity.end_time.Value))
                entity.end_time = payloadEndTime.Value;
            if (!entity.end_time.HasValue || timestamp > entity.end_time.Value)
                entity.end_time = timestamp;
            entity.end_lat = lat;
            entity.end_lon = lon;

            return entity.sub_session_id;
        }

        private static string BuildSubSessionImportKey(int sessionId, byte type, string normalizedJson)
        {
            if (string.IsNullOrWhiteSpace(normalizedJson)) return "";
            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(normalizedJson.Trim()));
            return $"{sessionId}|{type}|{Convert.ToHexString(bytes)}";
        }

        private static string? NormalizeSubSessionPayloadJson(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;

            var text = raw.Trim().Trim('"');
            text = text.Replace("\"\"", "\"", StringComparison.Ordinal);
            if (!text.StartsWith("{", StringComparison.Ordinal) && text.Contains(':', StringComparison.Ordinal))
                text = "{" + text + "}";

            var candidate = text
                .Replace(';', ',')
                .Replace('\'', '"');

            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(candidate);
                if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object)
                {
                    var dict = new SortedDictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        dict[prop.Name] = prop.Value.ValueKind == System.Text.Json.JsonValueKind.String
                            ? prop.Value.GetString()
                            : prop.Value.ToString();
                    }
                    return System.Text.Json.JsonSerializer.Serialize(dict);
                }
            }
            catch
            {
            }

            return System.Text.Json.JsonSerializer.Serialize(new SortedDictionary<string, object?>
            {
                ["raw"] = raw.Trim()
            });
        }

        private static byte? ResolveSubSessionStatus(string normalizedJson)
        {
            var status = ReadSubSessionJsonValue(normalizedJson, "result_status", "connection_status", "call_status", "status");
            if (string.IsNullOrWhiteSpace(status)) return null;

            var normalized = status.Trim().ToLowerInvariant();
            if (normalized is "connected" or "retained") return 1;
            if (normalized is "failed" or "not connected" or "notconnected" or "not_connected") return 2;
            return null;
        }

        private static DateTime? ResolveSubSessionEndTime(DateTime startTime, string normalizedJson)
        {
            var durationText = ReadSubSessionJsonValue(normalizedJson, "duration_ms", "duration");
            return double.TryParse(durationText, NumberStyles.Any, CultureInfo.InvariantCulture, out var durationMs) && durationMs > 0
                ? startTime.AddMilliseconds(durationMs)
                : startTime;
        }

        private static string? ReadSubSessionJsonValue(string normalizedJson, params string[] names)
        {
            if (string.IsNullOrWhiteSpace(normalizedJson)) return null;

            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(normalizedJson);
                if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object) return null;

                foreach (var name in names)
                {
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                            return prop.Value.ValueKind == System.Text.Json.JsonValueKind.String
                                ? prop.Value.GetString()
                                : prop.Value.ToString();
                    }
                }
            }
            catch
            {
            }

            return null;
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

        private static string? BuildNetworkLogExtraJson(NetworkLogModel row, IReadOnlyDictionary<string, string?>? dashboardFields = null)
        {
            var data = new SortedDictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            AddExtraValue(data, "altitude", row.Altitude);
            AddExtraValue(data, "phone_heading", row.PhoneHeading);
            AddExtraValue(data, "image_name", row.ImageName);
            AddExtraValue(data, "unsent_data", row.UnsentData);
            AddExtraValue(data, "sub_session_id", row.SubSessionId);
            AddExtraValue(data, "sub_session_details", row.SubSessionDetails);
            AddExtraValue(data, "cs", row.CS);
            AddExtraValue(data, "ps", row.PS);
            if (dashboardFields != null)
            {
                var captured = dashboardFields.Where(p => !string.IsNullOrWhiteSpace(p.Value)).ToDictionary(p => p.Key, p => p.Value);
                if (captured.Count > 0) data["network_log_fields"] = captured;
            }

            return data.Count == 0 ? null : System.Text.Json.JsonSerializer.Serialize(data);
        }

        private static void AddExtraValue(IDictionary<string, object?> data, string key, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
                data[key] = value.Trim();
        }

        private void EnsureNetworkLogExtraJsonColumns()
        {
            EnsureTextColumn("tbl_network_log", "extra_json");
            EnsureTextColumn("tbl_network_log_neighbour", "extra_json");
            EnsureColumn("tbl_network_log", "altitude", "DOUBLE NULL");
            EnsureColumn("tbl_network_log", "direction", "VARCHAR(64) NULL");
            EnsureColumn("tbl_network_log", "channel", "VARCHAR(128) NULL");
            EnsureTextColumn("tbl_network_log", "hotspot");
            EnsureColumn("tbl_network_log", "hotspot_symbol", "VARCHAR(100) NULL");
            EnsureTextColumn("tbl_network_log", "hotspot_line_json");
            EnsureColumn("tbl_network_log_neighbour", "altitude", "DOUBLE NULL");
            EnsureColumn("tbl_network_log", "tbl_sub_session_ps_id", "BIGINT NULL");
            EnsureColumn("tbl_network_log", "tbl_sub_session_cs_id", "BIGINT NULL");
            EnsureColumn("tbl_network_log_neighbour", "tbl_sub_session_ps_id", "BIGINT NULL");
            EnsureColumn("tbl_network_log_neighbour", "tbl_sub_session_cs_id", "BIGINT NULL");
            EnsureNetworkDiagnosticTables();
            UploadInsightStore.EnsureTable(db.Database.GetDbConnection());
        }

        private void EnsureNetworkDiagnosticTables()
        {
            var conn = db.Database.GetDbConnection();
            var shouldClose = conn.State != ConnectionState.Open;
            if (shouldClose)
                conn.Open();

            try
            {
                EnsureColumn("tbl_session", "l3", "BOOLEAN NOT NULL DEFAULT FALSE");
                EnsureColumn("tbl_session", "event", "BOOLEAN NOT NULL DEFAULT FALSE");

                using var l3 = conn.CreateCommand();
                l3.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
                l3.CommandText = @"
                    CREATE TABLE IF NOT EXISTS tbl_l3_log (
                        id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
                        tbl_upload_id INT NULL,
                        session_id INT NULL,
                        source_file_name VARCHAR(255) NULL,
                        source_file_type VARCHAR(32) NULL,
                        row_no INT NULL,
                        timestamp_text VARCHAR(64) NULL,
                        latitude DOUBLE NULL,
                        longitude DOUBLE NULL,
                        category VARCHAR(128) NULL,
                        direction VARCHAR(64) NULL,
                        channel VARCHAR(128) NULL,
                        message VARCHAR(512) NULL,
                        detail LONGTEXT NULL,
                        cause VARCHAR(255) NULL,
                        source VARCHAR(128) NULL,
                        severity VARCHAR(64) NULL,
                        raw_text LONGTEXT NULL,
                        raw_json LONGTEXT NULL,
                        uploaded_on DATETIME NOT NULL DEFAULT CURRENT_TIMESTAMP,
                        INDEX ix_tbl_l3_log_session (session_id),
                        INDEX ix_tbl_l3_log_upload (tbl_upload_id)
                    );";
                l3.ExecuteNonQuery();

                using var events = conn.CreateCommand();
                events.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
                events.CommandText = @"
                    CREATE TABLE IF NOT EXISTS tbl_event_log (
                        id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
                        tbl_upload_id INT NULL,
                        session_id INT NULL,
                        source_file_name VARCHAR(255) NULL,
                        row_no INT NULL,
                        timestamp_text VARCHAR(64) NULL,
                        latitude DOUBLE NULL,
                        longitude DOUBLE NULL,
                        category VARCHAR(128) NULL,
                        direction VARCHAR(64) NULL,
                        channel VARCHAR(128) NULL,
                        event_name VARCHAR(512) NULL,
                        detail LONGTEXT NULL,
                        cause VARCHAR(255) NULL,
                        source VARCHAR(128) NULL,
                        severity VARCHAR(64) NULL,
                        raw_json LONGTEXT NULL,
                        uploaded_on DATETIME NOT NULL DEFAULT CURRENT_TIMESTAMP,
                        INDEX ix_tbl_event_log_session (session_id),
                        INDEX ix_tbl_event_log_upload (tbl_upload_id)
                    );";
                events.ExecuteNonQuery();

                EnsureColumn("tbl_l3_log", "cause", "VARCHAR(255) NULL");
                EnsureColumn("tbl_event_log", "cause", "VARCHAR(255) NULL");
                EnsureColumn("tbl_l3_log", "direction", "VARCHAR(64) NULL");
                EnsureColumn("tbl_l3_log", "channel", "VARCHAR(128) NULL");
                EnsureColumn("tbl_event_log", "direction", "VARCHAR(64) NULL");
                EnsureColumn("tbl_event_log", "channel", "VARCHAR(128) NULL");

                using var history = conn.CreateCommand();
                history.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
                history.CommandText = @"
                    CREATE TABLE IF NOT EXISTS tbl_l3_event_history (
                        id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
                        project_id INT NULL,
                        tbl_upload_id INT NULL,
                        session_id INT NULL,
                        original_file_name VARCHAR(500) NOT NULL,
                        l3_rows INT NOT NULL DEFAULT 0,
                        events_rows INT NOT NULL DEFAULT 0,
                        remarks LONGTEXT NULL,
                        uploaded_by INT NOT NULL,
                        uploaded_on DATETIME NOT NULL DEFAULT CURRENT_TIMESTAMP,
                        status SMALLINT NOT NULL DEFAULT 1,
                        UNIQUE KEY ux_l3_event_history_upload_session (tbl_upload_id, session_id),
                        INDEX ix_tbl_l3_event_history_project (project_id),
                        INDEX ix_tbl_l3_event_history_upload (tbl_upload_id),
                        INDEX ix_tbl_l3_event_history_session (session_id)
                    );";
                history.ExecuteNonQuery();
                EnsureColumn("tbl_l3_event_history", "remarks", "LONGTEXT NULL");
            }
            finally
            {
                if (shouldClose)
                    conn.Close();
            }
        }

        private void EnsureTextColumn(string tableName, string columnName)
        {
            EnsureColumn(tableName, columnName, "LONGTEXT NULL");
        }

        private void EnsureVarcharColumn(string tableName, string columnName, string columnDefinition)
        {
            var conn = db.Database.GetDbConnection();
            var shouldClose = conn.State != ConnectionState.Open;
            if (shouldClose)
                conn.Open();

            try
            {
                using var inspect = conn.CreateCommand();
                inspect.CommandText = @"
                    SELECT DATA_TYPE
                    FROM information_schema.columns
                    WHERE table_schema = DATABASE()
                      AND table_name = @tableName
                      AND column_name = @columnName
                    LIMIT 1;";
                var tableParam = inspect.CreateParameter();
                tableParam.ParameterName = "@tableName";
                tableParam.Value = tableName;
                inspect.Parameters.Add(tableParam);
                var columnParam = inspect.CreateParameter();
                columnParam.ParameterName = "@columnName";
                columnParam.Value = columnName;
                inspect.Parameters.Add(columnParam);

                var dataType = Convert.ToString(inspect.ExecuteScalar())?.Trim().ToLowerInvariant();
                if (string.IsNullOrWhiteSpace(dataType))
                {
                    using var add = conn.CreateCommand();
                    add.CommandText = $"ALTER TABLE `{tableName.Replace("`", "``")}` ADD COLUMN `{columnName.Replace("`", "``")}` {columnDefinition};";
                    add.ExecuteNonQuery();
                    return;
                }

                if (dataType is "char" or "varchar" or "tinytext" or "text" or "mediumtext" or "longtext")
                {
                    return;
                }

                using var alter = conn.CreateCommand();
                alter.CommandText = $"ALTER TABLE `{tableName}` MODIFY COLUMN `{columnName}` {columnDefinition};";
                alter.ExecuteNonQuery();
            }
            finally
            {
                if (shouldClose)
                    conn.Close();
            }
        }

        private int CountSessionUploadRows(string tableName, int sessionId, int uploadId)
        {
            if (sessionId <= 0 || uploadId <= 0)
                return 0;

            using var cmd = db.Database.GetDbConnection().CreateCommand();
            cmd.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
            cmd.CommandText = $"SELECT COUNT(*) FROM `{tableName}` WHERE session_id = @sessionId AND tbl_upload_id = @uploadId;";
            AddDiagnosticParam(cmd, "@sessionId", sessionId);
            AddDiagnosticParam(cmd, "@uploadId", uploadId);
            var result = cmd.ExecuteScalar();
            return result == null || result == DBNull.Value
                ? 0
                : Convert.ToInt32(result, CultureInfo.InvariantCulture);
        }

        private void UpdateSessionDiagnosticFlags(int sessionId, bool hasL3, bool hasEvent)
        {
            using var cmd = db.Database.GetDbConnection().CreateCommand();
            cmd.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
            cmd.CommandText = @"
                UPDATE tbl_session
                SET `l3` = CASE WHEN @hasL3 THEN TRUE ELSE `l3` END,
                    `event` = CASE WHEN @hasEvent THEN TRUE ELSE `event` END
                WHERE id = @sessionId;";
            AddDiagnosticParam(cmd, "@hasL3", hasL3);
            AddDiagnosticParam(cmd, "@hasEvent", hasEvent);
            AddDiagnosticParam(cmd, "@sessionId", sessionId);
            cmd.ExecuteNonQuery();
        }

        private void UpsertL3EventHistory(int projectId, int uploadId, int sessionId, string originalFileName, int l3Rows, int eventRows, int uploadedByUserId, string? remarks)
        {
            var resolvedUserId = uploadedByUserId > 0 ? uploadedByUserId : cf.UserId;
            if (resolvedUserId <= 0 || uploadId <= 0 || sessionId <= 0)
                return;

            using (var delete = db.Database.GetDbConnection().CreateCommand())
            {
                delete.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
                delete.CommandText = "DELETE FROM tbl_l3_event_history WHERE tbl_upload_id = @uploadId AND session_id = @sessionId;";
                AddDiagnosticParam(delete, "@uploadId", uploadId);
                AddDiagnosticParam(delete, "@sessionId", sessionId);
                delete.ExecuteNonQuery();
            }

            using var cmd = db.Database.GetDbConnection().CreateCommand();
            cmd.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
            cmd.CommandText = @"
                INSERT INTO tbl_l3_event_history
                    (project_id, tbl_upload_id, session_id, original_file_name, l3_rows, events_rows, remarks, uploaded_by, status)
                VALUES
                    (@projectId, @uploadId, @sessionId, @originalFileName, @l3Rows, @eventRows, @remarks, @uploadedBy, 1);";
            AddDiagnosticParam(cmd, "@projectId", projectId > 0 ? projectId : DBNull.Value);
            AddDiagnosticParam(cmd, "@uploadId", uploadId);
            AddDiagnosticParam(cmd, "@sessionId", sessionId);
            AddDiagnosticParam(cmd, "@originalFileName", Path.GetFileName(originalFileName));
            AddDiagnosticParam(cmd, "@l3Rows", l3Rows);
            AddDiagnosticParam(cmd, "@eventRows", eventRows);
            AddDiagnosticParam(cmd, "@remarks", string.IsNullOrWhiteSpace(remarks) ? DBNull.Value : remarks.Trim());
            AddDiagnosticParam(cmd, "@uploadedBy", resolvedUserId);
            cmd.ExecuteNonQuery();
        }

        private void EnsureSitePredictionUploadColumns()
        {
            EnsureVarcharColumn("site_prediction", "cell_id", "VARCHAR(64) NULL");
            EnsureVarcharColumn("site_prediction_optimized", "cell_id", "VARCHAR(64) NULL");
            EnsureVarcharColumn("site_prediction", "site", "VARCHAR(255) NULL");
            EnsureVarcharColumn("site_prediction_optimized", "site", "VARCHAR(255) NULL");
            EnsureVarcharColumn("site_prediction", "site_name", "VARCHAR(255) NULL");
            EnsureVarcharColumn("site_prediction_optimized", "site_name", "VARCHAR(255) NULL");
            EnsureVarcharColumn("site_prediction", "band", "VARCHAR(50) NULL");
            EnsureVarcharColumn("site_prediction_optimized", "band", "VARCHAR(50) NULL");

            var textColumns = new[]
            {
                "Timestamp",
                "SourceIP",
                "DestinationIP",
                "SourcePort",
                "DestinationPort",
                "Protocol",
                "PacketSize",
                "Flags",
                "TimeToLive",
                "Length",
                "Info",
                "Battery",
                "Network",
                "dls",
                "uls",
                "total_rx_kb",
                "total_tx_kb",
                "HotSpot",
                "Apps",
                "MOS",
                "RSRP",
                "RSRQ",
                "SINR",
                "cluster",
                "technology"
            };

            foreach (var column in textColumns)
            {
                EnsureTextColumn("site_prediction", column);
                EnsureTextColumn("site_prediction_optimized", column);
            }
        }

        private void EnsureColumn(string tableName, string columnName, string columnDefinition)
        {
            var conn = db.Database.GetDbConnection();
            var shouldClose = conn.State != ConnectionState.Open;
            if (shouldClose)
                conn.Open();

            try
            {
                using var exists = conn.CreateCommand();
                exists.CommandText = @"
                    SELECT COUNT(*)
                    FROM information_schema.columns
                    WHERE table_schema = DATABASE()
                      AND table_name = @tableName
                      AND column_name = @columnName;";
                var tableParam = exists.CreateParameter();
                tableParam.ParameterName = "@tableName";
                tableParam.Value = tableName;
                exists.Parameters.Add(tableParam);
                var columnParam = exists.CreateParameter();
                columnParam.ParameterName = "@columnName";
                columnParam.Value = columnName;
                exists.Parameters.Add(columnParam);

                var count = Convert.ToInt32(exists.ExecuteScalar(), CultureInfo.InvariantCulture);
                if (count > 0) return;

                using var alter = conn.CreateCommand();
                alter.CommandText = $"ALTER TABLE `{tableName.Replace("`", "``")}` ADD COLUMN `{columnName.Replace("`", "``")}` {columnDefinition};";
                alter.ExecuteNonQuery();
            }
            finally
            {
                if (shouldClose)
                    conn.Close();
            }
        }

        private static int? ParseNullableInt(string? value)
        {
            return ParsePositiveInt(value);
        }

        private static int? ParsePositiveInt(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            if (int.TryParse(value.Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed) && parsed > 0) return parsed;
            return null;
        }

        private static tbl_network_log_neighbour ToNeighbourLog(tbl_network_log source)
        {
            return new tbl_network_log_neighbour
            {
                primary = source.primary ?? "No",
                network_id = source.network_id,
                indoor_outdoor = source.indoor_outdoor,
                nodeb_id = source.nodeb_id,
                cell_id = source.cell_id,
                session_id = source.session_id ?? 0,
                timestamp = source.timestamp,
                lat = source.lat,
                lon = source.lon,
                altitude = source.altitude,
                battery = source.battery,
                dls = source.dls,
                uls = source.uls,
                call_state = source.call_state,
                hotspot = source.hotspot,
                apps = source.apps,
                num_cells = source.num_cells,
                network = source.network,
                m_mcc = source.m_mcc,
                m_mnc = source.m_mnc,
                m_alpha_long = source.m_alpha_long,
                m_alpha_short = source.m_alpha_short,
                mci = source.mci,
                pci = source.pci,
                tac = source.tac,
                earfcn = source.earfcn,
                rssi = source.rssi,
                rsrp = source.rsrp,
                rsrq = source.rsrq,
                sinr = source.sinr,
                total_rx_kb = source.total_rx_kb,
                total_tx_kb = source.total_tx_kb,
                mos = source.mos,
                jitter = source.jitter,
                latency = source.latency,
                packet_loss = source.packet_loss,
                dl_tpt = source.dl_tpt,
                ul_tpt = source.ul_tpt,
                volte_call = source.volte_call,
                band = source.band,
                cqi = source.cqi,
                bler = source.bler,
                primary_cell_info_1 = source.primary_cell_info_1,
                primary_cell_info_2 = source.primary_cell_info_2,
                all_neigbor_cell_info = source.all_neigbor_cell_info,
                image_path = source.image_path,
                polygon_id = source.polygon_id,
                tbl_sub_session_ps_id = source.tbl_sub_session_ps_id,
                tbl_sub_session_cs_id = source.tbl_sub_session_cs_id,
                extra_json = source.extra_json,
                Speed = source.Speed
            };
        }

        [NonAction]
        private void UpdateSessionBoundsFromLogs(int sessionId)
        {
            if (sessionId <= 0)
            {
                return;
            }

            var firstLog = db.tbl_network_log
                .AsNoTracking()
                .Where(row => row.session_id == sessionId && row.timestamp != null)
                .OrderBy(row => row.timestamp)
                .ThenBy(row => row.id)
                .Select(row => new { row.timestamp, row.lat, row.lon })
                .FirstOrDefault();

            var lastLog = db.tbl_network_log
                .AsNoTracking()
                .Where(row => row.session_id == sessionId && row.timestamp != null)
                .OrderByDescending(row => row.timestamp)
                .ThenByDescending(row => row.id)
                .Select(row => new { row.timestamp, row.lat, row.lon })
                .FirstOrDefault();

            if (firstLog == null || lastLog == null)
            {
                return;
            }

            var session = db.tbl_session.FirstOrDefault(row => row.id == sessionId);
            if (session == null)
            {
                return;
            }

            session.start_time = firstLog.timestamp;
            session.end_time = lastLog.timestamp;
            session.start_lat = firstLog.lat;
            session.start_lon = firstLog.lon;
            session.end_lat = lastLog.lat;
            session.end_lon = lastLog.lon;
            db.SaveChanges();
        }

        // Walks the exception chain looking for a MySQL transient error — lock wait
        // timeout (1205) or deadlock (1213) — that EF's retrying execution strategy
        // (EnableRetryOnFailure) is meant to recover from automatically. Those retries
        // only work if the exception actually reaches strategy.Execute(); catching and
        // swallowing it here (as the surrounding catch blocks otherwise do) defeats them.
        [NonAction]
        private static bool IsTransientDbException(Exception? ex)
        {
            while (ex != null)
            {
                if (ex is MySqlException mysqlEx &&
                    (mysqlEx.IsTransient || mysqlEx.Number == 1205 || mysqlEx.Number == 1213))
                {
                    return true;
                }
                ex = ex.InnerException;
            }
            return false;
        }

        [NonAction]
        private static string GetProcessingExceptionMessage(Exception ex)
        {
            var mysqlEx = FindMySqlException(ex);
            if (mysqlEx != null)
            {
                return mysqlEx.Number switch
                {
                    1205 => "Database lock wait timeout exceeded while saving network logs. Another upload or long-running map/database operation is holding the same rows; please retry after it finishes.",
                    1213 => "Database deadlock detected while saving network logs. Please retry the upload.",
                    1040 => "Database has too many active connections. Please retry after current operations finish.",
                    1153 => "Database packet size limit was exceeded while saving uploaded data.",
                    2006 => "Database connection was lost while saving uploaded data. Please retry the upload.",
                    2013 => "Database connection timed out while saving uploaded data. Please retry the upload.",
                    _ => SafeException.GetInnermost(ex)
                };
            }

            return SafeException.GetInnermost(ex);
        }

        [NonAction]
        private static MySqlException? FindMySqlException(Exception? ex)
        {
            while (ex != null)
            {
                if (ex is MySqlException mysqlEx)
                {
                    return mysqlEx;
                }

                ex = ex.InnerException;
            }

            return null;
        }

        [NonAction]
        private void Apply5GAlphaAndBandFillRules(int sessionId)
        {
            if (sessionId <= 0)
            {
                return;
            }

            var needs5GFill = db.tbl_network_log
                .AsNoTracking()
                .Any(row =>
                    row.session_id == sessionId &&
                    row.network != null &&
                    row.network.Contains("5G") &&
                    (
                        row.m_alpha_long == null ||
                        row.m_alpha_long.Trim() == "" ||
                        row.m_alpha_long.Trim().ToUpper() == "NA" ||
                        row.m_alpha_short == null ||
                        row.m_alpha_short.Trim() == "" ||
                        row.m_alpha_short.Trim().ToUpper() == "NA" ||
                        row.band == null ||
                        row.band.Trim() == "" ||
                        row.band.Trim().ToUpper() == "NA"
                    ));

            if (!needs5GFill)
            {
                return;
            }

            // Fill missing 5G operator fields from rows at the same coordinates,
            // preferring the nearest previous row and falling back to the next row.
            db.Database.ExecuteSqlInterpolated($@"
WITH normalized AS (
    SELECT
        id,
        session_id,
        lat,
        lon,
        network,
        m_alpha_long,
        m_alpha_short,
        band,
        CASE
            WHEN UPPER(TRIM(COALESCE(network, ''))) LIKE '%5G%' THEN '5G'
            WHEN UPPER(TRIM(COALESCE(network, ''))) = '4G(LTE-ANCHOR NSA)' THEN '4G(LTE-ANCHOR NSA)'
            WHEN UPPER(TRIM(COALESCE(network, ''))) LIKE '%4G%' THEN '4G'
            WHEN UPPER(TRIM(COALESCE(network, ''))) LIKE '%3G%' THEN '3G'
            WHEN UPPER(TRIM(COALESCE(network, ''))) LIKE '%2G%' THEN '2G'
            ELSE UPPER(TRIM(COALESCE(network, '')))
        END AS tech_key,
        CASE
            WHEN UPPER(TRIM(COALESCE(network, ''))) LIKE '%5G%' THEN 1
            ELSE 0
        END AS is_5g
    FROM tbl_network_log
    WHERE session_id = {sessionId}
),
prev_long AS (
    SELECT
        t.id AS target_id,
        s.m_alpha_long AS fill_value,
        ROW_NUMBER() OVER (PARTITION BY t.id ORDER BY s.id DESC) AS rn
    FROM normalized t
    JOIN normalized s
      ON s.session_id = t.session_id
     AND s.id < t.id
     AND s.lat <=> t.lat
     AND s.lon <=> t.lon
     AND s.tech_key = t.tech_key
    WHERE t.is_5g = 1
      AND (t.m_alpha_long IS NULL OR TRIM(t.m_alpha_long) = '' OR UPPER(TRIM(t.m_alpha_long)) = 'NA')
      AND s.m_alpha_long IS NOT NULL
      AND TRIM(s.m_alpha_long) <> ''
      AND UPPER(TRIM(s.m_alpha_long)) <> 'NA'
),
next_long AS (
    SELECT
        t.id AS target_id,
        s.m_alpha_long AS fill_value,
        ROW_NUMBER() OVER (PARTITION BY t.id ORDER BY s.id ASC) AS rn
    FROM normalized t
    JOIN normalized s
      ON s.session_id = t.session_id
     AND s.id > t.id
     AND s.lat <=> t.lat
     AND s.lon <=> t.lon
     AND s.tech_key = t.tech_key
    WHERE t.is_5g = 1
      AND (t.m_alpha_long IS NULL OR TRIM(t.m_alpha_long) = '' OR UPPER(TRIM(t.m_alpha_long)) = 'NA')
      AND s.m_alpha_long IS NOT NULL
      AND TRIM(s.m_alpha_long) <> ''
      AND UPPER(TRIM(s.m_alpha_long)) <> 'NA'
),
prev_short AS (
    SELECT
        t.id AS target_id,
        s.m_alpha_short AS fill_value,
        ROW_NUMBER() OVER (PARTITION BY t.id ORDER BY s.id DESC) AS rn
    FROM normalized t
    JOIN normalized s
      ON s.session_id = t.session_id
     AND s.id < t.id
     AND s.lat <=> t.lat
     AND s.lon <=> t.lon
     AND s.tech_key = t.tech_key
    WHERE t.is_5g = 1
      AND (t.m_alpha_short IS NULL OR TRIM(t.m_alpha_short) = '' OR UPPER(TRIM(t.m_alpha_short)) = 'NA')
      AND s.m_alpha_short IS NOT NULL
      AND TRIM(s.m_alpha_short) <> ''
      AND UPPER(TRIM(s.m_alpha_short)) <> 'NA'
),
next_short AS (
    SELECT
        t.id AS target_id,
        s.m_alpha_short AS fill_value,
        ROW_NUMBER() OVER (PARTITION BY t.id ORDER BY s.id ASC) AS rn
    FROM normalized t
    JOIN normalized s
      ON s.session_id = t.session_id
     AND s.id > t.id
     AND s.lat <=> t.lat
     AND s.lon <=> t.lon
     AND s.tech_key = t.tech_key
    WHERE t.is_5g = 1
      AND (t.m_alpha_short IS NULL OR TRIM(t.m_alpha_short) = '' OR UPPER(TRIM(t.m_alpha_short)) = 'NA')
      AND s.m_alpha_short IS NOT NULL
      AND TRIM(s.m_alpha_short) <> ''
      AND UPPER(TRIM(s.m_alpha_short)) <> 'NA'
),
chosen AS (
    SELECT
        t.id,
        COALESCE(pl.fill_value, nl.fill_value) AS fill_long,
        COALESCE(ps.fill_value, ns.fill_value) AS fill_short
    FROM normalized t
    LEFT JOIN prev_long pl
        ON pl.target_id = t.id AND pl.rn = 1
    LEFT JOIN next_long nl
        ON nl.target_id = t.id AND nl.rn = 1
    LEFT JOIN prev_short ps
        ON ps.target_id = t.id AND ps.rn = 1
    LEFT JOIN next_short ns
        ON ns.target_id = t.id AND ns.rn = 1
    WHERE t.is_5g = 1
)
UPDATE tbl_network_log dst
JOIN chosen c
  ON c.id = dst.id
SET
    dst.m_alpha_long = CASE
        WHEN dst.m_alpha_long IS NULL OR TRIM(dst.m_alpha_long) = '' OR UPPER(TRIM(dst.m_alpha_long)) = 'NA'
            THEN COALESCE(c.fill_long, dst.m_alpha_long)
        ELSE dst.m_alpha_long
    END,
    dst.m_alpha_short = CASE
        WHEN dst.m_alpha_short IS NULL OR TRIM(dst.m_alpha_short) = '' OR UPPER(TRIM(dst.m_alpha_short)) = 'NA'
            THEN COALESCE(c.fill_short, dst.m_alpha_short)
        ELSE dst.m_alpha_short
    END,
    dst.band = CASE
        WHEN dst.network IS NOT NULL
         AND UPPER(TRIM(dst.network)) LIKE '%5G%'
         AND (dst.band IS NULL OR TRIM(dst.band) = '' OR UPPER(TRIM(dst.band)) = 'NA')
            THEN 'nr'
        ELSE dst.band
    END
WHERE dst.session_id = {sessionId}
  AND dst.network IS NOT NULL
  AND UPPER(TRIM(dst.network)) LIKE '%5G%';");
        }
        // =====================================================================
        // Process: CTR Prediction (fileType=2)
        // =====================================================================
        [NonAction]
        public bool ProcessCtrPredictionSheet(string filePath, int ExcelID, int projectId, ref int rowInserted, ref int rowUpdated, out List<string> errorList)
        {
            bool isColValValid = true;
            errorList = new();

            using var reader = new StreamReader(filePath, Encoding.UTF8);
            var config = CreateLenientCsvConfiguration();
            using var csv = new CsvReader(reader, config);

            string[] expectedHeaders = "latitude,longitude,RSRP,RSRQ,SINR,ServingCell,azimuth,tx_power,height,band,earfcn,reference_signal_power,PCI,Mtilt,Etilt"
                .Split(',').Select(a => a.Trim()).ToArray();

            string missingHeaders;
            if (!ValidateCsvHeadersStrict(filePath, expectedHeaders, out missingHeaders))
            {
                errorList.Add("invalid file:- '" + missingHeaders + "' columns are missing");
                return false;
            }

	            var records = csv.GetRecords<PredictionDtatModel>().ToList();
	            if (records.Count == 0) return true;

	            try
	            {
	                foreach (var row in records)
                {
                    var obj = new tbl_prediction_data
                    {
                        tbl_project_id = projectId,
                        lat = ParseFloat(row.latitude),
                        lon = ParseFloat(row.longitude),
                        rsrp = ParseFloat(row.RSRP),
                        rsrq = ParseFloat(row.RSRQ),
                        sinr = ParseFloat(row.SINR),
                        serving_cell = row.ServingCell,
                        azimuth = row.azimuth,
                        tx_power = row.tx_power,
                        height = row.height,
                        band = row.band,
                        earfcn = row.earfcn,
                        reference_signal_power = row.reference_signal_power,
                        pci = row.PCI,
                        mtilt = row.Mtilt,
                        etilt = row.Etilt
                    };

                    if (obj.id > 0) db.Entry(obj).State = EntityState.Modified;
                    else db.tbl_prediction_data.Add(obj);

                    rowInserted++;
	                }

	                db.SaveChanges();
	            }
	            catch (Exception)
	            {
	                foreach (var e in db.ChangeTracker.Entries().Where(e => e.State is EntityState.Added or EntityState.Modified)){
	                    e.State = EntityState.Detached;
	                }
                errorList.Add($"General error: An internal server error occurred.");
                return false;
            }

            return isColValValid;
        }

        // =====================================================================
        // Process: Site Prediction (fileType=15)
        // =====================================================================
        [NonAction]
public bool ProcessSitePredictionSheet(
    string filePath,
    int ExcelID,
    int projectId,
    ref int rowInserted,
    ref int rowUpdated,
    out List<string> errorList,
    List<string> uploadedSuccessSheetList)
{
    bool isColValValid = true;
    errorList = new();
    string fileName = Path.GetFileName(filePath);

    try
    {
        var headerError = SiteCsvSchema.ValidateFile(filePath);
        if (headerError != null)
        {
            errorList.Add($"{fileName}: {headerError}");
            return false;
        }

        EnsureSitePredictionUploadColumns();

        using var reader = new StreamReader(filePath, Encoding.UTF8);
        var config = CreateLenientCsvConfiguration();
        config.PrepareHeaderForMatch = args => SiteCsvSchema.NormalizeHeader(args.Header);
        using var csv = new CsvReader(reader, config);

	        var records = csv.GetRecords<SitePredictionCsvModel>().ToList();
	        if (records.Count == 0)
	        {
	            return true; // no data rows
	        }

	        try
	        {
	            int rowIndex = 1;
                int rowsInsertedForThisFile = 0;

            foreach (var row in records)
            {
                var temp = new site_prediction
                {
                    earfcn = TryInt(row.earfcn),
                    band = NormalizeSitePredictionBand(row.band, row.Technology),
                    frequency = row.frequency
                };

                var obj = new site_prediction
                {
                    tbl_project_id = projectId,
                    tbl_upload_id = ExcelID,

                    site = string.IsNullOrWhiteSpace(row.site) ? null : row.site.Trim(),
                    site_name = string.IsNullOrWhiteSpace(row.site_name) ? null : row.site_name.Trim(),
                    sector = row.sector,

                    cell_id = string.IsNullOrWhiteSpace(row.cell_id) ? null : row.cell_id.Trim(),

                    longitude = TryDouble(row.longitude),
                    latitude = TryDouble(row.latitude),

                    tac = TryInt(row.tac),
                    pci = TryInt(row.pci),
                    azimuth = TryInt(row.azimuth),

                    height = TryInt(row.height),
                    bw = TryInt(row.bw),
                    m_tilt = TryInt(row.m_tilt),
                    e_tilt = TryInt(row.e_tilt),

                    maximum_transmission_power_of_resource =
                        TryDouble(row.maximum_transmission_power_of_resource),
                    real_transmit_power_of_resource =
                        TryDouble(row.real_transmit_power_of_resource),
                    reference_signal_power =
                        TryDouble(row.reference_signal_power),

                    frequency = row.frequency,
                    band      = NormalizeSitePredictionBand(row.band, row.Technology),

                    earfcn                  = TryInt(row.earfcn),

                    // existing network log fields you were already storing
                    Timestamp       = row.Timestamp,
                    SourceIP        = row.SourceIP,
                    DestinationIP   = row.DestinationIP,
                    SourcePort      = row.SourcePort,
                    DestinationPort = row.DestinationPort,
                    Protocol        = row.Protocol,
                    PacketSize      = row.PacketSize,
                    Flags           = row.Flags,
                    TimeToLive      = row.TimeToLive,
                    Length          = row.Length,
                    Info            = row.Info,

                    // extra phone metrics stored (optional; you can drop these if not needed in DB)
                    Battery         = row.Battery,
                    Network         = row.Network,
                    dls             = row.dls,
                    uls             = row.uls,
                    total_rx_kb     = row.total_rx_kb,
                    total_tx_kb     = row.total_tx_kb,
                    HotSpot         = row.HotSpot,
                    Apps            = row.Apps,
                    MOS             = row.MOS,
                    RSRP            = row.RSRP,
                    RSRQ            = row.RSRQ,
                    SINR            = row.SINR,

                    // cluster / technology
                    cluster    = string.IsNullOrWhiteSpace(row.cluster) ? ResolveOperator(temp) : row.cluster,
                    technology = row.Technology
                };

                if (obj.latitude == null || obj.longitude == null)
                {
                    errorList.Add($"Row {rowIndex}: Skipped because Latitude/Longitude is missing or invalid.");
                    rowIndex++;
                    continue;
                }

                db.Set<site_prediction>().Add(obj);
                rowInserted++;
                rowsInsertedForThisFile++;
                rowIndex++;
            }

	            if (rowsInsertedForThisFile > 0)
	            {
	                db.SaveChanges();
	                uploadedSuccessSheetList.Add(fileName);
	            }
	            else
	            {
                    isColValValid = false;
                    if (errorList.Count == 0)
                        errorList.Add($"{fileName}: No valid rows found to store.");

	                foreach (var e in db.ChangeTracker.Entries()
	                             .Where(e => e.State is EntityState.Added or EntityState.Modified))
	                {
                    e.State = EntityState.Detached;
                }
            }
	        }
	        catch (Exception)
	        {
	            foreach (var e in db.ChangeTracker.Entries()
	                         .Where(e => e.State is EntityState.Added or EntityState.Modified))
	            {
                e.State = EntityState.Detached;
            }

            errorList.Add($"{fileName} General error: An internal server error occurred.");
            return false;
        }
    }
    catch (Exception)
    {
        errorList.Add($"{fileName} General error: An internal server error occurred.");
        return false;
    }

    return isColValValid;
}

        // =====================================================================
        // Polygons (stub)
        // =====================================================================
        [NonAction]
        public bool ProcessPredictionPloygonJson(string filePath, int ExcelID, int projectId, ref int rowInserted, ref int rowUpdated, out List<string> errorList)
        {
            bool isColValValid = true;
            errorList = new();

            if (!IsValidJson(filePath))
            {
                errorList.Add("invalid file:- '" + Path.GetFileName(filePath));
                return false;
            }

	            string json = System.IO.File.ReadAllText(filePath);
	            var geoJson = JsonConvert.DeserializeObject<dynamic>(json);
	            if (geoJson == null) return true;

	            try
	            {
	                // TODO: polygon processing (left intentionally)
	            }
	            catch (Exception ex)
	            {
	                errorList.Add($"General error: {(SafeException.GetInnermost(ex))}");
	                return false;
	            }

            return isColValValid;
        }

        // =====================================================================
        // CSV / parsing helpers
        // =====================================================================
        [NonAction]
        public DataTable ReadCsvManual(string filePath)
        {
            var dt = new DataTable();

            var lines = System.IO.File.ReadAllLines(filePath);
            if (lines.Length == 0) return dt;

            var headers = lines[0].Split(',');
            foreach (var header in headers) dt.Columns.Add(header.Trim());

            for (int i = 1; i < lines.Length; i++)
            {
                var values = lines[i].Split(',');
                var row = dt.NewRow();
                for (int j = 0; j < headers.Length && j < values.Length; j++)
                    row[j] = values[j].Trim();
                dt.Rows.Add(row);
            }

            return dt;
        }

        private float? ValidParseFloat(string? value, out bool isValid)
        {
            isValid = false;
            if (IsNullLikeCell(value))
            {
                isValid = true;
                return null;
            }
            if (float.TryParse(value, NumberStyles.Any, CultureInfo.InvariantCulture, out float result) &&
                !float.IsNaN(result) && !float.IsInfinity(result))
            {
                isValid = true;
                if (result == 2147483647) { isValid = false; return null; }
                return result;
            }
            return null;
        }

        private static int? TryInt(string? v) => int.TryParse(v, NumberStyles.Any, CultureInfo.InvariantCulture, out var x) ? x : (int?)null;
        private static double? TryDouble(string? v) => double.TryParse(v, NumberStyles.Any, CultureInfo.InvariantCulture, out var x) ? x : (double?)null;
        private static int? ParseCompositeCellId(string? value)
        {
            var direct = TryInt(value);
            if (direct.HasValue) return direct;

            var raw = (value ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(raw)) return null;

            var parts = raw.Split('_', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 0) return null;

            var suffix = parts[^1];
            return TryInt(suffix);
        }

        private static bool IsNullLikeCell(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return true;

            var normalized = value.Trim();
            return normalized.Equals("NULL", StringComparison.OrdinalIgnoreCase)
                || normalized.Equals("NA", StringComparison.OrdinalIgnoreCase)
                || normalized.Equals("N/A", StringComparison.OrdinalIgnoreCase)
                || normalized.Equals("NIL", StringComparison.OrdinalIgnoreCase)
                || normalized.Equals("-", StringComparison.OrdinalIgnoreCase);
        }

        private float? ParseFloat(string? value) => !IsNullLikeCell(value) && float.TryParse(value, NumberStyles.Any, CultureInfo.InvariantCulture, out var r) ? r : (float?)null;
        private double? ParseDouble(string? value) => !IsNullLikeCell(value) && double.TryParse(value, NumberStyles.Any, CultureInfo.InvariantCulture, out var r) ? r : (double?)null;
        private int? ParseInt(string? value) => !IsNullLikeCell(value) && int.TryParse(value, NumberStyles.Any, CultureInfo.InvariantCulture, out var r) ? r : (int?)null;
        private long? ParseLong(string? value) => !IsNullLikeCell(value) && long.TryParse(value, NumberStyles.Any, CultureInfo.InvariantCulture, out var r) ? r : (long?)null;
        private DateTime? ParseDateTime(string? value) => DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var r) ? r : (DateTime?)null;

        [NonAction]
        public string readDateFromExcel(string val, int ExcelID, string Row_no)
        {
            string correcteddate = val;
            if (val != "" && !val.ToLower().Equals("nil") && !val.ToLower().Equals("na") && !val.ToLower().Equals("-") && !val.ToLower().Contains("for") && !val.ToLower().Contains("the") && !val.ToLower().Contains("yet") && !val.ToLower().Contains("not") && !val.ToLower().Contains("vacancy"))
            {
                try
                {
                    double d = double.Parse(val, CultureInfo.InvariantCulture);
                    DateTime conv = DateTime.FromOADate(d);
                    correcteddate = conv.ToString("dd-MM-yyyy");
                }
                catch (Exception)
                {
                    if (DateTime.TryParseExact(val, "dd/MMM/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt) ||
                        DateTime.TryParseExact(val, "dd MMM yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out dt) ||
                        DateTime.TryParseExact(val, "dd MMM yy", CultureInfo.InvariantCulture, DateTimeStyles.None, out dt) ||
                        DateTime.TryParseExact(val, "d MMM yy", CultureInfo.InvariantCulture, DateTimeStyles.None, out dt) ||
                        DateTime.TryParseExact(val, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out dt))
                    {
                        correcteddate = dt.ToString("dd-MM-yyyy");
                    }
                    else if (val.Contains("-") || val.Contains("/"))
                    {
                        string[] arr = val.Contains("-") ? val.Split('-') : val.Split('/');
                        if (arr.Length == 3)
                        {
                            int dd = Convert.ToInt32(arr[0], CultureInfo.InvariantCulture);
                            int mm;
                            if (!int.TryParse(arr[1], NumberStyles.Any, CultureInfo.InvariantCulture, out mm))
                            {
                                string t = arr[1].Trim();
                                mm = t.Length == 3 ? getMonth(t) : getMonth1(t);
                            }
                            int yy = Convert.ToInt32(arr[2], CultureInfo.InvariantCulture);
                            if (arr[2].Length == 2) yy = Convert.ToInt32("20" + arr[2], CultureInfo.InvariantCulture);
                            if (mm > 12) { int t2 = dd; dd = mm; mm = t2; }
                            correcteddate = $"{dd:00}-{mm:00}-{yy}";
                        }
                    }
                    else if (val.Contains("."))
                    {
                        string[] arr = val.Split('.');
                        if (arr.Length == 3)
                        {
                            int dd = Convert.ToInt32(arr[0], CultureInfo.InvariantCulture);
                            int mm = Convert.ToInt32(arr[1], CultureInfo.InvariantCulture);
                            int yy = Convert.ToInt32(arr[2], CultureInfo.InvariantCulture);
                            correcteddate = $"{dd:00}-{mm:00}-{yy}";
                        }
                    }
                    else if (val.Contains("th") || val.Contains("rd"))
                    {
                        string[] arr = val.Contains("th")
                            ? val.Split(new string[] { "th" }, StringSplitOptions.None)
                            : val.Split(new string[] { "rd" }, StringSplitOptions.None);

                        if (arr.Length == 2)
                        {
                            int dd = Convert.ToInt32(arr[0], CultureInfo.InvariantCulture);
                            string mmyy = arr[1];
                            if (mmyy.Contains(","))
                            {
                                string[] arr1 = mmyy.Split(',');
                                int mm = int.TryParse(arr1[0], NumberStyles.Any, CultureInfo.InvariantCulture, out var tmp) ? tmp : getMonth(arr1[0]);
                                int yy = Convert.ToInt32(arr1[1], CultureInfo.InvariantCulture);
                                correcteddate = $"{dd}-{mm:00}-{yy}";
                            }
                        }
                    }
                }
            }
            return correcteddate;
        }

        private int getMonth(string t)
        {
            t = t.ToLower().Trim();
            return t switch
            {
                "jan" => 1, "feb" => 2, "mar" => 3, "apr" => 4, "may" => 5, "jun" => 6,
                "jul" => 7, "aug" => 8, "sep" => 9, "oct" => 10, "nov" => 11, "dec" => 12,
                _ => 0
            };
        }

        private int getMonth1(string t)
        {
            t = t.ToLower().Trim();
            return t switch
            {
                "january" => 1, "february" => 2, "march" => 3, "april" => 4, "may" => 5, "june" => 6,
                "july" => 7, "august" => 8, "september" => 9, "october" => 10, "november" => 11, "december" => 12,
                _ => 0
            };
        }

        // =====================================================================
        // Operator inference (NEW)
        // =====================================================================
        private static readonly Dictionary<int, string> EarToOp = new()
        {
            //  adjust per your circle/data
            { 315,   "airtel" }, // LTE B1 sample from your data
            { 39150, "jio"    }, // LTE B40 (2300) — change if Airtel in your circle
            { 3676,  "vi"     }, // LTE B8 (900) — adjust if needed
            // { <earfcn>, "operator" },
        };

        private static readonly Dictionary<int, string> BandToOp = new()
        {
            // conservative defaults — tune to your circle
            { 1,  "airtel" },
            { 3,  "airtel" },
            { 5,  "jio"    },
            { 8,  "vi"     },
            { 28, "jio"    }, // 700
            { 40, "jio"    }, // 2300
            { 41, "airtel" },
            { 78, "jio"    }, // 3.5 GHz NR
        };

        private static string? NormalizeOperator(string? s)
        {
            s = s?.Trim().ToLowerInvariant() ?? "";
            if (s.Contains("airtel") || s.Contains("bharti")) return "airtel";
            if (s.Contains("jio")    || s.Contains("reliance")) return "jio";
            if (s == "vi" || s.Contains("vodafone") || s.Contains("idea")) return "vi";
            if (s.Contains("bsnl")) return "bsnl";
            return string.IsNullOrWhiteSpace(s) ? null : s;
        }

        private static string? ResolveOperator(site_prediction r)
        {
            // 1) If cluster text already has operator letters, normalize and return.
            if (!string.IsNullOrWhiteSpace(r.cluster) && r.cluster.Any(char.IsLetter))
                return NormalizeOperator(r.cluster);

            // 2) Try by EARFCN/NARFCN mapping
            if (r.earfcn.HasValue && EarToOp.TryGetValue(r.earfcn.Value, out var opByEar))
                return opByEar;

            // 3) Try by Band mapping
            var bandNumber = ParseBandNumber(r.band);
            if (bandNumber.HasValue && BandToOp.TryGetValue(bandNumber.Value, out var opByBand))
                return opByBand;

            // 4) Fallback from frequency string
            var f = r.frequency?.ToLowerInvariant() ?? "";
            if (f.Contains("2300")) return "jio";     // adjust if Airtel 2300 in your circle
            if (f.Contains("1800")) return "airtel";
            if (f.Contains("900"))  return "vi";
            if (f.Contains("700"))  return "jio";
            if (f.Contains("3300") || f.Contains("3500")) return "jio"; // n78

            // Unknown
            return null;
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

        private static int? ParseBandNumber(string? value)
        {
            var match = Regex.Match(value ?? string.Empty, @"\d+", RegexOptions.CultureInvariant);
            return match.Success && int.TryParse(match.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
                ? number
                : null;
        }
    }
}

