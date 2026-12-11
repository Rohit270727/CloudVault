using CloudVault.Models;
using CloudVault.Services;
using Xunit;

namespace CloudVault.Tests;

public class StorageRulesTests
{
    [Theory]
    [InlineData(0, 100, 0)]
    [InlineData(50, 100, 50)]
    [InlineData(100, 100, 100)]
    [InlineData(150, 100, 100)]   // over quota (admin lowered it): the bar stops at 100
    [InlineData(5, 0, 0)]         // no quota: no division by zero
    public void Percent_is_capped_and_safe(long used, long quota, int expected) =>
        Assert.Equal(expected, StorageRules.Percent(used, quota));

    [Theory]
    [InlineData(40, 100, 60)]
    [InlineData(100, 100, 0)]
    [InlineData(150, 100, 0)]
    public void Free_never_goes_negative(long used, long quota, long expected) =>
        Assert.Equal(expected, StorageRules.Free(used, quota));

    [Theory]
    [InlineData(0, 100, "ok")]
    [InlineData(79, 100, "ok")]
    [InlineData(80, 100, "warn")]
    [InlineData(99, 100, "warn")]
    [InlineData(100, 100, "full")]
    [InlineData(150, 100, "full")]
    [InlineData(10, 0, "ok")]
    public void Level_warns_at_80_percent_and_is_full_at_100(long used, long quota, string expected) =>
        Assert.Equal(expected, StorageRules.Level(used, quota));

    [Theory]
    [InlineData("ok", "bg-success")]
    [InlineData("warn", "bg-warning")]
    [InlineData("full", "bg-danger")]
    public void Bar_colour_follows_level(string level, string css) => Assert.Equal(css, StorageRules.BarClass(level));

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(100, true)]
    [InlineData(10240, true)]
    [InlineData(10241, false)]
    [InlineData(-5, false)]
    public void Quota_limits(long mb, bool valid) => Assert.Equal(valid, StorageRules.ValidQuotaMb(mb));

    [Fact] public void Megabytes_convert_to_bytes() => Assert.Equal(100L * 1024 * 1024, StorageRules.MbToBytes(100));

    [Fact] public void Default_user_quota_is_inside_the_allowed_range() =>
        Assert.True(StorageRules.ValidQuotaMb(new ApplicationUser().StorageQuotaBytes / (1024 * 1024)));
}

public class PagingTests
{
    [Theory]
    [InlineData(1, 0, 1, 1)]      // empty list: one empty page
    [InlineData(1, 20, 1, 1)]
    [InlineData(2, 21, 2, 2)]
    [InlineData(99, 45, 3, 3)]    // too far: last page
    [InlineData(-4, 45, 1, 3)]    // too low: first page
    public void Page_is_clamped(int requested, int total, int page, int pages) =>
        Assert.Equal((page, pages), Paging.Clamp(requested, total));
}

public class JobStatsRulesTests
{
    private static readonly DateTime T0 = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    private static JobSample Ok(double waitSec, double runSec, int attempts = 1) =>
        new(JobStatus.Succeeded, T0, T0.AddSeconds(waitSec), T0.AddSeconds(waitSec + runSec), attempts);
    private static JobSample Bad() => new(JobStatus.Failed, T0, T0.AddSeconds(1), T0.AddSeconds(2), 3);

    [Fact] public void Percentile_of_nothing_is_null() => Assert.Null(JobStatsRules.Percentile(Array.Empty<double>(), 50));

    [Fact] public void Percentile_uses_nearest_rank()
    {
        var v = new double[] { 40, 10, 30, 20 };           // unsorted on purpose
        Assert.Equal(20.0, JobStatsRules.Percentile(v, 50));
        Assert.Equal(40.0, JobStatsRules.Percentile(v, 95));
        Assert.Equal(10.0, JobStatsRules.Percentile(v, 0));
        Assert.Equal(40.0, JobStatsRules.Percentile(v, 100));
    }

    [Theory]
    [InlineData(0, 0, 0.0)]
    [InlineData(9, 1, 10.0)]
    [InlineData(0, 4, 100.0)]
    [InlineData(2, 1, 33.3)]
    public void Failure_rate(int ok, int failed, double expected) => Assert.Equal(expected, JobStatsRules.FailureRate(ok, failed));

    [Fact] public void Summary_reports_waiting_and_run_time_failures_and_retries()
    {
        var samples = new List<JobSample> { Ok(1, 2), Ok(2, 2), Ok(3, 4, attempts: 2), Ok(4, 2), Ok(100, 8), Bad() };
        var s = JobStatsRules.Summarise(samples, TimeSpan.FromMinutes(10));
        Assert.Equal(5, s.Succeeded);
        Assert.Equal(1, s.Failed);
        Assert.Equal(2, s.Retried);                         // the slow success and the failed job both took more than one attempt
        Assert.Equal(16.7, s.FailureRatePercent);
        Assert.Equal(3.0, s.MedianWaitSeconds);             // waits 1,2,3,4,100
        Assert.Equal(100.0, s.P95WaitSeconds);
        Assert.Equal(2.0, s.MedianRunSeconds);              // runs 2,2,2,4,8
        Assert.Equal(8.0, s.P95RunSeconds);
        Assert.Equal(0.5, s.ThroughputPerMinute);           // 5 succeeded in 10 minutes
    }

