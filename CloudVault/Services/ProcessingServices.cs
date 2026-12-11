using CloudVault.Data;

namespace CloudVault.Services;

public static class ProcessingServices
{
    /// <summary>Everything a process needs to run jobs. Used by the web app and by the stand-alone CloudVault.Worker,
    /// so both behave identically. The caller registers ApplicationDbContext.</summary>
    public static IServiceCollection AddCloudVaultProcessing(this IServiceCollection services, IConfiguration cfg)
    {
        // Storage: "Local" for development, "Azure" for Azure Blob Storage.
        if (cfg["Storage:Provider"] == "Azure") services.AddSingleton<IFileStorage, AzureBlobFileStorage>();
        else services.AddSingleton<IFileStorage, LocalFileStorage>();

        // Email: real SMTP when Email:Host is set, otherwise links are written to the log.
        if (!string.IsNullOrWhiteSpace(cfg["Email:Host"])) services.AddSingleton<IEmailService, SmtpEmailService>();
        else services.AddSingleton<IEmailService, LogEmailService>();
        services.AddSingleton<EmailQueue>();
        services.AddHostedService<EmailWorker>();

        // Virus scanner
        if (cfg["Scanner:Provider"] == "ClamAV")
            services.AddSingleton<IVirusScanner>(new ClamAvScanner(cfg["ClamAV:Host"] ?? "localhost", cfg.GetValue("ClamAV:Port", 3310)));
        else
            services.AddSingleton<IVirusScanner, EicarTestScanner>();   // development placeholder: only catches the EICAR test file

        services.AddSingleton<MaintenanceState>();      // Phase 7: set while a restore runs, so workers pause
        services.AddScoped<ActivityLogger>();
        services.AddScoped<Notifier>();
        services.AddScoped<JobQueue>();
        services.AddSingleton<UploadStaging>();
        services.AddSingleton<UploadJobHandler>();
        services.AddHostedService<JobWorkerHost>();
        return services;
    }
}
