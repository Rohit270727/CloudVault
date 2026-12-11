using CloudVault.Models;
using CloudVault.Services;
using Xunit;

namespace CloudVault.Tests;

public class DocumentAccessTests
{
    private static readonly DateTime Now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    private static Document Doc(params SharedDocument[] shares) =>
        new() { DocumentId = 1, UserId = "owner", Shares = shares.ToList() };

    [Fact] public void Owner_has_full_access() =>
        Assert.Equal(AccessLevel.Owner, DocumentAccess.Evaluate(Doc(), "owner", Now));

    [Fact] public void Stranger_has_no_access() =>
        Assert.Equal(AccessLevel.None, DocumentAccess.Evaluate(Doc(), "other", Now));

    [Fact] public void Download_share_allows_download()
    {
        var d = Doc(new SharedDocument { SharedWithUserId = "bob", Permission = SharePermission.Download });
        var a = DocumentAccess.Evaluate(d, "bob", Now);
        Assert.Equal(AccessLevel.Download, a);
        Assert.True(DocumentAccess.CanDownload(a));
    }

    [Fact] public void View_only_share_cannot_download()
    {
        var d = Doc(new SharedDocument { SharedWithUserId = "bob", Permission = SharePermission.View });
        var a = DocumentAccess.Evaluate(d, "bob", Now);
        Assert.Equal(AccessLevel.View, a);
        Assert.False(DocumentAccess.CanDownload(a));
    }

    [Fact] public void Expired_share_is_denied()
    {
        var d = Doc(new SharedDocument { SharedWithUserId = "bob", Permission = SharePermission.Download, ExpiresAt = Now.AddMinutes(-1) });
        Assert.Equal(AccessLevel.None, DocumentAccess.Evaluate(d, "bob", Now));
    }

    [Fact] public void Share_that_has_not_expired_is_allowed()
    {
        var d = Doc(new SharedDocument { SharedWithUserId = "bob", Permission = SharePermission.Download, ExpiresAt = Now.AddDays(1) });
        Assert.Equal(AccessLevel.Download, DocumentAccess.Evaluate(d, "bob", Now));
    }

    [Fact] public void Share_for_someone_else_does_not_help()
    {
        var d = Doc(new SharedDocument { SharedWithUserId = "alice", Permission = SharePermission.Download });
        Assert.Equal(AccessLevel.None, DocumentAccess.Evaluate(d, "bob", Now));
    }

    [Fact] public void Deleted_document_is_hidden_from_shared_users_but_not_owner()
    {
        var d = Doc(new SharedDocument { SharedWithUserId = "bob", Permission = SharePermission.Download });
        d.IsDeleted = true;
        Assert.Equal(AccessLevel.None, DocumentAccess.Evaluate(d, "bob", Now));
        Assert.Equal(AccessLevel.Owner, DocumentAccess.Evaluate(d, "owner", Now));
    }

    [Theory]
    [InlineData(DocumentStatus.Processing)]
    [InlineData(DocumentStatus.Failed)]
    public void Unfinished_document_is_hidden_from_shared_users(DocumentStatus status)
    {
        var d = Doc(new SharedDocument { SharedWithUserId = "bob", Permission = SharePermission.Download });
        d.Status = status;
        Assert.Equal(AccessLevel.None, DocumentAccess.Evaluate(d, "bob", Now));
    }
}

public class QuotaRulesTests
{
    [Fact] public void Exactly_at_quota_fits() => Assert.True(QuotaRules.Fits(60, 20, 20, 100));
    [Fact] public void One_byte_over_does_not_fit() => Assert.False(QuotaRules.Fits(60, 20, 21, 100));
    [Fact] public void Kept_versions_count_toward_quota() => Assert.False(QuotaRules.Fits(10, 90, 5, 100));
}

public class VersionRulesTests
{
    private static Document Doc() => new() { DocumentId = 7, FileName = "a.pdf", StoredName = "k2", SizeBytes = 200 };

    [Fact] public void Replace_keeps_the_old_file_as_a_version()
    {
        var d = Doc();
        var old = VersionRules.Replace(d, "k3", 300);
        Assert.Equal("k3", d.StoredName); Assert.Equal(300, d.SizeBytes);
        Assert.Single(d.Versions); Assert.Equal("k2", old.StoredName); Assert.Equal(1, old.VersionNo);
    }

