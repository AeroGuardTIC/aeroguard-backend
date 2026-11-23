# Backend implementation notes (BE-1: SQL Server, identity, authentication)

## Local development setup

Secrets never go in Git. Set them with user-secrets in `src/AeroGuard.Api`:

```
dotnet user-secrets set "ConnectionStrings:AeroGuard" "Server=(localdb)\MSSQLLocalDB;Database=AeroGuard;Trusted_Connection=True;Encrypt=False"
dotnet user-secrets set "Jwt:SigningKey" "<random, at least 32 bytes>"
dotnet user-secrets set "Bootstrap:SuperAdminEmail" "<synthetic e-mail>"
dotnet user-secrets set "Bootstrap:SuperAdminPassword" "<15+ characters>"
```

Database (development catalog `AeroGuard` only; the startup guard rejects any other server or database):

```
dotnet ef database update --project src/AeroGuard.DataAccess --startup-project src/AeroGuard.Api
dotnet run --project src/AeroGuard.Api -- --seed      # roles, MOH-DEV-01 unit, first SUPER_ADMIN
dotnet test                                            # integration tests use the same local database
```

Migrations are never applied at startup. Review the generated script (`dotnet ef migrations script`) before `database update`.

### Test isolation (ISO-1)

- Integration tests use only `(localdb)\MSSQLLocalDB` / `AeroGuard_Test` and `D:\AeroGuardTIC\media-store-test`. They never use the development `AeroGuard` catalog or media store (`tests/.../Support/TestEnvironment.cs`).
- **Before any test host exists**, the factory's static constructor does three things:
  - validates these targets;
  - sets them as process environment variables, which override appsettings and user-secrets. Inside the test process `Database:AllowedDatabases` becomes exactly `[AeroGuard_Test]`, so the app's own guard refuses the dev catalog.
  - rebuilds the configuration sources (appsettings, then user-secrets, then environment) to prove the test values win.
- The fixture constructor then applies the existing migrations to `AeroGuard_Test` only. The catalog is created if missing and is never dropped.
- During `Build()`, the effective configuration is checked again (a mismatch means no host is built), and the background workers are removed from test hosts.
- After start, the resolved database connection and media root are re-checked as defense in depth.
- Nothing is deleted or reset automatically. Any cleanup of `AeroGuard_Test` is a separate, manually approved step. Run one `dotnet test` process at a time.
- First-time seeding is serialized per test process (a semaphore in `AeroGuardApiFactory`), because parallel first-time seeding of an empty catalog raced on the Identity unique indexes.

**Fresh-catalog runs (opt-in).** Setting `AEROGUARD_TEST_DATABASE=AeroGuard_Test_FreshNN` (exactly that pattern; anything else fails the run) points the tests at a new catalog and a new media root `D:\AeroGuardTIC\media-store-test-freshNN`. The run refuses to start if the catalog already exists or the media root is not empty, so it always exercises first-time migration and seeding. Leaving the variable unset keeps `AeroGuard_Test`.

**Verification record (2026-11-13/14, local LocalDB).**

| Run | Target | Result |
|---|---|---|
| Original run 1 | `AeroGuard_Test` (new) | FAILED: 67 passed / 17 failed, from parallel first-time seeding races. Fixed by the seeding semaphore. |
| Corrected regression runs ×3 | `AeroGuard_Test` | 84/84 passed each, exit 0 |
| Fresh01, Fresh02 | `AeroGuard_Test_Fresh01`, `AeroGuard_Test_Fresh02` (new catalogs, parallel test classes) | 84/84 passed each, exit 0. Each had 4 migrations, 13/13 triggers enabled, 3 roles, and no duplicate role names, user names or unit codes. |

