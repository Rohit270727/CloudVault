// CloudVault load test: N virtual students sign in at the same time, browse, and upload documents while the background
// workers scan and store them. It is a plain HTTP client (no packages), so it measures what a browser would experience.
// Usage and how to read the report: LOAD_TEST.md
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CloudVault.LoadTest;

var opt = Options.Parse(args);
if (opt.Help) { Options.PrintHelp(); return 0; }
var baseUri = new Uri(opt.BaseUrl.TrimEnd('/') + "/");
var samples = new List<Sample>(); var gate = new object();
var errorsSeen = new Dictionary<string, int>();

void Record(string name, double ms, int status, bool ok, bool throttled, string? note = null)
{
    lock (gate)
    {
        samples.Add(new Sample(name, ms, status, ok, throttled));
        if (!ok && !throttled && note is not null) errorsSeen[note] = errorsSeen.GetValueOrDefault(note) + 1;
    }
}

HttpClient NewClient()
{
    var handler = new HttpClientHandler { CookieContainer = new CookieContainer(), UseCookies = true, AllowAutoRedirect = true };
    // The development certificate of "dotnet run" is not trusted by default; accept it only for localhost.
    if (opt.Insecure && baseUri.IsLoopback) handler.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
    return new HttpClient(handler) { BaseAddress = baseUri, Timeout = TimeSpan.FromSeconds(opt.TimeoutSeconds) };
}

static string? Token(string html)
{
    var m = Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*?value=\"([^\"]+)\"");
    return m.Success ? WebUtility.HtmlDecode(m.Groups[1].Value) : null;
}

/// <summary>Sends a request, records its time under <paramref name="name"/>, and returns the response body (null on failure).</summary>
async Task<(HttpResponseMessage? Resp, string Body)> Timed(HttpClient c, string name, Func<HttpRequestMessage> make, Func<HttpResponseMessage, string, bool>? isOk = null)
{
    var sw = Stopwatch.StartNew();
    try
    {
        using var req = make();
        var resp = await c.SendAsync(req);
        var body = await resp.Content.ReadAsStringAsync();
        sw.Stop();
        var throttled = (int)resp.StatusCode == 429;
        var ok = !throttled && resp.IsSuccessStatusCode && (isOk?.Invoke(resp, body) ?? true);
        Record(name, sw.Elapsed.TotalMilliseconds, (int)resp.StatusCode, ok, throttled, ok || throttled ? null : $"{name}: HTTP {(int)resp.StatusCode}{(resp.IsSuccessStatusCode ? " (unexpected page)" : "")}");
        return (resp, body);
    }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
    {
        sw.Stop();
        Record(name, sw.Elapsed.TotalMilliseconds, 0, false, false, $"{name}: {(ex is TaskCanceledException ? "timeout" : ex.Message)}");
        return (null, "");
    }
}

async Task<bool> Login(HttpClient c, string email, string password)
{
    var (_, form) = await Timed(c, "GET login page", () => new HttpRequestMessage(HttpMethod.Get, "Account/Login"));
    var token = Token(form);
    if (token is null) return false;
    var (resp, _) = await Timed(c, "POST login", () => new HttpRequestMessage(HttpMethod.Post, "Account/Login")
    {
        Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["Email"] = email, ["Password"] = password, ["RememberMe"] = "false", ["__RequestVerificationToken"] = token })
    }, (r, _) => r.RequestMessage?.RequestUri?.AbsolutePath.Contains("Login", StringComparison.OrdinalIgnoreCase) == false);   // a failed login re-shows the login page
    return resp is not null && resp.IsSuccessStatusCode && resp.RequestMessage?.RequestUri?.AbsolutePath.Contains("Login", StringComparison.OrdinalIgnoreCase) == false;
}

/// <summary>A tiny file with a valid signature (the app checks the first bytes) and unique content (the app skips identical files).</summary>
static byte[] MakeFile(int kb, string ext, int userNo, int n)
{
    var data = new byte[Math.Max(16, kb * 1024)];
    Random.Shared.NextBytes(data);
    byte[] head = ext switch { ".pdf" => "%PDF-1.4\n"u8.ToArray(), ".png" => new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, _ => new byte[] { 0x50, 0x4B, 0x03, 0x04 } };
    Array.Copy(head, data, Math.Min(head.Length, data.Length));
    var tag = Encoding.ASCII.GetBytes($"loadtest-{userNo}-{n}-{Guid.NewGuid():N}");
    Array.Copy(tag, 0, data, Math.Min(head.Length + 2, data.Length - tag.Length), Math.Min(tag.Length, data.Length - head.Length - 2));
    return data;
}

