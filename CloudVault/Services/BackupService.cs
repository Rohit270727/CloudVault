using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Azure;
using CloudVault.Data;
using CloudVault.Models;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace CloudVault.Services;

/// <summary>Shared by the web app and the worker process. While a restore runs, workers stop claiming jobs and the web app answers 503.
/// The gate allows only one backup or restore at a time.</summary>
public class MaintenanceState
{
    private bool _restoring;
    public bool IsRestoring { get => Volatile.Read(ref _restoring); set => Volatile.Write(ref _restoring, value); }
    public readonly SemaphoreSlim Gate = new(1, 1);
}

public record BackupFileEntry(string Key, long Size, string Sha256);

/// <summary>manifest.json inside every backup zip: what was saved, and the SHA-256 of every part so damage is detected before a restore.</summary>
public class BackupManifest
{
    public int Version { get; set; } = 1;
    public DateTime CreatedUtc { get; set; }
    public string Kind { get; set; } = "manual";
    public string CreatedBy { get; set; } = "";
    public string Database { get; set; } = "";
    public string? LastMigration { get; set; }            // newest applied EF migration, so a backup from a newer schema is refused
    public string StorageProvider { get; set; } = "Local";
    public long DatabaseBytes { get; set; }
    public string DatabaseSha256 { get; set; } = "";
    public int FileCount { get; set; }
    public long FileBytes { get; set; }
    public List<BackupFileEntry> Files { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
}

public record BackupInfo(string Name, long SizeBytes, DateTime CreatedUtc, BackupManifest? Manifest, string? Problem);

/// <summary>Backs up the SQL Server database (native BACKUP DATABASE, COPY_ONLY) together with every stored document file
/// (current files and old versions, read through IFileStorage so Local and Azure Blob both work) into one zip.
/// Restore verifies the zip first, takes an automatic safety backup, then puts the files back and restores the database.</summary>
public class BackupService
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private readonly ApplicationDbContext _db; private readonly IFileStorage _storage; private readonly IConfiguration _cfg;
    private readonly MaintenanceState _state; private readonly IHostEnvironment _env; private readonly ILogger<BackupService> _log;

    public BackupService(ApplicationDbContext db, IFileStorage storage, IConfiguration cfg, MaintenanceState state, IHostEnvironment env, ILogger<BackupService> log)
    { _db = db; _storage = storage; _cfg = cfg; _state = state; _env = env; _log = log; }

    private string Root => string.IsNullOrWhiteSpace(_cfg["Storage:Root"]) ? _env.ContentRootPath : _cfg["Storage:Root"]!;
    public string Dir { get { var p = _cfg["Backup:Path"] ?? "App_Data/backups"; return Path.IsPathRooted(p) ? p : Path.Combine(Root, p); } }
    /// <summary>Folder where SQL Server writes / reads its .bak. It must be writable by the SQL Server service and readable by this app. Default: the backup folder.</summary>
    private string SqlDir => string.IsNullOrWhiteSpace(_cfg["Backup:SqlPath"]) ? Dir : _cfg["Backup:SqlPath"]!;
    private int KeepLast => _cfg.GetValue("Backup:KeepLast", 10);

    private string PathOf(string name) => Path.Combine(Dir, name);                  // name is validated by every public method
    private string ConnectionString => _db.Database.GetConnectionString() ?? throw new InvalidOperationException("No database connection string.");
    private static string DbName(string cs) { var n = new SqlConnectionStringBuilder(cs).InitialCatalog; return string.IsNullOrWhiteSpace(n) ? throw new InvalidOperationException("The connection string has no Database name.") : n; }

    private static void NoAzureSql(string cs)
    {
        if (BackupRules.IsAzureSql(cs))
            throw new InvalidOperationException("Azure SQL does not support BACKUP DATABASE to a file. Use its automated backups / point-in-time restore (see DEPLOY.md); this page works with SQL Server, Express and LocalDB.");
    }

