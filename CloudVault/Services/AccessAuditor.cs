using CloudVault.Data;
using CloudVault.Models;

namespace CloudVault.Services;

/// <summary>Writes the per-document access history (downloads, previews) and share audit trail.</summary>
public class AccessAuditor
{
    private readonly ApplicationDbContext _db;
    public AccessAuditor(ApplicationDbContext db) => _db = db;

    public async Task LogAsync(int documentId, string? actorId, string? actorEmail, AccessType type, string? targetEmail = null, string? detail = null)
    {
        _db.DocumentAccessLogs.Add(new DocumentAccessLog
        {
            DocumentId = documentId, ActorId = actorId, ActorEmail = actorEmail ?? "unknown",
            Type = type, TargetEmail = targetEmail, Detail = detail?.Length > 200 ? detail[..200] : detail
        });
        await _db.SaveChangesAsync();
    }
}
