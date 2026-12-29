# Production deployment runbook

This release consists of two processes connected to the same SQL Server database:

- `web.pipeline.fourth.com`: the HTTPS admin site and Square OAuth callback.
- `squareservice.pipeline.fourth.com`: the scheduled Square-to-Fourth worker.

This is an operational runbook, not approval to release a feed. Consult the [integration build plan](../SQUARE_FOURTH_INTEGRATION_BUILD_PLAN.md) for current readiness and pilot gates. Portal/OAuth rollout, POS sales, actual-hours submissions and optional rota publishing have independent approval and rollback criteria.

Before publishing, check both the NuGet graph and the host runtime. Run `dotnet restore service.pipeline.fourth.com.sln -p:NuGetAuditMode=all` and `dotnet list service.pipeline.fourth.com.sln package --vulnerable --include-transitive --no-restore`; treat unresolved advisories as a release gate. For framework-dependent deployments, verify the current security-patched .NET 10 runtime is installed (`dotnet --list-runtimes`); use the current ASP.NET Core Hosting Bundle on IIS. The portal gets XML cryptography from the ASP.NET Core shared framework, so a clean NuGet audit alone does not verify that deployment is patched. See [Microsoft's .NET security advisory](https://github.com/dotnet/announcements/issues/488).

## 1. Prepare secrets

Create environment variables from `web.production.env.example` and `worker.production.env.example` in the host secret store. Do not create or commit `appsettings.Production.json` with live values.

Generate the admin password hash with PowerShell:

```powershell
$password = Read-Host "Admin password" -AsSecureString
$plainText = [System.Net.NetworkCredential]::new('', $password).Password
([System.Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($plainText)) | ForEach-Object ToString x2) -join ''
```

Set the resulting value as `StaticAdmin__PasswordHash`. The web process will refuse to start without a username, valid hash, and persistent `DataProtection__KeysDirectory` outside development.

For Square OAuth secret encryption, provision the same versioned keys to the web and worker service identities through the secret store. Each `SquareOAuthStorage__Key_<id>` is the Base64 encoding of 32 cryptographically random bytes. After both binaries support the format and can read the keys, set `SquareOAuthStorage__ActiveKey` to the write key ID for both. The key ID may use ASCII letters, digits and underscores. Do not roll either process back to a binary that cannot read encrypted values after enabling writes. Keep old keys available until rows and retained backups using them expire or are reprotected. A successful token refresh rewrites that token pair; saving a Square OAuth application rewrites its secret. Legacy rows and backups are not encrypted retroactively by deployment. Never emit key material, tokens or app secrets in release evidence.

To check or re-protect an individual existing row, use the worker binary with its database connection and key ring supplied by the secret store. Check first, then append `--apply` only to a separately approved row:

```powershell
dotnet .\squareservice.pipeline.fourth.com.dll --protect-square-oauth credential BRAND_ID CREDENTIAL_ID Production
dotnet .\squareservice.pipeline.fourth.com.dll --protect-square-oauth application LOCAL_APP_ID Production
dotnet .\squareservice.pipeline.fourth.com.dll --protect-square-oauth backup BRAND_ID CREDENTIAL_ID Production
```

`WouldProtect` means the row is readable but is not fully on the active key. `AlreadyProtected` means the existing ciphertext authenticated under the active key; `NoSecrets` means there is nothing to protect. An approved `--apply` rewrites the scoped secret fields only, plus the update timestamp for primary credential and application rows. Backup rotation preserves the grant timestamp and never restores a missing primary row. Run the check again afterward. Neither mode contacts a vendor or starts the scheduler, and the command never prints secrets. This is not a bulk conversion: account for all encrypted rows and retained database backups before retiring an old key.

## 2. Migrate SQL

From the solution root, with `ConnectionStrings__FourthSalesPipelineContext` and `ConnectionStrings__DefaultConnection` set for the target database:

```powershell
dotnet ef database update --project domain.pipeline.fourth.com\domain.pipeline.fourth.com.csproj --startup-project web.pipeline.fourth.com\web.pipeline.fourth.com.csproj
```

This must include migration `20260726173106_AddSquareOAuthApplications` before OAuth application configuration is available in the portal, and `20261118142440_SquareOAuthRevocationWatermark` before rolling out the newer OAuth callback, even when no revocation subscriptions are enabled.

Apply the attendance migrations through `20261118144118_SquareAttendanceRefreshBackoff` before rolling out Attendance Review or using the normalized Square attendance worker.

Apply `20261118150537_SquareRefundIntake` before rolling out Refund Review or enabling the optional per-store Square refund tracker. No migration enables Fourth refund uploads.

## 3. Publish the web application

### IIS / Windows

```powershell
dotnet publish web.pipeline.fourth.com\web.pipeline.fourth.com.csproj -c Release -o C:\Deploy\SquareToFourth\web
```

Configure an IIS HTTPS binding for `squaretofourth.store`, set the web environment variables on the application pool, and grant the application-pool identity read/write access to the `DataProtection__KeysDirectory`.

### Linux container

Build from the solution root:

```bash
docker build --pull -f web.pipeline.fourth.com/Dockerfile -t square-to-fourth-web:release .
```

Mount a durable directory at `/var/lib/square-to-fourth/keys`, provide the web environment variables through the platform secret store, and route HTTPS traffic to container port `8080`. Enable `ForwardedHeaders__Enabled` only when requests arrive through the trusted reverse proxy.

## 4. Publish the worker

### Windows service

```powershell
dotnet publish squareservice.pipeline.fourth.com\squareservice.pipeline.fourth.com.csproj -c Release -o C:\Deploy\SquareToFourth\worker
New-Item -ItemType Directory -Force C:\SquareToFourth\sales, C:\SquareToFourth\timesheets
sc.exe create SquareToFourthWorker binPath= "C:\Deploy\SquareToFourth\worker\squareservice.pipeline.fourth.com.exe" start= auto
sc.exe failure SquareToFourthWorker reset= 86400 actions= restart/60000/restart/60000/restart/60000
```

Set the worker environment variables on the service account, grant it write access to its output directories, then start the service.

### Linux container

Build from the solution root:

```bash
docker build --pull -f squareservice.pipeline.fourth.com/Dockerfile -t square-to-fourth-worker:release .
```

Mount durable sales and timesheet output directories and configure the worker with its environment variables.

## 5. Configure Square and validate

### Reconcile a trading day before POS delivery

In **Square → Daily sales reconciliation**, a platform admin selects one confirmed store mapping and trading date. The preview saves the exact UTF-8 CSV and SHA-256, UTC window, local cutover, mapping fingerprint, raw Square totals, CSV totals, and bounded source/check exception examples. Open days and header-only previews cannot pass dispatch. The portal and worker must use identical trading-day cutover configuration (both support `SquareToFourthSales:StoreTradingDayCutovers:<store-integration-id>` and `SquareToFourthSales:TradingDayCutover`).

For combined-file reconciliation, mirror the worker's non-secret `SquareToFourthSales` settings in the portal: `NightlyPilot:{BrandId,StoreIntegrationId,SquareLocationId,FirstTradingDate}`, the store cutover and `RefundTracking:<store-integration-id>:IncludeConfirmedInDailyFile`. Preserve these settings when replacing IIS web.config and recheck them on pilot changes. Do not copy worker credentials, triggers or upload switches. The portal waits for the matching refund checkpoint and compares two reads of eligible non-empty closed days. Combined portal previews use `SquarePortalReconciliation`, separate from the worker's `SquareDailyReconciliation` dispatch evidence. Confirm the preview digest matches an existing receipt without re-sending it.

#### Nightly Square refunds — one complete file

`SquareToFourthSales:RefundTracking:<store-integration-id>:IncludeConfirmedInDailyFile` defaults to false. Enable only for the approved UK nightly pilot after testing the combined file and confirming alert delivery. It supersedes preview mode and includes refund intake. It does not grant upload approval, enable another location, or replay past dates.

For each closed day, compare the created-time refund list, observations, payments, returns and stock. Include confirmed void checks and negative original-method tenders inside the same CSV as sales. Even a day with only returns uses that day's single submission. The independent reread must match the whole file. If pending, ambiguous or incomplete, hold the entire day and alert the operator. Resolve the evidence and review that day before retrying; never resubmit a received day or send an extra refund file. Historical changes require review, not automatic correction.

#### QA preview only

`SquareToFourthSales:RefundTracking:<store-integration-id>:FourthPreviewEnabled` is off by default. Only set it for an approved QA store integration. It enables refund checkpoint intake and the Fourth mapper for the normal nightly window of that store's verified UK/GBP production Square grant. It does not affect other stores or run on override and recovery windows.

The worker records exact held CSV bytes in **Pipeline Runs** as `SalesRefundPreview`, with original-check references, per-refund issues and the CSV hash in the matching event. It checks the live refund against the scoped checkpoint and uses `created_at` with the store's cutover; a prior-day refund remains a separate held correction. A current-day pending/completed/conflicting refund, or an incomplete refund check, holds ordinary sales dispatch for the opted-in store. No preview enters the Fourth upload client or dispatch ledger. If any refund cannot be verified for a reviewed day, no partial CSV is produced.

Never upload a preview. Amount-only refunds reverse VAT proportionally from original paid lines, with deterministic penny allocation. Missing VAT or a missing stock adjustment without verified skip-restock evidence requires review. The legacy sales-only preflight still rejects refund rows.

For the first real Camden trading day, use the [Camden live-data checks](../qa/fourth/README.md#4-december-2026--first-real-camden-trading-day-checks-to-carry-forward). A reconciled synthetic file or a verified OAuth grant does not clear the native return or Fourth refund-acceptance gates.

For merchants who grant Square API access only, the saved closed-window API-to-CSV reconciliation is the dispatch evidence. A Square Dashboard export or manual independent comparison is optional diagnostic evidence, not a prerequisite. Keep payment-created totals separate from order-close and completed-refund-update totals; do not treat paid-open pickups or differing report definitions as missing CSV money without investigation.

Before any scheduled POS Gateway request, the worker requires a matching, fully reconciled closed Production API preview for the exact location, window, mapping and CSV digest, in addition to the existing payload and per-store approval checks. Reconciliation does not send a file, approve a connection, or establish Fourth acceptance. Nightly delivery remains disabled until explicitly approved and enabled.

#### Restrict a nightly sales pilot to one store

**Camden timing (13 December 2026):** active pilot, 04:30 Europe/London, 04:00 local store cutover. Keep `SquareToFourthSales:CronExpression` = `0 30 4 * * ?` in the release's `appsettings.Local.json` (loaded last); restart the worker after a timing change. Neither the server's local time nor `BrandIntegration.StartBatchQueryTimeUTC` controls the Square trigger. If adding any later-cutoff store, arrange a run after its cutoff before enabling it. Production release `20261213-camden-morning-guard` holds and alerts on an early sales upload; older binaries can pick the day before yesterday. Check the `Scheduled {WorkerJob}` log for the actual next fire time (UTC) and trigger timezone.

On a worker release that supports `SquareToFourthSales:NightlyPilot`, set all four values together: `BrandId`, `StoreIntegrationId`, `SquareLocationId`, and `FirstTradingDate` (`yyyy-MM-dd`, the first agreed Square trading day after the legacy feed's last day). In this mode the sales job selects only that brand and its exact mapped store; it skips earlier trading days, attendance reads and recovery previews. Changed or ambiguous Square location mappings fail closed. Keep `RunOnStartup` off. For an eligible upload candidate, the worker runs a second closed-day Square API preview and saves its evidence only if the date, mapping, totals and exact CSV bytes agree. An unavailable or mismatched read holds the upload even if an older preview exists. Scoped scheduling does not change scheduled OAuth renewal or bypass per-store approval or the dispatch ledger.

For Camden, the operator confirmed the 8 December import and authorised the Square-only pilot for trading dates from 9 December, including test sales. This does not determine the final Access cutover or authorise any other store. Keep the 8 December dispatch ledger entry unchanged and verify no other Production gateway row is enabled. To roll back **delivery**, disable the Camden gateway and then the sales schedule; do not delete a dispatch claim or receipt.

After an outage across 04:30 or a rollout, check for a `SalesCsv` worker result for the previous UK trading date and inspect the ledger. `SkippedNoData` is a completed check; no run record is **not** proof of no sales. Quartz uses an in-memory scheduler, so a service stopped across the trigger does not automatically backfill. For a gap, reconcile that exact closed day and examine outstanding claims/receipts before considering a one-off delivery. Do not set run-on-start or blindly replay missed days.

The production single-store pilot monitor reads local evidence at startup and every 15 minutes, allowing an hour after the scheduled run before a day is overdue. It checks the past seven days, excluding slots before delivery approval or before the first eligible trading date. An unresolved claim overrides any earlier empty result. No evidence, unresolved delivery or an unavailable check raises a best-effort email via the existing independent outbox; unchanged results are suppressed until the result or due date changes or the service restarts. It never calls either vendor. It runs inside the worker, so it cannot report while the service is stopped. Manually review older dates after a longer outage.

### Square catalogue changes

Square supplies the Major Group; there is no local approved-name list. A newly resolved name is carried through unchanged. Fourth and the merchant own the downstream mapping. The [Fourth guide](https://developer.fourth.com/en-gb/docs/pos-gateway/guide) asks partners to notify Fourth of POS category changes. A file receipt does not confirm that an unfamiliar group is configured in Fourth.

On a temporary catalogue-list failure, the worker and sales preview discard the partial list and require sale-version lookups. A transient individual read failure has one [read-only batch fallback](https://developer.squareup.com/reference/square/catalog-api/batch-retrieve-catalog-objects) for the same ID and version. The historical lookup budget is 20 seconds and 256 distinct historical keys per preparation. If a sold or returned item still cannot be classified, hold the whole store/day. Do not assign a generic group, borrow a name from another SKU, send a partial file or retry an upload.

With alerts and uploads enabled, the Windows worker sends the configured internal recipient an initial per-store list of active groups and missing-group/SKU counts, then changes against the last successfully emailed snapshot. The notice names up to 20 variations without SKUs and tracks changes to the full affected set even when its size stays the same. This check runs even on no-sales nights; a failed list read is not an empty catalogue. The protected alert outbox holds the comparison snapshot, not a configuration override. These notices do not write to Square, contact Fourth or approve delivery.

**Missing product codes:** An unsold catalogue gap is advisory only. When an otherwise verified list entry has a blank SKU, retry the exact sold variation version within the historical lookup budget. Accept the recovered SKU only for the same variation, version and parent. A missing or blank SalesItemPLU on a sale, discount, modifier or void holds the entire affected store/day; do not substitute a variation ID, another size's SKU or a generic code. The sales alert names up to ten affected products. A refund missing its original product code prevents the combined payload from being built.

Confirm the correct code with the merchant and Fourth. Editing today's Square catalogue may not repair the version on the original order. Review the held trading day separately: validate the original item identity, verify the complete file against Square again, and check the submission ledger before considering a controlled recovery. A hold does not schedule a resend.

### Worker email alerts

Set `PipelineAlerts__Enabled=true` only after provisioning the SMTP credential in the worker's protected secret configuration. The example sends from and to `nadavdrewe@gmail.com` using Gmail SMTP on port 587 with STARTTLS. Use a dedicated [Google app password](https://support.google.com/accounts/answer/185833) if the account allows them; never use the Google account password or commit an SMTP credential. If an app password is unavailable, use an approved authenticated SMTP relay instead.

For the Windows production worker, run [Set-WorkerGmailAppPassword.ps1](Set-WorkerGmailAppPassword.ps1) interactively from the approved SSH workstation. Its masked prompt delivers the password over SSH to the ACL-protected `WorkerSecrets\gmail-alerts.dpapi` file. The worker reads it only for the pinned Gmail SMTP settings, and any read failure remains an email-only failure. Staging the credential neither enables alerts nor restarts the worker. Other deployments can set `PipelineAlerts__Smtp__Password` using their service secret store.

The worker emails pipeline exceptions, reconciliation/dispatch holds, and rejected, failed or uncertain Fourth uploads. Closed-day zero/no-sales alerts are on by default and can be suppressed for a known closure with `PipelineAlerts__ZeroSalesByStore__<store-integration-id>=false`; this doesn't suppress missing rows when completed payments exist. Known exact duplicates of a received file are not alerted. Expected recovery or manually overridden windows do not generate routine zero-sales alerts.

Alerts are queued separately from sales. The production Windows service persists queued notifications in the protected `WorkerSecrets\AlertOutbox` directory before sending, and retries email only (after 2, 10, 30, then 120 minutes). An abrupt stop before the background service has persisted an alert can still lose it. SMTP errors, retry exhaustion and queue limits are logged and cannot change, hold, or retry a sales submission. Pipeline Runs and the submission ledger remain authoritative. For sign-off, verify email receipt separately while keeping `SquareToFourthSales__UploadToFourth=false`; enabling alerts does not enable Fourth delivery.

### Code-only merchant onboarding

Apply `20261118230558_SquareConnectionInvites` before publishing the portal with the public `/square/connect` endpoint. In **Client Setup → Set up Square integration**, the admin creates the UK client and records its owner contact. An existing confirmed portal user with that email is assigned as owner; the merchant does not need a portal account. For existing clients open **Square connection invites** on their card.

Select the registered **Production** app and expected Square merchant ID when known (not the merchant email). Explicitly choose **POS sales only** or **POS sales and worked hours** before generating a code. Worked hours adds Square's timecard read scope, and an integration with active workforce mappings must select it. Send the setup page and its code privately. The merchant enters that code and approves on Square in the same browser. No signup, store setup or app selection is required of the merchant. No Fourth delivery or scheduler is enabled by this flow.

Codes are shown once, expire 48 hours after issue, and are consumed before sending the merchant to Square. Legacy signup invitations also require at least 48 hours and default to 14 days. Once the merchant actually continues to Square, the separate browser-bound OAuth attempt expires after 10 minutes; Square controls the lifetime of the authorization code and tokens it returns. If consent is cancelled or fails, issue a new code. Issuing a replacement or cancelling an invite blocks a pending connection but does not revoke an already completed Square grant. Public invites are for the initial connection only; existing Square bindings must use authenticated reconnect.

In **Square → Merchant status**, platform administrators can see onboarding progress, encrypted token and backup health, saved permissions and mapping counts. **Verify with Square** reads the current seller/app, scopes and active UK/GBP location without refreshing the token or calling Fourth. Sandbox checks location access only. Live results expire after 15 minutes or when the credential changes; they do not enable or certify delivery.

Before the production consent test, verify the web service has a working active Square encryption key. The callback refuses to exchange a production code without it. Make sure reverse-proxy and request logs omit the callback query string; it contains the one-time code and state.

Apply the `SquareOAuthBackupCredentials` migration before deploying the updated portal and worker. New Sandbox and Production consents both require an active encryption key and save a separately encrypted backup of the token pair. Refresh updates existing backups; reconnect, disconnect and signed revocation remove superseded or invalid backups. Existing grants are not backfilled. The worker never falls back to the backup automatically. This is recovery from loss of the primary credential row, not a replacement for database backups, and it cannot restore revoked Square access.

Apply `SquareOAuthBackupRestoreBinding` before deploying the emergency restore page. In **Client Setup → Restore Square connection**, administrators can select a bound backup and a reason only when the primary connection is missing. The portal serializes attempts against that backup, asks Square for a fresh access token, checks the seller and grant, then commits the encrypted connection, replacement backup, and audit entry together. Backups predating the app and consent binding are not eligible. The successful HTTPS POST can display the new access token once; the refresh token stays server-side. Do not enable response-body capture or proxy/CDN caching for the restore route. The page cannot undo any manual copying or screenshots by the operator. Restore does not send to Fourth or change delivery settings; existing enabled jobs may use the restored connection on their next run.

1. In the Square Developer Dashboard, configure `https://squaretofourth.store/oauthredirect/accept` on the production application.
2. Open the portal, add the production Square OAuth application, and create the client brand.
3. Use **Connect Square** and have the client authorise with their own Square seller account.
4. Set up each approved Fourth connection separately. Map Square locations to confirmed sales sites/revenue centres or T&A codes as appropriate, plus explicit Fourth employee mapping for T&A. For sales, stage exact Fourth URLs and credentials in the store's **POS Gateway connections** portal page. The portal and worker must share the versioned encryption key ring. Test and Production are separate; staging does not enable either. The old per-store POS Gateway worker settings are not read. Review pending migrations and confirm the target before applying them; do not backfill guessed mappings or enable a route as a migration side effect.
5. Keep both Fourth upload flags `false`. First verify Square production consent, refresh, and a scoped authenticated read, then generate only and inspect payloads, run records and event logs. Neither token success nor CSV/XML generation proves vendor acceptance.
6. Enable only the approved pilot route/store after the relevant schema, auth, durable dispatch and vendor-side reconciliation tests. Sales has both a master switch and an explicit per-store POS Gateway connection; see [worker configuration](../README.md#worker-settings). A matching file receipt is not a reconciliation. For sales verify the receiving Fourth module agrees with the test day's totals. The scheduled worker cannot upload T&A: remove the retired generic XML upload settings. Before enabling a future 5b/5c/5d adapter, verify its results in the intended module(s). Optional Fourth → Square rota publishing requires its own approved write consent, preview, notification policy and reconciliation.

For approved Square revocation notifications, register [`oauth.authorization.revoked`](https://developer.squareup.com/reference/square/oauth-api/webhooks/oauth.authorization.revoked) for the matching app and environment. Use the exact HTTPS URL and that subscription's independent signature key from the secret store. Keep the receiver disabled until provisioned and first verify a controlled sandbox revocation. A signed full revocation applies to every stored grant for the specified seller, application and environment that predates the revocation. Legacy connections without a stored application and seller binding must be re-authorised before relying on automatic updates.

### Verify OAuth as the worker without exporting

Before consent, compare the local app row to the exact HTTPS callback entered in the Square Developer Console. Under the intended service identity, with its normal database and encryption-key environment loaded, run:

```powershell
dotnet .\squareservice.pipeline.fourth.com.dll --check-square-oauth-app APP_ROW_ID Production https://squaretofourth.store/oauthredirect/accept
```

This read-only preflight requires an active app, a matching environment and callback, a valid write key, and a readable encrypted app secret. It does not contact Square or prove registration; confirm the callback in Square's console separately. Repeat with Sandbox and its registered callback when preparing Sandbox. Do not supply secrets on the command line.

To verify production OAuth before setting up individual stores, run the grant-only check after the seller completes consent. It verifies the application and seller using Square token status, without a store mapping or any orders, payments, locations or Fourth requests:

```powershell
dotnet .\squareservice.pipeline.fourth.com.dll --verify-square-oauth BRAND_ID Production --grant-only
dotnet .\squareservice.pipeline.fourth.com.dll --verify-square-oauth BRAND_ID Production --grant-only --refresh
```

Use the second command only for an approved exchange and database update. Capture `GrantVerified` and then `RefreshAndGrantVerified` as separate evidence. Exit code 3 (`GrantVerifiedWithoutOwnRefresh`) is not evidence that this invocation renewed the token.

The production portal callback verifies the new token's application, seller, exact requested read scopes and a GB/GBP location before activating it. Missing or additional permissions leave the previous connection unchanged. The bound Production refresh path rechecks the same app, seller and exact scope set before replacing either encrypted copy. Sandbox stays on the sandbox location check and does not call production token status.

In **Location mappings**, an owner or platform admin can activate a mapping only when Square confirms the specific active location belongs to the connected seller. Production requires GB/GBP. The mapping screen does not refresh expired grants; use the separate approved OAuth check or reconnect. Map each Square location no more than once per client.

After explicit approval for the seller, use the deployed worker binary, run it as the worker identity with `ConnectionStrings__FourthSalesPipelineContext` supplied by its secret store, and pass the approved brand and **store integration** IDs (not the Square location ID). Run first without refresh; repeat with `--refresh` only when the token exchange and saved token update are approved:

```powershell
dotnet .\squareservice.pipeline.fourth.com.dll --verify-square-oauth BRAND_ID STORE_INTEGRATION_ID Production
dotnet .\squareservice.pipeline.fourth.com.dll --verify-square-oauth BRAND_ID STORE_INTEGRATION_ID Production --sales-scopes
dotnet .\squareservice.pipeline.fourth.com.dll --verify-square-oauth BRAND_ID STORE_INTEGRATION_ID Production --refresh
dotnet .\squareservice.pipeline.fourth.com.dll --verify-square-oauth BRAND_ID STORE_INTEGRATION_ID Production --sales-read
```

This mode reads the single active mapped location, verifies its merchant, and never starts the scheduler or contacts Fourth. The default command does not renew a token or write to SQL; `--refresh` exchanges and persists the token before reading. For UK sales, `--sales-scopes` additionally checks a GB/GBP location and compares Square's production token status scopes against the sales reads, requiring the expected application and seller. `--sales-read` includes those checks and uses the same access token to [search for one completed order summary](https://developer.squareup.com/reference/square/orders-api/search-orders) at that location in the past 24 hours. It does not print order IDs, export a CSV, or prove payment, refund or catalog reads. An empty search is not sales-read evidence. Combine `--refresh --sales-read` only for an approved exchange on a store with recent sales; the exchange may already have been persisted even if the later sales read fails.

Capture the status line and time without recording credentials or response bodies. Expect `ScopedReadPassed` for the read and `RefreshAndScopedReadPassed` for the explicit refresh. Exit code 3 means the read passed but this invocation did not refresh because the credential changed while it waited for the lock; do not count it as refresh evidence. Exit codes 1 and 2 indicate verification failure and invalid usage respectively. No result here establishes Fourth acceptance.

For a local rehearsal of the SQL locks, run the explicit `SquareOAuthTokenServiceTests.ConcurrentRefreshesUseOneVendorRequest` and `SquareBackupRestoreTests.ConcurrentRestoresOnlyRefreshAndRevealOnce` tests separately, with a `FullyQualifiedName=` filter for each method. A substring filter alone can skip these explicit NUnit tests. They use disposable SQL Server LocalDB databases and simulated Square responses; they do not refresh or restore live grants.

## 6. Production checks

- `GET /health/live` returns `200` when the web process is alive.
- `GET /health/ready` returns `200` only when the pipeline SQL database is reachable.
- Verify the worker service/container is running and its first scheduled run writes `PipelineRunRecords` and `PipelineEventLogs`.
- Confirm the Square OAuth application and client connection are visible in **Client Setup**.
- For a pilot, verify authorised feature switches, scoped run records and receiving-system acceptance. In rollback, stop new submissions/publishes and preserve receipts, durable state and mappings for reconciliation; do not blindly replay or delete accepted records.
- Scheduled sales rechecks the approved connection and mapping after claiming the day, before contacting Fourth. A changed approval leaves a `HeldBeforeSend` record with no HTTP status and no automatic replay. Pausing does not recall a request already in flight; wait for its outcome and reconcile it before taking action.
- If sales shows `TradingWindowChanged`, compare the logged prior submission with the current store time zone and cutover. Pause delivery for that store while investigating; restore the agreed clock if it drifted accidentally. For an intentional change, agree the transition and any missing-hours correction with Fourth before changing delivery. A preview or a review note does not release the hold.
