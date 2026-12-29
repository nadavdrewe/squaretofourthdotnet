# Square to Fourth Pipeline

This repository contains the .NET 10 Square-to-Fourth integration. It reads Square sales and labor data, maps it into Fourth hospitality sales CSV and timesheet XML payloads, optionally uploads those payloads to Fourth, and stores every worker outcome in SQL for audit and replay.

The current production-facing path is:

1. `web.pipeline.fourth.com` is the admin web app.
2. `squareservice.pipeline.fourth.com` is the scheduled Square-to-Fourth worker.
3. `domain.pipeline.fourth.com`, `square.pipeline.fourth.com`, `com.fourth.pipeline.pos`, `data.pipeline.fourth.com`, and `shared.pipeline.fouth.com` are shared libraries.
4. `service.pipeline.fourth.com` is the older Topshelf service. Do not deploy it for the current Square worker unless there is a separate legacy requirement.

## Current Status

[Integration build plan](SQUARE_FOURTH_INTEGRATION_BUILD_PLAN.md) · [Sales and shared remediation](SQUARE_FOURTH_REMEDIATION_PLAN.md) · [T&A 5b/5c/5d build plan](SQUARE_FOURTH_TA_5B_5C_5D_BUILD_PLAN.md)

Core scope is Square → Fourth sales and actual hours. Fourth → Square published rotas are optional and not implemented; Square → Fourth planned-rota import needs vendor confirmation. Optional UK Employee API lookups are read-only and not required for the first pilot.

