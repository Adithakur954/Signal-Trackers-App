using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using MailKit.Security;
using Microsoft.EntityFrameworkCore;
using MimeKit;
using SignalTracker.Models;

namespace SignalTracker.Services;

/// <summary>Uploads Excel reports under reports/ and emails expiring S3 links.</summary>
public sealed class ExcelReportDeliveryService(
    ApplicationDbContext db,
    IConfiguration configuration)
{
    private const string ReportPrefix = "reports/";

    public async Task<string> UploadAndEmailAsync(byte[] bytes, string fileName, int companyId,
        string projectName, IReadOnlyCollection<string>? recipientEmails, CancellationToken ct)
    {
        var region = Required("AWS_REGION");
        var endpointText = Required("AWS_S3_ENDPOINT");
        if (!Uri.TryCreate(endpointText, UriKind.Absolute, out var endpoint)
            || endpoint.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("AWS_S3_ENDPOINT must be an absolute HTTPS URL.");

        var bucket = Required("AWS_S3_BUCKET");
        var accessKey = Required("AWS_ACCESS_KEY_ID");
        var secretKey = Required("AWS_SECRET_ACCESS_KEY");
        var ttlSeconds = int.TryParse(configuration["S3_DOWNLOAD_URL_TTL_SECONDS"], out var ttl)
            ? ttl
            : 86400;
        if (ttlSeconds is < 1 or > 604800)
            throw new InvalidOperationException("S3_DOWNLOAD_URL_TTL_SECONDS must be between 1 and 604800.");

        var normalizedRecipients = (recipientEmails ?? Array.Empty<string>())
            .Select(email => email.Trim())
            .Where(email => !string.IsNullOrWhiteSpace(email))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (normalizedRecipients.Count == 0)
        {
            var companyEmail = await db.tbl_company.AsNoTracking()
                .Where(x => x.id == companyId)
                .Select(x => x.email)
                .FirstOrDefaultAsync(ct);
            if (string.IsNullOrWhiteSpace(companyEmail))
                throw new InvalidOperationException("The company does not have a report email address.");
            normalizedRecipients.Add(companyEmail.Trim());
        }
        if (normalizedRecipients.Any(email => !MailboxAddress.TryParse(email, out _)))
            throw new InvalidOperationException("One or more report recipient email addresses are invalid.");

        var safeFileName = Path.GetFileName(fileName);
        var objectKey = $"{ReportPrefix}{Guid.NewGuid():N}/{safeFileName}";
        using var s3 = new AmazonS3Client(new BasicAWSCredentials(accessKey, secretKey), new AmazonS3Config
        {
            ServiceURL = endpoint.ToString().TrimEnd('/'),
            AuthenticationRegion = region,
            ForcePathStyle = true,
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED
        });
        await using (var stream = new MemoryStream(bytes, writable: false))
        {
            await s3.PutObjectAsync(new PutObjectRequest
            {
                BucketName = bucket,
                Key = objectKey,
                InputStream = stream,
                ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"
            }, ct);
        }

        var downloadUrl = s3.GetPreSignedURL(new GetPreSignedUrlRequest
        {
            BucketName = bucket,
            Key = objectKey,
            Verb = HttpVerb.GET,
            Expires = DateTime.UtcNow.AddSeconds(ttlSeconds),
            ResponseHeaderOverrides = new ResponseHeaderOverrides
            {
                ContentDisposition = $"attachment; filename=\"{safeFileName.Replace("\"", string.Empty)}\""
            }
        });

        await SendEmailAsync(normalizedRecipients, projectName, downloadUrl, ct);
        return downloadUrl;
    }

    private async Task SendEmailAsync(IReadOnlyCollection<string> recipientEmails, string projectName, string downloadUrl,
        CancellationToken ct)
    {
        var host = Required("SMTP_HOST");
        var username = Required("SMTP_USER");
        var password = Required("SMTP_PASS");
        var port = int.TryParse(configuration["SMTP_PORT"], out var configuredPort) ? configuredPort : 587;
        if (port is < 1 or > 65535)
            throw new InvalidOperationException("SMTP_PORT is invalid.");

        var securityType = (configuration["Security_type"] ?? "STARTTLS").Trim();
        var socketOptions = securityType.ToUpperInvariant() switch
        {
            "STARTTLS" => SecureSocketOptions.StartTls,
            "TLS" => SecureSocketOptions.SslOnConnect,
            _ => throw new InvalidOperationException("Security_type must be TLS or STARTTLS.")
        };

        using var smtp = new MailKit.Net.Smtp.SmtpClient { Timeout = 60000 };
        await smtp.ConnectAsync(host, port, socketOptions, ct);
        await smtp.AuthenticateAsync(username, password, ct);
        foreach (var email in recipientEmails)
        {
            using var message = new MimeMessage();
            message.From.Add(MailboxAddress.Parse(username));
            message.To.Add(MailboxAddress.Parse(email));
            message.Subject = $"Excel report ready: {projectName}";
            message.Body = new TextPart("plain")
            {
                Text = $"Your Excel report for {projectName} is ready. Download it using this link:\n\n{downloadUrl}\n\nThe download link expires in {configuration["S3_DOWNLOAD_URL_TTL_SECONDS"] ?? "86400"} seconds."
            };
            await smtp.SendAsync(message, ct);
        }
        try { await smtp.DisconnectAsync(true, ct); } catch { /* SMTP accepted the message. */ }
    }

    private string Required(string key)
    {
        var value = configuration[key];
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException($"Missing configuration value: {key}");
        return value.Trim();
    }
}
