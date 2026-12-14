# Excel report API, S3 and email setup

## App endpoint

The Stracer app calls this endpoint without a login cookie or CSRF token:

```http
POST https://<backend-host>/api/ExcelReport/GenerateForApp
Content-Type: application/json
```

Request body:

```json
{
  "companyCode": "COMPANY-CODE",
  "sessionId": 4266,
  "emailIds": ["user1@example.com", "user2@example.com"],
  "region": "IN"
}
```

`companyCode`, `sessionId`, and `emailIds` are required. `region` is optional and defaults to `IN`; use `TW` for Taiwan. The backend creates the `jobId`, so the app does not send one. `emailIds` accepts one to twenty valid email addresses. Addresses do not need to exist in `tbl_user` or belong to the company. The endpoint always enables `FilterByImageName`. Requests are limited to 12 per minute per client IP. Since this endpoint has no caller identity, anyone who knows a company's code and valid session ID may trigger a report to the email addresses supplied in the request.

The report uses sample rows, bands, and plot colors from the original remote session ZIP and its `image_plot.csv`, through the same ZIP parsing flow as `GenerateFromZip`. It does not build report samples from `tbl_network_log`. The backend checks that the session belongs to the supplied company and reads `tbl_session.tbl_upload_id` only to locate the ZIP; if that value is missing or invalid, it uses `sessionId`. ZIP URLs are built from `L3EventImport:RemoteLogZipUrlTemplate` for `IN` or `L3EventImport:TaiwanRemoteLogZipUrlTemplate` for `TW`.

The app report defaults to a combined workbook. To request separate sheets, include `"reportMode": "separate"`.

The endpoint immediately returns `202 Accepted` with a generated job ID:

```json
{
  "jobId": "generated-by-the-backend",
  "status": "queued",
  "progressUrl": "/api/ExcelReport/Progress/generated-by-the-backend",
  "progressStreamUrl": "/api/ExcelReport/ProgressStream/generated-by-the-backend"
}
```

### Report progress

| Method | Endpoint | Behavior |
| --- | --- | --- |
| `GET` | `/api/ExcelReport/Progress/{jobId}` | Polls current percent, stage, and status. |
| `GET` | `/api/ExcelReport/ProgressStream/{jobId}` | Streams updates as Server-Sent Events (SSE), up to 30 minutes. |

Both progress endpoints are no-login endpoints. The final update includes the temporary S3 `downloadUrl` after delivery succeeds. The link expires after `S3_DOWNLOAD_URL_TTL_SECONDS`. Each recipient receives the link in an individual email. Progress is held in backend process memory, so an app restart or IIS recycle clears active progress records.

The authenticated dashboard endpoint `POST /api/ExcelReport/Generate` remains available. It can accept `emailReport: true`; otherwise it returns the `.xlsx` file directly.

## S3 and SMTP settings

Excel reports use a separate S3 bucket from `RfLogIntegration:Bucket`. Objects are stored under the `reports/` prefix. Configure these values as environment variables on the backend:

```text
AWS_REGION=ap-south-noi-1
AWS_S3_ENDPOINT=https://s3-noi.aces3.ai
AWS_S3_BUCKET=YOUR_EXCEL_REPORT_BUCKET
AWS_ACCESS_KEY_ID=YOUR_EXCEL_S3_ACCESS_KEY
AWS_SECRET_ACCESS_KEY=YOUR_EXCEL_S3_SECRET_KEY
S3_DOWNLOAD_URL_TTL_SECONDS=86400
SMTP_HOST=YOUR_SMTP_HOST
SMTP_PORT=587
SMTP_USER=YOUR_SMTP_USERNAME
SMTP_PASS=YOUR_SMTP_PASSWORD
Security_type=STARTTLS
```

Do not commit populated credentials. For local development, use ASP.NET user secrets or process environment variables. The backend does not automatically load a `.env` file.

SMTP uses `SMTP_HOST`, `SMTP_PORT`, `SMTP_USER`, `SMTP_PASS`, and `Security_type`. `SMTP_USER` is both the authenticated mailbox and sender address. `Security_type` accepts `STARTTLS` (port 587) or `TLS` (implicit TLS, commonly port 465).

For a deployed IIS backend, set these variables under `<aspNetCore><environmentVariables>` in the deployed `web.config`. The checked-in `appsettings.Production.example.json` is a sample and is not loaded automatically. XML-escape special characters in values (for example, `&amp;`).

## Implementation locations

- [ExcelReportController.cs](../Controllers/ExcelReportController.cs): app endpoint, session ZIP download, ZIP report generation, progress, and email delivery.
- [ExcelReportDeliveryService.cs](../Services/ExcelReportDeliveryService.cs): reads AWS/SMTP settings, uploads to S3, creates the signed link, and sends email.
- [RemoteLogZipUrlResolver.cs](../Services/RemoteLogZipUrlResolver.cs): selects the configured India or Taiwan ZIP URL template.
