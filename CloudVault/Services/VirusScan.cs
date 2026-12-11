namespace CloudVault.Services;

public record ScanResult(bool Clean, string? Reason = null);

/// <summary>Hook for a malware scanner. Swap the registered implementation for ClamAV (clamd), Microsoft Defender for Storage, etc.</summary>
public interface IVirusScanner { Task<ScanResult> ScanAsync(string path, CancellationToken ct = default); }

/// <summary>Placeholder scanner: rejects the industry-standard EICAR test file so the pipeline can be demonstrated end to end.</summary>
public class EicarTestScanner : IVirusScanner
{
    private const string Eicar = @"X5O!P%@AP[4\PZX54(P^)7CC)7}$EICAR-STANDARD-ANTIVIRUS-TEST-FILE!$H+H*";

    public async Task<ScanResult> ScanAsync(string path, CancellationToken ct = default)
    {
        var bytes = await File.ReadAllBytesAsync(path, ct);
        return Contains(bytes) ? new ScanResult(false, "Malware signature detected (EICAR test file)") : new ScanResult(true);
    }

    public static bool Contains(byte[] data) =>
        System.Text.Encoding.Latin1.GetString(data).Contains(Eicar, StringComparison.Ordinal);
}

/// <summary>Real scanner: streams the file to a ClamAV daemon (clamd) over TCP using the INSTREAM command.
/// Run clamd as a container/sidecar and set Scanner:Provider=ClamAV, ClamAV:Host, ClamAV:Port (default 3310).</summary>
public class ClamAvScanner : IVirusScanner
{
    private readonly string _host; private readonly int _port;
    public ClamAvScanner(string host, int port = 3310) { _host = host; _port = port; }

    public async Task<ScanResult> ScanAsync(string path, CancellationToken ct = default)
    {
        using var client = new System.Net.Sockets.TcpClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        await client.ConnectAsync(_host, _port, timeout.Token);
        await using var net = client.GetStream();

        await net.WriteAsync(System.Text.Encoding.ASCII.GetBytes("zINSTREAM\0"), timeout.Token);
        await using (var fs = File.OpenRead(path))
        {
            var buf = new byte[64 * 1024];
            int n;
            while ((n = await fs.ReadAsync(buf, timeout.Token)) > 0)
            {
                await net.WriteAsync(BitConverter.GetBytes(System.Net.IPAddress.HostToNetworkOrder(n)), timeout.Token);   // 4-byte big-endian chunk length
                await net.WriteAsync(buf.AsMemory(0, n), timeout.Token);
            }
        }
        await net.WriteAsync(new byte[4], timeout.Token);   // zero-length chunk ends the stream
        await net.FlushAsync(timeout.Token);

        using var ms = new MemoryStream();
        var rb = new byte[1024]; int r;
        while ((r = await net.ReadAsync(rb, timeout.Token)) > 0) { ms.Write(rb, 0, r); if (rb[r - 1] == 0) break; }
        return Parse(System.Text.Encoding.ASCII.GetString(ms.ToArray()));
    }

    /// <summary>clamd answers "stream: OK", "stream: &lt;Name&gt; FOUND" or "... ERROR". Anything unexpected is treated as unsafe.</summary>
    public static ScanResult Parse(string reply)
    {
        reply = reply.Trim('\0', ' ', '\n', '\r');
        if (reply.EndsWith("OK", StringComparison.Ordinal)) return new ScanResult(true);
        if (reply.EndsWith("FOUND", StringComparison.Ordinal))
        {
            var name = reply.Replace("stream:", "").Replace("FOUND", "").Trim();
            return new ScanResult(false, $"Malware detected ({name})");
        }
        return new ScanResult(false, "Scanner error, file not accepted");
    }
}
