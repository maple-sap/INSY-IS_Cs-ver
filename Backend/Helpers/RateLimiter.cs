using System.Collections.Concurrent;

namespace SuaveApi.Helpers;

/// <summary>
/// "N attempts per window" limiter, keyed by anything (IP, email...).
/// Direct port of the createRateLimiter() helper from the Node server.js.
/// </summary>
public class RateLimiter
{
    private class Record
    {
        public int Count;
        public DateTime First;
    }

    private readonly int _max;
    private readonly TimeSpan _window;
    private readonly ConcurrentDictionary<string, Record> _hits = new();

    public RateLimiter(int max, TimeSpan window)
    {
        _max = max;
        _window = window;
    }

    /// <summary>Counts one attempt. Returns 0 if allowed, otherwise the seconds to wait.</summary>
    public int Hit(string key)
    {
        var now = DateTime.UtcNow;
        var rec = _hits.AddOrUpdate(key,
            _ => new Record { Count = 1, First = now },
            (_, existing) =>
            {
                if (now - existing.First > _window)
                {
                    existing.Count = 1;
                    existing.First = now;
                }
                else
                {
                    existing.Count++;
                }
                return existing;
            });

        if (rec.Count > _max)
        {
            var waitSeconds = (int)Math.Ceiling((rec.First + _window - now).TotalSeconds);
            return Math.Max(waitSeconds, 1);
        }
        return 0;
    }

    public void Sweep()
    {
        var now = DateTime.UtcNow;
        foreach (var kv in _hits)
        {
            if (now - kv.Value.First > _window)
            {
                _hits.TryRemove(kv.Key, out _);
            }
        }
    }
}

/// <summary>Holds every rate limiter used across the API, with the same limits as server.js.</summary>
public static class RateLimiters
{
    public static readonly RateLimiter LoginAttempts = new(5, TimeSpan.FromMinutes(15));
    public static readonly RateLimiter ForgotByEmail = new(3, TimeSpan.FromMinutes(15));
    public static readonly RateLimiter ForgotByIp = new(10, TimeSpan.FromHours(1));
    public static readonly RateLimiter ResetByIp = new(20, TimeSpan.FromMinutes(15));
    public static readonly RateLimiter ApiByIp = new(300, TimeSpan.FromMinutes(15));
    public static readonly RateLimiter WriteByIp = new(60, TimeSpan.FromMinutes(15));
    public static readonly RateLimiter StaffCodeByIp = new(5, TimeSpan.FromMinutes(15));
    public static readonly RateLimiter ResendVerifyByEmail = new(3, TimeSpan.FromMinutes(15));
    public static readonly RateLimiter ResendVerifyByIp = new(10, TimeSpan.FromHours(1));

    public static void SweepAll()
    {
        LoginAttempts.Sweep();
        ForgotByEmail.Sweep();
        ForgotByIp.Sweep();
        ResetByIp.Sweep();
        ApiByIp.Sweep();
        WriteByIp.Sweep();
        StaffCodeByIp.Sweep();
        ResendVerifyByEmail.Sweep();
        ResendVerifyByIp.Sweep();
    }
}
