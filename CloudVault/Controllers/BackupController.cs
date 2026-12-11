using System.Security.Claims;
using CloudVault.Data;
using CloudVault.Models;
using CloudVault.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CloudVault.Controllers;

/// <summary>Phase 7: backup and restore of the SQL Server database and all uploaded documents. Admin only.</summary>
[Authorize(Roles = Roles.Admin)]
public class BackupController : Controller
{
    private readonly BackupService _svc; private readonly ApplicationDbContext _db; private readonly MaintenanceState _state;
    private readonly IConfiguration _cfg; private readonly ILogger<BackupController> _log;
    public BackupController(BackupService svc, ApplicationDbContext db, MaintenanceState state, IConfiguration cfg, ILogger<BackupController> log)
    { _svc = svc; _db = db; _state = state; _cfg = cfg; _log = log; }

    private string MeEmail => User.FindFirstValue(ClaimTypes.Email) ?? User.Identity?.Name ?? "admin";

    /// <summary>After a restore the admin's own row may not exist in the restored data, and ActivityLog.UserId is a foreign key.</summary>
    private async Task LogAsync(string action)
    {
        var uid = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (uid is not null && !await _db.Users.AnyAsync(u => u.Id == uid)) { action += $" (by {MeEmail})"; uid = null; }
        _db.ActivityLogs.Add(new ActivityLog { UserId = uid, Action = action });
        await _db.SaveChangesAsync();
    }

    public IActionResult Index()
    {
        ViewBag.Backups = _svc.List();
        ViewBag.Dir = _svc.Dir;
        ViewBag.AutoHours = _cfg.GetValue("Backup:AutoIntervalHours", 0.0);
        ViewBag.Keep = _cfg.GetValue("Backup:KeepLast", 10);
        ViewBag.AzureSql = BackupRules.IsAzureSql(_db.Database.GetConnectionString());
        ViewBag.Busy = _state.Gate.CurrentCount == 0;
        return View();
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Create()
    {
        try
        {
            var info = await _svc.CreateAsync(BackupKind.Manual, MeEmail, CancellationToken.None);   // not tied to the browser: closing the tab must not stop it halfway
            await LogAsync($"Created backup {info.Name}");
            TempData["Msg"] = $"Backup created: {info.Name} ({Fmt.Size(info.SizeBytes)}, {info.Manifest?.FileCount ?? 0} document file(s)).";
            if (info.Manifest?.Warnings.Count > 0) TempData["Err"] = $"{info.Manifest.Warnings.Count} warning(s): " + info.Manifest.Warnings[0];
        }
        catch (InvalidOperationException ex) { TempData["Err"] = ex.Message; }
        catch (Exception ex) { _log.LogError(ex, "Backup failed"); TempData["Err"] = "Backup failed: " + ex.Message; }
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Verify(string name)
    {
        var problems = await _svc.VerifyAsync(name);
        if (problems.Count == 0) TempData["Msg"] = $"{name}: every checksum matches. The backup is intact.";
        else TempData["Err"] = $"{name} has {problems.Count} problem(s): " + string.Join("; ", problems.Take(5));
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Restore(string name, string? confirm)
    {
        if (!string.Equals(confirm?.Trim(), "RESTORE", StringComparison.Ordinal))
        { TempData["Err"] = "Type RESTORE (capital letters) to confirm. Nothing was changed."; return RedirectToAction(nameof(Index)); }
        try
        {
            var msg = await _svc.RestoreAsync(name, MeEmail, CancellationToken.None);               // never cancelled halfway: a half restore is the worst case
            await LogAsync($"Restored database and files from backup {name}");
            TempData["Msg"] = msg;
        }
        catch (InvalidOperationException ex) { TempData["Err"] = ex.Message; }
        catch (Exception ex) { _log.LogError(ex, "Restore failed"); TempData["Err"] = "Restore failed: " + ex.Message + " (the automatic 'prerestore' backup, if it was made, is in the list)."; }
        return RedirectToAction(nameof(Index));
    }

    public IActionResult Download(string name)
    {
        var s = _svc.OpenDownload(name);
        return s is null ? NotFound() : File(s, "application/zip", name);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(string name)
    {
        if (_svc.Delete(name)) { await LogAsync($"Deleted backup {name}"); TempData["Msg"] = $"{name} deleted."; }
        else TempData["Err"] = "Backup not found.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken, DisableRequestSizeLimit, RequestFormLimits(MultipartBodyLengthLimit = long.MaxValue)]
    public async Task<IActionResult> Upload(IFormFile? file)
    {
        if (file is null || file.Length == 0) { TempData["Err"] = "Choose a backup .zip file."; return RedirectToAction(nameof(Index)); }
        try
        {
            await using var s = file.OpenReadStream();
            var info = await _svc.ImportAsync(s);
            await LogAsync($"Uploaded backup {info.Name}");
            TempData["Msg"] = $"Backup added as {info.Name}. Use Verify before restoring from it.";
        }
        catch (InvalidOperationException ex) { TempData["Err"] = ex.Message; }
        catch (Exception ex) { _log.LogError(ex, "Backup upload failed"); TempData["Err"] = "Upload failed: " + ex.Message; }
        return RedirectToAction(nameof(Index));
    }
}
