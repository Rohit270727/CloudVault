using System.Security.Claims;
using CloudVault.Data;
using CloudVault.Models;
using CloudVault.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
 
namespace CloudVault.Controllers;
 
[Authorize]
public class DocumentsController : Controller
{
    private readonly ApplicationDbContext _db;
    private readonly IFileStorage _storage;
    private readonly ActivityLogger _log;
    private readonly UserManager<ApplicationUser> _users;
    private readonly Notifier _notify;
    private readonly AccessAuditor _audit;
    private readonly IntegrityService _integrity;
    private readonly UploadStaging _staging;
    private readonly JobQueue _jobs;
    private readonly IVirusScanner _scanner;
    private readonly long _maxBytes;
    private readonly int _maxFiles;
 
    public DocumentsController(ApplicationDbContext db, IFileStorage storage, ActivityLogger log,
        UserManager<ApplicationUser> users, Notifier notifier, UploadStaging staging, IVirusScanner scanner, IConfiguration cfg, AccessAuditor audit, IntegrityService integrity, JobQueue jobs)
    {
        _db = db; _storage = storage; _log = log; _users = users; _notify = notifier; _audit = audit; _integrity = integrity; _jobs = jobs; _staging = staging; _scanner = scanner;
        _maxBytes = cfg.GetValue<long>("Storage:MaxFileBytes");
        _maxFiles = cfg.GetValue("Storage:MaxBatchFiles", 10);
    }
 
    private string Uid => User.FindFirstValue(ClaimTypes.NameIdentifier)!;

    private async Task<(long docs, long versions)> UsedBytesAsync()
    {
        var docs = await _db.Documents.Where(d => d.UserId == Uid && !d.IsDeleted && d.Status != DocumentStatus.Failed).SumAsync(d => (long?)d.SizeBytes) ?? 0;
        var vers = await _db.DocumentVersions.Where(v => v.Document!.UserId == Uid).SumAsync(v => (long?)v.SizeBytes) ?? 0;
        return (docs, vers);
    }
 
    // ---------- List, advanced search, filters, sort, favourites, recycle bin ----------
    public async Task<IActionResult> Index([FromQuery] DocumentFilter f)
    {
        var mine = _db.Documents.Where(d => d.UserId == Uid);
        var list = await f.Apply(mine).ToListAsync();
        ViewBag.F = f;
        ViewBag.AllTags = (await mine.Where(d => !d.IsDeleted).Select(d => d.Tags).ToListAsync())
            .SelectMany(TagRules.Split).Distinct().OrderBy(t => t).ToList();
        return View(list);
    }

    [HttpGet] public IActionResult Upload() { ViewBag.MaxFiles = _maxFiles; return View(); }

