# Merchant dashboard: what went to Fourth last night?

## User journey

Manos opens **Nightly sales**, signs in with B Bagel's Square account and lands in B Bagel's read-only dashboard. Pick a store and trading week, open a night, then a check to see the items, modifiers, discounts, VAT, voids and tenders in the submitted file. Dates are trading dates; dispatch timestamps are labelled UK time, including daylight saving. A missing run is not a zero-sales day. A Fourth receipt is not proof that Fourth imported the file.

## Build decisions

1. **Independent viewer login.** Dedicated production Square application, HTTPS callback, browser-bound single-use state, fresh Square sign-in, explicit `MERCHANT_PROFILE_READ` only. Exchange once and interrogate that token at Square for the expected app, seller, scope and expiry. Discard both tokens; no refresh job, backup, new portal user, emailed password or sales authorisation change. Issue a short, read-only dashboard cookie, never the administrator cookie.
2. **Tenant boundary.** Map the verified merchant ID to exactly one active brand using its previously bound production sales connection. Recheck that binding on every dashboard request. Unknown, inactive or ambiguous ownership cannot view anything. Administrators can filter across brands using their existing admin login. Every file, store and date query rechecks ownership server-side. Square identifies the authorising business, not Manos by name or a cashier's individual store entitlements. This version grants brand-wide visibility to an authorised seller; named staff or store-restricted viewers require separate identity and explicit assignments.
3. **Nightly history.** Use the existing dispatch ledger, worker history and latest recorded Fourth import review. Show store, trading date, result, recorded time, row count and receipt, including held/rejected/unknown and no recorded activity. Never call Square to rebuild a historic file. No resend or delivery controls.
4. **Exact evidence.** Resolve stored sales or reconciliation CSV for the same brand, integration, Square location, Fourth site and UTC window. Require the ledger's exact SHA-256, byte length and row count before presenting check totals or items. This includes the one-off 8 December Camden receipt backed by its reviewed reconciliation snapshot. If evidence is missing or different, keep the receipt visible and explain why the items cannot be verified. No preview may masquerade as a delivery.
5. **Verification.** Exercise access isolation (including direct URLs), sign-in denial/replay/expiry, receipt vs import, preview/held/no-data/missing nights, exact bytes vs substitutions, multi-line CSV, signed amounts and drill-down. Build the portal and run regression tests without calling either vendor. No worker schedule, rollout or production data changes are part of this build.

## Production handoff

**Delivery totals upgrade (16 December 2026).** Apply additive migration
`20261216173053_PosSalesSubmissionTotals` before rolling out the new worker or portal.
Deploy the matching data and domain assemblies with both. The nightly worker must call
`TryClaimWithPayloadAsync`; a legacy overlay using only `TryClaimAsync` cannot capture totals.
The claim, independent money/count snapshot (including tender mix) and archive commit together
before upload. A missing snapshot on a new claim is a deployment issue. Report only received
or confirmed deliveries; the existence of a snapshot is not an acknowledgement.
Deleting an archive does not remove the snapshot. It does remove drill-down if no other exact
copy exists. Older deliveries without a snapshot use the verified archive; preserve those
archives until an explicit backfill is verified. This migration does not rewrite historical data.

- Create a **new** Square developer application for dashboard sign-in. Do not rename, reconfigure, revoke or reuse the existing Fourth sales application.
- Register exactly `https://squaretofourth.store/dashboard-access/callback` on that application's Production OAuth page. Configure the portal's `DashboardSquare__ClientId`, `DashboardSquare__ClientSecret` (secret store), and `DashboardSquare__RedirectUri`. Do not put this app into the sales app selector or put real secrets in Git. Missing/conflicting configuration must fail closed.
- Stage the portal only. Do a real seller sign-in on the test merchant, check the displayed brand/stores, sign out, and repeat using a non-onboarded seller to check denial. Confirm the existing sales grant, backup, worker and delivery ledger did not change. Check Camden 8 Dec against the existing receipt (52 rows / 7 checks / £16.60), not by uploading it again. Only then invite Manos.
- Square references: [seller authorization and fresh sign-in](https://developer.squareup.com/docs/oauth-api/create-urls-for-square-authorization), [token introspection and merchant ID](https://developer.squareup.com/reference/square/o-auth-api/retrieve-token-status).

## Implementation and operating notes

- Customer entry: `/dashboard-access`. Dashboard: `/NightlySales`. There is no email matching, store selection during login, sales app fallback, or administrative role for sellers. Sessions expire after 30 minutes without sliding renewal. The login state lasts ten minutes on one portal instance; a restart requires starting sign-in again. Use shared atomic state storage before running multiple web instances without affinity. Keep the OAuth callback query out of reverse-proxy/access logs.
- UK dates come from the saved trading windows, not from today's store schedule. Named stores remain visible when they have no recorded night. Archived input alone is not a receipt. Held, rejected and unknown outcomes remain distinct from received/imported.
- Apply `20261216173053_PosSalesSubmissionTotals` before switching the portal or worker. The worker archives the exact UTF-8 payload and saves the totals in the dispatch claim transaction **before** sending. Failure to save either prevents dispatch. An uncertain HTTP result remains uncertain and does not permit replay.
- For earlier FileReceived submissions, run the worker executable with `--pos-totals-check <receipt IDs>` (1–50 space-separated IDs) using the target database connection in `ConnectionStrings__FourthSalesPipelineContext`. Added means recoverable from a verified file; Detached means already stored and read without the file. Only after reviewing the IDs and figures, use `--pos-totals-insert` with the same IDs and repeat the check. These commands exit before scheduler startup, never overwrite snapshots and do not send anything to Fourth.
- 16 December 2026: production receipts 1, 2 and 3 recovered and read back using the totals-only path. No historical replay. The next scheduled dispatch remains the first live exercise of the automatic write.
- Local test project: `tests.nightlydashboard` exercises the real portal routing, cookies, views and a SQLite database with a simulated Square exchange. Re-run the private, read-only Camden evidence check by setting `CAMDEN_RECEIPT_CSV` to the reviewed file and running `dotnet test tests.nightlydashboard --filter Name=ActualCamdenReceipt`. Do not add customer files or secrets to Git.
- Release gate: verify the production .NET 10 Hosting Bundle is on a patched servicing release (10.0.16 or later for [this Identity advisory](https://github.com/advisories/GHSA-47j5-f64q-w7xc)). A local build is not proof of the installed server runtime or live consent.

## Development verification · 13 December 2026

- Release solution built. Default tests: 473 passed, one skipped; live vendor and other explicit tests were not part of the default run. The Camden private-fixture test passed separately: all 52 rows across seven checks were reachable, with £16.60 net tenders, £2.77 item VAT and £0.00 refund tenders. The source file matched dispatch SHA-256 `0264AACE22082DB572B09AA78EC4B01331689FAE2C2B30325C41159D6AFE8D71`.
- Portal route tests used a simulated Square response and real ASP.NET authentication, authorisation, Razor rendering and SQLite: merchant and admin entry, named-store filtering, receipts vs confirmed import, sign-out, denied/replayed login, direct cross-brand URLs, ambiguous or disabled mappings, changed CSV content and read-only sales credentials. The portal's transitive NuGet audit reported no known vulnerable packages after updating Identity/EF packages.
- No production portal deployment, application registration, consent, worker change or Fourth submission was performed. Production seller login remains a separate rollout test.
