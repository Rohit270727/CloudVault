using System.Security.Cryptography;
using CloudVault.Models;

namespace CloudVault.Services;

public enum VerifyResult { Ok, Mismatch, NoBaseline, Missing }

/// <summary>SHA-256 helpers and the duplicate-grouping rule (pure, unit tested).</summary>
public static class FileHash
{
    public static async Task<string> Sha256Async(Stream s, CancellationToken ct = default)
    {
        using var sha = SHA256.Create();
        return Convert.ToHexString(await sha.ComputeHashAsync(s, ct)).ToLowerInvariant();
    }

    public static bool Same(string? a, string? b) => !string.IsNullOrEmpty(a) && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    public static string Short(string? hash) => string.IsNullOrEmpty(hash) ? "none" : hash[..Math.Min(12, hash.Length)];

    public static VerifyResult Compare(string? stored, string actual) =>
        string.IsNullOrEmpty(stored) ? VerifyResult.NoBaseline : Same(stored, actual) ? VerifyResult.Ok : VerifyResult.Mismatch;

    /// <summary>Documents with identical content (same hash), two or more per group. Documents without a hash are ignored.</summary>
    public static List<List<Document>> DuplicateGroups(IEnumerable<Document> docs) =>
        docs.Where(d => !string.IsNullOrEmpty(d.ContentHash) && !d.IsDeleted && d.Status != DocumentStatus.Failed)
            .GroupBy(d => d.ContentHash!.ToLowerInvariant()).Where(g => g.Count() > 1)
            .Select(g => g.OrderBy(d => d.UploadDate).ToList()).OrderByDescending(g => g.Count).ToList();
}

/// <summary>Re-reads a stored file and compares its SHA-256 with the recorded one, so silent corruption or tampering is detected.</summary>
public class IntegrityService
{
    private readonly IFileStorage _storage;
    public IntegrityService(IFileStorage storage) => _storage = storage;

    public async Task<(VerifyResult Result, string? Actual)> CheckAsync(string storageKey, string? expectedHash, CancellationToken ct = default)
    {
        try
        {
            await using var s = await _storage.OpenReadAsync(storageKey);
            var actual = await FileHash.Sha256Async(s, ct);
            return (FileHash.Compare(expectedHash, actual), actual);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (VerifyResult.Missing, null);          // file gone from storage (or unreadable)
        }
    }
}
