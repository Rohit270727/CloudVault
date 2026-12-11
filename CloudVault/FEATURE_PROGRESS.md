# CloudVault: feature roadmap (step by step)

| Phase | Scope | Status |
|---|---|---|
| 1 | A: user profile, change password, admin activate/deactivate | Done |
| 2 | B: rename UI, tags, advanced search/filters, bulk upload, inline preview | Done |
| 3 | C: revoke sharing (UI polish), download history, share-access audit log | Done |
| 4 | D: integrity verification (SHA-256), duplicate detection | Done |
| 5 | E + F: deadlines, late tracking, status dashboard, reminders, failed-upload/processing notifications | Done |
| 6 | Distributed: ProcessingJob table, multiple workers, retry, recovery, priority, idempotency, job history, worker monitor | Done |
| 7 | G + cloud: admin user mgmt, storage stats, job/worker monitoring, backup/restore, load test | Done |

## Phase 1 notes
After pulling this phase run a new migration (model gained Department, IsActive, DeactivatedAt):

    dotnet ef migrations add AddUserProfileAndActive
    dotnet ef database update   # or just run the app, it migrates on start

## Phase 2 notes
Document gained a `Tags` column, so add a migration (or recreate InitialCreate if you have not applied it yet):

    dotnet ef migrations add AddDocumentTags

New setting: `Storage:MaxBatchFiles` (default 10) caps files per upload; request-size limits scale with it.

## Phase 3 notes
New table `DocumentAccessLogs`, so add a migration (or recreate InitialCreate if not yet applied):

    dotnet ef migrations add AddDocumentAccessLog

* Per-document page `Documents/History/{id}` (owner only): download history and share audit log.
* Share page shows Active/Expired per recipient, how often they opened it, Revoke, and Revoke all.
* Revoking tells the recipient with a notification.

## Phase 4 notes
New columns (Document.ContentHash / IntegrityCheckedAt / IntegrityOk, DocumentVersion.ContentHash), so add a migration:

    dotnet ef migrations add AddIntegrityHashes

* Every new upload and new version is fingerprinted with SHA-256 (class `FileHash`, `Services/IntegrityService.cs`).
* Duplicates (same content) are skipped on upload unless "Upload even if identical" is ticked; existing duplicates are listed on `Documents/Integrity`.
* Verify re-reads the stored file and compares; files uploaded before this phase get their current content recorded as the baseline on first verify.
* To demo a failure: stop the app, change one byte of a file in `App_Data/uploads`, then click Verify.

## Phase 5 notes
New tables `Assignments` and `AssignmentReminders`, new columns `Submissions.AssignmentId` / `IsLate`, so add a migration:

    dotnet ef migrations add AddAssignments