    // ---------------- list / info ----------------

    public List<BackupInfo> List()
    {
        if (!Directory.Exists(Dir)) return new();
        return Directory.EnumerateFiles(Dir, "cloudvault-backup-*.zip")
            .Select(p => Path.GetFileName(p)).Where(n => BackupRules.IsValidName(n)).Select(n => ReadInfo(n))
            .OrderByDescending(b => b.CreatedUtc).ToList();
    }

    public BackupInfo ReadInfo(string name)
    {
        var path = PathOf(name); var fi = new FileInfo(path);
        try
        {
            using var zip = ZipFile.OpenRead(path);
            var m = ReadManifest(zip);
            return new BackupInfo(name, fi.Length, m.CreatedUtc, m, null);
        }
        catch (Exception ex) { return new BackupInfo(name, fi.Exists ? fi.Length : 0, fi.Exists ? fi.LastWriteTimeUtc : DateTime.MinValue, null, "Not a readable CloudVault backup: " + ex.Message); }
    }

    private static BackupManifest ReadManifest(ZipArchive zip)
    {
        var e = zip.GetEntry("manifest.json") ?? throw new InvalidDataException("manifest.json is missing");
        using var s = e.Open();
        var m = JsonSerializer.Deserialize<BackupManifest>(s, JsonOpts) ?? throw new InvalidDataException("manifest.json is empty");
        if (m.Version != 1) throw new InvalidDataException($"unsupported backup version {m.Version}");
        return m;
    }

    // ---------------- create ----------------

    public async Task<BackupInfo> CreateAsync(BackupKind kind, string by, CancellationToken ct = default)
    {
        if (!await _state.Gate.WaitAsync(0, ct)) throw new InvalidOperationException("Another backup or restore is already running.");
        try
        {
            var info = await CreateCoreAsync(kind, by, ct);
            if (kind == BackupKind.Scheduled) ApplyRetention();
            return info;
        }
        finally { _state.Gate.Release(); }
    }

