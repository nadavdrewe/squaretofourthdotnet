# Repository and deployment verification

Audit date: 2026-11-04 (Europe/London).

## Repository locations

The canonical GitHub checkout is `C:\Code\updatedChucs`, on `master`, with this
project under `automatedFourthPipeline/service.pipeline.fourth.com`.
Its remote is https://github.com/nadavdrewe/squaretofourthdotnet.

The project directory also contains an older nested Git repository whose history
predates the monorepo import. Preserve that local history; publish project updates
from the canonical monorepo checkout. Do not force-push the nested repository's
root-layout history over the monorepo.

The audit found that the SAP discovery, assistant, guided choices, and one-time
customer invitations were already in GitHub. The outstanding source changes add
reusable, explicitly marked SAP demo workspaces, configuration validation, tests,
and related deployment/documentation updates.

## Configuration templates

Real `appsettings*.json`, publish profiles, credentials, generated output, and
release archives remain excluded by the monorepo's ignore rules. Credential-free
`appsettings.json.example` and `appsettings.Development.json.example` files preserve
the current configuration structure for the web and worker projects.

For a fresh checkout, copy each needed `.example` file to the corresponding name
without `.example`, then supply deployment credentials through the configured
environment or secret store. In particular, the SAP deployment script expects an
`appsettings.json` in its release archive. The demo phrase in the web example is
the documented public demo value, not a customer invitation or production secret.
The optional assistant is disabled in the template; production settings are
managed separately and were not copied into the repository.

## Verification completed

- Full .NET 10 solution build: succeeded, zero warnings and zero errors.
- Default automated tests: 84 passed and one skipped. Explicit live/seed tests
  were not run; this audit did not create customer workspaces or send data to Fourth.
- Changed source and configuration templates: checked for credential patterns;
  no live credential values found. Git whitespace checks passed.
- Both public hosts completed HTTPS requests with certificate verification enabled.
- Both `/health/ready` endpoints returned HTTP 200.
- Fourth onboarding and SAP customer requirements pages returned HTTP 200.
- Anonymous OAuth-start and SAP-admin requests led to their sign-in screens.
- Twelve public CSS, JavaScript, and branding assets on `squaresap.store` matched
  the working directory byte for byte using SHA-256:
  `sap.css`, `sap-assistant.css`, `sap-form-v3.css`, `sap-final.css`,
  `sap-landing-v2.css`, `sap-polish.css`, `sap.js`, `square-fourth.css`,
  `sap.svg`, `square-official.png`, `square-black.png`, and `fourth-blue.png`.

## Direct server verification

Completed with the server key supplied by the operator. No private key or live
configuration was added to Git. A temporary restricted-permission key copy was
used because OpenSSH rejected the inherited permissions on the Downloads file.

- IIS site `SquareToFourth` and its application pool were started. Its active
  path is `C:\inetpub\wwwroot\SquareToFourth`; both public domains route to it.
- The Square worker service points to
  `C:\Services\SquareToFourthWorker\squareservice.pipeline.fourth.com.exe`.
- Downloaded binaries and portable PDBs directly from those deployment paths.
  All 13 application assembly/PDB pairs had matching CodeView/PDB identifiers.
  All 520 source-document checksums matched the committed working files exactly:
  371 unique source/view files, zero differences and zero unresolved documents.
  Generated `obj` documents were excluded from the source-file comparison.
- Web assembly coverage: credentials (1), Fourth client (11), data models (31),
  domain (92), shared models (3), Square client (12), and web source/views (215).
- Worker coverage: Fourth client (11), data models (31), domain (92), shared
  models (3), Square client (12), and worker source (6).
- The deployed web build includes the reusable demo-access model and logic.
  Its older embedded Git revision identifies the commit present when it was
  built; source checksums establish that the later changes are included.
- All 24 repository EF migrations are applied, through
  `20260802231248_CustomerOnboardingInvites`. The three SAP tables' columns,
  primary keys, two additional indexes, three check constraints and two foreign
  keys match `sap-discovery.sql`.
- The worker's cryptography XML assembly reports version `10.0.10`.
- No relevant application errors were found in the last 24 hours.

Deployed web assembly SHA-256:

`1F7C8164B0B6B09C31799D7866AF20742086077E3B35DD637DD43FC8D106D2C2`

Deployed worker assembly SHA-256:

`64EC5695E466EE85632A2C0255F044D409C66C73021C2468937084057B24BAA6`

The locally retained `sap-20260920-16` archive is an older artifact, not the active
web deployment. The six-file discrepancy found when inspecting that archive was
resolved by checking the actual deployed symbols; it was not production drift.

## Runtime findings

These are configuration/service findings, not source differences:

- `SquareToFourthWorker` is stopped, although its start mode is Automatic.
  `FourthRevel` is running. The audit did not start or stop either service.
- Both Fourth upload flags and the Square worker's startup-run flag are false.
- There are no active Square OAuth applications in the database; completing a
  new real Square consent flow requires an application to be configured.
- SAP demo access and the optional assistant are enabled in production. An
  assistant API key is configured; its value was not displayed or copied.
- Both public certificates validate: `squaretofourth.store` expires on
  2026-12-15 and `squaresap.store` on 2026-12-16.
- The WACS renewal task is Ready, but its last run on 2026-11-04 recorded result
  `4294967295` (non-zero). Its next run is scheduled. Current certificate validity
  does not establish that the next automatic renewal will succeed.

This audit updated repository content only. It did not redeploy production,
change configuration, run migrations, create workspaces, or submit sales data.
