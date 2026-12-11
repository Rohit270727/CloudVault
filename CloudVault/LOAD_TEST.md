# CloudVault: load testing (Phase 7)

The goal: show how the application behaves when many students use it at the same moment, upload documents, and the
background workers have to scan and store everything. The tool `CloudVault.LoadTest` is a small console program that
talks to the site over HTTP exactly like a browser (sign in, anti-forgery token, cookies, multipart upload), so the numbers
are what a real user would feel.

## 1. Prepare
1. Start the app with load-test accounts switched on (they are off by default so the site cannot create bulk accounts by accident):

       dotnet run --LoadTest:Enabled=true

2. Sign in as admin, open **Admin > Load test** and create the test students (for example 20). They are called
   `loadtest001@loadtest.local`, `loadtest002@loadtest.local`, ... with the password `LoadTest@123` (or the one you typed).
3. Optional but recommended: leave the **Admin > Jobs and workers** page open in another window.

## 2. Run
In a second terminal, in the project folder:

    dotnet run --project CloudVault.LoadTest -- --users 20 --uploads 5 --file-kb 200 ^
        --admin-email admin@cloudvault.local --admin-password "<admin password>"

(use `\` instead of `^` on Linux/macOS). With the admin login the tool also reads `/Jobs/Stats` before and after, waits until the queue is empty and reports
how long the background jobs took. Without it you still get the web-request numbers. `--help` lists every option.

| Option | Default | Meaning |
|---|---|---|
| `--users` | 10 | simultaneous virtual students (1-500; need that many test accounts) |
| `--uploads` | 3 | uploads per student |
| `--file-kb` | 200 | size of every uploaded file |
| `--browse-rounds` | 5 | how often each student opens the dashboard and the document list |
| `--ramp` | 0 | spread the start of the users over N seconds (0 = everybody at once) |
| `--think-ms` | 0 | pause between a student's uploads |
| `--max-error-percent` | 1 | the run prints FAIL above this error rate (exit code 1, usable in CI) |
| `--insecure false` | accept | by default the localhost development certificate is accepted |

A report (`loadtest-report-<date>.md`) is written to the current folder, so you can attach it to your project report.

## 3. Read the result
* **Per request type**: count, errors, how many were refused with HTTP 429, and min / average / p50 / p95 / p99 / max in milliseconds.
  p95 means "95 % of requests were faster than this", which describes what almost every user experiences better than the average does.
  Times are counted only for requests that succeeded.
* **HTTP 429 is not a bug**: the upload rate limit allows 20 uploads per user per minute (`Program.cs`, policy `upload`). A user who sends more is refused on purpose.
  It is counted separately from errors. To see it, run `--uploads 30 --users 1`.
* **Background jobs**: *time until the queue was empty* (drain time), median / 95th waiting time before a job started, median / 95th run time, failure rate and retries.
  Waiting time grows when there are more uploads than workers. That is the number to improve by adding workers.
* **Errors seen** lists what went wrong (timeouts, HTTP 500, login failures) and how many times.

## 4. Suggested experiments (good for the viva)
| Experiment | How | What to look at |
|---|---|---|
| Smoke test | 5 users, 2 uploads | everything passes, no errors |
| Normal class | 20 users, 5 uploads, `--ramp 10` | p95 of the pages stays low, all uploads accepted, queue drains |
| Spike | 100 users at once, 3 uploads | p95 / p99 grow, check whether errors appear |
| Workers help | same spike, but `Jobs:Workers=1` then `4` (`dotnet run --Jobs:Workers=1`) | the median waiting time of jobs falls with more workers |
| Separate workers | web with `--Jobs:Workers=0`, two `CloudVault.Worker` processes | same work, spread over processes |
| Rate limit | 1 user, 30 uploads | the uploads after the 20th in a minute show up as 429 |
| Slow jobs | add `--Jobs:SimulatedDelaySeconds=3` to the app | the queue builds up visibly in the job monitor |

## 5. Clean up
**Admin > Load test > Remove test accounts and data** deletes only `loadtestNNN@loadtest.local` accounts, their documents, stored files and jobs.

## 6. Honest limits
* The tool and the app run on the same machine, so they compete for CPU. The numbers show the shape (does it scale, where does it break) rather than production capacity.
* Local development uses LocalDB and the EICAR test scanner, which is instant. A real scanner (ClamAV) makes jobs slower.
* Upload files are random bytes with a valid PDF / PNG / DOCX signature. They pass the checks but are not real documents.
* Browsers also fetch CSS and JavaScript from a CDN; the tool requests only the pages and uploads, which is where the server does the work.
