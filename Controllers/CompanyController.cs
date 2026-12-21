using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SignalTracker.Helper;
using SignalTracker.Models;
using SignalTracker.Security;
using SignalTracker.Services;
using SignalTracker.DTOs;
using Microsoft.Extensions.Configuration;
using System.Data;

namespace SignalTracker.Controllers
{
    [Route("api/company")]
    [ApiController]
    [Authorize]
    public class CompanyController : ControllerBase
    {
        private readonly ApplicationDbContext _db;
        private readonly UserScopeService _userScope;
        private readonly LicenseFeatureService _licenseFeatureService;
        private readonly IConfiguration _configuration;
        private readonly ThresholdDefaultsService _thresholdDefaults;

        public CompanyController(
            ApplicationDbContext db,
            UserScopeService userScope,
            LicenseFeatureService licenseFeatureService,
            IConfiguration configuration,
            ThresholdDefaultsService thresholdDefaults)
        {
            _db = db;
            _userScope = userScope;
            _licenseFeatureService = licenseFeatureService;
            _configuration = configuration;
            _thresholdDefaults = thresholdDefaults;
        }

        [HttpGet("GetAll")]
        public async Task<IActionResult> GetAllCompanies([FromQuery] int? id = null)
        {
            try
            {
                int targetCompanyId = _userScope.GetTargetCompanyId(User, id);
                var query = _db.tbl_company.AsNoTracking().AsQueryable();

                // Exclude soft-deleted companies
               // query = query.Where(c => c.status != 0);

                if (targetCompanyId > 0)
                {
                    query = query.Where(c => c.id == targetCompanyId);
                }

                var companies = await query
                    .Select(c => new CompanyDto
                    {
                        id = c.id,
                        company_name = c.company_name,
                        contact_person = c.contact_person,
                        mobile = c.mobile,
                        email = c.email,
                        address = c.address,
                        pincode = c.pincode,
                        gst_id = c.gst_id,
                        company_code = c.company_code,
                        country_code=c.country_code,
                        isd_code=c.isd_code,
                        license_validity_in_months = c.license_validity_in_months,
                        total_granted_licenses = c.total_granted_licenses,
                        total_used_licenses = c.total_used_licenses,
                        otp_phone_number = c.otp_phone_number,
                        ask_for_otp = c.ask_for_otp,
                        blacklisted_phone_number = c.blacklisted_phone_number,
                        remarks = c.remarks,
                        created_on = c.created_on,
                        status = c.status,
                        last_login = c.last_login
                    })
                    .OrderBy(c => c.company_name)
                    .ToListAsync();

                var companyIds = companies.Select(c => c.id).ToList();
                if (companyIds.Count > 0)
                {
                    var usedLicenseCounts = await (
                        from lic in _db.tbl_company_user_license_issued.AsNoTracking()
                        join usr in _db.tbl_user.AsNoTracking()
                            on lic.tbl_user_id equals usr.id
                        where companyIds.Contains(lic.tbl_company_id)
                              && usr.isactive != 2
                              && lic.status != 2
                        group lic by lic.tbl_company_id into g
                        select new
                        {
                            CompanyId = g.Key,
                            Count = g.Count()
                        })
                        .ToDictionaryAsync(x => x.CompanyId, x => x.Count);

                    var adminLicenses = await (
                        from lic in _db.tbl_company_user_license_issued.AsNoTracking()
                        join usr in _db.tbl_user.AsNoTracking() on lic.tbl_user_id equals usr.id
                        join comp in _db.tbl_company.AsNoTracking() on lic.tbl_company_id equals comp.id
                        where companyIds.Contains(lic.tbl_company_id)
                              && usr.company_id == comp.id
                              && usr.m_user_type_id == 2
                              && usr.isactive != 2
                              && usr.email != null
                              && comp.email != null
                              && usr.email.ToLower() == comp.email.ToLower()
                        select new { lic.tbl_company_id, lic.status, lic.valid_till, lic.id })
                        .ToListAsync();

                    foreach (var company in companies)
                    {
                        company.total_used_licenses = usedLicenseCounts.TryGetValue(company.id, out var count)
                            ? count
                            : 0;
                        var adminLicense = adminLicenses
                            .Where(lic => lic.tbl_company_id == company.id)
                            .OrderByDescending(lic => lic.valid_till)
                            .ThenByDescending(lic => lic.id)
                            .FirstOrDefault();
                        company.admin_license_status = adminLicense?.status;
                        company.company_valid_till = adminLicense?.valid_till
                            ?? NominalCompanyExpiry(company.created_on, company.license_validity_in_months);
                    }
                }

                return Ok(new { Status = 1, Message = "Success", Data = companies });
            }
            catch (Exception)
            {
                return StatusCode(500, new { Status = 0, Message = "An internal server error occurred." });
            }
        }

        [HttpPut("updateCompanyStatus")]
        public async Task<IActionResult> UpdateCompanyStatus(
            [FromQuery] int companyId,
            [FromBody] UpdateCompanyStatusRequest request)
        {
            try
            {
                if (!_userScope.IsSuperAdmin(User))
                {
                    return StatusCode(403, new { Status = 0, Message = "Only Super Admin can update company status" });
                }

                if (companyId <= 0)
                {
                    return BadRequest(new { Status = 0, Message = "A valid companyId is required" });
                }

                if (request == null || (request.status != 0 && request.status != 1))
                {
                    return BadRequest(new { Status = 0, Message = "Invalid company status. Allowed values: 0 or 1" });
                }

                var company = await _db.tbl_company.FirstOrDefaultAsync(c => c.id == companyId);
                if (company == null)
                {
                    return NotFound(new { Status = 0, Message = "Company not found" });
                }

                company.status = request.status;
                await _db.SaveChangesAsync();

                return Ok(new
                {
                    Status = 1,
                    Message = "Company status updated successfully",
                    Data = new
                    {
                        company.id,
                        company.status
                    }
                });
            }
            catch (Exception)
            {
                return StatusCode(500, new { Status = 0, Message = "An internal server error occurred." });
            }
        }

