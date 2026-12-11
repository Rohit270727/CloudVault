using System.Security.Claims;
using CloudVault.Data;
using CloudVault.Models;
using CloudVault.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CloudVault.Controllers;

/// <summary>Phase 7: helper for load testing. Creates (and later removes) a batch of confirmed student accounts that the
/// CloudVault.LoadTest tool logs in with. Switched off unless LoadTest:Enabled is true, because it creates many accounts at once.</summary>
[Authorize(Roles = Roles.Admin)]
public class LoadTestController : Controller
{
    public const string Domain = "@loadtest.local", Prefix = "loadtest";
    private readonly ApplicationDbContext _db; private readonly UserManager<ApplicationUser> _users; private readonly IFileStorage _storage; private readonly IConfiguration _cfg;
    public LoadTestController(ApplicationDbContext db, UserManager<ApplicationUser> users, IFileStorage storage, IConfiguration cfg) { _db = db; _users = users; _storage = storage; _cfg = cfg; }

    private bool Enabled => _cfg.GetValue("LoadTest:Enabled", false);
    private string Me => User.FindFirstValue(ClaimTypes.NameIdentifier)!;
    private static string EmailFor(int n) => $"{Prefix}{n:000}{Domain}";

    public async Task<IActionResult> Index()
    {
        ViewBag.Enabled = Enabled;
        var ids = await _db.Users.Where(u => u.Email!.EndsWith(Domain)).Select(u => u.Id).ToListAsync();
        ViewBag.TestUsers = ids.Count;
        ViewBag.TestDocs = await _db.Documents.CountAsync(d => ids.Contains(d.UserId));
        ViewBag.TestBytes = await _db.Documents.Where(d => ids.Contains(d.UserId)).SumAsync(d => (long?)d.SizeBytes) ?? 0;
        return View();
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Seed(int count, string? password)
    {
        if (!Enabled) { TempData["Msg"] = "Load-test accounts are switched off. Start the app with --LoadTest:Enabled=true."; return RedirectToAction(nameof(Index)); }
        if (count < 1 || count > 500) { TempData["Msg"] = "Choose between 1 and 500 accounts."; return RedirectToAction(nameof(Index)); }
        password = string.IsNullOrWhiteSpace(password) ? "LoadTest@123" : password;
        int created = 0, existed = 0, failed = 0; string? firstError = null;
        for (var n = 1; n <= count; n++)
        {
            var email = EmailFor(n);
            if (await _users.FindByEmailAsync(email) is not null) { existed++; continue; }
            var u = new ApplicationUser { UserName = email, Email = email, FullName = $"Load Test {n:000}", EmailConfirmed = true };
            var r = await _users.CreateAsync(u, password);
            if (!r.Succeeded) { failed++; firstError ??= string.Join("; ", r.Errors.Select(e => e.Description)); continue; }
            await _users.AddToRoleAsync(u, Roles.Student);
            created++;
        }
        _db.ActivityLogs.Add(new ActivityLog { UserId = Me, Action = $"Load test: created {created} test account(s)" });
        await _db.SaveChangesAsync();
        TempData["Msg"] = $"{created} created, {existed} already existed, {failed} failed." + (firstError is null ? "" : " First error: " + firstError);
        return RedirectToAction(nameof(Index));
    }

    /// <summary>Removes only accounts named loadtestNNN@loadtest.local, their documents (database rows cascade) and their stored files and jobs.</summary>
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Cleanup()
    {
        if (!Enabled) { TempData["Msg"] = "Load-test accounts are switched off. Start the app with --LoadTest:Enabled=true."; return RedirectToAction(nameof(Index)); }
        var targets = await _db.Users.Where(u => u.Email!.StartsWith(Prefix) && u.Email.EndsWith(Domain)).ToListAsync();
        var ids = targets.Select(u => u.Id).ToList();
        var keys = (await _db.Documents.Where(d => ids.Contains(d.UserId)).Select(d => d.StoredName).ToListAsync())
            .Concat(await _db.DocumentVersions.Where(v => ids.Contains(v.Document!.UserId)).Select(v => v.StoredName).ToListAsync()).Distinct().ToList();
        foreach (var k in keys) { try { await _storage.DeleteAsync(k); } catch { /* already gone */ } }
        await _db.ProcessingJobs.Where(j => j.UserId != null && ids.Contains(j.UserId)).ExecuteDeleteAsync();   // job history rows cascade
        int removed = 0, failed = 0;
        foreach (var u in targets) { var r = await _users.DeleteAsync(u); if (r.Succeeded) removed++; else failed++; }
        _db.ActivityLogs.Add(new ActivityLog { UserId = Me, Action = $"Load test: removed {removed} test account(s) and {keys.Count} file(s)" });
        await _db.SaveChangesAsync();
        TempData["Msg"] = $"{removed} test account(s) removed with their documents; {failed} could not be removed.";
        return RedirectToAction(nameof(Index));
    }
}
