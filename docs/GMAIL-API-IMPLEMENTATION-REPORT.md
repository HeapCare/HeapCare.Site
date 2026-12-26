# HeapCare.Site — Gmail API Implementation Report

**Date:** 2026-12-26  
**Repository:** `HeapCare.Site` (ASP.NET Core .NET 8 Blazor Server)  
**Git Status:** Changes remain **local and uncommitted/unpushed** pending explicit approval (not merged or deployed).

---

## 1. Files Created and Modified

### Created
- `src/HeapCare.Site/Services/Email/EmailContracts.cs` — `GmailOptions` (with HTTPS & required-field validation), `EmailMessage`, `EmailSendResult`, `IEmailSender`.
- `src/HeapCare.Site/Services/Email/EmailMessageBuilder.cs` — RFC 2822 `multipart/alternative` MIME builder, base64url encoder, header-injection sanitizer, HTML encoder, branded admin & visitor templates.
- `src/HeapCare.Site/Services/Email/GmailApiEmailSender.cs` — Pure HTTPS Gmail API sender (`oauth2.googleapis.com/token` + `gmail.googleapis.com/gmail/v1/users/me/messages/send`), cached access token renewal, zero SMTP/MailKit.
- `src/HeapCare.Site/Services/Security/TurnstileVerifier.cs` — `TurnstileOptions`, `ITurnstileVerifier`, `CloudflareTurnstileVerifier` (HTTPS server-side check, fail-closed when enabled).
- `src/HeapCare.Site/Services/Enquiries/EnquiryModels.cs` — Form models with `DataAnnotations`, domain records, status enums.
- `src/HeapCare.Site/Services/Enquiries/PostgresEnquiryRepository.cs` — `EnquiryStorageOptions`, `IEnquiryRepository`, `PostgresEnquiryRepository` (Npgsql, `DATABASE_URL` support, idempotent schema creation, atomic enquiry+outbox insert, retry tracking).
- `src/HeapCare.Site/Services/Enquiries/EnquirySubmissionService.cs` — Validation, throttling, Turnstile verification, idempotency key, persist-before-send, outbox retry processor.
- `src/HeapCare.Site/Services/Enquiries/EnquiryOutboxBackgroundService.cs` — Hosted periodic retry worker (idle when `Gmail:Enabled=false`).
- `docs/sql/001_site_enquiries.sql` — PostgreSQL schema migration script.
- `docs/GMAIL-API-SETUP.md` — Complete Google Cloud, OAuth `gmail.send`, refresh token, 7-day Testing expiration caveat, and Render configuration guide.
- `tests/HeapCare.Site.Tests/HeapCare.Site.Tests.csproj` — xUnit test project (`net8.0`).
- `tests/HeapCare.Site.Tests/GmailApiAndEnquiryTests.cs` — 13 mocked unit tests (no real emails sent).

### Modified
- `src/HeapCare.Site/HeapCare.Site.csproj` — added `Npgsql` `8.0.6`.
- `src/HeapCare.Site/Program.cs` — DI registration, `HttpClient` timeouts, ASP.NET Core `AddRateLimiter` (`enquiry-forms`), preserved `/health` untouched.
- `src/HeapCare.Site/Pages/Demo.razor` — complete Request Demo form with consent, medical-info warning, validation, reference confirmation (never claims a meeting is booked).
- `src/HeapCare.Site/Pages/Contact.razor` — complete Contact Us form with consent, medical-info warning, validation, reference confirmation.
- `src/HeapCare.Site/appsettings.json` — safe, non-secret defaults (`Gmail:Enabled=false`).
- `src/HeapCare.Site/appsettings.Development.json` — safe, non-secret defaults.
- `.gitignore` — added `.env`, `.env.*`, `oauth*.json`, `client_secret*.json`, `*credentials*.json`, `*.token`.

---

## 2. Architecture & Email Flow

1. Visitor submits `/demo` or `/contact` (Blazor Server `EditForm`).
2. `EnquirySubmissionService` runs server-side validation, email sanitization, privacy consent check, sliding-window rate throttle, and Cloudflare Turnstile verification.
3. Computes SHA-256 idempotency key (5-minute bucket) to prevent duplicate double-click submissions.
4. Generates unique reference (`HC-DEMO-yyyyMMdd-XXXXXX` / `HC-ENQ-yyyyMMdd-XXXXXX`).
5. **Atomically persists** `site_enquiries` + 2 `site_email_outbox` rows (`AdminNotification`, `VisitorAcknowledgement`) in PostgreSQL **before** attempting email delivery.
6. Dispatches each email independently over **HTTPS** via `GmailApiEmailSender`:
   - `From`: `HeapCare <heapcare@gmail.com>`
   - Admin `To`: `heapcare@gmail.com`, `Reply-To`: visitor's validated email
   - Admin subjects: `[HeapCare] New Demo Request` / `[HeapCare] New Website Enquiry`
   - Visitor acknowledgement subject: `We received your HeapCare demo request` / `We received your HeapCare enquiry` (never claims meeting is booked/confirmed)
