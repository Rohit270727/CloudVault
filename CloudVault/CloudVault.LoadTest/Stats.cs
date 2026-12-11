namespace CloudVault.LoadTest;

/// <summary>One finished HTTP request.</summary>
public record Sample(string Name, double Ms, int Status, bool Ok, bool Throttled);

public record Row(string Name, int Count, int Errors, int Throttled, double Min, double Avg, double P50, double P95, double P99, double Max);

public static class Stats
{
    /// <summary>Nearest-rank percentile of an already sorted list (p between 0 and 100).</summary>
    public static double Percentile(IReadOnlyList<double> sorted, double p)
    {
        if (sorted.Count == 0) return 0;
        var rank = (int)Math.Ceiling(Math.Clamp(p, 0, 100) / 100.0 * sorted.Count);
        return sorted[Math.Clamp(rank - 1, 0, sorted.Count - 1)];
    }

    public static Row Summarise(string name, IReadOnlyCollection<Sample> samples)
    {
        // Response times are taken from requests the server actually answered; refused (429) and failed requests would distort them.
        var ms = samples.Where(s => s.Ok).Select(s => s.Ms).OrderBy(x => x).ToList();
        return new Row(name, samples.Count, samples.Count(s => !s.Ok && !s.Throttled), samples.Count(s => s.Throttled),
            ms.Count == 0 ? 0 : ms[0], ms.Count == 0 ? 0 : ms.Average(), Percentile(ms, 50), Percentile(ms, 95), Percentile(ms, 99), ms.Count == 0 ? 0 : ms[^1]);
    }
}
