using CloudVault.Data;
using CloudVault.Models;
using Microsoft.EntityFrameworkCore;

namespace CloudVault.Services;

public enum FailOutcome { Retried, Dead, LockLost }
public record RecoveryResult(List<ProcessingJob> Requeued, List<ProcessingJob> Dead, int DeadWorkers);

/// <summary>The database-backed job queue. Every state change is a conditional UPDATE
/// (e.g. "set Running WHERE Id = x AND Status = Queued"), so when several worker processes compete,
/// the database decides the winner and only one of them sees "1 row affected".
/// A worker whose job was taken away (because it looked dead) gets 0 rows on completion and its result is discarded.</summary>
public class JobQueue
{
    private readonly ApplicationDbContext _db; private readonly IConfiguration _cfg;
    public JobQueue(ApplicationDbContext db, IConfiguration cfg) { _db = db; _cfg = cfg; }

    public int MaxAttempts => Math.Max(1, _cfg.GetValue("Jobs:MaxAttempts", 3));
    public TimeSpan StaleAfter => TimeSpan.FromSeconds(Math.Max(5, _cfg.GetValue("Jobs:StaleSeconds", 30)));
    private int BackoffSeconds => Math.Max(1, _cfg.GetValue("Jobs:BackoffSeconds", 10));

    private async Task LogAsync(int jobId, JobEventType e, string? worker, string? message, int attempt, CancellationToken ct = default)
    {
        _db.JobHistories.Add(new JobHistory { JobId = jobId, Event = e, WorkerId = worker, Message = JobRules.Truncate(message, 500), Attempt = attempt });
        await _db.SaveChangesAsync(ct);
    }

    // ---------- enqueue ----------

    /// <summary>Builds (does not save) the job for a staged upload. The caller adds it to the same SaveChanges as the document,
    /// so the document and its job are created together or not at all.</summary>
    public ProcessingJob NewUploadJob(Document doc, string key)
    {
        var job = new ProcessingJob
        {
            Type = JobType.ProcessUpload, Priority = JobRules.PriorityForUpload(doc.SizeBytes),
            IdempotencyKey = JobRules.UploadKey(key), Document = doc, UserId = doc.UserId, Label = doc.FileName,
            Payload = key, MaxAttempts = MaxAttempts
        };
        job.History.Add(new JobHistory { Event = JobEventType.Enqueued, Message = $"Queued with {JobRules.PriorityLabel(job.Priority)} priority", Attempt = 0 });
        return job;
    }

    /// <summary>Used when a document was left in Processing with no job (crash between steps, or created before Phase 6).
    /// Idempotent: if a job with the same key already exists it is returned instead of creating a second one.</summary>
    public async Task<(ProcessingJob Job, bool Created)> EnqueueUploadIfMissingAsync(Document doc, string key, CancellationToken ct = default)
    {
        var k = JobRules.UploadKey(key);
        var existing = await _db.ProcessingJobs.FirstOrDefaultAsync(j => j.IdempotencyKey == k, ct);
        if (existing is not null) { await LogAsync(existing.Id, JobEventType.Duplicate, null, "Enqueue ignored: job already exists", existing.Attempts, ct); return (existing, false); }
        var job = NewUploadJob(doc, key);
        job.Document = null; job.DocumentId = doc.DocumentId;            // doc is not tracked by this context; link by id
        _db.ProcessingJobs.Add(job);
        try { await _db.SaveChangesAsync(ct); return (job, true); }
        catch (DbUpdateException)                                       // unique key hit: another process enqueued it first
        {
            _db.ChangeTracker.Clear();
            var other = await _db.ProcessingJobs.FirstAsync(j => j.IdempotencyKey == k, ct);
            return (other, false);
        }
    }

    // ---------- workers ----------

