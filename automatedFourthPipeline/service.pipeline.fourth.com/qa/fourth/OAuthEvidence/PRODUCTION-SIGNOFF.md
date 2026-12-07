# Production Square OAuth pilot — 19 November 2026

Scope: Pipeline.London. Brand 2 is the recovery pilot; brand 3 is the independent fresh-onboarding pilot for the same seller. Evidence for one does not certify the other. This is sales OAuth, not workforce consent or Fourth acceptance.

### Final test handoff

- The signed-out production connection page now explains that dashboard sign-in alone is insufficient. The public page was verified after the portal release and app-pool recycle.
- A final production sales-only code was prepared for brand 3, expiring 21 November at 12:40:44 UTC. At the most recent SQL check it was unredeemed, with no active credential or backup for this integration. Do not issue a replacement while this attempt is in progress.
- The customer enters the code, signs in on Square in the same tab, checks the business and permissions, then approves. The expected return page is **Square connected**. If interrupted, the operator checks Merchant status before reissuing; code redemption alone is not consent.
- After callback, verify brand 3 against its latest invitation, exact seller/app and consent timestamp; verify scopes, encrypted pair, matching backup, then refresh and read sales. The updated verification tool is staged and launch-checked, not yet passed against brand 3.
- The worker was restarted with only brands 2 and 3 in its Production renewal allowlist. Both startup checks were observed. Windows service start type is now Automatic, with sales scheduling and Fourth delivery disabled. No Windows reboot or due scheduler exchange is claimed.

| Check | Evidence | Status |
| --- | --- | --- |
| Existing merchant refresh | At 01:42 London the server exchanged the stored refresh token; grant verification matched the original app and merchant. UK sales reads succeeded on both test locations. | Passed for the existing grant |
| Backup persistence | The encrypted primary and backup matched after refresh, and their renewal timestamps advanced together. | Passed for persistence; not a restore test |
| Worker schedule isolation | The hash-verified pilot worker was started by Windows Service Control Manager as LocalSystem, with sales scheduling and upload disabled and production OAuth restricted to brand 2. SQL showed zero enabled gateway connections before startup. A new worker log row reported the scheduled renewal as NotDue for brand 2. The service was then stopped and its previous binary path restored. | Scheduler invocation passed; no token exchange was due |
| Fresh customer journey | Brand 3, credential 7: final invitation redeemed 12:43:44 UTC; callback stored the verified production grant at 12:44:05. Scope set exactly matched the five sales reads. At 12:45:37 an explicit server-side refresh returned RefreshAndGrantVerified; consent timestamp unchanged, backup timestamp advanced and encrypted pairs matched before and after. Both UK sites returned the same closed-day counts before and after renewal: 238/239 completed payments, 108/108 completed refunds and 294/295 completed order records. No Fourth routes enabled. | Passed, including manual refresh and post-refresh reads |
| Restore | Approved live loss drill at 12:26 UTC: only brand 2 primary credential 3 was removed. The admin recovery action exchanged the backup refresh token and verified the seller and scopes. It created credential 4 and a matching encrypted backup; success audit 4798. The recovered grant read 238 and 239 completed payments, 108 completed refunds per site, and 294 and 295 completed order records for the closed 18 November trading day. | Passed for the isolated production merchant |
| Unattended token exchange | The renewal-only service is running with persistent key access. For the unchanged 19 Nov 01:42 UTC exchange, the seven-day rule with a twelve-hour lead makes the grant eligible on 25 Nov at 13:42 UTC. The first scheduled sweep thereafter is **25 Nov 2026 at 18:17 UTC**. A manual refresh, restore or fresh consent changes this projection. Check for an actual exchange, updated matching backup and successful reads. | Open; projected time is not execution evidence |

Do not record invitation codes, passwords, authorization codes, raw access/refresh tokens, or key material in this evidence file. A successful NotDue check does not exercise key access or demonstrate that a grant was refreshed.

The above 01:42-based unattended projection is superseded by the recovery exchange at 12:26:27 UTC. For brand 2's recovered grant, if unchanged, the next due scheduled sweep is 26 November 2026 at 06:17 UTC. No due exchange is claimed here.

The final customer test completed as recorded in the fresh customer journey row. A natural scheduled exchange remains open; neither callback persistence nor an explicit worker refresh is evidence that a scheduled exchange occurred.

### Worker key provisioning (verified on the production pilot host)

On 19 November the one-time provisioner ran as LocalSystem, created the CurrentUser DPAPI envelope and verified a byte-for-byte round trip from disk. Its temporary task was removed. The file ACL permits only SYSTEM and Administrators. The service was switched to the updated renewal-only binary and left running (start type Manual); its fresh startup check returned NotDue for brand 2. This supersedes the earlier stopped-service snapshot above. It does not prove a due exchange, automatic restart after reboot, or recoverability on another host. Fourth delivery remains disabled. The portal also verified the existing app, seller, sales permissions and UK/GBP location with Square at 12:17 UTC.

The updated worker can read a Windows DPAPI **CurrentUser** envelope from
`%ProgramFiles%\SquareToFourth\WorkerSecrets\oauth-ring.dpapi` when started by the Windows Service Control Manager. Provision it as the actual service identity, not as the signed-in administrator. Restrict the directory to that identity and administrators before creating the file. The envelope contains only the existing active Square storage key ID and its versioned key variables; retain any older key versions still needed for reads. Do not store an unprotected intermediate file or substitute machine-wide environment variables. This file is for host provisioning, not a portable disaster-recovery backup.

The worker rejects unexpected variables, malformed keys, a missing active key version and conflicts with its existing process values. An absent file preserves the pre-existing environment-based deployment path. Local parser tests do not prove the service identity can unprotect the file or refresh a production grant.
