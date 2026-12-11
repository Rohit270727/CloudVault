using System.Security.Claims;
using CloudVault.Data;
using CloudVault.Models;
using CloudVault.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
 
namespace CloudVault.Controllers;
 
[Authorize(Roles = Roles.Faculty)]
public class FacultyController : Controller
{
    private readonly ApplicationDbContext _db;
    private readonly Notifier _notify;
    public FacultyController(ApplicationDbContext db, Notifier notify) { _db = db; _notify = notify; }
    private string Uid => User.FindFirstValue(ClaimTypes.NameIdentifier)!;
 
    public async Task<IActionResult> Index(SubmissionStatus? status)
    {
        var q = _db.Submissions.Include(s => s.Student).Include(s => s.Document).Include(s => s.Comments).ThenInclude(c => c.User)
            .Where(s => s.FacultyId == Uid && !s.Document!.IsDeleted);
        if (status.HasValue) q = q.Where(s => s.Status == status);
        ViewBag.Status = status;
        return View(await q.OrderByDescending(s => s.SubmittedAt).ToListAsync());
    }
 
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Review(int id, SubmissionStatus status, string? feedback)
    {
        var s = await _db.Submissions.FirstOrDefaultAsync(x => x.SubmissionId == id && x.FacultyId == Uid);
        if (s is null) return NotFound();
        s.Status = status;
        s.Feedback = feedback?.Length > 1000 ? feedback[..1000] : feedback;
        s.ReviewedAt = DateTime.UtcNow;
        _db.ActivityLogs.Add(new ActivityLog { UserId = Uid, Action = $"Reviewed submission {id}: {status}" });
        await _db.SaveChangesAsync();
        await _notify.NotifyAsync(s.StudentId, $"Your submission '{s.Title}' was marked {status}", "/Documents/MySubmissions");
        return RedirectToAction(nameof(Index));
    }
}
 
[Authorize(Roles = Roles.Admin)]
public class AdminController : Controller
{
    private readonly ApplicationDbContext _db;
    private readonly UserManager<ApplicationUser> _users;
    public AdminController(ApplicationDbContext db, UserManager<ApplicationUser> users) { _db = db; _users = users; }
 
    public async Task<IActionResult> Index()
    {
        var students = (await _users.GetUsersInRoleAsync(Roles.Student)).Count;
        var faculty = (await _users.GetUsersInRoleAsync(Roles.Faculty)).Count;
        ViewBag.Students = students; ViewBag.Faculty = faculty;
        ViewBag.Docs = await _db.Documents.CountAsync(d => !d.IsDeleted && d.Status == DocumentStatus.Ready);
        ViewBag.Bytes = await _db.Documents.Where(d => d.Status != DocumentStatus.Failed).SumAsync(d => (long?)d.SizeBytes) ?? 0;
        ViewBag.Pending = await _db.Submissions.CountAsync(s => s.Status == SubmissionStatus.Pending);
        ViewBag.JobsQueued = await _db.ProcessingJobs.CountAsync(j => j.Status == JobStatus.Queued);
        ViewBag.JobsRunning = await _db.ProcessingJobs.CountAsync(j => j.Status == JobStatus.Running);
        ViewBag.JobsFailed = await _db.ProcessingJobs.CountAsync(j => j.Status == JobStatus.Failed);
        ViewBag.Users = await _db.Users.OrderBy(u => u.Email).ToListAsync();
        var roles = new Dictionary<string, string>();
        foreach (var u in (List<ApplicationUser>)ViewBag.Users)
            roles[u.Id] = string.Join(", ", await _users.GetRolesAsync(u));
        ViewBag.RoleMap = roles;
        var since = DateTime.UtcNow.Date.AddDays(-6);
        var dates = await _db.Documents.Where(d => d.UploadDate >= since && d.Status == DocumentStatus.Ready).Select(d => d.UploadDate).ToListAsync();
        var days = Enumerable.Range(0, 7).Select(i => since.AddDays(i)).ToList();
        ViewBag.DayLabels = days.Select(d => d.ToString("dd MMM")).ToList();
        ViewBag.DayCounts = days.Select(d => dates.Count(x => x.Date == d)).ToList();
        var perUser = await _db.Documents.Where(d => !d.IsDeleted && d.Status != DocumentStatus.Failed).GroupBy(d => d.UserId)
            .Select(g => new { UserId = g.Key, Bytes = g.Sum(x => x.SizeBytes) }).OrderByDescending(x => x.Bytes).Take(5).ToListAsync();
        var names = ((List<ApplicationUser>)ViewBag.Users).ToDictionary(u => u.Id, u => u.Email ?? u.Id);
        ViewBag.UserLabels = perUser.Select(x => names.GetValueOrDefault(x.UserId, x.UserId)).ToList();
        ViewBag.UserMb = perUser.Select(x => Math.Round(x.Bytes / 1048576.0, 2)).ToList();
        var logs = await _db.ActivityLogs.Include(l => l.User).OrderByDescending(l => l.CreatedAt).Take(20).ToListAsync();
        return View(logs);
    }
 
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> SetRole(string id, string role)
    {
        var u = await _users.FindByIdAsync(id);
        if (u is null || !(role is Roles.Student or Roles.Faculty)) return BadRequest();
        if (await _users.IsInRoleAsync(u, Roles.Admin)) return BadRequest("Cannot change an admin's role here.");
        await _users.RemoveFromRolesAsync(u, new[] { Roles.Student, Roles.Faculty });
        await _users.AddToRoleAsync(u, role);
        _db.ActivityLogs.Add(new ActivityLog { UserId = User.FindFirstValue(ClaimTypes.NameIdentifier), Action = $"Set {u.Email} role to {role}" });
        await _db.SaveChangesAsync();
        return RedirectToAction(nameof(Index));
    }
 
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ToggleLock(string id)
    {
        var u = await _users.FindByIdAsync(id);
        if (u is null || await _users.IsInRoleAsync(u, Roles.Admin)) return BadRequest();
        var locked = u.LockoutEnd.HasValue && u.LockoutEnd > DateTimeOffset.UtcNow;
        await _users.SetLockoutEndDateAsync(u, locked ? null : DateTimeOffset.UtcNow.AddYears(100));
        return RedirectToAction(nameof(Index));
    }