- No seeding race errors appeared in either fresh run: no duplicate role-name or email index violations, and no "Sequence contains no elements".
- Duplicate-key messages on `IdempotencyRecords` are expected. The idempotency tests send concurrent duplicate requests on purpose, and the API resolves the clash.
- Before/after checks on every run found no change in:
  - the dev `AeroGuard` catalog (row counts per table)
  - the `AeroGuard_Test` catalog (row counts per table)
  - the dev media store (568 files) and `media-store-test` (266 files), compared by SHA-256
- Every detection in these runs is MOCK (Fresh runs: 38 MOCK, 0 REAL). Nothing here is evidence of REAL inference.
- **Limitations:**
  - Passing runs show the race did not occur. The guarantee comes from the semaphore, not from the test count.
  - Isolation is per test process, so two concurrent `dotnet test` processes on the same catalog are not supported.
  - The fresh catalogs and media roots are kept as evidence until a manually approved cleanup.

## Decisions implemented

| Area | Implementation |
|---|---|
| Role keys | `SUPER_ADMIN`, `SPH`, `PHI` (B1 v1.2 D-01; S05 keeps technical `SPH`, UI shows "SPHI – Supervising Public Health Inspector") |
| Permanent identity | Internal GUID key + `PublicUid` `AG-000001` from one SQL Server `SEQUENCE` shared by all roles; unique index; EF throws on change; DB trigger rejects any update |
| Promotion | PHI → SPH keeps GUID and PublicUid; role swap + `RoleChangeRecords` row + security-stamp change + session revocation in one transaction; concurrent promotion → one winner, other 409 |
| Login | `POST /api/v1/auth/login {identifier,password}`; PHI by PublicUid, SUPER_ADMIN/SPH by PublicUid or confirmed e-mail; every failure (unknown, wrong password, locked, disabled, expired temporary password) is the same `401 LOGIN_INVALID`. A **valid temporary password signs in to a restricted session** (see Onboarding) |
| Passwords | ASP.NET Core Identity hasher; D56 minimum 15 / maximum 128, at least 4 different characters, case-insensitive blocklist, no composition rules (`PasswordRules`, pinned by `PasswordAndGmailRulesTests`); D55 lockout 5 failures / 15 min; auth rate limit (429 `RATE_LIMITED`) |
| Onboarding | Admin-created accounts get a one-time temporary password, returned once with `Cache-Control: no-store`, expires in 72 h. **Abi's instruction relayed by Thikal, 2026-11-17:** signing in with it opens a restricted session (`user.mustChangePassword: true`, JWT claim `pcr`); `PasswordChangeGate` (after authentication, before authorization) answers every endpoint with `403 PASSWORD_CHANGE_REQUIRED` except anonymous ones (refresh, logout) and `POST /auth/change-password {currentPassword,newPassword,email}`. `email` must be a Gmail address (`GmailRules`: `name@gmail.com`, any case) not used by another account (409); it is stored **unverified** (`EmailConfirmed = false`), so e-mail sign-in stays off until a verification channel exists (Abi via Thikal, 2026-11-17). The login/refresh profile carries the account's `email` to prefill the popup. A successful change rotates the security stamp (the restricted token dies) and returns a normal session (200, same body as login). Wrong temporary password → 400 with a specific message and a D55 failure count; new password equal to the temporary one → 400. The anonymous `POST /auth/first-login` still exists. **Conflicts with S05 draft AUTH-X11** (no session until the temporary secret is exchanged) |
| Tokens | Access JWT 15 min, HS256, claims `sub`/`sid`/`role`/`jti` (+ `pcr` on a restricted session), kept in client memory; every request re-checks session, account status and security stamp |
| Refresh | `__Secure-ag_rt` HttpOnly, Secure, SameSite=Strict, `Path=/api/v1/auth`; per-token SHA-256 ledger; rotation consumes exactly once; reuse revokes the session (strict, no grace) |
| CSRF | Double-submit: `__Secure-ag_csrf` cookie echoed in `X-CSRF-Token` for refresh and logout |
| Sessions | D48 one active session per user (filtered unique index); a new login revokes the old one (REVOKE_OLD) |
| Errors | RFC 7807 ProblemDetails with `code`; unauthenticated → 401 via the challenge handler, never 500; deny-by-default fallback policy |
| Audit | `AccountSecurityEvents` and `RoleChangeRecords` are append-only (DB triggers); no passwords, tokens or raw failed identifiers stored |