    [Fact] public void Restore_swaps_current_and_chosen_version()
    {
        var d = Doc();
        var v = new DocumentVersion { VersionNo = 1, StoredName = "k1", FileName = "a.pdf", SizeBytes = 100 };
        var swapped = VersionRules.Restore(d, v);
        Assert.Equal("k1", d.StoredName); Assert.Equal(100, d.SizeBytes);
        Assert.Equal("k2", swapped.StoredName); Assert.Equal(200, swapped.SizeBytes); Assert.Equal(1, swapped.VersionNo);
    }
}

public class FileRulesTests
{
    private static bool Check(string ext, params byte[] head)
    {
        var buf = new byte[8]; head.CopyTo(buf, 0);
        return FileRules.SignatureMatches(buf, head.Length, ext);
    }

    [Fact] public void Pdf_signature_accepted() => Assert.True(Check(".pdf", 0x25, 0x50, 0x44, 0x46));
    [Fact] public void Exe_renamed_to_pdf_rejected() => Assert.False(Check(".pdf", 0x4D, 0x5A, 0x90, 0x00));
    [Fact] public void Png_signature_accepted() => Assert.True(Check(".png", 0x89, 0x50, 0x4E, 0x47));
    [Fact] public void Jpeg_signature_accepted() => Assert.True(Check(".jpg", 0xFF, 0xD8, 0xFF, 0xE0));
    [Fact] public void Docx_zip_signature_accepted() => Assert.True(Check(".docx", 0x50, 0x4B, 0x03, 0x04));
    [Fact] public void Too_short_rejected() => Assert.False(Check(".pdf", 0x25, 0x50));
    [Fact] public void Unknown_extension_rejected() => Assert.False(Check(".exe", 0x4D, 0x5A, 0x90, 0x00));
    [Fact] public void Allowed_types_are_the_expected_five() => Assert.Equal(5, FileRules.AllowedTypes.Count);
}

public class VirusScanTests
{
    private static async Task<ScanResult> ScanAsync(string content)
    {
        var path = Path.GetTempFileName();
        try { await File.WriteAllTextAsync(path, content, System.Text.Encoding.Latin1); return await new EicarTestScanner().ScanAsync(path); }
        finally { File.Delete(path); }
    }

    [Fact] public async Task Eicar_test_file_is_rejected()
    {
        var r = await ScanAsync(@"X5O!P%@AP[4\PZX54(P^)7CC)7}$EICAR-STANDARD-ANTIVIRUS-TEST-FILE!$H+H*");
        Assert.False(r.Clean); Assert.Contains("EICAR", r.Reason);
    }

    [Fact] public async Task Eicar_hidden_inside_other_content_is_still_rejected()
    {
        var r = await ScanAsync("%PDF-1.4 junk " + @"X5O!P%@AP[4\PZX54(P^)7CC)7}$EICAR-STANDARD-ANTIVIRUS-TEST-FILE!$H+H*" + " more junk");
        Assert.False(r.Clean);
    }

    [Fact] public async Task Ordinary_content_is_clean() => Assert.True((await ScanAsync("%PDF-1.4 hello world")).Clean);
}

public class ClamAvScannerTests
{
    [Theory]
    [InlineData("stream: OK\0", true)]
    [InlineData("stream: Win.Test.EICAR_HDB-1 FOUND\0", false)]
    [InlineData("INSTREAM size limit exceeded. ERROR\0", false)]
    [InlineData("", false)]
    public void Reply_is_parsed_safely(string reply, bool clean) => Assert.Equal(clean, ClamAvScanner.Parse(reply).Clean);

