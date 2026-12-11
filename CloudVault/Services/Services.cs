using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using CloudVault.Data;
using CloudVault.Models;
using Microsoft.EntityFrameworkCore;
 
namespace CloudVault.Services;
 
/// <summary>Abstraction so the app can use local disk in development and Azure Blob Storage in the cloud.</summary>
public interface IFileStorage
{
    Task SaveAsync(string key, Stream content, string contentType);
    Task<Stream> OpenReadAsync(string key);
    Task DeleteAsync(string key);
}
 
public class LocalFileStorage : IFileStorage
{
    private readonly string _root;
    public LocalFileStorage(IConfiguration cfg, IHostEnvironment env)
    {
        // Storage:Root lets a separate worker process point at the web app's folder; empty = this app's own folder.
        var root = string.IsNullOrWhiteSpace(cfg["Storage:Root"]) ? env.ContentRootPath : cfg["Storage:Root"]!;
        _root = Path.Combine(root, cfg["Storage:LocalPath"] ?? "App_Data/uploads");
        Directory.CreateDirectory(_root);
    }
    // Keys are server-generated GUIDs; GetFileName blocks any path traversal.
    private string PathFor(string key) => Path.Combine(_root, Path.GetFileName(key));
    public async Task SaveAsync(string key, Stream content, string contentType)
    {
        await using var fs = File.Create(PathFor(key));
        await content.CopyToAsync(fs);
    }
    public Task<Stream> OpenReadAsync(string key) => Task.FromResult<Stream>(File.OpenRead(PathFor(key)));
    public Task DeleteAsync(string key) { var p = PathFor(key); if (File.Exists(p)) File.Delete(p); return Task.CompletedTask; }
}
 
public class AzureBlobFileStorage : IFileStorage
{
    private readonly BlobContainerClient _container;
    public AzureBlobFileStorage(IConfiguration cfg)
    {
        _container = new BlobContainerClient(cfg["Storage:AzureConnectionString"], cfg["Storage:AzureContainer"]);
        _container.CreateIfNotExists(PublicAccessType.None); // private container: files only reachable through the app
    }
    public async Task SaveAsync(string key, Stream content, string contentType) =>
        await _container.GetBlobClient(key).UploadAsync(content, new BlobUploadOptions { HttpHeaders = new BlobHttpHeaders { ContentType = contentType } });   // overwrites, so a retried job can safely write the same blob again
    public async Task<Stream> OpenReadAsync(string key) => await _container.GetBlobClient(key).OpenReadAsync();
    public async Task DeleteAsync(string key) => await _container.GetBlobClient(key).DeleteIfExistsAsync();

}
 
public class ActivityLogger
{
    private readonly ApplicationDbContext _db;
    public ActivityLogger(ApplicationDbContext db) => _db = db;
    public async Task LogAsync(string? userId, string action)
    {
        _db.ActivityLogs.Add(new ActivityLog { UserId = userId, Action = action });
        await _db.SaveChangesAsync();
    }
}
 
public class Notifier
{
    private readonly ApplicationDbContext _db; private readonly EmailQueue _mail; private readonly IConfiguration _cfg;
    public Notifier(ApplicationDbContext db, EmailQueue mail, IConfiguration cfg) { _db = db; _mail = mail; _cfg = cfg; }

    /// <summary>Creates the in-app notification (bell) and, unless disabled, queues an email copy.</summary>
    public async Task NotifyAsync(string userId, string message, string? url = null, bool email = true)
    {
        _db.Notifications.Add(new Notification { UserId = userId, Message = message, Url = url });
        await _db.SaveChangesAsync();

        if (!email || !_cfg.GetValue("Email:NotificationsEnabled", true)) return;
        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId);
        if (user?.Email is null || !user.EmailConfirmed) return;
        var link = url is null ? "" : $"<p><a href=\"{_cfg["App:BaseUrl"]}{url}\">Open CloudVault</a></p>";
        _mail.Enqueue(new EmailMessage(user.Email, "CloudVault notification", $"<p>{System.Net.WebUtility.HtmlEncode(message)}</p>{link}"));
    }
}