    // ---------- Upload (one or many files): validation, quota and magic-number check per file ----------
    [HttpPost, ValidateAntiForgeryToken, EnableRateLimiting("upload")]
    public async Task<IActionResult> Upload(List<IFormFile>? files, string category, string? tags, bool keepDuplicates = false)
    {
        ViewBag.MaxFiles = _maxFiles;
        files = (files ?? new()).Where(f => f.Length > 0).ToList();
        if (files.Count == 0) { ModelState.AddModelError("", "Choose at least one file."); return View(); }
        if (files.Count > _maxFiles) { ModelState.AddModelError("", $"You can upload at most {_maxFiles} files at once."); return View(); }
        if (!FileRules.Categories.Contains(category)) category = "Other";
        var tagString = TagRules.Serialize(TagRules.Parse(tags));

        var user = (await _users.GetUserAsync(User))!;
        var (used, usedVers) = await UsedBytesAsync();
        var accepted = new List<string>(); var rejected = new List<string>();
        var batchHashes = new Dictionary<string, string>();                 // hash -> file name, to catch duplicates inside one batch

        foreach (var file in files)
        {
            var name = Path.GetFileName(file.FileName);
            var ext = Path.GetExtension(file.FileName);
            string? error = null; string contentType = "";
            if (file.Length > _maxBytes) error = $"larger than {_maxBytes / 1024 / 1024} MB";
            else if (!FileRules.AllowedTypes.TryGetValue(ext, out contentType!)) error = "only PDF, DOCX, PNG and JPG are allowed";
            else if (!await FileRules.SignatureMatchesAsync(file, ext)) error = "content does not match its extension";
            else if (!QuotaRules.Fits(used, usedVers, file.Length, user.StorageQuotaBytes)) error = "storage quota exceeded";
            string hash = "";
            if (error is null)
            {
                await using (var hs = file.OpenReadStream()) hash = await FileHash.Sha256Async(hs);
                if (!keepDuplicates)
                {
                    var existing = await _db.Documents.Where(d => d.UserId == Uid && !d.IsDeleted && d.Status != DocumentStatus.Failed && d.ContentHash == hash)
                        .Select(d => d.FileName).FirstOrDefaultAsync();
                    if (existing is not null) error = $"identical to your existing '{existing}'";
                    else if (batchHashes.TryGetValue(hash, out var first)) error = $"identical to '{first}' in this upload";
                }
            }
            if (error is not null) { rejected.Add($"{name} ({error})"); continue; }
            batchHashes[hash] = name;

            var key = Guid.NewGuid().ToString("N") + ext.ToLowerInvariant();
            await using (var s = file.OpenReadStream()) await _staging.StageAsync(s, key);   // quick local write; scan + cloud upload happen in the background
            var doc = new Document
            {
                UserId = Uid, FileName = name, StoredName = key, ContentType = contentType,
                SizeBytes = file.Length, Category = category, Tags = tagString, ContentHash = hash, Status = DocumentStatus.Processing
            };
            _db.Documents.Add(doc);
            _db.ProcessingJobs.Add(_jobs.NewUploadJob(doc, key));          // document + job are saved together: no upload can be left without a job
            await _db.SaveChangesAsync();
            used += file.Length;                       // later files in the same batch count against the quota too
            accepted.Add(name);
        }

        if (accepted.Count == 0)
        {
            foreach (var r in rejected) ModelState.AddModelError("", "Rejected: " + r);
            return View();
        }
        TempData["Msg"] = $"{accepted.Count} file(s) received; they appear as ready after the security scan."
            + (rejected.Count > 0 ? " Not uploaded: " + string.Join("; ", rejected) + "." : "");
        return RedirectToAction(nameof(Index));
    }

    /// <summary>Synchronous scan + store, used for new versions. Returns an error message or null on success.</summary>
    private async Task<string?> ScanAndStoreAsync(IFormFile file, string key, string contentType)
    {
        await using (var s = file.OpenReadStream()) await _staging.StageAsync(s, key);
        try
        {
            var scan = await _scanner.ScanAsync(_staging.PathFor(key), HttpContext.RequestAborted);
            if (!scan.Clean) return $"File rejected: {scan.Reason}";
            await using var fs = System.IO.File.OpenRead(_staging.PathFor(key));
            await _storage.SaveAsync(key, fs, contentType);
            return null;
        }
        finally { _staging.Delete(key); }
    }

    // ---------- Authorization core: every download/preview goes through here ----------
    private async Task<(Document? doc, bool canDownload)> AuthorizeAsync(int id)
    {
        var doc = await _db.Documents.Include(d => d.Shares).FirstOrDefaultAsync(d => d.DocumentId == id);
        if (doc is null) return (null, false);
        var level = DocumentAccess.Evaluate(doc, Uid, DateTime.UtcNow);
        return level == AccessLevel.None ? (null, false) : (doc, DocumentAccess.CanDownload(level));
    }

    public async Task<IActionResult> Download(int id)
    {
        var (doc, canDownload) = await AuthorizeAsync(id);
        if (doc is null) return NotFound();
        if (!canDownload) return Forbid();
        if (doc.Status != DocumentStatus.Ready) { TempData["Msg"] = "This file is not ready yet."; return RedirectToAction(nameof(Index)); }
        if (doc.UserId == Uid) { doc.LastViewedAt = DateTime.UtcNow; await _db.SaveChangesAsync(); }
        await _log.LogAsync(Uid, $"Downloaded '{doc.FileName}'");
        await _audit.LogAsync(doc.DocumentId, Uid, User.Identity?.Name, AccessType.Download, detail: doc.UserId == Uid ? "Owner" : "Shared with them");
        return File(await _storage.OpenReadAsync(doc.StoredName), doc.ContentType, doc.FileName);
    }
 