      [HttpPost("SaveCompanyDetails")]
        public async Task<IActionResult> SaveCompany([FromBody] SaveCompanyRequest request)
        {
            try
            {
                // Security Check
                if (!_userScope.IsSuperAdmin(User))
                {
                    return StatusCode(403, new { Status = 0, Message = "Only Super Admin can create or update companies" });
                }

                if (request == null)
                    return BadRequest(new { Status = 0, Message = "Invalid request data" });

                if (request.license_validity_in_months <= 0)
                    return BadRequest(new { Status = 0, Message = "License validity must be greater than zero months" });
                if (request.license_validity_in_months > (DateTime.MaxValue.Year - DateTime.UtcNow.Year) * 12 + 12 - DateTime.UtcNow.Month)
                    return BadRequest(new { Status = 0, Message = "License validity exceeds the supported date range" });

                if (request.total_granted_licenses < 1)
                    return BadRequest(new { Status = 0, Message = "At least one granted license is required for the company admin" });

                if (request.license_status is not (0 or 1 or 2))
                    return BadRequest(new { Status = 0, Message = "License status is required (0 = inactive, 1 = active, 2 = revoked)" });

                // ============================================================
                //  CREATE NEW COMPANY
                // ============================================================
                if (request.id == null || request.id == 0)
                {
                    // A. Check for Duplicate Email
                    bool emailExists = await _db.tbl_company
                        .AnyAsync(x => x.email == request.email && x.status != 99);

                    if (emailExists)
                        return Conflict(new { Status = 0, Message = "Company already exists with this email" });

                    // B. Validate Password
                    if (string.IsNullOrEmpty(request.password))
                        return BadRequest(new { Status = 0, Message = "Password is required for new companies" });

                    string hashedPassword = PasswordSecurity.HashPassword(request.password);
                    string token = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
                    string companyUid = Guid.NewGuid().ToString();
                    var requestAborted = HttpContext.RequestAborted;
                    // MySQL can implicitly commit a transaction when altering a table.
                    await _thresholdDefaults.EnsureReportAcceptanceColumnAsync(requestAborted);

                    var strategy = _db.Database.CreateExecutionStrategy();
                    var (companyId, createdCompanyCode) = await strategy.ExecuteInTransactionAsync(
                        async cancellationToken =>
                        {
                            // A rolled-back attempt may have left tracked entities with generated IDs.
                            _db.ChangeTracker.Clear();

                            string companyCode;
                            do
                            {
                                companyCode = Random.Shared.Next(1000, 9999).ToString();
                            }
                            while (await _db.tbl_company.AnyAsync(x => x.company_code == companyCode, cancellationToken));

                            var company = new tbl_company
                            {
                                company_name = request.company_name,
                                contact_person = request.contact_person,
                                mobile = request.mobile,
                                email = request.email,
                                password = hashedPassword,
                                country_code = request.country_code,
                                isd_code = request.isd_code,
                                address = request.address,
                                pincode = request.pincode,
                                gst_id = request.gst_id,

                                company_code = companyCode,
                                license_validity_in_months = request.license_validity_in_months,

                                total_granted_licenses = request.total_granted_licenses,
                                total_used_licenses = request.license_status == 2 ? 0 : 1,

                                ask_for_otp = request.ask_for_otp,
                                otp_phone_number = request.otp_phone_number,
                                blacklisted_phone_number = request.blacklisted_phone_number,
                                remarks = request.remarks,

                                created_on = DateTime.UtcNow,

                                status = request.status,

                                token = token,
                                uid = companyUid
                            };

                            _db.tbl_company.Add(company);
                            await _db.SaveChangesAsync(cancellationToken);

                            var user = new tbl_user
                            {
                                name = request.contact_person,
                                mobile = request.mobile,
                                email = request.email,
                                password = hashedPassword,
                                company_id = company.id,
                                country_code = request.country_code,
                                isd_code = request.isd_code,
                                date_created = DateTime.UtcNow,
                                isactive = 1,
                                m_user_type_id = 2, // Company Admin
                                token = token,
                                uid = Guid.NewGuid().ToString()
                            };

                            _db.tbl_user.Add(user);
                            await _db.SaveChangesAsync(cancellationToken);
                            await _thresholdDefaults.EnsureUserThresholdsAsync(user.id, cancellationToken);

                            var adminLicense = new tbl_company_user_license_issued
                            {
                                tbl_company_id = company.id,
                                tbl_user_id = user.id,
                                license_code = $"LIC-{company.id}-{user.id}-{Guid.NewGuid():N}"[..24].ToUpperInvariant(),
                                valid_till = DateTime.UtcNow.AddMonths(request.license_validity_in_months),
                                created_on = DateTime.UtcNow,
                                status = request.license_status.Value
                            };
                            _db.tbl_company_user_license_issued.Add(adminLicense);
                            await _db.SaveChangesAsync(cancellationToken);
                            return (company.id, companyCode);
                        },
                        cancellationToken => _db.tbl_company.AnyAsync(x => x.uid == companyUid, cancellationToken),
                        requestAborted);

                    // ============================================================
                    //  MULTI-DATABASE SUPPORT: If TW, save to Secondary DB
                    // ============================================================
                    if (!string.IsNullOrEmpty(request.country_code) && request.country_code.ToUpper() == "TW")
                    {
                        try
                        {
                            var secondaryConnectionString = _configuration.GetConnectionString("MySqlConnection2");
                            secondaryConnectionString = MySqlConnectionStringHelper.EnsureZeroDateTimeHandling(secondaryConnectionString);
                            if (!string.IsNullOrEmpty(secondaryConnectionString))
                            {
                                var optionsBuilder = new DbContextOptionsBuilder<ApplicationDbContext>();
                                var serverVersion = new MySqlServerVersion(new Version(8, 0, 29));
                                optionsBuilder.UseMySql(secondaryConnectionString, serverVersion, mysqlOptions =>
                                {
                                    mysqlOptions.EnableRetryOnFailure(3, TimeSpan.FromSeconds(5), null);
                                });

                                using (var secondaryDb = new ApplicationDbContext(optionsBuilder.Options))
                                {
                                    // 1. Create Company in Secondary DB
                                    // Note: We create a NEW object to avoid tracking issues with the previous context
                                    var twCompany = new tbl_company
                                    {
                                        company_name = request.company_name,
                                        contact_person = request.contact_person,
                                        mobile = request.mobile,
                                        email = request.email,
                                        password = hashedPassword,
                                        country_code = request.country_code,
                                        isd_code = request.isd_code,
                                        address = request.address,
                                        pincode = request.pincode,
                                        gst_id = request.gst_id,
                                        company_code = createdCompanyCode, // Keep same code
                                        license_validity_in_months = request.license_validity_in_months,
                                        total_granted_licenses = request.total_granted_licenses,
                                        total_used_licenses = request.license_status == 2 ? 0 : 1,
                                        ask_for_otp = request.ask_for_otp,
                                        otp_phone_number = request.otp_phone_number,
                                        blacklisted_phone_number = request.blacklisted_phone_number,
                                        remarks = request.remarks,
                                        created_on = DateTime.UtcNow,
                                        status = request.status,
                                        token = token,
                                        uid = Guid.NewGuid().ToString() // New UUID for new DB entry
                                    };

                                    secondaryDb.tbl_company.Add(twCompany);
                                    await secondaryDb.SaveChangesAsync();

                                    // 2. Create User in Secondary DB
                                    var twUser = new tbl_user
                                    {
                                        name = request.contact_person,
                                        mobile = request.mobile,
                                        email = request.email,
                                        password = hashedPassword,
                                        company_id = twCompany.id, // Use the new ID from Secondary DB
                                        country_code = request.country_code,
                                        isd_code = request.isd_code,
                                        date_created = DateTime.UtcNow,
                                        isactive = 1,
                                        m_user_type_id = 2, 
                                        token = token,
                                        uid = Guid.NewGuid().ToString()
                                    };

                                    secondaryDb.tbl_user.Add(twUser);
                                    await secondaryDb.SaveChangesAsync();

                                    secondaryDb.tbl_company_user_license_issued.Add(new tbl_company_user_license_issued
                                    {
                                        tbl_company_id = twCompany.id,
                                        tbl_user_id = twUser.id,
                                        license_code = $"LIC-{twCompany.id}-{twUser.id}-{Guid.NewGuid():N}"[..24].ToUpperInvariant(),
                                        valid_till = DateTime.UtcNow.AddMonths(request.license_validity_in_months),
                                        created_on = DateTime.UtcNow,
                                        status = request.license_status.Value
                                    });
                                    await secondaryDb.SaveChangesAsync();
                                }
                            }
                        }
                        catch (Exception)
                        {
                            // Log error but don't fail the request since primary succeeded
                            Console.WriteLine("Error saving to TW database: operation failed (see server logs)");
                        }
                    }

                    return Ok(new
                    {
                        Status = 1,
                        Message = "Company and Default User created successfully",
                        CompanyId = companyId,
                        CompanyCode = createdCompanyCode
                    });
                }
                // ============================================================
                //  UPDATE EXISTING COMPANY
                // ============================================================
                // ============================================================
//  UPDATE EXISTING COMPANY (WITH LICENSE UPDATE SUPPORT)
// ============================================================
else
                {
                    return await UpdateExistingCompanyAsync(request);
                }
            }
            catch (ArgumentOutOfRangeException)
            {
                return BadRequest(new { Status = 0, Message = "The requested validity produces an unsupported license expiry date." });
            }
            catch (Exception)
            {
                return StatusCode(500, new { Status = 0, Message = "An internal server error occurred." });
            }
        }
        private async Task<IActionResult> UpdateExistingCompanyAsync(SaveCompanyRequest request)
        {
            var ct = HttpContext.RequestAborted;
            var now = DateTime.UtcNow;
            var strategy = _db.Database.CreateExecutionStrategy();
            var result = await strategy.ExecuteAsync(async () =>
            {
                _db.ChangeTracker.Clear();
                await using var tx = await _db.Database.BeginTransactionAsync(ct);
                var company = await LockCompanyAsync(_db, request.id!.Value, ct);
                if (company == null)
                    return (Error: (IActionResult?)NotFound(new { Status = 0, Message = "Company not found" }), Mirror: (CompanyLicenseMirror?)null);

                var admin = await FindDefaultAdminAsync(_db, company, ct);
                var licenses = await LoadCurrentCompanyLicensesAsync(_db, company.id, ct);
                var adminLicenses = licenses.Where(l => l.tbl_user_id == admin?.id).ToList();
                var otherIssuedCount = licenses.Count(l => l.tbl_user_id != admin?.id && l.status != 2);
                var resultingAdminCount = admin == null || request.license_status == 2 ? 0 : Math.Max(adminLicenses.Count, 1);
                if (request.total_granted_licenses < otherIssuedCount + resultingAdminCount)
                    return (Error: (IActionResult?)BadRequest(new { Status = 0, Message = "Granted license count must cover all issued, non-revoked licenses, including the default admin" }), Mirror: (CompanyLicenseMirror?)null);

                var isTaiwan = RegionAccess.Normalize(company.country_code) == "TW"
                    || RegionAccess.Normalize(request.country_code) == "TW";
                var mirrorCode = company.company_code;
                var mirrorEmail = company.email;

                company.company_name = request.company_name;
                company.contact_person = request.contact_person;
                company.mobile = request.mobile;
                company.address = request.address;
                company.pincode = request.pincode;
                company.gst_id = request.gst_id;
                company.country_code = request.country_code;
                company.isd_code = request.isd_code;
                company.ask_for_otp = request.ask_for_otp;
                company.otp_phone_number = request.otp_phone_number;
                company.blacklisted_phone_number = request.blacklisted_phone_number;
                company.remarks = request.remarks;
                company.status = request.status;

                if (!string.IsNullOrWhiteSpace(request.password))
                {
                    var hashedPassword = PasswordSecurity.HashPassword(request.password.Trim());
                    company.password = hashedPassword;
                    var adminUsers = await _db.tbl_user
                        .Where(u => u.company_id == company.id && u.m_user_type_id == 2)
                        .ToListAsync(ct);
                    foreach (var user in adminUsers)
                        user.password = hashedPassword;
                    await UpdatePrimaryLoginUsersForCompanyPasswordAsync(company, hashedPassword);
                }

                var expiry = ApplyCompanyLicenseValidity(_db, company, licenses, admin?.id,
                    request.license_validity_in_months, request.license_status!.Value, now);
                company.total_granted_licenses = request.total_granted_licenses;
                company.total_used_licenses = otherIssuedCount + resultingAdminCount;
                await _db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);

                return (Error: (IActionResult?)null, Mirror: isTaiwan
                    ? new CompanyLicenseMirror(mirrorCode, mirrorEmail, expiry) : null);
            });

