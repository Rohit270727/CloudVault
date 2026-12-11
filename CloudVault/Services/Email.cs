using System.Net;
using System.Net.Mail;
using System.Threading.Channels;
using Microsoft.AspNetCore.Hosting;

namespace CloudVault.Services;

public record EmailMessage(string To, string Subject, string HtmlBody);

public interface IEmailService { Task SendAsync(EmailMessage m, CancellationToken ct = default); }

/// <summary>Sends through any SMTP server (SendGrid SMTP relay, Gmail app password, Azure Communication Services SMTP...).
/// Configure Email:Host, Port, EnableSsl, User, Password, From.</summary>
public class SmtpEmailService : IEmailService
{
    private readonly IConfiguration _cfg;
    public SmtpEmailService(IConfiguration cfg) => _cfg = cfg;

    public async Task SendAsync(EmailMessage m, CancellationToken ct = default)
    {
        using var client = new SmtpClient(_cfg["Email:Host"], _cfg.GetValue("Email:Port", 587))
        {
            EnableSsl = _cfg.GetValue("Email:EnableSsl", true),
            Credentials = string.IsNullOrEmpty(_cfg["Email:User"]) ? null : new NetworkCredential(_cfg["Email:User"], _cfg["Email:Password"])
        };
        using var msg = new MailMessage(_cfg["Email:From"] ?? "no-reply@cloudvault.local", m.To, m.Subject, m.HtmlBody) { IsBodyHtml = true };
        await client.SendMailAsync(msg, ct);
    }
}

/// <summary>Development fallback: writes the email (including confirm / reset links) to the console log.</summary>
public class LogEmailService : IEmailService
{
    private readonly ILogger<LogEmailService> _log;
    public LogEmailService(ILogger<LogEmailService> log) => _log = log;
    public Task SendAsync(EmailMessage m, CancellationToken ct = default)
    {
        _log.LogWarning("EMAIL (not sent, no SMTP configured) to {To} | {Subject}\n{Body}", m.To, m.Subject, m.HtmlBody);
        return Task.CompletedTask;
    }
}

/// <summary>In-memory queue so a slow mail server never blocks a web request.
/// With more than one app instance, replace with Azure Storage Queue / Service Bus.</summary>
public class EmailQueue
{
    private readonly Channel<EmailMessage> _ch = Channel.CreateBounded<EmailMessage>(new BoundedChannelOptions(500) { FullMode = BoundedChannelFullMode.DropOldest });
    public void Enqueue(EmailMessage m) => _ch.Writer.TryWrite(m);
    public IAsyncEnumerable<EmailMessage> ReadAllAsync(CancellationToken ct) => _ch.Reader.ReadAllAsync(ct);
}

public class EmailWorker : BackgroundService
{
    private readonly EmailQueue _queue; private readonly IEmailService _mail; private readonly ILogger<EmailWorker> _log;
    public EmailWorker(EmailQueue q, IEmailService m, ILogger<EmailWorker> l) { _queue = q; _mail = m; _log = l; }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await foreach (var m in _queue.ReadAllAsync(ct))
        {
            for (var attempt = 1; attempt <= 3; attempt++)
            {
                try { await _mail.SendAsync(m, ct); break; }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log.LogWarning(ex, "Email to {To} failed (attempt {N})", m.To, attempt);
                    if (attempt < 3) await Task.Delay(TimeSpan.FromSeconds(5 * attempt), ct);
                }
            }
        }
    }
}
