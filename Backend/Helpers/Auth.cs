using Dapper;
using SuaveApi.Data;

namespace SuaveApi.Helpers;

public record SessionUser(int Id, string Email, string DisplayName, string Role, string? AvatarUrl, int TokenVersion);

public static class AuthKeys
{
    // Where the current request's resolved user (if any) is stashed for this request's lifetime.
    public const string HttpContextItemKey = "SuaveUser";
}

/// <summary>
/// Reads the session cookie and returns the matching user, or null. Checks token_version so a
/// token issued before a password reset/logout is rejected even though it hasn't expired yet.
/// Equivalent to getSessionUser() in server.js.
/// </summary>
public static class SessionResolver
{
    public static async Task<SessionUser?> ResolveAsync(HttpContext ctx)
    {
        if (ctx.Items.TryGetValue(AuthKeys.HttpContextItemKey, out var cached))
        {
            return cached as SessionUser;
        }

        SessionUser? user = null;
        if (ctx.Request.Cookies.TryGetValue(TokenService.SessionCookieName, out var token))
        {
            var payload = TokenService.Verify(token);
            if (payload is not null)
            {
                using var db = Db.Open();
                var row = await db.QueryFirstOrDefaultAsync(
                    "SELECT id, email, display_name AS DisplayName, role, avatar_url AS AvatarUrl, token_version AS TokenVersion FROM users WHERE id = @id",
                    new { id = payload.Sub });

                // Dapper returns a dynamic row; copying it into a plain dynamic variable once it is known
                // to be non-null avoids the compiler's "possibly null" warning (behavior is unchanged).
                if (row is not null)
                {
                    dynamic r = row;
                    if (Convert.ToInt32(r.TokenVersion) == payload.Tv)
                    {
                        user = new SessionUser(Convert.ToInt32(r.id), (string)r.email, (string)r.DisplayName,
                            (string)r.role, (string?)r.AvatarUrl, Convert.ToInt32(r.TokenVersion));
                    }
                }
            }
        }

        ctx.Items[AuthKeys.HttpContextItemKey] = user;
        return user;
    }

    public static void StartSession(HttpResponse res, int userId, int tokenVersion)
    {
        var token = TokenService.Sign(userId, tokenVersion);
        res.Cookies.Append(TokenService.SessionCookieName, token, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Secure = Config.CookieSecure,
            Path = "/",
            MaxAge = TimeSpan.FromSeconds(TokenService.SessionTtlSeconds)
        });
    }

    public static void ClearSession(HttpResponse res)
    {
        res.Cookies.Delete(TokenService.SessionCookieName, new CookieOptions { Path = "/" });
    }
}

/// <summary>Minimal API filter equivalents of requireAuth / requireRole in server.js.</summary>
public static class AuthFilters
{
    public static async Task<(IResult? Error, SessionUser? User)> RequireAuthAsync(HttpContext ctx)
    {
        var user = await SessionResolver.ResolveAsync(ctx);
        if (user is null) return (Results.Json(new { error = "Please log in to continue." }, statusCode: 401), null);
        return (null, user);
    }

    public static async Task<(IResult? Error, SessionUser? User)> RequireRoleAsync(HttpContext ctx, params string[] roles)
    {
        var user = await SessionResolver.ResolveAsync(ctx);
        if (user is null) return (Results.Json(new { error = "Please log in to continue." }, statusCode: 401), null);
        if (!roles.Contains(user.Role)) return (Results.Json(new { error = "You do not have permission to do that." }, statusCode: 403), null);
        return (null, user);
    }
}