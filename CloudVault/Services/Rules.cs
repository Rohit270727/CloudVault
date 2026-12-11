using CloudVault.Models;
using Microsoft.AspNetCore.Http;

namespace CloudVault.Services;

public enum AccessLevel { None, View, Download, Owner }

/// <summary>Pure authorization rule: who may open a document. Used by every download / preview.</summary>
public static class DocumentAccess
{
    public static AccessLevel Evaluate(Document doc, string userId, DateTime nowUtc)
    {
        if (doc.UserId == userId) return AccessLevel.Owner;                        // owner always sees own items (also in the bin)
        if (doc.IsDeleted || doc.Status != DocumentStatus.Ready) return AccessLevel.None;
        var share = doc.Shares.FirstOrDefault(s => s.SharedWithUserId == userId && (s.ExpiresAt == null || s.ExpiresAt > nowUtc));
        if (share is null) return AccessLevel.None;
        return share.Permission == SharePermission.Download ? AccessLevel.Download : AccessLevel.View;
    }
    public static bool CanDownload(AccessLevel a) => a is AccessLevel.Owner or AccessLevel.Download;
}

public static class QuotaRules
{
    /// <summary>Current files and kept versions both count toward the quota.</summary>
    public static bool Fits(long usedDocs, long usedVersions, long incoming, long quota) => usedDocs + usedVersions + incoming <= quota;
}

public static class VersionRules
{
    /// <summary>Uploading a new file: the current file becomes the newest earlier version.</summary>
    public static DocumentVersion Replace(Document d, string newKey, long newSize, string? newHash = null)
    {
        var old = new DocumentVersion { DocumentId = d.DocumentId, VersionNo = d.Versions.Count + 1, StoredName = d.StoredName, FileName = d.FileName, SizeBytes = d.SizeBytes, ContentHash = d.ContentHash };
        d.Versions.Add(old);
        d.StoredName = newKey; d.SizeBytes = newSize; d.ContentHash = newHash; d.UploadDate = DateTime.UtcNow;
        d.IntegrityOk = null; d.IntegrityCheckedAt = null;
        return old;
    }

    /// <summary>Restoring: swap the chosen version with the current file. Returns the record for the file that was current.</summary>
    public static DocumentVersion Restore(Document d, DocumentVersion v)
    {
        var old = new DocumentVersion { DocumentId = d.DocumentId, VersionNo = v.VersionNo, StoredName = d.StoredName, FileName = d.FileName, SizeBytes = d.SizeBytes, ContentHash = d.ContentHash };
        d.StoredName = v.StoredName; d.SizeBytes = v.SizeBytes; d.ContentHash = v.ContentHash;
        d.IntegrityOk = null; d.IntegrityCheckedAt = null;
        return old;
    }
}

public static class FileRules
{
    public static readonly Dictionary<string, string> AllowedTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".pdf"] = "application/pdf",
        [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg"
    };
    public static readonly string[] Categories = { "Assignments", "Notes", "Certificates", "Other" };

    /// <summary>Checks the first bytes (magic number) so a renamed .exe cannot pass as a PDF.</summary>
    public static bool SignatureMatches(byte[] head, int length, string ext)
    {
        if (length < 4) return false;
        return ext.ToLowerInvariant() switch
        {
            ".pdf" => head[0] == 0x25 && head[1] == 0x50 && head[2] == 0x44 && head[3] == 0x46,
            ".png" => head[0] == 0x89 && head[1] == 0x50 && head[2] == 0x4E && head[3] == 0x47,
            ".jpg" or ".jpeg" => head[0] == 0xFF && head[1] == 0xD8,
            ".docx" => head[0] == 0x50 && head[1] == 0x4B,   // ZIP container "PK"
            _ => false
        };
    }

    public static async Task<bool> SignatureMatchesAsync(IFormFile file, string ext)
    {
        var head = new byte[8];
        await using var s = file.OpenReadStream();
        var n = await s.ReadAsync(head, 0, head.Length);
        return SignatureMatches(head, n, ext);
    }
}

public static class TagRules
{
    public const int MaxTags = 8, MaxLength = 20;

    /// <summary>One tag: lower case, letters/digits/dash only, spaces become dashes, max 20 chars. Empty if nothing usable remains.</summary>
    public static string Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var sb = new System.Text.StringBuilder();
        foreach (var ch in raw.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch) || ch == '-') sb.Append(ch);
            else if (char.IsWhiteSpace(ch) && sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        var t = sb.ToString().Trim('-');
        return t.Length > MaxLength ? t[..MaxLength].TrimEnd('-') : t;
    }

    /// <summary>"Lab Report, exam; LAB report" -> [lab-report, exam]. Duplicates removed, at most 8 tags.</summary>
    public static List<string> Parse(string? raw) =>
        (raw ?? "").Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(Normalize).Where(t => t.Length > 0).Distinct().Take(MaxTags).ToList();

    public static string Serialize(IEnumerable<string> tags)
    {
        var list = tags.ToList();
        return list.Count == 0 ? "" : "," + string.Join(",", list) + ",";
    }

    public static List<string> Split(string? stored) =>
        (stored ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).ToList();
}

/// <summary>Search / filter / sort options of the My Documents page (bound from the query string).</summary>
public class DocumentFilter
{
    public string? Q { get; set; }              // file name or tag text
    public string? Category { get; set; }
    public string? Tag { get; set; }
    public string? Type { get; set; }           // pdf | docx | image
    public DateTime? From { get; set; }         // upload date, inclusive
    public DateTime? To { get; set; }           // upload date, inclusive
    public long? MinKb { get; set; }
    public long? MaxKb { get; set; }
    public bool Favorites { get; set; }
    public bool Bin { get; set; }
    public string? Sort { get; set; }           // newest (default) | oldest | name | size