    // Fake clamd: reads INSTREAM chunks, answers FOUND when the payload contains "EVIL", otherwise OK.
    private static async Task<(ScanResult result, int bytes)> ScanWithFakeDaemon(string content)
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        var server = Task.Run(async () =>
        {
            using var c = await listener.AcceptTcpClientAsync();
            await using var s = c.GetStream();
            var cmd = new byte[10]; var got = 0;
            while (got < 10) got += await s.ReadAsync(cmd, got, 10 - got);
            if (System.Text.Encoding.ASCII.GetString(cmd) != "zINSTREAM\0") return -1;
            using var payload = new MemoryStream();
            while (true)
            {
                var len = new byte[4]; got = 0;
                while (got < 4) got += await s.ReadAsync(len, got, 4 - got);
                var size = System.Net.IPAddress.NetworkToHostOrder(BitConverter.ToInt32(len, 0));
                if (size == 0) break;
                var chunk = new byte[size]; got = 0;
                while (got < size) got += await s.ReadAsync(chunk, got, size - got);
                payload.Write(chunk, 0, size);
            }
            var evil = System.Text.Encoding.ASCII.GetString(payload.ToArray()).Contains("EVIL");
            await s.WriteAsync(System.Text.Encoding.ASCII.GetBytes(evil ? "stream: Fake.Virus FOUND\0" : "stream: OK\0"));
            return (int)payload.Length;
        });
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, content);
            var r = await new ClamAvScanner("127.0.0.1", port).ScanAsync(path);
            return (r, await server);
        }
        finally { File.Delete(path); listener.Stop(); }
    }

    [Fact] public async Task Clean_file_streams_fully_and_passes()
    {
        var text = new string('a', 200_000);   // spans several 64 KB chunks
        var (r, bytes) = await ScanWithFakeDaemon(text);
        Assert.True(r.Clean); Assert.Equal(200_000, bytes);
    }

    [Fact] public async Task Infected_file_is_reported()
    {
        var (r, _) = await ScanWithFakeDaemon("hello EVIL payload");
        Assert.False(r.Clean); Assert.Contains("Fake.Virus", r.Reason);
    }
}

public class TagRulesTests
{
    [Fact] public void Normalize_lowercases_and_dashes_spaces() => Assert.Equal("lab-report", TagRules.Normalize("  Lab   Report "));
    [Fact] public void Normalize_drops_symbols_and_commas() => Assert.Equal("c-notes", TagRules.Normalize("C# notes!,"));
    [Fact] public void Normalize_empty_when_nothing_usable() => Assert.Equal("", TagRules.Normalize("!!! "));
    [Fact] public void Normalize_limits_length() => Assert.True(TagRules.Normalize(new string('a', 50)).Length <= TagRules.MaxLength);

    [Fact] public void Parse_removes_duplicates_ignoring_case() =>
        Assert.Equal(new[] { "exam", "lab" }, TagRules.Parse("Exam, LAB; exam"));
    [Fact] public void Parse_caps_the_number_of_tags() =>
        Assert.Equal(TagRules.MaxTags, TagRules.Parse(string.Join(",", Enumerable.Range(1, 20).Select(i => "t" + i))).Count);

    [Fact] public void Serialize_and_split_round_trip()
    {
        var stored = TagRules.Serialize(new[] { "a", "b" });
        Assert.Equal(",a,b,", stored);
        Assert.Equal(new[] { "a", "b" }, TagRules.Split(stored));
        Assert.Equal("", TagRules.Serialize(Array.Empty<string>()));
    }
}

public class DocumentFilterTests
{
    private static readonly DateTime D1 = new(2026, 1, 10, 9, 0, 0, DateTimeKind.Utc);

