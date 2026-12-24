using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Net.Http;
using SignalTracker.Models;
using SignalTracker.Security;

namespace SignalTracker.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    [Authorize]
    public class IndoorPlanningController : ControllerBase
    {
        private readonly ApplicationDbContext _db;
        private static readonly HttpClient _imageClient = new HttpClient();
        private static readonly HashSet<string> IndoorMapImageKpis = new(StringComparer.OrdinalIgnoreCase)
        {
            "RSRP", "RSRQ", "SINR", "DL_THPT", "UL_THPT", "EARFCN", "VOLTE_CALL", "PCI"
        };

        public IndoorPlanningController(ApplicationDbContext db)
        {
            _db = db;
        }

        private IQueryable<tbl_indoor_planning_floor> AccessiblePlans() =>
            ResourceAccess.IndoorPlans(_db.tbl_indoor_planning_floor, _db.tbl_user, User);

        [HttpGet("sessions/{sessionId:long}/kpi-images/{kpi}")]
        public async Task<IActionResult> GetSessionKpiImage(long sessionId, string kpi)
        {
            if (sessionId <= 0) return BadRequest(new { message = "A valid session ID is required." });

            var normalizedKpi = kpi?.Trim().ToUpperInvariant();
            if (string.IsNullOrWhiteSpace(normalizedKpi) || !IndoorMapImageKpis.Contains(normalizedKpi))
                return BadRequest(new { message = "Unsupported KPI image." });

            if (sessionId > int.MaxValue)
                return BadRequest(new { message = "Session ID is out of range." });

            var region = ResolveImageRegion();
            if (region == null) return BadRequest(new { message = "A supported country region is required." });

            var regionMarker = region == "TW" ? "_tw" : string.Empty;
            var url = $"https://apistracer.vinfocom.co.in/uploaded_images/{sessionId}{regionMarker}_{normalizedKpi}.png";

            try
            {
                using var response = await _imageClient.GetAsync(
                    url,
                    HttpCompletionOption.ResponseHeadersRead,
                    HttpContext.RequestAborted);

                if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                    return NotFound(new { message = "KPI image is not available for this session." });
                if (!response.IsSuccessStatusCode)
                    return StatusCode(StatusCodes.Status502BadGateway, new { message = "Could not fetch the KPI image." });

                var bytes = await response.Content.ReadAsByteArrayAsync(HttpContext.RequestAborted);
                if (bytes.Length == 0)
                    return NotFound(new { message = "KPI image is empty." });

                return File(bytes, "image/png");
            }
            catch (OperationCanceledException) when (HttpContext.RequestAborted.IsCancellationRequested)
            {
                throw;
            }
            catch (HttpRequestException)
            {
                return StatusCode(StatusCodes.Status502BadGateway, new { message = "Could not reach the KPI image service." });
            }
        }

        private string? ResolveImageRegion()
        {
            if (!ResourceAccess.IsSuperAdmin(User))
                return RegionAccess.Normalize(User.FindFirst("country_code")?.Value);

            foreach (var key in new[] { "country_code", "countryCode", "region" })
            {
                if (Request.Query.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value.ToString()))
                    return RegionAccess.Normalize(value.ToString());
            }

            var headerRegion = Request.Headers["x-country-code"].ToString();
            if (!string.IsNullOrWhiteSpace(headerRegion)) return RegionAccess.Normalize(headerRegion);
            return RegionAccess.Normalize(User.FindFirst("country_code")?.Value);
        }

        [HttpGet("projects")]
        public async Task<IActionResult> GetProjects()
        {
            var projects = await AccessiblePlans()
                .OrderByDescending(x => x.updated_at)
                .Select(x => new IndoorPlanningProjectDto
                {
                    Id = x.id,
                    Name = x.project_name,
                    FloorName = x.floor_name,
                    CreatedAt = x.created_at,
                    UpdatedAt = x.updated_at,
                })
                .ToListAsync();

            return Ok(projects);
        }

        [HttpGet("projects/{id:int}")]
        public async Task<IActionResult> GetProject(int id)
        {
            var project = await AccessiblePlans()
                .Where(x => x.id == id)
                .Select(x => new IndoorPlanningProjectDto
                {
                    Id = x.id,
                    Name = x.project_name,
                    FloorName = x.floor_name,
                    PlanJson = x.plan_json,
                    CreatedAt = x.created_at,
                    UpdatedAt = x.updated_at,
                })
                .FirstOrDefaultAsync();

            return project == null ? NotFound(new { message = "Omni Site Signal project not found." }) : Ok(project);
        }

        [HttpPost("projects")]
        public async Task<IActionResult> CreateProject([FromBody] CreateIndoorPlanningProjectRequest request)
        {
            if (ResourceAccess.UserId(User) == 0) return Forbid();
            var name = string.IsNullOrWhiteSpace(request?.Name)
                ? $"Omni Site Signal {DateTime.Now:dd MMM yyyy}"
                : request.Name.Trim();

            var now = DateTime.UtcNow;
            var project = new tbl_indoor_planning_floor
            {
                created_by_user_id = ResourceAccess.UserId(User),
                created_by_user_name = User.Identity?.Name,
                project_name = name,
                floor_name = string.IsNullOrWhiteSpace(request?.FloorName) ? "Level 1" : request.FloorName.Trim(),
                plan_json = string.IsNullOrWhiteSpace(request?.PlanJson) ? DefaultPlanJson : request.PlanJson,
                created_at = now,
                updated_at = now,
            };

            _db.tbl_indoor_planning_floor.Add(project);
            await _db.SaveChangesAsync();

            return Ok(new IndoorPlanningProjectDto
            {
                Id = project.id,
                Name = project.project_name,
                FloorName = project.floor_name,
                PlanJson = project.plan_json,
                CreatedAt = project.created_at,
                UpdatedAt = project.updated_at,
            });
        }

        [HttpPut("projects/{id:int}/floor")]
        public async Task<IActionResult> SaveFloor(int id, [FromBody] SaveIndoorPlanningFloorRequest request)
        {
            var project = await AccessiblePlans().FirstOrDefaultAsync(x => x.id == id);
            if (project == null) return NotFound(new { message = "Omni Site Signal project not found." });

            if (!string.IsNullOrWhiteSpace(request?.Name)) project.project_name = request.Name.Trim();
            if (!string.IsNullOrWhiteSpace(request?.FloorName)) project.floor_name = request.FloorName.Trim();
            project.plan_json = request?.PlanJson ?? project.plan_json;
            project.updated_at = DateTime.UtcNow;

            await _db.SaveChangesAsync();
            return Ok(new { message = "Omni Site Signal floor saved.", id = project.id });
        }

        private const string DefaultPlanJson = "{\"siteName\":\"Omni Site Signal\",\"selectedFloorId\":\"level-1\",\"rooms\":[],\"doors\":[],\"windows\":[],\"sites\":[],\"wifiPoints\":[],\"furniture\":[]}";
    }

    public class CreateIndoorPlanningProjectRequest
    {
        public string? Name { get; set; }
        public string? FloorName { get; set; }
        public string? PlanJson { get; set; }
    }

    public class SaveIndoorPlanningFloorRequest
    {
        public string? Name { get; set; }
        public string? FloorName { get; set; }
        public string? PlanJson { get; set; }
    }

    public class IndoorPlanningProjectDto
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        public string? FloorName { get; set; }
        public string? PlanJson { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }
    }
}