7. Updates each outbox row independently (`Sent` with Gmail message ID, or `Failed` with backoff retry timestamp). Failed emails **never** delete or lose enquiries.

---

## 3. Review Findings Addressed (PR #22 Follow-Up)

1. **Cloudflare Turnstile end-to-end:** Added `wwwroot/js/turnstile-interop.js`, `Shared/TurnstileWidget.razor` (`IJSRuntime` + `DotNetObjectReference` token/expired/error callbacks + `ResetAsync()` after every submission), conditional official script load in `Pages/_Host.cshtml`, and wired into both `/demo` and `/contact`.
2. **Rate limiting & trustworthy client IP:** Removed `IHttpContextAccessor` from interactive Blazor events; captured initial client IP once in `_Host.cshtml` → `App.razor` → scoped `EnquiryClientContext`; configured `ForwardedHeadersOptions` (`ForwardLimit = 1`); applied ASP.NET Core `GlobalLimiter` to `/demo` and `/contact` (leaving `/health` unthrottled); bounded `SlidingWindowSubmissionThrottle` (`maxTrackedKeys = 5000` + periodic expired-bucket sweep + `maxGlobalRequests = 60` against rotating emails).
3. **PostgreSQL outbox concurrency:** Added `EmailDeliveryStatus.Processing = 4`, `lease_until_utc`, and `claimed_by`; implemented atomic `ClaimOutboxBatchAsync` inside a transaction using **`FOR UPDATE SKIP LOCKED`** with expired-lease recovery; both immediate inline dispatch and the background retry worker claim exclusively via `ClaimOutboxBatchAsync`.
4. **Idempotency fix:** `ComputeIdempotencyKey` now hashes `kind | email | organization | subject | message | 5-min bucket` so identical double-clicks return the existing reference (`IsDuplicate: true`) while same-email, same-subject, different-message enquiries are **both accepted**.
5. **Automated CI & PostgreSQL integration tests:** Updated `.github/workflows/ci.yml` to run a `postgres:16-alpine` service container, execute `dotnet test` with `TEST_POSTGRES_CONNECTION_STRING`, and smoke-test `/privacy`. Added `tests/HeapCare.Site.Tests/PostgresOutboxIntegrationTests.cs`.
6. **Privacy notice & retention guidance:** Added `src/HeapCare.Site/Pages/Privacy.razor` (`/privacy`) documenting collected fields, consent, storage, Gmail API HTTPS processing, retention guidance (pending legal/DPO review), and `heapcare@gmail.com` contact; linked from `/demo` and `/contact`.
7. **Updated evidence:** Reflected below.

---

## 4. Final Hardening Summary (PR #22)

1. **Unique Outbox Claim Tokens (Fencing):** Added `claim_token uuid NULL` to `site_email_outbox`; `ClaimOutboxBatchAsync` assigns `gen_random_uuid()` per claimed row. `MarkOutboxSentAsync` and `MarkOutboxFailedAsync` return `bool` and require `WHERE id = @id AND claim_token = @claimToken AND status = Processing`, preventing stale workers from overwriting reclaimed messages.
2. **Atomic Retry Accounting:** `attempt_count = attempt_count + 1` happens atomically **on claim** inside `ClaimOutboxBatchAsync`. `MarkOutboxFailedAsync` never increments `attempt_count` again — zero double-counting, and repeated worker crashes are strictly capped at `MaxAttempts = 5`.
3. **Render Forwarded Headers:** `ForwardedHeadersOptions` (`XForwardedFor | XForwardedProto`, `ForwardLimit = 1`) trusts only loopback by default plus explicitly configured `ReverseProxy:KnownProxies` / `ReverseProxy:KnownNetworks` — never clears trusted proxy lists blindly.
4. **Rate-Limiting Coverage:** Interactive Blazor Server submissions over SignalR are throttled directly in `EnquirySubmissionService` via the bounded `SlidingWindowSubmissionThrottle` (`maxRequests = 5 / 10m / IP`, `maxGlobalRequests = 60 / 10m`, `maxTrackedKeys = 5000`). HTTP page requests to `/demo` and `/contact` are also limited via ASP.NET Core `GlobalLimiter` (`/health` unthrottled). *Single-instance:* in-memory bounded throttle protects Render Free. *Multi-instance:* move throttle state to Redis or a shared PostgreSQL table before scaling horizontally.
5. **Hardened Turnstile Verification:** `CloudflareTurnstileVerifier` validates `success == true`, optional `Turnstile:ExpectedHostname`, and per-form `action` (`"demo"` / `"contact"`). Expired, invalid, or replayed tokens fail closed and are never logged.

