# STracer RF deployment test results

Test date: 30 October 2026. Target: `https://s-traccceer.vinfocom.co.in`.

## Local verification

| Check | Result |
| --- | --- |
| Release build of backend and regression runner | PASS; zero build errors. Existing ImageSharp dependency vulnerability warnings remain (moderate/high). |
| `--rf-mobile-upload` | PASS: trusted signed assertions, ownership/proof binding, IN/TW scope, expiry, token issuance/renewal, denial/revocation and existing approval flow. |
| `--rf-log-integration` | PASS: HTTP enrollment/token/ZIP upload, tenant ownership, deduplication, report generation, private object handling, webhook signatures and email pipeline. |
| `--session-continuity` | PASS: persistent portal sessions, outage behavior, takeover, renewal and logout. |
| `--security-baseline` | PASS: 96 authorization cases and related resource/region/session/reset/role checks; inventory of 338 MVC route descriptors generated. |

Local tests use controlled stores, storage/HTTP substitutes and loopback SMTP. They do not prove real Ace Cloud access, production database schema readiness, live SMTP delivery or the external login server's authentication. The code-generated PDF path is exercised in the local report regression; production email inbox delivery is not.

Logs: `artifacts/rf-full-check-build.log`, `artifacts/rf-full-check-mobile.log`, `artifacts/rf-full-check-integration.log`, `artifacts/rf-full-check-session.log`, `artifacts/rf-full-check-security.log`.

## Live non-mutating checks

| Request | Observed response | Interpretation |
| --- | --- | --- |
| POST trusted enrollment, valid-format installation secret but no assertion | 401: A trusted mobile login assertion is required. | New route is deployed and rejects missing assertions. |
| POST trusted enrollment, deliberately invalid assertion | 503: Trusted mobile login integration is not enabled. | Trusted mode remains disabled; this request does not test live signature verification. |
| GET random nonexistent enrollment in IN | 404: Enrollment not found. | Expected unknown-enrollment behavior. This is not a full schema/integration check. |
| GET random nonexistent enrollment in TW | 404: Enrollment not found. | Expected unknown-enrollment behavior; no existing enrollment was inspected. |
| GET enrollment approval list without login | 503: RF log storage integration is not configured. | Configuration gate fails before authentication. Cannot claim the expected 401 was reached. |
| GET random upload status with an invalid bearer | 503: RF log storage integration is not configured. | Configuration gate fails before bearer validation. Cannot claim live bearer validation passed. |
| GET `/healthz/live` without an API key | 503: Public API key is not configured. | Health endpoint's API-key configuration is unavailable. This does not establish database/worker health. |

These probes created no enrollment, upload or report and sent no client email. No production setting was changed. The IIS deployment folder is not accessible at the standard local path on this workstation, so the server configuration was not repaired here.

## Release decision and required work

**Automatic production upload/report delivery is not accepted yet.** Local backend regressions pass, but production configuration gates prevent the full flow.

1. On the actual IIS server, check the effective production `web.config`/environment configuration and deployed folder. Restore/preserve the required storage, health API key, SMTP, reporting and other existing settings using approved configuration backups. The observations establish unavailable effective configuration, not the exact cause of its loss.
2. If storage settings need repair, use the existing `scripts/Repair-RfLogStorage.ps1` against the live backend folder. It preserves existing reporting/uploader keys and verifies temporary real S3 objects. It does not restore every missing application setting or the public health API key. Do not reset unrelated keys or overwrite the full live web.config blindly.
3. Verify both regional schemas using the server's deployed `--rf-log-db-check` command with the actual production configuration loaded. Recheck storage using `--rf-log-storage-check` and verify authorized health requests separately.
4. Keep trusted mode disabled until the external login backend establishes trusted ownership/device verification and issues installation-bound signed assertions. Configure the public key, issuer, key ID and explicit regional company allowlists, then coordinate the Android client implementation. See [trusted-login integration](rf-mobile-trusted-login.md).
5. Rerun live authorization checks after configuration repair, followed by a controlled real app login → trusted enrollment → bearer → owned ZIP → PDF → approved recipient test. Confirm inbox receipt separately from SMTP acceptance.

No deployment, database mutation or production email was performed during this test run.
