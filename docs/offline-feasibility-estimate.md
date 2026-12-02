# Offline Windows and Android: feasibility and delivery estimate

Assessment date: 16 November 2026.

## Decision

Yes, the requested workflow is feasible: complete a drive, import its exported ZIP/CSV, view plots, create a project, and save/reopen it without internet. The user confirmed that **both Windows and Android** are required.

For the defined core scope below, allow:

| Delivery | Planning estimate |
| --- | --- |
| Windows limited demonstrator | 10–15 working days |
| Android limited demonstrator | 15–25 working days, provisional until Android source review |
| Windows tested core release | 25–35 working days / 5–7 working weeks |
| Android tested core release | 30–45 working days / 6–9 working weeks, provisional |
| Both, one developer working sequentially | Approximately 60–85 working days / 12–17 working weeks, including integration |
| Both, dedicated Windows/backend and Android developers, with QA support | Approximately 8–11 elapsed working weeks with overlapping implementation |

Demonstrators are milestones within the release estimates, not additional time. Five working days constitute a working week. These are engineering estimates, not measured implementation times or committed delivery dates. They assume experienced developers, prompt access to source and test devices, supported existing log formats, and no major redesign of RF calculations. Hardware procurement, approvals and source-access delays are outside these durations.

**Recommended planning message:** “We can build the offline workflow for Windows and Android. Budget approximately 8–11 weeks with two dedicated developers and QA, or 12–17 weeks with one developer. Complete DAS planning/report parity and automatic cloud synchronization need separate scope.”

## Scope used for the estimate

Included:

- Installed application starts without contacting the internet after provisioning.
- Authorized local identity and project access work during disconnection; existing tenant restrictions remain meaningful.
- Import supported drive ZIP/CSV files from local storage, with validation and useful errors.
- Store measurements, sessions, projects, thresholds and necessary assets locally.
- Display supported measured KPIs as plots, filters and route/floor-plan overlays.
- Use a local floor plan or a packaged geographic map for an agreed area and zoom range.
- Create projects, associate imported sessions, edit supported metadata, save and reopen after application/device restart.
- Export a local project backup and agreed basic charts/summary output; support restoring that backup.
- Validate representative large files, duplicate imports, interrupted processing, storage failures and offline restarts.

The limited demonstrator uses a narrow set of real sample files and one local plotting surface, such as a floor plan or XY plot. It does not establish general offline map coverage, large-file robustness or release readiness.

Separate scope:

- Reproduce all six supplied indoor DAS reports, including equipment catalogues, connected cable/splitter/coupler topology, link budgets, RF predictions and editable presentation exports.
- Automatically synchronize offline-created records with cloud records, resolve conflicts or support simultaneous multi-device editing.
- Guarantee the current online Google Maps experience, global satellite coverage, live search, traffic or elevation while offline.
- Port every external Python prediction/optimization function to each device.
- Modify Android RF capture, device diagnostics or drive recording. This assessment covers post-drive local import and project workflows; offline capture itself needs Android-source verification.
- First-time account registration, password recovery, central account/license changes, email delivery and webhooks while disconnected.

## Evidence reviewed and limits

Reviewed the six Office files in `C:\Users\Vinfocom\Downloads\OneDrive_2026-11-16.zip`, backend architecture/deployment/testing documentation, RF upload/report and mobile handoffs, session-continuity documentation, Wi-Fi import/API documentation, performance notes, and the relevant implementation paths listed below. Documents were treated as evidence and reference material, not authorization to execute their deployment or configuration instructions.

Inspected backend source in `C:\Stracer_code\Signal-Trackers-App`, database models/mappings and SQL migration/index scripts. Also inspected the available React frontend in `C:\Stracer_code\StraceExeFron`. `C:\Stracer_code\StraceExeApp` contained only a `.git` directory in the available working tree; the desktop host implementation was unavailable. No Android Gradle/Kotlin/Java application source was found in these available application folders.

