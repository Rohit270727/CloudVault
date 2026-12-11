using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using CloudVault.Data;
using CloudVault.Models;
using CloudVault.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CloudVault.Controllers;

public class AssignmentVm
{
    public int AssignmentId { get; set; }
    [Required, StringLength(150)] public string Title { get; set; } = "";
    [StringLength(1000)] public string? Description { get; set; }
    [Required, DataType(DataType.DateTime)] public DateTime? Deadline { get; set; }   // wall-clock time from a datetime-local input
}

public record StudentAssignmentRow(Assignment A, Submission? Latest, string Status);
public class FacultyAssignmentRow
{
    public Assignment A { get; set; } = null!;
    public int Submitted, Pending, NeedsChanges, Approved, Reviewed, Late;
}
public class AssignmentDetailsVm
{
    public Assignment A { get; set; } = null!;
    public List<Submission> Latest { get; set; } = new();
    public List<ApplicationUser> NotSubmitted { get; set; } = new();
}

/// <summary>Faculty create assignments with a deadline; students see them, submit against them, and track status.</summary>
[Authorize(Roles = Roles.Student + "," + Roles.Faculty)]
public class AssignmentsController : Controller
{
    private readonly ApplicationDbContext _db; private readonly Notifier _notify; private readonly ActivityLogger _log;
    public AssignmentsController(ApplicationDbContext db, Notifier notify, ActivityLogger log) { _db = db; _notify = notify; _log = log; }
    private string Uid => User.FindFirstValue(ClaimTypes.NameIdentifier)!;

    public async Task<IActionResult> Index() => User.IsInRole(Roles.Faculty) ? await FacultyIndexAsync() : await StudentIndexAsync();

    // ---------- Student: assignment status dashboard ----------
    private async Task<IActionResult> StudentIndexAsync()
    {
        var now = DateTime.UtcNow;
        var all = await _db.Assignments.Include(a => a.Faculty).ToListAsync();
        var mine = await _db.Submissions.Where(s => s.StudentId == Uid && s.AssignmentId != null).ToListAsync();
        var latest = mine.GroupBy(s => s.AssignmentId!.Value).ToDictionary(g => g.Key, g => g.OrderByDescending(s => s.SubmittedAt).First());
        StudentAssignmentRow Row(Assignment a) { latest.TryGetValue(a.AssignmentId, out var l); return new(a, l, AssignmentRules.StudentStatus(a.Deadline, l, now)); }
        // open ones first (soonest deadline first), then past ones (most recent first)
        var rows = all.Where(a => a.Deadline >= now).OrderBy(a => a.Deadline).Select(Row)
            .Concat(all.Where(a => a.Deadline < now).OrderByDescending(a => a.Deadline).Select(Row)).ToList();
        ViewBag.Docs = await _db.Documents.Where(d => d.UserId == Uid && !d.IsDeleted && d.Status == DocumentStatus.Ready).OrderBy(d => d.FileName).ToListAsync();
        return View("Student", rows);
    }

    // ---------- Faculty: my assignments with per-status counts ----------
    private async Task<IActionResult> FacultyIndexAsync()
    {
        var list = await _db.Assignments.Where(a => a.FacultyId == Uid).OrderByDescending(a => a.Deadline).ToListAsync();
        var ids = list.Select(a => a.AssignmentId).ToList();
        var subs = await _db.Submissions.Where(s => s.AssignmentId != null && ids.Contains(s.AssignmentId.Value)).ToListAsync();
        var rows = list.Select(a =>
        {
            var latest = AssignmentRules.LatestPerStudent(subs.Where(s => s.AssignmentId == a.AssignmentId));
            return new FacultyAssignmentRow
            {
                A = a, Submitted = latest.Count,
                Pending = latest.Count(s => s.Status == SubmissionStatus.Pending), Reviewed = latest.Count(s => s.Status == SubmissionStatus.Reviewed),
                Approved = latest.Count(s => s.Status == SubmissionStatus.Approved), NeedsChanges = latest.Count(s => s.Status == SubmissionStatus.NeedsChanges),
                Late = latest.Count(s => s.IsLate)
            };
        }).ToList();
        ViewBag.StudentCount = await StudentDirectory.ActiveStudents(_db).CountAsync();
        return View("Faculty", rows);
    }