            if (result.Error != null)
                return result.Error;

            if (result.Mirror != null)
            {
                try
                {
                    await SyncCompanyLicenseMirrorAsync(result.Mirror, request, now, ct);
                }
                catch (Exception)
                {
                    // The selected database committed successfully. Repeating the same
                    // request applies only the outstanding revision in the other DB.
                    return StatusCode(503, new
                    {
                        Status = 0,
                        Message = "Company licenses were saved in the selected database but synchronization failed. Retry the same update."
                    });
                }
            }

            return Ok(new { Status = 1, Message = "Company and License details updated successfully" });
        }

        private sealed record CompanyLicenseMirror(string? Code, string? Email, DateTime? AdminExpiry);

        private static async Task<tbl_company?> LockCompanyAsync(ApplicationDbContext db, int companyId, CancellationToken ct)
        {
            var rows = await db.tbl_company
                .FromSqlInterpolated($"SELECT * FROM tbl_company WHERE id = {companyId} FOR UPDATE")
                .ToListAsync(ct);
            return rows.SingleOrDefault();
        }

        private static Task<tbl_user?> FindDefaultAdminAsync(ApplicationDbContext db, tbl_company company, CancellationToken ct)
        {
            var email = company.email?.Trim().ToLowerInvariant();
            return db.tbl_user.FirstOrDefaultAsync(u =>
                u.company_id == company.id && u.m_user_type_id == 2 &&
                u.email != null && u.email.Trim().ToLower() == email && u.isactive != 2, ct);
        }

        private static Task<List<tbl_company_user_license_issued>> LoadCurrentCompanyLicensesAsync(
            ApplicationDbContext db, int companyId, CancellationToken ct)
        {
            return (from license in db.tbl_company_user_license_issued
                    join user in db.tbl_user on license.tbl_user_id equals user.id
                    where license.tbl_company_id == companyId && user.company_id == companyId && user.isactive != 2
                    select license).ToListAsync(ct);
        }

        internal static DateTime ChangeLicenseExpiry(DateTime currentExpiry, DateTime issuedOn,
            int? previousMonths, int newMonths)
        {
            return previousMonths is > 0
                ? currentExpiry.AddMonths(newMonths - previousMonths.Value)
                : issuedOn.AddMonths(newMonths);
        }

        private static DateTime? NominalCompanyExpiry(DateTime? createdOn, int? validityMonths)
        {
            if (!createdOn.HasValue || validityMonths is not > 0)
                return null;
            try { return createdOn.Value.AddMonths(validityMonths.Value); }
            catch (ArgumentOutOfRangeException) { return null; }
        }

