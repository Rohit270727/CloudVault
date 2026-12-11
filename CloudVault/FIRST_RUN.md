# CloudVault: run and demo on localhost

Needs the .NET 8 SDK and SQL Server LocalDB (installed with Visual Studio; otherwise change ConnectionStrings:Default in appsettings.json).

    dotnet tool install --global dotnet-ef
    dotnet restore
    dotnet build
    dotnet test CloudVault.Tests
    dotnet ef migrations add InitialCreate
    dotnet user-secrets set "SeedAdmin:Password" "Admin@12345"
    dotnet run

Open https://localhost:5001 (the address shown in the console). Admin: admin@cloudvault.local / the password you set.

## 5-minute demo script
1. Register a student. The confirmation link is printed in the console ("EMAIL (not sent"). Open it, then log in.
2. Forgot password: request a reset, open the link from the console.
3. Upload a PDF: "Scanning..." then ready. Upload a file containing the EICAR test string (starting with %PDF): rejected, bell notification.
4. Upload a new version, then restore the old one. Try a file over 10 MB and a wrong type to show validation.
5. Register a second user, share the document (view-only, then download, with expiry); show the recipient's view.
6. As admin: promote the second user to Faculty, lock/unlock a user, show usage charts.
7. As the student: submit to faculty. As faculty: review and comment. Show the bell and My submissions.
8. Toggle dark mode, open /health, delete to the recycle bin and restore.

## Phase 6 demo: distributed processing

Migration first (new tables): `dotnet ef migrations add AddJobQueue` (or delete the empty database and recreate `InitialCreate`).

**A. Two workers inside the web app (default).** `dotnet run`, log in as admin, open **Jobs** in the menu. Two workers appear (Idle). Upload 5 files as a student:
the jobs appear Queued, then Running on different workers, then Succeeded. Open a job to see its history (Enqueued, Claimed, Succeeded).

**B. Separate worker processes.** Set `Jobs:Workers` to `0` for the web app (`dotnet run --Jobs:Workers=0`), then in two more terminals:

    dotnet run --project CloudVault.Worker
    dotnet run --project CloudVault.Worker

Both appear on the Jobs page under different `host:pid:1` ids and share the work.

**C. Priority.** Stop all workers (web with `Jobs:Workers=0`, no worker processes). Upload a 6 MB file, then a 50 KB file. Start a worker: the small file (High) is picked first, although it is newer.

**D. Retry with backoff.** Start the app with `Scanner:Provider=ClamAV` while no ClamAV daemon is running. Upload a file: attempt 1 fails (connection refused),
the job shows "retry in N s", then attempt 2 (+10 s), attempt 3 (+20 s), then Failed, the document shows Failed and the student gets a notification. Open the job to see every attempt.
After you fix the cause, click **Retry now** on the job page.

**E. Dead worker recovery.** Run two worker processes (as in B) and set `Jobs:SimulatedDelaySeconds=20` so jobs take 20 s (`dotnet run --project CloudVault.Worker -- --Jobs:SimulatedDelaySeconds=20`, and the same for the web app).
Upload a file, watch which worker is Busy, then **kill that process hard** (Task Manager "End task", or `kill -9`; Ctrl+C is a graceful stop and just hands the job back).
After about 30 s the worker shows Dead, the job history shows "Recovered" and the other worker finishes it. Nothing is lost and nothing is processed twice.

**F. Idempotency.** Open a job and note its key `upload:<file key>`. The same upload can never create a second job (unique index), a finished job is never run again,
and only one worker can mark a document Ready, so the student gets exactly one notification. The history shows `LockLost` if a slow worker finishes after its job was taken over.


## Phase 7 demo: admin tools, backup and restore, load test

No migration is needed for Phase 7 (no new tables).

**A. User management.** Log in as admin, menu **Admin > Users**. Search for a name, filter by role = Student and status = Active. Open a student:
you see last login, storage bar, shares and submissions, recent activity. Click **Deactivate account**: in another browser the student is signed out on the next click and cannot log in
("This account has been deactivated"). **Activate** brings access back. Change the storage quota to 1 MB and show the bar turn red when the student uploads something larger.

**B. Storage statistics.** **Admin > Storage**: total used vs quota given vs still available, per-user bars, documents by state and category, free disk space. Delete a document to the recycle bin and refresh:
"used" drops, "really stored" does not (the file is still on disk until the bin is emptied). Download the CSV.

**C. Job health.** Upload a few files, open **Admin > Jobs and workers**. The new Health panel shows workers alive, oldest waiting job, throughput, failure rate and median / 95th waiting and run times.
`/Jobs/Stats` returns the same as JSON.

**D. Backup and restore** (SQL Server / Express / LocalDB):
1. As a student, upload two documents. As admin open **Admin > Backup and restore** and click **Create backup now**. The zip appears with its size and document count. Click **Verify**: all checksums match.
2. Now cause damage: as the student, delete one document permanently (recycle bin > delete forever), and as admin deactivate another user.
3. Click **Restore** next to the backup, type `RESTORE`. A `prerestore` backup is made first, the site answers "restoring" for a moment, then both the document and the user are back.
4. Optional: open the zip with any zip tool: `database.bak`, `files/...` and `manifest.json`. Change a byte in a file inside the zip (or upload a corrupted zip) and click **Verify**: the damage is reported and Restore refuses to start.
If the SQL Server service cannot write to the folder, set `Backup:SqlPath` to a folder it can use.

**E. Load test.** Start the app with `dotnet run --LoadTest:Enabled=true`, create 20 test students under **Admin > Load test**, then in a second terminal:

    dotnet run --project CloudVault.LoadTest -- --users 20 --uploads 5 --admin-email admin@cloudvault.local --admin-password "<password>"

Watch the Jobs page fill and drain while it runs, then read the report (percentiles, 429s, drain time). Clean up with **Remove test accounts and data**. Details: `LOAD_TEST.md`.