    [Authorize(Roles = Roles.Faculty)]
    public async Task<IActionResult> Details(int id)
    {
        var a = await _db.Assignments.FirstOrDefaultAsync(x => x.AssignmentId == id && x.FacultyId == Uid);
        if (a is null) return NotFound();
        var subs = await _db.Submissions.Include(s => s.Student).Include(s => s.Document).Where(s => s.AssignmentId == id).ToListAsync();
        var latest = AssignmentRules.LatestPerStudent(subs).OrderBy(s => s.Student!.FullName).ToList();
        var done = latest.Select(s => s.StudentId).ToHashSet();
        var missing = await StudentDirectory.ActiveStudents(_db).OrderBy(u => u.FullName).ToListAsync();
        return View(new AssignmentDetailsVm { A = a, Latest = latest, NotSubmitted = missing.Where(u => !done.Contains(u.Id)).ToList() });
    }

    [Authorize(Roles = Roles.Faculty), HttpGet]
    public IActionResult Create() => View("Form", new AssignmentVm { Deadline = DateTime.Now.Date.AddDays(7).AddHours(23).AddMinutes(59) });

    [Authorize(Roles = Roles.Faculty), HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(AssignmentVm vm)
    {
        if (!ModelState.IsValid) return View("Form", vm);
        var deadline = AssignmentRules.FromLocalInput(vm.Deadline!.Value);
        if (deadline <= DateTime.UtcNow) { ModelState.AddModelError(nameof(vm.Deadline), "The deadline must be in the future."); return View("Form", vm); }
        var a = new Assignment { FacultyId = Uid, Title = vm.Title.Trim(), Description = vm.Description?.Trim(), Deadline = deadline };
        _db.Assignments.Add(a);
        await _db.SaveChangesAsync();
        await _log.LogAsync(Uid, $"Created assignment '{a.Title}'");
        var me = User.Identity?.Name;
        foreach (var sid in await StudentDirectory.ActiveStudents(_db).Select(u => u.Id).ToListAsync())
            await _notify.NotifyAsync(sid, $"New assignment '{a.Title}' from {me}, due {a.Deadline.ToLocalTime():dd MMM yyyy HH:mm}", "/Assignments", email: false);
        TempData["Msg"] = "Assignment created and students were notified.";
        return RedirectToAction(nameof(Index));
    }

    [Authorize(Roles = Roles.Faculty), HttpGet]
    public async Task<IActionResult> Edit(int id)
    {
        var a = await _db.Assignments.FirstOrDefaultAsync(x => x.AssignmentId == id && x.FacultyId == Uid);
        if (a is null) return NotFound();
        return View("Form", new AssignmentVm { AssignmentId = a.AssignmentId, Title = a.Title, Description = a.Description, Deadline = a.Deadline.ToLocalTime() });
    }

    [Authorize(Roles = Roles.Faculty), HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(int id, AssignmentVm vm)
    {
        var a = await _db.Assignments.FirstOrDefaultAsync(x => x.AssignmentId == id && x.FacultyId == Uid);
        if (a is null) return NotFound();
        vm.AssignmentId = id;
        if (!ModelState.IsValid) return View("Form", vm);
        var deadline = AssignmentRules.FromLocalInput(vm.Deadline!.Value);
        var changed = deadline != a.Deadline;
        a.Title = vm.Title.Trim(); a.Description = vm.Description?.Trim(); a.Deadline = deadline;
        if (changed)
        {
            // a moved deadline re-opens reminders and re-evaluates which submissions count as late
            _db.AssignmentReminders.RemoveRange(await _db.AssignmentReminders.Where(r => r.AssignmentId == id).ToListAsync());
            foreach (var s in await _db.Submissions.Where(s => s.AssignmentId == id).ToListAsync())
            { s.Deadline = deadline; s.IsLate = AssignmentRules.IsLate(deadline, s.SubmittedAt); }
        }
        await _db.SaveChangesAsync();
        await _log.LogAsync(Uid, $"Edited assignment '{a.Title}'");
        TempData["Msg"] = "Assignment updated.";
        return RedirectToAction(nameof(Index));
    }

    [Authorize(Roles = Roles.Faculty), HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(int id)
    {
        var a = await _db.Assignments.FirstOrDefaultAsync(x => x.AssignmentId == id && x.FacultyId == Uid);
        if (a is null) return NotFound();
        if (await _db.Submissions.AnyAsync(s => s.AssignmentId == id)) { TempData["Msg"] = "This assignment already has submissions and cannot be deleted."; return RedirectToAction(nameof(Index)); }
        _db.Assignments.Remove(a);
        await _db.SaveChangesAsync();
        await _log.LogAsync(Uid, $"Deleted assignment '{a.Title}'");
        return RedirectToAction(nameof(Index));
    }
}
