# CloudVault

Student document management built with ASP.NET Core 8 MVC, EF Core (SQL Server), ASP.NET Identity and Azure Blob Storage.

## Features
* Register with email confirmation, login with lockout, password reset
* Upload PDF / DOCX / PNG / JPG (type, size, signature and quota checks), background malware-scan hook
* Favourites, search, categories, recycle bin (auto-purged after 30 days), recently viewed
* Version history: upload new versions, download or restore earlier ones
* Sharing with view/download permission and expiry; submit assignments to faculty; feedback and comment threads
* Notifications (bell and email), admin dashboard with usage charts, dark mode
* Distributed processing: database-backed job queue, several worker processes, priority, retry with backoff, heartbeats, recovery of jobs from dead workers, idempotent jobs, job history and an admin job monitor (`/Jobs`)
* Admin tools (Phase 7): user management (search, filter, activate / deactivate, role, quota), storage statistics, job health numbers, backup and restore of the database and all documents, load-test tool and test accounts
* `/health` endpoint, Application Insights when configured

## Run locally
Web app: `dotnet run`. Extra worker processes (optional): `dotnet run --project CloudVault.Worker`.
See `FIRST_RUN.md`. Without SMTP settings, confirmation and reset links are written to the console log.

## Load test
See `LOAD_TEST.md`: `dotnet run --project CloudVault.LoadTest -- --users 20 --uploads 5` (accounts are created under Admin > Load test; start the app with `--LoadTest:Enabled=true`).

## Tests
    dotnet test CloudVault.Tests

Covers the access rule (owner, share, expiry, view-only, deleted, unfinished), quota, version replace/restore,
file signatures and the scanner hook, plus the Phase 7 rules (storage percentages and quota limits, paging, job statistics and percentiles, backup file-name and path safety, retention and schedule).

## Deploy
See `DEPLOY.md` for Azure deployment, backups and monitoring.