    // Inline preview for PDF and images (view-only permission is enough).
    public async Task<IActionResult> Preview(int id)
    {
        var (doc, _) = await AuthorizeAsync(id);
        if (doc is null) return NotFound();
        if (doc.Status != DocumentStatus.Ready) { TempData["Msg"] = "This file is not ready yet."; return RedirectToAction(nameof(Index)); }
        if (!(doc.ContentType == "application/pdf" || doc.ContentType.StartsWith("image/")))
            return RedirectToAction(nameof(Download), new { id });
        if (doc.UserId == Uid) { doc.LastViewedAt = DateTime.UtcNow; await _db.SaveChangesAsync(); }
        if (doc.UserId != Uid) await _audit.LogAsync(doc.DocumentId, Uid, User.Identity?.Name, AccessType.Preview, detail: "Shared with them");
        Response.Headers["Content-Disposition"] = $"inline; filename=\"{doc.StoredName}\"";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        return File(await _storage.OpenReadAsync(doc.StoredName), doc.ContentType);
    }
 
    private Task<Document?> OwnedAsync(int id) => _db.Documents.FirstOrDefaultAsync(d => d.DocumentId == id && d.UserId == Uid);
 
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Rename(int id, string newName)
    {
        var d = await OwnedAsync(id);
        if (d is null) return NotFound();
        newName = Path.GetFileName(newName ?? "").Trim();
        if (newName.Length > 0 && Path.GetExtension(newName).Equals(Path.GetExtension(d.FileName), StringComparison.OrdinalIgnoreCase))
        {
            var old = d.FileName;
            d.FileName = newName.Length > 260 ? newName[..260] : newName;
            await _db.SaveChangesAsync(); await _log.LogAsync(Uid, $"Renamed '{old}' to '{d.FileName}'");
            TempData["Msg"] = "Renamed.";
        }
        else TempData["Msg"] = "Name cannot be empty and must keep the original extension.";
        return RedirectToAction(nameof(Index));
    }
 
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> SetTags(int id, string? tags)
    {
        var d = await OwnedAsync(id);
        if (d is null) return NotFound();
        d.Tags = TagRules.Serialize(TagRules.Parse(tags));
        await _db.SaveChangesAsync();
        await _log.LogAsync(Uid, $"Updated tags of '{d.FileName}'");
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ToggleFavorite(int id)
    {
        var d = await OwnedAsync(id);
        if (d is null) return NotFound();
        d.IsFavorite = !d.IsFavorite;
        await _db.SaveChangesAsync();
        return RedirectToAction(nameof(Index));
    }
 
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(int id)          // move to recycle bin
    {
        var d = await OwnedAsync(id);
        if (d is null) return NotFound();
        d.IsDeleted = true; d.DeletedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        await _log.LogAsync(Uid, $"Moved '{d.FileName}' to recycle bin");
        return RedirectToAction(nameof(Index));
    }
 
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Restore(int id)
    {
        var d = await OwnedAsync(id);
        if (d is null) return NotFound();
        d.IsDeleted = false; d.DeletedAt = null;
        await _db.SaveChangesAsync();
        await _log.LogAsync(Uid, $"Restored '{d.FileName}'");
        return RedirectToAction(nameof(Index), new { bin = true });
    }
 
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteForever(int id)   // permanent: removes cloud file + row
    {
        var d = await _db.Documents.Include(x => x.Versions).FirstOrDefaultAsync(x => x.DocumentId == id && x.UserId == Uid);
        if (d is null || !d.IsDeleted) return NotFound();
        foreach (var v in d.Versions) await _storage.DeleteAsync(v.StoredName);
        await _storage.DeleteAsync(d.StoredName);
        _db.Documents.Remove(d);
        await _db.SaveChangesAsync();
        await _log.LogAsync(Uid, $"Permanently deleted '{d.FileName}'");
        return RedirectToAction(nameof(Index), new { bin = true });
    }
 
    // ---------- Level 3: sharing ----------
    [HttpGet]
    public async Task<IActionResult> Share(int id)
    {
        var d = await _db.Documents.Include(x => x.Shares).ThenInclude(s => s.SharedWithUser)
            .FirstOrDefaultAsync(x => x.DocumentId == id && x.UserId == Uid && !x.IsDeleted);
        if (d is null) return NotFound();
        var usage = await _db.DocumentAccessLogs
            .Where(l => l.DocumentId == id && l.ActorId != null && (l.Type == AccessType.Preview || l.Type == AccessType.Download))
            .GroupBy(l => l.ActorId!).Select(g => new { Id = g.Key, Count = g.Count(), Last = g.Max(x => x.At) }).ToListAsync();
        ViewBag.Usage = usage.ToDictionary(u => u.Id, u => (u.Count, u.Last));
        return View(d);
    }
 
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Share(int id, string email, SharePermission permission, int? expiresInDays)
    {
        var d = await OwnedAsync(id);
        if (d is null || d.IsDeleted) return NotFound();
        var target = await _users.FindByEmailAsync(email ?? "");
        if (target is null || target.Id == Uid) { TempData["Msg"] = "User not found."; return RedirectToAction(nameof(Share), new { id }); }
 
        var existing = await _db.SharedDocuments.FirstOrDefaultAsync(s => s.DocumentId == id && s.SharedWithUserId == target.Id);
        var expiry = expiresInDays is > 0 ? DateTime.UtcNow.AddDays(expiresInDays.Value) : (DateTime?)null;
        var isUpdate = existing is not null;
        if (existing is null)
            _db.SharedDocuments.Add(new SharedDocument { DocumentId = id, SharedWithUserId = target.Id, Permission = permission, ExpiresAt = expiry });
        else { existing.Permission = permission; existing.ExpiresAt = expiry; }
        await _db.SaveChangesAsync();
        await _audit.LogAsync(id, Uid, User.Identity?.Name, isUpdate ? AccessType.ShareUpdated : AccessType.ShareGranted, target.Email,
            $"{permission}, " + (expiry is null ? "no expiry" : $"expires {expiry:dd MMM yyyy}"));
        await _log.LogAsync(Uid, $"Shared '{d.FileName}' with {target.Email} ({permission})");
        await _notify.NotifyAsync(target.Id, $"{User.Identity?.Name} shared '{d.FileName}' with you", "/Documents/SharedWithMe");
        return RedirectToAction(nameof(Share), new { id });
    }
 
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Revoke(int shareId)
    {
        var s = await _db.SharedDocuments.Include(x => x.Document).Include(x => x.SharedWithUser).FirstOrDefaultAsync(x => x.ShareId == shareId);
        if (s is null || s.Document!.UserId != Uid) return NotFound();
        await RemoveShareAsync(s);
        await _db.SaveChangesAsync();
        TempData["Msg"] = $"Access removed for {s.SharedWithUser?.Email}.";
        return RedirectToAction(nameof(Share), new { id = s.DocumentId });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> RevokeAll(int id)
    {
        var d = await _db.Documents.Include(x => x.Shares).ThenInclude(s => s.SharedWithUser).FirstOrDefaultAsync(x => x.DocumentId == id && x.UserId == Uid);
        if (d is null) return NotFound();
        var shares = d.Shares.ToList();
        foreach (var s in shares) { s.Document = d; await RemoveShareAsync(s); }
        await _db.SaveChangesAsync();
        TempData["Msg"] = shares.Count == 0 ? "Nothing to revoke." : $"Revoked {shares.Count} share(s).";
        return RedirectToAction(nameof(Share), new { id });
    }

    // Removes one share, writes the audit + activity trail and tells the recipient. Caller saves.
    private async Task RemoveShareAsync(SharedDocument s)
    {
        _db.SharedDocuments.Remove(s);
        _db.DocumentAccessLogs.Add(new DocumentAccessLog
        {
            DocumentId = s.DocumentId, ActorId = Uid, ActorEmail = User.Identity?.Name ?? "unknown",
            Type = AccessType.ShareRevoked, TargetEmail = s.SharedWithUser?.Email, Detail = s.Permission.ToString()
        });
        _db.ActivityLogs.Add(new ActivityLog { UserId = Uid, Action = $"Revoked share on '{s.Document!.FileName}' from {s.SharedWithUser?.Email}" });
        await _notify.NotifyAsync(s.SharedWithUserId, $"Your access to '{s.Document.FileName}' was removed", "/Documents/SharedWithMe");
    }

    // ---------- Download history + share audit log (owner only) ----------
    [HttpGet]
    public async Task<IActionResult> History(int id, string? kind)
    {
        var d = await OwnedAsync(id);
        if (d is null) return NotFound();
        var all = _db.DocumentAccessLogs.Where(l => l.DocumentId == id);
        ViewBag.Doc = d; ViewBag.Kind = kind ?? "all";
        ViewBag.Downloads = await all.CountAsync(l => l.Type == AccessType.Download || l.Type == AccessType.DownloadVersion);
        ViewBag.Viewers = await all.Where(l => l.Type != AccessType.ShareGranted && l.Type != AccessType.ShareUpdated && l.Type != AccessType.ShareRevoked)
            .Select(l => l.ActorEmail).Distinct().CountAsync();
        ViewBag.ShareEvents = await all.CountAsync(l => l.Type == AccessType.ShareGranted || l.Type == AccessType.ShareUpdated || l.Type == AccessType.ShareRevoked);
        var q = kind switch
        {
            "downloads" => all.Where(l => l.Type == AccessType.Preview || l.Type == AccessType.Download || l.Type == AccessType.DownloadVersion),
            "shares" => all.Where(l => l.Type == AccessType.ShareGranted || l.Type == AccessType.ShareUpdated || l.Type == AccessType.ShareRevoked),
            _ => all
        };
        return View(await q.OrderByDescending(l => l.At).Take(200).ToListAsync());
    }

    public async Task<IActionResult> SharedWithMe()
    {
        var now = DateTime.UtcNow;
        var list = await _db.SharedDocuments.Include(s => s.Document).ThenInclude(d => d!.Owner)
            .Where(s => s.SharedWithUserId == Uid && !s.Document!.IsDeleted && s.Document.Status == DocumentStatus.Ready && (s.ExpiresAt == null || s.ExpiresAt > now))
            .OrderByDescending(s => s.SharedAt).ToListAsync();
        return View(list);
    }
 
    // ---------- Level 3: submit assignment to a faculty member ----------
    [HttpGet]
    public async Task<IActionResult> Submit(int id, int? assignmentId)
    {
        var d = await OwnedAsync(id);
        if (d is null || d.IsDeleted || d.Status != DocumentStatus.Ready) return NotFound();
        ViewBag.Faculty = await _users.GetUsersInRoleAsync(Roles.Faculty);
        ViewBag.Assignments = await _db.Assignments.Include(a => a.Faculty).OrderBy(a => a.Deadline).ToListAsync();
        ViewBag.AssignmentId = assignmentId;
        return View(d);
    }
 
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Submit(int id, string? facultyId, string? title, int? assignmentId)
    {
        var d = await OwnedAsync(id);
        if (d is null || d.IsDeleted || d.Status != DocumentStatus.Ready) return NotFound();

        Assignment? assignment = null;
        if (assignmentId.HasValue)
        {
            assignment = await _db.Assignments.FirstOrDefaultAsync(a => a.AssignmentId == assignmentId.Value);
            if (assignment is null) return NotFound();
            facultyId = assignment.FacultyId;                         // the assignment decides who reviews it
            if (string.IsNullOrWhiteSpace(title)) title = assignment.Title;
        }
        var faculty = await _users.FindByIdAsync(facultyId ?? "");
        if (faculty is null || !await _users.IsInRoleAsync(faculty, Roles.Faculty)) return NotFound();
        var subTitle = string.IsNullOrWhiteSpace(title) ? d.FileName : title.Trim();
        if (subTitle.Length > 150) subTitle = subTitle[..150];

        var now = DateTime.UtcNow;
        var late = AssignmentRules.IsLate(assignment?.Deadline, now);
        _db.Submissions.Add(new Submission
        {
            DocumentId = id, StudentId = Uid, FacultyId = faculty.Id, Title = subTitle, SubmittedAt = now,
            AssignmentId = assignment?.AssignmentId, Deadline = assignment?.Deadline, IsLate = late
        });
        var autoShared = !await _db.SharedDocuments.AnyAsync(s => s.DocumentId == id && s.SharedWithUserId == faculty.Id);
        if (autoShared)
            _db.SharedDocuments.Add(new SharedDocument { DocumentId = id, SharedWithUserId = faculty.Id, Permission = SharePermission.Download });
        await _db.SaveChangesAsync();
        if (autoShared) await _audit.LogAsync(id, Uid, User.Identity?.Name, AccessType.ShareGranted, faculty.Email, "Download, automatic: assignment submission");
        var lateText = late ? $" (late by {AssignmentRules.Span(now - assignment!.Deadline)})" : "";
        await _log.LogAsync(Uid, $"Submitted '{d.FileName}' to {faculty.Email}{lateText}");
        await _notify.NotifyAsync(faculty.Id, $"New submission '{subTitle}' from {User.Identity?.Name}{lateText}", "/Faculty");
        TempData["Msg"] = late ? $"Submitted, but it was late by {AssignmentRules.Span(now - assignment!.Deadline)}." : "Submitted for review.";
        return RedirectToAction(assignment is null ? nameof(Index) : nameof(MySubmissions));
    }

    // ---------- Level 2: version history ----------
    [HttpGet]
    public async Task<IActionResult> Versions(int id)
    {
        var d = await _db.Documents.Include(x => x.Versions).FirstOrDefaultAsync(x => x.DocumentId == id && x.UserId == Uid && !x.IsDeleted);
        return d is null ? NotFound() : View(d);
    }

    [HttpPost, ValidateAntiForgeryToken, EnableRateLimiting("upload")]
    public async Task<IActionResult> UploadVersion(int id, IFormFile? file)
    {
        var d = await _db.Documents.Include(x => x.Versions).FirstOrDefaultAsync(x => x.DocumentId == id && x.UserId == Uid && !x.IsDeleted);
        if (d is null) return NotFound();
        var ext = Path.GetExtension(file?.FileName ?? "");
        if (file is null || file.Length == 0 || file.Length > _maxBytes
            || !ext.Equals(Path.GetExtension(d.FileName), StringComparison.OrdinalIgnoreCase)
            || !await FileRules.SignatureMatchesAsync(file, ext))
        { TempData["Msg"] = "Choose a valid file of the same type (max size applies)."; return RedirectToAction(nameof(Versions), new { id }); }

        var user = (await _users.GetUserAsync(User))!;
        var (used, usedVersions) = await UsedBytesAsync();
        if (!QuotaRules.Fits(used, usedVersions, file.Length, user.StorageQuotaBytes))
        { TempData["Msg"] = "Storage quota exceeded."; return RedirectToAction(nameof(Versions), new { id }); }

        string newHash;
        await using (var hs = file.OpenReadStream()) newHash = await FileHash.Sha256Async(hs);
        if (FileHash.Same(newHash, d.ContentHash))
        { TempData["Msg"] = "This file is identical to the current version, so nothing was uploaded."; return RedirectToAction(nameof(Versions), new { id }); }

        var key = Guid.NewGuid().ToString("N") + ext.ToLowerInvariant();
        var error = await ScanAndStoreAsync(file, key, d.ContentType);
        if (error is not null) { TempData["Msg"] = error; return RedirectToAction(nameof(Versions), new { id }); }

        VersionRules.Replace(d, key, file.Length, newHash);
        await _db.SaveChangesAsync();
        await _log.LogAsync(Uid, $"Uploaded new version of '{d.FileName}'");
        TempData["Msg"] = "New version uploaded.";
        return RedirectToAction(nameof(Versions), new { id });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> RestoreVersion(int versionId)
    {
        var v = await _db.DocumentVersions.Include(x => x.Document).FirstOrDefaultAsync(x => x.VersionId == versionId);
        if (v is null || v.Document!.UserId != Uid || v.Document.IsDeleted) return NotFound();
        var d = v.Document;
        // swap: current file becomes a version, chosen version becomes current
        _db.DocumentVersions.Add(VersionRules.Restore(d, v));
        _db.DocumentVersions.Remove(v);
        await _db.SaveChangesAsync();
        await _log.LogAsync(Uid, $"Restored an earlier version of '{d.FileName}'");
        return RedirectToAction(nameof(Versions), new { id = d.DocumentId });
    }

    public async Task<IActionResult> DownloadVersion(int versionId)
    {
        var v = await _db.DocumentVersions.Include(x => x.Document).FirstOrDefaultAsync(x => x.VersionId == versionId);
        if (v is null || v.Document!.UserId != Uid) return NotFound();
        await _audit.LogAsync(v.DocumentId, Uid, User.Identity?.Name, AccessType.DownloadVersion, detail: $"Version {v.VersionNo}");
        return File(await _storage.OpenReadAsync(v.StoredName), v.Document.ContentType, v.FileName);
    }

    // ---------- Integrity verification + duplicate detection ----------
    [HttpGet]
    public async Task<IActionResult> Integrity()
    {
        var docs = await _db.Documents.Where(d => d.UserId == Uid && !d.IsDeleted && d.Status == DocumentStatus.Ready).OrderBy(d => d.FileName).ToListAsync();
        ViewBag.Groups = FileHash.DuplicateGroups(docs);
        return View(docs);
    }

    // Verifies one document, updates its status and returns a human-readable outcome.
    private async Task<string> VerifyDocumentAsync(Document d)
    {
        var (result, actual) = await _integrity.CheckAsync(d.StoredName, d.ContentHash);
        d.IntegrityCheckedAt = DateTime.UtcNow;
        switch (result)
        {
            case VerifyResult.Ok: d.IntegrityOk = true; return $"'{d.FileName}' is intact.";
            case VerifyResult.NoBaseline:
                d.ContentHash = actual; d.IntegrityOk = true;
                return $"'{d.FileName}' had no recorded fingerprint; the current file was recorded as its baseline.";
            case VerifyResult.Missing:
                d.IntegrityOk = false;
                await _notify.NotifyAsync(d.UserId, $"'{d.FileName}' could not be read from storage", "/Documents/Integrity");
                return $"'{d.FileName}' could not be read from storage.";
            default:
                d.IntegrityOk = false;
                await _notify.NotifyAsync(d.UserId, $"Integrity check failed for '{d.FileName}': the stored file has changed", "/Documents/Integrity");
                return $"'{d.FileName}' FAILED the check: the stored file no longer matches its original fingerprint.";
        }
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Verify(int id, string? returnTo)
    {
        var d = await _db.Documents.FirstOrDefaultAsync(x => x.DocumentId == id && x.UserId == Uid && !x.IsDeleted && x.Status == DocumentStatus.Ready);
        if (d is null) return NotFound();
        var msg = await VerifyDocumentAsync(d);
        await _db.SaveChangesAsync();
        await _log.LogAsync(Uid, $"Integrity check: {msg}");
        TempData["Msg"] = msg;
        return returnTo == "versions" ? RedirectToAction(nameof(Versions), new { id }) : RedirectToAction(nameof(Integrity));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> VerifyAll()
    {
        var docs = await _db.Documents.Where(d => d.UserId == Uid && !d.IsDeleted && d.Status == DocumentStatus.Ready)
            .OrderBy(d => d.IntegrityCheckedAt).Take(50).ToListAsync();          // oldest check first, capped so one click stays quick
        int ok = 0, bad = 0;
        foreach (var d in docs) { await VerifyDocumentAsync(d); if (d.IntegrityOk == true) ok++; else bad++; }
        await _db.SaveChangesAsync();
        await _log.LogAsync(Uid, $"Verified {docs.Count} document(s): {ok} intact, {bad} failed");
        TempData["Msg"] = $"Checked {docs.Count} document(s): {ok} intact, {bad} failed.";
        return RedirectToAction(nameof(Integrity));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> VerifyVersion(int versionId)
    {
        var v = await _db.DocumentVersions.Include(x => x.Document).FirstOrDefaultAsync(x => x.VersionId == versionId);
        if (v is null || v.Document!.UserId != Uid) return NotFound();
        var (result, actual) = await _integrity.CheckAsync(v.StoredName, v.ContentHash);
        if (result == VerifyResult.NoBaseline) { v.ContentHash = actual; await _db.SaveChangesAsync(); }
        TempData["Msg"] = result switch
        {
            VerifyResult.Ok => $"Version {v.VersionNo} is intact.",
            VerifyResult.NoBaseline => $"Version {v.VersionNo} had no fingerprint; the current file was recorded as its baseline.",
            VerifyResult.Missing => $"Version {v.VersionNo} could not be read from storage.",
            _ => $"Version {v.VersionNo} FAILED the check: the stored file has changed."
        };
        await _log.LogAsync(Uid, $"Integrity check of version {v.VersionNo} of '{v.Document.FileName}': {result}");
        return RedirectToAction(nameof(Versions), new { id = v.DocumentId });
    }

    // ---------- Student: my submissions with feedback and comments ----------
    public async Task<IActionResult> MySubmissions()
    {
        var list = await _db.Submissions.Include(s => s.Faculty).Include(s => s.Document)
            .Include(s => s.Comments).ThenInclude(c => c.User)
            .Where(s => s.StudentId == Uid).OrderByDescending(s => s.SubmittedAt).ToListAsync();
        return View(list);
    }
}
