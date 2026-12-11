using System.Security.Claims;
using CloudVault.Data;
using CloudVault.Models;
using CloudVault.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CloudVault.Controllers;

public class UserRow
{
    public ApplicationUser User { get; set; } = null!;
    public string Roles { get; set; } = "";
    public int Docs { get; set; }
    public long Used { get; set; }
    public bool Locked => User.LockoutEnd.HasValue && User.LockoutEnd > DateTimeOffset.UtcNow;
}

public class UsersIndexVm
{
    public List<UserRow> Rows { get; set; } = new();
    public string? Q { get; set; }
    public string? Role { get; set; }
    public string? Status { get; set; }
    public int Page { get; set; }
    public int Pages { get; set; }
    public int Total { get; set; }
}

public class UserDetailsVm
{
    public ApplicationUser User { get; set; } = null!;
    public string Roles { get; set; } = "";
    public bool IsAdmin { get; set; }
    public bool IsMe { get; set; }
    public bool Locked { get; set; }
    public int Docs { get; set; }
    public long DocBytes { get; set; }
    public int Versions { get; set; }
    public long VersionBytes { get; set; }
    public int BinDocs { get; set; }
    public long BinBytes { get; set; }
    public int FailedDocs { get; set; }
    public int SharesGiven { get; set; }
    public int SharesReceived { get; set; }
    public int SubmissionsMade { get; set; }
    public int SubmissionsReceived { get; set; }
    public DateTime? LastLogin { get; set; }
    public List<ActivityLog> Activity { get; set; } = new();
    public long Used => DocBytes + VersionBytes;
}

/// <summary>Phase 7: admin user management. Search and filter registered users, open one to see details and usage,
/// activate / deactivate, change role, lock, set the storage quota or end their sessions.</summary>
[Authorize(Roles = Roles.Admin)]
public class UsersController : Controller
{
    private readonly ApplicationDbContext _db; private readonly UserManager<ApplicationUser> _users;
    public UsersController(ApplicationDbContext db, UserManager<ApplicationUser> users) { _db = db; _users = users; }
    private string Me => User.FindFirstValue(ClaimTypes.NameIdentifier)!;

    public async Task<IActionResult> Index(string? q, string? role, string? status, int page = 1)
    {
        var now = DateTimeOffset.UtcNow;
        var query = _db.Users.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(q))
        {
            q = q.Trim();
            query = query.Where(u => u.Email!.Contains(q) || u.FullName.Contains(q) || (u.Department != null && u.Department.Contains(q)));
        }
        if (role == Roles.Student || role == Roles.Faculty || role == Roles.Admin)
        {
            var roleId = await _db.Roles.Where(r => r.Name == role).Select(r => r.Id).FirstOrDefaultAsync();
            query = query.Where(u => _db.UserRoles.Any(ur => ur.UserId == u.Id && ur.RoleId == roleId));
        }
        query = status switch
        {
            "active" => query.Where(u => u.IsActive),
            "deactivated" => query.Where(u => !u.IsActive),
            "locked" => query.Where(u => u.LockoutEnd != null && u.LockoutEnd > now),
            "unconfirmed" => query.Where(u => !u.EmailConfirmed),
            _ => query
        };

        var total = await query.CountAsync();
        var (pg, pages) = Paging.Clamp(page, total);
        var list = await query.OrderBy(u => u.Email).Skip((pg - 1) * Paging.DefaultSize).Take(Paging.DefaultSize).ToListAsync();
        var ids = list.Select(u => u.Id).ToList();