        private static DateTime? ApplyCompanyLicenseValidity(ApplicationDbContext db, tbl_company company,
            List<tbl_company_user_license_issued> licenses, int? adminUserId,
            int validityMonths, int adminStatus, DateTime now, DateTime? mirroredAdminExpiry = null)
        {
            var previousMonths = company.license_validity_in_months;
            var validityChanged = previousMonths != validityMonths;
            var admins = licenses.Where(l => l.tbl_user_id == adminUserId).ToList();
            if (validityChanged)
            {
                foreach (var license in licenses.Where(l => l.tbl_user_id != adminUserId && l.status != 2))
                    license.valid_till = ChangeLicenseExpiry(license.valid_till, license.created_on, previousMonths, validityMonths);
            }

            company.license_validity_in_months = validityMonths;
            if (!adminUserId.HasValue)
                return null;

            if (admins.Count == 0)
            {
                var adminLicense = new tbl_company_user_license_issued
                {
                    tbl_company_id = company.id,
                    tbl_user_id = adminUserId.Value,
                    license_code = $"LIC-{company.id}-{adminUserId.Value}-{Guid.NewGuid():N}"[..24].ToUpperInvariant(),
                    valid_till = mirroredAdminExpiry ?? now.AddMonths(validityMonths),
                    created_on = now,
                    status = adminStatus
                };
                db.tbl_company_user_license_issued.Add(adminLicense);
                admins.Add(adminLicense);
            }
            else
            {
                foreach (var license in admins)
                {
                    license.status = adminStatus;
                    if (mirroredAdminExpiry.HasValue)
                        license.valid_till = mirroredAdminExpiry.Value;
                    else if (adminStatus == 1 && license.valid_till.Date < now.Date)
                        license.valid_till = now.AddMonths(validityMonths);
                    else if (validityChanged && adminStatus != 2)
                        license.valid_till = ChangeLicenseExpiry(license.valid_till, license.created_on, previousMonths, validityMonths);
                }
            }

            return admins.Max(l => l.valid_till);
        }

        private static bool IsSameDatabase(string? first, string? second)
        {
            if (string.IsNullOrWhiteSpace(first) || string.IsNullOrWhiteSpace(second))
                return false;
            var a = new MySqlConnector.MySqlConnectionStringBuilder(first);
            var b = new MySqlConnector.MySqlConnectionStringBuilder(second);
            return string.Equals(a.Server, b.Server, StringComparison.OrdinalIgnoreCase)
                && a.Port == b.Port && a.Database == b.Database;
        }

        private async Task SyncCompanyLicenseMirrorAsync(CompanyLicenseMirror mirror, SaveCompanyRequest request,
            DateTime now, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(mirror.Code) || string.IsNullOrWhiteSpace(mirror.Email))
                return;

            var primary = _configuration.GetConnectionString("MySqlConnection");
            var secondary = _configuration.GetConnectionString("MySqlConnection2");
            var source = _db.Database.GetConnectionString();
            var target = IsSameDatabase(source, secondary) ? primary : secondary;
            target = MySqlConnectionStringHelper.EnsureZeroDateTimeHandling(target);
            if (string.IsNullOrWhiteSpace(target))
                throw new InvalidOperationException("The linked company database is not configured.");
            if (IsSameDatabase(source, target))
                return;

            var options = new DbContextOptionsBuilder<ApplicationDbContext>();
            options.UseMySql(target, new MySqlServerVersion(new Version(8, 0, 29)),
                mysql => mysql.EnableRetryOnFailure(3, TimeSpan.FromSeconds(5), null));
            await using var db = new ApplicationDbContext(options.Options);
            var strategy = db.Database.CreateExecutionStrategy();
            await strategy.ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                var email = mirror.Email.Trim().ToLowerInvariant();
                var candidateId = await db.tbl_company.AsNoTracking()
                    .Where(c => c.company_code == mirror.Code && c.email != null &&
                        c.email.Trim().ToLower() == email && c.country_code == "TW")
                    .Select(c => (int?)c.id).SingleOrDefaultAsync(ct);
                if (!candidateId.HasValue)
                    return;

                var company = await LockCompanyAsync(db, candidateId.Value, ct);
                if (company == null || company.company_code != mirror.Code ||
                    !string.Equals(company.email?.Trim(), mirror.Email.Trim(), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Linked company identity changed during the update.");

                var admin = await FindDefaultAdminAsync(db, company, ct);
                var licenses = await LoadCurrentCompanyLicensesAsync(db, company.id, ct);
                var otherIssuedCount = licenses.Count(l => l.tbl_user_id != admin?.id && l.status != 2);
                var resultingAdminCount = admin == null || request.license_status == 2
                    ? 0 : Math.Max(licenses.Count(l => l.tbl_user_id == admin.id), 1);
                ApplyCompanyLicenseValidity(db, company, licenses, admin?.id,
                    request.license_validity_in_months, request.license_status!.Value, now, mirror.AdminExpiry);
                company.total_used_licenses = otherIssuedCount + resultingAdminCount;

                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
            });
        }

        // Delete Company 
        // ======================================================
// 5ï¸ DELETE COMPANY (SOFT DELETE)
// ======================================================
[HttpDelete("deleteCompany")]
public async Task<IActionResult> DeleteCompany([FromQuery] int id)
{
    try
    {
        //  Only Super Admin can delete
        if (!_userScope.IsSuperAdmin(User))
        {
            return StatusCode(403, new
            {
                Status = 0,
                Message = "Only Super Admin can delete companies"
            });
        }

        var company = await _db.tbl_company.FirstOrDefaultAsync(x => x.id == id);
        if (company == null)
        {
            return NotFound(new
            {
                Status = 0,
                Message = "Company not found"
            });
        }

        //  Hard delete path: remove company and related data
        // Note: this permanently removes rows from the database.

        // 1) Remove related issued licenses
        await _db.Database.ExecuteSqlRawAsync(
            @"DELETE FROM tbl_company_user_license_issued
              WHERE tbl_company_id = {0}",
            id);

        // 2) Remove related license grant history (optional, but keeps data clean)
        await _db.Database.ExecuteSqlRawAsync(
            @"DELETE FROM tbl_company_license_grant_history
              WHERE tbl_company_id = {0}",
            id);

        // 3) Remove sessions for users of this company (FK: tbl_session.user_id -> tbl_user.id)
        await _db.Database.ExecuteSqlRawAsync(
            @"DELETE s FROM tbl_session s
              INNER JOIN tbl_user u ON s.user_id = u.id
              WHERE u.company_id = {0}",
            id);

        // 4) Remove related users
        await _db.Database.ExecuteSqlRawAsync(
            @"DELETE FROM tbl_user
              WHERE company_id = {0}",
            id);

        // 4) Remove the company itself
        _db.tbl_company.Remove(company);
        await _db.SaveChangesAsync();

        return Ok(new
        {
            Status = 1,
            Message = "Company deleted successfully"
        });
    }
    catch (Exception)
    {
        return StatusCode(500, new
        {
            Status = 0,
            Message = "An internal server error occurred."
        });
    }
}

                                //Licensing Grant  Part 


 // ======================================================
// GET GRANT LICENSE HISTORY
// ======================================================
[HttpGet("grantLicenseHistory")]
public async Task<IActionResult> GetGrantLicenseHistory([FromQuery] int? companyId = null)
{
    try
    {
        // Resolve which company user is allowed to see
        int targetCompanyId = _userScope.GetTargetCompanyId(User, companyId);

        var query =
            from lic in _db.tbl_company_license_grant_history.AsNoTracking()
            join comp in _db.tbl_company.AsNoTracking()
                on lic.tbl_company_id equals comp.id
            select new
            {
                company_id = comp.id,
                company_name = comp.company_name,
                lic.date_time,
                lic.granted_licenses,
                lic.per_license_rate,
                lic.remarks
            };

        // If company scope is resolved, filter it
        if (targetCompanyId > 0)
            query = query.Where(x => x.company_id == targetCompanyId);

        var data = await query
            .OrderByDescending(x => x.date_time)
            .ToListAsync();

        return Ok(new
        {
            Status = 1,
            Data = data
        });
    }
    catch (Exception)
    {
        return StatusCode(500, new
        {
            Status = 0,
            Message = "An internal server error occurred."
        });
    }
}

