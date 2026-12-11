using CloudVault.Models;
using CloudVault.Services;
using Xunit;

namespace CloudVault.Tests;

public class JobRulesTests
{
    private static readonly DateTime Now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(10_000, JobRules.HighPriority)]
    [InlineData(1_048_576, JobRules.HighPriority)]
    [InlineData(2_000_000, JobRules.NormalPriority)]
    [InlineData(5_242_880, JobRules.NormalPriority)]
    [InlineData(9_000_000, JobRules.LowPriority)]
    public void Small_files_get_higher_priority(long size, int expected) =>
        Assert.Equal(expected, JobRules.PriorityForUpload(size));

    [Fact] public void Idempotency_key_is_stable_per_upload() =>
        Assert.Equal(JobRules.UploadKey("abc.pdf"), JobRules.UploadKey("abc.pdf"));

    [Fact] public void Different_uploads_have_different_keys() =>
        Assert.NotEqual(JobRules.UploadKey("a.pdf"), JobRules.UploadKey("b.pdf"));

    [Fact] public void Backoff_doubles_each_attempt()
    {
        Assert.Equal(TimeSpan.FromSeconds(10), JobRules.Backoff(1));
        Assert.Equal(TimeSpan.FromSeconds(20), JobRules.Backoff(2));
        Assert.Equal(TimeSpan.FromSeconds(40), JobRules.Backoff(3));
    }

    [Fact] public void Backoff_is_capped_at_ten_minutes() =>
        Assert.Equal(TimeSpan.FromMinutes(10), JobRules.Backoff(30));

    [Theory]
    [InlineData(1, 3, true)]
    [InlineData(2, 3, true)]
    [InlineData(3, 3, false)]
    [InlineData(4, 3, false)]
    public void Retry_only_while_attempts_remain(int used, int max, bool expected) =>
        Assert.Equal(expected, JobRules.CanRetry(used, max));

    [Fact] public void Recent_heartbeat_is_not_stale() =>
        Assert.False(JobRules.IsStale(Now.AddSeconds(-10), Now, TimeSpan.FromSeconds(30)));

    [Fact] public void Old_heartbeat_is_stale() =>
        Assert.True(JobRules.IsStale(Now.AddSeconds(-31), Now, TimeSpan.FromSeconds(30)));

    [Fact] public void Missing_heartbeat_is_stale() =>
        Assert.True(JobRules.IsStale(null, Now, TimeSpan.FromSeconds(30)));

    private static ProcessingJob J(int id, int priority, int ageMinutes, JobStatus s = JobStatus.Queued, int runAfterMinutes = 0) =>
        new() { Id = id, Priority = priority, Status = s, CreatedAt = Now.AddMinutes(-ageMinutes), RunAfter = Now.AddMinutes(runAfterMinutes) };

    [Fact] public void Higher_priority_is_claimed_first()
    {
        var jobs = new[] { J(1, JobRules.LowPriority, 60), J(2, JobRules.HighPriority, 1), J(3, JobRules.NormalPriority, 30) };
        Assert.Equal(new[] { 2, 3, 1 }, JobRules.ClaimOrder(jobs, Now).Select(j => j.Id).ToArray());
    }

    [Fact] public void Same_priority_is_oldest_first()
    {
        var jobs = new[] { J(1, 5, 1), J(2, 5, 10), J(3, 5, 5) };
        Assert.Equal(new[] { 2, 3, 1 }, JobRules.ClaimOrder(jobs, Now).Select(j => j.Id).ToArray());
    }

    [Fact] public void Jobs_waiting_for_backoff_are_not_claimed()
    {
        var jobs = new[] { J(1, 5, 10, runAfterMinutes: 5), J(2, 5, 1) };
        Assert.Equal(new[] { 2 }, JobRules.ClaimOrder(jobs, Now).Select(j => j.Id).ToArray());
    }

    [Fact] public void Running_and_finished_jobs_are_not_claimed()
    {
        var jobs = new[] { J(1, 5, 10, JobStatus.Running), J(2, 5, 10, JobStatus.Succeeded), J(3, 5, 10, JobStatus.Failed), J(4, 5, 10, JobStatus.Cancelled) };
        Assert.Empty(JobRules.ClaimOrder(jobs, Now));
    }

    [Fact] public void Only_failed_or_cancelled_jobs_can_be_retried_by_hand()
    {
        Assert.True(JobRules.CanManualRetry(JobStatus.Failed));
        Assert.True(JobRules.CanManualRetry(JobStatus.Cancelled));
        Assert.False(JobRules.CanManualRetry(JobStatus.Running));
        Assert.False(JobRules.CanManualRetry(JobStatus.Succeeded));
        Assert.False(JobRules.CanManualRetry(JobStatus.Queued));
    }

    [Fact] public void Only_waiting_jobs_can_be_cancelled_or_reprioritised()
    {
        Assert.True(JobRules.CanCancel(JobStatus.Queued));
        Assert.False(JobRules.CanCancel(JobStatus.Running));
        Assert.True(JobRules.CanReprioritise(JobStatus.Queued));
        Assert.False(JobRules.CanReprioritise(JobStatus.Succeeded));
    }

    [Fact] public void Truncate_limits_length()
    {
        Assert.Equal("abc", JobRules.Truncate("abcdef", 3));
        Assert.Equal("ab", JobRules.Truncate("ab", 3));
        Assert.Null(JobRules.Truncate(null, 3));
    }
}