    private static IQueryable<Document> Data() => new List<Document>
    {
        new() { DocumentId = 1, FileName = "algo-notes.pdf", ContentType = "application/pdf", Category = "Notes", Tags = ",exam,algo,", SizeBytes = 200 * 1024, UploadDate = D1 },
        new() { DocumentId = 2, FileName = "report.docx", ContentType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document", Category = "Assignments", Tags = ",lab,", SizeBytes = 50 * 1024, UploadDate = D1.AddDays(5), IsFavorite = true },
        new() { DocumentId = 3, FileName = "photo.png", ContentType = "image/png", Category = "Other", Tags = "", SizeBytes = 900 * 1024, UploadDate = D1.AddDays(10) },
        new() { DocumentId = 4, FileName = "old.pdf", ContentType = "application/pdf", Category = "Notes", Tags = ",exam,", SizeBytes = 10 * 1024, UploadDate = D1.AddDays(-30), IsDeleted = true },
    }.AsQueryable();

    private static int[] Ids(DocumentFilter f) => f.Apply(Data()).Select(d => d.DocumentId).ToArray();

    [Fact] public void Default_shows_live_documents_newest_first() => Assert.Equal(new[] { 3, 2, 1 }, Ids(new()));
    [Fact] public void Bin_shows_only_deleted() => Assert.Equal(new[] { 4 }, Ids(new() { Bin = true }));
    [Fact] public void Search_matches_file_name() => Assert.Equal(new[] { 2 }, Ids(new() { Q = "report" }));
    [Fact] public void Search_also_matches_tags() => Assert.Equal(new[] { 1 }, Ids(new() { Q = "algo" }));
    [Fact] public void Tag_filter_matches_whole_tag_only() { Assert.Equal(new[] { 1 }, Ids(new() { Tag = "exam" })); Assert.Empty(Ids(new() { Tag = "exa" })); }
    [Fact] public void Type_filter_pdf() => Assert.Equal(new[] { 1 }, Ids(new() { Type = "pdf" }));
    [Fact] public void Type_filter_docx_and_image() { Assert.Equal(new[] { 2 }, Ids(new() { Type = "docx" })); Assert.Equal(new[] { 3 }, Ids(new() { Type = "image" })); }
    [Fact] public void Date_range_is_inclusive() => Assert.Equal(new[] { 2 }, Ids(new() { From = D1.AddDays(5), To = D1.AddDays(5) }));
    [Fact] public void Size_range_in_kb() => Assert.Equal(new[] { 1 }, Ids(new() { MinKb = 100, MaxKb = 500 }));
    [Fact] public void Favorites_only() => Assert.Equal(new[] { 2 }, Ids(new() { Favorites = true }));
    [Fact] public void Sort_by_name() => Assert.Equal(new[] { 1, 3, 2 }, Ids(new() { Sort = "name" }));
    [Fact] public void Sort_by_size_largest_first() => Assert.Equal(new[] { 3, 1, 2 }, Ids(new() { Sort = "size" }));
    [Fact] public void Filters_combine() => Assert.Equal(new[] { 1 }, Ids(new() { Category = "Notes", Type = "pdf", Tag = "algo" }));
}

public class ShareRulesTests
{
    private static readonly DateTime Now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact] public void Share_without_expiry_is_active() => Assert.True(ShareRules.IsActive(new SharedDocument(), Now));
    [Fact] public void Share_before_expiry_is_active() => Assert.True(ShareRules.IsActive(new SharedDocument { ExpiresAt = Now.AddHours(1) }, Now));
    [Fact] public void Share_after_expiry_is_not_active() => Assert.False(ShareRules.IsActive(new SharedDocument { ExpiresAt = Now.AddHours(-1) }, Now));

    [Theory]
    [InlineData(AccessType.ShareGranted)] [InlineData(AccessType.ShareUpdated)] [InlineData(AccessType.ShareRevoked)]
    public void Share_events_are_classified(AccessType t) { Assert.True(ShareRules.IsShareEvent(t)); Assert.False(ShareRules.IsUsageEvent(t)); }

    [Theory]
    [InlineData(AccessType.Preview)] [InlineData(AccessType.Download)] [InlineData(AccessType.DownloadVersion)]
    public void Usage_events_are_classified(AccessType t) { Assert.True(ShareRules.IsUsageEvent(t)); Assert.False(ShareRules.IsShareEvent(t)); }

    [Fact] public void Every_access_type_has_a_label() =>
        Assert.All(Enum.GetValues<AccessType>(), t => Assert.False(string.IsNullOrWhiteSpace(ShareRules.Label(t))));

    [Fact] public void Preview_is_labelled_viewed() => Assert.Equal("Viewed", ShareRules.Label(AccessType.Preview));
}

public class FileHashTests
{
    private static MemoryStream Bytes(string s) => new(System.Text.Encoding.UTF8.GetBytes(s));

    [Fact] public async Task Sha256_matches_the_known_vector() =>
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", await FileHash.Sha256Async(Bytes("abc")));

    [Fact] public async Task Different_content_gives_different_hash() =>
        Assert.NotEqual(await FileHash.Sha256Async(Bytes("a")), await FileHash.Sha256Async(Bytes("b")));

    [Fact] public void Same_ignores_case_and_rejects_empty()
    {
        Assert.True(FileHash.Same("ABC", "abc"));
        Assert.False(FileHash.Same(null, null));
        Assert.False(FileHash.Same("", ""));
    }