    public async Task RegisterWorkerAsync(string workerId, CancellationToken ct = default)
    {
        var w = await _db.WorkerNodes.FirstOrDefaultAsync(x => x.Id == workerId, ct);
        var now = DateTime.UtcNow;
        if (w is null) _db.WorkerNodes.Add(new WorkerNode { Id = workerId, Host = Environment.MachineName, ProcessId = Environment.ProcessId, StartedAt = now, LastHeartbeat = now });
        else { w.Status = WorkerStatus.Active; w.StartedAt = now; w.LastHeartbeat = now; w.ProcessId = Environment.ProcessId; w.Host = Environment.MachineName; w.CurrentJobId = null; }
        await _db.SaveChangesAsync(ct);
    }

    public async Task MarkWorkersStoppedAsync(IEnumerable<string> workerIds)
    {
        var ids = workerIds.ToList();
        await _db.WorkerNodes.Where(w => ids.Contains(w.Id)).ExecuteUpdateAsync(s => s
            .SetProperty(w => w.Status, WorkerStatus.Stopped).SetProperty(w => w.CurrentJobId, w => (int?)null));
    }

    /// <summary>"I am alive": refreshes the worker row and the heartbeat of the job it is running.</summary>
    public async Task HeartbeatAsync(string workerId, int? currentJobId, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow; DateTime? nowN = now; int? job = currentJobId;
        var n = await _db.WorkerNodes.Where(w => w.Id == workerId).ExecuteUpdateAsync(s => s
            .SetProperty(w => w.LastHeartbeat, now).SetProperty(w => w.Status, WorkerStatus.Active).SetProperty(w => w.CurrentJobId, w => job), ct);
        if (n == 0) await RegisterWorkerAsync(workerId, ct);              // row was removed: register again
        await _db.ProcessingJobs.Where(j => j.LockedBy == workerId && j.Status == JobStatus.Running)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.LastHeartbeat, nowN), ct);
    }

    // ---------- claim / complete / fail ----------

    /// <summary>Takes the best waiting job (highest priority, then oldest) or returns null. Safe with many competing workers.</summary>
    public async Task<ProcessingJob?> ClaimNextAsync(string workerId, CancellationToken ct = default)
    {
        for (var tries = 0; tries < 5; tries++)
        {
            var now = DateTime.UtcNow; DateTime? nowN = now; string? me = workerId;
            var candidate = await _db.ProcessingJobs
                .Where(j => j.Status == JobStatus.Queued && j.RunAfter <= now)
                .OrderByDescending(j => j.Priority).ThenBy(j => j.CreatedAt)
                .Select(j => j.Id).FirstOrDefaultAsync(ct);
            if (candidate == 0) return null;

            var won = await _db.ProcessingJobs.Where(j => j.Id == candidate && j.Status == JobStatus.Queued)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(j => j.Status, JobStatus.Running)
                    .SetProperty(j => j.LockedBy, j => me)
                    .SetProperty(j => j.LockedAt, nowN).SetProperty(j => j.LastHeartbeat, nowN).SetProperty(j => j.StartedAt, nowN)
                    .SetProperty(j => j.Attempts, j => j.Attempts + 1), ct);
            if (won == 0) continue;                                         // another worker got it first: try the next job

            var job = await _db.ProcessingJobs.AsNoTracking().FirstAsync(j => j.Id == candidate, ct);
            await LogAsync(job.Id, JobEventType.Claimed, workerId, $"Attempt {job.Attempts} of {job.MaxAttempts}", job.Attempts, ct);
            return job;
        }
        return null;
    }

    /// <summary>Marks the job done. Returns false when this worker no longer owns it (it was recovered and handed to someone else).</summary>
    public async Task<bool> CompleteAsync(ProcessingJob job, string workerId)
    {
        var now = DateTime.UtcNow; DateTime? nowN = now;
        var n = await _db.ProcessingJobs.Where(j => j.Id == job.Id && j.Status == JobStatus.Running && j.LockedBy == workerId)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, JobStatus.Succeeded).SetProperty(j => j.FinishedAt, nowN)
                .SetProperty(j => j.LockedBy, j => (string?)null).SetProperty(j => j.LastError, j => (string?)null));
        if (n == 0) { await LogAsync(job.Id, JobEventType.LockLost, workerId, "Finished, but the job had been taken over; result discarded", job.Attempts); return false; }
        await _db.WorkerNodes.Where(w => w.Id == workerId).ExecuteUpdateAsync(s => s.SetProperty(w => w.JobsSucceeded, w => w.JobsSucceeded + 1));
        await LogAsync(job.Id, JobEventType.Succeeded, workerId, null, job.Attempts);
        return true;
    }

    /// <summary>Records a failure: retry later with backoff while attempts remain, otherwise the job is Failed for good.</summary>
    public async Task<FailOutcome> FailAsync(ProcessingJob job, string workerId, string error, bool permanent)
    {
        var now = DateTime.UtcNow; DateTime? nowN = now;
        var err = JobRules.Truncate(error, 500);
        var retry = !permanent && JobRules.CanRetry(job.Attempts, job.MaxAttempts);
        int n;
        if (retry)
        {
            var next = now + JobRules.Backoff(job.Attempts, BackoffSeconds);
            n = await _db.ProcessingJobs.Where(j => j.Id == job.Id && j.Status == JobStatus.Running && j.LockedBy == workerId)
                .ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, JobStatus.Queued).SetProperty(j => j.RunAfter, next)
                    .SetProperty(j => j.LockedBy, j => (string?)null).SetProperty(j => j.LastError, err));
            if (n == 0) { await LogAsync(job.Id, JobEventType.LockLost, workerId, "Failed, but the job had been taken over", job.Attempts); return FailOutcome.LockLost; }
            await LogAsync(job.Id, JobEventType.Retrying, workerId, $"Attempt {job.Attempts} failed: {err}. Next try after {next:HH:mm:ss} UTC", job.Attempts);
            await _db.WorkerNodes.Where(w => w.Id == workerId).ExecuteUpdateAsync(s => s.SetProperty(w => w.JobsFailed, w => w.JobsFailed + 1));
            return FailOutcome.Retried;
        }
        n = await _db.ProcessingJobs.Where(j => j.Id == job.Id && j.Status == JobStatus.Running && j.LockedBy == workerId)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, JobStatus.Failed).SetProperty(j => j.FinishedAt, nowN)
                .SetProperty(j => j.LockedBy, j => (string?)null).SetProperty(j => j.LastError, err));
        if (n == 0) { await LogAsync(job.Id, JobEventType.LockLost, workerId, "Failed, but the job had been taken over", job.Attempts); return FailOutcome.LockLost; }
        await LogAsync(job.Id, JobEventType.Failed, workerId, permanent ? $"Permanent failure: {err}" : $"Gave up after {job.Attempts} attempts: {err}", job.Attempts);
        await _db.WorkerNodes.Where(w => w.Id == workerId).ExecuteUpdateAsync(s => s.SetProperty(w => w.JobsFailed, w => w.JobsFailed + 1));
        return FailOutcome.Dead;
    }

    /// <summary>Graceful shutdown: hand the job back without using up an attempt.</summary>
    public async Task ReleaseAsync(ProcessingJob job, string workerId)
    {
        var n = await _db.ProcessingJobs.Where(j => j.Id == job.Id && j.Status == JobStatus.Running && j.LockedBy == workerId)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, JobStatus.Queued).SetProperty(j => j.LockedBy, j => (string?)null)
                .SetProperty(j => j.Attempts, j => j.Attempts - 1));
        if (n == 1) await LogAsync(job.Id, JobEventType.Released, workerId, "Worker shutting down; job returned to the queue", job.Attempts - 1);
    }

    // ---------- recovery ----------

    /// <summary>Finds Running jobs whose heartbeat stopped (their worker died) and puts them back in the queue,
    /// or fails them when no attempts are left. Also marks silent workers Dead. Any worker may call this; it is safe to run concurrently
    /// because each job is taken back with a conditional UPDATE that only one caller can win.</summary>
    public async Task<RecoveryResult> RecoverStaleAsync(DateTime nowUtc, CancellationToken ct = default)
    {
        var cutoff = nowUtc - StaleAfter;
        var requeued = new List<ProcessingJob>(); var dead = new List<ProcessingJob>();
        var stale = await _db.ProcessingJobs.AsNoTracking().Where(j => j.Status == JobStatus.Running && j.LastHeartbeat != null && j.LastHeartbeat < cutoff).ToListAsync(ct);
        foreach (var j in stale)
        {
            var give = !JobRules.CanRetry(j.Attempts, j.MaxAttempts);
            var owner = j.LockedBy;
            var newStatus = give ? JobStatus.Failed : JobStatus.Queued;
            DateTime? finished = give ? nowUtc : null;
            var msg = $"Worker {owner} stopped responding (no heartbeat for {StaleAfter.TotalSeconds:0}s)";
            var n = await _db.ProcessingJobs.Where(x => x.Id == j.Id && x.Status == JobStatus.Running && x.LockedBy == owner && x.LastHeartbeat < cutoff)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.Status, newStatus)
                    .SetProperty(x => x.LockedBy, x => (string?)null).SetProperty(x => x.RunAfter, nowUtc)
                    .SetProperty(x => x.FinishedAt, finished).SetProperty(x => x.LastError, msg), ct);
            if (n == 0) continue;                                           // somebody else recovered it, or the worker came back
            await LogAsync(j.Id, give ? JobEventType.Failed : JobEventType.Recovered, owner,
                give ? $"{msg}; no attempts left" : $"{msg}; job returned to the queue", j.Attempts, ct);
            (give ? dead : requeued).Add(j);
        }
        var deadWorkers = await _db.WorkerNodes.Where(w => w.Status == WorkerStatus.Active && w.LastHeartbeat < cutoff)
            .ExecuteUpdateAsync(s => s.SetProperty(w => w.Status, WorkerStatus.Dead).SetProperty(w => w.CurrentJobId, w => (int?)null), ct);
        return new RecoveryResult(requeued, dead, deadWorkers);
    }

    // ---------- admin actions ----------

    public Task<ProcessingJob?> GetAsync(int id) => _db.ProcessingJobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == id);

    public async Task<bool> RetryAsync(int id, string by)
    {
        var now = DateTime.UtcNow; DateTime? none = null;
        var n = await _db.ProcessingJobs.Where(j => j.Id == id && (j.Status == JobStatus.Failed || j.Status == JobStatus.Cancelled))
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, JobStatus.Queued).SetProperty(j => j.Attempts, 0).SetProperty(j => j.RunAfter, now)
                .SetProperty(j => j.FinishedAt, none).SetProperty(j => j.LastError, j => (string?)null).SetProperty(j => j.LockedBy, j => (string?)null));
        if (n == 1) await LogAsync(id, JobEventType.ManualRetry, by, "Re-queued by an administrator", 0);
        return n == 1;
    }

    public async Task<bool> CancelAsync(int id, string by)
    {
        var now = DateTime.UtcNow; DateTime? nowN = now;
        var n = await _db.ProcessingJobs.Where(j => j.Id == id && j.Status == JobStatus.Queued)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, JobStatus.Cancelled).SetProperty(j => j.FinishedAt, nowN));
        if (n == 1) await LogAsync(id, JobEventType.Cancelled, by, "Cancelled by an administrator", 0);
        return n == 1;
    }

    public async Task<bool> SetPriorityAsync(int id, int priority, string by)
    {
        var n = await _db.ProcessingJobs.Where(j => j.Id == id && j.Status == JobStatus.Queued)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.Priority, priority));
        if (n == 1) await LogAsync(id, JobEventType.Reprioritised, by, $"Priority set to {JobRules.PriorityLabel(priority)} ({priority})", 0);
        return n == 1;
    }
}