async Task<JsonDocument?> AdminStats(HttpClient client)
{
    try
    {
        var text = await client.GetStringAsync("Jobs/Stats");
        return JsonDocument.Parse(text);
    }
    catch { return null; }
}

// ---------------------------------------------------------------- run
Console.WriteLine($"CloudVault load test against {baseUri}");
Console.WriteLine($"  {opt.Users} virtual users, {opt.Uploads} upload(s) each of about {opt.FileKb} KB, {opt.BrowseRounds} browse round(s), prefix '{opt.Prefix}'");

using var probe = NewClient();
try { var h = await probe.GetAsync("health"); Console.WriteLine($"  health check: HTTP {(int)h.StatusCode}"); if (!h.IsSuccessStatusCode) { Console.WriteLine("The app is not healthy. Stop."); return 2; } }
catch (Exception ex) { Console.WriteLine($"Cannot reach the app: {ex.Message}"); return 2; }

HttpClient? admin = null; JsonDocument? before = null;
if (!string.IsNullOrEmpty(opt.AdminEmail) && !string.IsNullOrEmpty(opt.AdminPassword))
{
    admin = NewClient();
    var adminSamplesBefore = samples.Count;
    if (await Login(admin, opt.AdminEmail, opt.AdminPassword)) { before = await AdminStats(admin); Console.WriteLine(before is null ? "  admin signed in, but /Jobs/Stats could not be read" : "  admin signed in: job statistics will be included"); }
    else { Console.WriteLine("  admin sign-in failed: continuing without job statistics"); admin.Dispose(); admin = null; }
    lock (gate) { samples.RemoveRange(adminSamplesBefore, samples.Count - adminSamplesBefore); errorsSeen.Clear(); }   // admin set-up is not part of the measured load
}

var exts = new[] { ".pdf", ".png", ".docx" };
var uploadsOk = 0; var uploadsThrottled = 0; var uploadsRejected = 0; var loginFailed = 0;
var wall = Stopwatch.StartNew();
var startGate = new TaskCompletionSource();

async Task VirtualUser(int no)
{
    var email = $"{opt.Prefix}{no:000}@loadtest.local";
    using var c = NewClient();
    await startGate.Task;                                   // everyone begins together
    if (opt.RampSeconds > 0) await Task.Delay(TimeSpan.FromSeconds(opt.RampSeconds * (no - 1) / (double)Math.Max(1, opt.Users)));
    if (!await Login(c, email, opt.Password)) { Interlocked.Increment(ref loginFailed); return; }

    for (var round = 1; round <= opt.BrowseRounds; round++)
    {
        await Timed(c, "GET dashboard", () => new HttpRequestMessage(HttpMethod.Get, "Home/Dashboard"));
        await Timed(c, "GET my documents", () => new HttpRequestMessage(HttpMethod.Get, "Documents"));
    }
    for (var n = 1; n <= opt.Uploads; n++)
    {
        var (_, page) = await Timed(c, "GET upload page", () => new HttpRequestMessage(HttpMethod.Get, "Documents/Upload"));
        var token = Token(page);
        if (token is null) continue;
        var ext = exts[(no + n) % exts.Length];
        var bytes = MakeFile(opt.FileKb, ext, no, n);
        var (resp, body) = await Timed(c, "POST upload", () =>
        {
            var form = new MultipartFormDataContent();
            var file = new ByteArrayContent(bytes);
            file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
            form.Add(file, "files", $"loadtest-{no:000}-{n}{ext}");
            form.Add(new StringContent("Notes"), "category");
            form.Add(new StringContent("loadtest"), "tags");
            form.Add(new StringContent(token), "__RequestVerificationToken");
            return new HttpRequestMessage(HttpMethod.Post, "Documents/Upload") { Content = form };
        }, (r, _) => string.Equals(r.RequestMessage?.RequestUri?.AbsolutePath.TrimEnd('/'), "/Documents", StringComparison.OrdinalIgnoreCase));   // accepted uploads redirect to the list
        if (resp is null) continue;
        if ((int)resp.StatusCode == 429) Interlocked.Increment(ref uploadsThrottled);
        else if (resp.IsSuccessStatusCode && string.Equals(resp.RequestMessage?.RequestUri?.AbsolutePath.TrimEnd('/'), "/Documents", StringComparison.OrdinalIgnoreCase)) Interlocked.Increment(ref uploadsOk);
        else Interlocked.Increment(ref uploadsRejected);
        if (opt.ThinkMs > 0) await Task.Delay(opt.ThinkMs);
    }
}