// ======================================================
// GRANT LICENSE TO COMPANY
// ======================================================
[HttpPost("grantLicense")]
[Authorize(Policy = SecurityPolicies.SuperAdmin)]
public async Task<IActionResult> GrantLicense([FromBody] GrantLicenseRequest request)
{
    try
    {
        //  Resolve company scope (SuperAdmin vs Company Admin)
        int companyId = _userScope.GetTargetCompanyId(User, request.tbl_company_id);

        //  Fetch company WITHOUT tracking status
        var company = await _db.tbl_company
            .Where(c => c.id == companyId)
            .Select(c => new
            {
                c.id,
                c.total_granted_licenses
            })
            .FirstOrDefaultAsync();

        if (company == null)
        {
            return BadRequest(new
            {
                Status = 0,
                Message = "Invalid company"
            });
        }

        // ===============================
        // UPDATE COMPANY LICENSE COUNT
        // ===============================
        await _db.Database.ExecuteSqlRawAsync(
            @"UPDATE tbl_company 
              SET total_granted_licenses = total_granted_licenses + {0}
              WHERE id = {1}",
            request.granted_licenses,
            companyId
        );

        // ===============================
        // INSERT LICENSE HISTORY (NO STATUS)
        // ===============================
        await _db.Database.ExecuteSqlRawAsync(
            @"INSERT INTO tbl_company_license_grant_history
              (tbl_company_id, granted_licenses, per_license_rate, remarks, date_time)
              VALUES ({0}, {1}, {2}, {3}, {4})",
            companyId,
            request.granted_licenses,
            request.per_license_rate,
            request.remarks,
            DateTime.UtcNow
        );

        return Ok(new
        {
            Status = 1,
            Message = "License granted successfully"
        });
    }
    catch (Exception ex)
    {
        return StatusCode(500, new
        {
            Status = 0,
            Message = "Error granting license",
            Error = SafeException.Get(ex?.InnerException) ?? SafeException.Get(ex)
        });
    }
}

// ======================================================
// GET USED LICENSES
// ======================================================
[HttpGet("usedLicenses")]
public async Task<IActionResult> GetUsedLicenses(
    [FromQuery] string? code,
    [FromQuery] string? name,
    [FromQuery] string? email,
    [FromQuery] string? mobile,
    [FromQuery] string? company,
    [FromQuery] int? companyId,
    [FromQuery] int? status = null
)
{
    try
    {
        // Resolve scope (SuperAdmin vs CompanyAdmin)
        int targetCompanyId = _userScope.GetTargetCompanyId(User, companyId);

        var query =
            from lic in _db.tbl_company_user_license_issued.AsNoTracking()
            join usr in _db.tbl_user.AsNoTracking()
                on lic.tbl_user_id equals usr.id
            join comp in _db.tbl_company.AsNoTracking()
                on lic.tbl_company_id equals comp.id
            where usr.isactive != 2
            select new
            {
                license_id = lic.id,
                lic.license_code,
                lic.valid_till,
                lic.created_on,
                license_status = lic.status,

                user_id = usr.id,
                user_name = usr.name,
                user_email = usr.email,
                user_mobile = usr.mobile,
                user_isactive = usr.isactive,

                company_id = comp.id,
                company_name = comp.company_name,
                company_created_on = comp.created_on,
                company_license_validity_in_months = comp.license_validity_in_months
            };

        //  Filters
        if (!string.IsNullOrWhiteSpace(code))
            query = query.Where(x => x.license_code != null &&
                                     x.license_code.ToLower().Contains(code.ToLower()));

        if (!string.IsNullOrWhiteSpace(name))
            query = query.Where(x => x.user_name != null &&
                                     x.user_name.ToLower().Contains(name.ToLower()));

        if (!string.IsNullOrWhiteSpace(email))
            query = query.Where(x => x.user_email != null &&
                                     x.user_email.ToLower().Contains(email.ToLower()));

        if (!string.IsNullOrWhiteSpace(mobile))
            query = query.Where(x => x.user_mobile != null &&
                                     x.user_mobile.ToLower().Contains(mobile.ToLower()));

        if (!string.IsNullOrWhiteSpace(company))
            query = query.Where(x => x.company_name != null &&
                                     x.company_name.ToLower().Contains(company.ToLower()));

        if (status.HasValue)
        {
            if (status.Value != 0 && status.Value != 1 && status.Value != 2)
                return BadRequest(new { Status = 0, Message = "Invalid status. Allowed values: 0, 1, 2" });

            query = query.Where(x => x.license_status == status.Value);
        }

        //  Company scope enforcement
        if (targetCompanyId > 0)
            query = query.Where(x => x.company_id == targetCompanyId);

        var data = await query
            .OrderByDescending(x => x.created_on)
            .ToListAsync();

        var licenseIds = data.Select(x => x.license_id).ToList();
        var featuresByLicenseId = await _licenseFeatureService.GetFeaturesForLicenseIdsAsync(licenseIds);
        var companyIds = data.Select(x => x.company_id).Distinct().ToList();
        var adminExpiryByCompany = await (
            from lic in _db.tbl_company_user_license_issued.AsNoTracking()
            join usr in _db.tbl_user.AsNoTracking() on lic.tbl_user_id equals usr.id
            join comp in _db.tbl_company.AsNoTracking() on lic.tbl_company_id equals comp.id
            where companyIds.Contains(comp.id) && usr.company_id == comp.id &&
                usr.m_user_type_id == 2 && usr.isactive != 2 &&
                usr.email != null && comp.email != null &&
                usr.email.Trim().ToLower() == comp.email.Trim().ToLower()
            group lic by comp.id into g
            select new { CompanyId = g.Key, ValidTill = g.Max(l => l.valid_till) })
            .ToDictionaryAsync(x => x.CompanyId, x => x.ValidTill);

        var enriched = data.Select(x =>
        {
            var features = featuresByLicenseId.TryGetValue(x.license_id, out var vals)
                ? vals
                : new List<string>();
            DateTime? companyValidTill = adminExpiryByCompany.TryGetValue(x.company_id, out var validTill)
                ? validTill
                : NominalCompanyExpiry(x.company_created_on, x.company_license_validity_in_months);
            return new
            {
                x.license_id,
                x.license_code,
                x.valid_till,
                x.created_on,
                x.license_status,
                x.user_id,
                x.user_name,
                x.user_email,
                x.user_mobile,
                x.user_isactive,
                x.company_id,
                x.company_name,
                x.company_created_on,
                x.company_license_validity_in_months,
                company_valid_till = companyValidTill,
                feature_codes = string.Join(",", features),
                enabled_features = features
            };
        }).ToList();

        return Ok(new
        {
            Status = 1,
            Data = enriched
        });
    }
    catch (Exception ex)
    {
        return StatusCode(500, new
        {
            Status = 0,
            Message = "Error fetching used licenses",
            Error = SafeException.Get(ex?.InnerException) ?? SafeException.Get(ex)
        });
    }
}

