using System.Collections.Concurrent;

namespace Mosaic.Server.RateLimiting;

/// <summary>Single-instance fixed-window limiter with deterministic idle-bucket reclamation.</summary>
public sealed class WindowLimiter(TimeProvider timeProvider)
{
    private const int CleanupThreshold = 256;
    private readonly ConcurrentDictionary<string, Bucket> _buckets = new(StringComparer.Ordinal);
    private int _sinceCleanup;

    public bool TryAcquire(string key, int limit, TimeSpan window)
    {
        if (limit <= 0) return true;
        var now = timeProvider.GetUtcNow().ToUnixTimeSeconds();
        var seconds = Math.Max(1L, (long)window.TotalSeconds);
        var bucket = _buckets.GetOrAdd(key, _ => new Bucket(now));
        try
        {
            lock (bucket)
            {
                if (now - bucket.WindowStart >= seconds)
                {
                    bucket.WindowStart = now;
                    bucket.Count = 0;
                }
                if (bucket.Count >= limit) return false;
                bucket.Count++;
                return true;
            }
        }
        finally
        {
            if (Interlocked.Increment(ref _sinceCleanup) >= CleanupThreshold) Sweep();
        }
    }

    public bool IsLimited(string key, int limit, TimeSpan window)
    {
        if (limit <= 0 || !_buckets.TryGetValue(key, out var bucket)) return false;
        var now = timeProvider.GetUtcNow().ToUnixTimeSeconds();
        var seconds = Math.Max(1L, (long)window.TotalSeconds);
        lock (bucket)
        {
            if (now - bucket.WindowStart >= seconds)
            {
                bucket.WindowStart = now;
                bucket.Count = 0;
            }
            return bucket.Count >= limit;
        }
    }

    private void Sweep()
    {
        var now = timeProvider.GetUtcNow().ToUnixTimeSeconds();
        foreach (var (key, bucket) in _buckets)
        {
            lock (bucket)
            {
                if (bucket.WindowStart + 86400 < now)
                    _buckets.TryRemove(new KeyValuePair<string, Bucket>(key, bucket));
            }
        }
        Interlocked.Exchange(ref _sinceCleanup, 0);
    }

    public void Reset() => _buckets.Clear();

    private sealed class Bucket(long windowStart)
    {
        public long WindowStart { get; set; } = windowStart;
        public int Count { get; set; }
    }
}