var tasks = Enumerable.Range(1, opt.Users).Select(n => Task.Run(() => VirtualUser(n))).ToList();
startGate.SetResult();
await Task.WhenAll(tasks);
var requestsDone = wall.Elapsed;
Console.WriteLine($"  all users finished their requests in {requestsDone.TotalSeconds:0.0} s");

// Background jobs: wait until the queue is empty (this is the "drain time"), then read the statistics.
double? drainSeconds = null; JsonDocument? after = null;
if (admin is not null && uploadsOk > 0)
{
    Console.WriteLine("  waiting for the background workers to finish all jobs ...");
    var limit = DateTime.UtcNow.AddSeconds(opt.DrainTimeoutSeconds);
    while (DateTime.UtcNow < limit)
    {
        using var s = await AdminStats(admin);
        if (s is null) break;
        var queued = s.RootElement.GetProperty("queued").GetInt32(); var running = s.RootElement.GetProperty("running").GetInt32();
        if (queued == 0 && running == 0) { drainSeconds = (wall.Elapsed - requestsDone).TotalSeconds; break; }
        await Task.Delay(1000);
    }
    after = await AdminStats(admin);
}
wall.Stop();

// ---------------------------------------------------------------- report
var groups = samples.GroupBy(s => s.Name).Select(g => Stats.Summarise(g.Key, g.ToList())).OrderBy(r => r.Name).ToList();
var all = Stats.Summarise("ALL REQUESTS", samples);
var sb = new StringBuilder();
sb.AppendLine($"# CloudVault load test report");
sb.AppendLine();
sb.AppendLine($"- Date: {DateTime.Now:yyyy-MM-dd HH:mm:ss}   Target: {baseUri}");
sb.AppendLine($"- Virtual users: {opt.Users}, uploads per user: {opt.Uploads} (about {opt.FileKb} KB each), browse rounds: {opt.BrowseRounds}, ramp-up: {opt.RampSeconds} s");
sb.AppendLine($"- Time for all requests: {requestsDone.TotalSeconds:0.0} s, requests sent: {samples.Count}, throughput: {samples.Count / Math.Max(0.001, requestsDone.TotalSeconds):0.0} requests/s");
sb.AppendLine($"- Sign-in failures: {loginFailed}. Uploads accepted: {uploadsOk}, refused by rate limit (HTTP 429): {uploadsThrottled}, rejected by the app: {uploadsRejected}");
sb.AppendLine();
sb.AppendLine("| Request | Count | Errors | 429 | Min ms | Avg ms | p50 ms | p95 ms | p99 ms | Max ms |");
sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
foreach (var r in groups.Append(all))
    sb.AppendLine($"| {r.Name} | {r.Count} | {r.Errors} | {r.Throttled} | {r.Min:0} | {r.Avg:0} | {r.P50:0} | {r.P95:0} | {r.P99:0} | {r.Max:0} |");
sb.AppendLine();
sb.AppendLine("Response times count only requests that succeeded.");
if (errorsSeen.Count > 0)
{
    sb.AppendLine(); sb.AppendLine("## Errors seen");
    foreach (var (k, v) in errorsSeen.OrderByDescending(x => x.Value)) sb.AppendLine($"- {v} x {k}");
}
if (after is not null)
{
    var l = after.RootElement.GetProperty("last24h");
    double? D(string n) => l.GetProperty(n).ValueKind == JsonValueKind.Null ? null : l.GetProperty(n).GetDouble();
    string F(double? x) => x is null ? "-" : $"{x:0.0} s";
    sb.AppendLine(); sb.AppendLine("## Background jobs (from /Jobs/Stats)");
    sb.AppendLine($"- Time until the queue was empty after the last upload: {(drainSeconds is null ? "did not finish within the limit" : $"{drainSeconds:0.0} s")}");
    sb.AppendLine($"- Workers alive: {after.RootElement.GetProperty("aliveWorkers").GetInt32()} of {after.RootElement.GetProperty("totalWorkers").GetInt32()}");
    sb.AppendLine($"- Waiting time before a job started (median / 95th): {F(D("medianWaitSeconds"))} / {F(D("p95WaitSeconds"))}");
    sb.AppendLine($"- Run time of a job (median / 95th): {F(D("medianRunSeconds"))} / {F(D("p95RunSeconds"))}");
    sb.AppendLine($"- Failure rate (last 24 h): {l.GetProperty("failureRatePercent").GetDouble():0.0} %, jobs that needed a retry: {l.GetProperty("retried").GetInt32()}");
    if (before is not null)
    {
        var b = before.RootElement; var a = after.RootElement;
        sb.AppendLine($"- Jobs succeeded during this test: {a.GetProperty("succeeded").GetInt32() - b.GetProperty("succeeded").GetInt32()}, failed: {a.GetProperty("failed").GetInt32() - b.GetProperty("failed").GetInt32()}");
    }
}
Console.WriteLine();
Console.WriteLine(sb.ToString());
var file2 = Path.Combine(opt.OutDir, $"loadtest-report-{DateTime.Now:yyyyMMdd-HHmmss}.md");
Directory.CreateDirectory(opt.OutDir);
File.WriteAllText(file2, sb.ToString());
Console.WriteLine($"Report saved to {file2}");