Start with the [implementation queue](SQUARE_FOURTH_INTEGRATION_BUILD_PLAN.md#implementation-queue-and-ownership) for concrete deliverables and dependencies. Seller authorisation, vendor-side feed acceptance and official Square Marketplace listing are separate milestones.

Development update, 5 November 2026: confirmed per-store sales destination mapping and a separate workforce location mapping are implemented locally. Sales no longer exports the Square location/hard-coded revenue centre as Fourth destination values. Financial totals and variant-specific T&A payloads remain open; see [the remediation plan](SQUARE_FOURTH_REMEDIATION_PLAN.md). Full solution build and 107 default-suite tests pass; current restore reports crypto-package security warnings that still need remediation.

Before deploying this change, review migration `20261105112744_ConfirmedFourthStoreMappings`. It preserves existing sales values but defaults `MappingsConfirmed` to false and does not create/copy workforce mappings. Review each store in Fourth Sales Mappings, enter the revenue centre description and confirm the destination values; configure its separate Workforce location if needed. Blank sales UnitId is permitted. Category-based mappings are explicitly rejected until implemented. Upload flags remain unchanged; do not enable them on the strength of this mapping slice alone.

The solution is upgraded to .NET 10 and the Square-to-Fourth sales and hospitality/labor paths have reproducible sandbox coverage.

Latest sandbox readiness verification was completed on 2026-07-07:

- `dotnet build service.pipeline.fourth.com.sln --no-restore` passed with `14` existing warnings and `0` errors.
- `dotnet test service.pipeline.fourth.com.sln --no-build --logger "console;verbosity=minimal"` passed for the default suite.
- `dotnet list service.pipeline.fourth.com.sln package --vulnerable --include-transitive` reported no vulnerable packages.
- Expanded Square sandbox seed test passed for payment/refund run `20260706235456`.
- Read-only Square sandbox replay test passed for payment/refund run `20260706235456`.
- Filtered readiness sales CSV contains `144` rows for the successful run orders: `10` positive tenders, `3` negative refund tenders, `20` product PLUs, `20` modifier descriptions, `18` discount rows, and `14` service-charge rows.
- Tender coverage includes Square `CARD`, `CASH`, and `EXTERNAL` payments plus linked `CARD_REFUND`, `CASH_REFUND`, and `EXTERNAL_REFUND` rows.
- Readiness timesheet XML contains `215` records across `15` Fourth employees and `15` clock-in dates, with `210` closed clock-in/out rows and `5` open clock-in rows.
- The real worker path has run in generate-only mode against the remote SQL sandbox integration for the payment/refund windows, producing CSV/XML files and persisted `PipelineRunRecords` rows without live Fourth credentials.
- Structured DB event logging is enabled through `PipelineEventLogs`; the latest generate-only verification wrote `22` event rows covering job, brand, Square read, transform, file, and run-record stages with `0` failed event rows.
- The remote SQL sandbox integration has `15` active Square-to-Fourth employee mappings for the readiness team members.

Upload plumbing exists, but generating payloads or passing generic login does not prove a real import. Sales still needs financial reconciliation and POS Gateway request verification. T&A needs verified 5b/5c/5d adapters rather than the legacy generic XML sender. Keep uploads off until the relevant Fourth acceptance gate passes.

## Solution Layout

- `web.pipeline.fourth.com`: ASP.NET Core admin app with Identity auth, configuration CRUD, Square OAuth callback, credential testing, employee mapping, and run-record screens.
- `squareservice.pipeline.fourth.com`: Quartz scheduled worker hosted as a .NET Worker Service. This is the current Square-to-Fourth runtime.
- `domain.pipeline.fourth.com`: EF context, migrations, Square-to-Fourth mapping/generation logic, timesheet XML generation, and sales row factories.
- `square.pipeline.fourth.com`: Square API service wrappers for locations, catalog, orders, payments, refunds, employees, and labor.
- `com.fourth.pipeline.pos`: Fourth sales/timesheet HTTP client and CSV contract model.
- `data.pipeline.fourth.com`: persistence models for brands, stores, integrations, credentials, configs, employee mappings, and run records.
- `shared.pipeline.fouth.com`: shared enums and small cross-project types.
- `tests.domain.pipelines.fourth.com`: mapping, replay, sandbox, Fourth OAuth, and contract tests.
- `tests.square.pipeline.fourth.com` and `tests.pos.pipeline.fourth.com`: legacy/targeted tests. Several live tests are explicit and skipped by default.
- `outputs`: generated local audit artifacts.

## Runtime Data Flow

The scheduled worker runs `PushNightlyDataToSquareUSTimeZoneJob`.

For each active brand with a `SquareToFourthPosSales` integration:

1. Load the active Square API credential from `CredentialsPool`.
2. Use Square OAuth refresh token when present, otherwise use `LatestAccessToken`.
3. Resolve Square API base URL from `SquareApi:BaseUrl`, `SquareSandbox:BaseUrl`, or the credential `BaseEndpoint`.
4. Load active Square-to-Fourth store integrations for the brand.
5. Read Square locations, catalog, employees/team, orders, payments, refunds, and labor timecards.
6. Generate Fourth timesheet XML for Square labor data.
7. Generate Fourth hospitality sales CSV rows for completed paid Square orders.
8. Write generated files to configured output directories.
9. Insert a `PipelineRunRecords` row for each data type and outcome.
10. Insert `PipelineEventLogs` rows for job/brand/store stages, Square reads, transforms, generated files, uploads, and failures.
11. If Fourth upload flags are enabled, log in to Fourth with OAuth and upload the generated payloads.
12. On failures, write failed run records, event logs, Serilog logs, and send email alerts when alerting is configured.

The worker writes records for generated, uploaded, skipped, and failed outcomes. The payload text is stored in `PipelineRunRecords.Payload` so the exact CSV/XML that was generated can be inspected later.

## Database Model

The main SQL database is `FourthSalesPipelineContext`. The web app also uses an Identity database configured by `DefaultConnection`.

`FourthPipelineContext` respects DI-supplied connection strings. Its built-in fallback connection is only used when the context is created without configured options, such as older direct construction paths.

Important tables:

- `Brands`: customer/brand records.
- `BrandIntegrations`: brand-level integration type switches.
- `Stores`: stores/sites under a brand.
- `StoreIntegrations`: active store-level integrations.
- `SquareStoreConfigs`: Square location ID per store integration.
- `FourthSalesApiStoreConfig`: Fourth unit/site location config per store integration.
- `CredentialsPool`: Square and Fourth credentials.
- `SquareEmployeeMappings`: Square team member ID to Fourth employee number mappings.
- `PipelineRunRecords`: durable audit records for generated/uploaded/skipped/failed worker outcomes, including generated payload text.
- `PipelineEventLogs`: structured stage/API/transform/upload event records for each worker run.
- `Log`: Serilog SQL sink table for worker logs.

Current migrations of note:

- `20260704211421_squareEmployeeMappings`
- `20260704230556_pipelineRunRecords`
- `20260707010423_pipelineEventLogs`

Apply migrations to the target SQL database before running the worker or web app against a new environment.

```powershell
dotnet ef database update --project domain.pipeline.fourth.com\domain.pipeline.fourth.com.csproj --startup-project web.pipeline.fourth.com\web.pipeline.fourth.com.csproj
```

If EF tooling is not installed:

```powershell
dotnet tool install --global dotnet-ef
```

## Configuration

Do not commit production secrets. Use deployment-time `appsettings.Production.json`, environment variables, user secrets for local development, or the hosting platform secret store.

### Connection Strings

The web app needs:

```json
{
  "ConnectionStrings": {
    "DefaultConnection": "Server=...;Database=FourthSalesPipelineContextAuth;User ID=...;Password=...;TrustServerCertificate=True",
    "FourthSalesPipelineContext": "Server=...;Database=FourthSalesPipelineContext;User ID=...;Password=...;TrustServerCertificate=True"
  }
}
```

The worker needs:

```json
{
  "ConnectionStrings": {
    "FourthSalesPipelineContext": "Server=...;Database=FourthSalesPipelineContext;User ID=...;Password=...;TrustServerCertificate=True"
  }
}
```

Environment variable equivalent:

```powershell
$env:ConnectionStrings__FourthSalesPipelineContext = "Server=...;Database=...;User ID=...;Password=...;TrustServerCertificate=True"
```

### Square OAuth

For customer self-onboarding, an administrator can open **Customer Onboarding Invites**
(`/CustomerOnboardingInvites`) and generate a setup link and matching code.
Copy both from the confirmation page and send them privately to the customer.
The customer opens the link without a portal login, enters its code and supplies
their details. The portal creates their workspace and signs them in for **Connect Square**.
For a test connection, choose a configured **Sandbox** OAuth app in that step.
Enable `PublicOnboarding:Enabled` and set `PublicSite:BaseUrl` to the public portal
URL on the host. New codes require their matching link; existing phrase-only
invitations continue to work at `/Onboarding`.

Configure named Square OAuth applications in the protected admin area:

1. Open **API Credentials > Square OAuth Applications**.
2. Add the application name, Sandbox or Production environment, Square application ID, application secret, and registered redirect URL.
3. Open **Client Setup**, choose **Connect Square**, and select the named Square application to use.

The application secret is stored in the `SquareOAuthApplications` table and is never rendered back into the admin UI. Restrict database and admin access accordingly. Existing `SquareOAuth` host configuration remains available as a compatibility fallback for credentials created before named applications were introduced.

Square must have the exact redirect URI registered for the matching application environment. The production callback is `https://squaretofourth.store/oauthredirect/accept`.

The admin app creates or updates `CredentialsPool` rows with `CredentialType=SquareApi`.

Square credential fields:

- `CredentialType`: `SquareApi`.
- `BrandId`: owning brand.
- `RefreshToken`: long-lived OAuth refresh token when available.
- `LatestAccessToken`: latest Square access token, or a static sandbox token for sandbox-only setups.
- `BaseEndpoint`: optional Square API base URL. Use `https://connect.squareupsandbox.com` for sandbox.

OAuth access and refresh tokens are stored per brand in `CredentialsPool`. Their metadata records the selected `SquareOAuthApplication` so web and worker refreshes continue using the same Square application.

For local sandbox tests, `squareservice.pipeline.fourth.com/appsettings.Local.json` can contain:

```json
{
  "SquareSandbox": {
    "ApplicationId": "sandbox-app-id",
    "AccessToken": "sandbox-access-token",
    "BaseUrl": "https://connect.squareupsandbox.com"
  }
}
```

### Fourth connection configuration

The legacy T&A sender resolves a generic `FourthBaseCredential` row at brand level. Its OAuth options do not apply to POS Gateway, and 5b/5c/5d auth must come from their own guides. Fourth Schedules, if built, uses its own read connection with Basic authentication.

Fourth credential fields:

- `CredentialType`: `FourthBaseCredential`.
- `BrandId`: owning brand.
- `BaseEndpoint`: Fourth API base URL, for example the ePOS gateway API base.
- `ClientId`: Fourth OAuth client ID.
- `ClientSecret`: Fourth OAuth client secret.
- `SupplimentalData1`: optional OAuth token endpoint override.
- `SupplimentalData2`: OAuth scope.
- `Username` and `Password`: used by the generic client's password-grant path where appropriate to the endpoint.
- `LatestAccessToken`: populated after successful login/test.
- `RefreshToken`: populated if Fourth returns a refresh token.

If `SupplimentalData1` is empty, the generic client derives `[ROOT]/oauth/connect/token` from the API base URL. That fallback is not a verified POS Gateway or T&A endpoint. Use vendor-provisioned host and route-specific auth; see the [integration build plan](SQUARE_FOURTH_INTEGRATION_BUILD_PLAN.md#customer-decisions-and-vendor-requests) before configuring access.

### Worker Settings

Square consent defaults to sales only. Select **Include Time & Attendance** during connection only for a customer using Square worked hours. The worker makes no labor API requests unless the selected grant requested `TIMECARDS_READ` and attendance was enabled separately for that store. For B Bagel, leave both off: Fourth eClock owns attendance.

For a vendor-read-only attendance intake, configure `SquareToFourthTimesheets:NormalizedIntake:<storeIntegrationId>:Enabled` after reviewing and applying the required attendance migrations in the intended environment. This opt-in takes priority over the optional legacy XML preview, reads Square, and stores normalized source revisions and a checkpoint in SQL. `LookbackDays` defaults to 7 (0–31); `InitialStartUtc` optionally sets the first read's UTC start and has no effect after a checkpoint exists. Each run advances at most seven days towards the last closed store-local midnight. Restrict access to the normalized records because they contain staff identifiers and attendance timestamps. This is not a Fourth delivery path.

The Square attendance webhook inbox additionally requires `20261118133253_SquareAttendanceDeletionInbox` and `20261118133653_SquareAttendanceRefreshInbox`. It is off by default. An approved subscription at `POST /square-webhooks/attendance/<name>` uses `SquareAttendanceWebhooks:<name>` with `Enabled`, exact HTTPS `NotificationUrl`, secret `SignatureKey`, `BrandId`, `OAuthApplicationId` and `MerchantId`. The merchant/application must match an active Square credential for the brand. Signed create/update events queue a Square reread for the event location, deduplicated by event ID. The worker takes up to 100 pending events per store/run, groups rereads by card, and commits completion with the normalized revisions. If a reread has not reached the signed source revision, the batch stays queued. Signed deletions record a source tombstone only; no Fourth deletion occurs. Review retention, pending queue monitoring, and cross-location moves before enabling.

POS sales uses the Square location's named timezone. Set `SquareToFourthSales:TradingDayCutover` to a local `HH:mm` (default `04:00`) and override a particular store integration via `SquareToFourthSales:StoreTradingDayCutovers:<storeIntegrationId>`. Keep these settings consistent between the worker and portal when comparing a preview. Scheduled sales uses the last fully closed trading day; explicit UTC backfill overrides still apply. Both legacy XML preview and normalized attendance use closed midnight-to-midnight source days in the Square location time zone, independent of the sales cutover. These source days do not determine the Fourth payroll work date. Automatic windows for all stores use the job's start time.

`SquareToFourthSales:Recovery:<storeIntegrationId>:Enabled` is off by default. When enabled without manual UTC overrides, the worker looks for missing days before the latest closed day and generates local CSVs marked `RecoveryPreview`. Set `LookbackDays` (1–31, default 7) and `PreviewLimit` (1–7, default 2) under the same store key. Recovery skips completed exact-window source runs and days with a prior dispatch claim or overlapping historical receipt. Failed previews remain eligible, but unattempted periods take priority. Recovery cannot upload, and it does not create or clear POS claims.

For attendance operations, `RefreshDeferred` means at least one signed create/update considered by the poll remains queued. A stale reread cannot replace the stored observation or prevent independent events from being committed. The worker checks for outstanding updates to observed cards even when their events are outside the 100-item targeted batch or waiting to retry. Deferred attempts back off from 15 minutes up to six hours and become eligible on a later worker scan; Attendance Review shows the next eligible time. A failure reading a previously tracked open/blocked card during normal polling still stops the checkpoint.

Client owners and platform administrators can open **Attendance Review** from Client Setup. The read-only store view shows the completed-through checkpoint, counts of the latest stored observations, blocked timecards with safe reason categories, and pending rereads for the current seller/application/location. It does not expose employee numbers, punch times, raw payloads or credentials, and it does not replay events or mark records accepted by Fourth.

`CrossStoreHold` means the poller found a timecard already recorded at another store for the same client and Square seller. Both stores' latest usable observations are held for reconciliation. The worker does not infer where the hours should be paid or send a transfer or correction to Fourth.

Worker settings live under `squareservice.pipeline.fourth.com/appsettings.json` or environment variables.

`SquareToFourthSales:RefundTracking:<storeIntegrationId>:Enabled` is off by default. If approved and the refund intake migration is applied, it tracks Square refund status independently of Fourth dispatch. It starts at the current closed trading window, advances after successful reads, and periodically rereads stored pending IDs. Check the `RefundCheckpoint` event for deferrals and conflicts. It does not send or approve refund CSVs.

Client owners and platform admins can open **Refund review** from Client Setup to see store checkpoints and filter Square's stored observations by status or conflict. The view is read-only and separates first observed completion from the Square update timestamp. It is not a record of delivery to Fourth.

`SquareOAuthRenewal` runs independently of exports, about every six hours, ahead of the seven-day renewal mark or token expiry. It is off by default. If approved, configure `Enabled`, the exact `Sandbox` or `Production` environment, and a non-empty `BrandIds` allowlist (e.g. `SquareOAuthRenewal__BrandIds__0`); restart the worker after changing registration settings. If the scope is missing or invalid, the job logs a configuration error without checking any credentials. It checks only the current OAuth connection for each active brand and requires explicit app and merchant bindings. It never falls back to another credential or sends data to Fourth. Failed refreshes log `Overdue` after eight days, after expiry, or if the access token or its expiry is missing. Set `SquareOAuthRenewal__AlertOnOverdue=true` and configure `PipelineAlerts` to send a secret-free alert on each scheduled pass that remains overdue. Test production renewal with a separately approved seller before generally enabling it.

```json
{
  "SquareOAuthRenewal": {
    "Enabled": false,
    "Environment": "Sandbox",
    "BrandIds": []
  },
  "SquareToFourthSales": {
    "CronExpression": "0 30 4 * * ?",
    "CsvOutputDirectory": "C:\\FourthPipeline\\SquareToFourthSales",
    "UploadToFourth": false,
    "RunOnStartup": false,
    "OverrideStartUtc": "",
    "OverrideEndUtc": ""
  },
  "SquareToFourthTimesheets": {
    "XmlOutputDirectory": "C:\\FourthPipeline\\SquareToFourthTimesheets",
    "UploadToFourth": false,
    "XmlEndpoint": "",
    "OverrideStartUtc": "",
    "OverrideEndUtc": "",
    "EmployeeNumberMappings": {},
    "LocationEmployeeNumberMappings": {}
  }
}
```

Key behavior:

- `CronExpression`: Quartz cron expression in Europe/London for the nightly pipeline (default 04:30 UK local time, 30 minutes after the default 04:00 cutover). Schedule after the latest cutover of the included stores. Restart the worker to apply schedule changes. An in-memory trigger that misfires runs once; a stopped worker does not replay missed triggers. The optional store-specific sales recovery is preview-only.
- `CsvOutputDirectory`: where sales CSV files are written.
- `SquareToFourthSales:UploadToFourth`: global safety switch, default off. Scheduled delivery additionally requires a production Square authorization and an approved, enabled production connection in `PosGatewayConnections` for the exact store integration. Configure exact URLs and credentials through that store's **POS Gateway connections** portal page (platform admins only). Staging any change disables that row and resets approval; Test cannot be scheduled. Approval also binds the current Square location and Fourth mapping (including revenue centre). If the approved mapping changes, the worker records `DeliveryNotApproved` and generates a preview only; disable the held connection, review the current values, and separately re-approve. Passwords are encrypted with the shared versioned key ring (`SquareOAuthStorage`), bound to the brand, store, environment, endpoint pair, site and username. The nightly worker no longer reads per-store POS Gateway credentials from its configuration. `FileReceived` is not import acceptance.
- `SquareToFourthSales:RunOnStartup`: triggers the Quartz job immediately when the worker starts. Use for manual backfills/tests, not normal production scheduling.
- `OverrideStartUtc` / `OverrideEndUtc`: optional replay/backfill window overrides. Leave empty for normal previous-day processing.
- `XmlOutputDirectory`: where timesheet XML files are written.
- The legacy timesheet XML is preview-only, off by default, and produces `Generated` run records. Enable it only for an approved store using `SquareToFourthTimesheets:LegacyPreview:<storeIntegrationId>:Enabled`. Remove the retired `SquareToFourthTimesheets:UploadToFourth` and `SquareToFourthTimesheets:XmlEndpoint` settings; they no longer enable an upload.
- `EmployeeNumberMappings`: global Square team member to Fourth employee mappings.
- `LocationEmployeeNumberMappings`: per-Square-location overrides.

Database-backed `SquareEmployeeMappings` override config mappings. Unmapped Square team members fall back to the Square team member ID so the XML remains traceable.

### Alerts

Failure email alerting is wired through `PipelineAlertService`.

```json
{
  "PipelineAlerts": {
    "Enabled": false,
    "ToAddress": "nadavdrewe@gmail.com",
    "FromAddress": "pipeline@example.com",
    "Smtp": {
      "Host": "smtp.example.com",
      "Port": 587,
      "EnableSsl": true,
      "Username": "smtp-user",
      "Password": "smtp-password",
      "UseDefaultCredentials": false
    }
  }
}
```

Alerts fire for:

- whole job failure;
- brand-level setup/auth/login failure;
- store-level sales CSV failure;
- store-level timesheet XML failure;
- non-2xx Fourth upload responses.

Alert failures are logged but do not hide the original pipeline failure.

## Admin Setup

Use the web admin app for normal setup.

1. Create or select a brand.
2. Add a Square credential under `/BaseCredentials/Create` or run the Square OAuth flow.
3. Add a Fourth credential under `/BaseCredentials/Create`.
4. Create the Square-to-Fourth integration from `/Brands/CreateNewSquareToFourthSalesIntegration`, or create the records manually:
   - active `BrandIntegration` with `SquareToFourthPosSales`;
   - active `Store`;
   - active `StoreIntegration` with `SquareToFourthPosSales`;
   - active `SquareStoreConfig` with Square `LocationId`;
   - active `FourthSalesApiStoreConfig` with `UnitId` and optional `SiteLocationCode`.
5. Add employee mappings under `/SquareEmployeeMappings`.
6. Use `/BaseCredentials/Index` -> `Test Creds` to validate Square and Fourth credentials.
7. Use `/PipelineRunRecords/Index` to inspect worker results after a run.

Useful admin routes:

- `/BaseCredentials/Index`
- `/Brands/Index`
- `/Brands/CreateNewSquareToFourthSalesIntegration`
- `/StoreIntegrations/Index`
- `/SquareStoreConfigs/Index`
- `/FourthSalesApiStoreConfigs/Index`
- `/SquareEmployeeMappings/Index`
- `/PipelineRunRecords/Index`
- `/PipelineEventLogs/Index`

## Deployment

### Prerequisites

- Windows host for the worker service.
- .NET 10 runtime for the worker.
- ASP.NET Core Hosting Bundle / .NET 10 runtime for IIS-hosted web app.
- SQL Server database reachable from web and worker hosts.
- Network access from worker to Square and Fourth APIs.
- Output directories created and writable by the worker service account.
- SMTP credentials if alerts are enabled.

### Build and Verify

Run from the repository root:

```powershell
dotnet restore service.pipeline.fourth.com.sln
dotnet build service.pipeline.fourth.com.sln --no-restore
dotnet test service.pipeline.fourth.com.sln --no-build --logger "console;verbosity=minimal"
dotnet list service.pipeline.fourth.com.sln package --vulnerable --include-transitive
```

Run the explicit payment/refund readiness Square replay when sandbox credentials are available:

```powershell
dotnet test tests.domain.pipelines.fourth.com\tests.domain.pipelines.fourth.com.csproj --filter "FullyQualifiedName~SquareSandboxReplayTests.ReplayPaymentRefundSandboxSeed_ThenVerifyTenderAndRefundCoverage" --logger "console;verbosity=detailed" --no-build
```

For a small sales-only sandbox smoke test, explicitly run
`SquareSandboxSalesSmokeTests.CreateTwoSandboxSalesAndGenerateFourthCsv` with the sandbox test project.
Set `FOURTH_PIPELINE_SANDBOX_SQUARE_LOCATION_ID` if the test seller has more than one active location.
This creates two test orders and payments at the official Square sandbox origin and writes a local CSV
containing only those orders. Set `FOURTH_PIPELINE_SANDBOX_SALES_REPLAY_RECENT=1` to read the newest
complete smoke-test pair from the last 30 minutes instead of creating more sales. Neither mode calls
Fourth or, when run with the configured static sandbox token, proves seller consent, OAuth exchange, or refresh.

For a real Square Sandbox consent and refresh test without the shared portal database, register
`http://localhost:54731/square-oauth/callback` on the app's **Sandbox** OAuth page. In local PowerShell:

```powershell
$env:FOURTH_PIPELINE_SANDBOX_OAUTH_APP_ID = Read-Host 'Sandbox application ID'
$env:FOURTH_PIPELINE_SANDBOX_OAUTH_APP_SECRET = Read-Host 'Sandbox application secret' -MaskInput
$env:FOURTH_PIPELINE_SANDBOX_SQUARE_LOCATION_ID = Read-Host 'Sandbox test location ID'
$env:FOURTH_PIPELINE_SANDBOX_SALES_REPLAY_RECENT = '1' # optional: replay the newest test pair
dotnet test tests.domain.pipelines.fourth.com\tests.domain.pipelines.fourth.com.csproj --filter "FullyQualifiedName~SquareSandboxOAuthSmokeTests.SandboxSellerConsentThenRefreshAndRead" --logger "console;verbosity=normal"
Remove-Item Env:FOURTH_PIPELINE_SANDBOX_OAUTH_APP_SECRET
```

With the Square **Sandbox seller Dashboard** already open in the same browser, open the authorization
URL from the newest `square-sandbox-consent-*.txt` in the Windows temp folder within four minutes.
The test verifies the callback state, exchanges the code, refreshes the token and reads the specified
location for the same seller. It keeps the tokens in memory, removes the temporary consent URL, and
does not test deployed portal persistence or production renewal.

### Publish Web App

```powershell
dotnet publish web.pipeline.fourth.com\web.pipeline.fourth.com.csproj -c Release -o C:\Deploy\FourthPipeline\web
```

Deploy the published folder to IIS or the selected ASP.NET Core host.

Before starting the site:

- set production connection strings;
- set both `SquareOAuth` environment settings required for the deployment;
- run Identity and pipeline DB migrations if the target DB is new;
- ensure HTTPS is configured because Square OAuth redirect URIs must match exactly.

### Publish Worker

```powershell
dotnet publish squareservice.pipeline.fourth.com\squareservice.pipeline.fourth.com.csproj -c Release -o C:\Deploy\FourthPipeline\square-worker
```

Create output directories:

```powershell
New-Item -ItemType Directory -Force C:\FourthPipeline\SquareToFourthSales
New-Item -ItemType Directory -Force C:\FourthPipeline\SquareToFourthTimesheets
```

Install as a Windows service:

```powershell
sc.exe create FourthSquarePipelineWorker binPath= "C:\Deploy\FourthPipeline\square-worker\squareservice.pipeline.fourth.com.exe" start= auto
sc.exe description FourthSquarePipelineWorker "Square to Fourth sales and timesheet worker"
sc.exe start FourthSquarePipelineWorker
```

To update the worker:

```powershell
sc.exe stop FourthSquarePipelineWorker
dotnet publish squareservice.pipeline.fourth.com\squareservice.pipeline.fourth.com.csproj -c Release -o C:\Deploy\FourthPipeline\square-worker
sc.exe start FourthSquarePipelineWorker
```

### One-Off Generate-Only Backfill

For B Bagel, Fourth confirmed POS sales only and a blank Unit ID. Send Rob the Square Major/Family group list and confirm the test store's site and revenue centre codes before submitting a file. Stage the credentials on the correct store's **POS Gateway connections** page as Test. The worker uses the database, not the old local test profile. With the normal database and key-ring environment available, validate the Test row and optionally pin the exact reviewed CSV:

```powershell
dotnet run --project squareservice.pipeline.fourth.com --no-launch-profile -- --check-pos-gateway-test-config <brand-id> <store-integration-id> [preview-csv [--expected-sha256 <digest> [--reviewed-scope <mapping-sha256> <yyyy-MM-dd>]]]
```

This checks the sealed credential and endpoint configuration without logging in to Fourth. For pilot evidence, archive the `--preview-pos-sales` report with no holds. Use its `PayloadSha256` for `--expected-sha256`, and its `MappingSha256` plus the independently agreed trading date for `--reviewed-scope`. The check rejects changed bytes, a remapped Square store even when its Fourth site and revenue centre are unchanged, or a file for another day. It does not approve a submission or establish vendor acceptance.

Once a preview CSV has been generated for the chosen B Bagel store/day, extract the exact Major/Family pairs it emits (no scheduler, credentials or vendor calls):

```powershell
dotnet run --project squareservice.pipeline.fourth.com --no-launch-profile -- --list-pos-gateway-groups <generated-sales-csv>
```

The JSON lists site, revenue centre codes and trading date alongside the distinct pairs. Exit code 3 means no usable pairs or rows still need classification; investigate before handing the list to Fourth. The report covers only the selected file, not catalog categories that did not sell on that day. For a complete group handoff review the catalog and combine reconciled sample days. The exporter uses Square's reporting category (or an older single category) for both group levels; it does not guess a hierarchy.

To make a scoped sales preview from an existing Square connection without starting Quartz, use the worker with its normal database/key settings and pass `--preview-pos-sales <brand-id> <store-integration-id> <Sandbox|Production> <yyyy-MM-dd> <HH:mm-local-cutover> <new-csv-path>`. It uses the stored access token without refreshing it, requires a confirmed store mapping and closed local day, and writes a local CSV plus group counts, refund counts and explicit holds. The nightly worker uses the same rules before claiming a dispatch. There are no Fourth calls or EF writes in preview mode. Exit code 3 means the CSV needs review; zero means local payload checks passed, not that Fourth accepted it.

For controlled replay/backfill without uploading to Fourth:

```powershell
$env:SquareToFourthSales__RunOnStartup = "true"
$env:SquareToFourthSales__UploadToFourth = "false"
$env:SquareToFourthSales__OverrideStartUtc = "2026-07-06T23:52:56Z"
$env:SquareToFourthSales__OverrideEndUtc = "2026-07-07T00:11:50Z"
$env:SquareToFourthTimesheets__OverrideStartUtc = "2026-06-22T07:00:00Z"
$env:SquareToFourthTimesheets__OverrideEndUtc = "2026-07-07T00:10:28Z"
dotnet run --project squareservice.pipeline.fourth.com\squareservice.pipeline.fourth.com.csproj --no-launch-profile
```

Clear override environment variables after the run. Overrides should not be left enabled on a production scheduled service.

### Enable Live Fourth Upload

The current rollout is UK-only. Scheduled sales and the scoped sales preview check for a GB Square location with GBP and hold mixed or unverified currency amounts. Non-GBP sandbox previews can still be generated but are not eligible for delivery. The Test CSV preflight rejects non-GBP sales rows and verifies each check in the exact local file: paid items plus modifiers must match the close, and the close plus separate tips and charges must match the collected tenders. This is a file consistency check, not a comparison to Square source data or proof of Fourth acceptance.

Keep `SquareToFourthSales:UploadToFourth` off for generate-only runs. The scheduled Square worker does not send attendance to Fourth: legacy XML is preview-only and normalized attendance is source-only. Fourth 5b, 5c and 5d each require a verified route-specific adapter before any delivery.

POS dispatch requires the `20261118131408_PosSalesSubmissionLedger` migration and the scheduled, last closed store-local trading day. Setting either UTC override is preview-only (`OverridePreview`), even if the dates cover a full trading day and uploads are enabled. The worker claims the store/day before contacting Fourth and records the exact CSV's SHA-256 and delivery outcome. `AuthenticationFailed` means the gateway did not return a usable token and the worker did not post a CSV; the claim still prevents automatic replay. If the process dies or the upload outcome is ambiguous, reconcile the stored hash and filename with Fourth before any correction.

**Operations → POS Sales Submissions** (requires `20261118131851_PosSalesReconciliation`) shows the delivery claim and append-only review history. A platform administrator can record Fourth's confirmation of import, non-import, or a required correction with a case reference and evidence. A fresh dispatch claim is held from review for 15 minutes. Do not put credentials or employee/customer personal data in the note. Review records neither release the claim nor send a correction; preserve the claim and confirm the correction protocol with Fourth before building any replay path.

For an offline correction comparison, run `--compare-pos-sales-correction <recorded-prior-sha256> <prior-csv> <candidate-csv>`. It refuses a prior file that doesn't match the ledger hash, and compares only matching CSV schemas and destination scope. It reports added, missing and changed transaction IDs, plus cases that need source-identity review (e.g. a changed tender without a payment ID). Exit code 3 means differences were found. The report does not approve a resend or generate deletion rows.

Once a feed passes its [test and release gates](SQUARE_FOURTH_INTEGRATION_BUILD_PLAN.md#release-evidence), use the [production runbook](deploy/PRODUCTION_DEPLOYMENT.md) for a scoped rollout. Verify Square consent and refresh for the seller, confirm route-specific Fourth credentials and mappings, and test one store/period with vendor-side reconciliation before enabling a production pilot. A generic `Test Creds` success or an HTTP 2xx is not acceptance. If the worker cannot isolate the approved store and route, leave uploads disabled. No Square scheduling write permission is needed for the outbound sales or timecard feeds.

## Verification Artifacts

Payment/refund readiness sandbox replay artifacts:

- Run ID: `20260706235456`.
- Sales CSV: `C:\Users\nadav\AppData\Local\Temp\fourth-square-sandbox-replay\20260706235456_PaymentRefundReplayFourthCsv.csv`
- Timesheet XML: `C:\Users\nadav\AppData\Local\Temp\fourth-square-sandbox-replay\20260706235456_PaymentRefundReplayFourthTimesheets.xml`
- Sales CSV rows: `144`.
- Sales transaction counts: `TAB_OPEN=10`, `SALES_ITEM=43`, `MODIFIER_ITEM=36`, `DISC_ITEM=18`, `SERVICE_CHARGE=14`, `TENDER=13`, `TAB_CLOSE=10`.
- Positive tenders: `10` across `CARD`, `CASH`, and `EXTERNAL`.
- Negative refund tenders: `3` across `CARD_REFUND`, `CASH_REFUND`, and `EXTERNAL_REFUND`.
- Positive tender total: `823.69`.
- Negative refund total: `-14.50`.
- Unique Fourth product PLUs: `20`.
- Unique modifier descriptions: `20`.
- Timesheet XML records: `215`.
- Distinct Fourth employees: `15`.
- Distinct clock-in dates: `15`.
- Closed/open timecards: `210` closed, `5` open.

Earlier readiness and expanded sandbox replay artifacts:

- Readiness sales CSV: `C:\Users\nadav\AppData\Local\Temp\fourth-square-sandbox-replay\20260706122223_ReadinessReplayFourthCsv.csv`
- Readiness timesheet XML: `C:\Users\nadav\AppData\Local\Temp\fourth-square-sandbox-replay\20260706122223_ReadinessReplayFourthTimesheets.xml`
- Sales CSV: `C:\Users\nadav\AppData\Local\Temp\fourth-square-sandbox-replay\20260704232039_ExpandedReplayFourthCsv.csv`
- Timesheet XML: `C:\Users\nadav\AppData\Local\Temp\fourth-square-sandbox-replay\20260704232039_ExpandedReplayFourthTimesheets.xml`
- Audit workbook: `C:\Code\updatedChucs\automatedFourthPipeline\service.pipeline.fourth.com\outputs\square-replay-audit\20260704232039_SquareReplayAudit.xlsx`

Worker generate-only artifacts:

- Sales CSV: `C:\Users\nadav\AppData\Local\Temp\fourth-worker-payment-refund-replay-v2\2026_07_06_Square Sandbox Verification_Default Test Account_SquareFourthHospitalitySales_2026_07_07_001232.csv`
- Timesheet XML: `C:\Users\nadav\AppData\Local\Temp\fourth-worker-payment-refund-replay-v2\2026_07_06_Square Sandbox Verification_Default Test Account_SquareFourthTimesheets_2026_07_07_001229.xml`

Worker generate-only counts:

- Sales CSV rows: `153`.
- Sales transaction counts: `TAB_OPEN=13`, `SALES_ITEM=43`, `MODIFIER_ITEM=36`, `DISC_ITEM=18`, `SERVICE_CHARGE=14`, `TENDER=16`, `TAB_CLOSE=13`.
- Positive tenders: `10` across `CARD`, `CASH`, and `EXTERNAL`.
- Negative refund tenders: `6` across `CARD_REFUND`, `CASH_REFUND`, and `EXTERNAL_REFUND`.
- Unique Fourth product PLUs: `20`.
- Unique modifier descriptions: `20`.
- Timesheet XML records: `1296`.
- Intended mapped Fourth employee numbers present: `15`.
- SQL run records: latest DB logging check wrote `SalesCsv=Generated` row `10`, `TimesheetXml=Generated` row `9`, with payload text stored in `PipelineRunRecords`.
- SQL event logs: latest DB logging check wrote `22` `PipelineEventLogs` rows with `0` failures, including Square read, transform, file, and run-record events.

The worker sales window includes nearby failed sandbox attempts, so it contains more refund tender rows than the filtered replay baseline. The worker timesheet count includes all Square timecards in the configured location window. The explicit payment/refund replay test filters the intended successful run orders and verifies `144` sales rows and `215` readiness timesheet rows.

## Operations

### Routine Checks

- Check `/PipelineRunRecords/Index` after each scheduled run.
- Confirm successful rows have `Status=Generated` or `Status=Uploaded`.
- Check `RowCount`, `PeriodStartUtc`, `PeriodEndUtc`, and `OutputFullPath`.
- Review `FourthStatusCode` and `FourthResponseBody` for upload failures.
- Check the SQL `Log` table for worker runtime logs.
- Confirm output directory disk space.

### Common Failure Modes

- Square `401`: expired/invalid Square token, wrong Square base URL, or sandbox token sent to production host.
- No Square orders: wrong date window, wrong Square location ID, or no paid/completed orders in the window.
- No timesheet rows: labor permissions missing, wrong date window, or no Square timecards.
- Fourth login failure: wrong client ID/secret/scope/token endpoint.
- Fourth upload failure: wrong API endpoint, missing Fourth unit/site code, malformed payload, or Fourth-side provisioning issue.
- Unmapped employees: add rows to `SquareEmployeeMappings`; fallback XML will contain Square team member IDs.

### Rollback

- Stop the Windows service.
- Restore the previous published worker/web folder.
- Start the service/site.
- If a migration was applied, use a database backup or a reviewed EF down migration. Do not manually delete pipeline audit rows unless explicitly required.

## Security Notes

- Do not commit production Square, Fourth, SQL, or SMTP secrets.
- Prefer environment variables or platform secret stores for production.
- Credential details pages intentionally show stored tokens/secrets as `Stored`, not plaintext.
- The current source tree may contain local development settings. Treat those as environment-specific and replace them for deployment.
- Restrict web admin access because it can create credentials and trigger integration setup.

## Remaining Operational Work

- Complete the sales reconciliation/mapping and POS Gateway request tests, then get customer-specific POS test access and one-store/day acceptance before live enablement.
- Obtain current T&A 5b/5c/5d contracts and separate test configurations, prove acceptance per variant and confirm the seller's route. Verify production Square OAuth and refresh separately.
- Scope published Fourth rotas in Square only if requested; do not add schedule write consent to core onboarding by default.
- Supply SMTP settings and enable `PipelineAlerts`.
- Triage the `14` existing build warnings when time allows; they did not block the latest build or tests.
- Decide whether the legacy `service.pipeline.fourth.com` Topshelf service is still needed; otherwise keep it out of the Square deployment.

## Detailed Project Log

See `AGENTS.md` for the full implementation log, sandbox seed windows, replay IDs, migration notes, and generated artifact paths.