    [Fact] public void Compare_covers_all_outcomes()
    {
        Assert.Equal(VerifyResult.Ok, FileHash.Compare("aa", "AA"));
        Assert.Equal(VerifyResult.Mismatch, FileHash.Compare("aa", "bb"));
        Assert.Equal(VerifyResult.NoBaseline, FileHash.Compare(null, "bb"));
    }

    [Fact] public void Short_truncates_hash() { Assert.Equal("none", FileHash.Short(null)); Assert.Equal(12, FileHash.Short(new string('a', 64)).Length); }

    [Fact] public void Duplicate_groups_ignore_unique_deleted_failed_and_unhashed()
    {
        var docs = new List<Document>
        {
            new() { DocumentId = 1, ContentHash = "h1", UploadDate = new DateTime(2026, 1, 2) },
            new() { DocumentId = 2, ContentHash = "H1", UploadDate = new DateTime(2026, 1, 1) },
            new() { DocumentId = 3, ContentHash = "h1", IsDeleted = true },
            new() { DocumentId = 4, ContentHash = "h2" },
            new() { DocumentId = 5, ContentHash = null }, new() { DocumentId = 6, ContentHash = null },
            new() { DocumentId = 7, ContentHash = "h3", Status = DocumentStatus.Failed }, new() { DocumentId = 8, ContentHash = "h3" },
        };
        var groups = FileHash.DuplicateGroups(docs);
        Assert.Single(groups);
        Assert.Equal(new[] { 2, 1 }, groups[0].Select(d => d.DocumentId).ToArray());   // oldest first
    }
}

public class VersionHashTests
{
    [Fact] public void Replace_moves_the_old_hash_to_the_version_and_resets_the_check()
    {
        var d = new Document { StoredName = "k1", SizeBytes = 1, ContentHash = "old", IntegrityOk = true, IntegrityCheckedAt = DateTime.UtcNow };
        var v = VersionRules.Replace(d, "k2", 2, "new");
        Assert.Equal("old", v.ContentHash); Assert.Equal("new", d.ContentHash);
        Assert.Null(d.IntegrityOk); Assert.Null(d.IntegrityCheckedAt);
    }

    [Fact] public void Restore_swaps_hashes()
    {
        var d = new Document { StoredName = "k2", SizeBytes = 2, ContentHash = "cur" };
        var v = new DocumentVersion { VersionNo = 1, StoredName = "k1", SizeBytes = 1, ContentHash = "old" };
        var swapped = VersionRules.Restore(d, v);
        Assert.Equal("old", d.ContentHash); Assert.Equal("cur", swapped.ContentHash);
    }
}

public class IntegrityServiceTests
{
    private class MemoryStorage : IFileStorage
    {
        public Dictionary<string, byte[]> Files = new();
        public Task SaveAsync(string key, Stream content, string contentType) { var ms = new MemoryStream(); content.CopyTo(ms); Files[key] = ms.ToArray(); return Task.CompletedTask; }
        public Task<Stream> OpenReadAsync(string key) => Files.TryGetValue(key, out var b) ? Task.FromResult<Stream>(new MemoryStream(b)) : throw new FileNotFoundException(key);
        public Task DeleteAsync(string key) { Files.Remove(key); return Task.CompletedTask; }
    }

    private static async Task<(IntegrityService svc, MemoryStorage st, string hash)> Setup()
    {
        var st = new MemoryStorage(); st.Files["k"] = System.Text.Encoding.UTF8.GetBytes("hello");
        return (new IntegrityService(st), st, await FileHash.Sha256Async(new MemoryStream(st.Files["k"])));
    }

    [Fact] public async Task Untouched_file_is_ok() { var (svc, _, h) = await Setup(); Assert.Equal(VerifyResult.Ok, (await svc.CheckAsync("k", h)).Result); }

    [Fact] public async Task Modified_file_is_detected()
    {
        var (svc, st, h) = await Setup();
        st.Files["k"] = System.Text.Encoding.UTF8.GetBytes("hellO");      // one byte flipped
        Assert.Equal(VerifyResult.Mismatch, (await svc.CheckAsync("k", h)).Result);
    }