var errorPct = samples.Count == 0 ? 100 : all.Errors * 100.0 / samples.Count;
var failed = errorPct > opt.MaxErrorPercent || loginFailed > 0;
Console.WriteLine(failed ? $"RESULT: FAIL (error rate {errorPct:0.0} %, limit {opt.MaxErrorPercent} %; sign-in failures {loginFailed})" : $"RESULT: PASS (error rate {errorPct:0.0} %)");
admin?.Dispose(); before?.Dispose(); after?.Dispose();
return failed ? 1 : 0;

/// <summary>Command line: --name value pairs.</summary>
class Options
{
    public string BaseUrl = "https://localhost:5001", Prefix = "loadtest", Password = "LoadTest@123", AdminEmail = "", AdminPassword = "", OutDir = ".";
    public int Users = 10, Uploads = 3, FileKb = 200, BrowseRounds = 5, TimeoutSeconds = 60, RampSeconds = 0, ThinkMs = 0, DrainTimeoutSeconds = 300;
    public double MaxErrorPercent = 1;
    public bool Insecure = true, Help;

    public static Options Parse(string[] args)
    {
        var o = new Options();
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (a is "-h" or "--help") { o.Help = true; continue; }
            if (!a.StartsWith("--")) continue;
            var key = a[2..].ToLowerInvariant();
            var val = i + 1 < args.Length && !args[i + 1].StartsWith("--") ? args[++i] : "true";
            switch (key)
            {
                case "base-url": o.BaseUrl = val; break;
                case "users": o.Users = Math.Clamp(int.Parse(val), 1, 500); break;
                case "uploads": o.Uploads = Math.Clamp(int.Parse(val), 0, 100); break;
                case "file-kb": o.FileKb = Math.Clamp(int.Parse(val), 1, 10000); break;
                case "browse-rounds": o.BrowseRounds = Math.Clamp(int.Parse(val), 0, 1000); break;
                case "password": o.Password = val; break;
                case "prefix": o.Prefix = val; break;
                case "admin-email": o.AdminEmail = val; break;
                case "admin-password": o.AdminPassword = val; break;
                case "timeout": o.TimeoutSeconds = Math.Clamp(int.Parse(val), 5, 600); break;
                case "ramp": o.RampSeconds = Math.Clamp(int.Parse(val), 0, 3600); break;
                case "think-ms": o.ThinkMs = Math.Clamp(int.Parse(val), 0, 60000); break;
                case "drain-timeout": o.DrainTimeoutSeconds = Math.Clamp(int.Parse(val), 5, 3600); break;
                case "max-error-percent": o.MaxErrorPercent = double.Parse(val, System.Globalization.CultureInfo.InvariantCulture); break;
                case "out": o.OutDir = val; break;
                case "insecure": o.Insecure = !val.Equals("false", StringComparison.OrdinalIgnoreCase); break;
                default: Console.WriteLine($"Unknown option --{key} (see --help)"); break;
            }
        }
        return o;
    }

    public static void PrintHelp() => Console.WriteLine("""
        CloudVault load test. Options (all optional):
          --base-url <url>          app address                          (https://localhost:5001)
          --users <n>               simultaneous virtual students, 1-500 (10)   accounts must exist: Admin > Load test
          --uploads <n>             uploads per user                     (3)
          --file-kb <n>             size of each uploaded file in KB     (200)
          --browse-rounds <n>       dashboard + document list visits     (5)
          --ramp <seconds>          spread the users' start over time    (0 = everyone at once)
          --think-ms <ms>           pause between uploads                (0)
          --password <pw>           password of the test accounts        (LoadTest@123)
          --prefix <text>           account name prefix                  (loadtest)
          --admin-email / --admin-password   enables job statistics and waiting for the queue to drain
          --drain-timeout <s>       how long to wait for the queue       (300)
          --max-error-percent <p>   RESULT fails above this error rate   (1)
          --timeout <s>             per-request timeout                  (60)
          --out <folder>            where the report .md is written      (.)
          --insecure false          do not accept the dev certificate on localhost
        """);
}
