using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Data.Common;
using System.Net.Http;
using System.Net.Mail;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using SkiaSharp;
using SignalTracker.Models;
using SignalTracker.Services;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SignalTracker.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    [Authorize]
    public partial class ExcelReportController : ControllerBase
    {
        private const string ImageBaseUrl = "https://apistracer.vinfocom.co.in/uploaded_images";
        private static readonly HashSet<string> UniqueValueHeaders = new(StringComparer.OrdinalIgnoreCase)
        {
            "PCI", "NODEB_ID", "CELL_ID", "CI", "CELLID", "CID", "EARFCN"
        };

        private static bool IsUniqueValueHeader(string? header) =>
            !string.IsNullOrWhiteSpace(header) && UniqueValueHeaders.Contains(header.Trim());

        private static bool RowHasImageName(WalkTestLogRow r, string? headerUpper = null)
        {
            if (!string.IsNullOrWhiteSpace(r.RawImageName))
                return true;

            if (r.MetricColors != null && r.MetricColors.Count > 0)
                return true;

            return false;
        }

        private static List<string> GetUniqueValuesForHeader(List<WalkTestLogRow> rows, string header, bool filterByImageName = true)
        {
            var headerUpper = (header ?? "").ToUpperInvariant().Trim();

            List<WalkTestLogRow> targetRows;
            if (filterByImageName)
            {
                var validImageRows = rows.Where(r => RowHasImageName(r, headerUpper)).ToList();
                targetRows = validImageRows.Count > 0 ? validImageRows : rows;
            }
            else
            {
                targetRows = rows;
            }

            IEnumerable<string?> rawValues = headerUpper switch
            {
                "PCI"      => targetRows.Select(r => r.Pci),
                "NODEB_ID" => targetRows.Select(r => r.NodeBId),
                "CELL_ID" or "CI" or "CELLID" or "CID" => targetRows.Select(r => r.CellId),
                "EARFCN"   => targetRows.Select(r => r.Earfcn),
                _          => Enumerable.Empty<string?>()
            };

            var list = rawValues
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Select(v => v!.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (headerUpper == "EARFCN")
            {
                list = list.Where(v => v != "0" && v != "-1").ToList();
            }

            return list
                .OrderBy(v => double.TryParse(v, NumberStyles.Any, CultureInfo.InvariantCulture, out var n) ? n : double.MaxValue)
                .ThenBy(v => v, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static readonly string[] ImageHeaders =
        {
            "BAND", "RSRP", "RSRQ", "SINR", "DL_THPT", "UL_THPT", "CI",
            "EARFCN", "LTE_BLER", "PCI", "NODEB_ID", "PUSCH_TX"
        };

        private readonly ApplicationDbContext _db;
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly UserScopeService _userScope;
        private readonly ExcelReportDeliveryService _reportDelivery;
        private readonly ILogger<ExcelReportController> _logger;
        private readonly IServiceScopeFactory _scopeFactory;

        public ExcelReportController(ApplicationDbContext db, IHttpClientFactory httpClientFactory,
            UserScopeService userScope, ExcelReportDeliveryService reportDelivery,
            ILogger<ExcelReportController> logger, IServiceScopeFactory scopeFactory)
        {
            _db = db;
            _httpClientFactory = httpClientFactory;
            _userScope = userScope;
            _reportDelivery = reportDelivery;
            _logger = logger;
            _scopeFactory = scopeFactory;
        }


        private static IActionResult InvalidZipUpload(string fileName)
        {
            return new BadRequestObjectResult(new
            {
                Message = $"'{fileName}' is not a valid ZIP log file. Please upload the original exported .zip file, not an extracted folder, CSV, XLSX, or partial download."
            });
        }

        private static async Task<string> SaveUploadToTempFileAsync(IFormFile upload, CancellationToken ct)
        {
            var tempPath = Path.Combine(Path.GetTempPath(), $"signaltracker-report-{Guid.NewGuid():N}.zip");
            await using var output = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 128 * 1024,
                useAsync: true);

            await upload.CopyToAsync(output, ct);
            return tempPath;
        }

        [HttpGet("Generate")]
        [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("Report")]
        public Task<IActionResult> GenerateFromQuery(
            [FromQuery] int projectId,
            [FromQuery] string? sessionIds = null,
            [FromQuery] string? provider = null,
            [FromQuery] string? networkType = null,
            [FromQuery] DateTime? startDate = null,
            [FromQuery] DateTime? endDate = null,
            [FromQuery] int? limit = null,
            [FromQuery] string? reportMode = null,
            [FromQuery] string? sheetMode = null,
            [FromQuery] string? mode = null,
            [FromQuery] string? earfcnMode = null,
            [FromQuery] bool? earfcnWise = null)
        {
            var request = new WalkTestExcelReportRequest
            {
                ProjectId = projectId,
                SessionIds = ParseSessionIds(sessionIds),
                Provider = provider,
                NetworkType = networkType,
                StartDate = startDate,
                EndDate = endDate,
                Limit = limit,
                ReportMode = reportMode ?? sheetMode ?? mode,
                EarfcnMode = earfcnMode,
                EarfcnWise = earfcnWise
            };

            return Generate(request);
        }

        private static string ResolveJobId(string? requestJobId, HttpRequest request)
        {
            if (!string.IsNullOrWhiteSpace(requestJobId))
                return requestJobId.Trim();

            if (request.HasFormContentType && request.Form.TryGetValue("jobId", out var formJobId) && !string.IsNullOrWhiteSpace(formJobId))
                return formJobId.ToString().Trim();

            if (request.Query.TryGetValue("jobId", out var queryJobId) && !string.IsNullOrWhiteSpace(queryJobId))
                return queryJobId.ToString().Trim();

            if (request.Headers.TryGetValue("X-Job-Id", out var headerJobId) && !string.IsNullOrWhiteSpace(headerJobId))
                return headerJobId.ToString().Trim();

            return Guid.NewGuid().ToString("N");
        }

        private static bool IsValidEmailAddress(string email)
        {
            try
            {
                var parsed = new MailAddress(email);
                return string.Equals(parsed.Address, email, StringComparison.OrdinalIgnoreCase);
            }
            catch (FormatException)
            {
                return false;
            }
        }

        [HttpGet("Progress/{jobId?}")]
        [AllowAnonymous]
        public IActionResult GetProgress([FromRoute] string? jobId, [FromQuery] string? queryJobId)
        {
            var id = !string.IsNullOrWhiteSpace(jobId) ? jobId : queryJobId;
            if (string.IsNullOrWhiteSpace(id))
                return BadRequest(new { Message = "JobId is required." });

            var item = ReportProgressTracker.Get(id);
            if (item == null)
            {
                return NotFound(new { JobId = id, Status = 0, Message = "Job not found or expired." });
            }

            return Ok(new
            {
                JobId = item.JobId,
                Progress = item.Progress,
                Stage = item.Stage,
                Status = item.Status,
                IsCompleted = item.IsCompleted,
                IsFailed = item.IsFailed,
                IsProcessing = item.IsProcessing,
                Error = item.Error,
                FileName = item.FileName,
                DownloadUrl = item.IsCompleted
                    ? item.ExternalDownloadUrl ?? (item.FileBytes != null || !string.IsNullOrWhiteSpace(item.DownloadPath)
                        ? $"/api/ExcelReport/Download/{item.JobId}" : null)
                    : null,
                CreatedAt = item.CreatedAt,
                UpdatedAt = item.UpdatedAt
            });
        }

        [HttpGet("ProgressStream/{jobId}")]
        [AllowAnonymous]
        public async Task GetProgressStream([FromRoute] string jobId, CancellationToken ct)
        {
            Response.ContentType = "text/event-stream";
            Response.Headers["Cache-Control"] = "no-cache";
            Response.Headers["X-Accel-Buffering"] = "no";

            if (string.IsNullOrWhiteSpace(jobId))
            {
                await Response.WriteAsync("event: error\ndata: {\"error\":\"JobId is required\"}\n\n", ct);
                return;
            }

            int lastReportedProgress = -1;
            string lastReportedStage = "";
            var startTime = DateTime.UtcNow;

            while (!ct.IsCancellationRequested && (DateTime.UtcNow - startTime).TotalMinutes < 30)
            {
                var item = ReportProgressTracker.Get(jobId);
                if (item != null)
                {
                    if (item.Progress != lastReportedProgress || item.Stage != lastReportedStage || item.IsCompleted || item.IsFailed)
                    {
                        lastReportedProgress = item.Progress;
                        lastReportedStage = item.Stage;

                        var payload = JsonSerializer.Serialize(new
                        {
                            JobId = item.JobId,
                            Progress = item.Progress,
                            Stage = item.Stage,
                            Status = item.Status,
                            IsCompleted = item.IsCompleted,
                            IsFailed = item.IsFailed,
                            IsProcessing = item.IsProcessing,
                            Error = item.Error,
                            FileName = item.FileName,
                            DownloadUrl = item.IsCompleted
                                ? item.ExternalDownloadUrl ?? (item.FileBytes != null || !string.IsNullOrWhiteSpace(item.DownloadPath)
                                    ? $"/api/ExcelReport/Download/{item.JobId}" : null)
                                : null
                        });

                        await Response.WriteAsync($"data: {payload}\n\n", ct);
                        await Response.Body.FlushAsync(ct);

                        if (item.IsCompleted || item.IsFailed)
                            break;
                    }
                }

                await Task.Delay(400, ct);
            }
        }

        [HttpGet("Download/{jobId}")]
        [AllowAnonymous]
        public IActionResult DownloadReport([FromRoute] string jobId)
        {
            if (string.IsNullOrWhiteSpace(jobId))
                return BadRequest(new { Message = "JobId is required." });

            var item = ReportProgressTracker.Get(jobId);
            if (item == null)
                return NotFound(new { Message = "Report not found or has expired." });

            if (!item.IsCompleted)
                return BadRequest(new { Message = "Report is not ready yet.", Status = item.Status, Progress = item.Progress });

            var filename = item.FileName ?? $"Walk_Test_Report_{jobId}.xlsx";

            if (item.FileBytes != null && item.FileBytes.Length > 0)
            {
                return File(item.FileBytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", filename);
            }

            if (!string.IsNullOrWhiteSpace(item.DownloadPath) && System.IO.File.Exists(item.DownloadPath))
            {
                var stream = new FileStream(item.DownloadPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                return File(stream, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", filename);
            }

            return NotFound(new { Message = "Report file could not be located." });
        }

        [HttpPost("Generate")]
        [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("Report")]
        public Task<IActionResult> Generate([FromBody] WalkTestExcelReportRequest request) => GenerateCore(request, isAppRequest: false);

        [HttpPost("GenerateForApp")]
        [AllowAnonymous]
        [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("Report")]
        public Task<IActionResult> GenerateForApp([FromBody] WalkTestExcelReportRequest request)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.CompanyCode)
                || request.SessionId.GetValueOrDefault() <= 0)
                return Task.FromResult<IActionResult>(BadRequest(new { message = "CompanyCode and SessionId are required." }));

            var requestedEmails = (request.EmailIds ?? new List<string>())
                .Concat(request.EmailIdsSnake ?? new List<string>())
                .Concat(new[] { request.EmailId, request.EmailIdSnake }.OfType<string>())
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => value!.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (requestedEmails.Count is < 1 or > 20)
                return Task.FromResult<IActionResult>(BadRequest(new { message = "Provide between 1 and 20 recipient email IDs." }));
            if (requestedEmails.Any(email => !IsValidEmailAddress(email)))
                return Task.FromResult<IActionResult>(BadRequest(new { message = "Every recipient must be a valid email address." }));

            request.EmailReport = true;
            request.FilterByImageName = true;
            request.ImageFilter = null;
            request.JobId = Guid.NewGuid().ToString("N");
            request.SessionIds = new List<long> { request.SessionId!.Value };
            request.EmailIds = requestedEmails;
            var region = string.IsNullOrWhiteSpace(request.Region) ? "IN" : request.Region.Trim().ToUpperInvariant();
            if (region is not ("IN" or "TW"))
                return Task.FromResult<IActionResult>(BadRequest(new { message = "Region must be IN or TW." }));
            request.Region = region;

            var jobId = request.JobId;
            Response.Headers["X-Job-Id"] = jobId;
            ReportProgressTracker.Update(jobId, 1, "Report job accepted.", 2);
            _ = Task.Run(() => RunAppZipReportJobAsync(request, jobId, region));
            return Task.FromResult<IActionResult>(Accepted(new
            {
                jobId,
                status = "queued",
                progressUrl = $"/api/ExcelReport/Progress/{jobId}",
                progressStreamUrl = $"/api/ExcelReport/ProgressStream/{jobId}"
            }));
        }

        private async Task RunAppZipReportJobAsync(WalkTestExcelReportRequest request, string jobId, string region)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var configuration = scope.ServiceProvider.GetRequiredService<IConfiguration>();
                var backgroundContext = new DefaultHttpContext
                {
                    RequestServices = scope.ServiceProvider
                };
                backgroundContext.Request.Path = "/api/ExcelReport/GenerateFromZip";
                backgroundContext.Items["DeferReportCompletion"] = true;
                backgroundContext.Request.QueryString = new QueryString($"?region={Uri.EscapeDataString(region)}");
                backgroundContext.User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity());
                scope.ServiceProvider.GetRequiredService<IHttpContextAccessor>().HttpContext = backgroundContext;

                ReportProgressTracker.Update(jobId, 5, "Resolving company and session...", 2);
                var companyId = await db.tbl_company.AsNoTracking()
                    .Where(x => x.company_code == request.CompanyCode!.Trim())
                    .Select(x => x.id)
                    .FirstOrDefaultAsync();
                if (companyId <= 0)
                {
                    ReportProgressTracker.Fail(jobId, "Company not found.");
                    return;
                }

                var sessionInfo = await (
                    from session in db.tbl_session.AsNoTracking()
                    join user in db.tbl_user.AsNoTracking() on session.user_id equals user.id
                    where session.id == request.SessionId && user.company_id == companyId
                    select new { session.tbl_upload_id })
                    .FirstOrDefaultAsync();
                if (sessionInfo == null)
                {
                    ReportProgressTracker.Fail(jobId, "Session not found for this company.");
                    return;
                }

                var logId = int.TryParse(sessionInfo.tbl_upload_id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var linkedLogId)
                    && linkedLogId > 0
                    ? linkedLogId
                    : checked((int)request.SessionId!.Value);
                var zipUrl = RemoteLogZipUrlResolver.BuildUrl(configuration, backgroundContext, logId);
                if (!TryValidateRemoteReportZipUrl(zipUrl))
                {
                    ReportProgressTracker.Fail(jobId, "The remote log ZIP URL is missing or invalid.");
                    return;
                }

                ReportProgressTracker.Update(jobId, 10, "Downloading session ZIP...", 2);
                var zipPath = Path.Combine(Path.GetTempPath(), $"signaltracker-app-report-{Guid.NewGuid():N}.zip");
                try
                {
                    var client = _httpClientFactory.CreateClient();
                    using var response = await client.GetAsync(zipUrl!, HttpCompletionOption.ResponseHeadersRead);
                    if (!response.IsSuccessStatusCode)
                    {
                        ReportProgressTracker.Fail(jobId, response.StatusCode == System.Net.HttpStatusCode.NotFound
                            ? "The session ZIP was not found on the remote server."
                            : "The session ZIP could not be downloaded.");
                        return;
                    }

                    const long maxZipBytes = 512L * 1024 * 1024;
                    if (response.Content.Headers.ContentLength is > maxZipBytes)
                    {
                        ReportProgressTracker.Fail(jobId, "The session ZIP exceeds the 512 MB limit.");
                        return;
                    }

                    await using (var input = await response.Content.ReadAsStreamAsync())
                    await using (var output = new FileStream(zipPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                        128 * 1024, useAsync: true))
                    {
                        var buffer = new byte[128 * 1024];
                        long totalBytes = 0;
                        int read;
                        while ((read = await input.ReadAsync(buffer)) > 0)
                        {
                            totalBytes += read;
                            if (totalBytes > maxZipBytes)
                            {
                                ReportProgressTracker.Fail(jobId, "The session ZIP exceeds the 512 MB limit.");
                                return;
                            }
                            await output.WriteAsync(buffer.AsMemory(0, read));
                        }
                    }

                    ReportProgressTracker.Update(jobId, 25, "Generating workbook from image_plot.csv...", 2);
                    await using var zipStream = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                    var upload = new FormFile(zipStream, 0, zipStream.Length, "LogZip", $"log_{logId}.zip")
                    {
                        Headers = new HeaderDictionary(),
                        ContentType = "application/zip"
                    };

                    var runner = ActivatorUtilities.CreateInstance<ExcelReportController>(scope.ServiceProvider);
                    runner.ControllerContext = new ControllerContext { HttpContext = backgroundContext };
                    var zipResult = await runner.GenerateFromZip(new ZipReportUploadRequest
                    {
                        JobId = jobId,
                        LogZip = upload,
                        SessionIdOverride = request.SessionId,
                        ProjectName = $"Session {request.SessionId}",
                        ReportMode = request.ReportMode ?? request.SheetMode ?? request.Mode ?? "combined",
                        EarfcnMode = request.EarfcnMode,
                        EarfcnWise = request.EarfcnWise
                    });

                    if (zipResult is not FileContentResult reportFile || reportFile.FileContents.Length == 0)
                    {
                        var error = zipResult is ObjectResult objectResult
                            ? GetReportErrorMessage(objectResult)
                            : "The session ZIP did not produce an Excel report.";
                        ReportProgressTracker.Fail(jobId, error);
                        return;
                    }

                    ReportProgressTracker.Update(jobId, 92, "Uploading Excel report and preparing email delivery...", 2);
                    try
                    {
                        var link = await _reportDelivery.UploadAndEmailAsync(reportFile.FileContents,
                            reportFile.FileDownloadName ?? $"Walk_Test_Report_{request.SessionId}_{DateTime.Now:yyyy-MM-dd}.xlsx",
                            companyId, $"Session {request.SessionId}", request.EmailIds ?? new List<string>(), CancellationToken.None);
                        ReportProgressTracker.Complete(jobId, reportFile.FileDownloadName ?? "report.xlsx", externalDownloadUrl: link);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Excel report S3/SMTP delivery failed for job {JobId}.", jobId);
                        ReportProgressTracker.Fail(jobId, "Report generated, but S3 upload or email delivery failed. Check backend logs using this JobId.");
                    }
                }
                finally
                {
                    try { System.IO.File.Delete(zipPath); } catch { }
                }
            }
            catch (Exception ex)
            {
                ReportProgressTracker.Fail(jobId, "Report generation failed.");
                _logger.LogError(ex, "Background ZIP-based Excel report failed for job {JobId}.", jobId);
            }
        }

        private static bool TryValidateRemoteReportZipUrl(string? value)
        {
            return Uri.TryCreate(value, UriKind.Absolute, out var uri)
                && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                && string.Equals(uri.Host, "apistracer.vinfocom.co.in", StringComparison.OrdinalIgnoreCase)
                && uri.AbsolutePath.StartsWith("/uploaded_zippedlogs/", StringComparison.OrdinalIgnoreCase)
                && uri.AbsolutePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
        }

        private static string GetReportErrorMessage(ObjectResult result)
        {
            if (result.Value != null)
            {
                var valueType = result.Value.GetType();
                foreach (var propertyName in new[] { "message", "Message", "title", "Title" })
                {
                    var value = valueType.GetProperty(propertyName)?.GetValue(result.Value)?.ToString();
                    if (!string.IsNullOrWhiteSpace(value)) return value;
                }
            }

            return result.StatusCode switch
            {
                400 => "Report request was rejected. Check companyCode, sessionId, and recipient email IDs.",
                404 => "The requested company, project, or session was not found.",
                _ => $"Report generation was rejected by the backend (HTTP {result.StatusCode ?? 400})."
            };
        }

        private async Task<IActionResult> GenerateCore(WalkTestExcelReportRequest request, bool isAppRequest)
        {
            if (request == null)
                return BadRequest(new { Message = "Report request is required." });

            if (request.ProjectId <= 0 && request.SessionId.GetValueOrDefault() <= 0
                && (request.SessionIds == null || request.SessionIds.Count == 0))
                return BadRequest(new { Message = "ProjectId or SessionId is required." });

            var jobId = ResolveJobId(request.JobId, Request);
            List<string>? validatedRecipientEmails = null;
            Response.Headers["X-Job-Id"] = jobId;
            ReportProgressTracker.Update(jobId, 5, "Loading project details...", 2);

            try
            {
                if (request.SessionId.GetValueOrDefault() > 0)
                {
                    request.SessionIds ??= new List<long>();
                    request.SessionIds.Add(request.SessionId!.Value);
                }

                var authenticatedCompanyId = isAppRequest
                    ? 0
                    : _userScope.GetTargetCompanyId(User, null);
                if (isAppRequest || (_userScope.IsSuperAdmin(User) && !string.IsNullOrWhiteSpace(request.CompanyCode)))
                {
                    authenticatedCompanyId = await _db.tbl_company.AsNoTracking()
                        .Where(x => x.company_code == request.CompanyCode!.Trim())
                        .Select(x => x.id)
                        .FirstOrDefaultAsync(HttpContext.RequestAborted);
                }

                var project = await _db.tbl_project
                    .AsNoTracking()
                    .FirstOrDefaultAsync(x => x.id == request.ProjectId, HttpContext.RequestAborted);

                if (project == null && request.ProjectId <= 0 && authenticatedCompanyId > 0)
                {
                    var requestedSessionIds = request.SessionIds?.Where(x => x > 0).Distinct().ToHashSet() ?? new HashSet<long>();
                    var candidates = await _db.tbl_project.AsNoTracking()
                        .Where(x => x.company_id == authenticatedCompanyId)
                        .OrderByDescending(x => x.created_on)
                        .ToListAsync(HttpContext.RequestAborted);
                    project = candidates.FirstOrDefault(candidate =>
                    {
                        var projectSessionIds = ResolveSessionIds(null, candidate.ref_session_id).Select(x => (long)x).ToHashSet();
                        return requestedSessionIds.Count > 0 && requestedSessionIds.All(projectSessionIds.Contains);
                    });
                    if (project != null)
                        request.ProjectId = project.id;
                }

                // App report requests are scoped by company and session. Some deployments store
                // the session relationship on tbl_network_log.session_id without linking it to
                // tbl_project.ref_session_id, so allow a session report with no project metadata.
                if (project == null && isAppRequest && authenticatedCompanyId > 0)
                {
                    var requestedSessionIds = request.SessionIds?.Where(x => x > 0).Distinct().ToList() ?? new List<long>();
                    if (requestedSessionIds.Count > 0)
                    {
                        var ownedRequestedSessionCount = await (
                            from session in _db.tbl_session.AsNoTracking()
                            join user in _db.tbl_user.AsNoTracking() on session.user_id equals user.id
                            where session.id.HasValue && requestedSessionIds.Contains(session.id.Value)
                                && user.company_id == authenticatedCompanyId
                            select session.id).Distinct().CountAsync(HttpContext.RequestAborted);

                        if (ownedRequestedSessionCount == requestedSessionIds.Count)
                        {
                            var sessionLabel = requestedSessionIds.Count == 1
                                ? $"Session {requestedSessionIds[0]}"
                                : $"Sessions {string.Join("_", requestedSessionIds)}";
                            project = new tbl_project
                            {
                                id = 0,
                                company_id = authenticatedCompanyId,
                                project_name = sessionLabel
                            };
                        }
                    }
                }

                if (project == null)
                {
                    ReportProgressTracker.Fail(jobId, "No project or company-owned session was found for this request.");
                    return BadRequest(new { Message = "No project or company-owned session was found for this request." });
                }

                var companyId = project.company_id.GetValueOrDefault();
                if (companyId <= 0 || (!isAppRequest && !_userScope.IsSuperAdmin(User)
                    && companyId != _userScope.GetTargetCompanyId(User, null)))
                    return Forbid();
                if ((isAppRequest || _userScope.IsSuperAdmin(User)) && authenticatedCompanyId > 0 && authenticatedCompanyId != companyId)
                    return Forbid();

                var companyCode = await _db.tbl_company.AsNoTracking()
                    .Where(x => x.id == companyId)
                    .Select(x => x.company_code)
                    .FirstOrDefaultAsync(HttpContext.RequestAborted);
                if (!string.IsNullOrWhiteSpace(request.CompanyCode)
                    && !string.Equals(request.CompanyCode.Trim(), companyCode, StringComparison.OrdinalIgnoreCase))
                    return Forbid();

                if (isAppRequest)
                {
                    validatedRecipientEmails = request.EmailIds ?? new List<string>();
                }

                var sessionIds = ResolveSessionIds(request.SessionIds, project.ref_session_id);
                if (sessionIds.Count == 0)
                {
                    ReportProgressTracker.Fail(jobId, "No valid session IDs are available for this report.");
                    return BadRequest(new { Message = "No valid session IDs are available for this report." });
                }

                var ownedSessionCount = await (
                    from session in _db.tbl_session.AsNoTracking()
                    join user in _db.tbl_user.AsNoTracking() on session.user_id equals user.id
                    where session.id.HasValue && sessionIds.Contains(session.id.Value) && user.company_id == companyId
                    select session.id).Distinct().CountAsync(HttpContext.RequestAborted);
                if (ownedSessionCount != sessionIds.Distinct().Count())
                    return Forbid();

                var earfcnWise = ResolveEarfcnWise(request.EarfcnMode, request.EarfcnWise, Request.HasFormContentType ? Request.Form : null, Request.Query);

                ReportProgressTracker.Update(jobId, 20, "Querying network logs from database...", 2);
                var rows = await QueryWalkTestRowsAsync(request, sessionIds, earfcnWise);
                if (rows.Count == 0)
                {
                    ReportProgressTracker.Fail(jobId, "No network logs found for the selected sessions.");
                    return BadRequest(new { Message = "No network logs found for the selected sessions." });
                }

                ReportProgressTracker.Update(jobId, 35, "Querying site predictions and threshold settings...", 2);
                var siteRows = await QuerySiteSummaryRowsAsync(request.ProjectId);

                // Fetch session notes threshold config (exclusively from tbl_session.notes, no db.thresholds fallback)
                var thresholds = await GetSessionNotesThresholdConfigAsync(sessionIds, HttpContext.RequestAborted);

                ReportProgressTracker.Update(jobId, 45, "Downloading report images...", 2);
                // Download the chart/report images once so they can be embedded directly in the workbook.
                var imageBytesByUrl = await FetchReportImagesAsync(sessionIds, HttpContext.RequestAborted);

                var reportMode = request.ReportMode ?? request.SheetMode ?? request.Mode ?? "separate";
                var filterByImageName = ResolveFilterByImageName(request, Request.HasFormContentType ? Request.Form : null, Request.Query);
                var reportName = project.project_name ?? $"Project {project.id}";
                var reportFileId = project.id > 0 ? project.id.ToString(CultureInfo.InvariantCulture) : string.Join("_", sessionIds);

                var workbook = BuildWorkbook(
                    reportName,
                    sessionIds,
                    rows,
                    siteRows,
                    imageBytesByUrl,
                    thresholds,
                    reportMode,
                    filterByImageName,
                    showSampleCount: false,
                    customSheetNames: null,
                    earfcnWise: earfcnWise,
                    onProgress: (pct, stage) => ReportProgressTracker.Update(jobId, pct, stage, 2));

                ReportProgressTracker.Update(jobId, 88, "Packaging Excel workbook (.xlsx)...", 2);
                var bytes = SimpleXlsxWriter.Write(workbook);
                var filename = $"Walk_Test_Report_{reportFileId}_{DateTime.Now:yyyy-MM-dd}.xlsx";

                if (request.EmailReport)
                {
                    ReportProgressTracker.Update(jobId, 92, "Uploading Excel report and preparing email delivery...", 2);
                    try
                    {
                        var link = await _reportDelivery.UploadAndEmailAsync(bytes, filename, companyId,
                            reportName, validatedRecipientEmails, HttpContext.RequestAborted);
                        ReportProgressTracker.Update(jobId, 96, "Excel saved to S3 and email sent.", 2);
                        ReportProgressTracker.Complete(jobId, filename, externalDownloadUrl: link);
                        return Ok(new { jobId, status = "completed", fileName = filename, downloadUrl = link, emailed = true });
                    }
                    catch (Exception ex)
                    {
                        // Return the generated workbook directly; do not retain it in the process-wide progress cache.
                        _logger.LogError(ex, "Excel report S3/SMTP delivery failed for job {JobId}.", jobId);
                        if (isAppRequest)
                        {
                            ReportProgressTracker.Fail(jobId, "Report generated, but S3 upload or email delivery failed. Check backend logs using this JobId.");
                            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
                            {
                                jobId,
                                status = "delivery_failed",
                                message = "Report delivery is temporarily unavailable. Please retry later."
                            });
                        }
                        ReportProgressTracker.Complete(jobId, filename);
                        Response.Headers["X-Report-Delivery-Status"] = "failed";
                        return File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", filename);
                    }
                }

                ReportProgressTracker.Complete(jobId, filename, bytes: bytes);
                return File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", filename);
            }
            catch (Exception ex)
            {
                ReportProgressTracker.Fail(jobId, ex.Message);
                throw;
            }
        }

        // POST api/ExcelReport/StartGenerateFromZip
        // Asynchronous generation endpoint: returns JobId immediately,
        // allowing frontend to poll GET /api/ExcelReport/Progress/{jobId}
        // and download via GET /api/ExcelReport/Download/{jobId}
        [HttpPost("StartGenerateFromZip")]
        [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("Report")]
        [Consumes("multipart/form-data")]
        [RequestSizeLimit(1_000_000_000)]
        public async Task<IActionResult> StartGenerateFromZip([FromForm] ZipReportUploadRequest request)
        {
            var uploads = ResolveUploadedFiles(request, Request);
            if (uploads.Count == 0)
                return BadRequest(new { Message = "At least one log zip file is required." });

            var jobId = ResolveJobId(request?.JobId, Request);
            ReportProgressTracker.Update(jobId, 5, "Receiving upload...", 2);

            var tempFiles = new List<(string TempPath, string OriginalFileName)>();
            try
            {
                for (int i = 0; i < uploads.Count; i++)
                {
                    var upload = uploads[i];
                    if (upload.Length <= 0) return InvalidZipUpload(upload.FileName);
                    var tempPath = await SaveUploadToTempFileAsync(upload, HttpContext.RequestAborted);
                    tempFiles.Add((tempPath, upload.FileName));
                }
            }
            catch (Exception ex)
            {
                foreach (var (p, _) in tempFiles) try { System.IO.File.Delete(p); } catch { }
                ReportProgressTracker.Fail(jobId, ex.Message);
                return StatusCode(500, new { Message = "Error saving upload: " + ex.Message });
            }

            var fileGroups = ResolveLogFileGroups(uploads.Count, Request.HasFormContentType ? Request.Form : null, Request.Query);
            var earfcnWise = ResolveEarfcnWise(request?.EarfcnMode, request?.EarfcnWise, Request.HasFormContentType ? Request.Form : null, Request.Query);
            var filterByImageName = ResolveFilterByImageName(request, Request.HasFormContentType ? Request.Form : null);
            var reportMode = ResolveReportMode(request, Request.HasFormContentType ? Request.Form : null);
            var showSampleCount = ResolveShowSampleCount(request, Request.HasFormContentType ? Request.Form : null);
            var customSheetNames = ResolveCustomSheetNames(Request.HasFormContentType ? Request.Form : null, Request.Query);
            var selectedBands = ResolveSelectedBands(request, Request.HasFormContentType ? Request.Form : null);

            var reqCopy = new ZipReportUploadRequest
            {
                JobId = jobId,
                ProjectName = request?.ProjectName,
                Title = request?.Title,
                SessionIdOverride = request?.SessionIdOverride,
                BandFilter = request?.BandFilter,
                Bands = request?.Bands,
                EarfcnMode = request?.EarfcnMode,
                EarfcnWise = request?.EarfcnWise,
                ShowSampleCount = request?.ShowSampleCount
            };

            // Run in background task
            _ = Task.Run(async () =>
            {
                try
                {
                    await ProcessGenerateFromZipAsync(
                        jobId, tempFiles, reqCopy, fileGroups, earfcnWise,
                        filterByImageName, reportMode, showSampleCount, customSheetNames, selectedBands);
                }
                catch (Exception ex)
                {
                    ReportProgressTracker.Fail(jobId, ex.Message);
                }
                finally
                {
                    foreach (var (p, _) in tempFiles)
                    {
                        try { System.IO.File.Delete(p); } catch { }
                    }
                }
            });

            return Accepted(new
            {
                JobId = jobId,
                Status = 2,
                Message = "Report generation started.",
                ProgressUrl = $"/api/ExcelReport/Progress/{jobId}",
                ProgressStreamUrl = $"/api/ExcelReport/ProgressStream/{jobId}",
                DownloadUrl = $"/api/ExcelReport/Download/{jobId}"
            });
        }

        private static async Task ProcessGenerateFromZipAsync(
            string jobId,
            List<(string TempPath, string OriginalFileName)> tempFiles,
            ZipReportUploadRequest request,
            List<int> fileGroups,
            bool earfcnWise,
            bool filterByImageName,
            string reportMode,
            bool showSampleCount,
            List<string>? customSheetNames,
            List<string> selectedBands)
        {
            var allRawRows    = new List<WalkTestLogRow>();
            var mergedImages  = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            var allSiteRows   = new List<WalkTestSiteSummaryRow>();
            var sessionIds    = new List<int>();
            ReportThresholdConfig? thresholds = null;
            var fileNames     = new List<string>();

            for (int zipIdx = 0; zipIdx < tempFiles.Count; zipIdx++)
            {
                var (tempPath, originalFileName) = tempFiles[zipIdx];
                string fileName = Path.GetFileNameWithoutExtension(originalFileName);
                ReportProgressTracker.Update(jobId, 10 + (int)(20.0 * (zipIdx + 0.5) / tempFiles.Count), $"Extracting {fileName} ({zipIdx + 1}/{tempFiles.Count})...", 2);

                await using var zipStream = new FileStream(
                    tempPath, FileMode.Open, FileAccess.Read,
                    FileShare.Read, bufferSize: 128 * 1024, useAsync: true);
                using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true);

                var mapImages = ExtractMapImagesFromZip(archive, out var detectedSessionId);
                var sid = (int)(request.SessionIdOverride ?? detectedSessionId ?? (zipIdx + 1));
                if (sid > 0 && !sessionIds.Contains(sid)) sessionIds.Add(sid);

                foreach (var kvp in mapImages)
                {
                    mergedImages[$"file_{zipIdx}_{kvp.Key}"] = kvp.Value;
                    mergedImages[$"idx_{zipIdx}_{kvp.Key}"] = kvp.Value;
                    if (!string.IsNullOrWhiteSpace(fileName))
                        mergedImages[$"{fileName}_{kvp.Key}"] = kvp.Value;
                    mergedImages[$"{sid}_{kvp.Key}"] = kvp.Value;
                    if (!mergedImages.ContainsKey(kvp.Key))
                        mergedImages[kvp.Key] = kvp.Value;
                }

                var zipRows = ExtractNetworkRowsFromZip(archive, sid, earfcnWise);
                int assignedGroup = (zipIdx < fileGroups.Count) ? fileGroups[zipIdx] : (zipIdx + 1);
                foreach (var r in zipRows)
                {
                    r.FileIndex = zipIdx;
                    r.SourceFileName = fileName;
                    r.FileGroup = assignedGroup;
                    r.SessionId = sid;
                }
                allRawRows.AddRange(zipRows);

                if (thresholds == null)
                {
                    var candidate = ExtractThresholdConfigFromZip(archive);
                    if (!candidate.Source.Equals("Hardcoded", StringComparison.OrdinalIgnoreCase))
                        thresholds = candidate;
                }

                allSiteRows.AddRange(ExtractSiteSummaryRowsFromZip(archive));
                fileNames.Add(fileName);
            }

            thresholds ??= ReportThresholdConfig.Hardcoded();

            ReportProgressTracker.Update(jobId, 32, "Cleaning and deduplicating rows...", 2);
            var rows = CleanZipRows(allRawRows, earfcnWise);
            if (rows.Count == 0)
            {
                ReportProgressTracker.Fail(jobId, "No usable network log rows were found inside the uploaded zip(s).");
                return;
            }

            if (filterByImageName)
            {
                var imageRows = rows.Where(r => RowHasImageName(r)).ToList();
                if (imageRows.Count > 0) rows = imageRows;
            }

            if (selectedBands.Count > 0)
            {
                rows = FilterZipRowsByBands(rows, selectedBands);
                if (rows.Count == 0)
                {
                    ReportProgressTracker.Fail(jobId, $"No samples found for band(s): {string.Join(", ", selectedBands)}.");
                    return;
                }
            }

            var projectName = !string.IsNullOrWhiteSpace(request.ProjectName)
                ? request.ProjectName
                : fileNames.Count == 1
                    ? fileNames[0]
                    : "Walk Test";

            if (selectedBands.Count > 0)
                projectName += $" ({(selectedBands.Count == 1 ? "Band" : "Bands")}: {string.Join(", ", selectedBands)})";

            ReportProgressTracker.Update(jobId, 45, "Preparing threshold configs and map images...", 2);
            var imageBytesByUrl = BuildImageBytesByUrlFromZip(mergedImages, sessionIds);

            var workbook = BuildWorkbook(
                projectName, sessionIds, rows, allSiteRows,
                imageBytesByUrl, thresholds, reportMode, filterByImageName, showSampleCount, customSheetNames, earfcnWise,
                onProgress: (pct, stage) => ReportProgressTracker.Update(jobId, pct, stage, 2));

            ReportProgressTracker.Update(jobId, 88, "Packaging Excel workbook (.xlsx)...", 2);
            var bytes = SimpleXlsxWriter.Write(workbook);
            var primarySessionId = sessionIds.Count > 0 ? sessionIds[0] : 0;
            var filename = $"Walk_Test_Report_Zip_{primarySessionId}_{DateTime.Now:yyyy-MM-dd}.xlsx";

            // Save to temp file for download
            var outFilePath = Path.Combine(Path.GetTempPath(), $"Report_{jobId}.xlsx");
            await System.IO.File.WriteAllBytesAsync(outFilePath, bytes);

            ReportProgressTracker.Complete(jobId, filename, downloadPath: outFilePath, bytes: bytes);
        }

        // POST api/ExcelReport/GenerateFromZip
        // multipart/form-data:
        //   LogZip / LogZips -> one or more .zip files (at least one required)
        //   ProjectName      -> optional (defaults to first zip file name)
        //   SessionIdOverride -> optional, forces the session id used for image lookup
        //   BandFilter/Bands -> optional, one or more selected bands; ALL/empty = no filter
        //   ShowSampleCount  -> optional (true/false); when true legend shows "(count | %)"
        //   JobId            -> optional, client-provided tracking id for progress updates
        [HttpPost("GenerateFromZip")]
        [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("Report")]
        [Consumes("multipart/form-data")]
        [RequestSizeLimit(1_000_000_000)]
        public async Task<IActionResult> GenerateFromZip([FromForm] ZipReportUploadRequest request)
        {
            var uploads = ResolveUploadedFiles(request, Request);
            if (uploads.Count == 0)
                return BadRequest(new { Message = "At least one log zip file is required." });

            var jobId = ResolveJobId(request?.JobId, Request);
            Response.Headers["X-Job-Id"] = jobId;
            ReportProgressTracker.Update(jobId, 5, "Receiving upload...", 2);

            var allTempPaths  = new List<string>();
            var allRawRows    = new List<WalkTestLogRow>();
            var mergedImages  = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            var allSiteRows   = new List<WalkTestSiteSummaryRow>();
            var sessionIds    = new List<int>();
            ReportThresholdConfig? thresholds = null;
            var fileNames     = new List<string>();

            try
            {
                var fileGroups = ResolveLogFileGroups(uploads.Count, Request.HasFormContentType ? Request.Form : null, Request.Query);
                var earfcnWise = ResolveEarfcnWise(request?.EarfcnMode, request?.EarfcnWise, Request.HasFormContentType ? Request.Form : null, Request.Query);

                for (int zipIdx = 0; zipIdx < uploads.Count; zipIdx++)
                {
                    var upload = uploads[zipIdx];
                    if (upload.Length <= 0)
                    {
                        ReportProgressTracker.Fail(jobId, $"Invalid empty upload: {upload.FileName}");
                        return InvalidZipUpload(upload.FileName);
                    }

                    ReportProgressTracker.Update(jobId, 8 + (int)(22.0 * zipIdx / uploads.Count), $"Reading upload ({zipIdx + 1}/{uploads.Count})...", 2);
                    var tempPath = await SaveUploadToTempFileAsync(upload, HttpContext.RequestAborted);
                    allTempPaths.Add(tempPath);

                    await using var zipStream = new FileStream(
                        tempPath, FileMode.Open, FileAccess.Read,
                        FileShare.Read, bufferSize: 128 * 1024, useAsync: true);
                    ZipArchive archiveHandle;
                    try
                    {
                        archiveHandle = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true);
                    }
                    catch (InvalidDataException)
                    {
                        ReportProgressTracker.Fail(jobId, $"Invalid zip archive: {upload.FileName}");
                        return InvalidZipUpload(upload.FileName);
                    }
                    using var archive = archiveHandle;

                    string fileName = Path.GetFileNameWithoutExtension(upload.FileName);
                    ReportProgressTracker.Update(jobId, 10 + (int)(20.0 * (zipIdx + 0.5) / uploads.Count), $"Extracting {fileName} ({zipIdx + 1}/{uploads.Count})...", 2);

                    // Extract map images (preserve file-specific and session-specific keys)
                    var mapImages = ExtractMapImagesFromZip(archive, out var detectedSessionId);
                    var sid = (int)(request?.SessionIdOverride ?? detectedSessionId ?? (zipIdx + 1));
                    if (sid > 0 && !sessionIds.Contains(sid)) sessionIds.Add(sid);

                    foreach (var kvp in mapImages)
                    {
                        // 1. File-index-specific keys (guarantees isolation between uploaded files)
                        mergedImages[$"file_{zipIdx}_{kvp.Key}"] = kvp.Value;
                        mergedImages[$"idx_{zipIdx}_{kvp.Key}"] = kvp.Value;

                        // 2. File-name-specific keys
                        if (!string.IsNullOrWhiteSpace(fileName))
                        {
                            mergedImages[$"{fileName}_{kvp.Key}"] = kvp.Value;
                        }

                        // 3. Session-specific keys
                        mergedImages[$"{sid}_{kvp.Key}"] = kvp.Value;

                        // 4. Global fallback key (first file wins fallback)
                        if (!mergedImages.ContainsKey(kvp.Key))
                        {
                            mergedImages[kvp.Key] = kvp.Value;
                        }
                    }

                    var zipRows = ExtractNetworkRowsFromZip(archive, sid, earfcnWise);
                    int assignedGroup = fileGroups[zipIdx];
                    foreach (var r in zipRows)
                    {
                        r.FileIndex = zipIdx;
                        r.SourceFileName = fileName;
                        r.FileGroup = assignedGroup;
                        r.SessionId = sid;
                    }
                    allRawRows.AddRange(zipRows);

                    // First zip with a ColorSettings file wins for thresholds
                    if (thresholds == null)
                    {
                        var candidate = ExtractThresholdConfigFromZip(archive);
                        if (!candidate.Source.Equals("Hardcoded", StringComparison.OrdinalIgnoreCase))
                            thresholds = candidate;
                    }

                    allSiteRows.AddRange(ExtractSiteSummaryRowsFromZip(archive));
                    fileNames.Add(fileName);
                }

                thresholds ??= ReportThresholdConfig.Hardcoded();

                ReportProgressTracker.Update(jobId, 32, "Cleaning and deduplicating rows...", 2);
                // Merge & deduplicate all rows across all zips
                var rows = CleanZipRows(allRawRows, earfcnWise);
                if (rows.Count == 0)
                {
                    ReportProgressTracker.Fail(jobId, "No usable network log rows were found inside the uploaded zip(s).");
                    return BadRequest(new { Message = "No usable network log rows were found inside the uploaded zip(s)." });
                }

                var filterByImageName = ResolveFilterByImageName(request, Request.HasFormContentType ? Request.Form : null);
                if (filterByImageName)
                {
                    var imageRows = rows.Where(r => RowHasImageName(r)).ToList();
                    if (imageRows.Count > 0) rows = imageRows;
                }

                var bandsPresent = rows
                    .Select(r => r.BandSheetName)
                    .Where(b => !string.IsNullOrWhiteSpace(b))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(b => b, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                Response.Headers["X-Available-Bands"] = string.Join(",", bandsPresent);

                var selectedBands = ResolveSelectedBands(request, Request.HasFormContentType ? Request.Form : null);
                if (selectedBands.Count > 0)
                {
                    rows = FilterZipRowsByBands(rows, selectedBands);
                    if (rows.Count == 0)
                    {
                        ReportProgressTracker.Fail(jobId, $"No samples found for band(s): {string.Join(", ", selectedBands)}.");
                        return BadRequest(new
                        {
                            Message = $"No samples found for band(s): {string.Join(", ", selectedBands)}. Check the band value (e.g. B3, B8, B40, n78).",
                            AvailableBands = bandsPresent
                        });
                    }
                }

                // Build project name: default to "Walk Test" when multiple zips and no custom name
                var projectName = !string.IsNullOrWhiteSpace(request?.ProjectName)
                    ? request.ProjectName
                    : fileNames.Count == 1
                        ? fileNames[0]
                        : "Walk Test";

                if (selectedBands.Count > 0)
                    projectName += $" ({(selectedBands.Count == 1 ? "Band" : "Bands")}: {string.Join(", ", selectedBands)})";

                ReportProgressTracker.Update(jobId, 45, "Preparing threshold configs and map images...", 2);
                var imageBytesByUrl = BuildImageBytesByUrlFromZip(mergedImages, sessionIds);
                var reportMode      = ResolveReportMode(request, Request.HasFormContentType ? Request.Form : null);
                var showSampleCount = ResolveShowSampleCount(request, Request.HasFormContentType ? Request.Form : null);
                var customSheetNames = ResolveCustomSheetNames(Request.HasFormContentType ? Request.Form : null, Request.Query);

                var workbook = BuildWorkbook(
                    projectName, sessionIds, rows, allSiteRows,
                    imageBytesByUrl, thresholds, reportMode, filterByImageName, showSampleCount, customSheetNames, earfcnWise,
                    onProgress: (pct, stage) => ReportProgressTracker.Update(jobId, pct, stage, 2));

                ReportProgressTracker.Update(jobId, 88, "Packaging Excel workbook (.xlsx)...", 2);
                var bytes = SimpleXlsxWriter.Write(workbook);
                var primarySessionId = sessionIds.Count > 0 ? sessionIds[0] : 0;
                var filename = $"Walk_Test_Report_Zip_{primarySessionId}_{DateTime.Now:yyyy-MM-dd}.xlsx";

                if (!HttpContext.Items.ContainsKey("DeferReportCompletion"))
                    ReportProgressTracker.Complete(jobId, filename, bytes: bytes);
                return File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", filename);
            }
            catch (Exception ex)
            {
                ReportProgressTracker.Fail(jobId, ex.Message);
                throw;
            }
            finally
            {
                foreach (var p in allTempPaths)
                    try { System.IO.File.Delete(p); } catch { }
            }
        }

        // POST api/ExcelReport/DiscoverBands
        // multipart/form-data:
        //   LogZip / LogZips -> one or more .zip files (at least one required)
        //   SessionIdOverride -> optional
        [HttpPost("DiscoverBands")]
        [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("Report")]
        [Consumes("multipart/form-data")]
        [RequestSizeLimit(1_000_000_000)]
        public async Task<IActionResult> DiscoverBands([FromForm] ZipBandDiscoveryRequest request)
        {
            var uploads = ResolveUploadedFilesForDiscovery(request, Request);
            if (uploads.Count == 0)
                return BadRequest(new { Message = "At least one log zip file is required." });

            var allTempPaths = new List<string>();
            var allRawRows   = new List<WalkTestLogRow>();
            var sessionIds   = new List<int>();

            var earfcnWise = ResolveEarfcnWise(request.EarfcnMode, request.EarfcnWise, Request.HasFormContentType ? Request.Form : null, Request.Query);

            try
            {
                for (int zipIdx = 0; zipIdx < uploads.Count; zipIdx++)
                {
                    var upload = uploads[zipIdx];
                    if (upload.Length <= 0)
                    {
                        return InvalidZipUpload(upload.FileName);
                    }
                    var tempPath = await SaveUploadToTempFileAsync(upload, HttpContext.RequestAborted);
                    allTempPaths.Add(tempPath);

                    await using var zipStream = new FileStream(
                        tempPath, FileMode.Open, FileAccess.Read,
                        FileShare.Read, bufferSize: 128 * 1024, useAsync: true);
                    ZipArchive archiveHandle;
                    try
                    {
                        archiveHandle = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true);
                    }
                    catch (InvalidDataException)
                    {
                        return InvalidZipUpload(upload.FileName);
                    }
                    using var archive = archiveHandle;

                    ExtractMapImagesFromZip(archive, out var detectedSessionId);
                    var sid = (int)(request.SessionIdOverride ?? detectedSessionId ?? 0);
                    if (sid > 0 && !sessionIds.Contains(sid)) sessionIds.Add(sid);

                    var zipRows = ExtractNetworkRowsFromZip(archive, sid, earfcnWise);
                    string fileName = Path.GetFileNameWithoutExtension(upload.FileName);
                    foreach (var r in zipRows)
                    {
                        r.FileIndex = zipIdx;
                        r.SourceFileName = fileName;
                    }
                    allRawRows.AddRange(zipRows);
                }

                // Merge & deduplicate all rows across all zips
                var rows = CleanZipRows(allRawRows, earfcnWise);

                var filterByImageName = ResolveFilterByImageName(request, Request.HasFormContentType ? Request.Form : null, Request.Query);
                var rowsToSummarize = rows;
                if (filterByImageName)
                {
                    var imageRows = rows.Where(r => RowHasImageName(r)).ToList();
                    if (imageRows.Count > 0) rowsToSummarize = imageRows;
                }

                var validRows = rowsToSummarize
                    .Where(r => !string.IsNullOrWhiteSpace(r.BandSheetName) &&
                                !r.BandSheetName.Equals("Unknown Band", StringComparison.OrdinalIgnoreCase) &&
                                !r.BandSheetName.Equals("Unknown", StringComparison.OrdinalIgnoreCase))
                    .ToList();

                if (validRows.Count == 0 && rowsToSummarize.Count > 0)
                {
                    validRows = rowsToSummarize;
                }

                var totalValid  = validRows.Count;
                var bandSummary = validRows
                    .GroupBy(r => r.BandSheetName, StringComparer.OrdinalIgnoreCase)
                    .Select(g => new
                    {
                        Band       = g.Key,
                        Count      = g.Count(),
                        Percentage = totalValid == 0 ? 0 : Math.Round(g.Count() * 100.0 / totalValid, 2)
                    })
                    .OrderByDescending(x => x.Count)
                    .ToList();

                var bandsByFile = rowsToSummarize
                    .GroupBy(r => new { r.FileIndex, FileName = !string.IsNullOrWhiteSpace(r.SourceFileName) ? r.SourceFileName : $"File {r.FileIndex + 1}" })
                    .OrderBy(g => g.Key.FileIndex)
                    .Select(g =>
                    {
                        var fValidRows = g.Where(r => !string.IsNullOrWhiteSpace(r.BandSheetName) &&
                                                     !r.BandSheetName.Equals("Unknown Band", StringComparison.OrdinalIgnoreCase) &&
                                                     !r.BandSheetName.Equals("Unknown", StringComparison.OrdinalIgnoreCase))
                                          .ToList();
                        if (fValidRows.Count == 0 && g.Count() > 0) fValidRows = g.ToList();

                        var fTotalValid = fValidRows.Count;
                        var fBandSummary = fValidRows
                            .GroupBy(r => r.BandSheetName, StringComparer.OrdinalIgnoreCase)
                            .Select(bg => new
                            {
                                Band       = bg.Key,
                                Count      = bg.Count(),
                                Percentage = fTotalValid == 0 ? 0 : Math.Round(bg.Count() * 100.0 / fTotalValid, 2)
                            })
                            .OrderByDescending(x => x.Count)
                            .ToList();

                        var fSessionId = g.Select(r => r.SessionId).FirstOrDefault(sid => sid > 0);

                        return new
                        {
                            FileIndex      = g.Key.FileIndex,
                            FileName       = g.Key.FileName,
                            SessionId      = fSessionId,
                            TotalRows      = g.Count(),
                            AvailableBands = fBandSummary
                        };
                    })
                    .ToList();

                // SessionId (first, for backward compat) + SessionIds array + FileCount
                var primarySessionId = sessionIds.Count > 0 ? sessionIds[0] : 0;

                return Ok(new
                {
                    SessionId      = primarySessionId,
                    SessionIds     = sessionIds,
                    FileCount      = uploads.Count,
                    TotalRows      = rowsToSummarize.Count,
                    AvailableBands = bandSummary,
                    BandsByFile    = bandsByFile
                });
            }
            finally
            {
                foreach (var p in allTempPaths)
                    try { System.IO.File.Delete(p); } catch { }
            }
        }

        private static IReadOnlyDictionary<string, byte[]?> BuildImageBytesByUrlFromZip(
            Dictionary<string, byte[]> mapImages,
            List<int> sessionIds)
        {
            var result = new Dictionary<string, byte[]?>(StringComparer.OrdinalIgnoreCase);

            foreach (var kvp in mapImages)
            {
                result[kvp.Key] = kvp.Value;
            }

            return result;
        }

        private static Dictionary<string, byte[]> ExtractMapImagesFromZip(ZipArchive archive, out long? detectedSessionId)
        {
            var images = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            var sessionCounts = new Dictionary<long, int>();

            foreach (var entry in archive.Entries)
            {
                var match = Regex.Match(entry.FullName, @"(?:^|[\\/])(?:map_)?(\d+)_([A-Za-z0-9_]+)\.(png|jpg|jpeg)$", RegexOptions.IgnoreCase);
                if (match.Success && long.TryParse(match.Groups[1].Value, out var sid))
                {
                    sessionCounts[sid] = sessionCounts.TryGetValue(sid, out var c) ? c + 1 : 1;
                }
            }

            detectedSessionId = sessionCounts.Count > 0
                ? sessionCounts.OrderByDescending(x => x.Value).First().Key
                : null;

            foreach (var entry in archive.Entries)
            {
                var ext = Path.GetExtension(entry.FullName).ToLowerInvariant();
                if (ext != ".png" && ext != ".jpg" && ext != ".jpeg") continue;

                var fileName = Path.GetFileNameWithoutExtension(entry.FullName);
                if (fileName.StartsWith("legend_", StringComparison.OrdinalIgnoreCase))
                {
                    var lHeader = fileName.Substring(7).ToUpperInvariant();
                    try
                    {
                        using var entryStream = entry.Open();
                        using var ms = new MemoryStream();
                        entryStream.CopyTo(ms);
                        var bytes = ms.ToArray();
                        images["LEGEND_" + lHeader] = bytes;
                        if (detectedSessionId.HasValue && detectedSessionId.Value > 0)
                        {
                            images[$"LEGEND_{detectedSessionId.Value}_{lHeader}"] = bytes;
                        }
                    }
                    catch { }
                    continue;
                }

                if (fileName.EndsWith("_legend", StringComparison.OrdinalIgnoreCase))
                {
                    var rawHeader = fileName.Substring(0, fileName.Length - 7);
                    var cleanHeader = Regex.Replace(rawHeader, @"^(?:map_)?(?:\d+_)?", "", RegexOptions.IgnoreCase).ToUpperInvariant();
                    try
                    {
                        using var entryStream = entry.Open();
                        using var ms = new MemoryStream();
                        entryStream.CopyTo(ms);
                        var bytes = ms.ToArray();
                        images["LEGEND_" + cleanHeader] = bytes;
                        if (detectedSessionId.HasValue && detectedSessionId.Value > 0)
                        {
                            images[$"LEGEND_{detectedSessionId.Value}_{cleanHeader}"] = bytes;
                        }
                    }
                    catch { }
                    continue;
                }

                var match = Regex.Match(entry.FullName, @"(?:^|[\\/])(?:map_)?(\d+)_([A-Za-z0-9_]+)\.(png|jpg|jpeg)$", RegexOptions.IgnoreCase);
                string header;
                long? itemSid = null;

                if (match.Success)
                {
                    if (long.TryParse(match.Groups[1].Value, out var sid))
                        itemSid = sid;

                    header = match.Groups[2].Value.ToUpperInvariant();
                }
                else
                {
                    header = fileName.Replace("map_", "", StringComparison.OrdinalIgnoreCase).ToUpperInvariant();
                }

                try
                {
                    using var entryStream = entry.Open();
                    using var ms = new MemoryStream();
                    entryStream.CopyTo(ms);
                    var bytes = ms.ToArray();

                    var sidToUse = itemSid ?? detectedSessionId;
                    if (sidToUse.HasValue && sidToUse.Value > 0)
                    {
                        var sKey = $"{sidToUse.Value}_{header}";
                        images[sKey] = bytes;
                        images[$"{ImageBaseUrl}/{sidToUse.Value}_{header}.png"] = bytes;
                        images[BuildImageUrl((int)sidToUse.Value, header)] = bytes;
                    }

                    // Store global fallback header only if not present yet (first zip wins fallback)
                    if (!images.ContainsKey(header))
                        images[header] = bytes;
                    if (!images.ContainsKey($"MAP_{header}"))
                        images[$"MAP_{header}"] = bytes;

                    // Also extract known KPI suffix if header is compound (e.g. B3_RSRP, 1200_RSRP, map_B3_RSRP)
                    foreach (var kpi in ImageHeaders.Union(WifiImageHeaders))
                    {
                        var kpiUpper = kpi.ToUpperInvariant();
                        if (header.EndsWith($"_{kpiUpper}", StringComparison.OrdinalIgnoreCase) ||
                            header.Equals(kpiUpper, StringComparison.OrdinalIgnoreCase))
                        {
                            if (!images.ContainsKey(kpiUpper))
                                images[kpiUpper] = bytes;
                            if (!images.ContainsKey($"MAP_{kpiUpper}"))
                                images[$"MAP_{kpiUpper}"] = bytes;

                            var prefix = header.Length > kpiUpper.Length + 1
                                ? header[..^(kpiUpper.Length + 1)].Trim('_')
                                : "";
                            if (!string.IsNullOrWhiteSpace(prefix))
                            {
                                images[$"{prefix}_{kpiUpper}"] = bytes;
                                images[$"{prefix}_{kpiUpper.ToLowerInvariant()}"] = bytes;
                            }
                        }
                    }
                }
                catch { }
            }

            return images;
        }

        private static Dictionary<string, string> LoadImagePlotBlerMap(ZipArchive archive)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var entry = archive.Entries.FirstOrDefault(e => e.FullName.EndsWith("image_plot.csv", StringComparison.OrdinalIgnoreCase));
            if (entry == null) return map;

            try
            {
                using var stream = entry.Open();
                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                var text = reader.ReadToEnd();
                var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToList();
                if (lines.Count < 2) return map;

                var headers = ParseCsvLine(lines[0]).Select(h => h.Trim()).ToList();
                int tsIdx = headers.FindIndex(h => h.Equals("timestamp", StringComparison.OrdinalIgnoreCase));
                int blerIdx = headers.FindIndex(h => h.Equals("LTE BLER", StringComparison.OrdinalIgnoreCase) || h.Contains("bler", StringComparison.OrdinalIgnoreCase));

                if (tsIdx < 0 || blerIdx < 0) return map;

                for (int i = 1; i < lines.Count; i++)
                {
                    var cols = ParseCsvLine(lines[i]);
                    if (cols.Count <= tsIdx || cols.Count <= blerIdx) continue;

                    var ts = cols[tsIdx].Trim();
                    var blerVal = cols[blerIdx].Trim();

                    if (!string.IsNullOrWhiteSpace(ts) && !ts.StartsWith("#") && !string.IsNullOrWhiteSpace(blerVal))
                    {
                        if (blerVal.Contains('@'))
                        {
                            blerVal = blerVal.Split('@')[0].Trim();
                        }

                        if (!string.IsNullOrWhiteSpace(blerVal))
                        {
                            map[ts] = blerVal;
                            if (ts.Contains('.'))
                            {
                                var secTs = ts.Split('.')[0].Trim();
                                if (!map.ContainsKey(secTs))
                                {
                                    map[secTs] = blerVal;
                                }
                            }
                        }
                    }
                }
            }
            catch
            {
                // Ignore unparseable image_plot.csv
            }

            return map;
        }

        private static List<WalkTestLogRow> ExtractRowsFromImagePlot(ZipArchive archive, long sessionId, ref int nextId, bool earfcnWise = true)
        {
            var rows = new List<WalkTestLogRow>();
            var entry = archive.Entries.FirstOrDefault(e => e.FullName.EndsWith("image_plot.csv", StringComparison.OrdinalIgnoreCase));
            if (entry == null) return rows;

            try
            {
                using var stream = entry.Open();
                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                var text = reader.ReadToEnd();
                var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToList();
                if (lines.Count < 2) return rows;

                var headers = ParseCsvLine(lines[0]).Select(h => h.Trim()).ToList();
                int tsIdx     = headers.FindIndex(h => h.Equals("timestamp", StringComparison.OrdinalIgnoreCase));
                int xIdx      = headers.FindIndex(h => h.Equals("x", StringComparison.OrdinalIgnoreCase) || h.Equals("point_x", StringComparison.OrdinalIgnoreCase) || h.Equals("pos_x", StringComparison.OrdinalIgnoreCase));
                int yIdx      = headers.FindIndex(h => h.Equals("y", StringComparison.OrdinalIgnoreCase) || h.Equals("point_y", StringComparison.OrdinalIgnoreCase) || h.Equals("pos_y", StringComparison.OrdinalIgnoreCase));
                int latIdx    = headers.FindIndex(h => h.Equals("lat", StringComparison.OrdinalIgnoreCase) || h.Equals("latitude", StringComparison.OrdinalIgnoreCase));
                int lonIdx    = headers.FindIndex(h => h.Equals("lon", StringComparison.OrdinalIgnoreCase) || h.Equals("longitude", StringComparison.OrdinalIgnoreCase));
                int rsrpIdx   = headers.FindIndex(h => h.Equals("RSRP", StringComparison.OrdinalIgnoreCase) || h.Contains("rsrp", StringComparison.OrdinalIgnoreCase));
                int rsrqIdx   = headers.FindIndex(h => h.Equals("RSRQ", StringComparison.OrdinalIgnoreCase) || h.Contains("rsrq", StringComparison.OrdinalIgnoreCase));
                int sinrIdx   = headers.FindIndex(h => h.Equals("SINR", StringComparison.OrdinalIgnoreCase) || h.Contains("sinr", StringComparison.OrdinalIgnoreCase));
                int dlIdx     = headers.FindIndex(h => h.Equals("DL THPT", StringComparison.OrdinalIgnoreCase) || h.Contains("dl", StringComparison.OrdinalIgnoreCase));
                int ulIdx     = headers.FindIndex(h => h.Equals("UL THPT", StringComparison.OrdinalIgnoreCase) || h.Contains("ul", StringComparison.OrdinalIgnoreCase));
                int earfcnIdx = headers.FindIndex(h => h.Equals("EARFCN", StringComparison.OrdinalIgnoreCase) || h.Contains("earfcn", StringComparison.OrdinalIgnoreCase) || h.Contains("arfcn", StringComparison.OrdinalIgnoreCase));
                int bandIdx   = headers.FindIndex(h => h.Equals("BAND", StringComparison.OrdinalIgnoreCase) || h.Contains("band", StringComparison.OrdinalIgnoreCase));
                int blerIdx   = headers.FindIndex(h => h.Equals("LTE BLER", StringComparison.OrdinalIgnoreCase) || h.Contains("bler", StringComparison.OrdinalIgnoreCase));
                int pciIdx    = headers.FindIndex(h => h.Equals("PCI", StringComparison.OrdinalIgnoreCase) || h.Contains("pci", StringComparison.OrdinalIgnoreCase));
                int ciIdx     = headers.FindIndex(h => h.Equals("CI", StringComparison.OrdinalIgnoreCase) || h.Equals("CELL_ID", StringComparison.OrdinalIgnoreCase) || h.Contains("cell", StringComparison.OrdinalIgnoreCase));
                int nodebIdx  = headers.FindIndex(h => h.Equals("NodeB ID", StringComparison.OrdinalIgnoreCase) || h.Contains("nodeb", StringComparison.OrdinalIgnoreCase));
                int puschIdx  = headers.FindIndex(h => h.Equals("PUSCH Tx", StringComparison.OrdinalIgnoreCase) || h.Contains("pusch", StringComparison.OrdinalIgnoreCase));
                int volteIdx  = headers.FindIndex(h => h.Equals("VoLTE Call", StringComparison.OrdinalIgnoreCase) || h.Contains("volte", StringComparison.OrdinalIgnoreCase));

                static string GetCleanVal(List<string> cols, int idx)
                {
                    if (idx < 0 || idx >= cols.Count) return "";
                    var raw = cols[idx].Trim();
                    if (raw.StartsWith("#") || raw == "@") return "";
                    return raw.Contains('@') ? raw.Split('@')[0].Trim() : raw;
                }

                static string? GetColorVal(List<string> cols, int idx)
                {
                    if (idx < 0 || idx >= cols.Count) return null;
                    var raw = cols[idx].Trim();
                    if (raw.StartsWith("#") || raw == "@") return null;
                    if (raw.Contains('@'))
                    {
                        var parts = raw.Split('@');
                        if (parts.Length > 1)
                        {
                            var hex = parts[1].Trim();
                            if (!string.IsNullOrWhiteSpace(hex))
                            {
                                return NormalizeColorHex(hex);
                            }
                        }
                    }
                    return null;
                }

                string? defaultValidSheetName = null;
                string? defaultValidBand = null;
                for (int i = 1; i < lines.Count; i++)
                {
                    var c = ParseCsvLine(lines[i]);
                    if (c.Count < 2 || c[0].Trim().StartsWith("#")) continue;
                    var eVal = GetCleanVal(c, earfcnIdx);
                    if (!string.IsNullOrWhiteSpace(eVal) && eVal != "-1" && eVal != "0")
                    {
                        var bVal = ResolveBandFromEarfcn(eVal);
                        if (string.IsNullOrWhiteSpace(bVal) && bandIdx >= 0)
                        {
                            var rawB = GetCleanVal(c, bandIdx);
                            if (!string.IsNullOrWhiteSpace(rawB)) bVal = ToBandSheetName(rawB, null);
                        }
                        if (!string.IsNullOrWhiteSpace(bVal))
                        {
                            defaultValidBand = bVal;
                            defaultValidSheetName = earfcnWise ? $"{eVal} ({bVal})" : bVal;
                            break;
                        }
                    }
                }

                string? lastValidSheetName = defaultValidSheetName;
                string? lastValidBand = defaultValidBand;

                for (int i = 1; i < lines.Count; i++)
                {
                    var cols = ParseCsvLine(lines[i]);
                    if (cols.Count < 2) continue;
                    if (cols[0].Trim().StartsWith("#")) continue;

                    // If a row has only "@" without any measurement or color hex (e.g. gap / nodata marker), ignore that
                    bool hasAnyData = false;
                    foreach (var idx in new[] { rsrpIdx, rsrqIdx, sinrIdx, dlIdx, ulIdx, earfcnIdx, blerIdx, puschIdx, pciIdx, ciIdx, nodebIdx })
                    {
                        if (idx >= 0 && idx < cols.Count)
                        {
                            var raw = cols[idx].Trim();
                            if (!string.IsNullOrWhiteSpace(raw) && raw != "@")
                            {
                                hasAnyData = true;
                                break;
                            }
                        }
                    }
                    if (!hasAnyData)
                    {
                        continue;
                    }

                    var tsRaw = tsIdx >= 0 && tsIdx < cols.Count ? cols[tsIdx].Trim() : "";
                    if (!DateTime.TryParse(tsRaw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var ts))
                        ts = DateTime.Today.AddSeconds(nextId);

                    var earfcnVal = GetCleanVal(cols, earfcnIdx);
                    var bandVal   = ResolveBandFromEarfcn(earfcnVal);
                    if (string.IsNullOrWhiteSpace(bandVal) && bandIdx >= 0)
                    {
                        var rawBand = GetCleanVal(cols, bandIdx);
                        if (!string.IsNullOrWhiteSpace(rawBand))
                            bandVal = ToBandSheetName(rawBand, null);
                    }

                    string sheetName;
                    bool isNoCovEarfcn = string.IsNullOrWhiteSpace(earfcnVal) || earfcnVal == "-1" || earfcnVal == "0";
                    if (!isNoCovEarfcn)
                    {
                        if (earfcnWise)
                        {
                            sheetName = !string.IsNullOrWhiteSpace(earfcnVal)
                                ? (bandVal != null ? $"{earfcnVal} ({bandVal})" : earfcnVal)
                                : (bandVal ?? "Unknown Band");
                        }
                        else
                        {
                            sheetName = !string.IsNullOrWhiteSpace(bandVal)
                                ? bandVal
                                : (!string.IsNullOrWhiteSpace(earfcnVal) ? earfcnVal : "Unknown Band");
                        }
                        lastValidSheetName = sheetName;
                        if (!string.IsNullOrWhiteSpace(bandVal)) lastValidBand = bandVal;
                    }
                    else
                    {
                        sheetName = lastValidSheetName ?? defaultValidSheetName ?? "Unknown Band";
                        bandVal = lastValidBand ?? defaultValidBand;
                    }

                    var metricColors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                    void AddColor(int idx, params string[] keys)
                    {
                        var color = GetColorVal(cols, idx);
                        if (color != null)
                        {
                            foreach (var key in keys)
                            {
                                metricColors[key] = color;
                            }
                        }
                    }

                    AddColor(ciIdx, "CI", "CELL_ID", "Cell ID", "CellID");
                    AddColor(pciIdx, "PCI");
                    AddColor(nodebIdx, "NODEB_ID", "NodeB ID", "NodeB_ID", "NodeB");
                    AddColor(earfcnIdx, "EARFCN");
                    AddColor(rsrpIdx, "RSRP");
                    AddColor(rsrqIdx, "RSRQ");
                    AddColor(sinrIdx, "SINR");
                    AddColor(dlIdx, "DL_THPT", "DL THPT");
                    AddColor(ulIdx, "UL_THPT", "UL THPT");
                    AddColor(blerIdx, "LTE_BLER", "LTE BLER", "BLER");
                    AddColor(puschIdx, "PUSCH_TX", "PUSCH Tx");
                    AddColor(volteIdx, "VOLTE_CALL", "VoLTE Call", "VOLTE");

                    var row = new WalkTestLogRow
                    {
                        Id = nextId++,
                        SessionId = (int)sessionId,
                        Timestamp = ts,
                        X = ParseFloatSafe(GetCleanVal(cols, xIdx)),
                        Y = ParseFloatSafe(GetCleanVal(cols, yIdx)),
                        Lat = ParseFloatSafe(GetCleanVal(cols, latIdx)),
                        Lon = ParseFloatSafe(GetCleanVal(cols, lonIdx)),
                        Earfcn = earfcnVal,
                        Band = bandVal,
                        BandSheetName = sheetName,
                        Rsrp = ParseFloatSafe(GetCleanVal(cols, rsrpIdx)),
                        Rsrq = ParseFloatSafe(GetCleanVal(cols, rsrqIdx)),
                        Sinr = ParseFloatSafe(GetCleanVal(cols, sinrIdx)),
                        DlTpt = GetCleanVal(cols, dlIdx),
                        UlTpt = GetCleanVal(cols, ulIdx),
                        Bler = GetCleanVal(cols, blerIdx),
                        Pci = GetCleanVal(cols, pciIdx),
                        CellId = GetCleanVal(cols, ciIdx),
                        NodeBId = GetCleanVal(cols, nodebIdx),
                        Ta = GetCleanVal(cols, puschIdx),
                        VolteCall = GetCleanVal(cols, volteIdx),
                        Primary = "Yes",
                        MetricColors = metricColors.Count > 0 ? metricColors : null
                    };

                    rows.Add(row);
                }
            }
            catch
            {
                // Return whatever was parsed if an exception occurred
            }

            return rows;
        }

        private static List<WalkTestLogRow> ExtractNetworkRowsFromZip(ZipArchive archive, long sessionId, bool earfcnWise = true)
        {
            var rows = new List<WalkTestLogRow>();
            var nextId = 1;

            var wifiPlot = FindWifiPlot(archive);
            if (wifiPlot != null) return ExtractWifiRows(archive, wifiPlot, sessionId);
            if (IsWifiCapture(archive))
                throw new InvalidDataException("This Wi-Fi capture has no WiFi_plot.csv or Wi-Fi image_plot.csv. Export the original Wi-Fi plot log.");

            var imagePlotRows = ExtractRowsFromImagePlot(archive, sessionId, ref nextId, earfcnWise);
            if (imagePlotRows.Count > 0)
            {
                return imagePlotRows;
            }

            var imagePlotBlerMap = LoadImagePlotBlerMap(archive);

            var csvEntries = archive.Entries
                .Where(e => e.FullName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
                .Where(e => {
                    var fn = Path.GetFileName(e.FullName);
                    if (fn.StartsWith("ColorSettings", StringComparison.OrdinalIgnoreCase) ||
                        fn.StartsWith("SiteSummary", StringComparison.OrdinalIgnoreCase) ||
                        fn.StartsWith("sites", StringComparison.OrdinalIgnoreCase) ||
                        fn.StartsWith("Event", StringComparison.OrdinalIgnoreCase) ||
                        fn.StartsWith("L3", StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }
                    return fn.StartsWith("NetworkLog", StringComparison.OrdinalIgnoreCase) ||
                           fn.StartsWith("log", StringComparison.OrdinalIgnoreCase) ||
                           fn.Contains("network", StringComparison.OrdinalIgnoreCase);
                })
                .OrderBy(e => e.FullName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var entry in csvEntries)
            {
                var fn = Path.GetFileName(entry.FullName);
                DateTime? fileBaseTime = null;
                var fnMatch = Regex.Match(fn, @"(\d{8})_(\d{2})(\d{2})(\d{2})");
                if (fnMatch.Success && DateTime.TryParseExact(
                    $"{fnMatch.Groups[1].Value}{fnMatch.Groups[2].Value}{fnMatch.Groups[3].Value}{fnMatch.Groups[4].Value}",
                    "yyyyMMddHHmmss",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var parsedFileTime))
                {
                    fileBaseTime = parsedFileTime;
                }

                using var stream = entry.Open();
                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                var text = reader.ReadToEnd();
                var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToList();
                if (lines.Count < 2) continue;

                var headers = ParseCsvLine(lines[0]).Select(h => h.Trim()).ToList();
                var map = BuildZipColumnMap(headers);

                for (var i = 1; i < lines.Count; i++)
                {
                    var cols = ParseCsvLine(lines[i]);
                    if (cols.Count < 2) continue;

                    var row = ParseZipRow(cols, map, sessionId, ref nextId, fileBaseTime, earfcnWise);
                    if (row != null)
                    {
                        if (imagePlotBlerMap.Count > 0 && row.Timestamp.HasValue)
                        {
                            var tsKey1 = row.Timestamp.Value.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
                            var tsKey2 = row.Timestamp.Value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                            if (imagePlotBlerMap.TryGetValue(tsKey1, out var blerVal) ||
                                imagePlotBlerMap.TryGetValue(tsKey2, out blerVal))
                            {
                                row.Bler = blerVal;
                            }
                        }
                        rows.Add(row);
                    }
                }
            }

            return rows;
        }

        private sealed class ZipColumnMap
        {
            public int Timestamp = -1, Lat = -1, Lon = -1, X = -1, Y = -1, Network = -1, IndoorOutdoor = -1,
                Mos = -1, CellId = -1, Pci = -1,
                Rsrp = -1, Rsrq = -1, Sinr = -1, DlTpt = -1, UlTpt = -1, Earfcn = -1,
                VolteCall = -1, Band = -1, Bler = -1, AlphaLong = -1, AlphaShort = -1,
                NodebId = -1, Apps = -1, PuschTx = -1, Ta = -1, Cqi = -1, Level = -1, Primary = -1,
                PrimaryCellInfo = -1, ImageName = -1;
        }

        private static ZipColumnMap BuildZipColumnMap(List<string> headers)
        {
            var xCol = FindZipColumnByName(headers, "x", "posx", "pointx");
            var yCol = FindZipColumnByName(headers, "y", "posy", "pointy");
            var latCol = FindZipColumn(headers, "latitude");
            if (latCol < 0) latCol = FindZipColumnByName(headers, "lat");
            var lonCol = FindZipColumn(headers, "longitude");
            if (lonCol < 0) lonCol = FindZipColumnByName(headers, "lon", "lng");

            return new ZipColumnMap
            {
                Timestamp = FindZipColumn(headers, "timestamp"),
                Lat = latCol,
                Lon = lonCol,
                X = xCol,
                Y = yCol,
                Network = FindZipColumn(headers, "network type", "network_type", "networktype", "network", "technology", "tech", "rat", "system", "mode"),
                IndoorOutdoor = FindZipColumn(headers, "indoor/outdoor", "indoor_outdoor", "location_type"),
                Mos = FindZipColumn(headers, "mos"),
                CellId = FindZipColumn(headers, "cell id", "cell_id", "cellid", "ci", "cid", "cell identity", "cell_index"),
                Pci = FindZipColumn(headers, "pci / psc", "pci", "psc"),
                Rsrp = FindZipColumn(headers, "ssrsrp", "rsrp"),
                Rsrq = FindZipColumn(headers, "ssrsrq", "rsrq"),
                Sinr = FindZipColumn(headers, "rxqual", "sinr"),
                DlTpt = FindZipColumn(headers, "dl thpt", "dl_tpt", "dl_throughput", "dl throughput"),
                UlTpt = FindZipColumn(headers, "ul thpt", "ul_tpt", "ul_throughput", "ul throughput"),
                Earfcn = FindZipColumn(headers, "nr_earfcn", "nrfcn", "nrarfcn", "nr_arfcn", "arfcn", "dl_earfcn", "dl_frequency", "earfcn", "frequency", "freq"),
                VolteCall = FindZipColumn(headers, "volte call", "volte_call", "volte"),
                Band = FindZipColumn(headers, "primary_band", "primary band", "freq_band", "freq band", "frequency_band", "frequency band", "serving_band", "serving band", "lte_band", "nr_band", "5g_band", "operating_band", "working_band", "band"),
                Bler = FindZipColumn(headers, "bler"),
                AlphaLong = FindZipColumn(headers, "alpha long", "m_alpha_long"),
                AlphaShort = FindZipColumn(headers, "alpha short", "m_alpha_short"),
                NodebId = FindZipColumn(headers,
                    "nodeb id", "nodeb_id", "node_b_id", "nodeb", "node_b",
                    "enodeb id", "enodeb_id", "enodebid", "enodeb",
                    "enb id", "enb_id", "enbid", "enb",
                    "gnodeb id", "gnodeb_id", "gnodebid", "gnodeb",
                    "gnb id", "gnb_id", "gnbid", "gnb",
                    "site id", "site_id", "siteid"),
                Apps = FindZipColumn(headers, "running apps", "apps", "app_name"),
                PuschTx = FindZipColumn(headers, "pusch tx", "pusch_tx", "pusch"),
                Ta = FindZipColumn(headers, "ta"),
                Cqi = FindZipColumn(headers, "cqi"),
                Level = FindZipColumn(headers, "level"),
                Primary = FindZipColumnByName(headers, "primary"),
                PrimaryCellInfo = FindZipColumnByName(headers, "cellinfo_1", "primary_cell_info_1", "primary_cell_info", "cell_info", "cellinfo"),
                ImageName = FindZipColumn(headers, "image name", "image_name")
            };
        }

        private static int FindZipColumnByName(List<string> headers, params string[] candidates)
        {
            var candidateNames = candidates
                .Select(NormalizeZipColumnName)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            for (var i = 0; i < headers.Count; i++)
            {
                if (candidateNames.Contains(NormalizeZipColumnName(headers[i])))
                    return i;
            }

            return -1;
        }

        private static int FindZipColumn(List<string> headers, params string[] candidates)
        {
            for (var i = 0; i < headers.Count; i++)
            {
                var h = headers[i].ToLowerInvariant();
                foreach (var c in candidates)
                {
                    if (h.Contains(c.ToLowerInvariant())) return i;
                }
            }
            return -1;
        }

        private static string NormalizeZipColumnName(string? header)
        {
            if (string.IsNullOrWhiteSpace(header)) return "";
            return Regex.Replace(header.Trim(), @"[\s_\-\.\(\)\/]+", "").ToLowerInvariant();
        }

        private static string? GetZipCol(List<string> cols, int index)
        {
            if (index < 0 || index >= cols.Count) return null;
            return NormalizeZipText(cols[index]);
        }

        private static string? GetZipColByHeader(List<string> cols, List<string> headers, string headerName)
        {
            var idx = headers.FindIndex(h => h.Equals(headerName, StringComparison.OrdinalIgnoreCase) ||
                                             h.Contains(headerName, StringComparison.OrdinalIgnoreCase));
            return idx >= 0 && idx < cols.Count ? NormalizeZipText(cols[idx]) : null;
        }

        private static Dictionary<string, string>? ParseImageNameColors(string? imageName)
        {
            if (string.IsNullOrWhiteSpace(imageName)) return null;

            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            // 1. Support @@Metric(#HEX) format, e.g. indoor_test@@RSRP(#000000)@@RSRQ(#000000)...
            if (imageName.Contains("@@"))
            {
                var matches = Regex.Matches(imageName, @"([A-Za-z0-9_ ]+)\((#[0-9a-fA-F]+)\)");
                foreach (Match m in matches)
                {
                    var metric = m.Groups[1].Value.Trim();
                    var color = NormalizeColorHex(m.Groups[2].Value.Trim());
                    if (!string.IsNullOrWhiteSpace(metric) && !string.IsNullOrWhiteSpace(color))
                    {
                        dict[metric] = color;
                    }
                }
            }

            // 2. Support key:value or key=value format (comma, semicolon, or pipe separated)
            var parts = imageName.Split(new[] { ',', ';', '|' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var part in parts)
            {
                var kv = part.Trim().Split(new[] { ':', '=' }, 2);
                if (kv.Length != 2) continue;

                var metric = kv[0].Trim();
                var color = NormalizeColorHex(kv[1].Trim());
                if (!string.IsNullOrWhiteSpace(metric) && !string.IsNullOrWhiteSpace(color))
                {
                    dict[metric] = color;
                }
            }

            return dict.Count > 0 ? dict : null;
        }

        private static bool IsBlackHex(string? hex)
        {
            if (string.IsNullOrWhiteSpace(hex)) return false;
            var clean = hex.Trim().TrimStart('#');
            if (clean.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                clean = clean[2..];
            if (clean.Length == 8)
            {
                if (clean.StartsWith("FF", StringComparison.OrdinalIgnoreCase) || clean.StartsWith("00", StringComparison.OrdinalIgnoreCase))
                    clean = clean[2..];
                else
                    clean = clean[..6];
            }
            return clean.Equals("000000", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsNoCoverageRow(WalkTestLogRow row, string headerUpper)
        {
            // 1. Only rows/metrics that explicitly have black hex #000000 (@000000) are No Coverage
            if (row.MetricColors != null)
            {
                string? hex = GetHexColorFromRows(new List<WalkTestLogRow> { row }, headerUpper);
                if (IsBlackHex(hex)) return true;

                if (row.MetricColors.Values.Any(IsBlackHex))
                    return true;
            }

            // 2. If RSRP or RSRQ sentinel indicates no signal
            if (row.Rsrp.HasValue && (row.Rsrp.Value >= 100000 || row.Rsrp.Value <= -100000))
                return true;
            if (row.Rsrq.HasValue && (row.Rsrq.Value >= 100000 || row.Rsrq.Value <= -100000))
                return true;

            return false;
        }

        private static string? GetHexColorFromRows(List<WalkTestLogRow> rows, string headerUpper)
        {
            if (rows == null || rows.Count == 0) return null;

            string[] metricKeys = (headerUpper ?? "").ToUpperInvariant().Trim() switch
            {
                "PCI" => new[] { "PCI" },
                "NODEB_ID" or "NODEB" => new[] { "NodeB ID", "NodeB_ID", "NODEB_ID", "NodeB" },
                "CELL_ID" or "CI" or "CELLID" or "CID" => new[] { "CI", "Cell ID", "CELL_ID", "CellID" },
                "EARFCN" => new[] { "EARFCN" },
                "RSRP" => new[] { "RSRP" },
                "RSRQ" => new[] { "RSRQ" },
                "SINR" => new[] { "SINR" },
                "DL_THPT" => new[] { "DL THPT", "DL_THPT" },
                "UL_THPT" => new[] { "UL THPT", "UL_THPT" },
                "PUSCH_TX" => new[] { "PUSCH Tx", "PUSCH_TX" },
                "BLER" or "LTE_BLER" => new[] { "LTE BLER", "BLER" },
                "VOLTE" or "VOLTE_CALL" => new[] { "VoLTE Call", "VOLTE" },
                _ => new[] { headerUpper ?? "" }
            };

            foreach (var r in rows)
            {
                if (r.MetricColors == null) continue;
                foreach (var key in metricKeys)
                {
                    if (r.MetricColors.TryGetValue(key, out var colorHex) && !string.IsNullOrWhiteSpace(colorHex))
                    {
                        return colorHex.Trim();
                    }
                }
            }

            return null;
        }

        private static WalkTestLogRow? ParseZipRow(List<string> cols, ZipColumnMap map, long sessionId, ref int nextId, DateTime? fileBaseTime = null, bool earfcnWise = false)
        {
            var tsRaw = GetZipCol(cols, map.Timestamp);
            if (!string.IsNullOrWhiteSpace(tsRaw) && tsRaw.Contains("@@"))
                return null; // Discard legend/metadata header rows with shifted columns

            DateTime ts;
            if (!DateTime.TryParse(tsRaw, CultureInfo.InvariantCulture, DateTimeStyles.None, out ts))
            {
                // Handle relative timestamp formats like "14:56.6" (mm:ss.s or hh:mm:ss)
                var relMatch = Regex.Match(tsRaw ?? "", @"^(\d+):(\d+)(?:\.(\d+))?$");
                if (relMatch.Success)
                {
                    int part1 = int.Parse(relMatch.Groups[1].Value);
                    int part2 = int.Parse(relMatch.Groups[2].Value);
                    int ms = 0;
                    if (relMatch.Groups[3].Success && !string.IsNullOrEmpty(relMatch.Groups[3].Value))
                    {
                        var sub = relMatch.Groups[3].Value;
                        if (sub.Length == 1) ms = int.Parse(sub) * 100;
                        else if (sub.Length == 2) ms = int.Parse(sub) * 10;
                        else if (sub.Length >= 3) ms = int.Parse(sub[..3]);
                    }

                    if (fileBaseTime.HasValue)
                    {
                        ts = new DateTime(
                            fileBaseTime.Value.Year,
                            fileBaseTime.Value.Month,
                            fileBaseTime.Value.Day,
                            fileBaseTime.Value.Hour,
                            part1,
                            part2,
                            ms,
                            DateTimeKind.Unspecified);
                    }
                    else
                    {
                        ts = part1 >= 24
                            ? DateTime.Today.AddMinutes(part1).AddSeconds(part2).AddMilliseconds(ms)
                            : DateTime.Today.AddHours(part1).AddMinutes(part2).AddMilliseconds(ms);
                    }
                }
                else
                {
                    if (string.IsNullOrWhiteSpace(tsRaw))
                    {
                        ts = DateTime.Today.AddSeconds(nextId);
                    }
                    else
                    {
                        return null; // Discard corrupted/shifted CSV rows with unparseable timestamp text
                    }
                }
            }

            if (!IsZipPrimaryRegisteredRow(cols, map))
                return null;

            var provider = GetZipCol(cols, map.AlphaShort);
            if (string.IsNullOrWhiteSpace(provider)) provider = GetZipCol(cols, map.AlphaLong);

            var band = GetZipCol(cols, map.Band);
            var network = GetZipCol(cols, map.Network);
            var earfcn = GetZipCol(cols, map.Earfcn);
            var primaryCellInfo = GetZipCol(cols, map.PrimaryCellInfo);
            var primary = GetZipCol(cols, map.Primary);

            var imageNameRaw = GetZipCol(cols, map.ImageName);
            var metricColors = ParseImageNameColors(imageNameRaw);

            return new WalkTestLogRow
            {
                Id = nextId++,
                SessionId = (int)sessionId,
                Timestamp = ts,
                Lat = ParseFloatSafe(GetZipCol(cols, map.Lat)),
                Lon = ParseFloatSafe(GetZipCol(cols, map.Lon)),
                X = ParseFloatSafe(GetZipCol(cols, map.X)),
                Y = ParseFloatSafe(GetZipCol(cols, map.Y)),
                Network = network,
                Provider = CleanZipProvider(provider),
                Band = band,
                BandSheetName = ToBandSheetName(band, network, earfcn, string.IsNullOrWhiteSpace(primaryCellInfo) ? primary : primaryCellInfo, earfcnWise),
                Pci = GetZipCol(cols, map.Pci),
                Rsrp = ParseFloatSafe(GetZipCol(cols, map.Rsrp)),
                Rsrq = ParseFloatSafe(GetZipCol(cols, map.Rsrq)),
                Sinr = ParseFloatSafe(GetZipCol(cols, map.Sinr)),
                Mos = ParseFloatSafe(GetZipCol(cols, map.Mos)),
                Earfcn = GetZipCol(cols, map.Earfcn),
                Bler = GetZipCol(cols, map.Bler),
                VolteCall = GetZipCol(cols, map.VolteCall),
                DlTpt = GetZipCol(cols, map.DlTpt),
                UlTpt = GetZipCol(cols, map.UlTpt),
                NodeBId = GetZipCol(cols, map.NodebId),
                Apps = GetZipCol(cols, map.Apps),
                IndoorOutdoor = GetZipCol(cols, map.IndoorOutdoor),
                CellId = GetZipCol(cols, map.CellId),
                Ta = map.PuschTx >= 0 ? GetZipCol(cols, map.PuschTx) : GetZipCol(cols, map.Ta),
                Cqi = ParseFloatSafe(GetZipCol(cols, map.Cqi)),
                Level = ParseIntSafe(GetZipCol(cols, map.Level)),
                Primary = GetZipCol(cols, map.Primary),
                RawImageName = NormalizeZipText(imageNameRaw),
                MetricColors = metricColors
            };
        }

        private static bool IsZipPrimaryRegisteredRow(List<string> cols, ZipColumnMap map)
        {
            var primary = GetZipCol(cols, map.Primary);
            if (!string.IsNullOrWhiteSpace(primary) && !primary.Equals("Yes", StringComparison.OrdinalIgnoreCase))
                return false;

            var primaryCellInfo = GetZipCol(cols, map.PrimaryCellInfo);
            if (!string.IsNullOrWhiteSpace(primaryCellInfo))
                return primaryCellInfo.Contains("mRegistered=YES", StringComparison.OrdinalIgnoreCase);

            return true;
        }

        private static List<WalkTestLogRow> CleanZipRows(List<WalkTestLogRow> rows, bool earfcnWise = true)
        {
            var coordGroups = new Dictionary<string, List<WalkTestLogRow>>(StringComparer.Ordinal);
            var orderItems = new List<object>();
            var nonCoordSeen = new HashSet<string>(StringComparer.Ordinal);

            foreach (var r in rows)
            {
                if (!r.Timestamp.HasValue) continue;

                r.Provider = NormalizeZipText(r.Provider);
                r.Band = NormalizeZipText(r.Band);
                if (!HasUsableWifiBand(r)) continue;
                r.Network = NormalizeZipText(r.Network);
                r.Pci = NormalizeZipText(r.Pci);
                r.NodeBId = NormalizeZipText(r.NodeBId);
                r.CellId = NormalizeZipText(r.CellId);
                r.IndoorOutdoor = NormalizeZipText(r.IndoorOutdoor);
                r.Apps = NormalizeZipText(r.Apps);
                r.Bler = NormalizeZipText(r.Bler);

                // Re-resolve BandSheetName after Band/Network have been normalised
                if (r.IsWifi)
                {
                    r.BandSheetName = WifiBandName(r.Band);
                }
                else if (!earfcnWise)
                {
                    // In without-earfcn mode, ALWAYS strip any earfcn compound or discrete earfcn numbers and resolve purely to Band (e.g. B3)
                    r.BandSheetName = ToBandSheetName(r.Band, r.Network, r.Earfcn, r.Primary, false);
                }
                else if (string.IsNullOrWhiteSpace(r.BandSheetName) || r.BandSheetName.Equals("Unknown Band", StringComparison.OrdinalIgnoreCase))
                {
                    r.BandSheetName = ToBandSheetName(r.Band, r.Network, r.Earfcn, r.Primary, true);
                }

                if (string.IsNullOrWhiteSpace(r.NodeBId) && !string.IsNullOrWhiteSpace(r.CellId))
                {
                    var digits = Regex.Match(r.CellId, @"\d+").Value;
                    if (long.TryParse(digits, out var cidVal) && cidVal > 256)
                    {
                        r.NodeBId = (cidVal >> 8).ToString();
                    }
                }

                // Preserve valid coordinates (do not null out indoor pixel coordinates where Lat/Lon > 90)
                if (r.Lat.HasValue && (float.IsNaN(r.Lat.Value) || float.IsInfinity(r.Lat.Value))) r.Lat = null;
                if (r.Lon.HasValue && (float.IsNaN(r.Lon.Value) || float.IsInfinity(r.Lon.Value))) r.Lon = null;
                if (r.Lat == 0 && r.Lon == 0) { r.Lat = null; r.Lon = null; }

                if (r.X.HasValue && (float.IsNaN(r.X.Value) || float.IsInfinity(r.X.Value))) r.X = null;
                if (r.Y.HasValue && (float.IsNaN(r.Y.Value) || float.IsInfinity(r.Y.Value))) r.Y = null;
                if (r.X == 0 && r.Y == 0) { r.X = null; r.Y = null; }

                if (r.X.HasValue && r.Y.HasValue)
                {
                    var roundX = (float)Math.Round(r.X.Value, 2);
                    var roundY = (float)Math.Round(r.Y.Value, 2);

                    var coordKey = earfcnWise
                        ? $"{r.FileIndex}|{r.SessionId}|{r.BandSheetName}|XY|{roundX:F2}|{roundY:F2}"
                        : $"{r.FileIndex}|{r.SessionId}|XY|{roundX:F2}|{roundY:F2}";

                    if (!coordGroups.TryGetValue(coordKey, out var groupList))
                    {
                        groupList = new List<WalkTestLogRow>();
                        coordGroups[coordKey] = groupList;
                        orderItems.Add(coordKey);
                    }
                    groupList.Add(r);
                }
                else if (r.Lat.HasValue && r.Lon.HasValue)
                {
                    var roundLat = (float)Math.Round(r.Lat.Value, 6);
                    var roundLon = (float)Math.Round(r.Lon.Value, 6);

                    var coordKey = earfcnWise
                        ? $"{r.FileIndex}|{r.SessionId}|{r.BandSheetName}|GPS|{roundLat:F6}|{roundLon:F6}"
                        : $"{r.FileIndex}|{r.SessionId}|GPS|{roundLat:F6}|{roundLon:F6}";

                    if (!coordGroups.TryGetValue(coordKey, out var groupList))
                    {
                        groupList = new List<WalkTestLogRow>();
                        coordGroups[coordKey] = groupList;
                        orderItems.Add(coordKey);
                    }
                    groupList.Add(r);
                }
                else
                {
                    // Deduplicate non-coordinate rows
                    var nonCoordKey = $"{r.FileIndex}|{r.SessionId}|{r.Timestamp?.Ticks}|{r.Pci}|{r.Rsrp}|{r.Rsrq}|{r.Band}";
                    if (nonCoordSeen.Add(nonCoordKey))
                    {
                        orderItems.Add(r);
                    }
                }
            }

            var cleaned = new List<WalkTestLogRow>(orderItems.Count);

            foreach (var item in orderItems)
            {
                if (item is string coordKey)
                {
                    var group = coordGroups[coordKey];
                    WalkTestLogRow chosenRow;
                    if (group.Count == 1)
                    {
                        chosenRow = group[0];
                    }
                    else
                    {
                        // Deduplicate repeating (X, Y) coordinates: consider as 1 count.
                        // Consider the last row for repeating points.
                        chosenRow = group.Last();

                        // Ensure fallback metadata is not lost if only present on earlier rows
                        if (string.IsNullOrWhiteSpace(chosenRow.RawImageName))
                        {
                            var firstWithImage = group.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r.RawImageName));
                            if (firstWithImage != null) chosenRow.RawImageName = firstWithImage.RawImageName;
                        }
                        if (chosenRow.MetricColors == null || chosenRow.MetricColors.Count == 0)
                        {
                            var firstWithColors = group.FirstOrDefault(r => r.MetricColors != null && r.MetricColors.Count > 0);
                            if (firstWithColors != null) chosenRow.MetricColors = firstWithColors.MetricColors;
                        }
                    }
                    cleaned.Add(chosenRow);
                }
                else if (item is WalkTestLogRow nonCoordRow)
                {
                    cleaned.Add(nonCoordRow);
                }
            }

            for (var i = 0; i < cleaned.Count; i++) cleaned[i].Id = i + 1;

            return cleaned;
        }

        private static string? NormalizeZipText(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            var v = value.Trim().Trim('"').Trim('\'').Trim();
            if (v.Length == 0) return null;
            if (v.Equals("N/A", StringComparison.OrdinalIgnoreCase) ||
                v.Equals("Unknown", StringComparison.OrdinalIgnoreCase) ||
                v.Equals("null", StringComparison.OrdinalIgnoreCase))
                return null;
            return v;
        }

        private static List<string> ResolveSelectedBands(ZipReportUploadRequest? request, IFormCollection? form)
        {
            var values = new List<string>();
            if (request != null)
            {
                AddRawBandValues(values, request.BandFilter);

                if (request.Bands != null)
                {
                    foreach (var band in request.Bands)
                        AddRawBandValues(values, band);
                }
            }

            if (form != null)
            {
                AddFormBandValues(values, form, "BandFilter");
                AddFormBandValues(values, form, "BandFilters");
                AddFormBandValues(values, form, "Bands");
            }

            return values
                .Select(x => x.Trim())
                .Where(x => x.Length > 0)
                .Where(x => !x.Equals("ALL", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static void AddFormBandValues(List<string> values, IFormCollection form, string key)
        {
            if (!form.TryGetValue(key, out var formValues)) return;

            foreach (var value in formValues)
                AddRawBandValues(values, value);
        }

        private static void AddRawBandValues(List<string> values, string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;

            values.AddRange(raw
                .Split(new[] { ',', ';', '|' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim())
                .Where(x => x.Length > 0));
        }

        private static List<WalkTestLogRow> FilterZipRowsByBands(
            IEnumerable<WalkTestLogRow> rows,
            IReadOnlyCollection<string> selectedBands)
        {
            var wanted = selectedBands
                .Select(CanonicalZipBandKey)
                .Where(x => x.Length > 0)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            return rows
                .Where(row => wanted.Contains(CanonicalZipBandKey(row.BandSheetName)) || wanted.Contains(CanonicalZipBandKey(row.Band)))
                .ToList();
        }

        private static string CanonicalZipBandKey(string? value)
        {
            var text = NormalizeZipText(value);
            if (text == null) return "";

            var key = Regex.Replace(text, @"\s+", "", RegexOptions.CultureInvariant).ToUpperInvariant();
            if (key.StartsWith("BAND", StringComparison.Ordinal))
                key = "B" + key[4..];
            if (Regex.IsMatch(key, @"^\d{1,3}$"))
                key = "B" + key;
            return key;
        }

        private static ReportThresholdConfig? ExtractThresholdConfigFromImagePlot(ZipArchive archive)
        {
            var entry = archive.Entries.FirstOrDefault(e => e.FullName.EndsWith("image_plot.csv", StringComparison.OrdinalIgnoreCase));
            if (entry == null) return null;

            try
            {
                using var stream = entry.Open();
                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                var text = reader.ReadToEnd();
                var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToList();
                if (lines.Count < 2) return null;

                var headers = ParseCsvLine(lines[0]).Select(h => h.Trim()).ToList();
                var config = new ReportThresholdConfig { Source = "image_plot.csv" };

                var metrics = new Dictionary<string, Action<List<ThresholdRange>>>(StringComparer.OrdinalIgnoreCase)
                {
                    ["RSRP"] = ranges => config.Rsrp = ranges,
                    ["RSRQ"] = ranges => config.Rsrq = ranges,
                    ["SINR"] = ranges => config.Sinr = ranges,
                    ["DL_THPT"] = ranges => config.DlTpt = ranges,
                    ["UL_THPT"] = ranges => config.UlTpt = ranges,
                    ["LTE_BLER"] = ranges => config.Bler = ranges,
                    ["PUSCH_TX"] = ranges => config.PuschTx = ranges,
                    ["VOLTE_CALL"] = ranges => config.VolteCall = ranges
                };

                bool anyExtracted = false;

                foreach (var (metricName, setter) in metrics)
                {
                    int colIdx = headers.FindIndex(h => h.Equals(metricName, StringComparison.OrdinalIgnoreCase) ||
                        (metricName == "DL_THPT" && (h.Equals("DL THPT", StringComparison.OrdinalIgnoreCase) || h.Contains("dl", StringComparison.OrdinalIgnoreCase))) ||
                        (metricName == "UL_THPT" && (h.Equals("UL THPT", StringComparison.OrdinalIgnoreCase) || h.Contains("ul", StringComparison.OrdinalIgnoreCase))) ||
                        (metricName == "PUSCH_TX" && (h.Equals("PUSCH Tx", StringComparison.OrdinalIgnoreCase) || h.Contains("pusch", StringComparison.OrdinalIgnoreCase))) ||
                        (metricName == "LTE_BLER" && (h.Equals("LTE BLER", StringComparison.OrdinalIgnoreCase) || h.Contains("bler", StringComparison.OrdinalIgnoreCase))) ||
                        (metricName == "VOLTE_CALL" && (h.Equals("VoLTE Call", StringComparison.OrdinalIgnoreCase) || h.Contains("volte", StringComparison.OrdinalIgnoreCase))));

                    if (colIdx < 0) continue;

                    var colorValues = new Dictionary<string, List<double>>(StringComparer.OrdinalIgnoreCase);

                    for (int i = 1; i < lines.Count; i++)
                    {
                        var cols = ParseCsvLine(lines[i]);
                        if (colIdx >= cols.Count) continue;
                        var raw = cols[colIdx].Trim();
                        if (string.IsNullOrWhiteSpace(raw) || raw.StartsWith("#")) continue;

                        if (raw.Contains('@'))
                        {
                            var parts = raw.Split('@');
                            var valStr = parts[0].Trim();
                            var colHex = parts.Length > 1 ? NormalizeColorHex(parts[1].Trim()) : null;

                            if (!string.IsNullOrWhiteSpace(colHex) &&
                                !colHex.Equals("#000000", StringComparison.OrdinalIgnoreCase) &&
                                !colHex.Equals("#888888", StringComparison.OrdinalIgnoreCase))
                            {
                                if (double.TryParse(valStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var dVal))
                                {
                                    if (!colorValues.TryGetValue(colHex, out var list))
                                    {
                                        list = new List<double>();
                                        colorValues[colHex] = list;
                                    }
                                    list.Add(dVal);
                                }
                            }
                        }
                    }

                    if (colorValues.Count > 0)
                    {
                        var ranges = new List<ThresholdRange>();
                        foreach (var (hex, vals) in colorValues)
                        {
                            var min = vals.Min();
                            var max = vals.Max();
                            ranges.Add(new ThresholdRange($"{min:0.##} to {max:0.##}", min, max, hex));
                        }

                        ranges = ranges.OrderByDescending(r => r.Max).ToList();
                        setter(ranges);
                        anyExtracted = true;
                    }
                }

                return anyExtracted ? config : null;
            }
            catch
            {
                return null;
            }
        }

        private static ReportThresholdConfig ExtractThresholdConfigFromZip(ZipArchive archive)
        {
            var thresholds = ReportThresholdConfig.Hardcoded();
            var entry = archive.Entries
                .Where(e => e.FullName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) || e.FullName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                .FirstOrDefault(e => Path.GetFileName(e.FullName).StartsWith("ColorSettings", StringComparison.OrdinalIgnoreCase) ||
                                     Path.GetFileName(e.FullName).StartsWith("colorsetting", StringComparison.OrdinalIgnoreCase) ||
                                     Path.GetFileName(e.FullName).StartsWith("thresholds", StringComparison.OrdinalIgnoreCase));

            if (entry == null)
            {
                var fromPlot = ExtractThresholdConfigFromImagePlot(archive);
                return fromPlot ?? thresholds;
            }

            try
            {
                using var stream = entry.Open();
                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                var text = reader.ReadToEnd();

                if (entry.FullName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                {
                    var cfg = ReportThresholdConfig.FromColorSettingsJson(text, $"Zip color settings ({entry.Name})");
                    if (cfg != null) return cfg;
                }

                var lines = text
                    .Split('\n')
                    .Select(l => l.TrimEnd('\r'))
                    .Where(l => !string.IsNullOrWhiteSpace(l))
                    .ToList();

                if (lines.Count < 2) return thresholds;

                var headers = ParseCsvLine(lines[0]);
                var metricIndex = FindHeaderIndex(headers, "Metric");
                var typeIndex = FindHeaderIndex(headers, "Type");
                var minIndex = FindHeaderIndex(headers, "Min");
                var maxIndex = FindHeaderIndex(headers, "Max");
                var valueIndex = FindHeaderIndex(headers, "Value");
                var colorIndex = FindHeaderIndex(headers, "Color");
                var labelIndex = FindHeaderIndex(headers, "Label");

                if (metricIndex < 0 || typeIndex < 0 || colorIndex < 0) return thresholds;

                var rangesByMetric = new Dictionary<string, List<ThresholdRange>>(StringComparer.OrdinalIgnoreCase);

                foreach (var line in lines.Skip(1))
                {
                    var cols = ParseCsvLine(line);
                    var metric = GetThresholdZipCol(cols, metricIndex).Trim().ToUpperInvariant();
                    var type = GetThresholdZipCol(cols, typeIndex).Trim().ToUpperInvariant();
                    if (string.IsNullOrWhiteSpace(metric) || string.IsNullOrWhiteSpace(type)) continue;

                    var color = NormalizeColorHex(GetThresholdZipCol(cols, colorIndex));
                    var label = GetThresholdZipCol(cols, labelIndex);
                    ThresholdRange? range = null;

                    if (type == "RANGE")
                    {
                        var min = ParseDoubleSafe(GetThresholdZipCol(cols, minIndex));
                        var max = ParseDoubleSafe(GetThresholdZipCol(cols, maxIndex));
                        if (!min.HasValue || !max.HasValue) continue;
                        range = new ThresholdRange(label, min.Value, max.Value, color);
                    }
                    else if (type == "VALUE")
                    {
                        var value = GetThresholdZipCol(cols, valueIndex);
                        if (string.IsNullOrWhiteSpace(value)) continue;
                        range = new ThresholdRange(label, 0, 0, color) { ValueMatch = value.Trim() };
                    }

                    if (range == null) continue;

                    if (!rangesByMetric.TryGetValue(metric, out var ranges))
                    {
                        ranges = new List<ThresholdRange>();
                        rangesByMetric[metric] = ranges;
                    }

                    ranges.Add(range);
                }

                if (rangesByMetric.Count == 0) return thresholds;

                ApplyZipMetricRanges(rangesByMetric, "WIFI_RSSI", ranges => thresholds.WifiRssi = ranges);
                ApplyZipMetricRanges(rangesByMetric, "WIFI_LINK", ranges => thresholds.WifiLinkSpeed = ranges);
                ApplyZipMetricRanges(rangesByMetric, "LINK_SPEED", ranges => thresholds.WifiLinkSpeed = ranges);
                ApplyZipMetricRanges(rangesByMetric, "WIFI_CHANNEL", ranges => thresholds.WifiChannel = ranges);
                ApplyZipMetricRanges(rangesByMetric, "WIFI_BAND", ranges => thresholds.WifiBand = ranges);
                ApplyZipMetricRanges(rangesByMetric, "RSRP", ranges => thresholds.Rsrp = ranges);
                ApplyZipMetricRanges(rangesByMetric, "RSRQ", ranges => thresholds.Rsrq = ranges);
                ApplyZipMetricRanges(rangesByMetric, "SINR", ranges => thresholds.Sinr = ranges);
                ApplyZipMetricRanges(rangesByMetric, "DL_THPT", ranges => thresholds.DlTpt = ranges);
                ApplyZipMetricRanges(rangesByMetric, "UL_THPT", ranges => thresholds.UlTpt = ranges);
                ApplyZipMetricRanges(rangesByMetric, "EARFCN", ranges => thresholds.Earfcn = ranges);
                ApplyZipMetricRanges(rangesByMetric, "BLER", ranges => thresholds.Bler = ranges);
                ApplyZipMetricRanges(rangesByMetric, "LTE_BLER", ranges => thresholds.Bler = ranges);
                ApplyZipMetricRanges(rangesByMetric, "VOLTE", ranges => thresholds.VolteCall = ranges);
                ApplyZipMetricRanges(rangesByMetric, "VOLTE_CALL", ranges => thresholds.VolteCall = ranges);
                ApplyZipMetricRanges(rangesByMetric, "PUSCH_TX", ranges => thresholds.PuschTx = ranges);
                ApplyZipMetricRanges(rangesByMetric, "PCI", ranges => thresholds.Pci = ranges);
                ApplyZipMetricRanges(rangesByMetric, "NODEB_ID", ranges => thresholds.NodeBId = ranges);
                ApplyZipMetricRanges(rangesByMetric, "NODEB", ranges => thresholds.NodeBId = ranges);
                ApplyZipMetricRanges(rangesByMetric, "CELL_ID", ranges => thresholds.CellId = ranges);
                ApplyZipMetricRanges(rangesByMetric, "CI", ranges => thresholds.CellId = ranges);

                thresholds.Source = $"Log zip color settings ({Path.GetFileName(entry.FullName)})";

                var fromPlot = ExtractThresholdConfigFromImagePlot(archive);
                if (fromPlot != null)
                {
                    if (thresholds.Rsrp == null || thresholds.Rsrp.Count == 0) thresholds.Rsrp = fromPlot.Rsrp;
                    if (thresholds.Rsrq == null || thresholds.Rsrq.Count == 0) thresholds.Rsrq = fromPlot.Rsrq;
                    if (thresholds.Sinr == null || thresholds.Sinr.Count == 0) thresholds.Sinr = fromPlot.Sinr;
                    if (thresholds.DlTpt == null || thresholds.DlTpt.Count == 0) thresholds.DlTpt = fromPlot.DlTpt;
                    if (thresholds.UlTpt == null || thresholds.UlTpt.Count == 0) thresholds.UlTpt = fromPlot.UlTpt;
                    if (thresholds.Bler == null || thresholds.Bler.Count == 0) thresholds.Bler = fromPlot.Bler;
                    if (thresholds.PuschTx == null || thresholds.PuschTx.Count == 0) thresholds.PuschTx = fromPlot.PuschTx;
                    if (thresholds.VolteCall == null || thresholds.VolteCall.Count == 0) thresholds.VolteCall = fromPlot.VolteCall;
                }
            }
            catch
            {
                return thresholds;
            }

            return thresholds;
        }

        private static void ApplyZipMetricRanges(
            Dictionary<string, List<ThresholdRange>> rangesByMetric,
            string metric,
            Action<List<ThresholdRange>> apply)
        {
            if (rangesByMetric.TryGetValue(metric, out var ranges) && ranges.Count > 0)
                apply(ranges);
        }

        private static int FindHeaderIndex(List<string> headers, string name)
        {
            for (var i = 0; i < headers.Count; i++)
            {
                if (headers[i].Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
            return -1;
        }

        private static List<WalkTestSiteSummaryRow> ExtractSiteSummaryRowsFromZip(ZipArchive archive)
        {
            var list = new List<WalkTestSiteSummaryRow>();
            var entry = archive.Entries
                .Where(e => e.FullName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
                .FirstOrDefault(e => Path.GetFileName(e.FullName).StartsWith("SiteSummary", StringComparison.OrdinalIgnoreCase) ||
                                     Path.GetFileName(e.FullName).StartsWith("site_summary", StringComparison.OrdinalIgnoreCase) ||
                                     Path.GetFileName(e.FullName).StartsWith("sites", StringComparison.OrdinalIgnoreCase));

            if (entry == null) return list;

            try
            {
                using var stream = entry.Open();
                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                var lines = reader.ReadToEnd().Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToList();
                if (lines.Count < 2) return list;

                var headers = ParseCsvLine(lines[0]).Select(h => h.Trim()).ToList();

                for (var i = 1; i < lines.Count; i++)
                {
                    var cols = ParseCsvLine(lines[i]);
                    if (cols.Count < 2) continue;

                    list.Add(new WalkTestSiteSummaryRow
                    {
                        Source = GetZipColByHeader(cols, headers, "Source", "Optimized"),
                        Site = ParseIntSafe(GetZipColByHeader(cols, headers, "Site")),
                        SiteName = ParseIntSafe(GetZipColByHeader(cols, headers, "Site Name", "SiteName")),
                        Sector = GetZipColByHeader(cols, headers, "Sector"),
                        CellId = ParseIntSafe(GetZipColByHeader(cols, headers, "Cell ID", "CellId")),
                        SecId = ParseIntSafe(GetZipColByHeader(cols, headers, "Sec ID", "SecId")),
                        Latitude = ParseDoubleSafe(GetZipColByHeader(cols, headers, "Latitude", "Lat")),
                        Longitude = ParseDoubleSafe(GetZipColByHeader(cols, headers, "Longitude", "Lon")),
                        Tac = ParseIntSafe(GetZipColByHeader(cols, headers, "TAC")),
                        Pci = ParseIntSafe(GetZipColByHeader(cols, headers, "PCI")),
                        Azimuth = ParseIntSafe(GetZipColByHeader(cols, headers, "Azimuth")),
                        Height = ParseIntSafe(GetZipColByHeader(cols, headers, "Height")),
                        Band = ParseIntSafe(GetZipColByHeader(cols, headers, "Band")),
                        Earfcn = ParseIntSafe(GetZipColByHeader(cols, headers, "EARFCN")),
                        Bw = ParseIntSafe(GetZipColByHeader(cols, headers, "BW")),
                        MTilt = ParseIntSafe(GetZipColByHeader(cols, headers, "M Tilt", "MTilt")),
                        ETilt = ParseIntSafe(GetZipColByHeader(cols, headers, "E Tilt", "ETilt")),
                        TxPower = ParseDoubleSafe(GetZipColByHeader(cols, headers, "Tx Power", "TxPower")),
                        ReferenceSignalPower = ParseDoubleSafe(GetZipColByHeader(cols, headers, "Reference Signal Power")),
                        Frequency = GetZipColByHeader(cols, headers, "Frequency"),
                        Cluster = GetZipColByHeader(cols, headers, "Cluster"),
                        Technology = GetZipColByHeader(cols, headers, "Technology")
                    });
                }
            }
            catch { }

            return list;
        }

        private static string GetZipColByHeader(List<string> cols, List<string> headers, params string[] names)
        {
            foreach (var name in names)
            {
                var idx = FindHeaderIndex(headers, name);
                if (idx >= 0 && idx < cols.Count)
                    return cols[idx].Trim();
            }
            return "";
        }

        private static string GetThresholdZipCol(List<string> cols, int idx) =>
            idx >= 0 && idx < cols.Count ? cols[idx].Trim() : "";

        private static string CleanZipProvider(string? value) =>
            (value ?? "").Trim().Trim('"').Trim('\'');

        private static float? ParseFloatSafe(string? s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            var m = Regex.Match(s, @"-?\d+(\.\d+)?");
            return m.Success && float.TryParse(m.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
                ? v
                : (float?)null;
        }

        private static float? ClampKpiFloat(float? value, float min, float max)
        {
            if (!value.HasValue) return null;
            if (value.Value >= 100000 || value.Value <= -100000) return null;
            return value.Value;
        }

        private static string NormalizeColorHex(string color)
        {
            if (string.IsNullOrWhiteSpace(color)) return "#808080";

            var hex = color.Trim();
            if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                hex = hex[2..];
            hex = hex.TrimStart('#');

            if (hex.Length == 8)
            {
                // ColorSettings.csv uses Android AARRGGBB format (e.g. FF006400 = opaque dark green)
                // image_plot.csv uses RRGGBBAA format (e.g. F2303080 = red with 50% alpha)
                // Heuristic: if leading 2 chars are "FF" it's almost certainly AARRGGBB alpha prefix — strip them.
                // Otherwise treat as RRGGBBAA and strip trailing 2 chars.
                var leading = hex[..2].ToUpperInvariant();
                if (leading == "FF" || leading == "80" || leading == "00")
                {
                    // AARRGGBB — strip leading alpha
                    hex = hex[2..];
                }
                else
                {
                    // RRGGBBAA — strip trailing alpha
                    hex = hex[..6];
                }
            }

            return hex.Length == 6 ? $"#{hex.ToUpperInvariant()}" : "#808080";
        }

        private static double? ParseDoubleSafe(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            return double.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : null;
        }

        private static int? ParseIntSafe(string? s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            var m = Regex.Match(s, @"-?\d+");
            return m.Success && int.TryParse(m.Value, out var v) ? v : (int?)null;
        }

        private static List<string> ParseCsvLine(string line)
        {
            var result = new List<string>();
            var sb = new StringBuilder();
            var inQuotes = false;

            for (var i = 0; i < line.Length; i++)
            {
                var c = line[i];
                if (inQuotes)
                {
                    if (c == '"')
                    {
                        if (i + 1 < line.Length && line[i + 1] == '"')
                        {
                            sb.Append('"');
                            i++;
                        }
                        else
                        {
                            inQuotes = false;
                        }
                    }
                    else
                    {
                        sb.Append(c);
                    }
                }
                else
                {
                    if (c == '"') inQuotes = true;
                    else if (c == ',')
                    {
                        result.Add(sb.ToString());
                        sb.Clear();
                    }
                    else sb.Append(c);
                }
            }

            result.Add(sb.ToString());
            return result;
        }

        /// <summary>
        /// Downloads every distinct chart image (one per session x header) that the report can
        /// reference, so they can be embedded as real pictures instead of hyperlinked / _xlfn.IMAGE()
        /// formulas. A failed or missing image simply results in a null entry - callers fall back to
        /// a text placeholder rather than failing the whole report.
        /// </summary>
        private async Task<IReadOnlyDictionary<string, byte[]?>> FetchReportImagesAsync(
            List<int> sessionIds,
            CancellationToken cancellationToken)
        {
            // Only fetch map plot images over HTTP (legends are created dynamically by the backend)
            var urls = sessionIds
                .SelectMany(sessionId => ImageHeaders.Union(WifiImageHeaders).Select(header => BuildImageUrl(sessionId, header)))
                .Distinct()
                .ToList();

            var result = new ConcurrentDictionary<string, byte[]?>(StringComparer.OrdinalIgnoreCase);
            var client = _httpClientFactory.CreateClient("WalkTestReportImages");
            client.Timeout = TimeSpan.FromSeconds(3); // Fast 3s timeout for non-existent image checks

            using var throttle = new SemaphoreSlim(32); // High concurrency for fast parallel downloads

            var downloadTasks = urls.Select(async url =>
            {
                await throttle.WaitAsync(cancellationToken);
                try
                {
                    using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                    if (response.IsSuccessStatusCode)
                        result[url] = await response.Content.ReadAsByteArrayAsync(cancellationToken);
                    else
                        result[url] = null; // e.g. 404 - image not generated for this session/header yet
                }
                catch
                {
                    result[url] = null; // network/timeout failure - don't fail the whole report
                }
                finally
                {
                    throttle.Release();
                }
            });

            await Task.WhenAll(downloadTasks);
            return result;
        }

        private async Task<List<WalkTestLogRow>> QueryWalkTestRowsAsync(
            WalkTestExcelReportRequest request,
            List<int> sessionIds,
            bool earfcnWise = true)
        {
            var limit = request.Limit.HasValue
                ? Math.Clamp(request.Limit.Value, 1, 500_000)
                : 200_000;

            var query = _db.tbl_network_log
                .AsNoTracking()
                .Where(x =>
                    x.session_id.HasValue &&
                    sessionIds.Contains(x.session_id.Value) &&
                    x.timestamp != null);

            if (request.StartDate.HasValue)
                query = query.Where(x => x.timestamp >= request.StartDate.Value);

            if (request.EndDate.HasValue)
                query = query.Where(x => x.timestamp < request.EndDate.Value.AddDays(1));

            var provider = request.Provider?.Trim();
            if (!string.IsNullOrWhiteSpace(provider))
            {
                query = query.Where(x =>
                    (x.m_alpha_short != null && EF.Functions.Like(x.m_alpha_short, $"%{provider}%")) ||
                    (x.m_alpha_long != null && EF.Functions.Like(x.m_alpha_long, $"%{provider}%")));
            }

            var networkType = request.NetworkType?.Trim();
            if (!string.IsNullOrWhiteSpace(networkType) &&
                !networkType.Equals("All", StringComparison.OrdinalIgnoreCase))
            {
                query = query.Where(x => x.network != null && EF.Functions.Like(x.network, $"%{networkType}%"));
            }

            var resultRows = await query
                .OrderBy(x => x.id)
                .Take(limit)
                .Select(x => new WalkTestLogRow
                {
                    Id = (int)x.id,
                    SessionId = x.session_id ?? 0,
                    Timestamp = x.timestamp,
                    Lat = x.lat,
                    Lon = x.lon,
                    IndoorOutdoor = x.indoor_outdoor,
                    Network = x.network,
                    WifiRssi = x.rssi,
                    WifiChannel = x.channel,
                    WifiPrimaryCellInfo = x.primary_cell_info_1,
                    PrimaryCellInfo = x.primary_cell_info_1,
                    Provider = x.m_alpha_short ?? x.m_alpha_long,
                    Band = x.band,
                    BandSheetName = string.IsNullOrWhiteSpace(x.band) ? "Band" : x.band,
                    Pci = x.pci,
                    Rsrp = x.rsrp,
                    Rsrq = x.rsrq,
                    Sinr = x.sinr,
                    DlTpt = x.dl_tpt,
                    UlTpt = x.ul_tpt,
                    Mos = x.mos,
                    Apps = x.apps ?? x.app_name,
                    NodeBId = x.nodeb_id,
                    CellId = x.cell_id,
                    Earfcn = x.earfcn,
                    ExtraJson = x.extra_json,
                    Bler = x.bler,
                    VolteCall = x.volte_call,
                    Cqi = x.cqi,
                    Ta = x.ta ?? ExtractPuschTxFromPrimaryCellInfo(x.primary_cell_info_1),
                    Level = x.level,
                    Primary = x.primary,
                    RawImageName = x.image_path,
                    MetricColors = ParseImageNameColors(x.image_path)
                })
                .ToListAsync(HttpContext.RequestAborted);

            foreach (var row in resultRows)
            {
                if (string.IsNullOrWhiteSpace(row.Ta))
                    row.Ta = ExtractPuschTxFromPrimaryCellInfo(row.Primary);

                if (string.IsNullOrWhiteSpace(row.NodeBId) && !string.IsNullOrWhiteSpace(row.CellId))
                {
                    var digits = Regex.Match(row.CellId, @"\d+").Value;
                    if (long.TryParse(digits, out var cidVal) && cidVal > 256)
                    {
                        row.NodeBId = (cidVal >> 8).ToString();
                    }
                }

                PopulateWifiReportFields(row);
                if (!row.IsWifi)
                    row.BandSheetName = ResolveReportBandSheetName(row, earfcnWise);
            }

            return SelectReportCaptureRows(resultRows);
        }

        private static string? ExtractPuschTxFromPrimaryCellInfo(string? primaryCellInfo)
        {
            if (string.IsNullOrWhiteSpace(primaryCellInfo)) return null;

            var match = Regex.Match(primaryCellInfo, @"(?:mPuschTx|pusch_tx|mTxPower|txPower)\s*=\s*(-?\d+(\.\d+)?)", RegexOptions.IgnoreCase);
            return match.Success ? match.Groups[1].Value : null;
        }

        private async Task<List<WalkTestSiteSummaryRow>> QuerySiteSummaryRowsAsync(int projectId)
        {
            var optimizedRows = await QuerySiteSummaryRowsRawAsync(
                projectId,
                isOptimized: true,
                excludedSourceIds: null);

            var optimizedSourceIds = optimizedRows
                .Select(x => x.SourceId)
                .Where(x => x > 0)
                .Distinct()
                .ToList();

            var baseRows = await QuerySiteSummaryRowsRawAsync(
                projectId,
                isOptimized: false,
                excludedSourceIds: optimizedSourceIds);

            return optimizedRows
                .Concat(baseRows)
                .OrderBy(x => x.Site ?? int.MaxValue)
                .ThenBy(x => x.Sector)
                .ThenBy(x => x.CellId ?? int.MaxValue)
                .ToList();
        }

        private async Task<List<WalkTestSiteSummaryRow>> QuerySiteSummaryRowsRawAsync(
            int projectId,
            bool isOptimized,
            IReadOnlyCollection<int>? excludedSourceIds)
        {
            var conn = _db.Database.GetDbConnection();
            if (conn.State != System.Data.ConnectionState.Open)
                await conn.OpenAsync(HttpContext.RequestAborted);

            await using var command = conn.CreateCommand();
            var table = isOptimized ? "site_prediction_optimized" : "site_prediction";
            var sourceIdColumn = isOptimized ? "site_prediction_id" : "id";
            var versionSelect = isOptimized ? "version" : "NULL AS version";
            var statusSelect = isOptimized ? "status" : "NULL AS status";
            var secIdSelect = isOptimized ? "sec_id" : "NULL AS sec_id";
            var orderBy = isOptimized
                ? "ORDER BY COALESCE(updated_at, created_at) DESC, id"
                : "ORDER BY site, sector, cell_id";

            var excludeClause = "";
            if (!isOptimized && excludedSourceIds?.Count > 0)
            {
                var names = new List<string>();
                var index = 0;
                foreach (var id in excludedSourceIds)
                {
                    var name = $"@excluded{index++}";
                    names.Add(name);
                    AddCommandParameter(command, name, id);
                }
                excludeClause = $" AND id NOT IN ({string.Join(",", names)})";
            }

            command.CommandText = $@"
                SELECT
                    {sourceIdColumn} AS source_id,
                    {versionSelect},
                    {statusSelect},
                    site, site_name, sector, cell_id, {secIdSelect},
                    latitude, longitude, tac, pci, azimuth, height, band, earfcn, bw,
                    m_tilt, e_tilt, tx_power, reference_signal_power, frequency, cluster, technology
                FROM {table}
                WHERE tbl_project_id = @projectId{excludeClause}
                {orderBy};";
            AddCommandParameter(command, "@projectId", projectId);

            var rows = new List<WalkTestSiteSummaryRow>();
            await using var reader = await command.ExecuteReaderAsync(HttpContext.RequestAborted);
            while (await reader.ReadAsync(HttpContext.RequestAborted))
            {
                rows.Add(new WalkTestSiteSummaryRow
                {
                    Source = isOptimized ? "Optimized" : "Original",
                    SourceId = ReadReportInt(reader, "source_id") ?? 0,
                    Version = ReadReportInt(reader, "version"),
                    Status = ReadReportString(reader, "status"),
                    Site = ReadReportInt(reader, "site"),
                    SiteName = ReadReportInt(reader, "site_name"),
                    Sector = ReadReportString(reader, "sector"),
                    CellId = ReadReportInt(reader, "cell_id"),
                    SecId = ReadReportInt(reader, "sec_id"),
                    Latitude = ReadReportDouble(reader, "latitude"),
                    Longitude = ReadReportDouble(reader, "longitude"),
                    Tac = ReadReportInt(reader, "tac"),
                    Pci = ReadReportInt(reader, "pci"),
                    Azimuth = ReadReportInt(reader, "azimuth"),
                    Height = ReadReportInt(reader, "height"),
                    Band = ReadReportInt(reader, "band"),
                    Earfcn = ReadReportInt(reader, "earfcn"),
                    Bw = ReadReportInt(reader, "bw"),
                    MTilt = ReadReportInt(reader, "m_tilt"),
                    ETilt = ReadReportInt(reader, "e_tilt"),
                    TxPower = ReadReportDouble(reader, "tx_power"),
                    ReferenceSignalPower = ReadReportDouble(reader, "reference_signal_power"),
                    Frequency = ReadReportString(reader, "frequency"),
                    Cluster = ReadReportString(reader, "cluster"),
                    Technology = ReadReportString(reader, "technology")
                });
            }

            return rows;
        }

        private static void AddCommandParameter(DbCommand command, string name, object? value)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value ?? DBNull.Value;
            command.Parameters.Add(parameter);
        }

        private static string? ReadReportString(DbDataReader reader, string name)
        {
            var ordinal = reader.GetOrdinal(name);
            return reader.IsDBNull(ordinal)
                ? null
                : Convert.ToString(reader.GetValue(ordinal), CultureInfo.InvariantCulture);
        }

        private static int? ReadReportInt(DbDataReader reader, string name)
        {
            var ordinal = reader.GetOrdinal(name);
            if (reader.IsDBNull(ordinal)) return null;

            var value = reader.GetValue(ordinal);
            if (value is int i) return i;
            if (value is long l) return l > int.MaxValue || l < int.MinValue ? null : (int)l;
            if (value is decimal dec) return dec > int.MaxValue || dec < int.MinValue ? null : (int)dec;
            if (value is double dbl) return dbl > int.MaxValue || dbl < int.MinValue ? null : (int)dbl;

            var text = Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim();
            if (string.IsNullOrWhiteSpace(text)) return null;
            if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)) return parsed;
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedDouble) &&
                   parsedDouble <= int.MaxValue &&
                   parsedDouble >= int.MinValue
                ? (int)parsedDouble
                : null;
        }

        private static double? ReadReportDouble(DbDataReader reader, string name)
        {
            var ordinal = reader.GetOrdinal(name);
            if (reader.IsDBNull(ordinal)) return null;

            var value = reader.GetValue(ordinal);
            if (value is double d) return d;
            if (value is float f) return f;
            if (value is decimal dec) return (double)dec;

            var text = Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim();
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : null;
        }

        private static List<(string DisplayTitle, string BandSheetName, List<WalkTestLogRow> BandRows)> CreateBandBlocks(
            List<WalkTestLogRow> rows,
            bool earfcnWise = true,
            IReadOnlyDictionary<string, byte[]?>? imageBytesByUrl = null)
        {
            var blocks = new List<(string DisplayTitle, string BandSheetName, List<WalkTestLogRow> BandRows)>();

            if (!earfcnWise)
            {
                // Without EARFCN mode: no band-wise and no earfcn-wise filter.
                // Group by uploaded log file / session.
                // Check if a .png map image is available for that log file.
                // If a .png is available, create a separate column for it!

                var distinctFileIndexes = rows
                    .Select(x => x.FileIndex)
                    .Distinct()
                    .OrderBy(x => x)
                    .ToList();

                var fileIndexesFromImages = imageBytesByUrl?.Keys
                    .Select(k =>
                    {
                        var m = Regex.Match(k, @"^(?:file|idx)_(\d+)_", RegexOptions.IgnoreCase);
                        return m.Success && int.TryParse(m.Groups[1].Value, out var idx) ? (int?)idx : null;
                    })
                    .Where(idx => idx.HasValue)
                    .Select(idx => idx!.Value)
                    .Distinct()
                    .ToList() ?? new List<int>();

                var allKnownFileIndexes = distinctFileIndexes
                    .Union(fileIndexesFromImages)
                    .OrderBy(x => x)
                    .ToList();

                var distinctSessionIds = rows
                    .Select(x => x.SessionId)
                    .Where(s => s > 0)
                    .Distinct()
                    .OrderBy(s => s)
                    .ToList();

                bool multiFile = allKnownFileIndexes.Count > 1;
                bool multiSession = !multiFile && distinctSessionIds.Count > 1;

                var logGroups = multiFile
                    ? allKnownFileIndexes.Select(fIdx => (
                        FileIndex: fIdx,
                        SessionId: rows.Where(x => x.FileIndex == fIdx).Select(x => x.SessionId).FirstOrDefault(s => s > 0),
                        SourceFileName: rows.Where(x => x.FileIndex == fIdx).Select(x => x.SourceFileName).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)),
                        Rows: rows.Where(x => x.FileIndex == fIdx).ToList()
                    )).ToList()
                    : multiSession
                        ? distinctSessionIds.Select(sid => (
                            FileIndex: rows.Where(x => x.SessionId == sid).Select(x => x.FileIndex).FirstOrDefault(),
                            SessionId: sid,
                            SourceFileName: rows.Where(x => x.SessionId == sid).Select(x => x.SourceFileName).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)),
                            Rows: rows.Where(x => x.SessionId == sid).ToList()
                        )).ToList()
                        : new[] { (
                            FileIndex: rows.Select(x => x.FileIndex).FirstOrDefault(),
                            SessionId: rows.Select(x => x.SessionId).FirstOrDefault(s => s > 0),
                            SourceFileName: rows.Select(x => x.SourceFileName).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)),
                            Rows: rows
                        ) }.ToList();

                for (int i = 0; i < logGroups.Count; i++)
                {
                    var group = logGroups[i];
                    var groupRows = group.Rows.Where(x => x.Timestamp.HasValue).ToList();
                    if (groupRows.Count == 0) groupRows = group.Rows;

                    int fIdx = group.FileIndex;
                    int sid = group.SessionId;
                    string? sName = group.SourceFileName;

                    string displayTitle;
                    if (logGroups.Count > 1)
                    {
                        displayTitle = !string.IsNullOrWhiteSpace(sName)
                            ? sName
                            : $"Log {i + 1}";
                    }
                    else
                    {
                        displayTitle = "Combined";
                    }

                    // Check if .png map image is available for this log file
                    bool hasPng = false;
                    if (imageBytesByUrl != null && imageBytesByUrl.Count > 0)
                    {
                        // 1. Check if imageBytesByUrl contains any keys specifically tagged for this file/session
                        hasPng = imageBytesByUrl.Keys.Any(k =>
                            k.StartsWith($"file_{fIdx}_", StringComparison.OrdinalIgnoreCase) ||
                            k.StartsWith($"idx_{fIdx}_", StringComparison.OrdinalIgnoreCase) ||
                            (!string.IsNullOrWhiteSpace(sName) && k.StartsWith($"{sName}_", StringComparison.OrdinalIgnoreCase)) ||
                            (sid > 0 && k.StartsWith($"{sid}_", StringComparison.OrdinalIgnoreCase))
                        );

                        // 2. Also check if TryResolveMapImage can resolve at least one map image for any ImageHeader
                        if (!hasPng)
                        {
                            var fIdxList = new[] { fIdx };
                            var sNameList = string.IsNullOrWhiteSpace(sName) ? null : new[] { sName };
                            var sidList = sid > 0 ? new[] { sid } : null;
                            var candBands = groupRows.Select(x => x.Band).Where(b => !string.IsNullOrWhiteSpace(b)).Distinct().ToList();

                            hasPng = GetPlotHeaders(groupRows).Any(h =>
                                TryResolveMapImage(imageBytesByUrl, sid, h,
                                                   bandName: null,
                                                   earfcns: groupRows.Select(x => x.Earfcn),
                                                   fileIndex: fIdx,
                                                   sourceFileName: sName,
                                                   fileIndexes: fIdxList,
                                                   sourceFileNames: sNameList,
                                                   sessionIds: sidList,
                                                   candidateBands: candBands) != null
                            );
                        }
                    }
                    else
                    {
                        hasPng = true;
                    }

                    if (hasPng)
                    {
                        blocks.Add((displayTitle, displayTitle, groupRows));
                    }
                }

                // Fallback: If no blocks matched .png check (e.g. no images at all), add 1 combined block so report generates
                if (blocks.Count == 0)
                {
                    var validRows = rows.Where(x => x.Timestamp.HasValue).ToList();
                    if (validRows.Count == 0) validRows = rows;
                    blocks.Add(("Combined", "Combined", validRows));
                }

                return blocks;
            }

            var validBandedRows = rows
                .Where(x => !string.IsNullOrWhiteSpace(x.BandSheetName) &&
                            !x.BandSheetName.Equals("Unknown Band", StringComparison.OrdinalIgnoreCase) &&
                            !x.BandSheetName.Equals("Unknown", StringComparison.OrdinalIgnoreCase))
                .ToList();

            var groupedByBand = validBandedRows
                .GroupBy(x => x.BandSheetName)
                .OrderBy(g => BandSortKey(g.Key), StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var g in groupedByBand)
            {
                blocks.Add((g.Key, g.Key, g.ToList()));
            }

            return blocks;
        }

        private static XlsxWorkbook BuildWorkbook(
            string projectName,
            List<int> sessionIds,
            List<WalkTestLogRow> rows,
            List<WalkTestSiteSummaryRow> siteRows,
            IReadOnlyDictionary<string, byte[]?> imageBytesByUrl,
            ReportThresholdConfig thresholds,
            string reportMode = "separate",
            bool filterByImageName = true,
            bool showSampleCount = false,
            List<string>? customSheetNames = null,
            bool earfcnWise = true,
            Action<int, string>? onProgress = null)
        {
            var workbook = new XlsxWorkbook();
            onProgress?.Invoke(50, "Generating Site Summary sheet...");
            workbook.Sheets.Add(BuildSiteSummarySheet(projectName, sessionIds, rows, siteRows));

            var bandGroups = rows
                .Where(x => !string.IsNullOrWhiteSpace(x.BandSheetName) &&
                            !x.BandSheetName.Equals("Unknown Band", StringComparison.OrdinalIgnoreCase) &&
                            !x.BandSheetName.Equals("Unknown", StringComparison.OrdinalIgnoreCase))
                .GroupBy(x => x.BandSheetName)
                .OrderBy(x => BandSortKey(x.Key), StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (string.Equals(reportMode, "combined", StringComparison.OrdinalIgnoreCase))
            {
                var fileGroupIds = rows
                    .Select(x => x.FileGroup)
                    .Distinct()
                    .OrderBy(x => x)
                    .ToList();

                if (fileGroupIds.Count > 1)
                {
                    for (int idx = 0; idx < fileGroupIds.Count; idx++)
                    {
                        int fg = fileGroupIds[idx];
                        int pct = 52 + (int)(33.0 * (idx + 1) / fileGroupIds.Count);
                        onProgress?.Invoke(pct, $"Generating Combined Group {fg} ({idx + 1}/{fileGroupIds.Count})...");
                        var fgRows = rows.Where(x => x.FileGroup == fg).ToList();
                        var fgBandBlocks = CreateBandBlocks(fgRows, earfcnWise, imageBytesByUrl);

                        string sheetTitle;
                        if (customSheetNames != null && idx < customSheetNames.Count && !string.IsNullOrWhiteSpace(customSheetNames[idx]))
                        {
                            sheetTitle = SanitizeExcelSheetName(customSheetNames[idx]);
                        }
                        else
                        {
                            sheetTitle = $"Combined Group {fg}";
                        }

                        workbook.Sheets.Add(BuildCombinedBandSheet(
                            fgBandBlocks, fgRows, imageBytesByUrl, thresholds,
                            filterByImageName, showSampleCount, sheetTitle, earfcnWise));
                    }
                }
                else
                {
                    onProgress?.Invoke(65, "Generating Combined sheet...");
                    var bandBlocks = CreateBandBlocks(rows, earfcnWise, imageBytesByUrl);

                    string sheetTitle = (customSheetNames != null && customSheetNames.Count > 0 && !string.IsNullOrWhiteSpace(customSheetNames[0]))
                        ? SanitizeExcelSheetName(customSheetNames[0])
                        : "Combined";

                    workbook.Sheets.Add(BuildCombinedBandSheet(
                        bandBlocks, rows, imageBytesByUrl, thresholds,
                        filterByImageName, showSampleCount, sheetTitle, earfcnWise));
                }
            }
            else
            {
                if (!earfcnWise)
                {
                    onProgress?.Invoke(65, "Generating Combined sheet...");
                    var validRows = rows.Where(x => x.Timestamp.HasValue).ToList();
                    if (validRows.Count == 0) validRows = rows;
                    if (validRows.Any(r => r.IsWifi) && validRows.Any(r => !r.IsWifi))
                        workbook.Sheets.Add(BuildCombinedBandSheet(CreateBandBlocks(validRows, false, imageBytesByUrl),
                            validRows, imageBytesByUrl, thresholds, filterByImageName, showSampleCount, "Combined", false));
                    else
                        workbook.Sheets.Add(BuildBandSheet("Combined", validRows, rows, imageBytesByUrl, thresholds, filterByImageName, showSampleCount, earfcnWise));
                }
                else
                {
                    int totalBands = bandGroups.Count;
                    for (int idx = 0; idx < totalBands; idx++)
                    {
                        var group = bandGroups[idx];
                        int pct = 52 + (int)(33.0 * (idx + 1) / Math.Max(1, totalBands));
                        onProgress?.Invoke(pct, $"Generating sheet for {group.Key} ({idx + 1}/{totalBands})...");
                        workbook.Sheets.Add(BuildBandSheet(group.Key, group.ToList(), rows, imageBytesByUrl, thresholds, filterByImageName, showSampleCount, earfcnWise));
                    }
                }
            }

            onProgress?.Invoke(86, "Sheets generated. Finalizing layout...");
            return workbook;
        }

        private static string ResolveReportMode(ZipReportUploadRequest? request, IFormCollection? form)
        {
            string? raw = request?.ReportMode;
            if (form != null)
            {
                if (form.TryGetValue("ReportMode", out var v1) && !string.IsNullOrWhiteSpace(v1)) raw = v1.ToString();
                else if (form.TryGetValue("SheetMode", out var v2) && !string.IsNullOrWhiteSpace(v2)) raw = v2.ToString();
                else if (form.TryGetValue("Mode", out var v3) && !string.IsNullOrWhiteSpace(v3)) raw = v3.ToString();
                else if (form.TryGetValue("ReportType", out var v4) && !string.IsNullOrWhiteSpace(v4)) raw = v4.ToString();
                else if (form.TryGetValue("Combined", out var v5) && !string.IsNullOrWhiteSpace(v5)) raw = "combined";
                else if (form.TryGetValue("Seperate", out var v6) && !string.IsNullOrWhiteSpace(v6)) raw = "separate";
                else if (form.TryGetValue("Separate", out var v7) && !string.IsNullOrWhiteSpace(v7)) raw = "separate";
            }

            if (!string.IsNullOrWhiteSpace(raw) && raw.Trim().StartsWith("comb", StringComparison.OrdinalIgnoreCase))
            {
                return "combined";
            }

            return "separate";
        }

        private static bool ResolveEarfcnWise(
            string? earfcnMode,
            bool? earfcnWise,
            IFormCollection? form = null,
            IQueryCollection? query = null)
        {
            if (earfcnWise.HasValue)
                return earfcnWise.Value;

            if (form != null)
            {
                if (form.TryGetValue("WithoutEarfcnWise", out var vWithout) ||
                    form.TryGetValue("WithoutEarfcn", out vWithout) ||
                    form.TryGetValue("without_earfcn_wise", out vWithout) ||
                    form.TryGetValue("without_earfcn", out vWithout))
                {
                    var s = vWithout.ToString().Trim().ToLowerInvariant();
                    if (s == "true" || s == "1" || s == "yes")
                        return false;
                }

                if (form.TryGetValue("EarfcnMode", out var v1) && !string.IsNullOrWhiteSpace(v1)) earfcnMode = v1.ToString();
                else if (form.TryGetValue("earfcn_mode", out var v2) && !string.IsNullOrWhiteSpace(v2)) earfcnMode = v2.ToString();
                else if (form.TryGetValue("EarfcnOption", out var v3) && !string.IsNullOrWhiteSpace(v3)) earfcnMode = v3.ToString();
                else if (form.TryGetValue("EarfcnWise", out var v4) && !string.IsNullOrWhiteSpace(v4)) earfcnMode = v4.ToString();
                else if (form.TryGetValue("earfcn_wise", out var v5) && !string.IsNullOrWhiteSpace(v5)) earfcnMode = v5.ToString();
                else if (form.TryGetValue("SeparateEarfcn", out var v6) && !string.IsNullOrWhiteSpace(v6)) earfcnMode = v6.ToString();
            }

            if (string.IsNullOrWhiteSpace(earfcnMode) && query != null)
            {
                if (query.TryGetValue("WithoutEarfcnWise", out var qWithout) ||
                    query.TryGetValue("WithoutEarfcn", out qWithout) ||
                    query.TryGetValue("without_earfcn_wise", out qWithout) ||
                    query.TryGetValue("without_earfcn", out qWithout))
                {
                    var s = qWithout.ToString().Trim().ToLowerInvariant();
                    if (s == "true" || s == "1" || s == "yes")
                        return false;
                }

                if (query.TryGetValue("EarfcnMode", out var q1) && !string.IsNullOrWhiteSpace(q1)) earfcnMode = q1.ToString();
                else if (query.TryGetValue("earfcn_mode", out var q2) && !string.IsNullOrWhiteSpace(q2)) earfcnMode = q2.ToString();
                else if (query.TryGetValue("EarfcnOption", out var q3) && !string.IsNullOrWhiteSpace(q3)) earfcnMode = q3.ToString();
                else if (query.TryGetValue("EarfcnWise", out var q4) && !string.IsNullOrWhiteSpace(q4)) earfcnMode = q4.ToString();
                else if (query.TryGetValue("earfcn_wise", out var q5) && !string.IsNullOrWhiteSpace(q5)) earfcnMode = q5.ToString();
                else if (query.TryGetValue("SeparateEarfcn", out var q6) && !string.IsNullOrWhiteSpace(q6)) earfcnMode = q6.ToString();
            }

            if (!string.IsNullOrWhiteSpace(earfcnMode))
            {
                var raw = earfcnMode.Trim().ToLowerInvariant();
                if (raw.Contains("without") || raw == "false" || raw == "0" || raw == "no")
                    return false;
                if (raw.Contains("wise") || raw == "true" || raw == "1" || raw == "yes" || raw == "separate")
                    return true;
            }

            // Default to true (earfcn wise) for backward compatibility
            return true;
        }

        private static List<IFormFile> ResolveUploadedFiles(ZipReportUploadRequest request, HttpRequest? httpRequest = null)
        {
            var files = new List<IFormFile>();
            if (httpRequest != null && httpRequest.HasFormContentType && httpRequest.Form.Files.Count > 0)
            {
                foreach (var f in httpRequest.Form.Files)
                {
                    if (f != null && f.Length > 0 && !files.Contains(f))
                        files.Add(f);
                }
            }

            if (files.Count == 0)
            {
                if (request.LogZips?.Count > 0)
                    files.AddRange(request.LogZips.Where(f => f != null && f.Length > 0));
                if (request.LogZip != null && request.LogZip.Length > 0 && !files.Contains(request.LogZip))
                    files.Add(request.LogZip);
            }
            return files;
        }

        private static List<IFormFile> ResolveUploadedFilesForDiscovery(ZipBandDiscoveryRequest request, HttpRequest? httpRequest = null)
        {
            var files = new List<IFormFile>();
            if (httpRequest != null && httpRequest.HasFormContentType && httpRequest.Form.Files.Count > 0)
            {
                foreach (var f in httpRequest.Form.Files)
                {
                    if (f != null && f.Length > 0 && !files.Contains(f))
                        files.Add(f);
                }
            }

            if (files.Count == 0)
            {
                if (request.LogZips?.Count > 0)
                    files.AddRange(request.LogZips.Where(f => f != null && f.Length > 0));
                if (request.LogZip != null && request.LogZip.Length > 0 && !files.Contains(request.LogZip))
                    files.Add(request.LogZip);
            }
            return files;
        }

        private static bool ResolveShowSampleCount(ZipReportUploadRequest? request, IFormCollection? form)
        {
            if (request?.ShowSampleCount.HasValue == true) return request.ShowSampleCount.Value;
            if (form != null && form.TryGetValue("ShowSampleCount", out var v))
            {
                var s = v.ToString().Trim().ToLowerInvariant();
                return s == "true" || s == "1" || s == "yes";
            }
            return true;
        }

        private static string SanitizeExcelSheetName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "Combined";
            var clean = Regex.Replace(name.Trim(), @"[\\/\?\*::\[\]]", "").Trim();
            if (string.IsNullOrWhiteSpace(clean)) return "Combined";
            return clean.Length <= 31 ? clean : clean[..31];
        }

        private static List<string> ResolveCustomSheetNames(IFormCollection? form, IQueryCollection? query = null)
        {
            var sheetNames = new List<string>();
            var keysToMatch = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "SheetNames", "CustomSheetNames", "SheetName", "SheetTitles", "SheetTitle", "SheetLabels", "SheetLabel"
            };

            if (form != null)
            {
                foreach (var k in form.Keys)
                {
                    var normalized = k.Replace("_", "").Replace("-", "");
                    if (keysToMatch.Contains(normalized) || keysToMatch.Contains(k))
                    {
                        var values = form[k].ToArray();
                        foreach (var v in values)
                        {
                            if (!string.IsNullOrWhiteSpace(v))
                            {
                                var parts = v.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries);
                                foreach (var p in parts)
                                {
                                    var cleaned = p.Trim().Trim('[', ']', '"', '\'');
                                    if (!string.IsNullOrWhiteSpace(cleaned))
                                        sheetNames.Add(cleaned);
                                }
                            }
                        }
                    }
                }
            }

            if (sheetNames.Count == 0 && query != null)
            {
                foreach (var k in query.Keys)
                {
                    var normalized = k.Replace("_", "").Replace("-", "");
                    if (keysToMatch.Contains(normalized) || keysToMatch.Contains(k))
                    {
                        var values = query[k].ToArray();
                        foreach (var v in values)
                        {
                            if (!string.IsNullOrWhiteSpace(v))
                            {
                                var parts = v.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries);
                                foreach (var p in parts)
                                {
                                    var cleaned = p.Trim().Trim('[', ']', '"', '\'');
                                    if (!string.IsNullOrWhiteSpace(cleaned))
                                        sheetNames.Add(cleaned);
                                }
                            }
                        }
                    }
                }
            }

            return sheetNames;
        }

        private static List<int> ResolveLogFileGroups(int fileCount, IFormCollection? form, IQueryCollection? query = null)
        {
            var groups = new List<int>();
            var keysToMatch = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "LogFileGroups", "FileGroups", "GroupAssignments", "FileGroup", "FileGroupMap", "LogGroups", "Groups"
            };

            var rawTokens = new List<string>();

            if (form != null)
            {
                foreach (var k in form.Keys)
                {
                    var normalized = k.Replace("_", "").Replace("-", "");
                    if (keysToMatch.Contains(normalized) || keysToMatch.Contains(k))
                    {
                        var values = form[k].ToArray();
                        foreach (var v in values)
                        {
                            if (!string.IsNullOrWhiteSpace(v))
                            {
                                var parts = v.Split(new[] { ',', ';', '[', ']', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                                rawTokens.AddRange(parts);
                            }
                        }
                    }
                }
            }

            if (rawTokens.Count == 0 && query != null)
            {
                foreach (var k in query.Keys)
                {
                    var normalized = k.Replace("_", "").Replace("-", "");
                    if (keysToMatch.Contains(normalized) || keysToMatch.Contains(k))
                    {
                        var values = query[k].ToArray();
                        foreach (var v in values)
                        {
                            if (!string.IsNullOrWhiteSpace(v))
                            {
                                var parts = v.Split(new[] { ',', ';', '[', ']', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                                rawTokens.AddRange(parts);
                            }
                        }
                    }
                }
            }

            for (int i = 0; i < fileCount; i++)
            {
                if (i < rawTokens.Count && int.TryParse(rawTokens[i].Trim(), out int parsedGroup) && parsedGroup > 0)
                {
                    groups.Add(parsedGroup);
                }
                else
                {
                    groups.Add(1);
                }
            }

            return groups;
        }

        private static bool ResolveFilterByImageName(object? request, IFormCollection? form, IQueryCollection? query = null)
        {
            var keysToMatch = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "FilterByImageName", "UseImageNameFilter", "OnlyWithImage", "ImageFilter", "WithImageName", "ImageNameFilter", "ByImage", "ImageOnly"
            };

            // 1. Check Query string parameters
            if (query != null)
            {
                foreach (var qKey in query.Keys)
                {
                    var normalized = qKey.Replace("_", "").Replace("-", "");
                    if (keysToMatch.Contains(normalized) || keysToMatch.Contains(qKey))
                    {
                        var v = query[qKey].ToString().Trim().ToLowerInvariant();
                        if (v == "false" || v == "0" || v == "no" || v == "without_image" || v == "withoutimage" || v == "all" || v == "off") return false;
                        if (v == "true" || v == "1" || v == "yes" || v == "with_image" || v == "withimage" || v == "only_image" || v == "on") return true;
                    }
                }
            }

            // 2. Check Form collection parameters
            if (form != null)
            {
                foreach (var fKey in form.Keys)
                {
                    var normalized = fKey.Replace("_", "").Replace("-", "");
                    if (keysToMatch.Contains(normalized) || keysToMatch.Contains(fKey))
                    {
                        var v = form[fKey].ToString().Trim().ToLowerInvariant();
                        if (v == "false" || v == "0" || v == "no" || v == "without_image" || v == "withoutimage" || v == "all" || v == "off") return false;
                        if (v == "true" || v == "1" || v == "yes" || v == "with_image" || v == "withimage" || v == "only_image" || v == "on") return true;
                    }
                }
            }

            // 3. Check request model properties
            if (request is WalkTestExcelReportRequest req)
            {
                if (req.FilterByImageName.HasValue) return req.FilterByImageName.Value;
                if (!string.IsNullOrWhiteSpace(req.ImageFilter))
                {
                    var v = req.ImageFilter.Trim().ToLowerInvariant();
                    if (v == "false" || v == "0" || v == "no" || v == "without_image" || v == "withoutimage" || v == "all" || v == "off") return false;
                    if (v == "true" || v == "1" || v == "yes" || v == "with_image" || v == "withimage" || v == "only_image" || v == "on") return true;
                }
            }

            return true;
        }

        private static XlsxSheet BuildCombinedBandSheet(
            List<(string DisplayTitle, string BandSheetName, List<WalkTestLogRow> BandRows)> bandBlocks,
            List<WalkTestLogRow> allRows,
            IReadOnlyDictionary<string, byte[]?> imageBytesByUrl,
            ReportThresholdConfig thresholds,
            bool filterByImageName = true,
            bool showSampleCount = false,
            string sheetName = "Combined",
            bool earfcnWise = true)
        {
            int numBands = bandBlocks.Count;
            int totalCols = Math.Max(15, numBands * 9);
            var columnWidths = new double[totalCols];
            for (int c = 0; c < totalCols; c++)
                columnWidths[c] = (c % 9 >= 6) ? 3.5 : 13.5;

            var safeSheetName = string.IsNullOrWhiteSpace(sheetName) ? "Combined" : sheetName.Trim();
            if (safeSheetName.Length > 31) safeSheetName = safeSheetName[..31];

            var sheet = new XlsxSheet(safeSheetName) { ColumnWidths = columnWidths, FreezeTopRow = false };

            const int cellSpan = 6; // Block 1: A-F (cols 0-5), Block 2: J-O (cols 9-14)...
            const int maxWidthEmu = 3_619_500; // ~380 px wide

            var bandDataList = new List<(string DisplayTitle, string BandName, List<WalkTestLogRow> BandRows, int PrimarySessionId, Dictionary<string, (string Header, byte[] FinalBytes, (int WidthEmu, int HeightEmu) Size)> PlotsByHeader)>();

            foreach (var block in bandBlocks)
            {
                var displayTitle = block.DisplayTitle;
                var bandName = block.BandSheetName;
                var bandRows = block.BandRows;
                var primarySessionId = bandRows.Select(x => x.SessionId).FirstOrDefault(x => x > 0);
                var fileIndexes = bandRows.Select(x => x.FileIndex).Distinct().ToList();
                var sourceFileNames = bandRows.Select(x => x.SourceFileName).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().ToList();
                var sessionIds = bandRows.Select(x => x.SessionId).Where(s => s > 0).Distinct().ToList();
                var candidateBands = bandRows.Select(x => x.Band).Where(b => !string.IsNullOrWhiteSpace(b)).Distinct().ToList();

                // Compute legend statistics log-wise from this log's rows
                var rowsForLegend = bandRows;
                if (rowsForLegend.Count == 0) rowsForLegend = allRows;

                int fIdx = fileIndexes.Count == 1 ? fileIndexes[0] : -1;
                string? sName = sourceFileNames.Count == 1 ? sourceFileNames[0] : null;

                var blockHeaders = GetPlotHeaders(bandRows);
                var plotSlots = new (string Header, byte[] FinalBytes, (int WidthEmu, int HeightEmu) Size)?[blockHeaders.Length];

                Parallel.For(0, blockHeaders.Length, hIdx =>
                {
                    var header = blockHeaders[hIdx];
                    var earfcns = bandRows.Select(x => x.Earfcn);
                    var mapRawBytes = TryResolveMapImage(
                        imageBytesByUrl,
                        primarySessionId,
                        header,
                        !earfcnWise ? null : bandName,
                        earfcns,
                        fileIndex: fIdx,
                        sourceFileName: sName,
                        fileIndexes: fileIndexes,
                        sourceFileNames: sourceFileNames,
                        sessionIds: sessionIds,
                        candidateBands: candidateBands);

                    if (mapRawBytes != null && mapRawBytes.Length > 0)
                    {
                        var legendBytes = TryResolveLegendPhoto(imageBytesByUrl, primarySessionId, header, rowsForLegend, thresholds, filterByImageName, showSampleCount, earfcnWise);
                        var finalBytes  = OverlayLegendOnMap(mapRawBytes, legendBytes);
                        var size        = ScaleToEmu(ReadPngSizePx(finalBytes), maxWidthEmu);
                        plotSlots[hIdx] = (header, finalBytes, size);
                    }
                });

                var plotsByHeader = new Dictionary<string, (string Header, byte[] FinalBytes, (int WidthEmu, int HeightEmu) Size)>(StringComparer.OrdinalIgnoreCase);
                for (int hIdx = 0; hIdx < blockHeaders.Length; hIdx++)
                {
                    if (plotSlots[hIdx].HasValue)
                    {
                        plotsByHeader[blockHeaders[hIdx].ToUpperInvariant()] = plotSlots[hIdx]!.Value;
                    }
                }

                if (plotsByHeader.Count > 0)
                {
                    bandDataList.Add((displayTitle, bandName, bandRows, primarySessionId, plotsByHeader));
                }
            }

            if (bandDataList.Count == 0) return sheet;

            int activeBands = bandDataList.Count;
            if (activeBands != numBands)
            {
                totalCols = Math.Max(15, activeBands * 9);
                columnWidths = new double[totalCols];
                for (int c = 0; c < totalCols; c++)
                    columnWidths[c] = (c % 9 >= 6) ? 3.5 : 13.5;
                sheet.ColumnWidths = columnWidths;
            }

            // 1. Band / Log Banner Row
            var headerRow = new XlsxRow(28);
            for (int c = 0; c < totalCols; c++) headerRow.Cells.Add(XlsxCell.Text(""));

            for (int b = 0; b < activeBands; b++)
            {
                int colStart = b * 9;
                headerRow.Cells[colStart] = !earfcnWise
                    ? (activeBands > 1 ? XlsxCell.Text(bandDataList[b].DisplayTitle, 4) : XlsxCell.Text("Combined Plot", 4))
                    : XlsxCell.Text($"Band: {bandDataList[b].DisplayTitle}", 4);
            }
            sheet.Rows.Add(headerRow);
            sheet.Rows.Add(XlsxRow.Blank());

            // 2. Align KPI plots by header across all columns
            var headersToRender = GetPlotHeaders(allRows)
                .Where(h => bandDataList.Any(b => b.PlotsByHeader.ContainsKey(h.ToUpperInvariant())))
                .ToList();

            foreach (var header in headersToRender)
            {
                var hUpper = header.ToUpperInvariant();

                // Title Row for this KPI across all bands/logs
                var titleRow = new XlsxRow(22);
                for (int c = 0; c < totalCols; c++) titleRow.Cells.Add(XlsxCell.Text(""));

                double maxRowHeight = 220.0;

                for (int b = 0; b < activeBands; b++)
                {
                    if (bandDataList[b].PlotsByHeader.TryGetValue(hUpper, out var plot))
                    {
                        int colStart = b * 9;
                        titleRow.Cells[colStart] = !earfcnWise
                            ? XlsxCell.Text($"{plot.Header} Plot", 4)
                            : XlsxCell.Text($"{bandDataList[b].DisplayTitle} - {plot.Header} Plot", 4);

                        double heightPts = plot.Size.HeightEmu / 12700.0;
                        if (heightPts > maxRowHeight) maxRowHeight = heightPts;
                    }
                }
                sheet.Rows.Add(titleRow);

                if (maxRowHeight > 550.0) maxRowHeight = 550.0;
                if (maxRowHeight < 220.0) maxRowHeight = 220.0;

                // Image Row for this KPI across all bands/logs
                int imageRowIdx = sheet.Rows.Count;
                var imageRow = new XlsxRow(maxRowHeight);
                for (int c = 0; c < totalCols; c++) imageRow.Cells.Add(XlsxCell.Text(""));
                sheet.Rows.Add(imageRow);

                for (int b = 0; b < activeBands; b++)
                {
                    if (bandDataList[b].PlotsByHeader.TryGetValue(hUpper, out var plot))
                    {
                        int colStart = b * 9;
                        sheet.Images.Add(new XlsxImage(imageRowIdx, colStart, plot.FinalBytes,
                            plot.Size.WidthEmu, plot.Size.HeightEmu, cellSpanCols: cellSpan));
                    }
                }

                // Blank spacer rows between KPI plots
                sheet.Rows.Add(XlsxRow.Blank());
                sheet.Rows.Add(XlsxRow.Blank());
            }

            return sheet;
        }

        private static string ExtractWalkTestDate(List<WalkTestLogRow> rows)
        {
            foreach (var r in rows)
            {
                if (r.Timestamp.HasValue)
                {
                    return r.Timestamp.Value.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
                }
            }

            return DateTime.Now.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
        }

        private static string ExtractEnodeBandsFormatted(List<WalkTestLogRow> rows)
        {
            var bands = rows
                .Select(x => x.BandSheetName)
                .Where(b => !string.IsNullOrWhiteSpace(b) &&
                            !b.Equals("Unknown Band", StringComparison.OrdinalIgnoreCase) &&
                            !b.Equals("Unknown", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(b => BandSortKey(b))
                .ToList();

            if (bands.Count == 0) return "XXX";

            return string.Join(" & ", bands);
        }

        private static XlsxSheet BuildSiteSummarySheet(
            string projectName,
            List<int> sessionIds,
            List<WalkTestLogRow> rows,
            List<WalkTestSiteSummaryRow> siteRows)
        {
            var sheet = new XlsxSheet("Site Summary")
            {
                ColumnWidths = new double[] { 50, 30 },
                FreezeTopRow = false
            };

            var wifiOnly = rows.Count > 0 && rows.All(r => r.IsWifi);
            sheet.Rows.Add(XlsxRow.Title($"{(wifiOnly ? "Wi-Fi Indoor" : "Walk Test")} Excel Report - {projectName}", 22));
            sheet.Rows.Add(XlsxRow.FromText("Generated On", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)));
            sheet.Rows.Add(XlsxRow.FromText("Band Sheets", string.Join(", ", rows.Select(x => x.BandSheetName).Distinct().OrderBy(x => x))));
            sheet.Rows.Add(XlsxRow.Blank());

            var walkTestDate = ExtractWalkTestDate(rows);
            var enodeBands = ExtractEnodeBandsFormatted(rows);

            var metaFields = new (string FieldName, string Value)[]
            {
                ("Circle", "XXX"),
                ("Name of Infra Provider/TOCO", "XXX"),
                ("Site Name", "XXX"),
                ("Site Address", "XXX"),
                ("City/Town", "XXX"),
                ("Site Lat", "XXX"),
                ("Site Long", "XXX"),
                ("Operator Site ID", "XXX"),
                ("Operator Site ID", "XXX"),
                ("TOCO Site ID", "XXX"),
                ("No. of Sectors", "XXX"),
                ("Total No of Floors in the Building", "XXX"),
                ("No. of Floors covered by IBS", "XXX"),
                ("IBS Type (Full, Partial, Skeletal)", "XXX"),
                ("Date of Installation", "XXX"),
                ("Date of I&C", "XXX"),
                (wifiOnly ? "Wi-Fi Band (GHz)" : "eNode Band for Node B(900/1800/2100/2300/3500)", enodeBands),
                ("Max. Output Power", "XXX"),
                ("Site Type", "XXX"),
                ("DAS MIMO Configuration", "XXX"),
                ("MEDIA TYPE", "XXX"),
                ("Anchor Operator", "XXX"),
                ("Sharing Opcos", "XXX"),
                ("Sites Layout Attached", "XXX"),
                ("Acceptance KPI Attached", "XXX"),
                ("Area - sqft", "XXX"),
                ("Walk Test Date", walkTestDate)
            };

            foreach (var (field, val) in metaFields)
            {
                var row = new XlsxRow(22);
                row.Cells.Add(XlsxCell.Text(field, 4)); // Bold field header
                row.Cells.Add(XlsxCell.Text(val));
                sheet.Rows.Add(row);
            }

            return sheet;
        }

        /// <summary>
        /// Builds a band sheet placing images in a 2-column grid. Each image spans 6 Excel columns horizontally,
        /// separated by a 3-column gap between image columns and 3 blank rows vertically between image rows.
        /// </summary>
        private async Task<ReportThresholdConfig> GetSessionNotesThresholdConfigAsync(
            List<int> sessionIds,
            CancellationToken cancellationToken)
        {
            if (sessionIds.Count == 0)
                return ReportThresholdConfig.Hardcoded();

            var sessions = await _db.tbl_session
                .AsNoTracking()
                .Where(s => s.id.HasValue && sessionIds.Contains(s.id.Value))
                .Select(s => new { Id = s.id ?? 0, s.notes })
                .ToListAsync(cancellationToken);

            var sessionsById = sessions
                .Where(s => s.Id > 0)
                .ToDictionary(s => s.Id, s => s.notes);

            foreach (var sessionId in sessionIds)
            {
                if (!sessionsById.TryGetValue(sessionId, out var notes))
                    continue;

                var thresholds = ReportThresholdConfig.FromSessionNotes(
                    notes,
                    $"tbl_session.notes session {sessionId}");

                if (thresholds != null)
                    return thresholds;
            }

            return ReportThresholdConfig.Hardcoded();
        }

        private static XlsxSheet BuildBandSheet(
            string bandName,
            List<WalkTestLogRow> bandRows,
            List<WalkTestLogRow> allRows,
            IReadOnlyDictionary<string, byte[]?> imageBytesByUrl,
            ReportThresholdConfig thresholds,
            bool filterByImageName = true,
            bool showSampleCount = false,
            bool earfcnWise = true)
        {
            var columnWidths = new double[15];
            for (int c = 0; c < 15; c++)
                columnWidths[c] = 13.5; // ~100 px per cell

            var sheet = new XlsxSheet(bandName) { ColumnWidths = columnWidths, FreezeTopRow = false };

            const int colLeft    = 0;  // A – left map image anchor
            const int colRight   = 9;  // J – right map image anchor
            const int cellSpan   = 6;  // each image spans 6 columns

            // Decrease max image width to make images narrower as requested
            const int maxWidthEmu = 3_619_500; // ~380 px wide (~4 Excel columns)

            var primarySessionId = bandRows.Select(x => x.SessionId).FirstOrDefault(x => x > 0);
            var earfcns = bandRows.Select(x => x.Earfcn);
            var fileIndexes = bandRows.Select(x => x.FileIndex).Distinct().ToList();
            var sourceFileNames = bandRows.Select(x => x.SourceFileName).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().ToList();
            var sessionIds = bandRows.Select(x => x.SessionId).Where(s => s > 0).Distinct().ToList();
            var candidateBands = bandRows.Select(x => x.Band).Where(b => !string.IsNullOrWhiteSpace(b)).Distinct().ToList();

            var rowsForLegend = bandRows.Any(r => r.IsWifi) ? bandRows : !earfcnWise ? allRows : bandRows;
            if (rowsForLegend.Count == 0) rowsForLegend = bandRows;

            var validImages = GetPlotHeaders(bandRows)
                .Select(header => new
                {
                    Header = header,
                    Bytes = TryResolveMapImage(imageBytesByUrl, primarySessionId, header, bandName, earfcns, -1, null, fileIndexes, sourceFileNames, sessionIds, candidateBands)
                })
                .Where(x => x.Bytes != null && x.Bytes.Length > 0)
                .ToList();

            for (int i = 0; i < validImages.Count; i += 2)
            {
                var leftItem  = validImages[i];
                var rightItem = (i + 1 < validImages.Count) ? validImages[i + 1] : null;

                // ── 1. Title row ──────────────────────────────────────────────────────
                var titleRow = new XlsxRow(22);
                titleRow.Cells.Add(XlsxCell.Text(!earfcnWise ? $"{leftItem.Header} Plot" : $"{bandName} - {leftItem.Header} Plot", 4)); // col 0
                for (int c = 1; c < 9; c++) titleRow.Cells.Add(XlsxCell.Text(""));            // cols 1-8
                if (rightItem != null)
                {
                    titleRow.Cells.Add(XlsxCell.Text(!earfcnWise ? $"{rightItem.Header} Plot" : $"{bandName} - {rightItem.Header} Plot", 4)); // col 9
                    for (int c = 10; c < 15; c++) titleRow.Cells.Add(XlsxCell.Text(""));           // cols 10-14
                }
                sheet.Rows.Add(titleRow);

                // ── 2. Resolve legend photo & overlay onto map image ──────────────────
                var leftRawBytes    = leftItem.Bytes!;
                var leftLegendBytes = TryResolveLegendPhoto(imageBytesByUrl, primarySessionId, leftItem.Header, rowsForLegend, thresholds, filterByImageName, showSampleCount, earfcnWise);
                var leftBytes       = OverlayLegendOnMap(leftRawBytes, leftLegendBytes);
                var leftSize        = ScaleToEmu(ReadPngSizePx(leftBytes), maxWidthEmu);

                byte[]? rightBytes = null;
                (int WidthEmu, int HeightEmu) rightSize = (0, 0);
                if (rightItem != null)
                {
                    var rightRawBytes    = rightItem.Bytes!;
                    var rightLegendBytes = TryResolveLegendPhoto(imageBytesByUrl, primarySessionId, rightItem.Header, rowsForLegend, thresholds, filterByImageName, showSampleCount, earfcnWise);
                    rightBytes           = OverlayLegendOnMap(rightRawBytes, rightLegendBytes);
                    rightSize            = ScaleToEmu(ReadPngSizePx(rightBytes), maxWidthEmu);
                }

                // ── 3. Image row (legend panel sits at bottom-left outside map boundary) ─
                double rowHeightPts = leftSize.HeightEmu / 12700.0;
                if (rightSize.HeightEmu > 0)
                    rowHeightPts = Math.Max(rowHeightPts, rightSize.HeightEmu / 12700.0);
                if (rowHeightPts > 550.0) rowHeightPts = 550.0;
                if (rowHeightPts < 220.0) rowHeightPts = 220.0;

                var imageRowIdx = sheet.Rows.Count;
                var imageRow    = new XlsxRow(rowHeightPts);
                for (int c = 0; c < 15; c++) imageRow.Cells.Add(XlsxCell.Text(""));
                sheet.Rows.Add(imageRow);

                // Left map image (cols A-F, 6 cells)
                sheet.Images.Add(new XlsxImage(imageRowIdx, colLeft, leftBytes,
                    leftSize.WidthEmu, leftSize.HeightEmu, cellSpanCols: cellSpan));

                // Right map image (cols J-O, 6 cells)
                if (rightBytes != null)
                    sheet.Images.Add(new XlsxImage(imageRowIdx, colRight, rightBytes,
                        rightSize.WidthEmu, rightSize.HeightEmu, cellSpanCols: cellSpan));

                // ── 4. Blank spacer rows ──────────────────────────────────────────────
                sheet.Rows.Add(XlsxRow.Blank());
                sheet.Rows.Add(XlsxRow.Blank());
            }

            return sheet;
        }

        private static byte[]? TryResolveMapImage(
            IReadOnlyDictionary<string, byte[]?> imageBytesByUrl,
            int primarySessionId,
            string header,
            string? bandName = null,
            IEnumerable<string?>? earfcns = null,
            int fileIndex = -1,
            string? sourceFileName = null,
            IEnumerable<int>? fileIndexes = null,
            IEnumerable<string?>? sourceFileNames = null,
            IEnumerable<int>? sessionIds = null,
            IEnumerable<string?>? candidateBands = null)
        {
            var headerUpper = header.ToUpperInvariant();
            var headerLower = header.ToLowerInvariant();
            var bandUpper   = (bandName ?? "").ToUpperInvariant().Trim();

            var altHeader = headerUpper switch
            {
                "CI" => "CELL_ID",
                "CELL_ID" => "CI",
                _ => null
            };

            var fIndexes = new HashSet<int>();
            if (fileIndex >= 0) fIndexes.Add(fileIndex);
            if (fileIndexes != null)
            {
                foreach (var fi in fileIndexes)
                    if (fi >= 0) fIndexes.Add(fi);
            }

            var sFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(sourceFileName)) sFileNames.Add(sourceFileName);
            if (sourceFileNames != null)
            {
                foreach (var sf in sourceFileNames)
                    if (!string.IsNullOrWhiteSpace(sf)) sFileNames.Add(sf);
            }

            var sIds = new HashSet<int>();
            if (primarySessionId > 0) sIds.Add(primarySessionId);
            if (sessionIds != null)
            {
                foreach (var s in sessionIds)
                    if (s > 0) sIds.Add(s);
            }

            var allBands = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(bandUpper) && !bandUpper.Equals("COMBINED", StringComparison.OrdinalIgnoreCase) && !bandUpper.Equals("OVERALL", StringComparison.OrdinalIgnoreCase))
                allBands.Add(bandUpper);
            if (candidateBands != null)
            {
                foreach (var cb in candidateBands)
                {
                    if (!string.IsNullOrWhiteSpace(cb))
                    {
                        var bClean = cb.Trim().ToUpperInvariant();
                        if (bClean.StartsWith("BAND", StringComparison.OrdinalIgnoreCase))
                            bClean = "B" + bClean[4..];
                        if (Regex.IsMatch(bClean, @"^\d+$"))
                            bClean = "B" + bClean;
                        allBands.Add(bClean);
                    }
                }
            }

            // 0. File-specific candidate keys (when multiple files uploaded, highest priority to guarantee isolation)
            if (fIndexes.Count > 0 || sFileNames.Count > 0)
            {
                var fileCandidateKeys = new List<string>();

                foreach (var fIdx in fIndexes)
                {
                    foreach (var b in allBands)
                    {
                        fileCandidateKeys.Add($"file_{fIdx}_{b}_{headerUpper}");
                        fileCandidateKeys.Add($"file_{fIdx}_{b}_{headerLower}");
                        fileCandidateKeys.Add($"idx_{fIdx}_{b}_{headerUpper}");
                    }
                    fileCandidateKeys.Add($"file_{fIdx}_{headerUpper}");
                    fileCandidateKeys.Add($"file_{fIdx}_{headerLower}");
                    fileCandidateKeys.Add($"file_{fIdx}_map_{headerLower}");
                    fileCandidateKeys.Add($"idx_{fIdx}_{headerUpper}");

                    if (altHeader != null)
                    {
                        fileCandidateKeys.Add($"file_{fIdx}_{altHeader}");
                        foreach (var b in allBands)
                            fileCandidateKeys.Add($"file_{fIdx}_{b}_{altHeader}");
                    }

                    if (earfcns != null)
                    {
                        foreach (var earfcn in earfcns.Where(e => !string.IsNullOrWhiteSpace(e) && e != "0" && e != "-1"))
                        {
                            var eUpper = earfcn!.Trim().ToUpperInvariant();
                            fileCandidateKeys.Add($"file_{fIdx}_{eUpper}_{headerUpper}");
                            foreach (var b in allBands)
                                fileCandidateKeys.Add($"file_{fIdx}_{eUpper} ({b})_{headerUpper}");
                        }
                    }
                }

                foreach (var sf in sFileNames)
                {
                    var sfClean = Path.GetFileNameWithoutExtension(sf).Trim();
                    var sfUpper = sfClean.ToUpperInvariant();
                    foreach (var b in allBands)
                    {
                        fileCandidateKeys.Add($"{sfUpper}_{b}_{headerUpper}");
                        fileCandidateKeys.Add($"{sfClean}_{b}_{headerUpper}");
                    }
                    fileCandidateKeys.Add($"{sfUpper}_{headerUpper}");
                    fileCandidateKeys.Add($"{sfClean}_{headerUpper}");
                    if (altHeader != null)
                    {
                        fileCandidateKeys.Add($"{sfUpper}_{altHeader}");
                        fileCandidateKeys.Add($"{sfClean}_{altHeader}");
                    }
                }

                foreach (var key in fileCandidateKeys)
                {
                    if (imageBytesByUrl.TryGetValue(key, out var b) && b != null && b.Length > 0)
                        return b;
                }
            }

            var candidateKeys = new List<string>();

            // 1. Session-specific candidate keys
            foreach (var sid in sIds)
            {
                foreach (var b in allBands)
                {
                    candidateKeys.Add($"{sid}_{b}_{headerUpper}");
                    candidateKeys.Add($"{sid}_{b}_{headerLower}");
                }
                candidateKeys.Add($"{sid}_{headerUpper}");
                candidateKeys.Add($"{sid}_{headerLower}");
                candidateKeys.Add(BuildImageUrl(sid, header));
                candidateKeys.Add($"{ImageBaseUrl}/{sid}_{headerUpper}.png");
                candidateKeys.Add($"{ImageBaseUrl}/{sid}_{headerLower}.png");
            }

            // 2. Band-specific candidate keys
            foreach (var b in allBands)
            {
                candidateKeys.Add($"{b}_{headerUpper}");
                candidateKeys.Add($"{b}_{headerLower}");
                if (primarySessionId > 0)
                {
                    candidateKeys.Add($"{primarySessionId}_{b}_{headerUpper}");
                    candidateKeys.Add($"{primarySessionId}_{b}_{headerLower}");
                }

                var parenMatch = Regex.Match(b, @"^(\d+)\s*\(([^)]+)\)$");
                if (parenMatch.Success)
                {
                    var ePart = parenMatch.Groups[1].Value.Trim();
                    var bPart = parenMatch.Groups[2].Value.Trim();
                    candidateKeys.Add($"{bPart}_{headerUpper}");
                    candidateKeys.Add($"{ePart}_{headerUpper}");
                    if (primarySessionId > 0)
                    {
                        candidateKeys.Add($"{primarySessionId}_{bPart}_{headerUpper}");
                        candidateKeys.Add($"{primarySessionId}_{ePart}_{headerUpper}");
                    }
                }
            }

            // 3. EARFCN candidate keys
            if (earfcns != null)
            {
                var distinctEarfcns = earfcns.Where(e => !string.IsNullOrWhiteSpace(e) && e != "0" && e != "-1").Distinct(StringComparer.OrdinalIgnoreCase);
                foreach (var earfcn in distinctEarfcns)
                {
                    var eUpper = earfcn!.Trim().ToUpperInvariant();
                    candidateKeys.Add($"{eUpper}_{headerUpper}");
                    foreach (var b in allBands)
                    {
                        candidateKeys.Add($"{eUpper} ({b})_{headerUpper}");
                    }
                    if (primarySessionId > 0)
                    {
                        candidateKeys.Add($"{primarySessionId}_{eUpper}_{headerUpper}");
                    }
                }
            }

            foreach (var key in candidateKeys)
            {
                if (imageBytesByUrl.TryGetValue(key, out var b) && b != null && b.Length > 0)
                    return b;
            }

            // 4. Alt header candidate keys (e.g. CI <-> CELL_ID) for this session/band
            if (altHeader != null)
            {
                var altKeys = new List<string>();
                if (primarySessionId > 0)
                {
                    altKeys.Add($"{primarySessionId}_{altHeader}");
                    altKeys.Add(BuildImageUrl(primarySessionId, altHeader));
                    altKeys.Add($"{ImageBaseUrl}/{primarySessionId}_{altHeader}.png");
                }
                if (!string.IsNullOrWhiteSpace(bandUpper))
                {
                    altKeys.Add($"{bandUpper}_{altHeader}");
                    if (primarySessionId > 0)
                    {
                        altKeys.Add($"{primarySessionId}_{bandUpper}_{altHeader}");
                    }
                }

                foreach (var key in altKeys)
                {
                    if (imageBytesByUrl.TryGetValue(key, out var b) && b != null && b.Length > 0)
                        return b;
                }
            }

            // 5. Global header candidate keys
            // Only allow fallback to global keys if not isolating to a specific non-zero file index
            bool allowGlobalFallback = fIndexes.Count == 0 || (!fIndexes.Any(fi => fi > 0));
            if (allowGlobalFallback)
            {
                var globalKeys = new[]
                {
                    headerUpper,
                    headerLower,
                    $"MAP_{headerUpper}",
                    $"MAP_{headerLower}",
                    BuildImageUrl(0, header)
                };

                foreach (var key in globalKeys)
                {
                    if (imageBytesByUrl.TryGetValue(key, out var b) && b != null && b.Length > 0)
                        return b;
                }
            }

            // Strict session isolation: do NOT fall back to matching other session IDs' images
            return null;
        }

        private static byte[] TryResolveLegendPhoto(
            IReadOnlyDictionary<string, byte[]?> imageBytesByUrl,
            int primarySessionId,
            string header,
            List<WalkTestLogRow> bandRows,
            ReportThresholdConfig thresholds,
            bool filterByImageName = true,
            bool showSampleCount = false,
            bool earfcnWise = true)
        {
            return GenerateLegendPng(header, bandRows, thresholds, filterByImageName, showSampleCount, earfcnWise);
        }

        private static void AddBlackFrame(Image<Rgba32> img, int thickness = 12)
        {
            var black = new Rgba32(0, 0, 0, 255);
            img.ProcessPixelRows(accessor =>
            {
                int w = accessor.Width;
                int h = accessor.Height;
                for (int t = 0; t < thickness; t++)
                {
                    if (t < h)
                    {
                        accessor.GetRowSpan(t).Fill(black);
                        accessor.GetRowSpan(h - 1 - t).Fill(black);
                    }
                }
                for (int y = 0; y < h; y++)
                {
                    var row = accessor.GetRowSpan(y);
                    for (int t = 0; t < thickness && t < w; t++)
                    {
                        row[t] = black;
                        row[w - 1 - t] = black;
                    }
                }
            });
        }

        private static byte[] OverlayLegendOnMap(byte[] mapBytes, byte[]? legendBytes)
        {
            if (legendBytes == null || legendBytes.Length == 0)
            {
                try
                {
                    using var mapImg = Image.Load<Rgba32>(mapBytes);
                    AddBlackFrame(mapImg, 12);
                    using var msBorder = new MemoryStream();
                    mapImg.SaveAsPng(msBorder);
                    return msBorder.ToArray();
                }
                catch
                {
                    return mapBytes;
                }
            }

            try
            {
                using var mapImage = Image.Load<Rgba32>(mapBytes);
                using var legendImage = Image.Load<Rgba32>(legendBytes);

                int margin = 16;

                int targetWidth = Math.Max(420, (int)(mapImage.Width * 0.45));
                if (targetWidth > mapImage.Width - margin * 2)
                    targetWidth = mapImage.Width - margin * 2;

                if (legendImage.Width != targetWidth)
                {
                    double scale = (double)targetWidth / legendImage.Width;
                    int newW = targetWidth;
                    int newH = Math.Max(1, (int)(legendImage.Height * scale));
                    legendImage.Mutate(ctx => ctx.Resize(newW, newH));
                }

                int legendPanelHeight = legendImage.Height + margin * 2;
                int combinedWidth = mapImage.Width;
                int combinedHeight = mapImage.Height + legendPanelHeight;

                using var canvas = new Image<Rgba32>(combinedWidth, combinedHeight);
                var white = new Rgba32(255, 255, 255, 255);

                canvas.ProcessPixelRows(accessor =>
                {
                    for (int y = 0; y < accessor.Height; y++)
                    {
                        var row = accessor.GetRowSpan(y);
                        row.Fill(white);
                    }
                });

                canvas.Mutate(ctx => ctx.DrawImage(mapImage, new Point(0, 0), 1.0f));

                int legendX = margin;
                int legendY = mapImage.Height + margin;
                canvas.Mutate(ctx => ctx.DrawImage(legendImage, new Point(legendX, legendY), 1.0f));

                // Add thick solid black picture frame around the entire combined canvas
                AddBlackFrame(canvas, 12);

                using var ms = new MemoryStream();
                canvas.SaveAsPng(ms);
                return ms.ToArray();
            }
            catch
            {
                return mapBytes;
            }
        }

        private sealed class LegendStatRow
        {
            public ThresholdRange Range { get; set; } = new();
            public int Count { get; set; }
            public double Percentage { get; set; }
        }

        private static List<LegendStatRow> CalculateLegendStatistics(
            List<WalkTestLogRow> rows,
            string header,
            ReportThresholdConfig thresholds,
            bool filterByImageName = true)
        {
            var headerUpper = (header ?? "").ToUpperInvariant().Trim();
            if (rows.Count > 0 && rows.All(r => r.IsWifi))
                return CalculateWifiLegendStatistics(rows, headerUpper,
                    rows.Select(r => r.WifiThresholds).FirstOrDefault(c => c != null) ?? thresholds, filterByImageName);
            var ranges = thresholds.GetRangesForHeader(headerUpper);

            var result = ranges.Select(r => new LegendStatRow { Range = r, Count = 0 }).ToList();

            if (result.Count == 0)
                return result;

            List<WalkTestLogRow> targetRows;
            if (filterByImageName)
            {
                var validImageRows = rows.Where(r => RowHasImageName(r, headerUpper)).ToList();
                targetRows = validImageRows.Count > 0 ? validImageRows : rows;
            }
            else
            {
                targetRows = rows;
            }

            int total = targetRows.Count > 0 ? targetRows.Count : 1;

            var noCoverageRows = targetRows.Where(r => IsNoCoverageRow(r, headerUpper)).ToList();
            var coveredRows = targetRows.Where(r => !IsNoCoverageRow(r, headerUpper)).ToList();

            var outOfRangeRows = new List<(WalkTestLogRow Row, double? NumVal, string RawVal, string ColorHex)>();

            if (headerUpper == "RSRP" || headerUpper == "RSRQ" || headerUpper == "SINR" ||
                headerUpper == "DL_THPT" || headerUpper == "UL_THPT" || headerUpper == "LTE_BLER" ||
                headerUpper == "BLER" || headerUpper == "MOS" || headerUpper == "PUSCH_TX" || headerUpper == "EARFCN")
            {
                foreach (var x in coveredRows)
                {
                    double? val = headerUpper switch
                    {
                        "RSRP" => x.Rsrp,
                        "RSRQ" => x.Rsrq,
                        "SINR" => x.Sinr,
                        "MOS" => x.Mos,
                        "DL_THPT" => ParseDouble(x.DlTpt),
                        "UL_THPT" => ParseDouble(x.UlTpt),
                        "LTE_BLER" or "BLER" => ParseDouble(x.Bler),
                        "PUSCH_TX" => ParseDouble(x.Ta),
                        "EARFCN" => ParseDouble(x.Earfcn),
                        _ => null
                    };

                    string rawVal = headerUpper switch
                    {
                        "RSRP" => x.Rsrp.HasValue ? x.Rsrp.Value.ToString(CultureInfo.InvariantCulture) : "",
                        "RSRQ" => x.Rsrq.HasValue ? x.Rsrq.Value.ToString(CultureInfo.InvariantCulture) : "",
                        "SINR" => x.Sinr.HasValue ? x.Sinr.Value.ToString(CultureInfo.InvariantCulture) : "",
                        "MOS" => x.Mos.HasValue ? x.Mos.Value.ToString(CultureInfo.InvariantCulture) : "",
                        "DL_THPT" => (x.DlTpt ?? "").Trim(),
                        "UL_THPT" => (x.UlTpt ?? "").Trim(),
                        "LTE_BLER" or "BLER" => (x.Bler ?? "").Trim(),
                        "PUSCH_TX" => (x.Ta ?? "").Trim(),
                        "EARFCN" => (x.Earfcn ?? "").Trim(),
                        _ => ""
                    };

                    LegendStatRow? match = null;

                    if (val.HasValue)
                    {
                        match = result.FirstOrDefault(r => r.Range.Contains(val.Value)) ??
                                result.FirstOrDefault(r => r.Range.ContainsInclusive(val.Value));
                    }

                    if (match == null && (headerUpper == "LTE_BLER" || headerUpper == "BLER") && !string.IsNullOrWhiteSpace(x.Bler))
                    {
                        var blerStr = x.Bler.Trim();
                        match = result.FirstOrDefault(r =>
                            (!string.IsNullOrWhiteSpace(r.Range.Label) && r.Range.Label.Equals(blerStr, StringComparison.OrdinalIgnoreCase)) ||
                            (!string.IsNullOrWhiteSpace(r.Range.ValueMatch) && r.Range.ValueMatch.Equals(blerStr, StringComparison.OrdinalIgnoreCase)) ||
                            (!string.IsNullOrWhiteSpace(r.Range.Display) && r.Range.Display.Contains(blerStr, StringComparison.OrdinalIgnoreCase)) ||
                            (blerStr.Equals("No Errors", StringComparison.OrdinalIgnoreCase) && r.Range.Min == 0 && r.Range.Max <= 2) ||
                            (blerStr.Equals("Low", StringComparison.OrdinalIgnoreCase) && r.Range.Min >= 1 && r.Range.Max <= 5) ||
                            (blerStr.Equals("Medium", StringComparison.OrdinalIgnoreCase) && r.Range.Min >= 3 && r.Range.Max <= 10) ||
                            (blerStr.Equals("High", StringComparison.OrdinalIgnoreCase) && r.Range.Min >= 10));
                    }

                    if (match == null && headerUpper == "EARFCN")
                    {
                        var earfcnStr = (x.Earfcn ?? "").Trim();
                        var resolvedBand = ResolveBandFromEarfcn(earfcnStr) ?? (x.Band ?? "").Trim();
                        match = result.FirstOrDefault(r =>
                            (!string.IsNullOrWhiteSpace(r.Range.ValueMatch) && (
                                r.Range.ValueMatch.Equals(earfcnStr, StringComparison.OrdinalIgnoreCase) ||
                                r.Range.ValueMatch.Equals(resolvedBand, StringComparison.OrdinalIgnoreCase) ||
                                (x.Band != null && r.Range.ValueMatch.Equals(x.Band.Trim(), StringComparison.OrdinalIgnoreCase)))) ||
                            (!string.IsNullOrWhiteSpace(r.Range.Label) && (
                                r.Range.Label.Equals(earfcnStr, StringComparison.OrdinalIgnoreCase) ||
                                r.Range.Label.Equals(resolvedBand, StringComparison.OrdinalIgnoreCase) ||
                                (x.Band != null && r.Range.Label.Equals(x.Band.Trim(), StringComparison.OrdinalIgnoreCase)) ||
                                r.Range.Label.Contains(earfcnStr, StringComparison.OrdinalIgnoreCase))) ||
                            (!string.IsNullOrWhiteSpace(r.Range.Display) && (
                                r.Range.Display.Contains(earfcnStr, StringComparison.OrdinalIgnoreCase) ||
                                r.Range.Display.Contains(resolvedBand, StringComparison.OrdinalIgnoreCase))));
                    }

                    if (match != null)
                    {
                        match.Count++;
                    }
                    else
                    {
                        if (!val.HasValue && string.IsNullOrWhiteSpace(rawVal))
                        {
                            continue;
                        }

                        string? colorHex = null;
                        if (x.MetricColors != null && x.MetricColors.TryGetValue(headerUpper, out var ch) && !string.IsNullOrWhiteSpace(ch))
                            colorHex = NormalizeColorHex(ch);
                        if (string.IsNullOrWhiteSpace(colorHex))
                            colorHex = GetHexColorFromRows(new List<WalkTestLogRow> { x }, headerUpper);
                        if (string.IsNullOrWhiteSpace(colorHex))
                            colorHex = "#888888";

                        outOfRangeRows.Add((x, val, rawVal, colorHex));
                    }
                }
            }
            else
            {
                var matchedRowIds = new HashSet<int>();
                foreach (var item in result)
                {
                    if (!string.IsNullOrWhiteSpace(item.Range.ValueMatch))
                    {
                        var matched = coveredRows.Where(x =>
                            (x.Band ?? "").Contains(item.Range.ValueMatch, StringComparison.OrdinalIgnoreCase) ||
                            (x.Earfcn ?? "").Contains(item.Range.ValueMatch, StringComparison.OrdinalIgnoreCase) ||
                            (x.VolteCall ?? "").Contains(item.Range.ValueMatch, StringComparison.OrdinalIgnoreCase) ||
                            (item.Range.ValueMatch.Contains("Active", StringComparison.OrdinalIgnoreCase) && (x.VolteCall == "1")) ||
                            (item.Range.ValueMatch.Contains("No", StringComparison.OrdinalIgnoreCase) && (x.VolteCall == "0"))).ToList();
                        item.Count = matched.Count;
                        foreach (var m in matched) matchedRowIds.Add(m.Id);
                    }
                    else
                    {
                        item.Count = coveredRows.Count;
                        foreach (var m in coveredRows) matchedRowIds.Add(m.Id);
                    }
                }

                foreach (var x in coveredRows.Where(r => !matchedRowIds.Contains(r.Id)))
                {
                    string rawVal = (x.VolteCall ?? x.Band ?? "").Trim();
                    if (string.IsNullOrWhiteSpace(rawVal))
                        continue;

                    string? colorHex = null;
                    if (x.MetricColors != null && x.MetricColors.TryGetValue(headerUpper, out var ch) && !string.IsNullOrWhiteSpace(ch))
                        colorHex = NormalizeColorHex(ch);
                    if (string.IsNullOrWhiteSpace(colorHex))
                        colorHex = GetHexColorFromRows(new List<WalkTestLogRow> { x }, headerUpper);
                    if (string.IsNullOrWhiteSpace(colorHex))
                        colorHex = "#888888";

                    double? val = ParseDouble(rawVal);
                    outOfRangeRows.Add((x, val, rawVal, colorHex));
                }
            }

            if (outOfRangeRows.Count > 0)
            {
                var colorGroups = outOfRangeRows
                    .GroupBy(r => r.ColorHex, StringComparer.OrdinalIgnoreCase);

                foreach (var cg in colorGroups)
                {
                    var cHex = cg.Key;
                    var numericItems = cg.Where(r => r.NumVal.HasValue).ToList();
                    var nonNumericItems = cg.Where(r => !r.NumVal.HasValue).ToList();

                    if (numericItems.Count > 0)
                    {
                        var minVal = numericItems.Min(r => r.NumVal!.Value);
                        var maxVal = numericItems.Max(r => r.NumVal!.Value);
                        string display = Math.Abs(minVal - maxVal) < 0.0001
                            ? $"{minVal:0.##}"
                            : $"{minVal:0.##} to {maxVal:0.##}";

                        var oorRange = new ThresholdRange
                        {
                            Display = display,
                            Label = display,
                            ValueMatch = display,
                            ColorHex = cHex,
                            Min = minVal,
                            Max = maxVal
                        };

                        result.Add(new LegendStatRow
                        {
                            Range = oorRange,
                            Count = numericItems.Count
                        });
                    }

                    if (nonNumericItems.Count > 0)
                    {
                        var distinctStrings = nonNumericItems
                            .Select(r => r.RawVal)
                            .Where(s => !string.IsNullOrWhiteSpace(s))
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToList();

                        if (distinctStrings.Count == 0)
                            continue;

                        string display = distinctStrings.Count == 1
                            ? distinctStrings[0]
                            : "Out of Range";

                        var oorRange = new ThresholdRange
                        {
                            Display = display,
                            Label = display,
                            ValueMatch = display,
                            ColorHex = cHex,
                            Min = 0,
                            Max = 0
                        };

                        result.Add(new LegendStatRow
                        {
                            Range = oorRange,
                            Count = nonNumericItems.Count
                        });
                    }
                }
            }

            if (noCoverageRows.Count > 0)
            {
                var noCoverageRange = new ThresholdRange
                {
                    Display = "No Coverage",
                    Label = "No Coverage",
                    ValueMatch = "No Coverage",
                    ColorHex = "#000000"
                };
                result.Add(new LegendStatRow
                {
                    Range = noCoverageRange,
                    Count = noCoverageRows.Count
                });
            }

            foreach (var item in result)
                item.Percentage = (item.Count * 100.0) / total;

            return result;
        }

        private static double? ParseDouble(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            var str = value.Trim();
            if (str.Contains('@'))
                str = str.Split('@')[0].Trim();
            var match = Regex.Match(str, @"-?\d+(\.\d+)?");
            return match.Success && double.TryParse(match.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n)
                ? n
                : null;
        }

        private const int MaxSwatchCacheEntries = 256;
        private static readonly ConcurrentDictionary<string, byte[]> SwatchCache = new(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentQueue<string> SwatchCacheOrder = new();

        private static byte[] GenerateColorSwatchPng(string hex)
        {
            var key = string.IsNullOrWhiteSpace(hex) ? "#808080" : hex.Trim();
            if (SwatchCache.TryGetValue(key, out var cached))
                return cached;

            var (r, g, b) = ParseHexColor(key);
            const int w = 32;
            const int h = 20;
            using var image = new SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32>(w, h);
            var color = new SixLabors.ImageSharp.PixelFormats.Rgba32(r, g, b);
            var borderColor = new SixLabors.ImageSharp.PixelFormats.Rgba32(
                (byte)Math.Max(0, r - 30),
                (byte)Math.Max(0, g - 30),
                (byte)Math.Max(0, b - 30));

            image.ProcessPixelRows(accessor =>
            {
                for (int y = 0; y < h; y++)
                {
                    var row = accessor.GetRowSpan(y);
                    for (int x = 0; x < w; x++)
                    {
                        if (x == 0 || y == 0 || x == w - 1 || y == h - 1)
                            row[x] = borderColor;
                        else
                            row[x] = color;
                    }
                }
            });

            using var ms = new MemoryStream();
            image.SaveAsPng(ms);
            var bytes = ms.ToArray();
            AddSwatchToCache(key, bytes);
            return bytes;
        }

        private static void AddSwatchToCache(string key, byte[] bytes)
        {
            if (!SwatchCache.TryAdd(key, bytes))
                return;

            SwatchCacheOrder.Enqueue(key);
            while (SwatchCache.Count > MaxSwatchCacheEntries && SwatchCacheOrder.TryDequeue(out var oldKey))
                SwatchCache.TryRemove(oldKey, out _);
        }

        private static (byte R, byte G, byte B) ParseHexColor(string hex)
        {
            if (string.IsNullOrWhiteSpace(hex)) return (128, 128, 128);

            hex = hex.TrimStart('#');

            if (hex.Length == 3)
                hex = new string(new[] { hex[0], hex[0], hex[1], hex[1], hex[2], hex[2] });

            if (hex.Length == 8)
                hex = hex[2..];

            if (hex.Length == 6 && int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var c))
            {
                return ((byte)((c >> 16) & 0xFF), (byte)((c >> 8) & 0xFF), (byte)(c & 0xFF));
            }

            return (128, 128, 128);
        }

        public sealed class ThresholdRange
        {
            public string Display { get; set; } = "";
            public double Min { get; set; }
            public double Max { get; set; }
            public string ColorHex { get; set; } = "#808080";
            public string? ValueMatch { get; set; }
            public string? Label { get; set; }

            public ThresholdRange() { }

            public ThresholdRange(string display, double min, double max, string colorHex)
            {
                Display = string.IsNullOrWhiteSpace(display) ? FormatRange(min, max) : display;
                Min = min;
                Max = max;
                ColorHex = colorHex;
            }

            private static string FormatRange(double min, double max)
            {
                if (Math.Abs(min - max) < 0.0001)
                    return $"{min:0.##}";
                return $"{min:0.##} to {max:0.##}";
            }

            public string RangeOnlyDisplay
            {
                get
                {
                    if (!string.IsNullOrWhiteSpace(ValueMatch) &&
                        (ValueMatch.Equals("No Errors", StringComparison.OrdinalIgnoreCase) ||
                         ValueMatch.Equals("Low", StringComparison.OrdinalIgnoreCase) ||
                         ValueMatch.Equals("Medium", StringComparison.OrdinalIgnoreCase) ||
                         ValueMatch.Equals("High", StringComparison.OrdinalIgnoreCase)))
                    {
                        return FormatRange(Min, Max);
                    }

                    if (!string.IsNullOrWhiteSpace(ValueMatch))
                        return ValueMatch;

                    return FormatRange(Min, Max);
                }
            }

            public bool Contains(double val)
            {
                if (Math.Abs(Min - Max) < 0.0001)
                    return Math.Abs(val - Min) < 0.0001;

                if (Min < Max)
                    return val >= Min && val < Max;

                return val > Max && val <= Min;
            }

            public bool ContainsInclusive(double val)
            {
                var lower = Math.Min(Min, Max);
                var upper = Math.Max(Min, Max);
                return val > lower && val <= upper;
            }
        }
        public sealed class ReportThresholdConfig
        {
            public string Source { get; set; } = "Hardcoded";
            public List<ThresholdRange> WifiRssi { get; set; } = new();
            public List<ThresholdRange> WifiLinkSpeed { get; set; } = new();
            public List<ThresholdRange> WifiChannel { get; set; } = new();
            public List<ThresholdRange> WifiBand { get; set; } = new();
            public List<ThresholdRange> Rsrp { get; set; } = new();
            public List<ThresholdRange> Rsrq { get; set; } = new();
            public List<ThresholdRange> Sinr { get; set; } = new();
            public List<ThresholdRange> Mos { get; set; } = new();
            public List<ThresholdRange> DlTpt { get; set; } = new();
            public List<ThresholdRange> UlTpt { get; set; } = new();
            public List<ThresholdRange> Earfcn { get; set; } = new();
            public List<ThresholdRange> Bler { get; set; } = new();
            public List<ThresholdRange> VolteCall { get; set; } = new();
            public List<ThresholdRange> PuschTx { get; set; } = new();
            public List<ThresholdRange> Pci { get; set; } = new();
            public List<ThresholdRange> NodeBId { get; set; } = new();
            public List<ThresholdRange> CellId { get; set; } = new();

            public List<ThresholdRange> GetRangesForHeader(string header)
            {
                var h = (header ?? "").ToUpperInvariant().Trim();
                return h switch
                {
                    "WIFI_RSSI" => WifiRssi,
                    "LINK_SPEED" or "WIFI_LINK" => WifiLinkSpeed,
                    "CHANNEL" or "WIFI_CHANNEL" => WifiChannel,
                    "WIFI_BAND" => WifiBand,
                    "RSRP" => Rsrp,
                    "RSRQ" => Rsrq,
                    "SINR" => Sinr,
                    "MOS" => Mos,
                    "DL_THPT" => DlTpt,
                    "UL_THPT" => UlTpt,
                    "EARFCN" => Earfcn,
                    "LTE_BLER" or "BLER" => Bler,
                    "VOLTE_CALL" or "VOLTE" => VolteCall,
                    "PUSCH_TX" => PuschTx,
                    "PCI" => Pci,
                    "NODEB_ID" or "NODEB" => NodeBId,
                    "CELL_ID" or "CI" or "CELLID" or "CID" => CellId,
                    _ => Rsrp
                };
            }

            public string? GetColorForValue(string header, string value)
            {
                if (string.IsNullOrWhiteSpace(value)) return null;

                var ranges = GetRangesForHeader(header);
                if (ranges == null || ranges.Count == 0) return null;

                var trimmedValue = value.Trim();

                foreach (var r in ranges)
                {
                    if (!string.IsNullOrWhiteSpace(r.ValueMatch) &&
                        r.ValueMatch.Equals(trimmedValue, StringComparison.OrdinalIgnoreCase))
                    {
                        return r.ColorHex;
                    }
                }

                if (double.TryParse(trimmedValue, NumberStyles.Any, CultureInfo.InvariantCulture, out var dVal))
                {
                    foreach (var r in ranges)
                    {
                        if (string.IsNullOrWhiteSpace(r.ValueMatch) && dVal >= r.Min && dVal <= r.Max)
                        {
                            return r.ColorHex;
                        }
                    }
                }

                var headerUpper = (header ?? "").ToUpperInvariant().Trim();
                if (headerUpper == "EARFCN")
                {
                    var numMatch = Regex.Match(trimmedValue, @"\b\d+\b");
                    if (numMatch.Success && double.TryParse(numMatch.Value, NumberStyles.Any, CultureInfo.InvariantCulture, out var numVal))
                    {
                        foreach (var r in ranges)
                        {
                            if (string.IsNullOrWhiteSpace(r.ValueMatch) && numVal >= r.Min && numVal <= r.Max)
                            {
                                return r.ColorHex;
                            }
                        }
                    }

                    var resolvedBand = ResolveBandFromEarfcn(trimmedValue);
                    if (!string.IsNullOrWhiteSpace(resolvedBand))
                    {
                        foreach (var r in ranges)
                        {
                            if (!string.IsNullOrWhiteSpace(r.ValueMatch) &&
                                r.ValueMatch.Equals(resolvedBand, StringComparison.OrdinalIgnoreCase))
                            {
                                return r.ColorHex;
                            }
                            if (!string.IsNullOrWhiteSpace(r.Label) &&
                                (r.Label.StartsWith(resolvedBand, StringComparison.OrdinalIgnoreCase) ||
                                 r.Label.Contains(resolvedBand, StringComparison.OrdinalIgnoreCase)))
                            {
                                return r.ColorHex;
                            }
                            if (!string.IsNullOrWhiteSpace(r.Display) &&
                                (r.Display.StartsWith(resolvedBand, StringComparison.OrdinalIgnoreCase) ||
                                 r.Display.Contains(resolvedBand, StringComparison.OrdinalIgnoreCase)))
                            {
                                return r.ColorHex;
                            }
                        }
                    }
                }

                return null;
            }

            public static ReportThresholdConfig? FromSessionNotes(string? notes, string source)
            {
                var json = ExtractColorSettingsJson(notes);
                return FromColorSettingsJson(json, source);
            }

            public static string? ExtractColorSettingsJson(string? notes)
            {
                if (string.IsNullOrWhiteSpace(notes)) return null;

                var text = notes.Trim();
                if (text.StartsWith("{") && text.EndsWith("}"))
                    return text;

                var match = Regex.Match(text, @"(\{.*""color_settings"".*\}|\{.*""range"".*\})", RegexOptions.Singleline | RegexOptions.IgnoreCase);
                if (match.Success)
                    return match.Value;

                var jsonMatch = Regex.Match(text, @"\{.*\}", RegexOptions.Singleline);
                if (jsonMatch.Success)
                    return jsonMatch.Value;

                return null;
            }

            public static ReportThresholdConfig? FromColorSettingsJson(string? json, string source)
            {
                if (string.IsNullOrWhiteSpace(json)) return null;

                try
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(json);
                    if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
                        return null;

                    var fallback = Hardcoded();
                    var config = new ReportThresholdConfig
                    {
                        Source = source,
                        Rsrp = fallback.Rsrp,
                        Rsrq = fallback.Rsrq,
                        Sinr = fallback.Sinr,
                        Mos = fallback.Mos,
                        DlTpt = fallback.DlTpt,
                        UlTpt = fallback.UlTpt,
                        Earfcn = fallback.Earfcn,
                        Bler = fallback.Bler,
                        VolteCall = fallback.VolteCall,
                        PuschTx = fallback.PuschTx
                    };

                    var applied = false;

                    if (TryGetPropertyIgnoreCase(doc.RootElement, "range", out var rangeRoot) &&
                        rangeRoot.ValueKind == System.Text.Json.JsonValueKind.Object)
                    {
                        applied |= ApplyRangeMetric(rangeRoot, "WIFI_RSSI", ranges => config.WifiRssi = ranges);
                        applied |= ApplyRangeMetric(rangeRoot, "WIFI_LINK", ranges => config.WifiLinkSpeed = ranges);
                        applied |= ApplyRangeMetric(rangeRoot, "LINK_SPEED", ranges => config.WifiLinkSpeed = ranges);
                        applied |= ApplyRangeMetric(rangeRoot, "RSRP", ranges => config.Rsrp = ranges);
                        applied |= ApplyRangeMetric(rangeRoot, "RSRQ", ranges => config.Rsrq = ranges);
                        applied |= ApplyRangeMetric(rangeRoot, "SINR", ranges => config.Sinr = ranges);
                        applied |= ApplyRangeMetric(rangeRoot, "MOS", ranges => config.Mos = ranges);
                        applied |= ApplyRangeMetric(rangeRoot, "DL_THPT", ranges => config.DlTpt = ranges);
                        applied |= ApplyRangeMetric(rangeRoot, "UL_THPT", ranges => config.UlTpt = ranges);
                        applied |= ApplyRangeMetric(rangeRoot, "PUSCH_TX", ranges => config.PuschTx = ranges);
                        applied |= ApplyRangeMetric(rangeRoot, "EARFCN", ranges => config.Earfcn = ranges);
                    }

                    if (TryGetPropertyIgnoreCase(doc.RootElement, "value", out var valueRoot) &&
                        valueRoot.ValueKind == System.Text.Json.JsonValueKind.Object)
                    {
                        applied |= ApplyValueMetric(valueRoot, "WIFI_CHANNEL", ranges => config.WifiChannel = ranges);
                        applied |= ApplyValueMetric(valueRoot, "WIFI_BAND", ranges => config.WifiBand = ranges);
                        applied |= ApplyValueMetric(valueRoot, "BLER", ranges => config.Bler = ranges);
                        applied |= ApplyValueMetric(valueRoot, "LTE_BLER", ranges => config.Bler = ranges);
                        applied |= ApplyValueMetric(valueRoot, "VOLTE", ranges => config.VolteCall = ranges);
                        applied |= ApplyValueMetric(valueRoot, "VOLTE_CALL", ranges => config.VolteCall = ranges);
                    }

                    return applied ? config : null;
                }
                catch
                {
                    return null;
                }
            }

            public static ReportThresholdConfig Hardcoded()
            {
                return new ReportThresholdConfig
                {
                    Source = "Hardcoded",
                    Rsrp = new List<ThresholdRange>
                    {
                        new("-75 to 0",-75,0,"#006400"),
                        new("-85 to -75",-85,-75,"#92D050"),
                        new("-95 to -85",-95,-85,"#95D5F5"),
                        new("-105 to -95",-105,-95,"#0000FF"),
                        new("-115 to -105",-115,-105,"#FFFF00"),
                        new("-140 to -115",-140,-115,"#FF0000")
                    },
                    Rsrq = new List<ThresholdRange>
                    {
                        new("-5 to 0",-5,0,"#006400"),
                        new("-10 to -5",-10,-5,"#92D050"),
                        new("-15 to -10",-15,-10,"#95D5F5"),
                        new("-20 to -15",-20,-15,"#0000FF"),
                        new("-25 to -20",-25,-20,"#FFFF00"),
                        new("-30 to -25",-30,-25,"#FF0000")
                    },
                    Sinr = new List<ThresholdRange>
                    {
                        new("25 to 40",25,40,"#006400"),
                        new("15 to 25",15,25,"#92D050"),
                        new("10 to 15",10,15,"#95D5F5"),
                        new("5 to 10",5,10,"#0000FF"),
                        new("0 to 5",0,5,"#FFFF00"),
                        new("-20 to 0",-20,0,"#FF0000")
                    },
                    DlTpt = new List<ThresholdRange>
                    {
                        new("100 to 1000",100,1000,"#006400"),
                        new("50 to 100",50,100,"#92D050"),
                        new("20 to 50",20,50,"#95D5F5"),
                        new("10 to 20",10,20,"#0000FF"),
                        new("5 to 10",5,10,"#FFFF00"),
                        new("0 to 5",0,5,"#FF0000")
                    },
                    UlTpt = new List<ThresholdRange>
                    {
                        new("30 to 1000",30,1000,"#006400"),
                        new("15 to 30",15,30,"#92D050"),
                        new("10 to 15",10,15,"#95D5F5"),
                        new("5 to 10",5,10,"#0000FF"),
                        new("1 to 5",1,5,"#FFFF00"),
                        new("0 to 1",0,1,"#FF0000")
                    },
                    Earfcn = new List<ThresholdRange>
                    {
                        new("B3 1800MHz",0,0,"#4AA3FF") { ValueMatch="B3" },
                        new("B5 850MHz",0,0,"#00AA00") { ValueMatch="B5" },
                        new("B40 2300MHz",0,0,"#FFA500") { ValueMatch="B40" },
                        new("B41 2500MHz",0,0,"#FF1493") { ValueMatch="B41" },
                        new("B8 900MHz",0,0,"#4A148C") { ValueMatch="B8" }
                    },
                    Bler = new List<ThresholdRange>
                    {
                        new("0 to 2", 0, 2, "#006400") { Label = "No Errors", ValueMatch = "No Errors" },
                        new("2 to 5", 2, 5, "#66CC33") { Label = "Low", ValueMatch = "Low" },
                        new("5 to 10", 5, 10, "#FFFF00") { Label = "Medium", ValueMatch = "Medium" },
                        new("10 to 25", 10, 25, "#FF0000") { Label = "High", ValueMatch = "High" }
                    },
                    VolteCall = new List<ThresholdRange>
                    {
                        new("VoLTE Active",1,1,"#006400") { ValueMatch="1" },
                        new("No VoLTE",0,0,"#FF0000") { ValueMatch="0" }
                    },
                    PuschTx = new List<ThresholdRange>
                    {
                        new("<= 1 dBm",-50,1,"#006400"),
                        new("1 to 9 dBm",1,9,"#95D5F5"),
                        new("9 to 16 dBm",9,16,"#0000FF"),
                        new("16 to 21 dBm",16,21,"#FFFF00"),
                        new("> 21 dBm",21,35,"#FF0000")
                    }
                };
            }

            private static bool ApplyRangeMetric(System.Text.Json.JsonElement root, string metric, Action<List<ThresholdRange>> apply)
            {
                if (!TryGetPropertyIgnoreCase(root, metric, out var element) || element.ValueKind != System.Text.Json.JsonValueKind.Array)
                    return false;

                var ranges = ParseThresholdArray(element, valueMode: false);
                if (ranges.Count == 0) return false;

                apply(ranges);
                return true;
            }

            private static bool ApplyValueMetric(System.Text.Json.JsonElement root, string metric, Action<List<ThresholdRange>> apply)
            {
                if (!TryGetPropertyIgnoreCase(root, metric, out var element) || element.ValueKind != System.Text.Json.JsonValueKind.Array)
                    return false;

                var ranges = ParseThresholdArray(element, valueMode: true);
                if (ranges.Count == 0) return false;

                apply(ranges);
                return true;
            }

            private static List<ThresholdRange> ParseThresholdArray(System.Text.Json.JsonElement element, bool valueMode)
            {
                var ranges = new List<ThresholdRange>();
                if (element.ValueKind != System.Text.Json.JsonValueKind.Array) return ranges;

                foreach (var item in element.EnumerateArray())
                {
                    if (item.ValueKind != System.Text.Json.JsonValueKind.Object) continue;

                    var min = GetDouble(item, "min");
                    var max = GetDouble(item, "max");
                    var val = GetStringOrNumberFallback(item, "value");

                    if (valueMode)
                    {
                        if (string.IsNullOrWhiteSpace(val)) continue;

                        ranges.Add(new ThresholdRange(
                            GetStringOrNumberFallback(item, "label", "range", "name") ?? val,
                            0, 0, GetColor(item))
                        {
                            ValueMatch = val
                        });
                        continue;
                    }

                    ranges.Add(new ThresholdRange(
                        GetStringOrNumberFallback(item, "label", "range", "name") ?? "",
                        min, max, GetColor(item)));
                }

                return ranges;
            }

            private static bool TryGetPropertyIgnoreCase(System.Text.Json.JsonElement root, string propertyName, out System.Text.Json.JsonElement value)
            {
                if (root.ValueKind == System.Text.Json.JsonValueKind.Object)
                {
                    foreach (var prop in root.EnumerateObject())
                    {
                        if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase))
                        {
                            value = prop.Value;
                            return true;
                        }
                    }
                }

                value = default;
                return false;
            }

            private static double GetDouble(System.Text.Json.JsonElement item, string propertyName)
            {
                if (TryGetPropertyIgnoreCase(item, propertyName, out var prop))
                {
                    if (prop.ValueKind == System.Text.Json.JsonValueKind.Number && prop.TryGetDouble(out var val))
                        return val;

                    if (prop.ValueKind == System.Text.Json.JsonValueKind.String &&
                        double.TryParse(prop.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed))
                        return parsed;
                }

                return 0;
            }

            private static string? GetStringOrNumberFallback(System.Text.Json.JsonElement item, params string[] propertyNames)
            {
                foreach (var name in propertyNames)
                {
                    if (!TryGetPropertyIgnoreCase(item, name, out var prop)) continue;

                    if (prop.ValueKind == System.Text.Json.JsonValueKind.String)
                        return prop.GetString();

                    if (prop.ValueKind == System.Text.Json.JsonValueKind.Number)
                        return prop.GetRawText();
                }

                return null;
            }

            private static string GetColor(System.Text.Json.JsonElement item)
            {
                return GetStringOrNumberFallback(item, "color", "colorHex", "color_hex", "hex") ?? "#808080";
            }
        }

        /// <summary>Reads width/height in pixels from a PNG's IHDR chunk (bytes 16-23).</summary>
        private static (int WidthPx, int HeightPx) ReadPngSizePx(byte[] png)
        {
            const int fallbackPx = 800;
            if (png.Length < 24 || png[0] != 0x89 || png[1] != 0x50 || png[2] != 0x4E || png[3] != 0x47)
                return (fallbackPx, fallbackPx * 3 / 4);

            int width = (png[16] << 24) | (png[17] << 16) | (png[18] << 8) | png[19];
            int height = (png[20] << 24) | (png[21] << 16) | (png[22] << 8) | png[23];

            if (width <= 0 || height <= 0)
                return (fallbackPx, fallbackPx * 3 / 4);

            return (width, height);
        }

        private static byte[] ResolveLegendImageBytes(
            string header,
            List<WalkTestLogRow> bandRows,
            ReportThresholdConfig thresholds,
            IReadOnlyDictionary<string, byte[]?> imageBytesByUrl,
            long primarySessionId)
        {
            string keyZip = "LEGEND_" + header.ToUpperInvariant();
            if (imageBytesByUrl.TryGetValue(keyZip, out var b1) && b1 != null && b1.Length > 0)
                return b1;

            string url1 = BuildLegendImageUrl((int)primarySessionId, header);
            if (imageBytesByUrl.TryGetValue(url1, out var b2) && b2 != null && b2.Length > 0)
                return b2;

            string url2 = BuildGlobalLegendImageUrl(header);
            if (imageBytesByUrl.TryGetValue(url2, out var b3) && b3 != null && b3.Length > 0)
                return b3;

            return GenerateLegendPng(header, bandRows, thresholds);
        }

        /// <summary>
        /// Generates a clean high-definition color-coded vector legend PNG graphic in memory (with Ranges, Count, & Percentage).
        /// </summary>
        private static byte[] GenerateLegendPng(
            string header,
            List<WalkTestLogRow>? allRows = null,
            ReportThresholdConfig? thresholds = null,
            bool filterByImageName = true,
            bool showSampleCount = false,
            bool earfcnWise = true)
        {
            thresholds ??= ReportThresholdConfig.Hardcoded();
            allRows ??= new List<WalkTestLogRow>();

            bool isUniqueValues = IsUniqueValueHeader(header);
            bool isEarfcn = string.Equals(header, "EARFCN", StringComparison.OrdinalIgnoreCase);

            var uniqueVals = isUniqueValues ? GetUniqueValuesForHeader(allRows, header, filterByImageName) : null;
            var stats = !isUniqueValues ? CalculateLegendStatistics(allRows, header, thresholds, filterByImageName) : null;

            var lines = new List<(string Label, Rgba32 Color)>();
            if (isUniqueValues && uniqueVals != null)
            {
                var headerUpper = header.ToUpperInvariant().Trim();
                List<WalkTestLogRow> targetRows;
                if (filterByImageName)
                {
                    var validImageRows = allRows.Where(r => RowHasImageName(r, headerUpper)).ToList();
                    targetRows = validImageRows.Count > 0 ? validImageRows : allRows;
                }
                else
                {
                    targetRows = allRows;
                }
                var totalCount = targetRows.Count;

                var noCoverageRows = targetRows.Where(r => IsNoCoverageRow(r, headerUpper)).ToList();
                var coveredRows = targetRows.Where(r => !IsNoCoverageRow(r, headerUpper)).ToList();

                var matchedRowIds = new HashSet<int>();

                for (int i = 0; i < uniqueVals.Count; i++)
                {
                    var val = uniqueVals[i];
                    var matchingRows = coveredRows.Where(r =>
                        string.Equals(headerUpper switch
                        {
                            "PCI" => r.Pci,
                            "NODEB_ID" => r.NodeBId,
                            "EARFCN" => r.Earfcn,
                            _ => r.CellId
                        }, val, StringComparison.OrdinalIgnoreCase)).ToList();

                    foreach (var mr in matchingRows) matchedRowIds.Add(mr.Id);

                    int valCount = matchingRows.Count;

                    double pct = totalCount > 0 ? (valCount * 100.0 / totalCount) : 0;

                    string valDisplay = val;
                    if (isEarfcn && !val.Contains('('))
                    {
                        var band = ResolveBandFromEarfcn(val);
                        if (!string.IsNullOrWhiteSpace(band))
                        {
                            valDisplay = $"{val} ({band})";
                        }
                    }

                    string lineLabel = $"{headerUpper} {valDisplay}  ({valCount} | {pct:0.00}%)";

                    // Color lookup:
                    // 1. From Image Name (MetricColors) of matching rows (image_plot / image_name)
                    string? hexColor = GetHexColorFromRows(matchingRows, headerUpper);

                    // 2. From ColorSettings / thresholds (only for non-EARFCN discrete IDs like CI, PCI, NodeB ID fallback)
                    if (string.IsNullOrWhiteSpace(hexColor) && !isEarfcn)
                    {
                        hexColor = thresholds.GetColorForValue(headerUpper, val);
                    }

                    // 3. Fallback to distinct palette color per unique value (for EARFCN and others)
                    if (string.IsNullOrWhiteSpace(hexColor))
                    {
                        var palette = new[]
                        {
                            "#4A148C", "#2196F3", "#4CAF50", "#FF9800", "#E91E63", "#9C27B0",
                            "#00BCD4", "#FF5722", "#795548", "#607D8B", "#3F51B5", "#009688",
                            "#D81B60", "#8E24AA", "#1E88E5", "#00ACC1", "#43A047", "#FB8C00"
                        };
                        hexColor = palette[i % palette.Length];
                    }

                    var (r, g, b) = ParseHexColor(hexColor);
                    lines.Add((lineLabel, new Rgba32(r, g, b)));
                }

                var unmatchedCoveredRows = coveredRows
                    .Where(r => !matchedRowIds.Contains(r.Id))
                    .Where(r => {
                        var v = headerUpper switch
                        {
                            "PCI" => r.Pci,
                            "NODEB_ID" => r.NodeBId,
                            "EARFCN" => r.Earfcn,
                            _ => r.CellId
                        };
                        return !string.IsNullOrWhiteSpace(v);
                    })
                    .ToList();
                if (unmatchedCoveredRows.Count > 0)
                {
                    var groups = unmatchedCoveredRows.GroupBy(r =>
                        (r.MetricColors != null && r.MetricColors.TryGetValue(headerUpper, out var ch) && !string.IsNullOrWhiteSpace(ch))
                            ? NormalizeColorHex(ch)
                            : (GetHexColorFromRows(new List<WalkTestLogRow> { r }, headerUpper) ?? "#888888"),
                        StringComparer.OrdinalIgnoreCase);

                    foreach (var cg in groups)
                    {
                        var hexColor = cg.Key;
                        int groupCount = cg.Count();
                        double pct = totalCount > 0 ? (groupCount * 100.0 / totalCount) : 0;
                        var (r, g, b) = ParseHexColor(hexColor);
                        string lineLabel = $"Out of Range  ({groupCount} | {pct:0.00}%)";
                        lines.Add((lineLabel, new Rgba32(r, g, b)));
                    }
                }

                if (noCoverageRows.Count > 0)
                {
                    int noCovCount = noCoverageRows.Count;
                    double noCovPct = totalCount > 0 ? (noCovCount * 100.0 / totalCount) : 0;
                    string noCovLabel = $"No Coverage  ({noCovCount} | {noCovPct:0.00}%)";
                    lines.Add((noCovLabel, new Rgba32(0, 0, 0)));
                }

                if (lines.Count == 0)
                {
                    lines.Add(($"{headerUpper} Unique Values", new Rgba32(80, 85, 95)));
                }
            }
            else if (stats != null && stats.Count > 0)
            {
                foreach (var stat in stats)
                {
                    var hexColor = !string.IsNullOrWhiteSpace(stat.Range.ColorHex) ? stat.Range.ColorHex : "#808080";
                    var (r, g, b) = ParseHexColor(hexColor);
                    var rangeDisplay = isEarfcn
                        ? (!string.IsNullOrWhiteSpace(stat.Range.Display) ? stat.Range.Display : (!string.IsNullOrWhiteSpace(stat.Range.Label) ? stat.Range.Label : stat.Range.RangeOnlyDisplay))
                        : stat.Range.RangeOnlyDisplay;
                    if (header.Equals("BAND", StringComparison.OrdinalIgnoreCase) && allRows.Any(r => r.IsWifi)
                        && !string.IsNullOrWhiteSpace(stat.Range.Label)) rangeDisplay = stat.Range.Label;
                    if (string.IsNullOrWhiteSpace(rangeDisplay)) rangeDisplay = stat.Range.Display;

                    string label = $"{rangeDisplay}  ({stat.Count} | {stat.Percentage:0.00}%)";
                    lines.Add((label, new Rgba32(r, g, b)));
                }
            }
            else
            {
                var ranges = thresholds.GetRangesForHeader(header);
                foreach (var r in ranges)
                {
                    var (red, green, blue) = ParseHexColor(r.ColorHex);
                    var label = !string.IsNullOrWhiteSpace(r.Display) ? r.Display : r.RangeOnlyDisplay;
                    lines.Add((label, new Rgba32(red, green, blue)));
                }
            }

            int count = Math.Max(1, lines.Count);
            const int boxW = 22;          // Large 22x14px color swatch box
            const int boxH = 14;
            const int spacing = 10;       // Spacing between rows
            const int padding = 16;       // Card padding
            const int textPadding = 12;   // Text padding after swatch
            const int fontSize = 16;      // Large 16pt bold font
            const int titleFontSize = 18; // Large 18pt bold title font
            const int titleGap = 8;       // Gap under title

            using var typeface = SKTypeface.FromFamilyName("Arial", SKFontStyleWeight.Bold, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright);
            using var font = new SKFont(typeface, fontSize) { Embolden = true };
            using var titleFont = new SKFont(typeface, titleFontSize) { Embolden = true };
            using var textPaint = new SKPaint { Color = new SKColor(15, 20, 30), IsAntialias = true, TextAlign = SKTextAlign.Left };
            using var titlePaint = new SKPaint { Color = new SKColor(10, 40, 120), IsAntialias = true, TextAlign = SKTextAlign.Left };

            var titleText = FormatLegendTitle(header);

            float maxTextWidth = 0;
            foreach (var item in lines)
            {
                var w = textPaint.MeasureText(item.Label ?? "");
                if (w > maxTextWidth) maxTextWidth = w;
            }
            var titleWidth = titlePaint.MeasureText(titleText);

            int width = Math.Max(420, padding * 2 + boxW + textPadding + (int)Math.Ceiling(maxTextWidth) + 16);
            width = Math.Max(width, padding * 2 + (int)Math.Ceiling(titleWidth) + 16);

            int titleBlockHeight = titleFontSize + titleGap + 6;
            int height = padding + titleBlockHeight + count * boxH + (count - 1) * spacing + padding;

            using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
            var canvas = surface.Canvas;
            canvas.Clear(new SKColor(255, 255, 255, 255));

            using var borderPaint = new SKPaint
            {
                Color = new SKColor(170, 175, 185),
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 2,
                IsAntialias = true
            };
            canvas.DrawRect(1.0f, 1.0f, width - 2, height - 2, borderPaint);

            // Title Header
            var titleBaselineY = padding + titleFontSize;
            canvas.DrawText(titleText, padding, titleBaselineY, titleFont, titlePaint);

            using var separatorPaint = new SKPaint
            {
                Color = new SKColor(190, 195, 205),
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 2,
                IsAntialias = true
            };
            var separatorY = titleBaselineY + titleGap;
            canvas.DrawLine(padding, separatorY, width - padding, separatorY, separatorPaint);

            int listTop = padding + titleBlockHeight;

            for (int i = 0; i < lines.Count; i++)
            {
                var (label, color) = lines[i];
                int boxTop = listTop + i * (boxH + spacing);

                using var boxFill = new SKPaint { Color = new SKColor(color.R, color.G, color.B), IsAntialias = true };
                var rect = new SKRect(padding, boxTop, padding + boxW, boxTop + boxH);
                canvas.DrawRect(rect, boxFill);

                var textX = padding + boxW + textPadding;
                var textY = boxTop + boxH - 1;
                canvas.DrawText(label ?? "", textX, textY, font, textPaint);
            }

            using var snapshot = surface.Snapshot();
            using var encoded = snapshot.Encode(SKEncodedImageFormat.Png, 100);
            using var ms = new MemoryStream();
            encoded.SaveTo(ms);
            return ms.ToArray();
        }

        /// <summary>Human-friendly title shown at the top of a generated legend (e.g. "RSRP" -> "RSRP (dBm)").</summary>
        private static string FormatLegendTitle(string header)
        {
            var h = (header ?? "").ToUpperInvariant().Trim();
            return h switch
            {
                "WIFI_RSSI" => "Wi-Fi RSSI (dBm)",
                "LINK_SPEED" => "Wi-Fi Link Speed (Mbps)",
                "CHANNEL" => "Wi-Fi Channel",
                "RSRP" => "RSRP (dBm)",
                "RSRQ" => "RSRQ (dB)",
                "SINR" => "SINR (dB)",
                "DL_THPT" => "DL Throughput (Mbps)",
                "UL_THPT" => "UL Throughput (Mbps)",
                "LTE_BLER" or "BLER" => "BLER",
                "VOLTE_CALL" or "VOLTE" => "VoLTE Call",
                "PUSCH_TX" => "PUSCH Tx Power (dBm)",
                "EARFCN" => "EARFCN / Band",
                "CI" => "CI (Cell ID)",
                "CELL_ID" => "Cell ID",
                _ => string.IsNullOrWhiteSpace(header) ? "Legend" : header
            };
        }

        private static SixLabors.ImageSharp.PixelFormats.Rgba32[] GetLegendColorsForHeader(string header)
        {
            return new SixLabors.ImageSharp.PixelFormats.Rgba32[]
            {
                new(112, 173, 71),  // Excellent - Green
                new(146, 208, 80),  // Good - Light Green
                new(255, 192, 0),   // Fair - Yellow
                new(192, 0, 0)      // Poor - Red
            };
        }

        /// <summary>Converts a pixel size to EMU at 96 DPI, capping width and scaling height to match.</summary>
        private static (int WidthEmu, int HeightEmu) ScaleToEmu((int WidthPx, int HeightPx) sizePx, int maxWidthEmu)
        {
            const int emuPerPixel = 9525; // 96 DPI
            var widthEmu = sizePx.WidthPx * emuPerPixel;
            var heightEmu = sizePx.HeightPx * emuPerPixel;

            if (widthEmu <= maxWidthEmu)
                return (widthEmu, heightEmu);

            var scale = (double)maxWidthEmu / widthEmu;
            return (maxWidthEmu, (int)(heightEmu * scale));
        }

        private static List<int> ResolveSessionIds(IEnumerable<long>? requestSessionIds, string? projectSessionIds)
        {
            var ids = new List<long>();

            if (requestSessionIds != null)
                ids.AddRange(requestSessionIds.Where(x => x > 0));

            if (!string.IsNullOrWhiteSpace(projectSessionIds))
            {
                ids.AddRange(
                    Regex.Split(projectSessionIds, @"[,\s;|]+")
                        .Select(x => long.TryParse(x.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ? id : 0)
                        .Where(x => x > 0));
            }

            return ids
                .Where(x => x <= int.MaxValue)
                .Select(x => (int)x)
                .Distinct()
                .ToList();
        }

        private static List<long>? ParseSessionIds(string? sessionIds)
        {
            if (string.IsNullOrWhiteSpace(sessionIds))
                return null;

            return Regex.Split(sessionIds, @"[,\s;|]+")
                .Select(x => long.TryParse(x.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ? id : 0)
                .Where(x => x > 0)
                .Distinct()
                .ToList();
        }

        private static string BuildImageUrl(int sessionId, string header)
        {
            return $"{ImageBaseUrl}/{sessionId}_{header}.png";
        }

        private static string BuildLegendImageUrl(int sessionId, string header)
        {
            return $"{ImageBaseUrl}/{sessionId}_{header}_legend.png";
        }

        private static string BuildGlobalLegendImageUrl(string header)
        {
            return $"{ImageBaseUrl}/legend_{header.ToLower(CultureInfo.InvariantCulture)}.png";
        }

        private static string? ResolveBandFromEarfcn(string? earfcnRaw)
        {
            if (string.IsNullOrWhiteSpace(earfcnRaw)) return null;

            var match = Regex.Match(earfcnRaw, @"\b\d+\b");
            if (!match.Success || !int.TryParse(match.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var e))
                return null;

            return e switch
            {
                >= 0 and <= 599 => "B1",
                >= 600 and <= 1199 => "B2",
                >= 1200 and <= 1949 => "B3",
                >= 1950 and <= 2399 => "B4",
                >= 2400 and <= 2649 => "B5",
                >= 2750 and <= 3449 => "B7",
                >= 3450 and <= 3799 => "B8",
                >= 3800 and <= 4149 => "B9",
                >= 4150 and <= 4749 => "B10",
                >= 4750 and <= 4949 => "B11",
                >= 5000 and <= 5179 => "B12",
                >= 5180 and <= 5279 => "B13",
                >= 5280 and <= 5379 => "B14",
                >= 5730 and <= 5849 => "B17",
                >= 5850 and <= 5999 => "B18",
                >= 6000 and <= 6149 => "B19",
                >= 6150 and <= 6449 => "B20",
                >= 6450 and <= 6599 => "B21",
                >= 6600 and <= 7399 => "B28",
                >= 7500 and <= 7699 => "B26",
                >= 8650 and <= 9649 => "B41",
                >= 9750 and <= 9869 => "B42",
                >= 9870 and <= 9989 => "B43",
                >= 37750 and <= 38249 => "B38",
                >= 38250 and <= 38649 => "B39",
                >= 38650 and <= 39649 => "B40",
                >= 39650 and <= 41589 => "B41",
                >= 41590 and <= 43589 => "B42",
                >= 43590 and <= 45589 => "B43",
                >= 45590 and <= 46589 => "B48",
                >= 151600 and <= 160600 => "n28",
                >= 422000 and <= 434000 => "n40",
                >= 500000 and <= 537000 => "n41",
                >= 620000 and <= 653333 => "n78",
                _ => null
            };
        }

        private static string ResolveReportBandSheetName(WalkTestLogRow row, bool earfcnWise)
        {
            var extra = ExtractBandMetadataFromExtraJson(row.ExtraJson);
            var band = IsMissingBandValue(row.Band) ? extra.Band : row.Band;
            var earfcn = IsMissingBandValue(row.Earfcn) ? extra.Earfcn : row.Earfcn;

            if (IsMissingBandValue(band) || IsMissingBandValue(earfcn))
            {
                var primary = ExtractBandMetadataFromCellInfo(row.PrimaryCellInfo);
                if (IsMissingBandValue(band)) band = primary.Band;
                if (IsMissingBandValue(earfcn)) earfcn = primary.Earfcn;
            }

            return ToBandSheetName(band, row.Network, earfcn, row.PrimaryCellInfo ?? row.Primary, earfcnWise);
        }

        private static bool IsMissingBandValue(string? value) =>
            string.IsNullOrWhiteSpace(value)
            || value.Equals("NA", StringComparison.OrdinalIgnoreCase)
            || value.Equals("N/A", StringComparison.OrdinalIgnoreCase)
            || value.Equals("Unknown", StringComparison.OrdinalIgnoreCase)
            || value.Equals("Unknown Band", StringComparison.OrdinalIgnoreCase)
            || value.Equals("null", StringComparison.OrdinalIgnoreCase)
            || value is "@" or "-1" or "0";

        private static (string? Band, string? Earfcn) ExtractBandMetadataFromExtraJson(string? extraJson)
        {
            if (string.IsNullOrWhiteSpace(extraJson)) return (null, null);

            string? band = null;
            string? earfcn = null;
            try
            {
                using var document = JsonDocument.Parse(extraJson);
                void Visit(JsonElement element, int depth)
                {
                    if (depth > 32 || band != null && earfcn != null) return;
                    if (element.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var property in element.EnumerateObject())
                        {
                            var key = Regex.Replace(property.Name, "[^A-Za-z0-9]", "").ToLowerInvariant();
                            var value = property.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number
                                ? property.Value.ToString().Trim()
                                : null;

                            if (value != null && IsMissingBandValue(band)
                                && key is "band" or "bandname" or "frequencyband" or "freqband" or "lteband" or "nrband")
                                band = value;
                            else if (value != null && IsMissingBandValue(earfcn)
                                && key is "earfcn" or "lteearfcn" or "arfcn" or "nrarfcn" or "nrarfcn" or "uarfcn")
                                earfcn = value;

                            if (property.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                                Visit(property.Value, depth + 1);
                            else if (property.Value.ValueKind == JsonValueKind.String)
                            {
                                var nested = property.Value.GetString()?.Trim();
                                if (!string.IsNullOrEmpty(nested) && (nested.StartsWith("{") || nested.StartsWith("[")))
                                {
                                    try
                                    {
                                        using var nestedDocument = JsonDocument.Parse(nested);
                                        Visit(nestedDocument.RootElement, depth + 1);
                                    }
                                    catch (JsonException) { }
                                }
                            }
                        }
                    }
                    else if (element.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in element.EnumerateArray()) Visit(item, depth + 1);
                    }
                }

                Visit(document.RootElement, 0);
            }
            catch (JsonException) { }

            return (band, earfcn);
        }

        private static (string? Band, string? Earfcn) ExtractBandMetadataFromCellInfo(string? cellInfo)
        {
            if (string.IsNullOrWhiteSpace(cellInfo)) return (null, null);

            var bandMatch = Regex.Match(cellInfo,
                @"(?:^|[\s,;{])(?:m?band|frequencyBand|freqBand)\s*[:=]\s*['""]?([BbNn]?\d{1,3}[A-Za-z]?)",
                RegexOptions.IgnoreCase);
            var earfcnMatch = Regex.Match(cellInfo,
                @"(?:earfcn|arfcn|uarfcn|bcch)\s*[:=]\s*['""]?(\d{1,7})",
                RegexOptions.IgnoreCase);
            return (
                bandMatch.Success ? bandMatch.Groups[1].Value : null,
                earfcnMatch.Success ? earfcnMatch.Groups[1].Value : null);
        }

        private static string ToBandSheetName(string? band, string? network, string? earfcn = null, string? primaryCellInfo = null, bool earfcnWise = false)
        {
            var value = (band ?? string.Empty).Trim();

            bool isInvalidBand = string.IsNullOrWhiteSpace(value) ||
                                 value.Equals("NA", StringComparison.OrdinalIgnoreCase) ||
                                 value.Equals("N/A", StringComparison.OrdinalIgnoreCase) ||
                                 value.Equals("Unknown", StringComparison.OrdinalIgnoreCase) ||
                                 value.Equals("Unknown Band", StringComparison.OrdinalIgnoreCase) ||
                                 value.Equals("null", StringComparison.OrdinalIgnoreCase);

            if (isInvalidBand && !string.IsNullOrWhiteSpace(earfcn))
            {
                var resolved = ResolveBandFromEarfcn(earfcn);
                if (!string.IsNullOrWhiteSpace(resolved))
                {
                    value = resolved;
                    isInvalidBand = false;
                }
            }

            if (isInvalidBand)
            {
                return "Unknown Band";
            }

            value = value.Replace("LTE", "", StringComparison.OrdinalIgnoreCase).Trim();
            value = Regex.Replace(value, @"\s+", "");

            string resolvedBandName;
            if (Regex.IsMatch(value, @"^[BbNn]\d+[A-Za-z]?$"))
                resolvedBandName = value.StartsWith("n", StringComparison.OrdinalIgnoreCase)
                    ? "n" + value[1..]
                    : "B" + value[1..];
            else
            {
                var match = Regex.Match(value, @"\d+");
                if (match.Success)
                {
                    var prefix = (network != null && (network.Contains("5G", StringComparison.OrdinalIgnoreCase) || network.Contains("NR", StringComparison.OrdinalIgnoreCase))) ? "n" : "B";
                    resolvedBandName = $"{prefix}{match.Value}";
                }
                else
                {
                    resolvedBandName = value.Length <= 31 ? value : value[..31];
                }
            }

            if (earfcnWise && !string.IsNullOrWhiteSpace(earfcn) && earfcn != "0" && earfcn != "-1")
            {
                return $"{earfcn.Trim()} ({resolvedBandName})";
            }

            return resolvedBandName;
        }

        private static string FormatBandValue(int? band)
        {
            return band.HasValue ? $"B{band.Value}" : "";
        }

        private static string FormatValue(int? value)
        {
            return value?.ToString(CultureInfo.InvariantCulture) ?? "";
        }

        private static string FormatValue(float? value)
        {
            return value?.ToString("0.######", CultureInfo.InvariantCulture) ?? "";
        }

        private static string FormatValue(double? value)
        {
            return value?.ToString("0.######", CultureInfo.InvariantCulture) ?? "";
        }

        private static string BandSortKey(string value)
        {
            var match = Regex.Match(value ?? "", @"\d+");
            return match.Success && int.TryParse(match.Value, out var number)
                ? number.ToString("000000", CultureInfo.InvariantCulture)
                : value ?? "";
        }

        public sealed class WalkTestExcelReportRequest
        {
            public string? JobId { get; set; }
            public string? CompanyCode { get; set; }
            public long? SessionId { get; set; }
            public string? Region { get; set; }
            public string? EmailId { get; set; }
            [JsonPropertyName("email_id")] public string? EmailIdSnake { get; set; }
            public List<string>? EmailIds { get; set; }
            [JsonPropertyName("email_ids")] public List<string>? EmailIdsSnake { get; set; }
            public bool EmailReport { get; set; }
            public int ProjectId { get; set; }
            public List<long>? SessionIds { get; set; }
            public string? Provider { get; set; }
            public string? NetworkType { get; set; }
            public DateTime? StartDate { get; set; }
            public DateTime? EndDate { get; set; }
            public int? Limit { get; set; }
            public string? ReportMode { get; set; }
            public string? SheetMode { get; set; }
            public string? Mode { get; set; }
            public bool? FilterByImageName { get; set; }
            public string? ImageFilter { get; set; }
            public string? EarfcnMode { get; set; }
            public bool? EarfcnWise { get; set; }
        }

        private sealed class WalkTestLogRow
        {
            public int Id { get; set; }
            public int SessionId { get; set; }
            public DateTime? Timestamp { get; set; }
            public float? Lat { get; set; }
            public float? Lon { get; set; }
            public float? X { get; set; }
            public float? Y { get; set; }
            public string? IndoorOutdoor { get; set; }
            public string? Network { get; set; }
            public bool IsWifi { get; set; }
            public float? WifiRssi { get; set; }
            public float? WifiLinkSpeed { get; set; }
            public string? WifiChannel { get; set; }
            public string? WifiSsid { get; set; }
            public string? WifiBssid { get; set; }
            public string? WifiPrimaryCellInfo { get; set; }
            public string? PrimaryCellInfo { get; set; }
            public ReportThresholdConfig? WifiThresholds { get; set; }
            public string? Provider { get; set; }
            public string? Band { get; set; }
            public string BandSheetName { get; set; } = "Unknown Band";
            public string? Pci { get; set; }
            public float? Rsrp { get; set; }
            public float? Rsrq { get; set; }
            public float? Sinr { get; set; }
            public string? DlTpt { get; set; }
            public string? UlTpt { get; set; }
            public float? Mos { get; set; }
            public string? Apps { get; set; }
            public string? NodeBId { get; set; }
            public string? CellId { get; set; }
            public string? Earfcn { get; set; }
            public string? ExtraJson { get; set; }
            public string? Bler { get; set; }
            public string? VolteCall { get; set; }
            public float? Cqi { get; set; }
            public string? Ta { get; set; }
            public int? Level { get; set; }
            public string? Primary { get; set; }
            public string? RawImageName { get; set; }
            public Dictionary<string, string>? MetricColors { get; set; }
            public int FileIndex { get; set; }
            public string? SourceFileName { get; set; }
            public int FileGroup { get; set; } = 1;
        }

        private sealed class WalkTestSiteSummaryRow
        {
            public string Source { get; set; } = "";
            public int SourceId { get; set; }
            public int? Version { get; set; }
            public string? Status { get; set; }
            public int? Site { get; set; }
            public int? SiteName { get; set; }
            public string? Sector { get; set; }
            public int? CellId { get; set; }
            public int? SecId { get; set; }
            public double? Latitude { get; set; }
            public double? Longitude { get; set; }
            public int? Tac { get; set; }
            public int? Pci { get; set; }
            public int? Azimuth { get; set; }
            public int? Height { get; set; }
            public int? Band { get; set; }
            public int? Earfcn { get; set; }
            public int? Bw { get; set; }
            public int? MTilt { get; set; }
            public int? ETilt { get; set; }
            public double? TxPower { get; set; }
            public double? ReferenceSignalPower { get; set; }
            public string? Frequency { get; set; }
            public string? Cluster { get; set; }
            public string? Technology { get; set; }
        }

        internal sealed class XlsxWorkbook
        {
            public List<XlsxSheet> Sheets { get; } = new();
        }

        internal sealed class XlsxSheet
        {
            public XlsxSheet(string name)
            {
                Name = name;
            }

            public string Name { get; }
            public double[]? ColumnWidths { get; set; }
            public List<XlsxRow> Rows { get; } = new();
            public List<XlsxImage> Images { get; } = new();
            public bool FreezeTopRow { get; set; } = false;
        }

        /// <summary>
        /// A picture to embed in the sheet, anchored to the top-left of a specific cell.
        /// RowIndex0/ColIndex0 are 0-based (matching OOXML drawing anchors).
        /// </summary>
        internal sealed class XlsxImage
        {
            public XlsxImage(int rowIndex0, int colIndex0, byte[] data, int widthEmu = 1724025, int heightEmu = 889000, int cellSpanCols = 6)
            {
                RowIndex0 = rowIndex0;
                ColIndex0 = colIndex0;
                Data = data;
                WidthEmu = widthEmu;
                HeightEmu = heightEmu;
                CellSpanCols = cellSpanCols;
            }

            public int RowIndex0 { get; }
            public int ColIndex0 { get; }
            public byte[] Data { get; }
            public int WidthEmu { get; }
            public int HeightEmu { get; }
            public int CellSpanCols { get; }
        }

        internal sealed class XlsxRow
        {
            public XlsxRow(double? height = null)
            {
                Height = height;
            }

            public double? Height { get; }
            public List<XlsxCell> Cells { get; } = new();

            public static XlsxRow Title(string text, int span)
            {
                var row = new XlsxRow(28);
                row.Cells.Add(XlsxCell.Text(text, 1));
                for (var i = 1; i < span; i++)
                    row.Cells.Add(XlsxCell.Text(""));
                return row;
            }

            public static XlsxRow Header(params string[] values)
            {
                var row = new XlsxRow(26);
                row.Cells.AddRange(values.Select(value => XlsxCell.Text(value, 2)));
                return row;
            }

            public static XlsxRow Data(params string?[] values)
            {
                var row = new XlsxRow(22);
                row.Cells.AddRange(values.Select(value => XlsxCell.Text(value ?? "", 3)));
                return row;
            }

            public static XlsxRow FromText(string label, string value)
            {
                var row = new XlsxRow(22);
                row.Cells.Add(XlsxCell.Text(label, 4));
                row.Cells.Add(XlsxCell.Text(value, 3));
                return row;
            }

            public static XlsxRow Blank()
            {
                return new XlsxRow(16);
            }
        }

        internal sealed class XlsxCell
        {
            public string? TextValue { get; init; }
            public string? FormulaValue { get; init; }
            public int StyleId { get; init; }

            public static XlsxCell Text(string? value, int styleId = 0)
            {
                return new XlsxCell { TextValue = value ?? "", StyleId = styleId };
            }

            public static XlsxCell Formula(string formula, int styleId = 0)
            {
                return new XlsxCell { FormulaValue = formula, StyleId = styleId };
            }
        }

        internal static class SimpleXlsxWriter
        {
            private const string MainNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            private const string RelNs = "http://schemas.openxmlformats.org/package/2006/relationships";
            private const string OfficeRelNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
            private const string XmlNs = "http://www.w3.org/XML/1998/namespace"; // ADDED correctly declared XML namespace

            public static byte[] Write(XlsxWorkbook workbook)
            {
                var sheets = BuildUniqueSheets(workbook.Sheets);

                // Sheets that actually have pictures get a drawing part; number them in sheet order
                // so xl/drawings/drawing{N}.xml lines up 1:1 with the sheets that need one.
                var drawingNumberBySheetIndex = new Dictionary<int, int>();
                var nextDrawingNumber = 1;
                for (var i = 0; i < sheets.Count; i++)
                {
                    if (sheets[i].Images.Count == 0)
                        continue;

                    drawingNumberBySheetIndex[i] = nextDrawingNumber++;
                }

                // Every embedded image becomes its own xl/media/image{N}.png part, numbered
                // sequentially across the whole workbook.
                var mediaNumberByImage = new Dictionary<XlsxImage, int>();
                var nextMediaNumber = 1;
                foreach (var sheet in sheets)
                {
                    foreach (var image in sheet.Images)
                        mediaNumberByImage[image] = nextMediaNumber++;
                }

                using var ms = new MemoryStream();
                using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
                {
                    WriteEntry(archive, "[Content_Types].xml", BuildContentTypes(sheets.Count, drawingNumberBySheetIndex.Count));
                    WriteEntry(archive, "_rels/.rels", BuildRootRels());
                    WriteEntry(archive, "xl/workbook.xml", BuildWorkbookXml(sheets));
                    WriteEntry(archive, "xl/_rels/workbook.xml.rels", BuildWorkbookRels(sheets.Count));
                    WriteEntry(archive, "xl/styles.xml", BuildStylesXml());

                    for (var i = 0; i < sheets.Count; i++)
                    {
                        var hasDrawing = drawingNumberBySheetIndex.TryGetValue(i, out var drawingNumber);
                        WriteEntry(archive, $"xl/worksheets/sheet{i + 1}.xml", BuildWorksheetXml(sheets[i], hasDrawing ? drawingNumber : null));

                        if (hasDrawing)
                        {
                            WriteEntry(
                                archive,
                                $"xl/worksheets/_rels/sheet{i + 1}.xml.rels",
                                BuildWorksheetRels(drawingNumber));
                        }
                    }

                    foreach (var (sheetIndex, drawingNumber) in drawingNumberBySheetIndex)
                    {
                        var sheet = sheets[sheetIndex];
                        WriteEntry(archive, $"xl/drawings/drawing{drawingNumber}.xml", BuildDrawingXml(sheet.Images, mediaNumberByImage));
                        WriteEntry(archive, $"xl/drawings/_rels/drawing{drawingNumber}.xml.rels", BuildDrawingRels(sheet.Images, mediaNumberByImage));
                    }

                    foreach (var (image, mediaNumber) in mediaNumberByImage)
                        WriteBinaryEntry(archive, $"xl/media/image{mediaNumber}.png", image.Data);
                }

                return ms.ToArray();
            }

            private static List<XlsxSheet> BuildUniqueSheets(IEnumerable<XlsxSheet> source)
            {
                var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var result = new List<XlsxSheet>();

                foreach (var sheet in source)
                {
                    var name = MakeUniqueSheetName(SanitizeSheetName(sheet.Name), used);
                    var copy = new XlsxSheet(name)
                    {
                        ColumnWidths = sheet.ColumnWidths,
                        FreezeTopRow = sheet.FreezeTopRow
                    };
                    copy.Rows.AddRange(sheet.Rows);
                    copy.Images.AddRange(sheet.Images);
                    result.Add(copy);
                }

                return result;
            }

            private static string MakeUniqueSheetName(string baseName, HashSet<string> used)
            {
                var name = string.IsNullOrWhiteSpace(baseName) ? "Sheet" : baseName;
                if (used.Add(name))
                    return name;

                for (var index = 2; index < 1000; index++)
                {
                    var suffix = $" ({index})";
                    var candidate = name.Length + suffix.Length > 31
                        ? name[..(31 - suffix.Length)] + suffix
                        : name + suffix;

                    if (used.Add(candidate))
                        return candidate;
                }

                return Guid.NewGuid().ToString("N")[..31];
            }

            private static string SanitizeSheetName(string value)
            {
                var clean = Regex.Replace(value ?? "", @"[\x00-\x1F\[\]\:\*\?\/\\]", " ").Trim();
                clean = Regex.Replace(clean, @"\s+", " ");
                clean = clean.Trim('\'');
                if (clean.Length == 0)
                    clean = "Sheet";
                return clean.Length <= 31 ? clean : clean[..31];
            }

            private static string BuildContentTypes(int sheetCount, int drawingCount)
            {
                var sb = new StringBuilder();
                sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
                sb.Append("<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">");
                sb.Append("<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>");
                sb.Append("<Default Extension=\"xml\" ContentType=\"application/xml\"/>");
                if (drawingCount > 0)
                    sb.Append("<Default Extension=\"png\" ContentType=\"image/png\"/>");
                sb.Append("<Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/>");
                sb.Append("<Override PartName=\"/xl/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml\"/>");
                for (var i = 1; i <= sheetCount; i++)
                    sb.Append($"<Override PartName=\"/xl/worksheets/sheet{i}.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>");
                for (var i = 1; i <= drawingCount; i++)
                    sb.Append($"<Override PartName=\"/xl/drawings/drawing{i}.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.drawing+xml\"/>");
                sb.Append("</Types>");
                return sb.ToString();
            }

            private static string BuildRootRels()
            {
                return $"<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Relationships xmlns=\"{RelNs}\"><Relationship Id=\"rId1\" Type=\"{OfficeRelNs}/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>";
            }

            private static string BuildWorkbookRels(int sheetCount)
            {
                var sb = new StringBuilder();
                sb.Append($"<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Relationships xmlns=\"{RelNs}\">");
                for (var i = 1; i <= sheetCount; i++)
                    sb.Append($"<Relationship Id=\"rId{i}\" Type=\"{OfficeRelNs}/worksheet\" Target=\"worksheets/sheet{i}.xml\"/>");
                sb.Append($"<Relationship Id=\"rId{sheetCount + 1}\" Type=\"{OfficeRelNs}/styles\" Target=\"styles.xml\"/>");
                sb.Append("</Relationships>");
                return sb.ToString();
            }

            private static string BuildWorksheetRels(int drawingNumber)
            {
                return $"<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Relationships xmlns=\"{RelNs}\"><Relationship Id=\"rId1\" Type=\"{OfficeRelNs}/drawing\" Target=\"../drawings/drawing{drawingNumber}.xml\"/></Relationships>";
            }

            private static string BuildDrawingXml(List<XlsxImage> images, Dictionary<XlsxImage, int> mediaNumberByImage)
            {
                var sb = new StringBuilder();
                sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
                sb.Append("<xdr:wsDr xmlns:xdr=\"http://schemas.openxmlformats.org/drawingml/2006/spreadsheetDrawing\" xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\">");

                for (var i = 0; i < images.Count; i++)
                {
                    var image = images[i];
                    var rId = $"rId{i + 1}";
                    var picId = i + 2; // 1 is reserved implicitly by convention; keep ids unique/nonzero

                    sb.Append("<xdr:twoCellAnchor editAs=\"oneCell\">");
                    sb.Append($"<xdr:from><xdr:col>{image.ColIndex0}</xdr:col><xdr:colOff>0</xdr:colOff><xdr:row>{image.RowIndex0}</xdr:row><xdr:rowOff>0</xdr:rowOff></xdr:from>");
                    sb.Append($"<xdr:to><xdr:col>{image.ColIndex0 + image.CellSpanCols}</xdr:col><xdr:colOff>0</xdr:colOff><xdr:row>{image.RowIndex0 + 1}</xdr:row><xdr:rowOff>0</xdr:rowOff></xdr:to>");
                    sb.Append("<xdr:pic>");
                    sb.Append("<xdr:nvPicPr>");
                    sb.Append($"<xdr:cNvPr id=\"{picId}\" name=\"Image {picId}\" descr=\"Picture\"/>");
                    sb.Append("<xdr:cNvPicPr/>");
                    sb.Append("</xdr:nvPicPr>");
                    sb.Append("<xdr:blipFill>");
                    sb.Append($"<a:blip xmlns:r=\"{OfficeRelNs}\" r:embed=\"{rId}\" cstate=\"print\"/>");
                    sb.Append("<a:stretch><a:fillRect/></a:stretch>");
                    sb.Append("</xdr:blipFill>");
                    sb.Append("<xdr:spPr>");
                    sb.Append($"<a:xfrm><a:off x=\"0\" y=\"0\"/><a:ext cx=\"{image.WidthEmu}\" cy=\"{image.HeightEmu}\"/></a:xfrm>");
                    sb.Append("<a:prstGeom prst=\"rect\"><a:avLst/></a:prstGeom>");
                    sb.Append("</xdr:spPr>");
                    sb.Append("</xdr:pic>");
                    sb.Append("<xdr:clientData/>");
                    sb.Append("</xdr:twoCellAnchor>");
                }

                sb.Append("</xdr:wsDr>");
                return sb.ToString();
            }

            private static string BuildDrawingRels(List<XlsxImage> images, Dictionary<XlsxImage, int> mediaNumberByImage)
            {
                var sb = new StringBuilder();
                sb.Append($"<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Relationships xmlns=\"{RelNs}\">");
                for (var i = 0; i < images.Count; i++)
                {
                    var mediaNumber = mediaNumberByImage[images[i]];
                    sb.Append($"<Relationship Id=\"rId{i + 1}\" Type=\"{OfficeRelNs}/image\" Target=\"../media/image{mediaNumber}.png\"/>");
                }
                sb.Append("</Relationships>");
                return sb.ToString();
            }

            private static string BuildWorkbookXml(List<XlsxSheet> sheets)
            {
                using var sw = new Utf8StringWriter(CultureInfo.InvariantCulture);
                using (var writer = XmlWriter.Create(sw, XmlSettings())) // FIXED: Explicit writer scoping and flushing
                {
                    writer.WriteStartDocument(true);
                    writer.WriteStartElement("workbook", MainNs);
                    writer.WriteAttributeString("xmlns", "r", null, OfficeRelNs);
                    writer.WriteStartElement("sheets", MainNs);

                    for (var i = 0; i < sheets.Count; i++)
                    {
                        writer.WriteStartElement("sheet", MainNs);
                        writer.WriteAttributeString("name", sheets[i].Name);
                        writer.WriteAttributeString("sheetId", (i + 1).ToString(CultureInfo.InvariantCulture));
                        writer.WriteAttributeString("r", "id", OfficeRelNs, $"rId{i + 1}");
                        writer.WriteEndElement();
                    }

                    writer.WriteEndElement();
                    writer.WriteStartElement("calcPr", MainNs);
                    writer.WriteAttributeString("calcMode", "auto");
                    writer.WriteAttributeString("fullCalcOnLoad", "1");
                    writer.WriteAttributeString("forceFullCalc", "1");
                    writer.WriteEndElement();
                    writer.WriteEndElement();
                    writer.WriteEndDocument();
                    
                    writer.Flush(); // FIXED: Flush before reading string
                }
                return sw.ToString();
            }

            private static string BuildWorksheetXml(XlsxSheet sheet, int? drawingNumber)
            {
                using var sw = new Utf8StringWriter(CultureInfo.InvariantCulture);
                using (var writer = XmlWriter.Create(sw, XmlSettings())) // FIXED: Explicit writer scoping and flushing
                {
                    var rowCount = Math.Max(sheet.Rows.Count, 1);
                    var colCount = Math.Max(sheet.Rows.Select(x => x.Cells.Count).DefaultIfEmpty(1).Max(), 1);

                    writer.WriteStartDocument(true);
                    writer.WriteStartElement("worksheet", MainNs);
                    writer.WriteAttributeString("xmlns", "r", null, OfficeRelNs);

                    writer.WriteStartElement("dimension", MainNs);
                    writer.WriteAttributeString("ref", $"A1:{ColumnName(colCount)}{rowCount}");
                    writer.WriteEndElement();

                    writer.WriteStartElement("sheetViews", MainNs);
                    writer.WriteStartElement("sheetView", MainNs);
                    writer.WriteAttributeString("workbookViewId", "0");
                    if (sheet.FreezeTopRow)
                    {
                        writer.WriteStartElement("pane", MainNs);
                        writer.WriteAttributeString("ySplit", "1");
                        writer.WriteAttributeString("topLeftCell", "A2");
                        writer.WriteAttributeString("activePane", "bottomLeft");
                        writer.WriteAttributeString("state", "frozen");
                        writer.WriteEndElement();
                    }
                    writer.WriteEndElement();
                    writer.WriteEndElement();

                    if (sheet.ColumnWidths?.Length > 0)
                    {
                        writer.WriteStartElement("cols", MainNs);
                        for (var i = 0; i < sheet.ColumnWidths.Length; i++)
                        {
                            writer.WriteStartElement("col", MainNs);
                            writer.WriteAttributeString("min", (i + 1).ToString(CultureInfo.InvariantCulture));
                            writer.WriteAttributeString("max", (i + 1).ToString(CultureInfo.InvariantCulture));
                            writer.WriteAttributeString("width", sheet.ColumnWidths[i].ToString("0.##", CultureInfo.InvariantCulture));
                            writer.WriteAttributeString("customWidth", "1");
                            writer.WriteEndElement();
                        }
                        writer.WriteEndElement();
                    }

                    writer.WriteStartElement("sheetData", MainNs);
                    for (var r = 0; r < sheet.Rows.Count; r++)
                    {
                        var row = sheet.Rows[r];
                        writer.WriteStartElement("row", MainNs);
                        writer.WriteAttributeString("r", (r + 1).ToString(CultureInfo.InvariantCulture));
                        if (row.Height.HasValue)
                        {
                            writer.WriteAttributeString("ht", row.Height.Value.ToString("0.##", CultureInfo.InvariantCulture));
                            writer.WriteAttributeString("customHeight", "1");
                        }

                        for (var c = 0; c < row.Cells.Count; c++)
                            WriteCell(writer, row.Cells[c], r + 1, c + 1);

                        writer.WriteEndElement();
                    }
                    writer.WriteEndElement();

                    if (drawingNumber.HasValue)
                    {
                        writer.WriteStartElement("drawing", MainNs);
                        writer.WriteAttributeString("r", "id", OfficeRelNs, "rId1");
                        writer.WriteEndElement();
                    }

                    writer.WriteEndElement();
                    writer.WriteEndDocument();
                    
                    writer.Flush(); // FIXED: Flush before reading string
                }
                return sw.ToString();
            }

            private static string BuildStylesXml()
            {
                // Font/fill/border palette below mirrors the reference "Walk Test Sample Report"
                // workbook (Arial throughout, navy header band, peach form-label fill, thin black
                // grid lines) while keeping this sheet's existing table layout unchanged.
                return """
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
  <fonts count="5">
    <font><sz val="11"/><color theme="1"/><name val="Calibri"/><family val="2"/></font>
    <font><b/><sz val="14"/><color rgb="FF000000"/><name val="Arial"/><family val="2"/></font>
    <font><b/><sz val="10"/><color rgb="FFFFFFFF"/><name val="Arial"/><family val="2"/></font>
    <font><sz val="10"/><color rgb="FF000000"/><name val="Arial"/><family val="2"/></font>
    <font><b/><sz val="10"/><color rgb="FF000000"/><name val="Arial"/><family val="2"/></font>
  </fonts>
  <fills count="6">
    <fill><patternFill patternType="none"/></fill>
    <fill><patternFill patternType="gray125"/></fill>
    <fill><patternFill patternType="solid"><fgColor rgb="FF1F4E78"/><bgColor indexed="64"/></patternFill></fill>
    <fill><patternFill patternType="solid"><fgColor rgb="FFFBE4D5"/><bgColor indexed="64"/></patternFill></fill>
    <fill><patternFill patternType="solid"><fgColor rgb="FF8EAADB"/><bgColor indexed="64"/></patternFill></fill>
    <fill><patternFill patternType="solid"><fgColor rgb="FFFFFF00"/><bgColor indexed="64"/></patternFill></fill>
  </fills>
  <borders count="2">
    <border><left/><right/><top/><bottom/><diagonal/></border>
    <border><left style="thin"><color rgb="FF000000"/></left><right style="thin"><color rgb="FF000000"/></right><top style="thin"><color rgb="FF000000"/></top><bottom style="thin"><color rgb="FF000000"/></bottom><diagonal/></border>
  </borders>
  <cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs>
  <cellXfs count="8">
    <xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/>
    <xf numFmtId="0" fontId="1" fillId="0" borderId="0" xfId="0" applyFont="1"/>
    <xf numFmtId="0" fontId="2" fillId="2" borderId="1" xfId="0" applyFont="1" applyFill="1" applyBorder="1" applyAlignment="1"><alignment horizontal="center" vertical="center"/></xf>
    <xf numFmtId="0" fontId="3" fillId="0" borderId="1" xfId="0" applyFont="1" applyBorder="1" applyAlignment="1"><alignment vertical="center"/></xf>
    <xf numFmtId="0" fontId="4" fillId="3" borderId="1" xfId="0" applyFont="1" applyFill="1" applyBorder="1" applyAlignment="1"><alignment vertical="center"/></xf>
    <xf numFmtId="0" fontId="2" fillId="4" borderId="1" xfId="0" applyFont="1" applyFill="1" applyBorder="1" applyAlignment="1"><alignment horizontal="center" vertical="center"/></xf>
    <xf numFmtId="0" fontId="4" fillId="5" borderId="1" xfId="0" applyFont="1" applyFill="1" applyBorder="1" applyAlignment="1"><alignment vertical="center"/></xf>
    <xf numFmtId="0" fontId="3" fillId="0" borderId="1" xfId="0" applyFont="1" applyBorder="1" applyAlignment="1"><alignment vertical="top" wrapText="1"/></xf>
  </cellXfs>
  <cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles>
</styleSheet>
""";
            }

            private static void WriteCell(XmlWriter writer, XlsxCell cell, int row, int col)
            {
                var hasText = !string.IsNullOrEmpty(cell.TextValue);
                var hasFormula = !string.IsNullOrWhiteSpace(cell.FormulaValue);

                // FIXED: Do not write malformed <is> elements for completely empty, unstyled cells
                if (!hasText && !hasFormula && cell.StyleId == 0)
                    return;

                writer.WriteStartElement("c", MainNs);
                writer.WriteAttributeString("r", $"{ColumnName(col)}{row}");
                if (cell.StyleId > 0)
                    writer.WriteAttributeString("s", cell.StyleId.ToString(CultureInfo.InvariantCulture));

                if (hasFormula)
                {
                    writer.WriteElementString("f", MainNs, cell.FormulaValue);
                }
                else if (hasText)
                {
                    writer.WriteAttributeString("t", "inlineStr");
                    writer.WriteStartElement("is", MainNs);
                    writer.WriteStartElement("t", MainNs);
                    
                    // FIXED: valid xml:space namespace resolution and attribute declaration
                    if (cell.TextValue!.StartsWith(" ") || cell.TextValue.EndsWith(" "))
                    {
                        writer.WriteAttributeString("xml", "space", XmlNs, "preserve");
                    }
                    
                    writer.WriteString(cell.TextValue);
                    writer.WriteEndElement();
                    writer.WriteEndElement();
                }

                writer.WriteEndElement();
            }

            private static string ColumnName(int index)
            {
                var dividend = index;
                var columnName = "";
                while (dividend > 0)
                {
                    var modulo = (dividend - 1) % 26;
                    columnName = Convert.ToChar(65 + modulo) + columnName;
                    dividend = (dividend - modulo) / 26;
                }
                return columnName;
            }

            private static void WriteEntry(ZipArchive archive, string path, string content)
            {
                var entry = archive.CreateEntry(path, CompressionLevel.Optimal);
                using var stream = entry.Open();
                using var writer = new StreamWriter(stream, new UTF8Encoding(false));
                writer.Write(content);
            }

            private static void WriteBinaryEntry(ZipArchive archive, string path, byte[] data)
            {
                var entry = archive.CreateEntry(path, CompressionLevel.Optimal);
                using var stream = entry.Open();
                stream.Write(data, 0, data.Length);
            }

            private static XmlWriterSettings XmlSettings()
            {
                return new XmlWriterSettings
                {
                    Encoding = new UTF8Encoding(false),
                    OmitXmlDeclaration = false,
                    Indent = false
                };
            }

            private sealed class Utf8StringWriter : StringWriter
            {
                public Utf8StringWriter(IFormatProvider formatProvider)
                    : base(formatProvider)
                {
                }

                public override Encoding Encoding => Encoding.UTF8;
            }
        }
    }
}
