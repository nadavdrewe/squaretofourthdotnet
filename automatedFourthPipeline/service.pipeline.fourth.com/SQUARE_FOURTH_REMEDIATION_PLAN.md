# Square to Fourth: remediation plan

Updated: 18 November 2026

Status: Fix 1's per-store mapping slice is implemented locally; the pending mapping migration has not been applied. This remediation has not demonstrated a Fourth-side test acceptance. See the [integration build plan](SQUARE_FOURTH_INTEGRATION_BUILD_PLAN.md) for the full inventory, optional directions and customer-specific decisions.

## Objective and scope

Make each supported sales/workforce path **credential-ready**: we know its Square sources, can generate the correct Fourth submission bytes, and have tested the actual request/response handling against a local fake endpoint. Once credentials arrive, configuration and a Fourth acceptance test should remain, not unfinished mapping or payload development.

There are two distinct milestones:

1. **Ready offline:** source extraction, mapping, payload validation and mocked delivery pass without Fourth credentials. This is the immediate engineering deliverable.
2. **Verified with Fourth:** the same payload/client passes authentication and is confirmed in the intended Fourth modules. This requires credentials and route approval; it cannot be claimed from local tests.

The seven fixes below cover POS sales plus **actual** clock/break submission. The separate [T&A build plan](SQUARE_FOURTH_TA_5B_5C_5D_BUILD_PLAN.md) specifies independent 5b/5c/5d adapters. Optional Fourth → Square published rotas, optional employee/payroll reads, and any unconfirmed planned-shift import into Fourth are not dependencies of these fixes. Employee master-data writes, absences, payslips and employment lifecycle synchronization are separate scope.

Keep sales and workforce uploads disabled until their respective release gates pass. A successful build, generated CSV/XML, or HTTP success response is not evidence of a correct Fourth import. This plan does not authorize production deployment, live submissions, or changes to Fourth employee master data.

## Documentation correction: what is already available

The Labor Productivity reference **does contain a time-and-attendance schema**. The earlier review was too broad in saying the linked APIs did not define clock submissions.

| API | Relevant use | Decision for this integration |
| --- | --- | --- |
| POS Gateway | Sales transactions | Continue using this sales route and correct its payloads. |
| UK Employee API | Employee identifiers, employment/assignments and locations | Useful for mapping validation or a later read-only lookup; not a replacement for a clock-submission contract. |
| Labor Productivity API | Employees, locations, jobs, assignments, absences and restricted `TnARecords` | Assignments establish eligibility to schedule, not individual planned shifts. Do not implement the restricted clock route without an approved separate requirement. |
| T&A 5b / 5c / 5d | The established actual clock-submission routes | Build all three against their own current contracts: 5b UK HR & Payroll, 5c both UK HR & Payroll and Labour Productivity, 5d Labour Productivity only. Select only the route Fourth approves per destination. |
| Schedules API | Published, assigned shifts from Fourth; GET-only | A separate optional Fourth → Square feed using Square Labor scheduled shifts. No documented planned-shift import into Fourth. |

The public Labor Productivity definition includes:

- `POST /import/{externalCustomerCanonicalId}/TnARecords` and `TnARecords:batchImport`.
- `TnAData` with an event identifier, employee/payroll identity, location, event type, timestamps and optional supporting fields.
- Basic authentication for this API, a Fourth-issued customer identifier, and `202` responses with a `Location` status header.