        var roleRows = await (from ur in _db.UserRoles join r in _db.Roles on ur.RoleId equals r.Id where ids.Contains(ur.UserId) select new { ur.UserId, r.Name }).ToListAsync();
        var roleMap = roleRows.GroupBy(x => x.UserId).ToDictionary(g => g.Key, g => string.Join(", ", g.Select(x => x.Name)));
        var docStats = (await _db.Documents.Where(d => ids.Contains(d.UserId) && !d.IsDeleted && d.Status != DocumentStatus.Failed)
            .GroupBy(d => d.UserId).Select(g => new { g.Key, N = g.Count(), Bytes = g.Sum(x => x.SizeBytes) }).ToListAsync()).ToDictionary(x => x.Key);
        var verBytes = (await _db.DocumentVersions.Where(v => ids.Contains(v.Document!.UserId))
            .GroupBy(v => v.Document!.UserId).Select(g => new { g.Key, Bytes = g.Sum(x => x.SizeBytes) }).ToListAsync()).ToDictionary(x => x.Key, x => x.Bytes);

        var vm = new UsersIndexVm { Q = q, Role = role, Status = status, Page = pg, Pages = pages, Total = total };
        foreach (var u in list)
            vm.Rows.Add(new UserRow
            {
                User = u, Roles = roleMap.GetValueOrDefault(u.Id, ""),
                Docs = docStats.TryGetValue(u.Id, out var d) ? d.N : 0,
                Used = (docStats.TryGetValue(u.Id, out var d2) ? d2.Bytes : 0) + verBytes.GetValueOrDefault(u.Id)
            });
        return View(vm);
    }

    public async Task<IActionResult> Details(string id)
    {
        var u = await _users.FindByIdAsync(id);
        if (u is null) return NotFound();
        var roles = await _users.GetRolesAsync(u);
        var now = DateTime.UtcNow;
        var docs = _db.Documents.Where(d => d.UserId == id);
        var active = docs.Where(d => !d.IsDeleted && d.Status != DocumentStatus.Failed);
        var bin = docs.Where(d => d.IsDeleted && d.Status != DocumentStatus.Failed);
        var vers = _db.DocumentVersions.Where(v => v.Document!.UserId == id);
        var vm = new UserDetailsVm
        {
            User = u, Roles = string.Join(", ", roles), IsAdmin = roles.Contains(Roles.Admin), IsMe = u.Id == Me,
            Locked = u.LockoutEnd.HasValue && u.LockoutEnd > DateTimeOffset.UtcNow,
            Docs = await active.CountAsync(), DocBytes = await active.SumAsync(d => (long?)d.SizeBytes) ?? 0,
            Versions = await vers.CountAsync(), VersionBytes = await vers.SumAsync(v => (long?)v.SizeBytes) ?? 0,
            BinDocs = await bin.CountAsync(), BinBytes = await bin.SumAsync(d => (long?)d.SizeBytes) ?? 0,
            FailedDocs = await docs.CountAsync(d => d.Status == DocumentStatus.Failed),
            SharesGiven = await _db.SharedDocuments.CountAsync(s => s.Document!.UserId == id),
            SharesReceived = await _db.SharedDocuments.CountAsync(s => s.SharedWithUserId == id && (s.ExpiresAt == null || s.ExpiresAt > now)),
            SubmissionsMade = await _db.Submissions.CountAsync(s => s.StudentId == id),
            SubmissionsReceived = await _db.Submissions.CountAsync(s => s.FacultyId == id),
            LastLogin = await _db.ActivityLogs.Where(l => l.UserId == id && l.Action == "Logged in").MaxAsync(l => (DateTime?)l.CreatedAt),
            Activity = await _db.ActivityLogs.Where(l => l.UserId == id).OrderByDescending(l => l.CreatedAt).Take(15).ToListAsync()
        };
        return View(vm);
    }

    /// <summary>Admins (and yourself) cannot be changed from here. Returns an error text, or null when the change is allowed.</summary>
    private async Task<(ApplicationUser? User, string? Error)> TargetAsync(string id)
    {
        var u = await _users.FindByIdAsync(id);
        if (u is null) return (null, "User not found.");
        if (u.Id == Me) return (u, "You cannot change your own account here.");
        if (await _users.IsInRoleAsync(u, Roles.Admin)) return (u, "Administrator accounts cannot be changed here.");
        return (u, null);
    }

    private async Task<IActionResult> BackAsync(string id, string message)
    {
        TempData["Msg"] = message;
        await _db.SaveChangesAsync();
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ToggleActive(string id)
    {
        var (u, err) = await TargetAsync(id);
        if (err is not null) { TempData["Msg"] = err; return u is null ? RedirectToAction(nameof(Index)) : RedirectToAction(nameof(Details), new { id }); }
        u!.IsActive = !u.IsActive;
        u.DeactivatedAt = u.IsActive ? null : DateTime.UtcNow;
        await _users.UpdateAsync(u);
        await _users.UpdateSecurityStampAsync(u);                       // ends open sessions at once
        _db.ActivityLogs.Add(new ActivityLog { UserId = Me, Action = $"{(u.IsActive ? "Activated" : "Deactivated")} account {u.Email}" });
        return await BackAsync(id, $"{u.Email} is now {(u.IsActive ? "active" : "deactivated")}.");
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> SetRole(string id, string role)
    {
        var (u, err) = await TargetAsync(id);
        if (err is not null) { TempData["Msg"] = err; return u is null ? RedirectToAction(nameof(Index)) : RedirectToAction(nameof(Details), new { id }); }
        if (role != Roles.Student && role != Roles.Faculty) return BadRequest();
        await _users.RemoveFromRolesAsync(u!, new[] { Roles.Student, Roles.Faculty });
        await _users.AddToRoleAsync(u!, role);
        await _users.UpdateSecurityStampAsync(u!);                      // the new role applies on their next request
        _db.ActivityLogs.Add(new ActivityLog { UserId = Me, Action = $"Set {u!.Email} role to {role}" });
        return await BackAsync(id, $"{u.Email} is now a {role}.");
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ToggleLock(string id)
    {
        var (u, err) = await TargetAsync(id);
        if (err is not null) { TempData["Msg"] = err; return u is null ? RedirectToAction(nameof(Index)) : RedirectToAction(nameof(Details), new { id }); }
        var locked = u!.LockoutEnd.HasValue && u.LockoutEnd > DateTimeOffset.UtcNow;
        await _users.SetLockoutEndDateAsync(u, locked ? null : DateTimeOffset.UtcNow.AddYears(100));
        if (locked) await _users.ResetAccessFailedCountAsync(u);
        _db.ActivityLogs.Add(new ActivityLog { UserId = Me, Action = $"{(locked ? "Unlocked" : "Locked")} account {u.Email}" });
        return await BackAsync(id, $"{u.Email} is now {(locked ? "unlocked" : "locked")}.");
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> SetQuota(string id, long quotaMb)
    {
        var u = await _users.FindByIdAsync(id);
        if (u is null) return RedirectToAction(nameof(Index));
        if (!StorageRules.ValidQuotaMb(quotaMb)) { TempData["Msg"] = $"The quota must be between {StorageRules.MinQuotaMb} MB and {StorageRules.MaxQuotaMb} MB."; return RedirectToAction(nameof(Details), new { id }); }
        var old = u.StorageQuotaBytes;
        u.StorageQuotaBytes = StorageRules.MbToBytes(quotaMb);
        await _users.UpdateAsync(u);
        _db.ActivityLogs.Add(new ActivityLog { UserId = Me, Action = $"Set storage quota of {u.Email} from {Fmt.Size(old)} to {Fmt.Size(u.StorageQuotaBytes)}" });
        return await BackAsync(id, $"Storage quota of {u.Email} is now {Fmt.Size(u.StorageQuotaBytes)}.");
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> SignOutEverywhere(string id)
    {
        var (u, err) = await TargetAsync(id);
        if (err is not null) { TempData["Msg"] = err; return u is null ? RedirectToAction(nameof(Index)) : RedirectToAction(nameof(Details), new { id }); }
        await _users.UpdateSecurityStampAsync(u!);
        _db.ActivityLogs.Add(new ActivityLog { UserId = Me, Action = $"Ended all sessions of {u!.Email}" });
        return await BackAsync(id, $"All open sessions of {u.Email} were ended.");
    }
}