    public bool HasAdvanced => !string.IsNullOrWhiteSpace(Tag) || !string.IsNullOrWhiteSpace(Type) || From != null || To != null || MinKb != null || MaxKb != null;

    public IQueryable<Document> Apply(IQueryable<Document> q)
    {
        q = q.Where(d => d.IsDeleted == Bin);
        if (!string.IsNullOrWhiteSpace(Q))
        {
            var text = Q.Trim(); var tagText = TagRules.Normalize(Q);
            q = tagText.Length > 0 ? q.Where(d => d.FileName.Contains(text) || d.Tags.Contains(tagText)) : q.Where(d => d.FileName.Contains(text));
        }
        if (!string.IsNullOrWhiteSpace(Category)) q = q.Where(d => d.Category == Category);
        var tag = TagRules.Normalize(Tag);
        if (tag.Length > 0) { var needle = "," + tag + ","; q = q.Where(d => d.Tags.Contains(needle)); }
        if (Favorites) q = q.Where(d => d.IsFavorite);
        q = (Type ?? "").ToLowerInvariant() switch
        {
            "pdf" => q.Where(d => d.ContentType == "application/pdf"),
            "docx" => q.Where(d => d.ContentType.Contains("wordprocessing")),
            "image" => q.Where(d => d.ContentType.StartsWith("image/")),
            _ => q
        };
        if (From != null) { var f = From.Value.Date; q = q.Where(d => d.UploadDate >= f); }
        if (To != null) { var t = To.Value.Date.AddDays(1); q = q.Where(d => d.UploadDate < t); }
        if (MinKb != null) { var b = MinKb.Value * 1024; q = q.Where(d => d.SizeBytes >= b); }
        if (MaxKb != null) { var b = MaxKb.Value * 1024; q = q.Where(d => d.SizeBytes <= b); }
        return (Sort ?? "").ToLowerInvariant() switch
        {
            "oldest" => q.OrderBy(d => d.UploadDate),
            "name" => q.OrderBy(d => d.FileName),
            "size" => q.OrderByDescending(d => d.SizeBytes),
            _ => q.OrderByDescending(d => d.UploadDate)
        };
    }
}

public static class ShareRules
{
    public static bool IsActive(SharedDocument s, DateTime nowUtc) => s.ExpiresAt == null || s.ExpiresAt > nowUtc;
    public static bool IsShareEvent(AccessType t) => t is AccessType.ShareGranted or AccessType.ShareUpdated or AccessType.ShareRevoked;
    public static bool IsUsageEvent(AccessType t) => !IsShareEvent(t);

    public static string Label(AccessType t) => t switch
    {
        AccessType.Preview => "Viewed",
        AccessType.Download => "Downloaded",
        AccessType.DownloadVersion => "Downloaded earlier version",
        AccessType.ShareGranted => "Shared",
        AccessType.ShareUpdated => "Share changed",
        AccessType.ShareRevoked => "Share revoked",
        _ => t.ToString()
    };
}

public static class AssignmentRules
{
    public static bool IsLate(DateTime? deadlineUtc, DateTime submittedAtUtc) => deadlineUtc.HasValue && submittedAtUtc > deadlineUtc.Value;

    public static TimeSpan? LateBy(DateTime? deadlineUtc, DateTime submittedAtUtc) =>
        IsLate(deadlineUtc, submittedAtUtc) ? submittedAtUtc - deadlineUtc!.Value : null;

    /// <summary>"3d 4h", "2h 5m", "12 min" (never "0 min").</summary>
    public static string Span(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = -t;
        if (t.TotalDays >= 1) return $"{(int)t.TotalDays}d {t.Hours}h";
        if (t.TotalHours >= 1) return $"{(int)t.TotalHours}h {t.Minutes}m";
        return $"{Math.Max(1, (int)t.TotalMinutes)} min";
    }

    /// <summary>What the student sees for an assignment: their latest submission status, or how urgent it is if they have not submitted.</summary>
    public static string StudentStatus(DateTime deadlineUtc, Submission? latest, DateTime nowUtc)
    {
        if (latest is not null) return latest.Status.ToString();
        if (deadlineUtc < nowUtc) return "Overdue";
        return deadlineUtc - nowUtc <= TimeSpan.FromHours(48) ? "Due soon" : "Not submitted";
    }

    /// <summary>Reminder window: the deadline is still ahead and within hoursBefore.</summary>
    public static bool ReminderDue(DateTime deadlineUtc, DateTime nowUtc, int hoursBefore) =>
        deadlineUtc > nowUtc && deadlineUtc - nowUtc <= TimeSpan.FromHours(hoursBefore);

    /// <summary>A datetime-local form value is the user's wall-clock time; store UTC.</summary>
    public static DateTime FromLocalInput(DateTime value) =>
        TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(value, DateTimeKind.Unspecified), TimeZoneInfo.Local);

    /// <summary>Latest submission per student (a student may resubmit after "needs changes").</summary>
    public static List<Submission> LatestPerStudent(IEnumerable<Submission> subs) =>
        subs.GroupBy(s => s.StudentId).Select(g => g.OrderByDescending(s => s.SubmittedAt).First()).ToList();
}
