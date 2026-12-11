using System.Text;
using CloudVault.Data;
using CloudVault.Models;
using CloudVault.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CloudVault.Controllers;

public class StorageRow
{
    public string UserId { get; set; } = "";
    public string Email { get; set; } = "";
    public string FullName { get; set; } = "";
    public bool IsActive { get; set; }
    public int Docs { get; set; }
    public long DocBytes { get; set; }
    public long VersionBytes { get; set; }
    public int BinDocs { get; set; }
    public long BinBytes { get; set; }
    public long Quota { get; set; }
    public long Used => DocBytes + VersionBytes;                       // exactly what the quota check counts
    public int Pct => StorageRules.Percent(Used, Quota);
    public long Free => StorageRules.Free(Used, Quota);
    public string Level => StorageRules.Level(Used, Quota);
}

public class CategoryRow { public string Category { get; set; } = ""; public int Docs { get; set; } public long Bytes { get; set; } }

public class StorageVm
{
    public List<StorageRow> Rows { get; set; } = new();                 // filtered and sorted for display
    public List<CategoryRow> Categories { get; set; } = new();
    public int Users { get; set; }
    public long TotalUsed { get; set; }                                 // counts toward quotas (documents + versions)
    public long TotalQuota { get; set; }                                // sum of every user's quota
    public long TotalFree => Math.Max(0, TotalQuota - TotalUsed);
    public long BinBytes { get; set; }                                  // in the recycle bin: occupies storage, no longer counts toward quota
    public long PhysicalBytes { get; set; }                             // what is really stored: used + recycle bin
    public int ReadyDocs { get; set; }
    public int ProcessingDocs { get; set; }
    public int FailedDocs { get; set; }
    public int BinDocs { get; set; }
    public int VersionCount { get; set; }
    public int NearQuota { get; set; }                                  // users at 80 % or more
    public string Provider { get; set; } = "Local";
    public long? DiskFree { get; set; }
    public long? DiskTotal { get; set; }
    public string Sort { get; set; } = "used";
    public string? Q { get; set; }
}

/// <summary>Phase 7: storage statistics. Total used, used per user, quota and what is left, document counts.
/// "Used" follows the same rule as the upload quota check (active documents + kept versions), so the numbers agree with what students see.</summary>
[Authorize(Roles = Roles.Admin)]
public class StorageController : Controller
{
    private readonly ApplicationDbContext _db; private readonly IConfiguration _cfg; private readonly IHostEnvironment _env;
    public StorageController(ApplicationDbContext db, IConfiguration cfg, IHostEnvironment env) { _db = db; _cfg = cfg; _env = env; }

    public async Task<IActionResult> Index(string? sort, string? q) => View(await BuildAsync(sort, q));

    public async Task<IActionResult> ExportCsv()
    {
        var vm = await BuildAsync("used", null);
        var sb = new StringBuilder("Email,Name,Active,Documents,DocumentBytes,VersionBytes,UsedBytes,QuotaBytes,PercentUsed,FreeBytes,RecycleBinDocuments,RecycleBinBytes\r\n");
        foreach (var r in vm.Rows)
            sb.AppendLine(string.Join(",", Csv(r.Email), Csv(r.FullName), r.IsActive, r.Docs, r.DocBytes, r.VersionBytes, r.Used, r.Quota, r.Pct, r.Free, r.BinDocs, r.BinBytes));
        return File(Encoding.UTF8.GetBytes(sb.ToString()), "text/csv", $"cloudvault-storage-{DateTime.UtcNow:yyyyMMdd-HHmm}.csv");
    }

    // A cell that starts with = + - @ is treated as a formula by Excel, so it is prefixed with an apostrophe.
    private static string Csv(string s)
    {
        if (s.Length > 0 && "=+-@".Contains(s[0])) s = "'" + s;
        return s.Contains(',') || s.Contains('"') || s.Contains('\n') ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
    }

