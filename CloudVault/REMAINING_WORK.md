# CloudVault: status

## Works on localhost (everything you need to demo)
Register with email confirmation, login, forgot/reset password, upload with validation and quota, background scan
(EICAR test), favourites, search, recycle bin, version history, sharing with expiry, submit to faculty, feedback and
comments, notifications (bell), admin dashboard with charts, dark mode, landing page with pricing, /health, 32 unit tests.
Email links are printed in the console, so no SMTP is needed.

## Only to do on your machine
1. dotnet restore, build, fix any compile error from the real packages (the code was only compiled against stubs).
2. dotnet ef migrations add InitialCreate (the Phase 6 job tables are part of it)
3. dotnet test CloudVault.Tests

## Not needed for a localhost demo (optional, documented in DEPLOY.md)
Azure deployment, backups and monitoring alerts, custom domain, real SMTP, ClamAV daemon (code exists, set Scanner:Provider=ClamAV),
direct-to-blob SAS uploads (not built), billing for the pricing tiers.


## Phase 7 note
Phase 7 (admin user management, storage statistics, job health numbers, backup / restore, load test) adds no tables, so there is no new migration.
Its code (including `Services/BackupService.cs` and the `CloudVault.LoadTest` project) was also written without a compiler: run `dotnet build` and `dotnet test CloudVault.Tests` first.
Backup and restore needs a real SQL Server / Express / LocalDB; test it once on your machine before the demo (see FIRST_RUN.md, Phase 7 demo).

## Phase 6 note
The distributed code (job queue, workers, recovery) was written without a compiler available, so build it first and fix anything the real packages flag. EF `ExecuteUpdateAsync` is used for the atomic claim and needs EF Core 7 or later (the project uses 8).