## 5. Build, Test & Container Smoke-Test Results

- **Release Build:** `dotnet build src/HeapCare.Site/HeapCare.Site.csproj -c Release --no-restore` → **`0 Warning(s), 0 Error(s)`**
- **Unit + Real PostgreSQL Integration Tests:** `dotnet test tests/HeapCare.Site.Tests/HeapCare.Site.Tests.csproj -c Release --no-restore` (with throwaway `heapcare_site_test` DB) → **`Passed! - Failed: 0, Passed: 18, Skipped: 0, Total: 18` (`301 ms`)**
- **Docker Build & Container Smoke Test:** `docker build -t heapcare-site:pr22-check .` succeeded (`sha256:416b2037a15efdc1cc6bd7a524c7e98cf02c7244c8ebef2a56d301435d74d4c1`). Verified `HEALTH_OK` (`/health`), `/` (`200`), `/demo` (`200`), `/contact` (`200`), `/privacy` (`200`), `/features` (`200`), `/about` (`200`).
- **Covered scenarios:** stale claim completion/failure rejection, expired lease recovery with new unique `claim_token`, repeated worker crashes hitting `MaxAttempts = 5` without double-counting, concurrent `FOR UPDATE SKIP LOCKED` dispatch, full Demo submission, same-email/same-subject/different-message acceptance, duplicate-submission idempotency, bounded rotating-email throttle, Turnstile `success`/`hostname`/`action` verification, OAuth token refresh & `401` handling, HTML & header injection neutralization.

---

## 4. Security Review

- **Zero SMTP / MailKit** in the email path — HTTPS only.
- **Zero hardcoded credentials** — `Gmail:Enabled=false` by default in `appsettings.json`.
- **No unauthenticated send-arbitrary-email HTTP endpoint** exposed.
- **Header & HTML injection protection** (`SanitizeHeaderValue`, `SanitizeEmailAddress`, `WebUtility.HtmlEncode`).
- **Safe logging:** logs reference IDs and HTTP status codes only — never client secrets, refresh tokens, App Passwords, or message bodies.
- **Health endpoint (`/health`)** unchanged and exposes no configuration or secrets.
- **Medical data warning** shown on both `/demo` and `/contact`.

---

## 5. Status Separation (Honest Readiness Breakdown)

### A. Implemented and Tested in Code
- Gmail API HTTPS sender, OAuth refresh-token caching, MIME builder, branded templates
- PostgreSQL enquiry + outbox repository & SQL migration script
- `/demo` and `/contact` forms, validation, rate limiting, Turnstile verifier, idempotency, retry worker
- 13 passing unit tests (Release build, mocked `HttpMessageHandler`, zero real emails)
- `docs/GMAIL-API-SETUP.md` and `.gitignore` hardening

### B. Requires Google Cloud Account Configuration
- Create/select Google Cloud project and enable **Gmail API**.
- Configure OAuth consent screen with **`https://www.googleapis.com/auth/gmail.send`** only.
- Create OAuth client credentials and generate an offline refresh token for `heapcare@gmail.com`.
- Address **Google OAuth publishing/verification** (External apps left in *Testing* expire refresh tokens after **7 days**).

### C. Requires Render Environment Configuration
- Provision a PostgreSQL database and set `EnquiryStorage__ConnectionString` (or `DATABASE_URL`).
- Set `Gmail__Enabled=true`, `Gmail__ClientId`, `Gmail__ClientSecret`, `Gmail__RefreshToken`, `Gmail__SenderAddress=heapcare@gmail.com`, `Gmail__AdminRecipient=heapcare@gmail.com`.
- Configure `Turnstile__Enabled=true`, `Turnstile__SiteKey`, and `Turnstile__SecretKey`.

### D. Requires Live Email Delivery Verification
- **Real Gmail delivery has NOT been tested yet** (no OAuth credentials configured in this environment).
- Once configured on Render, submit one controlled test `/demo` request and one `/contact` request and verify delivery, `Reply-To`, and PostgreSQL `site_email_outbox.status = 2` (`Sent`).
