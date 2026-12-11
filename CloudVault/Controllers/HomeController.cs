using CloudVault.Data;
using CloudVault.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
 
namespace CloudVault.Controllers;
 
public class HomeController : Controller
{
    private readonly ApplicationDbContext _db;
    public HomeController(ApplicationDbContext db) => _db = db;
 
    public IActionResult Index() => View();
    public IActionResult Error() => View();
 
    [Authorize]
    public async Task<IActionResult> Dashboard()
    {
        if (User.IsInRole(Roles.Admin)) return RedirectToAction("Index", "Admin");
        if (User.IsInRole(Roles.Faculty)) return RedirectToAction("Index", "Faculty");
 
        var uid = User.FindFirstValue(ClaimTypes.NameIdentifier)!;
        var now = DateTime.UtcNow;
        var mine = _db.Documents.Where(d => d.UserId == uid && !d.IsDeleted && d.Status != DocumentStatus.Failed);
        ViewBag.Total = await mine.CountAsync();
        ViewBag.Used = (await mine.SumAsync(d => (long?)d.SizeBytes) ?? 0)
            + (await _db.DocumentVersions.Where(v => v.Document!.UserId == uid).SumAsync(v => (long?)v.SizeBytes) ?? 0);   // same rule as the quota check
        ViewBag.Quota = (await _db.Users.FindAsync(uid))!.StorageQuotaBytes;
        ViewBag.Shared = await _db.SharedDocuments.CountAsync(s => s.SharedWithUserId == uid && !s.Document!.IsDeleted && s.Document.Status == DocumentStatus.Ready && (s.ExpiresAt == null || s.ExpiresAt > now));
        ViewBag.Pending = await _db.Submissions.CountAsync(s => s.StudentId == uid && s.Status == SubmissionStatus.Pending);
        var recent = await mine.OrderByDescending(d => d.UploadDate).Take(5).ToListAsync();
        var feedback = await _db.Submissions.Include(s => s.Faculty)
            .Where(s => s.StudentId == uid && s.Status != SubmissionStatus.Pending)
            .OrderByDescending(s => s.ReviewedAt).Take(5).ToListAsync();
        ViewBag.Feedback = feedback;
        var submittedTo = await _db.Submissions.Where(s => s.StudentId == uid && s.AssignmentId != null).Select(s => s.AssignmentId!.Value).ToListAsync();
        ViewBag.Upcoming = await _db.Assignments.Include(a => a.Faculty)
            .Where(a => a.Deadline > now && a.Deadline <= now.AddDays(7) && !submittedTo.Contains(a.AssignmentId))
            .OrderBy(a => a.Deadline).Take(5).ToListAsync();
        ViewBag.Viewed = await mine.Where(d => d.LastViewedAt != null).OrderByDescending(d => d.LastViewedAt).Take(5).ToListAsync();
        return View(recent);
    }
}
