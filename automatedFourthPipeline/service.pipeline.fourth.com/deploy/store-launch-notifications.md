# Store launch emails

`Stores.PlannedGoLiveDate` is the planned local cutover date, not a delivery switch.
After the StorePlannedGoLiveDate migration, use `bbagel-store-launches.sql` in a
transaction with the approved JSON as parameter `@plan` to initialise B Bagel's
eight dates. For any reschedule, update both the store record and notification
file: the existing worker still reads its schedule from the file.

Deploy the worker containing StoreLaunchMonitor and copy bbagel-store-launches.json
to store-launches.json beside its executable on the production Windows service only.
The file is optional and read every five minutes. Keep one entry per launch.
Use production Brand, Integration and Square Location IDs, not the QA mirror.
Check PipelineAlerts:Enabled, recipient and the protected AlertOutbox directory.
Preserve the outbox across rollbacks. Do not start a second worker.

At or after 08:00 Europe/London on Date the monitor emails a planned launch
reminder even if the mapping is disabled. It catches up after downtime.
It then looks for a positive row count and a FileReceived receipt for that
brand, integration, location and production destination with trading date
on or after Date. This is not proof of import or a way to distinguish test
transactions made after launch. The monitor never enables delivery or submits files.
Each stage has a separate SMTP receipt. Changing Date creates a new launch.
Removing the file stops new checks, not previously queued SMTP retries.