    private async Task<BackupInfo> CreateCoreAsync(BackupKind kind, string by, CancellationToken ct)
    {
        var cs = ConnectionString; NoAzureSql(cs);
        Directory.CreateDirectory(Dir); Directory.CreateDirectory(SqlDir);
        var created = DateTime.UtcNow; string name;
        while (File.Exists(PathOf(name = BackupRules.NewName(created, kind)))) created = created.AddSeconds(1);   // never overwrite
        var tag = Guid.NewGuid().ToString("N");
        var bakPath = Path.Combine(SqlDir, $"tmp-{tag}.bak");
        var zipTmp = Path.Combine(Dir, $"tmp-{tag}.zip.part");
        var manifest = new BackupManifest
        {
            CreatedUtc = created, Kind = BackupRules.KindText(kind), CreatedBy = by, Database = DbName(cs),
            StorageProvider = _cfg["Storage:Provider"] ?? "Local",
            LastMigration = (await _db.Database.GetAppliedMigrationsAsync(ct)).LastOrDefault()
        };
        try
        {
            // 1. database first, then files: every file the database refers to exists by the time we copy files (files added later are just extra)
            await BackupDatabaseAsync(cs, manifest.Database, bakPath, ct);

            var keys = (await _db.Documents.Select(d => d.StoredName).Union(_db.DocumentVersions.Select(v => v.StoredName)).ToListAsync(ct))
                .Where(k => BackupRules.IsSafeKey(k)).Distinct().OrderBy(k => k).ToList();

            await using (var zfs = new FileStream(zipTmp, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(zfs, ZipArchiveMode.Create))
            {
                var dbEntry = zip.CreateEntry("database.bak", CompressionLevel.Fastest);
                await using (var es = dbEntry.Open())
                await using (var src = File.OpenRead(bakPath))
                {
                    var (h, n) = await CopyHashAsync(src, es, ct);
                    manifest.DatabaseSha256 = h; manifest.DatabaseBytes = n;
                }
                foreach (var key in keys)
                {
                    var s = await TryOpenAsync(key);
                    if (s is null) { manifest.Warnings.Add($"{key}: not found in storage (still being processed, or already purged); not in this backup"); continue; }
                    await using (s)
                    {
                        var entry = zip.CreateEntry("files/" + key, CompressionLevel.NoCompression);   // PDF / DOCX / PNG / JPG are already compressed
                        await using var es = entry.Open();
                        var (h, n) = await CopyHashAsync(s, es, ct);
                        manifest.Files.Add(new BackupFileEntry(key, n, h));
                    }
                }
                manifest.FileCount = manifest.Files.Count; manifest.FileBytes = manifest.Files.Sum(f => f.Size);
                var me = zip.CreateEntry("manifest.json", CompressionLevel.Optimal);
                await using (var ms = me.Open()) await JsonSerializer.SerializeAsync(ms, manifest, JsonOpts, ct);
            }
            File.Move(zipTmp, PathOf(name));
            _log.LogInformation("Backup {Name} created: {Files} files, {Bytes} bytes of documents", name, manifest.FileCount, manifest.FileBytes);
            return ReadInfo(name);
        }
        finally { TryDelete(bakPath); TryDelete(zipTmp); }
    }

    private static async Task BackupDatabaseAsync(string cs, string db, string bakPath, CancellationToken ct)
    {
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 0;                                   // large databases can take a while
        // COPY_ONLY: does not disturb any other backup plan the DBA runs. The path is a parameter, never concatenated.
        cmd.CommandText = $"BACKUP DATABASE {BackupRules.QuoteName(db)} TO DISK = @p WITH INIT, COPY_ONLY, CHECKSUM";
        cmd.Parameters.AddWithValue("@p", bakPath);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task<Stream?> TryOpenAsync(string key)
    {
        try { return await _storage.OpenReadAsync(key); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (RequestFailedException ex) when (ex.Status == 404) { return null; }
    }

    private static async Task<(string Hash, long Bytes)> CopyHashAsync(Stream src, Stream dst, CancellationToken ct)
    {
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buf = new byte[81920]; long total = 0; int n;
        while ((n = await src.ReadAsync(buf.AsMemory(0, buf.Length), ct)) > 0)
        {
            h.AppendData(buf, 0, n);
            await dst.WriteAsync(buf.AsMemory(0, n), ct);
            total += n;
        }
        return (Convert.ToHexString(h.GetHashAndReset()).ToLowerInvariant(), total);
    }

    private static async Task<string> HashEntryAsync(ZipArchiveEntry e, CancellationToken ct)
    {
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var s = e.Open();
        var buf = new byte[81920]; int n;
        while ((n = await s.ReadAsync(buf.AsMemory(0, buf.Length), ct)) > 0) h.AppendData(buf, 0, n);
        return Convert.ToHexString(h.GetHashAndReset()).ToLowerInvariant();
    }

    private static void TryDelete(string path) { try { if (File.Exists(path)) File.Delete(path); } catch { /* best effort */ } }

    private void ApplyRetention()
    {
        var scheduled = List().Where(b => b.Manifest?.Kind == "scheduled").Select(b => (b.Name, b.CreatedUtc));
        foreach (var n in BackupRules.ToDelete(scheduled, KeepLast)) { TryDelete(PathOf(n)); _log.LogInformation("Retention: deleted old scheduled backup {Name}", n); }
    }

    // ---------------- verify ----------------

    /// <summary>Re-reads the whole zip and compares every checksum. Returns the problems found; an empty list means the backup is intact.</summary>
    public async Task<List<string>> VerifyAsync(string name, CancellationToken ct = default)
    {
        var problems = new List<string>();
        if (!BackupRules.IsValidName(name) || !File.Exists(PathOf(name))) { problems.Add("Backup not found."); return problems; }
        try
        {
            using var zip = ZipFile.OpenRead(PathOf(name));
            var m = ReadManifest(zip);
            var db = zip.GetEntry("database.bak");
            if (db is null) problems.Add("database.bak is missing");
            else if (await HashEntryAsync(db, ct) != m.DatabaseSha256) problems.Add("database.bak is damaged (checksum differs)");
            foreach (var f in m.Files)
            {
                if (!BackupRules.IsSafeKey(f.Key)) { problems.Add($"unsafe file name in manifest: {f.Key}"); continue; }
                var e = zip.GetEntry("files/" + f.Key);
                if (e is null) problems.Add($"file {f.Key} is missing");
                else if (await HashEntryAsync(e, ct) != f.Sha256) problems.Add($"file {f.Key} is damaged (checksum differs)");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { problems.Add("Cannot read the backup: " + ex.Message); }
        return problems;
    }

    // ---------------- restore ----------------

    /// <summary>Order matters: verify (nothing touched yet) -> safety backup -> pause workers -> files -> database -> migrate -> resume.</summary>
    public async Task<string> RestoreAsync(string name, string by, CancellationToken ct = default)
    {
        if (!BackupRules.IsValidName(name) || !File.Exists(PathOf(name))) throw new InvalidOperationException("Backup not found.");
        if (!await _state.Gate.WaitAsync(0, ct)) throw new InvalidOperationException("Another backup or restore is already running.");
        try
        {
            var cs = ConnectionString; NoAzureSql(cs);
            var problems = await VerifyAsync(name, ct);
            if (problems.Count > 0) throw new InvalidOperationException("The backup failed verification, so nothing was changed: " + problems[0]);

            using var zip = ZipFile.OpenRead(PathOf(name));
            var m = ReadManifest(zip);
            var known = _db.Database.GetMigrations().ToHashSet();
            if (m.LastMigration is not null && known.Count > 0 && !known.Contains(m.LastMigration))
                throw new InvalidOperationException($"This backup comes from a newer database schema ({m.LastMigration}) than this version of the app knows. Nothing was changed.");

            try { await CreateCoreAsync(BackupKind.PreRestore, by + " (automatic, before restore)", ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            { throw new InvalidOperationException("The automatic safety backup failed, so the restore was not started: " + ex.Message); }

            _state.IsRestoring = true;
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(3), ct);                          // let in-flight requests and the job that is running now finish

                foreach (var f in m.Files)                                              // 1. files (extra files do no harm if the database step fails)
                {
                    await using var es = zip.GetEntry("files/" + f.Key)!.Open();
                    await _storage.SaveAsync(f.Key, es, FileRules.AllowedTypes.TryGetValue(Path.GetExtension(f.Key), out var ctype) ? ctype : "application/octet-stream");
                }

                var bak = Path.Combine(SqlDir, $"restore-{Guid.NewGuid():N}.bak");      // 2. database
                Directory.CreateDirectory(SqlDir);
                try
                {
                    using (var es = zip.GetEntry("database.bak")!.Open())
                    await using (var fs = File.Create(bak)) await es.CopyToAsync(fs, ct);
                    await RestoreDatabaseAsync(cs, bak, ct);
                }
                finally { TryDelete(bak); }

                SqlConnection.ClearAllPools();                                          // old pooled connections point at the replaced database
                await _db.Database.MigrateAsync(ct);                                    // an older backup is brought up to this version's schema
            }
            finally { _state.IsRestoring = false; }

            _log.LogWarning("Database and files restored from {Name} by {By}", name, by);
            return $"Restored {m.Files.Count} file(s) and the database from {name}. A safety copy of the previous state was saved as a 'prerestore' backup.";
        }
        finally { _state.Gate.Release(); }
    }

    private static async Task RestoreDatabaseAsync(string cs, string bak, CancellationToken ct)
    {
        var b = new SqlConnectionStringBuilder(cs);
        var db = DbName(cs); var q = BackupRules.QuoteName(db);
        b.InitialCatalog = "master"; b.Pooling = false;                                  // cannot restore a database from inside itself
        await using var conn = new SqlConnection(b.ConnectionString);
        await conn.OpenAsync(ct);

        async Task Run(string sql, string? path, CancellationToken token)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandTimeout = 0; cmd.CommandText = sql;
            if (path is not null) cmd.Parameters.AddWithValue("@p", path);
            await cmd.ExecuteNonQueryAsync(token);
        }

        await Run($"ALTER DATABASE {q} SET SINGLE_USER WITH ROLLBACK IMMEDIATE", null, ct);   // kicks out every other connection
        try { await Run($"RESTORE DATABASE {q} FROM DISK = @p WITH REPLACE, RECOVERY, CHECKSUM", bak, ct); }
        finally { await Run($"ALTER DATABASE {q} SET MULTI_USER", null, CancellationToken.None); }   // always give the database back, even if the restore failed
    }

    // ---------------- import / download / delete ----------------

    /// <summary>Adds a backup zip made elsewhere (for example on another computer) to the list. It is checked, not trusted: restore verifies it again.</summary>
    public async Task<BackupInfo> ImportAsync(Stream upload, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Dir);
        var tmp = Path.Combine(Dir, $"tmp-{Guid.NewGuid():N}.zip.part");
        string name;
        try
        {
            await using (var fs = File.Create(tmp)) await upload.CopyToAsync(fs, ct);
            try
            {
                using var zip = ZipFile.OpenRead(tmp);
                ReadManifest(zip);
                if (zip.GetEntry("database.bak") is null) throw new InvalidDataException("database.bak is missing");
            }
            catch (InvalidDataException ex) { throw new InvalidOperationException("That file is not a CloudVault backup: " + ex.Message); }
            var created = DateTime.UtcNow;
            while (File.Exists(PathOf(name = BackupRules.NewName(created, BackupKind.Uploaded)))) created = created.AddSeconds(1);
            File.Move(tmp, PathOf(name));
        }
        finally { TryDelete(tmp); }
        return ReadInfo(name);
    }

    public FileStream? OpenDownload(string name) =>
        BackupRules.IsValidName(name) && File.Exists(PathOf(name)) ? new FileStream(PathOf(name), FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true) : null;

    public bool Delete(string name)
    {
        if (!BackupRules.IsValidName(name) || !File.Exists(PathOf(name))) return false;
        File.Delete(PathOf(name)); return true;
    }
}

/// <summary>Optional automatic backups: Backup:AutoIntervalHours (0 = off). Checks every 5 minutes; keeps the newest Backup:KeepLast scheduled backups.</summary>
public class BackupScheduler : BackgroundService
{
    private readonly IServiceScopeFactory _scopes; private readonly IConfiguration _cfg; private readonly ILogger<BackupScheduler> _log;
    public BackupScheduler(IServiceScopeFactory scopes, IConfiguration cfg, ILogger<BackupScheduler> log) { _scopes = scopes; _cfg = cfg; _log = log; }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var hours = _cfg.GetValue("Backup:AutoIntervalHours", 0.0);
        if (hours <= 0) return;
        _log.LogInformation("Automatic backups every {Hours} hour(s)", hours);
        try { await Task.Delay(TimeSpan.FromSeconds(30), ct); } catch (OperationCanceledException) { return; }
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var scope = _scopes.CreateScope();
                var svc = scope.ServiceProvider.GetRequiredService<BackupService>();
                DateTime? last = svc.List().Where(b => b.Manifest?.Kind == "scheduled").Select(b => (DateTime?)b.CreatedUtc).Max();
                if (BackupRules.IsDue(last, DateTime.UtcNow, hours)) await svc.CreateAsync(BackupKind.Scheduled, "scheduler", ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { _log.LogError(ex, "Scheduled backup failed"); }
            try { await Task.Delay(TimeSpan.FromMinutes(5), ct); } catch (OperationCanceledException) { break; }
        }
    }
}