    // Activate / deactivate: a deactivated user cannot sign in and any open session ends on the next request.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ToggleActive(string id)
    {
        var u = await _users.FindByIdAsync(id);
        var me = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (u is null || u.Id == me || await _users.IsInRoleAsync(u, Roles.Admin)) return BadRequest("Admins cannot be deactivated here.");
        u.IsActive = !u.IsActive;
        u.DeactivatedAt = u.IsActive ? null : DateTime.UtcNow;
        await _users.UpdateAsync(u);
        await _users.UpdateSecurityStampAsync(u);          // invalidates existing cookies
        _db.ActivityLogs.Add(new ActivityLog { UserId = me, Action = $"{(u.IsActive ? "Activated" : "Deactivated")} account {u.Email}" });
        await _db.SaveChangesAsync();
        TempData["Msg"] = $"{u.Email} is now {(u.IsActive ? "active" : "deactivated")}.";
        return RedirectToAction(nameof(Index));
    }
}

[Authorize]
public class CommentsController : Controller
{
    private readonly ApplicationDbContext _db;
    private readonly Notifier _notify;
    public CommentsController(ApplicationDbContext db, Notifier notify) { _db = db; _notify = notify; }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Add(int submissionId, string? text)
    {
        var uid = User.FindFirstValue(ClaimTypes.NameIdentifier)!;
        var s = await _db.Submissions.FirstOrDefaultAsync(x => x.SubmissionId == submissionId && (x.StudentId == uid || x.FacultyId == uid));
        if (s is null) return NotFound();
        text = text?.Trim();
        var fromStudent = s.StudentId == uid;
        if (!string.IsNullOrEmpty(text))
        {
            _db.Comments.Add(new Comment { SubmissionId = s.SubmissionId, UserId = uid, Text = text.Length > 1000 ? text[..1000] : text });
            await _db.SaveChangesAsync();
            await _notify.NotifyAsync(fromStudent ? s.FacultyId : s.StudentId, $"New comment on '{s.Title}'", fromStudent ? "/Faculty" : "/Documents/MySubmissions");
        }
        return fromStudent ? RedirectToAction("MySubmissions", "Documents") : RedirectToAction("Index", "Faculty");
    }
}

[Authorize]
public class NotificationsController : Controller
{
    private readonly ApplicationDbContext _db;
    public NotificationsController(ApplicationDbContext db) => _db = db;
    private string Uid => User.FindFirstValue(ClaimTypes.NameIdentifier)!;

    public async Task<IActionResult> Index() =>
        View(await _db.Notifications.Where(n => n.UserId == Uid).OrderByDescending(n => n.CreatedAt).Take(50).ToListAsync());

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> MarkAllRead()
    {
        var unread = await _db.Notifications.Where(n => n.UserId == Uid && !n.IsRead).ToListAsync();
        foreach (var n in unread) n.IsRead = true;
        await _db.SaveChangesAsync();
        return RedirectToAction(nameof(Index));
    }
}
