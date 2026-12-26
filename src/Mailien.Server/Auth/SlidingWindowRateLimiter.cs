namespace Mailien.Server.Auth;

public sealed class SlidingWindowRateLimiter(int limit, TimeSpan window)
{
    readonly Lock syncLock = new();
    readonly int limit = limit;
    readonly TimeSpan window = window;
    readonly Dictionary<string, List<DateTimeOffset>> buckets = [with(StringComparer.Ordinal)];

    public (bool Allowed, int RetryAfterSec) AllowPair(string keyA, string keyB, DateTimeOffset now)
    {
        lock (syncLock)
        {
            var cutoff = now - this.window;
            if (buckets.Count > 10_000)
                PruneAllLocked(cutoff);

            var histA = PruneKeyLocked(keyA, cutoff);
            var histB = PruneKeyLocked(keyB, cutoff);

            var maxWait = TimeSpan.Zero;
            bool blocked = false;

            if (!string.IsNullOrEmpty(keyA) && histA.Count >= this.limit)
            {
                blocked = true;
                var wait = histA[0] + this.window - now;
                if (wait > maxWait) maxWait = wait;
            }
            if (!string.IsNullOrEmpty(keyB) && histB.Count >= this.limit)
            {
                blocked = true;
                var wait = histB[0] + this.window - now;
                if (wait > maxWait) maxWait = wait;
            }

            if (blocked)
            {
                int sec = Math.Max(1, (int)Math.Ceiling(maxWait.TotalSeconds));
                return (false, sec);
            }

            if (!string.IsNullOrEmpty(keyA))
            {
                histA.Add(now);
                buckets[keyA] = histA;
            }
            if (!string.IsNullOrEmpty(keyB) && keyB != keyA)
            {
                histB.Add(now);
                buckets[keyB] = histB;
            }

            return (true, 0);
        }
    }

    List<DateTimeOffset> PruneKeyLocked(string key, DateTimeOffset cutoff)
    {
        if (string.IsNullOrEmpty(key) || !buckets.TryGetValue(key, out var list))
            return [];

        _ = list.RemoveAll(t => t <= cutoff);
        if (list.Count == 0)
            _ = buckets.Remove(key);
        return list;
    }

    void PruneAllLocked(DateTimeOffset cutoff)
    {
        foreach (string? key in buckets.Keys.ToList())
        {
            var list = buckets[key];
            _ = list.RemoveAll(t => t <= cutoff);
            if (list.Count == 0)
                _ = buckets.Remove(key);
        }
    }
}
