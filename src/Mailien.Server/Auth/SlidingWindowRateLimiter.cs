namespace Mailien.Server.Auth;

public sealed class SlidingWindowRateLimiter
{
    private readonly Lock _lock = new();
    private readonly int _limit;
    private readonly TimeSpan _window;
    private readonly Dictionary<string, List<DateTimeOffset>> _buckets = new(StringComparer.Ordinal);

    public SlidingWindowRateLimiter(int limit, TimeSpan window)
    {
        _limit = limit;
        _window = window;
    }

    public (bool Allowed, int RetryAfterSec) AllowPair(string keyA, string keyB, DateTimeOffset now)
    {
        lock (_lock)
        {
            var cutoff = now - _window;
            if (_buckets.Count > 10_000)
                PruneAllLocked(cutoff);

            var histA = PruneKeyLocked(keyA, cutoff);
            var histB = PruneKeyLocked(keyB, cutoff);

            var maxWait = TimeSpan.Zero;
            bool blocked = false;

            if (!string.IsNullOrEmpty(keyA) && histA.Count >= _limit)
            {
                blocked = true;
                var wait = histA[0] + _window - now;
                if (wait > maxWait) maxWait = wait;
            }
            if (!string.IsNullOrEmpty(keyB) && histB.Count >= _limit)
            {
                blocked = true;
                var wait = histB[0] + _window - now;
                if (wait > maxWait) maxWait = wait;
            }

            if (blocked)
            {
                var sec = Math.Max(1, (int)Math.Ceiling(maxWait.TotalSeconds));
                return (false, sec);
            }

            if (!string.IsNullOrEmpty(keyA))
            {
                histA.Add(now);
                _buckets[keyA] = histA;
            }
            if (!string.IsNullOrEmpty(keyB) && keyB != keyA)
            {
                histB.Add(now);
                _buckets[keyB] = histB;
            }

            return (true, 0);
        }
    }

    private List<DateTimeOffset> PruneKeyLocked(string key, DateTimeOffset cutoff)
    {
        if (string.IsNullOrEmpty(key) || !_buckets.TryGetValue(key, out var list))
            return [];

        list.RemoveAll(t => t <= cutoff);
        if (list.Count == 0)
            _buckets.Remove(key);
        return list;
    }

    private void PruneAllLocked(DateTimeOffset cutoff)
    {
        foreach (var key in _buckets.Keys.ToList())
        {
            var list = _buckets[key];
            list.RemoveAll(t => t <= cutoff);
            if (list.Count == 0)
                _buckets.Remove(key);
        }
    }
}