## BE-2: missions and flights

Endpoints (SPH and PHI only; SUPER_ADMIN gets 403, anonymous gets 401):

| Method | Route | Notes |
|---|---|---|
| POST | `/api/v1/missions` | PHI owner only (SPHI create default-deny, PERM-G01); optional `Idempotency-Key` header |
| GET | `/api/v1/missions?state=&search=&page=&pageSize=` | Scoped; pageSize 20/50/100; newest first |
| GET / PATCH | `/api/v1/missions/{AG-M-000001}` | PATCH needs `expectedVersion`; Draft/Active only |
| POST | `/api/v1/missions/{code}/transitions` | `{targetState, reason, expectedVersion}` |
| POST / GET | `/api/v1/missions/{code}/flights` | Create only while mission Active; optional `Idempotency-Key` |
| GET / PATCH | `/api/v1/flights/{AG-M-000001-F01}` | Notes only; flight open and mission Active |
| POST | `/api/v1/flights/{code}/transitions` | Reviewed→Completed; Completed→Reviewed (D61, parent Active, reason) |

- **Scope:** PHI sees own missions in its current unit; SPH sees its unit's missions; anything else is 404.
- **Codes:** D25 codes come from a SQL `SEQUENCE` (missions; gaps allowed) and a per-mission counter row (flights F01–F99; overflow refused).
- **Mission transitions:** Draft→Active and Active→Completed by owner or SPH. Completion needs ≥1 flight and all flights Completed. Completed→Active (D60 reopen) needs a reason. Completed→Archived is SPH only, with a reason.
- **Concurrency:** rowversion `expectedVersion` gives 409 `VERSION_CONFLICT` with `currentVersion`. The counter row serializes flight creation, flight reopen and mission completion (OPS-23).
- **Audit:** append-only `OperationalAuditEvents` in the same transaction. The read endpoint is HELD (CR-AUDIT-01).

## BE-3: media intake and frame extraction

Additional user-secret: `MediaStorage:RootPath`, an absolute directory **outside** the API content root (startup refuses otherwise).
Optional: `FrameExtraction:FfmpegPath`, the absolute path of an *approved* ffmpeg binary.

| Method | Route | Notes |
|---|---|---|
| POST | `/api/v1/flights/{code}/media` | multipart `file` part, streamed; optional `Idempotency-Key` |
| GET | `/api/v1/flights/{code}/media` | List a flight's media |
| GET | `/api/v1/media/{id}` / `/content` | Metadata / protected bytes (`no-store`, `nosniff`, range support) |
| GET | `/api/v1/media/{id}/frames`, `/api/v1/frames/{id}/content` | Extracted frames |
| POST | `/api/v1/media/{id}/extract-frames` | Re-queue a Failed/Blocked video (202) |