    [Fact] public async Task Missing_file_is_reported() { var (svc, st, h) = await Setup(); st.Files.Clear(); Assert.Equal(VerifyResult.Missing, (await svc.CheckAsync("k", h)).Result); }

    [Fact] public async Task No_baseline_returns_the_current_hash()
    {
        var (svc, _, h) = await Setup();
        var (r, actual) = await svc.CheckAsync("k", null);
        Assert.Equal(VerifyResult.NoBaseline, r); Assert.Equal(h, actual);
    }
}

public class AssignmentRulesTests
{
    private static readonly DateTime Deadline = new(2026, 3, 10, 18, 0, 0, DateTimeKind.Utc);

    [Fact] public void Submission_exactly_at_the_deadline_is_not_late() => Assert.False(AssignmentRules.IsLate(Deadline, Deadline));
    [Fact] public void Submission_after_the_deadline_is_late() => Assert.True(AssignmentRules.IsLate(Deadline, Deadline.AddMinutes(1)));
    [Fact] public void No_deadline_is_never_late() => Assert.False(AssignmentRules.IsLate(null, Deadline.AddYears(1)));
    [Fact] public void LateBy_reports_the_overrun() => Assert.Equal(TimeSpan.FromHours(3), AssignmentRules.LateBy(Deadline, Deadline.AddHours(3)));
    [Fact] public void LateBy_is_null_when_on_time() => Assert.Null(AssignmentRules.LateBy(Deadline, Deadline.AddHours(-1)));

    [Theory]
    [InlineData(30, "30 min")] [InlineData(0, "1 min")] [InlineData(125, "2h 5m")] [InlineData(60 * 27, "1d 3h")] [InlineData(-45, "45 min")]
    public void Span_is_readable(int minutes, string expected) => Assert.Equal(expected, AssignmentRules.Span(TimeSpan.FromMinutes(minutes)));

    [Fact] public void Status_overdue_when_nothing_submitted_after_deadline() => Assert.Equal("Overdue", AssignmentRules.StudentStatus(Deadline, null, Deadline.AddHours(1)));
    [Fact] public void Status_due_soon_within_48_hours() => Assert.Equal("Due soon", AssignmentRules.StudentStatus(Deadline, null, Deadline.AddHours(-47)));
    [Fact] public void Status_not_submitted_when_far_away() => Assert.Equal("Not submitted", AssignmentRules.StudentStatus(Deadline, null, Deadline.AddDays(-5)));
    [Fact] public void Status_follows_the_submission_once_submitted() =>
        Assert.Equal("NeedsChanges", AssignmentRules.StudentStatus(Deadline, new Submission { Status = SubmissionStatus.NeedsChanges }, Deadline.AddDays(9)));

    [Fact] public void Reminder_window_is_before_the_deadline_and_within_the_limit()
    {
        Assert.True(AssignmentRules.ReminderDue(Deadline, Deadline.AddHours(-23), 24));
        Assert.True(AssignmentRules.ReminderDue(Deadline, Deadline.AddHours(-24), 24));
        Assert.False(AssignmentRules.ReminderDue(Deadline, Deadline.AddHours(-25), 24));   // too early
        Assert.False(AssignmentRules.ReminderDue(Deadline, Deadline.AddMinutes(1), 24));   // already passed
    }

    [Fact] public void Latest_submission_per_student_wins()
    {
        var subs = new List<Submission>
        {
            new() { SubmissionId = 1, StudentId = "a", SubmittedAt = Deadline.AddDays(-2), Status = SubmissionStatus.NeedsChanges },
            new() { SubmissionId = 2, StudentId = "a", SubmittedAt = Deadline.AddDays(-1), Status = SubmissionStatus.Pending },
            new() { SubmissionId = 3, StudentId = "b", SubmittedAt = Deadline.AddDays(-3) },
        };
        var latest = AssignmentRules.LatestPerStudent(subs);
        Assert.Equal(2, latest.Count);
        Assert.Contains(latest, s => s.SubmissionId == 2);
        Assert.DoesNotContain(latest, s => s.SubmissionId == 1);
    }

    [Fact] public void Local_form_time_round_trips_through_utc()
    {
        var typed = new DateTime(2026, 1, 15, 10, 30, 0);
        Assert.Equal(typed, AssignmentRules.FromLocalInput(typed).ToLocalTime());
    }
}
