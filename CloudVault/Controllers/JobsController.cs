using System.Security.Claims;
using CloudVault.Data;
using CloudVault.Models;
using CloudVault.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CloudVault.Controllers;

/// <summary>Admin monitor for the distributed job queue: queue depth, workers and their heartbeats, job list, per-job history, retry / cancel / prioritise.</summary>
[Authorize(Roles = Roles.Admin)]
public class JobsController : Controller
{
    private readonly ApplicationDbContext _db; private readonly JobQueue _queue; private readonly UploadJobHandler _handler; private readonly UploadStaging _staging;
    public JobsController(ApplicationDbContext db, JobQueue queue, UploadJobHandler handler, UploadStaging staging)
    { _db = db; _queue = queue; _handler = handler; _staging = staging; }
    private string Me => User.FindFirstValue(ClaimTypes.Email) ?? User.Identity?.Name ?? "admin";

    public async Task<IActionResult> Index(JobStatus? status)
    {
        var counts = await _db.ProcessingJobs.GroupBy(j => j.Status).Select(g => new { g.Key, N = g.Count() }).ToListAsync();
        ViewBag.Counts = counts.ToDictionary(c => c.Key, c => c.N);
        ViewBag.Workers = await _db.WorkerNodes.OrderBy(w => w.Host).ThenBy(w => w.ProcessId).ThenBy(w => w.Id).ToListAsync();
        ViewBag.StaleSeconds = (int)_queue.StaleAfter.TotalSeconds;
        ViewBag.Status = status;
        ViewBag.Snapshot = await SnapshotAsync();                       // Phase 7: health numbers (failure rate, waiting and run time, throughput)
        var q = _db.ProcessingJobs.AsNoTracking().AsQueryable();
        if (status.HasValue) q = q.Where(j => j.Status == status);
        return View(await q.OrderByDescending(j => j.CreatedAt).Take(100).ToListAsync());
    }

    /// <summary>Phase 7: the extra numbers the monitor needs. Used by the page header and returned as JSON for the load-test tool.</summary>
    private async Task<JobSnapshot> SnapshotAsync()
    {
        var now = DateTime.UtcNow;
        var window = TimeSpan.FromHours(24); var since = now - window; var recent = now.AddMinutes(-5);
        var snap = new JobSnapshot();
        snap.Counts = (await _db.ProcessingJobs.GroupBy(j => j.Status).Select(g => new { g.Key, N = g.Count() }).ToListAsync()).ToDictionary(c => c.Key, c => c.N);
        var rows = await _db.ProcessingJobs.AsNoTracking()
            .Where(j => j.FinishedAt != null && j.FinishedAt >= since && (j.Status == JobStatus.Succeeded || j.Status == JobStatus.Failed))
            .OrderByDescending(j => j.FinishedAt).Take(5000)                                   // newest 5000 are plenty for percentiles
            .Select(j => new { j.Status, j.CreatedAt, j.StartedAt, j.FinishedAt, j.Attempts }).ToListAsync();
        snap.Summary = JobStatsRules.Summarise(rows.Select(r => new JobSample(r.Status, r.CreatedAt, r.StartedAt, r.FinishedAt, r.Attempts)).ToList(), window);
        var oldest = await _db.ProcessingJobs.Where(j => j.Status == JobStatus.Queued).MinAsync(j => (DateTime?)j.CreatedAt);
        snap.OldestQueuedSeconds = oldest is null ? null : Math.Max(0, (now - oldest.Value).TotalSeconds);
        var workers = await _db.WorkerNodes.AsNoTracking().ToListAsync();
        snap.TotalWorkers = workers.Count;
        snap.AliveWorkers = workers.Count(w => w.Status == WorkerStatus.Active && !JobRules.IsStale(w.LastHeartbeat, now, _queue.StaleAfter));
        snap.RecentPerMinute = Math.Round(await _db.ProcessingJobs.CountAsync(j => j.Status == JobStatus.Succeeded && j.FinishedAt >= recent) / 5.0, 2);
        return snap;
    }

    public async Task<IActionResult> Stats()
    {
        var s = await SnapshotAsync();
        return Json(new
        {
            queued = s.C(JobStatus.Queued), running = s.C(JobStatus.Running), succeeded = s.C(JobStatus.Succeeded),
            failed = s.C(JobStatus.Failed), cancelled = s.C(JobStatus.Cancelled),
            oldestQueuedSeconds = s.OldestQueuedSeconds, aliveWorkers = s.AliveWorkers, totalWorkers = s.TotalWorkers,
            recentPerMinute = s.RecentPerMinute, last24h = s.Summary
        });
    }

    public async Task<IActionResult> Details(int id)
    {
        var job = await _db.ProcessingJobs.AsNoTracking().Include(j => j.History).FirstOrDefaultAsync(j => j.Id == id);
        if (job is null) return NotFound();
        job.History = job.History.OrderBy(h => h.At).ThenBy(h => h.Id).ToList();
        return View(job);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Retry(int id)
    {
        var job = await _queue.GetAsync(id);
        if (job is null) return NotFound();
        if (!JobRules.CanManualRetry(job.Status)) { TempData["Msg"] = "Only failed or cancelled jobs can be retried."; return RedirectToAction(nameof(Details), new { id }); }
        if (!_staging.Exists(job.Payload)) { TempData["Msg"] = "The staged file no longer exists, so this upload cannot be retried. The user must upload it again."; return RedirectToAction(nameof(Details), new { id }); }
        if (job.DocumentId is int docId)   // put the document back to Processing so it is scanned and stored again
            await _db.Documents.Where(d => d.DocumentId == docId && d.Status == DocumentStatus.Failed)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, DocumentStatus.Processing).SetProperty(d => d.FailureReason, d => (string?)null));
        TempData["Msg"] = await _queue.RetryAsync(id, Me) ? "Job queued again." : "The job changed in the meantime; nothing was done.";
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Cancel(int id)
    {
        var job = await _queue.GetAsync(id);
        if (job is null) return NotFound();
        if (await _queue.CancelAsync(id, Me)) { await _handler.FailedAsync(job, "cancelled by an administrator", deleteStagedFile: true); TempData["Msg"] = "Job cancelled."; }
        else TempData["Msg"] = "Only waiting jobs can be cancelled (a running job finishes or fails by itself).";
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Prioritise(int id, int priority)
    {
        if (priority is not (JobRules.HighPriority or JobRules.NormalPriority or JobRules.LowPriority)) return BadRequest();
        TempData["Msg"] = await _queue.SetPriorityAsync(id, priority, Me) ? "Priority changed." : "Only waiting jobs can change priority.";
        return RedirectToAction(nameof(Details), new { id });
    }
}