    private async Task<StorageVm> BuildAsync(string? sort, string? q)
    {
        var adminIds = (await (from ur in _db.UserRoles join r in _db.Roles on ur.RoleId equals r.Id where r.Name == Roles.Admin select ur.UserId).ToListAsync()).ToHashSet();
        var users = (await _db.Users.AsNoTracking().Select(u => new { u.Id, u.Email, u.FullName, u.IsActive, u.StorageQuotaBytes }).ToListAsync())
            .Where(u => !adminIds.Contains(u.Id)).ToList();                                       // administrators have no upload area

        var active = (await _db.Documents.Where(d => !d.IsDeleted && d.Status != DocumentStatus.Failed)
            .GroupBy(d => d.UserId).Select(g => new { g.Key, N = g.Count(), Bytes = g.Sum(x => x.SizeBytes) }).ToListAsync()).ToDictionary(x => x.Key);
        var bin = (await _db.Documents.Where(d => d.IsDeleted && d.Status != DocumentStatus.Failed)
            .GroupBy(d => d.UserId).Select(g => new { g.Key, N = g.Count(), Bytes = g.Sum(x => x.SizeBytes) }).ToListAsync()).ToDictionary(x => x.Key);
        var vers = (await _db.DocumentVersions.GroupBy(v => v.Document!.UserId)
            .Select(g => new { g.Key, N = g.Count(), Bytes = g.Sum(x => x.SizeBytes) }).ToListAsync()).ToDictionary(x => x.Key);

        var all = users.Select(u => new StorageRow
        {
            UserId = u.Id, Email = u.Email ?? u.Id, FullName = u.FullName, IsActive = u.IsActive, Quota = u.StorageQuotaBytes,
            Docs = active.TryGetValue(u.Id, out var a) ? a.N : 0, DocBytes = active.TryGetValue(u.Id, out var a2) ? a2.Bytes : 0,
            VersionBytes = vers.TryGetValue(u.Id, out var v) ? v.Bytes : 0,
            BinDocs = bin.TryGetValue(u.Id, out var b) ? b.N : 0, BinBytes = bin.TryGetValue(u.Id, out var b2) ? b2.Bytes : 0
        }).ToList();

        var status = await _db.Documents.GroupBy(d => d.Status).Select(g => new { g.Key, N = g.Count() }).ToListAsync();
        var vm = new StorageVm
        {
            Users = all.Count, Provider = _cfg["Storage:Provider"] ?? "Local", Sort = sort ?? "used", Q = q,
            TotalUsed = all.Sum(r => r.Used), TotalQuota = all.Sum(r => r.Quota), BinBytes = all.Sum(r => r.BinBytes),
            BinDocs = all.Sum(r => r.BinDocs), VersionCount = vers.Values.Sum(x => x.N),
            ReadyDocs = status.Where(s => s.Key == DocumentStatus.Ready).Sum(s => s.N),
            ProcessingDocs = status.Where(s => s.Key == DocumentStatus.Processing).Sum(s => s.N),
            FailedDocs = status.Where(s => s.Key == DocumentStatus.Failed).Sum(s => s.N),
            NearQuota = all.Count(r => r.Quota > 0 && r.Used * 100 >= r.Quota * 80)
        };
        vm.PhysicalBytes = vm.TotalUsed + vm.BinBytes;

        vm.Categories = await _db.Documents.Where(d => !d.IsDeleted && d.Status != DocumentStatus.Failed)
            .GroupBy(d => d.Category).OrderByDescending(g => g.Sum(x => x.SizeBytes))
            .Select(g => new CategoryRow { Category = g.Key, Docs = g.Count(), Bytes = g.Sum(x => x.SizeBytes) }).ToListAsync();

        if (vm.Provider != "Azure")                                                               // free space of the disk that holds the uploads
        {
            try
            {
                var root = string.IsNullOrWhiteSpace(_cfg["Storage:Root"]) ? _env.ContentRootPath : _cfg["Storage:Root"]!;
                var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(root))!);
                vm.DiskFree = drive.AvailableFreeSpace; vm.DiskTotal = drive.TotalSize;
            }
            catch { /* not available on this platform: the page simply omits it */ }
        }

        IEnumerable<StorageRow> rows = all;
        if (!string.IsNullOrWhiteSpace(q)) rows = rows.Where(r => r.Email.Contains(q.Trim(), StringComparison.OrdinalIgnoreCase) || r.FullName.Contains(q.Trim(), StringComparison.OrdinalIgnoreCase));
        rows = vm.Sort switch
        {
            "pct" => rows.OrderByDescending(r => r.Quota <= 0 ? 0 : (double)r.Used / r.Quota),
            "docs" => rows.OrderByDescending(r => r.Docs),
            "name" => rows.OrderBy(r => r.Email),
            _ => rows.OrderByDescending(r => r.Used)
        };
        vm.Rows = rows.ToList();
        return vm;
    }
}