- **Format check:** by bytes, never by name or client type. JPEG (SOI/EOI), PNG (IHDR/IEND), MP4/MOV (ISO BMFF boxes must tile the file; ftyp, moov and mdat required). Unsupported → 415, corrupt/truncated → 422, too large → 413 (`Media:MaxImageBytes` 25,000,000; `Media:MaxVideoBytes` 2,000,000,000).
- **Storage:** streamed to a staging file with incremental SHA-256 and a hard size cap. Promoted under a server-generated key (`originals/yyyy/MM/{guid}.ext`) and never overwritten. Keys and paths are never returned. Keys are allowlisted and resolved strictly under the root.
- **Database guarantees:** originals are immutable (hash, size, key, flight, uploader) and undeletable; frames are fully immutable. The D12 `(FlightId, Sha256)` index is non-unique: identical bytes are flagged `duplicateOfMediaId`, not rejected.
- **Upload rules:** allowed only for an Active mission and a flight not yet Reviewed/Completed. Upload does **not** change the D13 flight state (OPS-G19) and does **not** start AI.
- **Frame extraction:** `IVideoFrameExtractor` is replaceable. The FFmpeg CLI implementation (select + showinfo, exact `pts_time` per frame, default 5 s interval) runs only with a configured binary. A background worker claims one video at a time (UPDLOCK/READPAST lease, stale-lease recovery); `(MediaAssetId, FrameIndex)` is unique, so retries never duplicate frames.
- **No engine → Blocked:** `FRAME_EXTRACTOR_UNAVAILABLE`, zero frames. Nothing is synthesized.
- **Test media:** generated in memory (real 1×1 PNG; structurally valid JPEG/MP4 containers). It is **not** drone footage. Pipeline tests use a clearly named synthetic extractor double.

## BE-4: AI analysis jobs and detections

Optional setting `AiInference:Mode`: `Disabled` (default), `Mock` or `FastApi`. **Mock** is accepted only in Development. **FastApi** is the REAL adapter for Kayal's service. It needs `AiInference:FastApi:BaseUrl` (absolute http/https) and `AiInference:FastApi:ApiKey` (user-secrets or environment), or startup fails. Any other value fails startup.

| Method | Route | Notes |
|---|---|---|
| POST | `/api/v1/flights/{code}/ai-jobs` | `{selectionMode: SINGLE\|SELECTED\|ALL, mediaIds?, frameIds?}`; optional `Idempotency-Key`; 202 (replay 200) |
| GET | `/api/v1/flights/{code}/ai-jobs` | Jobs of a flight, newest first |
| GET | `/api/v1/ai-jobs/{id}` | Job with frozen items and full attempt history |
| GET | `/api/v1/ai-jobs/{id}/detections` | All boxes of all attempts, with source image/frame, provenance and coordinate frame |
| POST | `/api/v1/ai-jobs/{id}/retry-failed` | New attempt for Failed/Blocked items only (D29/D31); 202 |

Routes are **proposed**; the S11 contract is not frozen. Roles are SPH and PHI with mission scope; SUPER_ADMIN gets 403 and invisible jobs get 404.

- **Manual only:** upload never starts AI.
- **Selection rules:**
  - Enqueue needs an Active mission and a Planned, Uploaded or Analyzed flight.
  - The selection is frozen at enqueue: item IDs plus SHA-256, immutable by trigger.
  - Eligible sources are this flight's still images and the frames of its Completed extractions. Anything else (another flight, a video original, a missing ID) gives the same 400.
  - Selections are capped at 600 items (`AiInference:MaxSelection`). That is a 20-minute video at the 2-second frame interval.
- **Busy policy:** a request that includes an item already queued or processing in another job is refused with 409. Creation and retry are serialized per flight with an UPDLOCK, and the idempotency receipt is checked before the busy check.
- **Queue:**
  - Durable SQL queue on `AnalysisAttempts`, claimed with UPDLOCK/READPAST.
  - Each claim increments `DeliveryCount`, which also fences the commit: a worker that lost its lease persists nothing.
  - Transient engine errors and expired leases re-deliver the **same** attempt (D59), up to `MaxDeliveries` (3), then end as `DELIVERY_RETRIES_EXHAUSTED`.
  - One background worker (`AiInference:WorkerEnabled`).
- **Processing checks, in order:**
  - The source is re-hashed; a mismatch is `SOURCE_INTEGRITY_MISMATCH` and an `AI_SOURCE_INTEGRITY_INCIDENT` audit row, with no analysis.
  - The server reads pixel dimensions from the PNG IHDR or JPEG SOF; if it can't, the result is `IMAGE_DECODE_FAILED`.
  - Every box is validated: finite values, inside the image, non-empty, confidence in [0,1], unique index. Boxes are never clamped; an invalid result is `RESPONSE_VALIDATION_FAILED`.
  - No engine configured → `Blocked` with `AI_ENGINE_UNAVAILABLE`.
