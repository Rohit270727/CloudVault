using System.Text.RegularExpressions;
using CloudVault.Models;

namespace CloudVault.Services;

/// <summary>Pure rules for the Phase 7 admin features (no database, no disk), so they can be unit tested.</summary>
public static class StorageRules
{
    public const long MinQuotaMb = 1, MaxQuotaMb = 10240;

    public static bool ValidQuotaMb(long mb) => mb >= MinQuotaMb && mb <= MaxQuotaMb;
    public static long MbToBytes(long mb) => mb * 1024L * 1024L;

    /// <summary>Percent of the quota used, 0..100 (capped; a user can be over quota if the admin lowered it).</summary>
    public static int Percent(long used, long quota) => quota <= 0 ? 0 : (int)Math.Min(100, used * 100 / quota);

    public static long Free(long used, long quota) => Math.Max(0, quota - used);

    /// <summary>"ok" below 80 %, "warn" from 80 %, "full" from 100 %.</summary>
    public static string Level(long used, long quota) =>
        quota <= 0 ? "ok" : used >= quota ? "full" : used * 100 >= quota * 80 ? "warn" : "ok";

    public static string BarClass(string level) => level switch { "full" => "bg-danger", "warn" => "bg-warning", _ => "bg-success" };
}

public static class Paging
{
    public const int DefaultSize = 20;

    /// <summary>Clamps the requested page into 1..last page. Returns (page, pages).</summary>
    public static (int Page, int Pages) Clamp(int page, int total, int size = DefaultSize)
    {
        var pages = Math.Max(1, (int)Math.Ceiling(total / (double)Math.Max(1, size)));
        return (Math.Min(Math.Max(1, page), pages), pages);
    }
}

public record JobSample(JobStatus Status, DateTime CreatedAt, DateTime? StartedAt, DateTime? FinishedAt, int Attempts);

public record JobSummary(int Succeeded, int Failed, int Retried, double FailureRatePercent,
    double? MedianRunSeconds, double? P95RunSeconds, double? MedianWaitSeconds, double? P95WaitSeconds, double ThroughputPerMinute);

/// <summary>Numbers the Phase 6 job monitor did not show: failure rate, how long jobs wait and run, throughput.</summary>
public static class JobStatsRules
{
    /// <summary>Nearest-rank percentile (p between 0 and 100) of the values; null when there are none.</summary>
    public static double? Percentile(IEnumerable<double> values, double p)
    {
        var v = values.OrderBy(x => x).ToList();
        if (v.Count == 0) return null;
        var rank = (int)Math.Ceiling(Math.Clamp(p, 0, 100) / 100.0 * v.Count);
        return v[Math.Clamp(rank - 1, 0, v.Count - 1)];
    }

    public static double FailureRate(int succeeded, int failed) =>
        succeeded + failed == 0 ? 0 : Math.Round(failed * 100.0 / (succeeded + failed), 1);

    /// <summary>Summarises jobs that finished inside the window (the caller passes only those).</summary>
    public static JobSummary Summarise(IReadOnlyCollection<JobSample> finished, TimeSpan window)
    {
        var ok = finished.Where(j => j.Status == JobStatus.Succeeded).ToList();
        var failed = finished.Count(j => j.Status == JobStatus.Failed);
        var run = ok.Where(j => j.StartedAt != null && j.FinishedAt != null).Select(j => (j.FinishedAt!.Value - j.StartedAt!.Value).TotalSeconds).ToList();
        var wait = ok.Where(j => j.StartedAt != null).Select(j => Math.Max(0, (j.StartedAt!.Value - j.CreatedAt).TotalSeconds)).ToList();
        var minutes = Math.Max(1.0 / 60, window.TotalMinutes);
        return new JobSummary(ok.Count, failed, finished.Count(j => j.Attempts > 1), FailureRate(ok.Count, failed),
            Percentile(run, 50), Percentile(run, 95), Percentile(wait, 50), Percentile(wait, 95), Math.Round(ok.Count / minutes, 2));
    }
}

public enum BackupKind { Manual, Scheduled, PreRestore, Uploaded }

public static class BackupRules
{
    private static readonly Regex NameRx = new(@"^cloudvault-backup-\d{8}-\d{6}-(manual|scheduled|prerestore|uploaded)\.zip\z", RegexOptions.Compiled);
    private static readonly Regex KeyRx = new(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,79}\z", RegexOptions.Compiled);

    public static string KindText(BackupKind k) => k.ToString().ToLowerInvariant();

    public static string NewName(DateTime utc, BackupKind kind) => $"cloudvault-backup-{utc:yyyyMMdd-HHmmss}-{KindText(kind)}.zip";

    /// <summary>Only names this app generated are accepted from the browser, which blocks path traversal.</summary>
    public static bool IsValidName(string? name) => name is not null && NameRx.IsMatch(name);

    /// <summary>A stored-file key must be a plain file name (GUID plus extension). Anything else in a backup is rejected.</summary>
    public static bool IsSafeKey(string? key) => key is not null && KeyRx.IsMatch(key) && !key.Contains("..");

    /// <summary>Azure SQL has no native BACKUP DATABASE to a file; it has its own automated backups.</summary>
    public static bool IsAzureSql(string? connectionString) =>
        connectionString is not null && connectionString.Contains(".database.windows.net", StringComparison.OrdinalIgnoreCase);

    public static string QuoteName(string name) => "[" + name.Replace("]", "]]") + "]";

    /// <summary>Which scheduled backups to delete so only the newest <paramref name="keep"/> remain. keep &lt;= 0 keeps everything.</summary>
    public static List<string> ToDelete(IEnumerable<(string Name, DateTime CreatedUtc)> scheduled, int keep) =>
        keep <= 0 ? new() : scheduled.OrderByDescending(b => b.CreatedUtc).Skip(keep).Select(b => b.Name).ToList();

    /// <summary>True when the newest backup is older than the interval (or there is none) and the interval is on.</summary>
    public static bool IsDue(DateTime? lastBackupUtc, DateTime nowUtc, double intervalHours) =>
        intervalHours > 0 && (lastBackupUtc is null || nowUtc - lastBackupUtc.Value >= TimeSpan.FromHours(intervalHours));
}

/// <summary>What the job monitor shows at the top of /Jobs and what /Jobs/Stats returns as JSON.</summary>
public class JobSnapshot
{
    public Dictionary<JobStatus, int> Counts { get; set; } = new();
    public JobSummary Summary { get; set; } = new(0, 0, 0, 0, null, null, null, null, 0);
    public double? OldestQueuedSeconds { get; set; }          // age of the longest-waiting job that is ready to run or waiting for a retry
    public int AliveWorkers { get; set; }
    public int TotalWorkers { get; set; }
    public double RecentPerMinute { get; set; }               // succeeded jobs per minute over the last 5 minutes
    public int C(JobStatus s) => Counts.TryGetValue(s, out var n) ? n : 0;
}
