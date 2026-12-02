using System.Collections.Concurrent;

namespace FleetBench.Services;

public sealed record AttemptWindow(int Count, DateTimeOffset WindowStart);

public sealed class LoginRateLimiter
{
    private const long SweepIntervalMs = 60_000;
    private readonly ConcurrentDictionary<string, AttemptWindow> _attempts = new();
    private long _lastSweepAt = Environment.TickCount64;

    public static string KeyFor(HttpContext context)
        => context.Connection.RemoteIpAddress?.ToString() ?? "unknown";

    public bool TryAcquire(string key, int maxAttempts, TimeSpan window)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, 1);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(window, TimeSpan.Zero);

        MaybeSweep(window);
        var now = DateTimeOffset.UtcNow;
        var entry = _attempts.AddOrUpdate(key,
            _ => new AttemptWindow(1, now),
            (_, previous) => now - previous.WindowStart >= window
                ? new AttemptWindow(1, now)
                : previous with { Count = Math.Min(previous.Count + 1, maxAttempts + 1) });

        return entry.Count <= maxAttempts;
    }

    public void Clear(string key) => _attempts.TryRemove(key, out _);

    private void MaybeSweep(TimeSpan window)
    {
        var now = Environment.TickCount64;
        var previous = Interlocked.Read(ref _lastSweepAt);
        if (now - previous < SweepIntervalMs)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _lastSweepAt, now, previous) != previous)
        {
            return;
        }

        var cutoff = DateTimeOffset.UtcNow - window;
        foreach (var (key, entry) in _attempts)
        {
            if (entry.WindowStart < cutoff)
            {
                _attempts.TryRemove(new KeyValuePair<string, AttemptWindow>(key, entry));
            }
        }
    }
}
