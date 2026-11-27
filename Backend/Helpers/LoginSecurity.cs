using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace SuaveApi.Helpers;

/// <summary>Login brute-force protection: 5 failures per email+IP, then a 15 minute lockout.</summary>
public static class LoginLockout
{
    private class Record { public int Count; public DateTime First; }

    private const int MaxFailures = 5;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(15);
    private static readonly ConcurrentDictionary<string, Record> Attempts = new();

    public static string Key(string ip, string email) => $"{ip}|{email}";

    public static bool IsLocked(string key)
    {
        if (!Attempts.TryGetValue(key, out var rec)) return false;
        if (DateTime.UtcNow - rec.First > Window)
        {
            Attempts.TryRemove(key, out _);
            return false;
        }
        return rec.Count >= MaxFailures;
    }

    public static void RecordFailure(string key)
    {
        Attempts.AddOrUpdate(key,
            _ => new Record { Count = 1, First = DateTime.UtcNow },
            (_, rec) =>
            {
                if (DateTime.UtcNow - rec.First > Window) { rec.Count = 1; rec.First = DateTime.UtcNow; }
                else rec.Count++;
                return rec;
            });
    }

    public static void Clear(string key) => Attempts.TryRemove(key, out _);
}

/// <summary>Password recovery (6-digit code) store and checks, ported from server.js.</summary>
public static class RecoveryCodes
{
    private class Record
    {
        public byte[] Hash = Array.Empty<byte>();
        public DateTime ExpiresAt;
        public int Attempts;
        public DateTime SentAt;
    }

    private static readonly TimeSpan CodeTtl = TimeSpan.FromMinutes(10);
    private const int MaxAttempts = 5;
    private static readonly TimeSpan ResendCooldown = TimeSpan.FromSeconds(60);
    private static readonly ConcurrentDictionary<string, Record> Codes = new();

    private static byte[] HashCode(string email, string code) =>
        new HMACSHA256(Encoding.UTF8.GetBytes(Config.JwtSecret)).ComputeHash(Encoding.UTF8.GetBytes($"{email}:{code}"));

    /// <summary>Returns the new code if one was issued, or null if the resend cooldown blocked it.</summary>
    public static string? Issue(string email)
    {
        if (Codes.TryGetValue(email, out var existing) && DateTime.UtcNow - existing.SentAt < ResendCooldown)
        {
            return null;
        }

        var code = RandomNumberGenerator.GetInt32(100000, 1000000).ToString();
        Codes[email] = new Record
        {
            Hash = HashCode(email, code),
            ExpiresAt = DateTime.UtcNow + CodeTtl,
            Attempts = 0,
            SentAt = DateTime.UtcNow
        };
        return code;
    }

    public record CheckResult(bool Ok, string? Reason, int Remaining = 0);

    public static CheckResult Check(string email, string code)
    {
        if (!Codes.TryGetValue(email, out var record) || DateTime.UtcNow > record.ExpiresAt)
        {
            Codes.TryRemove(email, out _);
            return new CheckResult(false, "invalid");
        }

        record.Attempts++;
        var given = HashCode(email, code);
        if (given.Length == record.Hash.Length && CryptographicOperations.FixedTimeEquals(given, record.Hash))
        {
            Codes.TryRemove(email, out _); // single use
            return new CheckResult(true, null);
        }

        if (record.Attempts >= MaxAttempts)
        {
            Codes.TryRemove(email, out _);
            return new CheckResult(false, "locked");
        }
        return new CheckResult(false, "wrong", MaxAttempts - record.Attempts);
    }
}

/// <summary>Timing-safe "does this secret match?" check, shared by the org and staff access codes.</summary>
public static class AccessCode
{
    public static bool Matches(string? supplied, string expected)
    {
        if (string.IsNullOrEmpty(expected)) return false; // an unset code means that signup path is closed
        var a = SHA256.HashData(Encoding.UTF8.GetBytes(supplied ?? ""));
        var b = SHA256.HashData(Encoding.UTF8.GetBytes(expected));
        return CryptographicOperations.FixedTimeEquals(a, b);
    }
}
