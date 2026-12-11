using System.Threading.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using CloudVault.Data;
using CloudVault.Models;
using CloudVault.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDbContext<ApplicationDbContext>(o =>
    o.UseSqlServer(builder.Configuration.GetConnectionString("Default")));

builder.Services.AddDefaultIdentity<ApplicationUser>(o =>
{
    o.Password.RequiredLength = 8;
    o.Password.RequireDigit = true;
    o.Password.RequireUppercase = true;
    o.Lockout.MaxFailedAccessAttempts = 5;           // brute-force protection
    o.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(10);
    o.User.RequireUniqueEmail = true;
    o.SignIn.RequireConfirmedAccount = true;         // must click the emailed link before logging in
}).AddRoles<IdentityRole>().AddEntityFrameworkStores<ApplicationDbContext>()
  .AddSignInManager<ActiveUserSignInManager>();

// Re-check the security stamp / active flag on every request so deactivating a user ends their session at once.
builder.Services.Configure<SecurityStampValidatorOptions>(o => o.ValidationInterval = TimeSpan.Zero);

builder.Services.ConfigureApplicationCookie(o =>
{
    o.LoginPath = "/Account/Login";
    o.AccessDeniedPath = "/Account/Denied";
});

builder.Services.AddScoped<AccessAuditor>();
builder.Services.AddScoped<IntegrityService>();
builder.Services.AddHostedService<RecycleBinPurger>();
builder.Services.AddHostedService<DeadlineReminderWorker>();

// Phase 6: storage, email, scanner, job queue and the in-process job workers (Jobs:Workers). More workers can run as separate processes (CloudVault.Worker).
builder.Services.AddCloudVaultProcessing(builder.Configuration);

// Phase 7: backup and restore (database + documents), with optional automatic backups (Backup:AutoIntervalHours).
builder.Services.AddScoped<BackupService>();
builder.Services.AddHostedService<BackupScheduler>();

// Application Insights (monitoring) only when a connection string is configured.
if (!string.IsNullOrWhiteSpace(builder.Configuration["APPLICATIONINSIGHTS_CONNECTION_STRING"])
    || !string.IsNullOrWhiteSpace(builder.Configuration["ApplicationInsights:ConnectionString"]))
    builder.Services.AddApplicationInsightsTelemetry();
builder.Services.AddHealthChecks().AddDbContextCheck<ApplicationDbContext>();

builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = 429;
    // Per user (falls back to IP when not signed in), so one heavy user cannot lock everyone out.
    static string Key(HttpContext c) => c.User.Identity?.IsAuthenticated == true
        ? "u:" + c.User.Identity.Name : "ip:" + (c.Connection.RemoteIpAddress?.ToString() ?? "unknown");
    o.AddPolicy("upload", c => RateLimitPartition.GetFixedWindowLimiter(Key(c),
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 20, Window = TimeSpan.FromMinutes(1) }));
    // Register / forgot password / resend: stops people using the site to spam emails.
    o.AddPolicy("auth", c => RateLimitPartition.GetFixedWindowLimiter(Key(c),
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1) }));
});

// A batch upload carries up to MaxBatchFiles files in one request, so the request limits scale with it.
var batchLimit = builder.Configuration.GetValue<long>("Storage:MaxFileBytes") * builder.Configuration.GetValue("Storage:MaxBatchFiles", 10) + 1024 * 1024;
builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(o => o.MultipartBodyLengthLimit = batchLimit);
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = batchLimit);

// Behind Azure App Service the app sees http; trust the proxy headers so generated links (emails) use https.
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    o.KnownNetworks.Clear(); o.KnownProxies.Clear();
});

builder.Services.AddControllersWithViews();

var app = builder.Build();

app.UseForwardedHeaders();

// Phase 7: while a backup is being restored the database is replaced, so answer 503 instead of failing at random.
app.Use(async (ctx, next) =>
{
    if (ctx.RequestServices.GetRequiredService<MaintenanceState>().IsRestoring && !ctx.Request.Path.StartsWithSegments("/health"))
    {
        ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        ctx.Response.Headers.RetryAfter = "30";
        await ctx.Response.WriteAsync("CloudVault is being restored from a backup. Please try again in a minute.");
        return;
    }
    await next();
});
if (!app.Environment.IsDevelopment()) { app.UseExceptionHandler("/Home/Error"); app.UseHsts(); }

app.UseHttpsRedirection();
app.UseStaticFiles();
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();   // after authentication so limits are per user

app.MapHealthChecks("/health");
app.MapControllerRoute("default", "{controller=Home}/{action=Index}/{id?}");

// Create database, roles and the first admin account.
using (var scope = app.Services.CreateScope())
{
    var sp = scope.ServiceProvider;
    await sp.GetRequiredService<ApplicationDbContext>().Database.MigrateAsync();
    var roles = sp.GetRequiredService<RoleManager<IdentityRole>>();
    foreach (var r in Roles.All)
        if (!await roles.RoleExistsAsync(r)) await roles.CreateAsync(new IdentityRole(r));

    var users = sp.GetRequiredService<UserManager<ApplicationUser>>();
    // Password comes from user-secrets (development) or the SeedAdmin__Password environment variable / App Service setting (production).
    var email = builder.Configuration["SeedAdmin:Email"];
    var seedPassword = builder.Configuration["SeedAdmin:Password"];
    if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(seedPassword))
        app.Logger.LogWarning("SeedAdmin:Email / SeedAdmin:Password not set: no admin account was created.");
    else if (await users.FindByEmailAsync(email) is null)
    {
        var admin = new ApplicationUser { UserName = email, Email = email, FullName = "Administrator", EmailConfirmed = true };
        var result = await users.CreateAsync(admin, seedPassword);
        if (result.Succeeded) await users.AddToRoleAsync(admin, Roles.Admin);
        else app.Logger.LogError("Admin seed failed: {Errors}", string.Join("; ", result.Errors.Select(e => e.Description)));
    }
}

app.Run();
