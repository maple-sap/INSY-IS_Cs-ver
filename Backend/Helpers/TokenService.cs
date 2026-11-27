using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SuaveApi.Helpers;

/// <summary>
/// Signs and verifies the session cookie's token. This is a direct port of the hand-rolled
/// HS256-style token from server.js (header.payload.signature, base64url, HMAC-SHA256) rather
/// than a full JWT library, so behavior matches exactly: the same "tv" (token_version) field
/// invalidates old sessions on password reset or logout.
/// </summary>
public static class TokenService
{
    public static string SessionCookieName => "suave_session";
    public static int SessionTtlSeconds => 8 * 60 * 60; // 8 hours

    private static byte[] SecretBytes => Encoding.UTF8.GetBytes(Config.JwtSecret);

    public static string Sign(int userId, int tokenVersion)
    {
        var header = Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new { alg = "HS256", typ = "JWT" }));
        var exp = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + SessionTtlSeconds;
        var payload = Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new { sub = userId, tv = tokenVersion, exp }));

        var toSign = Encoding.UTF8.GetBytes($"{header}.{payload}");
        using var hmac = new HMACSHA256(SecretBytes);
        var sig = Base64UrlEncode(hmac.ComputeHash(toSign));

        return $"{header}.{payload}.{sig}";
    }

    public record TokenPayload(int Sub, int Tv, long Exp);

    public static TokenPayload? Verify(string? token)
    {
        if (string.IsNullOrEmpty(token)) return null;
        var parts = token.Split('.');
        if (parts.Length != 3) return null;

        byte[] expected;
        byte[] given;
        try
        {
            var toSign = Encoding.UTF8.GetBytes($"{parts[0]}.{parts[1]}");
            using var hmac = new HMACSHA256(SecretBytes);
            expected = hmac.ComputeHash(toSign);
            given = Base64UrlDecode(parts[2]);
        }
        catch
        {
            return null;
        }

        if (given.Length != expected.Length || !CryptographicOperations.FixedTimeEquals(given, expected))
        {
            return null;
        }

        try
        {
            var json = Base64UrlDecode(parts[1]);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var sub = root.GetProperty("sub").GetInt32();
            var tv = root.TryGetProperty("tv", out var tvEl) ? tvEl.GetInt32() : 0;
            var exp = root.GetProperty("exp").GetInt64();

            if (exp < DateTimeOffset.UtcNow.ToUnixTimeSeconds()) return null;

            return new TokenPayload(sub, tv, exp);
        }
        catch
        {
            return null;
        }
    }

    public static string Base64UrlEncode(byte[] data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] Base64UrlDecode(string input)
    {
        var s = input.Replace('-', '+').Replace('_', '/');
        switch (s.Length % 4)
        {
            case 2: s += "=="; break;
            case 3: s += "="; break;
        }
        return Convert.FromBase64String(s);
    }
}