**Not verified:** a live database's complete deployed schema/data, fresh production availability, a running Android build, the desktop installer/host, or the external Python implementation. No live database query, migration, deployment or production configuration change was performed. No disconnected end-to-end prototype was built in this assessment. Existing test documents are historical evidence, not new test runs.

Confidence is moderate for Windows core functionality and lower for Android and exact report parity. A 3–5 working day source/sample-file discovery milestone should refine the estimate; it is included in the planning ranges.

## What the supplied reports actually require

All six files concern the Olympia, Phase-2, Cohnreznick indoor project. Spreadsheet metadata identifies creation on 13 November 2026. These are report outputs; the archive does not contain the raw drive NetworkLog CSV/ZIP, an editable RF design model, or a prediction grid sufficient to regenerate everything.

| Supplied file | Relevant contents | Implementation implication |
| --- | --- | --- |
| `Area Report.xlsx` | Building 1, seventh floor; plan/prediction area 22,137.89 sq ft | Needs scaled floor geometry and defined area/coverage calculations. A map screenshot alone is insufficient. |
| `ComplianceReport.xlsx` | GSM signal threshold −75 dBm and LTE RSRP threshold −95 dBm; 95% target; reported 100% coverage | Needs defined measurement versus prediction inputs, area-based denominator, thresholds and reproducible pass/fail calculations. Reported coverage is the sample's result, not a result verified by this assessment. |
| `Equipment List Report.xlsx` | 25 antennas plus cables, connectors, couplers and splitters, quantities and lengths | Needs equipment inventory/BOM data and catalogue properties beyond session/project storage. |
| `Horizontal Link Budget Report.xlsx` | Antenna/system rows, coupler through/tap losses, splitter and cable losses, source power, gain and EIRP | Needs connected DAS paths, frequency-dependent losses and RF validation; plotting measured drive data does not generate this design. |
| `Output Maps Report.pptx` | Two slides: GSM signal strength and LTE RSRP on the seventh floor | Needs local floor-plan rendering, calibrated placement, legends and report output. Existing images can be viewed offline; recalculating predictions needs the underlying model. |
| `Olympia, Phase-2, Cohnreznick.pptx` | 13-slide IBS survey/design presentation with site information, antenna locations, trunking, floor plans and BoQ | Needs a separate presentation template and underlying survey/design inputs, including images and topology. |

The current code has useful indoor planning and simple prediction groundwork. Searches of the inspected application source did not establish an end-to-end DAS equipment/topology/link-budget/compliance/report pipeline matching these samples. This is an evidence limit, not proof that another team or repository has no such implementation.

## Backend and database findings

| Area | Existing evidence | Offline change |
| --- | --- | --- |
| Runtime | `.NET 8` ASP.NET Core app in `SignalTracker.csproj` and `Program.cs` | Package a local Windows runtime/backend and a launcher with reliable lifecycle/health handling. Android needs its own local implementation or a suitable shared embedded layer. |
| Database | `ApplicationDbContext` uses MySQL; `DbConnectionProvider` selects IN/TW connections | Windows can reuse SQL behavior with a local MySQL instance. Android needs embedded local storage and equivalent queries/calculations. |
| Core records | `tbl_session`, `tbl_network_log`, `tbl_network_log_neighbour`, `tbl_sub_session`, `tbl_project`, `map_regions`, `tbl_upload_history`, thresholds | Define a complete local schema, required seed/configuration records, indexes, versioned upgrades and backup/restore. Do not copy an unrestricted production database to devices. |
| SQL portability | MySQL-specific SQL includes `FIND_IN_SET`, `JSON_EXTRACT`, `LAST_INSERT_ID`, and `information_schema` checks | Replacing MySQL with SQLite throughout the existing backend is a separate query-porting effort, not a connection-string switch. |
| ZIP/CSV ingestion | `ExcelUploadController`, `ProcessCSVController`, `ZipImportService`, `WifiPlotImporter` | Reuse Windows import paths against the local DB. Implement and validate equivalent supported import behavior on Android. |
| Projects | `MapViewController.CreateProjectWithPolygons` and existing upload project creation | Reuse local Windows APIs; implement durable Android project/session relations and stable local identifiers. |
| Indoor planning | `IndoorPlanningController` persists named floor plans as `plan_json` in `tbl_indoor_planning_floor` | Useful reusable model, but Android storage and any missing design/report entities must be implemented. |
| Authentication | Cookie/session flow and DB-backed login ownership; session documentation says DB outages produce 503 | Provision a controlled local identity/license workflow. A long-lived browser cookie cannot replace an accessible local identity store. Preserve local protection keys. |
| Redis | Optional/fallback paths exist; DB-backed session ownership remains necessary | Validate local fallback paths for the selected workflow. Redis fallback does not eliminate the database dependency. |
| Cloud RF flow | `RfLogS3Storage`, `RfLogIntegrationService`, report/email/notification workers | Use local storage and a local job path for offline operation. Avoid cloud gates blocking local import/reporting. |
| Reports/assets | `UnifiedMapReportController` fetches remote images, map tiles and reverse-geocoding data; `ExcelReportController` has a remote image base URL | Resolve assets locally, package fonts/templates and provide usable output without external requests. |
| Python | Secured bridge exists; frontend defaults to a remote Python service, with runtime overrides | Keep optional remote analytics outside the core offline acceptance path; package validated local analytics only when its source/dependencies are available. |

