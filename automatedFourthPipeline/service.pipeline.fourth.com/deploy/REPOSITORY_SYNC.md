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
The optional assistant remains disabled until configured on the server.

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

## Binary verification limitation

Direct server inspection could not authenticate: `173.212.231.129` now offers only
SSH public-key authentication. The available local key was rejected. A current
authorized server identity is required to compare the active IIS web assembly,
worker assemblies, deployed settings, and migration state.

The retained local release `C:\Code\updatedChucs\.deploy\sap-20260920-16` was
inspected as supporting evidence only; it does not establish which binary is
currently loaded by IIS. Its web assembly SHA-256 is:

`8793A9360988D1D3EB02A027EAF3071C62087B7C5DDF91EAB2384CCB48373F0B`

Its portable PDB matches 208 current web source/view files exactly. Six files
differ, and that build does not contain `SapDemoAccessOptions`: the retained build
predates the newer demo-access changes. Therefore the public asset comparison
must not be reported as proof that all current server-side source is deployed.
This audit changes repository content only; it does not redeploy production.