* Faculty create assignments (title, description, deadline) at `/Assignments`; students are notified in-app.
* Students submit against an assignment (from `/Assignments` or the document's Submit page). Late submissions are allowed but flagged with how late.
* Status dashboards: student (To do / Overdue / Awaiting review / Needs changes / Reviewed) and faculty (per assignment counts, who has not submitted).
* `DeadlineReminderWorker` runs every `Reminders:IntervalMinutes` (15) and reminds students who have not submitted once, `Reminders:HoursBefore` (24) before the deadline. The unique (assignment, student) row is the idempotency guard.
* Notifications: upload ready (in-app only), upload failed / interrupted (with a hint to re-upload), rejected by scanner (existing).
* Demo the reminder quickly: create an assignment due in about 1 hour, wait for the next run (about 15 minutes, or set `Reminders:IntervalMinutes` to 1) and check the bell of a student account.
* Old submissions made before this phase have no assignment and no late flag.

## Phase 6 notes (distributed processing)
New tables `ProcessingJobs`, `JobHistory`, `WorkerNodes`, so add a migration:

    dotnet ef migrations add AddJobQueue

**What changed.** The in-memory upload queue (a `Channel` inside the web process) is gone. Uploading a file now saves the `Document` and a
`ProcessingJob` row in one transaction; any number of worker loops, in any number of processes, claim jobs from that table.

| Requirement | How it works | Where |
|---|---|---|
| Database job queue | `ProcessingJobs` table; the claim is `UPDATE ... SET Status=Running WHERE Id=@id AND Status=Queued`, so only one worker gets "1 row affected" | `Services/JobQueue.cs` |
| Multiple workers | `Jobs:Workers` loops inside the web app (default 2) **and** stand-alone worker processes (`CloudVault.Worker`) | `Services/JobWorkerHost.cs`, `CloudVault.Worker/` |
| Priority | Small files first: <=1 MB High (10), <=5 MB Normal (5), larger Low (1). Claim order = priority desc, then oldest. Admin can change a waiting job's priority | `JobRules.PriorityForUpload`, `ClaimNextAsync` |
| Retry | Failed attempt => back to Queued with exponential backoff (10 s, 20 s, 40 s, max 10 min), up to `Jobs:MaxAttempts` (3). Then the job is Failed, the document is marked Failed and the owner is notified | `JobQueue.FailAsync`, `JobRules.Backoff` |
| Heartbeat | Every `Jobs:HeartbeatSeconds` (5) each worker updates `WorkerNodes.LastHeartbeat` and the heartbeat of the job it runs | `JobWorkerHost.HeartbeatLoopAsync` |
| Recovery from a dead worker | Every process runs a recovery loop: a Running job with no heartbeat for `Jobs:StaleSeconds` (30) goes back to Queued (or Failed if no attempts are left); silent workers are marked Dead. Works even if only one worker survives, and on restart of a single process | `JobQueue.RecoverStaleAsync` |
| Idempotency | (1) unique `IdempotencyKey` (`upload:<stored file key>`): the same upload cannot be queued twice; (2) the handler does nothing if the document is no longer Processing; (3) the final state change is a conditional update, so only one worker notifies the user; (4) a worker that lost its job (it looked dead, then came back) gets 0 rows on completion and its result is discarded (fencing) | `UploadJobHandler`, `JobQueue.CompleteAsync` |
| Job history | `JobHistory` rows for Enqueued, Claimed, Retrying, Recovered, Released, Failed, Succeeded, LockLost, manual actions | `/Jobs/Details/{id}` |
| Monitoring | Admin page `/Jobs`: queue counts, workers (idle/busy/dead/stopped, last heartbeat, current job), job list, retry / cancel / prioritise | `Controllers/JobsController.cs` |

Graceful shutdown (Ctrl+C) returns a running job to the queue without using up an attempt. A hard kill is handled by the heartbeat timeout.

Settings (`appsettings.json`, section `Jobs`): `Workers`, `PollSeconds`, `HeartbeatSeconds`, `StaleSeconds`, `RecoverySeconds`, `MaxAttempts`, `BackoffSeconds`,
and `SimulatedDelaySeconds` (demo aid: each job sleeps that long so you have time to kill its worker).

Limits to know about: all worker processes must see the same staging folder (`Storage:TempPath`), so run them on one machine or on a shared drive;
with `Storage:Provider=Azure` the final storage is shared already. Clocks are compared as UTC on whichever machine runs the recovery loop, so keep machines roughly in sync.

## Phase 7 notes (admin, storage, backup, load test)
**No migration is needed:** Phase 7 adds no tables or columns. Keep your Phase 6 database (or create `InitialCreate` as before).

| Item | What was added | Where |
|---|---|---|
| 1. Admin user management | **Admin > Users**: search (name, email, department), filter by role and status (active, deactivated, locked, email not confirmed), paging. Per-user page with account details, last login, storage and quota bar, shares, submissions, recent activity. Actions: activate / deactivate (ends sessions at once), change role, lock / unlock, set storage quota (1 MB - 10 GB), end all sessions. Admins and your own account cannot be changed here. Every action is written to the activity log | `Controllers/UsersController.cs`, `Views/Users/` |
| 2. Storage statistics | **Admin > Storage**: total used (same rule as the quota check: documents + older versions), total quota given, quota still available, really stored (adds recycle bins), documents by state (ready, processing, failed, in bin), by category, disk free space (local storage), per-user table with quota bars, sort / search, CSV download | `Controllers/StorageController.cs`, `Views/Storage/` |
| 3. Job and worker monitoring | The Phase 6 monitor was checked against what is needed. **It already had:** queue counts by status, every worker with heartbeat, current job and done / failed counts, job list with filter, per-job history, retry / cancel / prioritise. **It lacked** failure rate, how long jobs wait and run, throughput, age of the oldest waiting job and how many workers are really alive. **Added:** a Health panel on `/Jobs` and a JSON endpoint `/Jobs/Stats` (also used by the load-test tool). Nothing else was added on purpose | `JobsController.SnapshotAsync`, `JobStatsRules`, `Views/Jobs/Index.cshtml` |
| 4. Backup and restore | **Admin > Backup and restore**: one zip holds a native SQL Server backup (`BACKUP DATABASE ... COPY_ONLY, CHECKSUM`), every stored document file including older versions, and a `manifest.json` with SHA-256 of each part. Create, download, upload, verify (re-checks every checksum), delete. Restore: typed confirmation, checksum verification (nothing is touched if it fails), schema check, automatic `prerestore` safety backup, workers pause and the site answers 503 during the restore, files put back, database restored, migrations applied. Optional automatic backups (`Backup:AutoIntervalHours`) with retention (`Backup:KeepLast`) | `Services/BackupService.cs`, `Controllers/BackupController.cs`, `Views/Backup/` |
| 5. Load testing | `CloudVault.LoadTest` console tool (N simultaneous students: sign in, browse, upload; percentile report; background-job statistics; PASS / FAIL exit code), plus **Admin > Load test** to create and remove test accounts (off unless `LoadTest:Enabled=true`). See `LOAD_TEST.md` | `CloudVault.LoadTest/`, `Controllers/LoadTestController.cs` |

New settings (`appsettings.json`): `Backup:Path` (default `App_Data/backups`), `Backup:SqlPath` (folder used to hand the `.bak` between SQL Server and the app, default = `Backup:Path`),
`Backup:KeepLast` (10), `Backup:AutoIntervalHours` (0 = off), `LoadTest:Enabled` (false).

Things to know:
* **SQL Server only.** Native backup does not exist on Azure SQL; the page says so and points to Azure's automated backups (DEPLOY.md section 4). It works with SQL Server, Express and LocalDB.
* The SQL Server **service account must be able to write to the backup folder** (LocalDB runs as you, so it just works). With SQL Server Express as a Windows service, set `Backup:SqlPath` to a folder that service can write and you can read.
* Restore targets the same server and database name as the running app. Stop separate `CloudVault.Worker` processes first.
* Files still waiting in the upload staging folder (documents in "Processing") are not stored yet, so they are not in a backup; the backup lists them as warnings.
* Backups are **not encrypted** (they hold password hashes and all documents). Keep the folder private.
* Like Phase 6, this code was written without a compiler available. Build it first (`dotnet build`) and fix anything the real packages flag.
