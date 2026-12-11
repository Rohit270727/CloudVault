using CloudVault.Data;
using Microsoft.EntityFrameworkCore;

namespace CloudVault.Services;

/// <summary>Background worker: permanently deletes recycle-bin items older than 30 days (file + row).</summary>
public class RecycleBinPurger : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<RecycleBinPurger> _logger;
    public RecycleBinPurger(IServiceScopeFactory scopes, ILogger<RecycleBinPurger> logger) { _scopes = scopes; _logger = logger; }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var scope = _scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var storage = scope.ServiceProvider.GetRequiredService<IFileStorage>();
                var cutoff = DateTime.UtcNow.AddDays(-30);
                var old = await db.Documents.Include(d => d.Versions).Where(d => d.IsDeleted && d.DeletedAt != null && d.DeletedAt < cutoff).ToListAsync(ct);
                foreach (var d in old) { foreach (var v in d.Versions) await storage.DeleteAsync(v.StoredName); await storage.DeleteAsync(d.StoredName); db.Documents.Remove(d); }
                if (old.Count > 0) { await db.SaveChangesAsync(ct); _logger.LogInformation("Purged {Count} old documents", old.Count); }
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogError(ex, "Recycle bin purge failed"); }
            await Task.Delay(TimeSpan.FromHours(6), ct);
        }
    }
}