// ======================================================
// ACTIVE WEB PORTAL USERS BY COMPANY
// Counts users with a non-expired login lock for the company scope.
// ======================================================
[HttpGet("portalUsage")]
public async Task<IActionResult> GetPortalUsage([FromQuery] int? companyId = null)
{
    try
    {
        var targetCompanyId = _userScope.GetTargetCompanyId(User, companyId);
        if (!_userScope.IsSuperAdmin(User) && targetCompanyId <= 0)
            return StatusCode(403, new { Status = 0, Message = "Company scope not found" });

        var rows = new List<object>();
        var totalActiveUsers = 0;

        var conn = _db.Database.GetDbConnection();
        var closeConnection = conn.State != ConnectionState.Open;
        if (closeConnection)
            await conn.OpenAsync(HttpContext.RequestAborted);

        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
SELECT
    u.company_id,
    c.company_name,
    u.id AS user_id,
    u.name AS user_name,
    u.email AS user_email,
    u.mobile AS user_mobile,
    u.m_user_type_id,
    l.lock_key,
    l.expires_at_utc,
    TIMESTAMPDIFF(SECOND, UTC_TIMESTAMP(6), l.expires_at_utc) AS expires_in_seconds
FROM tbl_login_lock l
JOIN tbl_user u
  ON u.id = CAST(SUBSTRING_INDEX(l.lock_key, ':', -1) AS UNSIGNED)
LEFT JOIN tbl_company c
  ON c.id = u.company_id
WHERE l.lock_key LIKE 'auth:login-lock:v2:%'
  AND l.expires_at_utc > UTC_TIMESTAMP(6)
  AND u.isactive = 1
  AND (@companyId = 0 OR u.company_id = @companyId)
ORDER BY c.company_name, u.name, u.email;";

            var companyParam = cmd.CreateParameter();
            companyParam.ParameterName = "@companyId";
            companyParam.Value = targetCompanyId;
            cmd.Parameters.Add(companyParam);

            await using var reader = await cmd.ExecuteReaderAsync(HttpContext.RequestAborted);
            while (await reader.ReadAsync(HttpContext.RequestAborted))
            {
                totalActiveUsers++;
                rows.Add(new
                {
                    company_id = reader["company_id"] == DBNull.Value ? null : reader["company_id"],
                    company_name = reader["company_name"] == DBNull.Value ? null : reader["company_name"],
                    user_id = reader["user_id"],
                    user_name = reader["user_name"] == DBNull.Value ? null : reader["user_name"],
                    user_email = reader["user_email"] == DBNull.Value ? null : reader["user_email"],
                    user_mobile = reader["user_mobile"] == DBNull.Value ? null : reader["user_mobile"],
                    m_user_type_id = reader["m_user_type_id"],
                    lock_key = reader["lock_key"],
                    expires_at_utc = reader["expires_at_utc"],
                    expires_in_seconds = reader["expires_in_seconds"]
                });
            }
        }
        finally
        {
            if (closeConnection)
                await conn.CloseAsync();
        }

        return Ok(new
        {
            Status = 1,
            company_id = targetCompanyId == 0 ? (int?)null : targetCompanyId,
            total_active_portal_users = totalActiveUsers,
            active_users = rows
        });
    }
    catch (Exception ex)
    {
        return StatusCode(500, new
        {
            Status = 0,
            Message = "Error fetching portal usage",
            Error = SafeException.Get(ex?.InnerException) ?? SafeException.Get(ex)
        });
    }
}

// ======================================================
// CREATE USER FOR COMPANY
// Super Admin can pass company_id. Company Admin is locked to own company.
// ======================================================
[HttpPost("createUser")]
[Authorize(Policy = SecurityPolicies.CompanyAdmin)]
public async Task<IActionResult> CreateCompanyUser([FromBody] CreateCompanyUserRequest request)
{
    try
    {
        if (request == null)
            return BadRequest(new { Status = 0, Message = "Invalid request data" });

        if (string.IsNullOrWhiteSpace(request.name))
            return BadRequest(new { Status = 0, Message = "Name is required" });

        if (string.IsNullOrWhiteSpace(request.email))
            return BadRequest(new { Status = 0, Message = "Email is required" });

        if (string.IsNullOrWhiteSpace(request.password))
            return BadRequest(new { Status = 0, Message = "Password is required" });

        var requestedRole = request.m_user_type_id ?? 1;
        if (requestedRole is < 1 or > 3 || (!_userScope.IsSuperAdmin(User) && requestedRole != 1))
            return StatusCode(403, new { Status = 0, Message = "Only Super Admin can assign administrator roles." });

        var email = request.email.Trim().ToLowerInvariant();
        var targetCompanyId = _userScope.GetTargetCompanyId(User, request.company_id);

        if (targetCompanyId <= 0)
            return BadRequest(new { Status = 0, Message = "A valid company_id is required" });

        var company = await _db.tbl_company.FirstOrDefaultAsync(c => c.id == targetCompanyId && c.status != 99);
        if (company == null)
            return NotFound(new { Status = 0, Message = "Company not found" });

        var emailExists = await _db.tbl_user
            .AsNoTracking()
            .AnyAsync(u => u.isactive != 2 && u.email != null && u.email.ToLower() == email);

        if (emailExists)
            return Conflict(new { Status = 0, Message = "User already exists with this email" });

        var issuedLicenseCount = await _db.tbl_company_user_license_issued
            .AsNoTracking()
            .CountAsync(l => l.tbl_company_id == targetCompanyId && l.status != 2);

        var grantedLicenses = company.total_granted_licenses ?? 0;
        if (grantedLicenses > 0 && issuedLicenseCount >= grantedLicenses)
            return BadRequest(new { Status = 0, Message = "No available licenses for this company" });

        var hashedPassword = PasswordSecurity.HashPassword(request.password.Trim());
        var user = new tbl_user
        {
            name = request.name.Trim(),
            mobile = request.mobile?.Trim(),
            email = email,
            password = hashedPassword,
            company_id = targetCompanyId,
            country_code = !string.IsNullOrWhiteSpace(request.country_code) ? request.country_code.Trim() : company.country_code,
            isd_code = !string.IsNullOrWhiteSpace(request.isd_code) ? request.isd_code.Trim() : company.isd_code,
            date_created = DateTime.UtcNow,
            isactive = request.isactive ?? 1,
            m_user_type_id = requestedRole,
            token = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
            uid = Guid.NewGuid().ToString()
        };

        _db.tbl_user.Add(user);
        await _db.SaveChangesAsync();
        await _thresholdDefaults.EnsureForUserAsync(user.id);

        var validityMonths = request.license_validity_in_months
            ?? company.license_validity_in_months
            ?? 12;
        if (validityMonths <= 0)
            validityMonths = 12;

        var license = new tbl_company_user_license_issued
        {
            tbl_company_id = targetCompanyId,
            tbl_user_id = user.id,
            license_code = string.IsNullOrWhiteSpace(request.license_code)
                ? $"LIC-{targetCompanyId}-{user.id}-{Guid.NewGuid():N}".Substring(0, 24).ToUpperInvariant()
                : request.license_code.Trim(),
            valid_till = request.valid_till ?? DateTime.UtcNow.AddMonths(validityMonths),
            created_on = DateTime.UtcNow,
            status = request.license_status ?? 1
        };

        _db.tbl_company_user_license_issued.Add(license);
        company.total_used_licenses = issuedLicenseCount + 1;
        await _db.SaveChangesAsync();

        var requestedFeatures = LicenseFeatureService.ExtractFeaturesFromRequest(
            features: request.features,
            featureList: request.feature_list,
            enabledFeatures: request.enabled_features,
            permissions: request.permissions,
            featureCodes: request.feature_codes,
            featuresCsv: request.features_csv);

        if (requestedFeatures != null)
            await _licenseFeatureService.UpsertLicenseFeaturesAsync(license.id, requestedFeatures);

        return Ok(new
        {
            Status = 1,
            Message = "User created successfully",
            Data = new
            {
                user_id = user.id,
                user_name = user.name,
                user_email = user.email,
                user_mobile = user.mobile,
                company_id = targetCompanyId,
                company_name = company.company_name,
                license_id = license.id,
                license.license_code,
                license.valid_till,
                license_status = license.status
            }
        });
    }
    catch (Exception ex)
    {
        return StatusCode(500, new
        {
            Status = 0,
            Message = "Error creating user",
            Error = SafeException.Get(ex?.InnerException) ?? SafeException.Get(ex)
        });
    }
}