- **Detections:**
  - Pixel XYXY in the stored file's grid: `STORED_PIXEL_XYXY`, origin top-left, EXIF not applied.
  - Provenance comes from the adapter actually used, never from its output.
  - Model name and version are stored only when the engine reports them.
  - Detections are append-only; terminal attempts are immutable.
- **States** (`Queued/Processing/Completed/Failed/Blocked`; job `Queued/Processing/Partial/Failed/Complete`) are internal and provisional. **No D33 result** (DETECTED / LOW_CONFIDENCE / NO_DETECTION) is computed, and AI completion does not change the D13 flight state.
- **MOCK:** deterministic boxes derived from the image hash, class `MOCK_CLASS_0`, no model name or version, provenance `MOCK`. It is not AI inference and proves only the plumbing.
- **Audit events:** `AI_JOB_CREATED`, `AI_JOB_RETRY_REQUESTED`, `AI_ATTEMPT_COMPLETED`, `AI_ATTEMPT_FAILED`, `AI_ATTEMPT_BLOCKED` and `AI_SOURCE_INTEGRITY_INCIDENT`. The processing actor is the requester.

## Video analysis (2026-11-19, local branch `feature/video-analysis`)

Abi approved the video focus; Thikal relayed this on 2026-11-19 and the exact text is not recorded here. Plan: `../../docs/proposals/video-analysis-plan-2026-11-19.md`.

| Method | Route | Notes |
|---|---|---|
| GET | `/api/v1/media/{id}/ai-jobs` | Runs that covered this image or any frame of this video, newest first. Invisible media gives 404 |
| POST | `/api/v1/media/{id}/playback-url` | `{url, expiresAtUtc}`: a same-origin stream URL valid for 60 minutes |
| GET | `/api/v1/media/{id}/stream?token=` | Anonymous; the token authorizes. Supports Range requests (206) and sends `no-store`. Any bad, expired or foreign token, or an ended session, gives 404 |

- **Analyze a video:** the UI posts `SELECTED` with all of that video's `frameIds` to the existing `POST /flights/{code}/ai-jobs`. No new job mode was added.
- **Frame interval:** `Media:FrameIntervalSeconds` default is now 2 s (was 5 s).
- **Playback token:** an ASP.NET Data Protection time-limited payload of media ID, user ID and session ID.
  - The stream re-checks that the session is active (logout ends playback at once) and that the user can see the media.
  - shortcut: the default key ring lives in the user profile. Persist keys to shared storage before running more than one API instance.
