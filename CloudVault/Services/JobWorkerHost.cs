using System.Collections.Concurrent;
using CloudVault.Models;

namespace CloudVault.Services;

/// <summary>Runs Jobs:Workers worker loops inside this process, plus one heartbeat loop and one recovery loop.
/// The web app hosts a few of these itself (Jobs:Workers, default 2); the CloudVault.Worker project hosts more in separate processes.
/// All of them compete for the same rows in the ProcessingJobs table.</summary>
public class JobWorkerHost : BackgroundService
{
    private readonly IServiceScopeFactory _scopes; private readonly UploadJobHandler _handler; private readonly IConfiguration _cfg; private readonly ILogger<JobWorkerHost> _log;
    private readonly ConcurrentDictionary<string, int?> _current = new();    // worker id -> job it is running now (null = idle)
    private readonly MaintenanceState _maint;                                // Phase 7: workers stand still while a backup is being restored

    public JobWorkerHost(IServiceScopeFactory scopes, UploadJobHandler handler, IConfiguration cfg, ILogger<JobWorkerHost> log, MaintenanceState maint)
    { _scopes = scopes; _handler = handler; _cfg = cfg; _log = log; _maint = maint; }

    private TimeSpan Seconds(string key, int def, int min) => TimeSpan.FromSeconds(Math.Max(min, _cfg.GetValue(key, def)));

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var count = _cfg.GetValue("Jobs:Workers", 1);
        if (count <= 0) { _log.LogInformation("No job workers in this process (Jobs:Workers = 0)"); return; }
        var ids = Enumerable.Range(1, count).Select(JobRules.WorkerId).ToList();
        foreach (var id in ids) _current[id] = null;
        _log.LogInformation("Starting {Count} job worker(s): {Ids}", count, string.Join(", ", ids));

        try
        {
            var loops = ids.Select(id => WorkerLoopAsync(id, ct)).Append(HeartbeatLoopAsync(ct)).Append(RecoveryLoopAsync(ct));
            await Task.WhenAll(loops);
        }
        finally
        {
            try { await InQueueAsync(q => q.MarkWorkersStoppedAsync(ids)); }   // clean stop: shows as Stopped, not Dead
            catch (Exception ex) { _log.LogWarning(ex, "Could not mark workers stopped"); }
        }
    }

    private async Task<T> InQueueAsync<T>(Func<JobQueue, Task<T>> action)
    {
        using var scope = _scopes.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<JobQueue>());
    }
    private Task InQueueAsync(Func<JobQueue, Task> action) => InQueueAsync<bool>(async q => { await action(q); return true; });

    private async Task WorkerLoopAsync(string id, CancellationToken ct)
    {
        var poll = Seconds("Jobs:PollSeconds", 2, 1);
        var registered = false;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (_maint.IsRestoring) { await Task.Delay(poll, ct); continue; }
                if (!registered) { await InQueueAsync(q => q.RegisterWorkerAsync(id, ct)); registered = true; }
                var job = await InQueueAsync(q => q.ClaimNextAsync(id, ct));
                if (job is null) { await Task.Delay(poll, ct); continue; }
                _current[id] = job.Id;
                try { await RunJobAsync(id, job, ct); }
                finally { _current[id] = null; }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _log.LogError(ex, "Worker {Id} loop error (database unreachable?)", id);
                try { await Task.Delay(poll, ct); } catch (OperationCanceledException) { break; }
            }
        }
    }

    private async Task RunJobAsync(string worker, ProcessingJob job, CancellationToken ct)
    {
        _log.LogInformation("{Worker} started job {Job} ({Label}), attempt {Attempt}/{Max}", worker, job.Id, job.Label, job.Attempts, job.MaxAttempts);
        try
        {
            await _handler.HandleAsync(job, ct);
            if (!await InQueueAsync(q => q.CompleteAsync(job, worker)))
                _log.LogWarning("{Worker}: job {Job} was taken over by another worker; result discarded", worker, job.Id);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await InQueueAsync(q => q.ReleaseAsync(job, worker));            // shutting down: give the job back
        }
        catch (Exception ex)
        {
            var permanent = ex is JobPermanentException;
            _log.LogWarning(ex, "{Worker}: job {Job} failed (attempt {Attempt}/{Max})", worker, job.Id, job.Attempts, job.MaxAttempts);
            var outcome = await InQueueAsync(q => q.FailAsync(job, worker, ex.Message, permanent));
            if (outcome == FailOutcome.Dead)
                await _handler.FailedAsync(job, permanent ? ex.Message : $"Processing failed after {job.Attempts} attempt(s)");
        }
    }

    /// <summary>Tells the database "still alive" for every worker of this process. A killed process stops doing this, which is how its jobs are found.</summary>
    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        var every = Seconds("Jobs:HeartbeatSeconds", 5, 1);
        while (!ct.IsCancellationRequested)
        {
            if (_maint.IsRestoring) { try { await Task.Delay(every, ct); continue; } catch (OperationCanceledException) { return; } }
            foreach (var (id, current) in _current.ToArray())
            {
                try { await InQueueAsync(q => q.HeartbeatAsync(id, current, ct)); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception ex) { _log.LogWarning(ex, "Heartbeat for {Id} failed", id); }
            }
            try { await Task.Delay(every, ct); } catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Every process runs this. Recovering twice is harmless (conditional updates), and it means the system heals as long as one worker survives.</summary>
    private async Task RecoveryLoopAsync(CancellationToken ct)
    {
        var every = Seconds("Jobs:RecoverySeconds", 10, 2);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (_maint.IsRestoring) { await Task.Delay(every, ct); continue; }
                var r = await InQueueAsync(q => q.RecoverStaleAsync(DateTime.UtcNow, ct));
                foreach (var j in r.Requeued) _log.LogWarning("Recovered job {Job} ({Label}) from a dead worker; it is queued again", j.Id, j.Label);
                foreach (var j in r.Dead) { _log.LogError("Job {Job} ({Label}) failed: worker died and no attempts are left", j.Id, j.Label); await _handler.FailedAsync(j, "Processing was interrupted repeatedly"); }
                if (r.DeadWorkers > 0) _log.LogWarning("{Count} worker(s) marked Dead (no heartbeat)", r.DeadWorkers);
                await _handler.ReconcileOrphansAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) { _log.LogWarning(ex, "Recovery run failed"); }
            try { await Task.Delay(every, ct); } catch (OperationCanceledException) { return; }
        }
    }
}