// ======================================================
// REVOKE LICENSE
// ======================================================
// ======================================================
// REVOKE LICENSE
// ======================================================
// FIX 1: Corrected spelling from "revokeLicesnse" to "revokeLicense"
// ======================================================
// REVOKE LICENSE
// ======================================================
// Removed /{licenseId} from the route and added [FromQuery]
[HttpPost("revokeLicense")]
[Authorize(Policy = SecurityPolicies.SuperAdmin)]
public async Task<IActionResult> RevokeLicense([FromQuery] int licenseId)
{
    try
    {
        //  1. Resolve Company Context
        int targetCompanyId = _userScope.GetTargetCompanyId(User, null);

        //  2. Fetch the License
        var license = await _db.tbl_company_user_license_issued
            .Where(l => l.id == licenseId)
            .Select(l => new
            {
                l.id,
                l.status,
                l.tbl_company_id
            })
            .FirstOrDefaultAsync();

        // 3. Validate License Exists
        if (license == null)
        {
            // If it hits this, your frontend will receive the custom JSON message
            return NotFound(new
            {
                Status = 0,
                Message = "License not found"
            });
        }

        // 4. Security: Prevent revoking if already revoked (Status 2)
        if (license.status == 2)
        {
            return BadRequest(new
            {
                Status = 0,
                Message = "License is already revoked or restricted"
            });
        }

        // 999622222222222222222222222222222222222222222222222222222222222222222222222222 5. Security: Ensure Company Admin owns this license
        if (targetCompanyId > 0 && license.tbl_company_id != targetCompanyId)
        {
            return StatusCode(403, new { Status = 0, Message = "You are not authorized to revoke this license" });
        }

        // ===============================
        // 6. EXECUTE REVOCATION
        // ===============================
        await _db.Database.ExecuteSqlRawAsync(
            @"UPDATE tbl_company_user_license_issued
              SET status = 2
              WHERE id = {0}",
            licenseId
        );

        return Ok(new
        {
            Status = 1,
            Message = "License revoked successfully"
        });
    }
    catch (Exception ex)
    {
        return StatusCode(500, new
        {
            Status = 0,
            Message = "Error revoking license",
            Error = SafeException.Get(ex)
        });
    }
}

// ======================================================
// UPDATE USER (NAME/EMAIL/MOBILE/PASSWORD/STATUS)
// ======================================================
[HttpPut("updateUser")]
[Authorize(Policy = SecurityPolicies.CompanyAdmin)]
public async Task<IActionResult> UpdateUser([FromQuery] int userId, [FromBody] UpdateCompanyUserRequest request)
{
    try
    {
        if (request == null)
            return BadRequest(new { Status = 0, Message = "Invalid request data" });

        int targetCompanyId = _userScope.GetTargetCompanyId(User, null);

        var user = await _db.tbl_user.FirstOrDefaultAsync(u => u.id == userId && u.isactive != 2);
        if (user == null)
            return NotFound(new { Status = 0, Message = "User not found" });

        if (!_userScope.IsSuperAdmin(User) && user.m_user_type_id != 1)
            return StatusCode(403, new { Status = 0, Message = "Only Super Admin can manage administrator accounts." });

        if (targetCompanyId > 0 && user.company_id != targetCompanyId)
            return StatusCode(403, new { Status = 0, Message = "You are not authorized to update this user" });

        if (!string.IsNullOrWhiteSpace(request.email))
        {
            var email = request.email.Trim();
            bool emailExists = await _db.tbl_user
                .AsNoTracking()
                .AnyAsync(x => x.id != userId && x.isactive != 2 && x.email == email);

            if (emailExists)
                return Conflict(new { Status = 0, Message = "Another user already exists with this email" });

            user.email = email;
        }

        if (!string.IsNullOrWhiteSpace(request.name))
            user.name = request.name.Trim();

        if (!string.IsNullOrWhiteSpace(request.mobile))
            user.mobile = request.mobile.Trim();

        if (!string.IsNullOrWhiteSpace(request.country_code))
            user.country_code = request.country_code.Trim();

        if (!string.IsNullOrWhiteSpace(request.isd_code))
            user.isd_code = request.isd_code.Trim();

        if (request.isactive.HasValue)
        {
            var status = request.isactive.Value;
            if (status != 0 && status != 1 && status != 2)
                return BadRequest(new { Status = 0, Message = "Invalid user status. Allowed values: 0, 1, 2" });

            user.isactive = status;
        }

        if (request.m_user_type_id.HasValue)
        {
            if (!_userScope.IsSuperAdmin(User))
                return StatusCode(403, new { Status = 0, Message = "Only Super Admin can change user type" });

            user.m_user_type_id = request.m_user_type_id.Value;
        }

        if (!string.IsNullOrWhiteSpace(request.password))
            user.password = PasswordSecurity.HashPassword(request.password);

        await _db.SaveChangesAsync();

        return Ok(new
        {
            Status = 1,
            Message = "User updated successfully",
            Data = new
            {
                user.id,
                user.name,
                user.email,
                user.mobile,
                user.company_id,
                user.isactive,
                user.m_user_type_id
            }
        });
    }
    catch (Exception ex)
    {
        return StatusCode(500, new
        {
            Status = 0,
            Message = "Error updating user",
            Error = SafeException.Get(ex)
        });
    }
}

// ======================================================
// REVOKE USER (DEACTIVATE + REVOKE ALL ISSUED LICENSES)
// ======================================================
[HttpPost("revokeUser")]
[Authorize(Policy = SecurityPolicies.CompanyAdmin)]
public async Task<IActionResult> RevokeUser([FromQuery] int userId)
{
    try
    {
        int targetCompanyId = _userScope.GetTargetCompanyId(User, null);

        var user = await _db.tbl_user.FirstOrDefaultAsync(u => u.id == userId && u.isactive != 2);
        if (user == null)
            return NotFound(new { Status = 0, Message = "User not found" });

        if (!_userScope.IsSuperAdmin(User) && user.m_user_type_id != 1)
            return StatusCode(403, new { Status = 0, Message = "Only Super Admin can manage administrator accounts." });

        if (targetCompanyId > 0 && user.company_id != targetCompanyId)
            return StatusCode(403, new { Status = 0, Message = "You are not authorized to revoke this user" });

        if (user.isactive == 0)
            return Ok(new { Status = 1, Message = "User is already revoked" });

        user.isactive = 0;

        await _db.Database.ExecuteSqlRawAsync(
            @"UPDATE tbl_company_user_license_issued
              SET status = 2
              WHERE tbl_user_id = {0} AND status <> 2",
            userId
        );

        await _db.SaveChangesAsync();

        return Ok(new { Status = 1, Message = "User revoked successfully" });
    }
    catch (Exception ex)
    {
        return StatusCode(500, new
        {
            Status = 0,
            Message = "Error revoking user",
            Error = SafeException.Get(ex)
        });
    }
}