- **FastApi adapter** (`DataAccess/Integrations/FastApiInferenceAdapter.cs`): follows the PROPOSED contract in `../../docs/proposals/fastapi-inference-request-for-kayal-2026-11-19.md`.
  - Request: multipart `image` + `requestId` to `InferPath` (default `/v1/infer`), with `Authorization: Bearer <ApiKey>` (Kayal's choice, 2026-11-20). `ApiKeyHeader`/`ApiKeyScheme` can switch it to a raw key in a custom header.
  - 429/502/503/504 and network errors are transient and redelivered. Other non-2xx responses, malformed JSON, a missing `detections` array or a foreign `requestId` fail the attempt.
  - Box validation stays in the worker.
  - When Kayal confirms or changes the contract, only the wire records and mapping in that file change.
- **Still blocked:**
  - Frame extraction needs an approved ffmpeg binary (`FrameExtraction:FfmpegPath`); without it, videos stay `Blocked`.
  - Findings grouping lives in the frontend. Human review of findings needs the Section 09 endpoints.
- **Tests:** `VideoAnalysisTests` (runs per video, playback token bound to media and session, Range) and `FastApiInferenceAdapterTests` (mapping, transient vs failed, no detail leak).

## Human review V1 (S09, 2026-11-19, migration `HumanReview`)

Abi approved Section 09, relayed by Thikal on 2026-11-19; the exact text is not recorded. Thikal chose the scope: detection verdicts + disputes. Image-level verdicts, missed-object reports and PDF readiness are **not built**.

| Method | Route | Notes |
|---|---|---|
| GET | `/api/v1/ai-jobs/{id}/reviews` | Per detection of the job: every version of every reviewer (`isCurrent`, `isMine`), `myCurrentVersion`, dispute summary |
| POST | `/api/v1/detections/{id}/reviews` | `{verdict, comment?, expectedVersion}`. Appends the caller's next version. A stale `expectedVersion` gives 409 `VERSION_CONFLICT` |
| GET | `/api/v1/review-disputes?state=Open\|Resolved` | Disputes in scope (SPHI: unit; PHI: own missions), newest first, at most 200 |
| GET | `/api/v1/review-disputes/{id}` | Detail: detection, box, frame timestamp, current verdict per reviewer, append-only history, `callerReviewed` |
| POST | `/api/v1/review-disputes/{id}/resolution` | SPHI only: `{effectiveVerdict, reason (3–500), expectedVersion}` (rowversion). UNSURE is refused |

- **Verdicts** (S09 §09.4 candidates, chosen by Thikal): `CORRECT`, `FALSE_POSITIVE`, `WRONG_CLASS` (a comment naming the class is required, since no class map exists), `UNSURE`. Each is a human judgement of the AI box, never a confirmed breeding site. Detections and AI output are never edited.
- **Version chains (D36/D37):**
  - Each new version is unique on `(DetectionId, ReviewerUserId, VersionNo)`. Another reviewer's chain is never touched.
  - Writes take an UPDLOCK on the detection row, so the conflict check sees every committed verdict.
  - `DetectionReviews` and `ReviewDisputeEvents` are append-only by trigger. `ReviewDisputes` cannot be deleted, and its target and custody are immutable.
- **Conflict predicate (Thikal):** `CORRECT` against `FALSE_POSITIVE` or `WRONG_CLASS`, over each reviewer's latest verdict. UNSURE never opens a dispute.
- **Defaults for the S09 CLARIFY items (all reversible):**
  - FALSE_POSITIVE vs WRONG_CLASS is no conflict.
  - A new verdict that still conflicts after a resolution **reopens** the dispute.
  - A later agreement does not close an open dispute.
  - An SPHI who reviewed the detection cannot resolve it (403, conflict of interest); the UI reads `callerReviewed`.
  - Writes require an Active mission (D60).
  - Detections of earlier runs stay reviewable; nothing is compared across runs.
- **Audit:** `DETECTION_REVIEWED`, `REVIEW_DISPUTE_OPENED`, `REVIEW_DISPUTE_REOPENED`, `REVIEW_DISPUTE_RESOLVED`.
- **Flight state:** a review does **not** move the flight to `Reviewed` (OPS-G19 still undecided).
- **Migration:** additive only (3 tables, 8 indexes, 4 triggers); the script is `docs/migrations/20261119_HumanReview.sql`. It was applied to `AeroGuard_Manual` with Thikal's approval on 2026-11-19 and is applied automatically to `AeroGuard_Test` by ISO-1. The dev catalog `AeroGuard` was **not** migrated.
- **Tests:** `ReviewTests` (chains, 409, dispute open/COI/resolve/reopen/no auto-close, UNSURE, scope, validation, append-only trigger) and `ReviewRuleTests`.

## Dashboard (D65) scope picker, review outcomes, activity (2026-11-20, Thikal)

`GET /api/v1/dashboard?from=&to=&missionCode=|missionName=`. Filters only narrow the caller's own scope; another PHI's mission code returns an empty selection. Sending both `missionCode` and `missionName` gives 400, as does a value that is too long. The name match is case-insensitive and trimmed: Thikal's "every mission with the same name".

New response fields:
- `selectedMissions`: the missions the counts cover.
- `availableMissions`: the whole scope, for the picker.
- `reviewOutcomes`: findings, notReviewed, correct, falsePositive, wrongClass, unsure, disputed.
  - Open dispute counts as disputed. A resolved dispute counts under the SPHI's verdict.
  - Reviewers who differ without a dispute count as unsure.
- `recentActivity`: the last 15 audit events in the selection. Per-attempt AI events are excluded. Each event carries action, mission code and name, flight code, actor UID and time; free-text detail is not exposed.

**Changed semantics:** `realDetections` and `mockDetections` now count only **current** findings: per image or frame, the newest run that analysed it, as on the video page. Re-analysis no longer double-counts. `notAvailable` no longer lists human review or disputes.

Tests: `DashboardTests.Mission_and_same_name_filters_scope_every_panel_and_reanalysis_is_not_double_counted`.

## Flight states and Inspection reports V1 (2026-11-21, migration `InspectionReports`)
Approvals relayed by Thikal on 2026-11-21 (the exact text is not recorded). The choices are in workspace `STATUS.md`.
- **Flight state (OPS-G19, system-derived).**
  - `FlightProgress.RecalculateAsync` derives Planned/Uploaded/Analyzed/Reviewed from `FlightEvidence`, which holds the current run per image/frame. The derivation rules are `ReviewCoverage.DeriveFlightState` / `Effective`.
  - It runs after the triggering change commits, in its own transaction, behind `sp_getapplock` per flight, with a compare-and-set on `State`. It writes the audit `FLIGHT_STATE_DERIVED`.
  - It never touches `Completed`; completing stays a manual Owner/SPHI step.
  - Failed AI never advances the state. UNSURE without an SPHI resolution, or an open dispute, keeps the flight at Analyzed.
  - The D61 reopen re-derives the state. `AnalysisWorker` backfills flights that have evidence but are still Planned.
- **Reports** (`ReportService`, `ReportsController`):
  - `GET /api/v1/missions/{code}/reports/readiness`
  - `GET|POST /api/v1/missions/{code}/reports` with body `{ "kind": "DRAFT" | "FINAL" }`
  - `GET /api/v1/reports/{id}/pdf`
- **Visibility** is the same as the mission's. Downloads re-check access at request time.
- **Readiness** (`ReportReadiness.Evaluate`):
  - Blockers: not analysed, running, frames pending, not reviewed, UNSURE, open dispute.
  - Disclosures: failed items, failed extraction, empty flights, images/frames with no box, MOCK, and the D35 V1 gap.
  - Generation happens only while the mission is Active (RPT-G08 default).
- **Versioning.** The version number is allocated under the mission lock (`MissionFlightCounters`), with unique `(MissionId, VersionNo)` and `Code`. The table is append-only by trigger.
  - The PDF is stored at `reports/{mission}/{id}.pdf` through `IMediaStorage.ImportFileAsync` (never overwrites). The SHA-256 is stored.
  - `SourceJson` freezes the included source, detection and review heads.
- **PDF** (QuestPDF 2026.9.2, Community licence set in `AddDataAccess`). Contents follow D09: original + annotated pair (SVG boxes in the stored pixel grid), confidence, verdicts with comments, disputes, readiness, and the "potential risk" wording. A MOCK or DRAFT watermark goes on every page.
  - `shortcut:` rendered synchronously while the mission lock is held; move to a job if reports get large.
  - Missing glyphs (Sinhala/Tamil) render blank instead of failing.

## Accounts, sharing, activity, analytics, notifications (2026-11-21, migration `SharingAndNotifications`)
- **Accounts** (`AccountService`): `GET /accounts`, `POST /accounts/{uid}/status`, `POST /accounts/{uid}/reset`, `GET /account-audit`, and `POST /auth/password` (`AuthService.ChangeOwnPasswordAsync`). Rules come from S06 §06.2. SPHI disable returns 409 (D22 HELD).
- **Sharing** (`ShareService`):
  - `OperationalScope.VisibleMissions` includes current grants; `AccessAsync` returns None / Viewer / Editor / Owner / Supervisor.
  - `CanEdit` guards: mission/flight load-for-write, upload, extraction, AI create/retry, review submit.
  - `CanManage` guards: sharing and report generation. Mission/flight transitions stay in `LifecycleRules` (Owner/SPHI).
  - `SharingTests.Every_write_endpoint_refuses_a_Viewer` enumerates the endpoint data source.
- **Insights** (`MissionInsightService`): `GET /missions/{code}/analytics` (built from `FlightEvidence`) and `GET /missions/{code}/activity` (allowlist projection, 300 rows; `shortcut:` no paging).
- **Notifications:** rows are added by `Notifier.Add` in the same unit of work as the change. Read via `GET /notifications`, with mission visibility re-checked, and `POST /notifications/{id}/read`.

## Known gaps / items for review

- BE-4:
  - **No REAL inference.** Kayal's FastAPI contract, Sarvathan's checkpoint hash and class map, applied-configuration fields, the model registry (D32) and service authentication are not handed over. `IAiInferenceAdapter` is an internal contract, not the FastAPI schema.
  - D33/S52 classification, D34 thresholds, review-priority flag and OPS-G19 flight transitions are not implemented (decisions open).
  - Decisions for Abi:
    - busy-image whole-request 409 (vs skip or partial);
    - Reviewed flights refused for new jobs;
    - queued work still finishing after a mission completes (S11 race policy);
    - retry budget (3) and lease (300 s);
    - requester as the processing audit actor;
    - Editor/Viewer grants not modelled yet.
  - EXIF orientation is not applied; the upright frame for overlays is open.
  - Integrity incidents are recorded and audited; the quarantine and clearance workflow is HELD.

- BE-3:
  - **Frame extraction is BLOCKED.** No FFmpeg binary on this machine; tool choice FFmpeg vs OpenCV not approved; FFmpeg extractor code is untested against a real binary.
  - Python 3.12 with OpenCV (`cv2`) exists locally and is an unapproved alternative.
  - No real drone video/telemetry sample has been processed. `CapturedAtUtc` and GPS stay empty until trustworthy metadata parsing is approved.
  - Frame-extraction audit rows use the uploader as actor (system action on their behalf).
  - Storage is local disk; cloud/object storage and retention are D42–D44 G6 items.

- BE-2 unresolved:
  - Flight Planned→Uploaded→Analyzed→Reviewed triggers (OPS-G19) are not user transitions; BE-3+ will drive them.
  - Full completion checklist (OPS-G02).
  - Owner archive *request* workflow (D04/D62) and archive restore destination.
  - Editor/Viewer mission sharing (S07 §07.4).
  - Drone/operator/telemetry flight references (no approved contract); mission coordinates.
  - Persisted state casing (PascalCase strings; S11 to freeze).
  - Offset pagination (keyset vs offset is T10 C-6).

- **Layering:** use-case services that depend on Identity/EF (`AuthService`, `AccountService`) live in DataAccess and implement Business interfaces. Business holds contracts and pure rules only.
- **E-mail verification:** no mail delivery channel is configured, so SPH accounts sign in by PublicUid until verified Gmail delivery (S05 D19) is approved and implemented.
- **REVOKE_OLD** was chosen for D48 (Abi had not selected REVOKE_OLD vs BLOCK_NEW).
- **Error envelope:** ProblemDetails uses `traceId` (S11 `correlationId` vs `traceId` still open).
- **Database principals:** LocalDB runs as the developer's Windows account. Least-privilege runtime/migration logins and grant-based audit protection apply to a full SQL Server deployment.
- **Password blocklist** is a small embedded list; replace it with a maintained breached-password list before production.
- Account creation has no idempotency key yet.