    [Fact] public void Summary_of_no_jobs_is_all_zero_and_null()
    {
        var s = JobStatsRules.Summarise(new List<JobSample>(), TimeSpan.FromHours(24));
        Assert.Equal(0, s.Succeeded); Assert.Equal(0, s.FailureRatePercent); Assert.Null(s.MedianRunSeconds); Assert.Null(s.P95WaitSeconds);
    }

    [Fact] public void Waiting_time_is_never_negative_when_clocks_differ()
    {
        var odd = new JobSample(JobStatus.Succeeded, T0, T0.AddSeconds(-5), T0.AddSeconds(1), 1);   // started "before" it was created (clock skew between machines)
        Assert.Equal(0.0, JobStatsRules.Summarise(new[] { odd }, TimeSpan.FromMinutes(1)).MedianWaitSeconds);
    }
}

public class BackupRulesTests
{
    private static readonly DateTime T = new(2026, 3, 5, 14, 7, 9, DateTimeKind.Utc);

    [Fact] public void Generated_names_are_accepted()
    {
        foreach (var k in Enum.GetValues<BackupKind>()) Assert.True(BackupRules.IsValidName(BackupRules.NewName(T, k)));
        Assert.Equal("cloudvault-backup-20260305-140709-manual.zip", BackupRules.NewName(T, BackupKind.Manual));
        Assert.Equal("cloudvault-backup-20260305-140709-prerestore.zip", BackupRules.NewName(T, BackupKind.PreRestore));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("../cloudvault-backup-20260305-140709-manual.zip")]
    [InlineData("..\\cloudvault-backup-20260305-140709-manual.zip")]
    [InlineData("C:\\Windows\\win.ini")]
    [InlineData("/etc/passwd")]
    [InlineData("cloudvault-backup-20260305-140709-manual.zip.exe")]
    [InlineData("cloudvault-backup-20260305-140709-hacked.zip")]
    [InlineData("backup.zip")]
    [InlineData("cloudvault-backup-2026-140709-manual.zip")]
    public void Names_the_app_did_not_generate_are_refused(string? name) => Assert.False(BackupRules.IsValidName(name));

    [Theory]
    [InlineData("3f2b8c1d9a7e4b6f8c0d1e2f3a4b5c6d.pdf", true)]
    [InlineData("report.v2.docx", true)]
    [InlineData("a", true)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("../evil.pdf", false)]
    [InlineData("..", false)]
    [InlineData("a/b.pdf", false)]
    [InlineData("a\\b.pdf", false)]
    [InlineData("a..b.pdf", false)]
    [InlineData(".hidden", false)]
    [InlineData("C:evil", false)]
    public void Only_plain_file_keys_are_allowed_inside_a_backup(string? key, bool safe) => Assert.Equal(safe, BackupRules.IsSafeKey(key));

    [Fact] public void Key_longer_than_80_characters_is_refused() => Assert.False(BackupRules.IsSafeKey(new string('a', 81)));

    [Theory]
    [InlineData("Server=tcp:srv.database.windows.net,1433;Database=x", true)]
    [InlineData("Server=SRV.DATABASE.WINDOWS.NET;Database=x", true)]
    [InlineData("Server=(localdb)\\MSSQLLocalDB;Database=StudentCloudDB", false)]
    [InlineData("Server=.\\SQLEXPRESS;Database=x", false)]
    [InlineData(null, false)]
    public void Azure_sql_is_detected(string? cs, bool azure) => Assert.Equal(azure, BackupRules.IsAzureSql(cs));

    [Theory]
    [InlineData("StudentCloudDB", "[StudentCloudDB]")]
    [InlineData("we]ird", "[we]]ird]")]
    public void Database_names_are_quoted(string name, string quoted) => Assert.Equal(quoted, BackupRules.QuoteName(name));

    [Fact] public void Retention_deletes_the_oldest_beyond_the_limit()
    {
        var list = new List<(string, DateTime)> { ("b", T.AddDays(-1)), ("d", T.AddDays(-3)), ("a", T), ("c", T.AddDays(-2)) };
        Assert.Equal(new[] { "c", "d" }, BackupRules.ToDelete(list, 2));
        Assert.Empty(BackupRules.ToDelete(list, 4));
        Assert.Empty(BackupRules.ToDelete(list, 10));
        Assert.Empty(BackupRules.ToDelete(list, 0));        // 0 = keep everything
    }

    [Theory]
    [InlineData(0.0, 6.0, false)]     // just made
    [InlineData(-1.0, 6.0, false)]    // last backup "in the future" (clock change): not due
    [InlineData(5.9, 6.0, false)]
    [InlineData(6.0, 6.0, true)]
    [InlineData(30.0, 6.0, true)]
    public void Backup_is_due_after_the_interval(double hoursSinceLast, double interval, bool due) =>
        Assert.Equal(due, BackupRules.IsDue(T.AddHours(-hoursSinceLast), T, interval));

    [Fact] public void First_backup_is_due_immediately_when_enabled() => Assert.True(BackupRules.IsDue(null, T, 24));
    [Fact] public void Nothing_is_due_when_disabled() => Assert.False(BackupRules.IsDue(null, T, 0));
}