However, both T&A operations state: **"Integrations are not currently allowed to this endpoint."** Their presence does not establish permission to use them, nor prove they are equivalent to 5c or 5d. In particular, the JSON event types must not be confused with the legacy XML clock-status values. Sources: [Labor Productivity reference](https://developer.fourth.com/en-gb/docs/labor-productivity-api/reference#tag/TnARecord), [published API definition](https://developer.fourth.com/sites/default/files/2024-05/2024-05-30_LaborProductivity_0.json).

## Path-by-path readiness: current state and required evidence

These are statuses from the code review, not claims that new adapters have been implemented.

| Path | Current implementation | Evidence required before calling it ready offline |
| --- | --- | --- |
| Sales -> POS Gateway CSV | Confirmed per-store destination wiring is implemented. Source reads/CSV upload exist; financial and wire-contract fixes remain. | Corrected golden CSV, check/day reconciliation, independent CSV validation, and captured multipart request/auth tests. |
| Workforce -> T&A 5b | Shared generic XML exists; no independently validated 5b adapter. | Current 5b contract plus a dedicated serialization/request fixture covering clocks and breaks. |
| Workforce -> T&A 5c | Shared generic XML exists; no independently validated 5c adapter. | Current 5c contract plus a dedicated serialization/request fixture and target-module rules. |
| Workforce -> T&A 5d | Shared generic XML conflicts with the published single-event behaviour. | Correct separate events, confirmed status/envelope rules, response parsing and complete request fixtures. |
| Workforce -> Labor Productivity TnARecords | Public schema exists; no adapter planned by default. | No core gate. Only design/test if Fourth authorises it and a separate customer requirement exists. |
| Fourth employee/location/payroll lookup | Optional supporting read path, not a Square export payload. | Only if required: mocked GET/auth tests and explicit identifier matching. `PayParts` is read-only reconciliation; manual mappings and a Fourth payroll preview are sufficient to start. |

Build/test each adapter separately; selecting one for a customer must not cause clocks to be sent down all paths. A missing 5b/5c/5d contract blocks that adapter's contract sign-off, not work on the other paths. Do not label an adapter "awaiting credentials" while its serializer, mappings or delivery tests are still missing.

## Where the data comes from

The current sales generator calls `OrdersService`, `PaymentsService`, `RefundsService`, `CatalogService` and `EmployeesService`. The workforce generator calls `LaborService` and maps Square timecards. The following is the required source-to-target contract, including the work still needed to correct existing generation.

| Data needed by Fourth | Square source or other source | Required handling |
| --- | --- | --- |
| Store identity and local timezone | Locations API: location `id` and `timezone`; timecards also expose their timezone. | Resolve the store integration first; use a named timezone for date boundaries. |
| Fourth sales site, revenue centre and T&A location | Our per-store mapping configuration, agreed with Fourth. | These are not discoverable Fourth identifiers in Square. Keep sales/workforce codes separate and preserve leading zeroes. |
| Check identity, opening/closing, items and totals | Orders API: `id`, `created_at`, `closed_at`, `line_items`, discounts, service charges, taxes and money totals. | Read completed orders, retain source IDs, distinguish open/close times and reconcile values. Where Square has no per-line event timestamp, document the agreed fallback instead of inventing chronology. |
| Product PLU and classification | Order line `catalog_object_id`/catalog version joined to Catalog item variation SKU, item and category data. | Use the agreed PLU mapping. Missing SKU, ad-hoc lines, deleted/changed catalogue objects and multiple categories need explicit rules, not blank identifiers or today's catalogue silently rewriting history. |
| Modifier identity and amounts | Order `line_items[].modifiers[]`, linked catalogue modifier, quantity and money fields. | Export distinct modifier identities and allocate money/tax consistently with the parent item. |
| Discount amount per item | Line `applied_discounts[]` allocations joined by discount UID to order discount metadata. | Use the line allocation, not the full order discount once for every item. |
| Payment/tender, tips and till | Order tender `payment_id` joined to Payments `id`, `source_type`, status, money, `tip_money` and device details. | Retrieve referenced payments outside the list window when necessary. Split tips/charges only once. |
| Refund | Refunds API: `id`, `payment_id`, optional `order_id`, status and amount; retrieve original payment/order by ID. | Track its lifecycle independently from today's orders and export only completed financial refunds. |
| Employee identity and display name | Timecard `team_member_id`, joined to Team Members `id` and names. | Fourth employee/payroll identity comes from our confirmed employee mapping; names are not safe join keys. |
| Clock-in, clock-out and correction detection | Labor Timecards: `id`, `location_id`, `start_at`, `end_at`, status, version and update timestamp. | Keep stable source/event IDs; missing end means open, not zero-length or automatically closed. |
| Breaks and paid/unpaid flag | Timecard `breaks[]`: IDs, actual `start_at`/`end_at`, `is_paid`. | Calculate from actual timestamps, not expected break length; serialize according to each target contract. |
| Payable minutes | Derived from valid closed clocks and break policy, if the selected route requires it. | Keep elapsed and paid minutes distinct; do not deduct an unpaid break twice. |
| Fourth job/department | Square timecard wage/job context where available, plus explicit Fourth code mappings. | A wage title is not a Fourth job code. Omit optional rates/job/department data unless needed; require mapping when the route/customer makes it mandatory. |
| Fourth organisation/customer ID and credentials | Fourth provisioning and secured connection configuration. | Never derive them from a Square location, merchant or employee ID. |

Square currently requests `MERCHANT_PROFILE_READ`, `ORDERS_READ`, `PAYMENTS_READ`, `ITEMS_READ`, `EMPLOYEES_READ` and `TIMECARDS_READ` in the OAuth controller. Verify endpoint access and granted scopes with the configured API/SDK version; distinguish missing permission from genuinely empty data. A merchant must actually use Square timecards and record breaks for those records to be available.

Sources: [Square timecards](https://developer.squareup.com/reference/square/objects/Timecard), [Square breaks](https://developer.squareup.com/reference/square/objects/Break). The source-to-target choices above are implementation decisions to test, not a claim that all mappings are already wired.

### Square endpoint checklist (old implementation notes cross-checked)

| Feed and permission | Already wired | Build or verify next |
| --- | --- | --- |
| Merchant and locations — `MERCHANT_PROFILE_READ` | Location reads are used to attribute and scope exports. | `GET /v2/locations` for authorised store validation; merchant context from OAuth, with `GET /v2/merchants` only if needed. Confirm token/environment and selected location before reading a period. |
| Orders — `ORDERS_READ` | `POST /v2/orders/search` pages completed orders by location and `closed_at`. | Add `GET /v2/orders/{id}` (or batch retrieval) for linked sales missing from the current window. Keep original closing/trading date on the sale and separate refund dates. |
| Payments and refunds — `PAYMENTS_READ` | `GET /v2/payments` and `GET /v2/refunds` page by location and time; the refund query uses creation time. | Add by-ID/payment and refund rechecks for older links or pending statuses. Consider the documented payment `updated_at` filters where the pinned SDK supports them; don't treat a payment update cursor as refund or timecard coverage. Test an order closed in the current window whose payment is not in that window. |
| Catalog — `ITEMS_READ` | `GET /v2/catalog/list` uses the SDK pager. | Ask explicitly for the needed object types. Preserve order-line historical identity/version where available. Use `POST /v2/catalog/search` (`SearchCatalogObjects`) with `include_deleted_objects` for deleted-object lookup when needed; `SearchCatalogItems` uses a different endpoint and does not support that filter. |
| Actual hours — `TIMECARDS_READ` | `POST /v2/labor/timecards/search` pages Square Timecards, currently by start time. | Add `GET /v2/labor/timecards/{id}` to refresh tracked open/changed cards, plus the reconciliation and webhook work in the T&A plan. Timecards require Square API 2025-05-21 or later; `43.0.0` is the .NET package version pinned in this project, not the API version or a claim that it is the latest SDK. |
| Staff/job context — `EMPLOYEES_READ` | `POST /v2/team-members/search` is already wired. | Use it for staff review and mapping, not to infer Fourth payroll identity. Read team-member wage settings only if an approved field cannot be resolved from the timecard and mappings. |

Extra labour settings (`TIMECARDS_SETTINGS_READ` for break types/workweek configuration) are not required to read actual punches and breaks from Timecards. Keep them and Square `TIMECARDS_WRITE` out of the core permission set; planned-rota publishing is a separate consent path. References: [Square Orders](https://developer.squareup.com/reference/square/orders-api), [Payments](https://developer.squareup.com/reference/square/payments-api/list-payments), [Refunds](https://developer.squareup.com/reference/square/payments-api/list-payment-refunds), [Catalog search](https://developer.squareup.com/docs/catalog-api/search-catalog), [Square Time Tracking](https://developer.squareup.com/docs/labor-api/how-it-works).

Treat polling and delivery separately. The current worker is a daily scheduled job by default; hourly or half-hourly acquisition is an option to scope, not current behaviour or a Fourth requirement. The POS Gateway normally receives a daily file per location. Agree T&A delivery frequency, cut-offs, catch-up and late-change handling independently with Fourth and the seller. Historical notes on client counts or time to production do not identify a vendor-accepted route, payload, or receipt.

## Required offline payload-verification harness

Use the production extractors/mappers/serializers, not a second demonstration implementation. Add a fixture-backed readiness suite to the existing test project and a generate-only entry point using the same services.

For every supported path, the suite must:

1. Load sanitized, versioned Square response fixtures for locations, catalogue, team members, orders, payments, refunds and timecards. Include realistic pagination and linked records outside the normal window. Allow the same fixtures to run with no network or credentials.
2. Apply two stores' deliberately different Fourth mappings and exercise clocks, breaks, prices, refunds and local-day boundaries.
3. Generate the **exact bytes** that production would send, then validate the target schema/CSV and financial/time invariants independently of the serializer.
4. Capture the complete outbound request using a fake HTTP handler: method, URL/path identifiers, auth mechanism, content type, multipart filename/part metadata or XML/JSON body. Use dummy credentials and verify that a connection cannot leak credentials to another host.
5. Exercise successful, partial, pending, failed and ambiguous responses. Prove the worker stores the correct outcome and can restart/repeat without silently duplicating data.
6. Produce payload files plus `manifest.json`, a reconciliation report and a per-path pass/fail report under an ignored readiness-artifact directory. Manifest fields: path/contract version, source IDs and window, mapping version, generator commit, row/event counts and payload hashes. No credentials or unnecessary personal data.

Expected core artifacts are sales CSV and route-specific 5b/5c/5d submission bytes once their contracts are available. Do not add restricted Labour Productivity T&A JSON or Schedules artifacts to the core gate. A contract-blocked route must report that status explicitly rather than emit an apparently approved payload. Fixture generation and live sending must be separate operations.

**Offline acceptance rule:** repeatable input/configuration produces equivalent payload content and stable business/event IDs; all required fields have a known source or explicit mapping; every required path passes its own tests. A passing shared XML test does not count as three working variants.

## Delivery approach

- Make one reviewable commit per numbered fix, splitting larger fixes into small commits with their own tests.
- First add a regression test showing the current failure, then change implementation and verify the corrected result.
- Keep existing configuration and historical run records recoverable; use additive migrations rather than deleting or silently reinterpreting data.
- Mock Fourth in automated tests. Run explicit Square sandbox reads separately; do not reseed or submit externally as a side effect of the default suite.
- Record contract versions and unresolved decisions. Do not invent required identifiers, break rules, or vendor retry/upsert guarantees.

## Step 0 — Pin contracts now; provision credentials separately

Confirm customer scope with Fourth and request separate access for each feed:

1. For B Bagel (ref. `00212137`), confirm whether sales and T&A are both in scope, the receiving modules and which 5b/5c/5d route is approved. Request current 5c/5d contracts and test access first; obtain 5b independently for full product support. Do not send the same clocks to multiple routes unless Fourth explicitly requires it.
2. For T&A, get test/live URLs, auth, the required customer/organisation ID and a sample mapped employee/site in test. Confirm whether `GroupGUID` is needed; do not invent it. For POS sales, use the public spec for development and request the test endpoint/auth and confirmed site/revenue centre code and name per store, with `UnitId` only if required. Arrange one-store/day validation and live authorisation separately.
3. Current request/response schemas and samples, break/paid-minute rules, timezone interpretation, correction/deletion behaviour, and how to establish final processing success.
4. Duplicate/update semantics by approved route. A field described as unique is not by itself an idempotency guarantee.

Store sanitized contract fixtures and a dated decision record in the repository; keep credentials outside Git. Separate connections by purpose: sales, T&A, and optional employee lookup. Do not infer workforce authentication from the existing generic Fourth OAuth implementation. The employee and Labor Productivity guides document Basic authentication for those APIs, not a customer OAuth consent flow.

Test POS authentication independently too: its published API definition specifies a password grant at `/token`, followed by bearer-authenticated file upload at `/api/files`. Do not assume the generic `/oauth/connect/token` derivation or `client_credentials` default is appropriate. Bind endpoint, grant and request shape to the selected API connection, with no credential-dependent code change required later. Source: [POS API definition](https://developer.fourth.com/sites/default/files/2021-12/pos-transaction-doc-v1.0---2021-12-14.yaml).

**Offline exit gate:** public POS contract tests can proceed now; shared timecard ingestion can proceed in parallel. Each 5b/5c/5d adapter needs its own pinned contract and tests, but no real Fourth credential is needed to build against that contract. **Live exit gate:** customer route approval, provisioned credentials and confirmed results in the receiving Fourth module. Sources: [UK Employee guide](https://developer.fourth.com/en-gb/docs/uk-employee-api/guide), [Labor Productivity guide](https://developer.fourth.com/en-gb/docs/labor-productivity-api/guide), [T&A overview](https://developer.fourth.com/en-gb/time-attendance-api), [T&A variants](https://developer.fourth.com/en-gb/docs/time-attendance-api/release-notes).

## Fix 1 — Apply the real store and revenue-centre mappings

### Implementation

- Introduce one resolved export context passed from the worker into every sales row factory: Square location ID, Fourth sales site code, optional UnitId, and revenue-centre code/description or explicit mapping rules.
- Stop passing Square's location ID as the Fourth sales site code. It is valid only if Fourth has explicitly agreed to map that exact code.
- Remove the hard-coded revenue centre. Preserve the existing `RevenueCenter` value and require admin confirmation before treating an ambiguous legacy value as a code. Add a separate description field.
- Resolve existing ByStore/SingleRevenueCenter/ByCategory options explicitly. Add missing category-to-centre targets where needed; reject incomplete or unsupported configurations instead of falling back to centre `1`.
- Add a dedicated workforce configuration linked to the store integration: T&A location code, selected route/connection, enablement and any route-required organisation settings. Never silently fall back to the sales site code or UnitId.
- Remove the unconditional nonblank UnitId gate. Validate fields according to the selected route and Fourth's customer setup; sales UnitId is normally empty unless Fourth instructs otherwise.
- Update EF context/migrations, admin forms, setup defaults and worker loading. Existing stores migrate with workforce disabled/unconfirmed, without guessed codes.
- Log the resolved sales and workforce targets independently in run/event records. Apply existing tenant authorization to every new configuration screen.

### Verification / done when

- Two stores with deliberately different Square, sales-site, revenue-centre and T&A codes export the correct values on every relevant row.
- Leading-zero codes survive save/export; editing one customer's mapping cannot affect another customer's integration.
- Blank optional UnitId works. Missing required mappings stop only the affected export, with an actionable validation message and no upload.

Main touchpoints: `FourthSalesApiStoreConfig`, `FourthPipelineContext`/migrations, config controllers/views, `SquareToFourthCSVGenerator`, `BaseSquareRowFactory`, and `PushNightlyDataToSquareUSTimeZoneJob`.

## Fix 2 — Make workforce serialization route-specific

### Implementation

- Normalize Square timecards into internal clock events before serialization; keep source timecard ID, event identity, timestamps and mapping provenance.
- Use a route-specific serializer/client, not one generic XML format for every Fourth API.
- For 5d, represent the clock-in and clock-out independently, following its documented selected-timestamp behaviour. Serialize wire status codes explicitly after confirming their full mapping; do not rely on C# enum names or assume all numeric enum values are correct.
- For 5c/5b, implement the supplied current schema rather than copying 5d assumptions. Omit absent timestamps as required by that schema; validate envelope, identifiers and timestamp format.
- Keep the restricted JSON route out of this build. Add a synthetic Artist Residence fixture for the historical SOAP envelope/split punches; use it as regression evidence, not as a 5b/5c/5d contract or a live fallback.
- Replace tests that merely assert today's `ClockOut` string with fixtures validated against the selected vendor contract. Validate XML against its XSD where available and JSON against the approved definition plus business rules.

### Verification / done when

- A closed shift preserves both clock events; an open shift contains no fabricated clock-out.
- Contract tests cover missing identity/location, invalid timestamps, envelope identifiers, correct event codes and the selected timezone representation.
- Every enabled route has its own approved sample and passing contract tests; unconfigured routes cannot upload.

Main touchpoints: `SquareTimecardToFourthTimesheetMapper`, `FourthTimesheetEntry`, `TimesheetClockStatus`, `TimesheetsService`, Fourth HTTP client, and `SquareTimesheetXmlContractTests`.

## Fix 3 — Track final acceptance, not just HTTP success

### Implementation

- Introduce a structured upload result: submitted, accepted, rejected and unresolved counts, vendor reference, finality and sanitized errors.
- Parse the chosen route's actual response, including namespaced XML if applicable. Disable external entity resolution when parsing XML.
- Handle `202` as pending, not uploaded. Where the contract returns a status location, persist and poll it according to the documented protocol; validate its host before forwarding credentials. Do not invent a status URL if none is supplied.
- For count/error responses, detect partial processing. If rejected row identities are not provided, keep the batch unresolved for reconciliation rather than claiming to know which rows succeeded.
- Add durable statuses such as Pending, Accepted, PartiallyAccepted, Rejected and UnknownOutcome to run/submission tracking; distinguish delivery from final business acceptance.
- Expose these outcomes in the admin logs and alerts. Retain existing historical status values rather than relabelling old runs as confirmed imports.
- Retry transient failures using the route's rules. For legacy T&A, Fourth specifies backoff with requests no more frequent than once per minute. Never blindly resend after a timeout: Fourth may already have processed the request.

### Verification / done when

- Mock cases cover all accepted, partial rejection, all rejected, malformed/empty response, `202` followed by success/failure, HTTP error, timeout and restart during polling.
- A 2xx response containing rejected records never appears as fully accepted.
- Retry/polling cannot duplicate accepted records; ambiguous outcomes require reconciliation when the vendor offers no safe retry guarantee.

Source: [Fourth T&A processing and retry FAQ](https://developer.fourth.com/en-gb/docs/troubleshooting-faqs). Main touchpoints: Fourth HTTP client, worker upload branches, `PipelineRunRecord`, event logging, alerting and admin run screens.

## Fix 4 — Recover late clock-outs and corrections without duplicates

### Implementation

- Replace the start-window-only strategy with a union of start-window reads, end-window reads, a configurable correction lookback and persisted unresolved/open timecard IDs. Fetch tracked IDs directly until resolved. Page each query fully and deduplicate by source ID.
- Square's current TimecardFilter offers start/end/workday filters, not an `updated_at` filter. Do not build the fix around a nonexistent update cursor; verify support in the installed SDK. Its filters combine with AND, so use separate start/end queries where a union is intended.
- Persist source timecard snapshots/version or content hashes. Define a bounded correction horizon and an explicit historical rescan/backfill tool; do not claim a finite lookback catches arbitrary historical edits or deletions.
- Add a durable workforce outbox/export ledger scoped by integration, source timecard, logical event and destination. Keep logical event identity stable across timestamp edits; store revisions separately.
- Enforce uniqueness and an atomic claim/lease so overlapping worker runs cannot submit the same event concurrently. Advance acquisition checkpoints only after discovered work is durably queued.
- Use the confirmed Fourth correction/upsert protocol for revised clocks. A local ledger alone cannot guarantee exactly-once delivery after a network timeout. Where the route lacks safe updates or acknowledgements, quarantine ambiguous/revised events for reconciliation.
- Reconcile source deletions and older changes through authenticated Square timecard webhooks and scoped historical reconciliation. Never treat an empty or failed query as an instruction to delete Fourth clocks. See the [T&A plan](SQUARE_FOURTH_TA_5B_5C_5D_BUILD_PLAN.md) for webhook and revision details.

### Verification / done when

- Open on run A and closed on run B; overnight shift; correction inside lookback; correction found by explicit backfill; source deletion; pagination; boundary duplication; restart; concurrent runs; and timeout after server acceptance are covered.
- Repeating unchanged input sends nothing new; changed input becomes an auditable revision, not a second independent shift.

Source: [Square TimecardFilter](https://developer.squareup.com/reference/square/objects/TimecardFilter). Main touchpoints: `LaborService`, workforce generator/worker, new outbox/snapshot persistence and migrations.

## Fix 5 — Require employee mappings and handle breaks correctly

### Implementation

- Remove the implicit Square-ID-as-Fourth-EmpNo fallback. An explicit, confirmed mapping may happen to use the same value; absence of a mapping must not imply that it does.
- Quarantine unmapped/ambiguous employee records with source IDs and store context; let valid records proceed only when they can be independently tracked. Provide an admin correction/requeue path.
- Distinguish Fourth employee ID, payroll number, external employee ID and T&A EmpNo. Confirm which the selected route expects rather than substituting one for another.
- Validate mapping scope, active dates and store assignments for historical shifts, transfers and rehires. Keep employee master data in Fourth; do not auto-create employees to make a clock import succeed.
- Map Square breaks using the chosen route's documented representation. Confirm paid/unpaid treatment, incomplete breaks, limits, rounding and whether Fourth derives payable minutes or requires an explicit value.
- Use elapsed instants for duration calculations. Avoid double-deducting breaks by both reducing minutes and sending break deductions. Do not invent a clock-out or break end for an open record.
- Optional later enhancement: approved read-only employee/location lookups using the appropriate API. Use minimal permissions/data; do not make employee-master writes a dependency of these fixes.

### Verification / done when

- Test mapped/unmapped employees, identical names, invalid/expired mappings, cross-store work and rehires.
- Test no breaks, paid/unpaid breaks, multiple breaks, open breaks, overlaps, invalid ordering and DST-crossing shifts.
- Vendor test results confirm payable time, not just XML/JSON row counts.

Main touchpoints: employee mapping model/admin screens, mapper, workforce event model, serializer and outbox requeue path.

## Fix 6 — Reconcile sales values and enforce the CSV contract

### Implementation

- Correct `ListPrice` to the per-unit advertised price; keep quantity multiplication out of this field. Define allocation rules for discounts, tax and paid amounts, including charged modifiers, without counting amounts twice.
- Give modifiers a stable valid PLU and their own required financial values. Preserve the correct parent relationship and quantity; do not leave modifier paid/tax values at zero when they carry value.
- Populate `TAB_CLOSE` with the required check totals, excluding service charges as prescribed. Put paid service-charge/tip values into the documented service-charge tender field, and agree whether tender rows include those charges.
- Verify discounts use the amount allocated to the relevant item or check, not the whole order discount repeated for each line.
- Add a pre-upload reconciliation report for items, modifiers, discounts, tax, service charges and tenders. Reconcile to Square source totals using explicit currency rounding; never hide discrepancies by adjusting an arbitrary line.
- Enforce the published CSV field order/types/defaults, quoting of every field, invariant decimal formatting, UTF-8 without BOM, field lengths and file-size limits. Correct invalid default values such as textual `FALSE` where the contract requires numeric values.
- Preserve stable transaction IDs across regeneration and corrections. Review activity-code-based identifiers so inserting a refund or modifier does not renumber unrelated existing transactions.
- Keep a POS contract register anchored to Fourth's published field matrix and example datasets: supported transaction types, Square source, required/conditional columns, sign and default rules, and golden fixture. Explicitly classify post-payment refunds vs voids, pre-payment cancelled/unpaid orders, comped items, tips vs service charge and non-sales lines. Do not silently map one to another; hold a materially unreconciled batch before upload. If B Bagel uses category-level or multiple revenue centres, implement and test a routing policy before enabling those stores; a one-centre site must not block that separate requirement.

### Verification / done when

- Golden fixtures cover quantity greater than one, fractional quantities, charged/free modifiers, inclusive/exclusive taxes, item/order discounts, service charges, tips, split tenders and rounding.
- Check-level and daily reports reconcile with Square and Fourth's test import, with no unexplained difference.
- Parse the emitted CSV independently and validate all fields before allowing upload.

### POS delivery and acceptance (separate from CSV generation)

- Build a POS-specific connection/client. Pin token URL, grant, auth and exact multipart upload from the published/API-provisioned contract; capture both requests in fake HTTP tests. Use a tenant-and-environment-bound secret reference. A successful generic credential test does not prove either request matches Fourth POS Gateway.
- Add a store/day submission ledger with stable row IDs, payload revision and hash, atomic dispatch claim, and delivery/reference versus import outcome. Retain the per-check and daily reconciliation reports in generate-only mode without updating the live delivery ledger. Do not send unchanged periods twice; explicit correction/backfill must preserve IDs and obey Fourth's confirmed rules for replacing or removing rows. No unattended resend after an unknown outcome without documented safety.
- Before sending, compare expected Square source, transformed and CSV totals by store, date, tender and currency, including separately tracked tax, discounts, service charges and completed refunds. Verify Fourth's receiving-module totals and rejected lines for one store/day; document known explained differences and exact rounding rather than tuning expected values to the output. Cover retry/unknown outcome, replay, and a corrected or late financial event before recurring enablement. If Fourth has no machine-readable final acceptance, capture who confirmed it and the vendor/import reference instead of treating HTTP 2xx as final.

Sources: [POS field reference](https://developer.fourth.com/en-gb/docs/pos-gateway-old/reference), [POS transaction guide](https://developer.fourth.com/en-gb/docs/pos-gateway/guide). Main touchpoints: sales row factories, transaction dataset model/CSV mapping, generator, worker CSV writer and sales contract tests.

## Fix 7 — Harden refunds and business-day boundaries

### Refund implementation

- Export financial refunds only when completed. Persist pending refund IDs and recheck them through completion/failure; the original creation window alone cannot discover every later status change.
- Retrieve the original payment/order by ID when absent from the current sales window. Process refunds as their own events rather than only inside the loop over today's completed orders.
- Track refund ID, status, amount and source links durably. Support partial/multiple refunds and distinguish money-only refunds from item returns and stock movements.
- Confirm the Fourth-approved refund/void representation before changing production output. The published POS reference requires positive numbers for non-void transaction types, so the existing negative `TENDER` rows are not assumed compliant. Do not invent tender codes or duplicate original sales to carry a later refund.
- Record the agreed refund trading-date policy and correction semantics, preserving both original-sale and refund timestamps.

### Date implementation

- Use a validated named store timezone and configurable local business-day cutover rather than a fixed UTC offset/hard-coded 04:00 policy.
- Construct consecutive local day boundaries and convert each independently to UTC. Use half-open internal windows and filter any inclusive source boundary duplicates.
- Separate the fiscal trading date from the event's calendar date. Emit POS timestamps in local store time; serialize workforce timestamps according to its selected contract.
- Preserve source offsets/instants and define handling of ambiguous/nonexistent local times. Do not reuse the sales cutover as an assumed workforce/payroll boundary.
- Review Quartz timezone and missed-run catch-up so server timezone/DST does not change which period runs.
- Persist the last completed acquisition window per store and recover missed windows without re-uploading accepted periods. Separate scheduled work, preview and approved backfill. Test the refund polling horizon and what happens when a refund older than that horizon is discovered. Confirm currency/minor-unit handling against the store currency rather than assuming all supported currencies are GBP.

### Verification / done when

- Refund cases: completed, pending then completed, failed/rejected, partial, repeated processing, old-order refund and refund-only day.
- Date cases: Europe/London winter/summer, 29 March 2026 and 25 October 2026 DST transitions, overnight trading, exact cutover, different store zones and delayed jobs.
- No gaps or double counting at adjacent windows; financial and workforce outputs match the agreed local dates and times.

Main touchpoints: `RefundsService`, order/payment retrieval, refund row generation/ledger, `DateTimeHelper`, store timezone configuration and worker scheduling.

## Execution order and final verification

Start by creating the offline readiness fixtures/report, then fix mappings and sales generation (Fixes 1 and 6). Complete the shared workforce source/event model and separate serializers (Fixes 2 and 5), then prove response handling, late changes, refunds and dates (Fixes 3, 4 and 7). These can be separate commits without waiting for live credentials. The detailed fixes remain numbered against the original review for traceability.

Do not put optional employee synchronization, a new operational dashboard or broad HR/payroll functionality on the critical path. Reuse existing configuration, run/event logs and test infrastructure. Durable identity/outcome tracking is still required where replay could duplicate clocks or refunds.

The final checks are:

1. **Local regression gate:** build and default tests pass after each fix. Use deterministic fake HTTP fixtures for Fourth responses, including partial/async processing. Migration tests cover upgrading populated databases and isolation between integrations.
2. **Replay gate:** run the existing read-only Square sandbox replays. Update expected assertions to the approved contract: one timecard may now produce several clock/break events, and historical pending refunds must not be treated as completed money movements. Preserve old artifacts as historical evidence, not the correctness oracle.
3. **Generate-only worker gate:** exercise actual DB configuration, event logging and outbox behaviour without Fourth uploads. Inspect identifiers, totals, pending/error outcomes, replay safety and process restart behaviour.
4. **Fourth test gate:** after authorisation, test one store/day for sales and reconcile figures in the receiving module. Certify T&A separately: 5b payroll preview, 5c payroll preview and Labour Productivity actuals where the combined setup is claimed, and 5d Labour Productivity actuals. Include partial rejection and a corrected/late clock. Do not run payroll. A passed feed does not release any other feed.
5. **Release preparation:** review additive SQL migrations and backfill report; back up the target database; record previous binaries/configuration and the chosen contracts. Require confirmed mappings, secured credentials and working alert delivery before enabling a route.
6. **Deployment gate:** deploy the admin and current Square worker with uploads off. Verify migration history, deployed commit/binary hashes and effective non-secret configuration. Enable only the approved pilot route/store, reconcile its first complete period, then expand deliberately.
7. **Rollback:** disable affected uploads and stop new dispatches first. Preserve outbox states, acknowledgements and payloads; never reset a ledger or replay accepted batches as part of rollback. Use backward-compatible schema changes so application rollback does not require deleting new data.

Suggested local commands, with external credential-dependent tests kept explicit:

```powershell
dotnet build service.pipeline.fourth.com.sln --no-restore /nodeReuse:false
dotnet test service.pipeline.fourth.com.sln --no-build --logger "console;verbosity=minimal"
dotnet list service.pipeline.fourth.com.sln package --vulnerable --include-transitive
dotnet test tests.domain.pipelines.fourth.com/tests.domain.pipelines.fourth.com.csproj --no-build --filter "FullyQualifiedName~SquareSandboxReplayTests.ReplayPaymentRefundSandboxSeed_ThenVerifyTenderAndRefundCoverage" --logger "console;verbosity=detailed"
```

## Completion checklist

- [ ] Square source-to-target matrix implemented, including explicit external mappings.
- [ ] Offline harness generates independently validated payloads and full request fixtures per path.
- [ ] Each path has an honest readiness result; no missing implementation is labelled merely awaiting credentials.
- [ ] 0. Current contracts pinned; approved customer route/credentials recorded before external use.
- [x] 1. Configured per-store sales/revenue-centre/workforce mappings wired through exports and audit records. Unsupported category mappings fail explicitly; no synthetic fallback.
- [ ] 2. 5b, 5c and 5d each pass their own vendor-contract fixtures.
- [ ] 3. Partial, pending and ambiguous outcomes are represented accurately.
- [ ] 4. Late changes, restart and duplicate-safe recovery are proven.
- [ ] 5. Employee identity and break/payable-time rules are verified.
- [ ] 6. Sales financial totals and CSV structure reconcile.
- [ ] 7. Refund lifecycle and DST-aware date boundaries are covered.
- [ ] Fourth test imports verified in the receiving modules.
- [ ] Deployment, alerts, pilot reconciliation and rollback reviewed.

## Development log — 18 November 2026

- POS operator review: added a tenant-scoped claim/details view and an administrator-only, anti-forgery-protected append-only review form. A review identifies the signed-in operator, Fourth reference, evidence, UTC timestamp and sequential revision. Stale/repeated edits are rejected and recent in-flight claims cannot be reviewed. Review does not change delivery or permit resend. SQL Server migration `20261118131851_PosSalesReconciliation` generated, not applied. Corrected-payload dispatch still requires the Fourth correction contract and a separately scoped approval path.

- POS dispatch ledger: generated additive SQL Server migration `20261118131408_PosSalesSubmissionLedger` (not applied). A worker atomically claims one full local trading day per store before any POS Gateway request. Unique store/day and brand/Square-location/day keys hold duplicates, including after restart or a mapping/hash change. The claim records the exact transmitted bytes' hash, scope and filenames, and preserves receipt/rejected/unknown results. Unfinished claims and overlapping historical upload records hold for reconciliation. No operator replay, correction revision, or Fourth acceptance was added in this slice; do not delete a claim to force a resend.
- POS overlap follow-up: claims are serialized per brand in SQL Server, and a prior UTC dispatch window holds later overlapping claims for the same physical store or brand/Square location, even if the local trading date or mapping changed. Exact adjoining windows are not overlaps. This is a duplicate-send safeguard, not a vendor correction protocol.
- Sales comparison evidence: generate-only runs that match prior dispatch history log `PriorDispatchCompared`. A held dispatch preserves the candidate CSV as a `Held` run and logs the comparison in `DispatchHeld`. The event records supported byte-hash and row-count comparisons, distinguishes mismatched windows and unverified historical bytes, and omits prior details if the store changed tenants. A byte change does not by itself prove a financial correction; no comparison permits automatic resend. The raw run and event logs require a platform administrator; the POS submission ledger retains tenant-scoped views.
- Discount reconciliation: export each `DISC_ITEM` from [Square's line allocation](https://developer.squareup.com/reference/square/objects/OrderLineItemAppliedDiscount), not the order-wide amount. Compare the allocation sums to any supplied line, discount and order totals. Missing amounts, unknown/duplicate references and mismatches stop CSV generation. Offline CSV round-trip tests cover one discount spanning two items and failure cases; this does not establish full sales reconciliation or Fourth acceptance.
- Tender reconciliation: the worker resolves explicitly linked Square payments even if they were created before the order's trading window. Per check, it compares emitted CSV tender amounts, currency and method to the source tender set and checks the account location, order, completion status, amount and any reported tender tip against linked payment data. It logs a bounded `TenderReconciled` result; an unreconciled candidate cannot claim a POS dispatch. Exact legacy tender records without a v2 payment link are reported separately. Refund-shaped CSV rows still cannot be uploaded without Fourth approval. This verifies tender evidence, not full item/service-charge or receiving-module reconciliation.
- Sales detail reconciliation: the worker parses the candidate CSV and checks item and discount amounts by Square line ID, service charges and tips per check, and close amounts excluding service charges. It logs `SalesDetailsReconciled`; mismatches hold dispatch. Untaxed, undiscounted charged modifiers can be split when Square's reported modifier total matches the quantities and unit price, and the parent line total reconciles exactly. The split reduces the parent price paid by the same amount, preserving the check total. Square catalog modifier IDs supply distinct PLUs; free and zero-quantity selections are handled explicitly. Taxed, discounted, and otherwise ambiguous charged modifiers remain preview-only until the [separate paid and tax values Fourth requires](https://developer.fourth.com/en-gb/docs/pos-gateway/guide) can be verified. No local check establishes receiving-module acceptance.

- POS transport slice: the worker calls a dedicated password-grant `/token` and bearer multipart `/api/files` client scoped to an explicitly enabled store connection and confirmed site code. Fourth's public definition specifies the filename and media type but does not name the multipart form part; the client uses `file` pending vendor confirmation. Fake HTTP tests cover the request bytes, matching file receipt, explicit rejection, malformed/ambiguous responses and no automatic retry. `FileReceived` is delivery evidence only. Sales CSV uses invariant culture and quotes all fields. Keep the switches off until the durable submission ledger and Fourth acceptance are ready.

- Scheduled POS sales and the authorised portal test CSV now use the Square location's named zone and a configurable local cutover. The worker selects the last closed trading day and applies half-open UTC order/refund windows. CSV sale rows use the check's trading date, with known open and tender timestamps rendered locally; rows without a separate source timestamp use close time. Refund rows use the local trading date of Square's update timestamp provisionally. The fixed-offset T&A window, Quartz catch-up and the durable ledger are unchanged.

- Refund slice: Square now reads completed refunds by update window, fetches missing linked payments by ID and generates refund-only days without replaying the original sale. Refund identity stays stable across reruns; the candidate trading date currently uses Square's update timestamp in UTC, pending the store-local trading-date policy. The scheduled worker refuses to upload files containing the provisional negative refund rows until Fourth confirms the format. This does not implement a durable acceptance ledger or prove that updates reflect the exact instant of completion.
- Refund intake follow-up: per-store, default-off source tracking records observed refunds under a brand/merchant/location checkpoint. It scans successive bounded update windows and rechecks up to 50 stored pending IDs via Square's [Get payment refund](https://developer.squareup.com/reference/square/refunds-api/get-payment-refund), including when there is no new window to scan. Terminal status conflicts hold for investigation; retries do not count a completion twice. First completion observed is an audit time, not Square's exact settlement time or a Fourth trading-date decision. Migration `20261118150537_SquareRefundIntake` was generated, not applied. This does not add delivery, capture older pending IDs that were never observed, or authorise a vendor correction.
- Sales outage recovery: opt-in generation-only recovery uses exact completed-window run records as acquisition evidence and samples missed closed trading dates within a bounded store-specific lookback. It checks dispatch history first, preserves local DST boundaries, and never claims or uploads a recovered preview. Unattempted dates take priority over failed previews. The normal newest-day path remains separate. This is not a vendor-approved backfill or correction protocol.
- UK scheduling follow-up: Quartz interprets the nightly pipeline cron in Europe/London, not in the host timezone. An in-memory misfire runs once; downtime still relies on the existing preview-only recovery for older windows. Worker and portal share strict store-cutover resolution; the portal uses one request-start instant and refuses days still open for the store. Tests join the actual Quartz schedule to the sales clock on both UK DST transitions. No upload or correction gate changed.
- POS dispatch now also checks the nearest ledgered trading days before and after a candidate against its current store clock. A later cutover can skip trading hours without overlapping a prior claim; `TradingWindowChanged` holds that case even if some dates have no dispatch. Ordinary London DST does not trip the hold. Evidence uses the existing ledger, so legacy-only receipts without a reliable store-local trading date still only protect actual overlapping UTC windows. The hold does not prevent offline preview or authorise a correction.
- Square sales acquisition now has offline HTTP-level coverage for both London DST transitions: even if Square returns the upper boundary, closed orders and completed refunds land only in the next window. Order search continues through an empty page with a cursor and rejects provider errors or repeated cursors instead of producing incomplete totals. Acquisition rejects orders outside the selected location or completed state. This does not approve refund delivery.
- Tender reconciliation now also checks from Square Payments back to each exported completed order. If an observed completed payment is missing a matching tender link, the normal payload policy holds delivery even when the CSV matches the Order response. Payments for orders outside the export and unfinished payments do not trigger this additional check. No links are inferred for legacy tenders.
- Check balance: the POS readiness gate compares the emitted closing amount plus separate service-charge and tip rows to the original Square tender total, excluding refunds from this comparison. [Square apportions some service charges into line totals](https://developer.squareup.com/docs/orders-api/service-charges); those checks remain preview-only to avoid counting the charge twice. This does not verify the receiving module or release the refund-format gate.
- Independent Square order evidence: a missing or invalid order total holds the file. For an untipped check the emitted closing amount plus separate charges must match Square's order total even when it already matches the tender total. Where Square reports an order tip total, it must match the tender/payment tip breakdown. This does not assert whether every tipped Square channel includes tips in the order total; keep that comparison separate until verified with channel-specific samples.
- Square location binding: the scoped OAuth probe requires the exact mapped location to be active and to belong to the recorded seller. Scheduled sales rejects ambiguous active mappings and does not resolve a Fourth upload connection without a production OAuth binding and matching active Square location. An inactive location can still supply historical data in Square, so a preview is not evidence that a location is eligible for live delivery. No migration or vendor request is needed for the regression tests.
- Local refund preview now requires one completed original Square payment with a verified location and order. Square can create a separate return order ([Square refund guide](https://developer.squareup.com/docs/payments-api/refund-payments)), so the refund's order ID is not an original-sale fallback. Conflicting copies, unlinked and cross-method refunds stop the export for review. Exact duplicates still produce a single preview row. This does not approve a refund format or change Fourth delivery gates.

- First sales slice: unit list price no longer multiplies quantity or includes separately emitted modifiers. Tips and service charges use `TenderAmount`; `TAB_CLOSE` populates check-level paid/tender/tax totals excluding those charges and later refunds. The fixture checks original tenders, charge rows and close totals after CSV serialization.
- This is an offline slice for completed paid orders. Review VAT-inclusive list prices, modifier/discount allocation, unpaid/partially paid service charges, refund lifecycle, trading-day handling and Fourth-side acceptance before enablement.

## Development log — 5 November 2026

- Added a validated immutable sales destination context. Sales generation now requires explicit confirmation, a sales site code and a revenue centre code/description; UnitId can be blank. Every generated row receives the same resolved destination.
- Worker and admin export paths use the new context. Each store gets its own dataset; mixed-location generation is rejected.
- Added independent workforce location persistence and admin editing. No existing codes are automatically copied; missing/inactive workforce mappings produce `SkippedNotConfigured` rather than guessed XML destinations. Workforce audit records use the workforce code, not sales UnitId/site code.
- Mapping admin reads/writes are scoped to the current customer's brands, with explicit Administrator access. Tests cover forged cross-customer reads/writes, mapping updates, leading zeroes, CSV serialization and migration/model consistency.
- Added migration `20261105112744_ConfirmedFourthStoreMappings` and generated an idempotent SQL script locally. Migration and deployment are intentionally pending. Existing sales configurations will require explicit review/confirmation after upgrade.
- Verification: full solution build passed (13 warnings, zero errors); default suite passed with 106 domain tests plus one POS test. Live/explicit tests were not executed. There are 23 new mapping/admin regression tests, and the existing full sales fixture now asserts destination mapping on every row type.
- Source/financial correctness, API-specific serializers, acceptance parsing and late-change recovery remain open. This slice does not certify any Fourth API path as ready offline or live.
- Test restore surfaced NuGet security warnings for the existing transitive `System.Security.Cryptography.Pkcs` 10.0.0 dependency. Dependency remediation remains a pre-release follow-up; mapping tests do not clear these advisories. See [Microsoft's advisory](https://github.com/dotnet/runtime/security/advisories/GHSA-846f-f764-76mx).

The eventual handoff remains a per-path offline readiness report and reproducible Fourth payload bundle. Once credentials arrive, run connection checks and the Fourth test gate with the same production code and validated payload generation. Completed mapping work alone does not establish that the integration is ready offline or accepted by Fourth.
