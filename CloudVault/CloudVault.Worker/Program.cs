// A stand-alone job worker process. It has no web UI: it only claims jobs from the shared database and runs them.
// Start as many copies as you like (on one machine, or on several with a shared Storage:TempPath / Azure Blob storage);
// they compete for the same ProcessingJobs table, so the work is spread across them and a crashed copy loses nothing.
using CloudVault.Data;
using CloudVault.Services;
using Microsoft.EntityFrameworkCore;

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory      // so the appsettings.json next to the worker is the one that is read
});

// Local-disk storage and the staging folder must be the web app's folders. Find the CloudVault project folder
// (the one with CloudVault.csproj) above the build output, unless Storage:Root was given explicitly.
if (string.IsNullOrWhiteSpace(builder.Configuration["Storage:Root"]))
{
    for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        if (File.Exists(Path.Combine(dir.FullName, "CloudVault.csproj"))) { builder.Configuration["Storage:Root"] = dir.FullName; break; }
}

builder.Services.AddDbContext<ApplicationDbContext>(o => o.UseSqlServer(builder.Configuration.GetConnectionString("Default")));
builder.Services.AddCloudVaultProcessing(builder.Configuration);   // same registrations as the web app (JobWorkerHost reads Jobs:Workers)

var host = builder.Build();
host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Worker")
    .LogInformation("CloudVault worker process {Pid} starting; storage root: {Root}", Environment.ProcessId, builder.Configuration["Storage:Root"] ?? "(content root)");
host.Run();