Migration files in `Database/Migrations` cover specific additions; they are not by themselves proof of a complete empty-database bootstrap. Build and verify a reproducible local schema rather than assuming these incremental scripts can install the entire application database.

`tbl_project.ref_session_id` currently stores session references as text, and other data contains identifiers in JSON/text. Any later synchronization must map these references consistently as well as ordinary integer IDs.

## Frontend and Android findings

- React has Electron detection, `build:electron`, and runtime overrides for local C# and Python API origins. These reduce some integration work but do not prove that a distributable offline desktop host exists.
- IndexedDB helpers are used for cached data. Cached reads do not establish a transactional local system capable of new imports, project creation and recoverable writes.
- `UnifiedMapView.jsx` calls the Google Maps loader and waits for it to load. A backend running on localhost alone will not make that map work without internet. The offline plotting surface must operate independently of that loader.
- `indoorZip.js` already parses a supported NetworkLog ZIP locally, with a 20 MiB network CSV guard. This is helpful for a demonstrator; it does not replace the full server importer or establish large-drive-file support.
- Indoor project listing/creation and floor saving currently call backend APIs. They need local persistence on Android and a local backend on Windows.
- The available indoor prediction helper includes approximate propagation/derived KPI calculations. Exact reproduction of the supplied GSM/LTE compliance and DAS predictions must be validated against agreed RF rules and reference data.
- Android source and packaging were unavailable. Its effort depends on existing local recording/storage, UI architecture, file-picker handling, background processing and any available map renderer. Room/SQLite-style storage is one implementation option; the final choice follows source review.

## Proposed implementation

### Windows

Package the React UI with a local ASP.NET Core backend, local MySQL and durable local file storage. Serve the UI and API from a consistent local origin, or explicitly validate the desktop host's cookie/CORS behavior. Keep files, database state and protection keys outside replaced installation files.

Retaining MySQL minimizes query changes for the first release. Package all runtime dependencies before installation; normal offline startup must not download them. Provide schema setup/upgrades, scoped local credentials, controlled database service access, backup/restore and clean shutdown/recovery.

Add an independent offline plotting path for floor-plan overlays and/or a locally packaged geographic area. Map data, styles, fonts and attribution must be included under suitable distribution terms. Geographic coverage and zoom are explicit acceptance constraints.

### Android

Reuse supported concepts and file contracts, with an Android-local data layer, durable project/session records, resumable or safely restartable import work and an offline plot/map surface. The existing server-side .NET application is not established as an embeddable Android component.

Keep the post-drive workflow on the phone: local export/file picker → validation/import → indexed local data → plots → project creation/save → local export/share. Prove successful reopening after process death and device restart, and test storage/memory pressure on agreed devices.

Define the same units, timestamp handling, missing-value behavior, thresholds and deduplication rules across both platforms, verified with common fixture files.

### Optional later synchronization

