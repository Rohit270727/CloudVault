using CloudVault.Models;

namespace CloudVault.Services;

/// <summary>Pure rules for the job queue (no database), so they can be unit tested.</summary>
public static class JobRules
{
    public const int HighPriority = 10, NormalPriority = 5, LowPriority = 1;

    /// <summary>Small files are scanned and stored first, so a 20 KB certificate is not stuck behind a 10 MB scan.</summary>
    public static int PriorityForUpload(long sizeBytes) =>
        sizeBytes <= 1L * 1024 * 1024 ? HighPriority : sizeBytes <= 5L * 1024 * 1024 ? NormalPriority : LowPriority;

    /// <summary>The idempotency key of an upload job. The stored file key is a GUID, so one upload maps to exactly one key.</summary>
    public static string UploadKey(string storedName) => "upload:" + storedName;

    /// <summary>Exponential backoff: 10 s, 20 s, 40 s ... capped at 10 minutes. <paramref name="attempt"/> is the attempt that just failed (1-based).</summary>
    public static TimeSpan Backoff(int attempt, int baseSeconds = 10)
    {
        var seconds = baseSeconds * Math.Pow(2, Math.Max(0, attempt - 1));
        return TimeSpan.FromSeconds(Math.Min(seconds, 600));
    }

    public static bool CanRetry(int attemptsUsed, int maxAttempts) => attemptsUsed < maxAttempts;

    /// <summary>A heartbeat older than the timeout (or none at all) means the worker is presumed dead.</summary>
    public static bool IsStale(DateTime? lastHeartbeat, DateTime nowUtc, TimeSpan timeout) =>
        lastHeartbeat is null || nowUtc - lastHeartbeat.Value > timeout;

    public static string WorkerId(int n) => $"{Environment.MachineName}:{Environment.ProcessId}:{n}";

    public static bool CanManualRetry(JobStatus s) => s is JobStatus.Failed or JobStatus.Cancelled;
    public static bool CanCancel(JobStatus s) => s == JobStatus.Queued;
    public static bool CanReprioritise(JobStatus s) => s == JobStatus.Queued;
    public static bool IsFinished(JobStatus s) => s is JobStatus.Succeeded or JobStatus.Failed or JobStatus.Cancelled;

    public static string PriorityLabel(int p) => p >= HighPriority ? "High" : p <= LowPriority ? "Low" : "Normal";

    public static string? Truncate(string? s, int max) => s is null ? null : (s.Length <= max ? s : s[..max]);

    /// <summary>Order in which workers pick jobs: highest priority first, then oldest first.</summary>
    public static IEnumerable<ProcessingJob> ClaimOrder(IEnumerable<ProcessingJob> jobs, DateTime nowUtc) =>
        jobs.Where(j => j.Status == JobStatus.Queued && j.RunAfter <= nowUtc).OrderByDescending(j => j.Priority).ThenBy(j => j.CreatedAt);
}

/// <summary>Thrown by a handler when retrying cannot help (e.g. the staged file is gone). The job fails at once.</summary>
public class JobPermanentException : Exception
{
    public JobPermanentException(string message) : base(message) { }
}
