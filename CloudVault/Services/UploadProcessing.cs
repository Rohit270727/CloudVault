using CloudVault.Data;
using CloudVault.Models;
using Microsoft.EntityFrameworkCore;

namespace CloudVault.Services;

/// <summary>Holds uploaded files on temp disk until a worker has scanned them and moved them to the real storage.
/// The queue itself now lives in the database (see JobQueue). Every worker process must see the same temp folder:
/// run workers on the same machine, or point Storage:TempPath at a shared drive.</summary>
public class UploadStaging
{
    private readonly string _dir;

    public UploadStaging(IConfiguration cfg, IHostEnvironment env)
    {
        var root = string.IsNullOrWhiteSpace(cfg["Storage:Root"]) ? env.ContentRootPath : cfg["Storage:Root"]!;
        _dir = Path.Combine(root, cfg["Storage:TempPath"] ?? "App_Data/tmp");
        Directory.CreateDirectory(_dir);
    }

    // Keys are server-generated GUIDs; GetFileName blocks any path traversal.
    public string PathFor(string key) => Path.Combine(_dir, Path.GetFileName(key));
    public bool Exists(string key) => File.Exists(PathFor(key));
    public void Delete(string key) { var p = PathFor(key); if (File.Exists(p)) File.Delete(p); }

    public async Task StageAsync(Stream content, string key)
    {
        await using var fs = File.Create(PathFor(key));
        await content.CopyToAsync(fs);
    }
}

/// <summary>Does the actual work of a ProcessUpload job: scan, store, mark Ready. Written to be idempotent:
/// running it twice (retry after a crash, or a zombie worker) gives the same result and never notifies twice.</summary>
public class UploadJobHandler
{
    private readonly UploadStaging _staging; private readonly IServiceScopeFactory _scopes; private readonly IConfiguration _cfg; private readonly ILogger<UploadJobHandler> _log;
    public UploadJobHandler(UploadStaging staging, IServiceScopeFactory scopes, IConfiguration cfg, ILogger<UploadJobHandler> log)
    { _staging = staging; _scopes = scopes; _cfg = cfg; _log = log; }

    public async Task HandleAsync(ProcessingJob job, CancellationToken ct)
    {
        var key = job.Payload;
        var delay = _cfg.GetValue("Jobs:SimulatedDelaySeconds", 0);        // demo aid: makes a job slow enough to kill its worker mid-way
        if (delay > 0) await Task.Delay(TimeSpan.FromSeconds(delay), ct);

        using var scope = _scopes.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<ApplicationDbContext>();

        var doc = job.DocumentId is int id ? await db.Documents.FirstOrDefaultAsync(d => d.DocumentId == id, ct) : null;
        if (doc is null) { _staging.Delete(key); return; }                  // deleted while queued
        if (doc.Status != DocumentStatus.Processing) { _staging.Delete(key); return; }   // already finished or failed: nothing left to do (idempotent)
        if (!_staging.Exists(key)) throw new JobPermanentException("Upload was interrupted, please upload again");

        var scan = await sp.GetRequiredService<IVirusScanner>().ScanAsync(_staging.PathFor(key), ct);   // scanner unreachable => exception => retry with backoff
        if (!scan.Clean)
        {
            try
            {
                db.Documents.Remove(doc);                                   // rejected files leave no trace except the activity log and a notification
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException) { return; }                // another worker already removed it
            _staging.Delete(key);
            await sp.GetRequiredService<ActivityLogger>().LogAsync(doc.UserId, $"Rejected upload '{doc.FileName}': {scan.Reason}");
            await sp.GetRequiredService<Notifier>().NotifyAsync(doc.UserId, $"'{doc.FileName}' was rejected: {scan.Reason}", "/Documents");
            return;
        }

        string actualHash;
        await using (var hs = File.OpenRead(_staging.PathFor(key))) actualHash = await FileHash.Sha256Async(hs, ct);
        if (!string.IsNullOrEmpty(doc.ContentHash) && !FileHash.Same(doc.ContentHash, actualHash))
            throw new JobPermanentException("Staged file does not match the hash taken at upload");

        await using (var fs = File.OpenRead(_staging.PathFor(key)))
            await sp.GetRequiredService<IFileStorage>().SaveAsync(doc.StoredName, fs, doc.ContentType);   // overwrite-safe: a retry writes the same bytes to the same key

        // Only the worker that flips Processing -> Ready gets "1 row affected" and sends the notification.
        var docId = doc.DocumentId;
        var won = await db.Documents.Where(d => d.DocumentId == docId && d.Status == DocumentStatus.Processing)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, DocumentStatus.Ready)
                .SetProperty(d => d.ContentHash, d => d.ContentHash == null || d.ContentHash == "" ? actualHash : d.ContentHash), ct);
        _staging.Delete(key);
        if (won == 0) return;
        await sp.GetRequiredService<ActivityLogger>().LogAsync(doc.UserId, $"Uploaded '{doc.FileName}'");
        await sp.GetRequiredService<Notifier>().NotifyAsync(doc.UserId, $"'{doc.FileName}' passed the security scan and is ready", "/Documents", email: false);   // in-app only: a batch of 10 should not send 10 emails
    }

    /// <summary>Called once when a job has failed for good (retries used up, permanent error, or cancelled): the document is marked Failed and the owner is told.</summary>
    public async Task FailedAsync(ProcessingJob job, string reason, bool deleteStagedFile = false)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            if (job.DocumentId is int id)
            {
                var text = JobRules.Truncate(reason, 200);
                var n = await db.Documents.Where(d => d.DocumentId == id && d.Status == DocumentStatus.Processing)
                    .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, DocumentStatus.Failed).SetProperty(d => d.FailureReason, text));
                if (n == 1 && job.UserId is not null)
                    await scope.ServiceProvider.GetRequiredService<Notifier>().NotifyAsync(job.UserId, $"Upload of '{job.Label}' failed: {reason}. Please upload it again.", "/Documents");
            }
            if (deleteStagedFile) _staging.Delete(job.Payload);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogError(ex, "Could not mark the document of job {Id} failed", job.Id); }
    }

    /// <summary>Safety net: documents stuck in Processing that have no job (created before Phase 6, or a crash between two steps).
    /// They get a job, or are failed when the staged file is gone. Idempotent because the job key is unique.</summary>
    public async Task<int> ReconcileOrphansAsync(CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<ApplicationDbContext>();
        var queue = sp.GetRequiredService<JobQueue>();
        var cutoff = DateTime.UtcNow.AddMinutes(-1);
        var orphans = await db.Documents.AsNoTracking()
            .Where(d => d.Status == DocumentStatus.Processing && d.UploadDate < cutoff
                        && !db.ProcessingJobs.Any(j => j.IdempotencyKey == "upload:" + d.StoredName))
            .ToListAsync(ct);
        foreach (var d in orphans)
        {
            if (_staging.Exists(d.StoredName)) await queue.EnqueueUploadIfMissingAsync(d, d.StoredName, ct);
            else
            {
                var docId = d.DocumentId;
                var n = await db.Documents.Where(x => x.DocumentId == docId && x.Status == DocumentStatus.Processing)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, DocumentStatus.Failed).SetProperty(x => x.FailureReason, "Upload was interrupted, please upload again"), ct);
                if (n == 1) await sp.GetRequiredService<Notifier>().NotifyAsync(d.UserId, $"Upload of '{d.FileName}' was interrupted, please upload it again", "/Documents");
            }
        }
        return orphans.Count;
    }
}