Keep stable local IDs and schema versions from the first release. Full synchronization additionally needs server-side ingestion for offline projects/sessions, ID mapping, retry-safe uploads, ownership validation, conflict policy and durable queue handling. A UUID on an RF file upload already provides useful deduplication, but does not implement these broader operations.

## Effort breakdown for the tested core release

These are working days of implementation and validation per platform. Some design and acceptance work can be shared; integrated delivery also needs cross-platform validation.

| Work package | Windows | Android |
| --- | ---: | ---: |
| Discovery, local architecture, source/device validation | 3–4 | 3–5 |
| Local database/schema, identity and provisioning | 4–6 | 5–7 |
| Import, persistence, validation and duplicate handling | 4–5 | 6–9 |
| Offline plot/map surface, filters and bundled assets | 5–7 | 6–9 |
| Project workflows and agreed local backup/export | 3–4 | 4–6 |
| Packaging, recovery, performance checks and acceptance fixes | 6–9 | 6–9 |
| **Total** | **25–35** | **30–45** |

For a two-developer delivery, begin with shared contracts and fixture files, overlap platform work, and reserve a final integration/acceptance period. The 8–11 week elapsed range assumes QA support and includes ordinary integration contingency; staffing does not make every task parallel.

For **all six supplied reports**, provisionally reserve **another 8–12 or more developer-weeks** beyond the core offline workflow, pending design-data and RF-engine discovery. This is a low-confidence scope allowance covering missing equipment/topology data, calculations and report templates, not a promise of scientific or visual parity. If a validated existing engine and editable source projects are supplied, this can shrink; building or calibrating an RF prediction engine can extend it substantially. RF subject-matter validation and sample acceptance are mandatory dependencies for that scope.

For **automatic cloud synchronization**, allow a separate provisional **3–5 developer-weeks**, assuming supported server endpoints can be extended and a simple explicit conflict policy. Multi-user collaborative editing is outside that allowance. These additions are effort ranges, not automatically additive calendar time under a multi-person team.

## Acceptance gates

1. Install/provision a clean Windows machine and clean Android installation using a complete prepared package; document any initial enrollment step.
2. Disable internet before application startup. On Android also verify airplane-mode behavior. No cloud database, S3 object, Google script, remote Python or email response may be needed for the agreed core workflow.
3. Import agreed real cellular and Wi-Fi sample archives, plus malformed and duplicate samples. Retain explicit reject/skip counts; do not silently present truncated imports as complete.
4. Check plots, timestamps, units, filters, record counts and sample KPI summaries against agreed reference outputs on both platforms.
5. Create and edit projects, assign sessions, restart the application/device and verify persistence.
6. Interrupt an import and test low storage; verify that recovery does not corrupt existing projects or double-count data.
7. Export and restore a project on a clean installation, including required images/assets. Confirm user/company boundaries and backup behavior.
8. Agree device hardware, expected compressed/uncompressed file sizes and maximum measurement counts, then measure import time, memory, storage and plotting responsiveness. No performance guarantee is made without these measurements.
9. Generate the agreed basic offline output with all resources local. Full DAS report outputs need their own calculation and layout acceptance cases.

The supplied `docs/rf-deployment-test-results.md` records configuration-related production failures observed on 30 October 2026. That is historical evidence and has not been rechecked here. Existing local regression passes in that report do not demonstrate an offline Windows or Android workflow.

## Inputs needed to firm up the estimate

- Android application source/build and target phone/tablet specifications.
- Desktop/Electron host source and current installer, if an existing distribution is to be reused.
- Representative raw drive archives, including a large case and Wi-Fi/floor-plan cases.
- Agreed geographic coverage, zoom and floor-plan coordinate/calibration requirements.
- Choice of basic measured-data output versus full six-report DAS parity.
- For full parity: editable design projects, equipment catalogue/loss data, topology, source prediction grids/engine and accepted RF calculation rules.
- Local authorization/license validity and provisioning policy, plus whether future synchronization is required.

This assessment adds documentation only. It does not implement offline mode or modify application/database behavior.