// ======================================================
// DELETE USER (SOFT DELETE + REVOKE ALL ISSUED LICENSES)
// ======================================================
[HttpDelete("deleteUser")]
[Authorize(Policy = SecurityPolicies.CompanyAdmin)]
public async Task<IActionResult> DeleteUser([FromQuery] int userId)
{
    try
    {
        int targetCompanyId = _userScope.GetTargetCompanyId(User, null);

        var user = await _db.tbl_user.FirstOrDefaultAsync(u => u.id == userId);
        if (user == null)
            return NotFound(new { Status = 0, Message = "User not found" });

        if (!_userScope.IsSuperAdmin(User) && user.m_user_type_id != 1)
            return StatusCode(403, new { Status = 0, Message = "Only Super Admin can manage administrator accounts." });

        if (targetCompanyId > 0 && user.company_id != targetCompanyId)
            return StatusCode(403, new { Status = 0, Message = "You are not authorized to delete this user" });

        if (user.isactive == 2)
            return Ok(new { Status = 1, Message = "User is already deleted" });

        user.isactive = 2;

        await _db.Database.ExecuteSqlRawAsync(
            @"UPDATE tbl_company_user_license_issued
              SET status = 2
              WHERE tbl_user_id = {0} AND status <> 2",
            userId
        );

        await _db.SaveChangesAsync();

        return Ok(new { Status = 1, Message = "User deleted successfully" });
    }
    catch (Exception ex)
    {
        return StatusCode(500, new
        {
            Status = 0,
            Message = "Error deleting user",
            Error = SafeException.Get(ex)
        });
    }
}

// ======================================================
// UPDATE ISSUED LICENSE (VALID_TILL / STATUS)
// ======================================================
[HttpPut("updateIssuedLicense")]
[Authorize(Policy = SecurityPolicies.SuperAdmin)]
public async Task<IActionResult> UpdateIssuedLicense([FromQuery] int licenseId, [FromBody] UpdateIssuedLicenseRequest request)
{
    try
    {
        if (request == null)
            return BadRequest(new { Status = 0, Message = "Invalid request data" });

        var hasFeaturePayload =
            request.features != null ||
            request.feature_list != null ||
            request.enabled_features != null ||
            request.permissions != null ||
            request.feature_codes != null ||
            request.features_csv != null;

        var requestedFeatures = LicenseFeatureService.ExtractFeaturesFromRequest(
            features: request.features,
            featureList: request.feature_list,
            enabledFeatures: request.enabled_features,
            permissions: request.permissions,
            featureCodes: request.feature_codes,
            featuresCsv: request.features_csv);
        if (hasFeaturePayload && requestedFeatures == null)
            requestedFeatures = new List<string>();

        var requestedPassword = request.password?.Trim();
        var shouldUpdatePassword = !string.IsNullOrWhiteSpace(requestedPassword);

        if (!request.valid_till.HasValue && !request.status.HasValue && !hasFeaturePayload && !shouldUpdatePassword)
            return BadRequest(new { Status = 0, Message = "Provide at least one field: valid_till, status, features, or password" });

        int targetCompanyId = _userScope.GetTargetCompanyId(User, null);

        var license = await _db.tbl_company_user_license_issued
            .FirstOrDefaultAsync(l => l.id == licenseId);

        if (license == null)
            return NotFound(new { Status = 0, Message = "License not found" });

        // Company admin can update only own company license rows
        if (targetCompanyId > 0 && license.tbl_company_id != targetCompanyId)
            return StatusCode(403, new { Status = 0, Message = "You are not authorized to update this license" });

        if (request.valid_till.HasValue)
            license.valid_till = request.valid_till.Value;

        if (request.status.HasValue)
        {
            if (request.status.Value != 0 && request.status.Value != 1 && request.status.Value != 2)
                return BadRequest(new { Status = 0, Message = "Invalid status. Allowed values: 0, 1, 2" });

            license.status = request.status.Value;
        }

        if (shouldUpdatePassword)
        {
            var user = await _db.tbl_user.FirstOrDefaultAsync(u => u.id == license.tbl_user_id);
            var hashedPassword = PasswordSecurity.HashPassword(requestedPassword!);

            var company = await _db.tbl_company.FirstOrDefaultAsync(c => c.id == license.tbl_company_id);
            if (company != null)
                company.password = hashedPassword;

            if (user != null)
                user.password = hashedPassword;

            await UpdatePrimaryLoginUsersForCompanyPasswordAsync(company, hashedPassword, license.tbl_user_id);
        }

        await _db.SaveChangesAsync();

        if (requestedFeatures != null)
            await _licenseFeatureService.UpsertLicenseFeaturesAsync(license.id, requestedFeatures);

        var enabledFeatures = await _licenseFeatureService.GetFeaturesForLicenseIdsAsync(new[] { license.id });
        var features = enabledFeatures.TryGetValue(license.id, out var list) ? list : new List<string>();

        return Ok(new
        {
            Status = 1,
            Message = "License updated successfully",
            Data = new
            {
                license.id,
                license.tbl_company_id,
                license.tbl_user_id,
                license.license_code,
                license.valid_till,
                license.status,
                license.created_on,
                feature_codes = string.Join(",", features),
                enabled_features = features
            }
        });
    }
    catch (Exception ex)
    {
        return StatusCode(500, new
        {
            Status = 0,
            Message = "Error updating issued license",
            Error = SafeException.Get(ex)
        });
    }
}

public class UpdateCompanyUserRequest
{
    public string? name { get; set; }
    public string? email { get; set; }
    public string? mobile { get; set; }
    public string? country_code { get; set; }
    public string? isd_code { get; set; }
    public string? password { get; set; }
    public int? isactive { get; set; }
    public int? m_user_type_id { get; set; }
}

public class CreateCompanyUserRequest
{
    public int? company_id { get; set; }
    public string? name { get; set; }
    public string? email { get; set; }
    public string? mobile { get; set; }
    public string? country_code { get; set; }
    public string? isd_code { get; set; }
    public string? password { get; set; }
    public int? isactive { get; set; }
    public int? m_user_type_id { get; set; }
    public int? license_validity_in_months { get; set; }
    public string? license_code { get; set; }
    public DateTime? valid_till { get; set; }
    public int? license_status { get; set; }
    public List<string>? features { get; set; }
    public List<string>? feature_list { get; set; }
    public List<string>? enabled_features { get; set; }
    public List<string>? permissions { get; set; }
    public string? feature_codes { get; set; }
    public string? features_csv { get; set; }
}

public class UpdateIssuedLicenseRequest
{
    public DateTime? valid_till { get; set; }
    public int? status { get; set; }
    public string? password { get; set; }
    public List<string>? features { get; set; }
    public List<string>? feature_list { get; set; }
    public List<string>? enabled_features { get; set; }
    public List<string>? permissions { get; set; }
    public string? feature_codes { get; set; }
    public string? features_csv { get; set; }
}

private async Task UpdatePrimaryLoginUsersForCompanyPasswordAsync(
    tbl_company? company,
    string hashedPassword,
    int? linkedUserId = null)
{
    if (company == null)
        return;

    var companyEmail = company.email?.Trim().ToLowerInvariant();
    var companyCode = company.company_code?.Trim();
    var hasCompanyCodeId = int.TryParse(companyCode, out var companyCodeAsId);

    var users = await _db.tbl_user
        .Where(u =>
            (linkedUserId.HasValue && u.id == linkedUserId.Value) ||
            u.company_id == company.id ||
            (hasCompanyCodeId && u.company_id == companyCodeAsId) ||
            (!string.IsNullOrWhiteSpace(companyEmail) && u.email != null && u.email.ToLower() == companyEmail))
        .ToListAsync();

    foreach (var loginUser in users)
        loginUser.password = hashedPassword;
}
}}


