using CloudVault.Data;
using CloudVault.Models;
using Microsoft.EntityFrameworkCore;

namespace CloudVault.Services;

public static class StudentDirectory
{
    /// <summary>Students who can log in: in the Student role, email confirmed, not deactivated.</summary>
    public static IQueryable<ApplicationUser> ActiveStudents(ApplicationDbContext db) =>
        from u in db.Users
        where u.IsActive && u.EmailConfirmed
        join ur in db.UserRoles on u.Id equals ur.UserId
        join r in db.Roles on ur.RoleId equals r.Id
        where r.Name == Roles.Student
        select u;
}

/// <summary>Background worker: sends each student who has not submitted one reminder per assignment
/// when the deadline is within Reminders:HoursBefore (default 24). Safe to run on several instances:
/// the unique (assignment, student) row is written first, so a second worker cannot send the same reminder.</summary>
public class DeadlineReminderWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopes; private readonly IConfiguration _cfg; private readonly ILogger<DeadlineReminderWorker> _log;
    public DeadlineReminderWorker(IServiceScopeFactory scopes, IConfiguration cfg, ILogger<DeadlineReminderWorker> log) { _scopes = scopes; _cfg = cfg; _log = log; }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(15), ct); } catch (OperationCanceledException) { return; }   // let the app finish starting
        var every = TimeSpan.FromMinutes(Math.Max(1, _cfg.GetValue("Reminders:IntervalMinutes", 15)));
        while (!ct.IsCancellationRequested)
        {
            try { var n = await RunOnceAsync(DateTime.UtcNow, ct); if (n > 0) _log.LogInformation("Sent {Count} deadline reminder(s)", n); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogError(ex, "Deadline reminder run failed"); }
            try { await Task.Delay(every, ct); } catch (OperationCanceledException) { return; }
        }
    }

    public async Task<int> RunOnceAsync(DateTime nowUtc, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var notifier = scope.ServiceProvider.GetRequiredService<Notifier>();
        var hours = _cfg.GetValue("Reminders:HoursBefore", 24);

        var due = await db.Assignments.Where(a => a.Deadline > nowUtc && a.Deadline <= nowUtc.AddHours(hours)).ToListAsync(ct);
        if (due.Count == 0) return 0;
        var studentIds = await StudentDirectory.ActiveStudents(db).Select(u => u.Id).ToListAsync(ct);
        var sent = 0;
        foreach (var a in due.Where(a => AssignmentRules.ReminderDue(a.Deadline, nowUtc, hours)))
        {
            var done = (await db.Submissions.Where(s => s.AssignmentId == a.AssignmentId).Select(s => s.StudentId).ToListAsync(ct)).ToHashSet();
            done.UnionWith(await db.AssignmentReminders.Where(r => r.AssignmentId == a.AssignmentId).Select(r => r.StudentId).ToListAsync(ct));
            foreach (var sid in studentIds.Where(id => !done.Contains(id)))
            {
                try
                {
                    db.AssignmentReminders.Add(new AssignmentReminder { AssignmentId = a.AssignmentId, StudentId = sid });
                    await db.SaveChangesAsync(ct);           // claim first (unique index), then notify
                }
                catch (DbUpdateException) { db.ChangeTracker.Clear(); continue; }   // another worker already sent it
                await notifier.NotifyAsync(sid, $"Reminder: '{a.Title}' is due in {AssignmentRules.Span(a.Deadline - nowUtc)}", "/Assignments");
                sent++;
            }
        }
        return sent;
    }
}
