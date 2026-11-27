using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using SuaveApi.Data;
using SuaveApi.Helpers;

namespace SuaveApi.Endpoints;

public static class AuthEndpoints
{
    // Precomputed so an unknown email still costs one bcrypt compare, same timing as a real user
    private static readonly string DummyHash = BCrypt.Net.BCrypt.HashPassword("not-a-real-password");

    private static object PublicUser(dynamic user) => new
    {
        id = Convert.ToInt32(user.id),
        email = (string)user.email,
        displayName = (string)user.display_name,
        role = (string)user.role,
        avatar = UploadHelper.UploadUrl((string?)user.avatar_url) ?? "https://via.placeholder.com/80"
    };

    public static void MapAuthEndpoints(this WebApplication app)
    {
        app.MapGet("/api/me", async (HttpContext ctx) =>
        {
            var (err, user) = await AuthFilters.RequireAuthAsync(ctx);
            if (err is not null) return err;
            return Results.Json(new
            {
                success = true,
                user = new { id = user!.Id, email = user.Email, displayName = user.DisplayName, role = user.Role, avatar = UploadHelper.UploadUrl(user.AvatarUrl) ?? "https://via.placeholder.com/80" }
            });
        });

        app.MapPost("/api/logout", async (HttpContext ctx) =>
        {
            if (ctx.Request.Cookies.TryGetValue(TokenService.SessionCookieName, out var token))
            {
                var payload = TokenService.Verify(token);
                if (payload is not null)
                {
                    try
                    {
                        using var db = Db.Open();
                        await db.ExecuteAsync("UPDATE users SET token_version = token_version + 1 WHERE id = @id", new { id = payload.Sub });
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"Logout revocation error: {ex.Message}");
                    }
                }
            }
            SessionResolver.ClearSession(ctx.Response);
            return Results.Json(new { success = true });
        });

        app.MapPost("/api/login", async (HttpContext ctx, LoginBody body) =>
        {
            var email = (body.Email ?? "").Trim().ToLowerInvariant();
            var password = body.Password ?? "";
            var ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var key = LoginLockout.Key(ip, email);

            if (LoginLockout.IsLocked(key))
                return Results.Json(new { error = "Too many failed attempts. Please try again in 15 minutes." }, statusCode: 429);

            using var db = Db.Open();
            var user = await db.QueryFirstOrDefaultAsync("SELECT * FROM users WHERE email = @email", new { email });

            var hash = user is not null ? (string)user.password_hash : DummyHash;
            var isMatch = BCrypt.Net.BCrypt.Verify(password, hash);

            if (user is null || !isMatch)
            {
                LoginLockout.RecordFailure(key);
                return Results.Json(new { error = "Invalid email or password." }, statusCode: 401);
            }

            LoginLockout.Clear(key);

            if (user.email_verified_at is null)
            {
                return Results.Json(new
                {
                    error = "Please verify your email before logging in. Check your inbox for the verification link.",
                    needsVerification = true
                }, statusCode: 403);
            }

            SessionResolver.StartSession(ctx.Response, Convert.ToInt32(user.id), Convert.ToInt32(user.token_version));
            return Results.Json(new { success = true, user = PublicUser(user) });
        });

        app.MapPost("/api/signup", async (HttpContext ctx, SignupBody body) =>
        {
            var email = (body.Email ?? "").Trim().ToLowerInvariant();
            var displayName = (body.DisplayName ?? "").Trim();
            if (displayName.Length > 100) displayName = displayName[..100];
            var password = body.Password ?? "";
            var requestedRole = body.Role ?? "student";
            var ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";

            if (!email.EndsWith("@cvsu.edu.ph"))
                return Results.Json(new { error = "Only @cvsu.edu.ph emails are allowed." }, statusCode: 400);
            if (string.IsNullOrEmpty(displayName))
                return Results.Json(new { error = "A display name is required." }, statusCode: 400);
            if (password.Length < 8)
                return Results.Json(new { error = "Password must be at least 8 characters." }, statusCode: 400);

            var role = "student";
            if (requestedRole == "student")
            {
                var expected = Config.OrgSignupCode;
                if (expected != "")
                {
                    var wait = RateLimiters.StaffCodeByIp.Hit(ip);
                    if (wait > 0) return Results.Json(new { error = $"Too many attempts. Please try again in {Math.Ceiling(wait / 60.0)} minute(s)." }, statusCode: 429);
                    if (!AccessCode.Matches(body.OrgCode, expected))
                        return Results.Json(new { error = "A valid organization access code is required to register." }, statusCode: 403);
                }
            }
            else
            {
                var wait = RateLimiters.StaffCodeByIp.Hit(ip);
                if (wait > 0) return Results.Json(new { error = $"Too many attempts. Please try again in {Math.Ceiling(wait / 60.0)} minute(s)." }, statusCode: 429);

                var expected = Config.StaffSignupCode;
                if (!Roles.StaffRoles.Contains(requestedRole) || !AccessCode.Matches(body.StaffCode, expected))
                    return Results.Json(new { error = "A valid staff access code is required to register as OSAS or Admin." }, statusCode: 403);
                role = requestedRole;
            }

            var mailConfigured = Config.MailConfigured;
            using var db = Db.Open();

            try
            {
                var hashedPassword = BCrypt.Net.BCrypt.HashPassword(password);
                var insertedId = await db.ExecuteScalarAsync<int>(
                    @"INSERT INTO users (email, display_name, password_hash, role, email_verified_at)
                      VALUES (@email, @displayName, @hashedPassword, @role, @verifiedAt);
                      SELECT LAST_INSERT_ID();",
                    new { email, displayName, hashedPassword, role, verifiedAt = mailConfigured ? (DateTime?)null : DateTime.UtcNow });

                if (!mailConfigured)
                {
                    SessionResolver.StartSession(ctx.Response, insertedId, 0);
                    return Results.Json(new
                    {
                        success = true,
                        userId = insertedId,
                        user = new { id = insertedId, email, displayName, role, avatar = "https://via.placeholder.com/80" }
                    });
                }

                try
                {
                    await IssueVerificationEmailAsync(ctx, insertedId, email);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"Verification email failed to send: {ex.Message}");
                }

                return Results.Json(new
                {
                    success = true,
                    requiresVerification = true,
                    message = $"Account created! We sent a verification link to {email}. Please verify it before logging in."
                });
            }
            catch (MySqlConnector.MySqlException ex) when (ex.Number == 1062) // duplicate key
            {
                return Results.Json(new { error = "An account with that email already exists." }, statusCode: 409);
            }
        });

        app.MapGet("/api/verify-email", async (HttpContext ctx, string? email, string? token) =>
        {
            email = (email ?? "").Trim().ToLowerInvariant();
            token ??= "";
            IResult Fail() => Results.Redirect("/?verified=0");

            if (string.IsNullOrEmpty(email) || string.IsNullOrEmpty(token)) return Fail();

            using var db = Db.Open();
            var user = await db.QueryFirstOrDefaultAsync(
                "SELECT id, email_verify_hash, email_verify_expires, email_verified_at FROM users WHERE email = @email",
                new { email });

            if (user is null) return Fail();
            if (user.email_verified_at is not null) return Results.Redirect("/?verified=already");
            if (user.email_verify_hash is null || user.email_verify_expires is null || (DateTime)user.email_verify_expires < DateTime.UtcNow)
                return Fail();

            var givenHash = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token))).ToLowerInvariant();
            var storedHash = ((string)user.email_verify_hash).ToLowerInvariant();
            if (givenHash.Length != storedHash.Length ||
                !CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(givenHash), System.Text.Encoding.UTF8.GetBytes(storedHash)))
            {
                return Fail();
            }

            await db.ExecuteAsync(
                "UPDATE users SET email_verified_at = NOW(), email_verify_hash = NULL, email_verify_expires = NULL WHERE id = @id",
                new { id = Convert.ToInt32(user.id) });

            return Results.Redirect("/?verified=1");
        });

        app.MapPost("/api/resend-verification", async (HttpContext ctx, ResendBody body) =>
        {
            var email = (body.Email ?? "").Trim().ToLowerInvariant();
            if (!email.EndsWith("@cvsu.edu.ph"))
                return Results.Json(new { error = "Only @cvsu.edu.ph emails are allowed." }, statusCode: 400);

            var ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var wait = Math.Max(RateLimiters.ResendVerifyByIp.Hit(ip), RateLimiters.ResendVerifyByEmail.Hit(email));
            if (wait > 0)
                return Results.Json(new { error = $"Too many requests. Please try again in {Math.Ceiling(wait / 60.0)} minute(s)." }, statusCode: 429);

            var genericReply = new { success = true, message = $"If {email} needs verification, a new link has been sent." };

            if (!Config.MailConfigured) return Results.Json(genericReply);

            using var db = Db.Open();
            var user = await db.QueryFirstOrDefaultAsync("SELECT id, email_verified_at FROM users WHERE email = @email", new { email });
            if (user is not null && user.email_verified_at is null)
            {
                try { await IssueVerificationEmailAsync(ctx, Convert.ToInt32(user.id), email); }
                catch (Exception ex) { Console.Error.WriteLine($"Resend verification error: {ex.Message}"); }
            }
            return Results.Json(genericReply);
        });

        app.MapPost("/api/settings", async (HttpContext ctx) =>
        {
            var (err, user) = await AuthFilters.RequireAuthAsync(ctx);
            if (err is not null) return err;

            if (!ctx.Request.HasFormContentType) return Results.Json(new { error = "Invalid request." }, statusCode: 400);
            var form = await ctx.Request.ReadFormAsync();

            var displayName = (form["displayName"].ToString() ?? "").Trim();
            if (displayName.Length > 100) displayName = displayName[..100];
            var newPassword = (form["newPassword"].ToString() ?? "").Trim();
            var currentPassword = form["currentPassword"].ToString() ?? "";
            var avatarFile = form.Files["avatarFile"];

            string? avatarFileName = null;
            string? savedPath = null;

            void RemoveUpload() { if (savedPath is not null && File.Exists(savedPath)) File.Delete(savedPath); }

            if (string.IsNullOrEmpty(displayName))
                return Results.Json(new { error = "Display name cannot be empty." }, statusCode: 400);

            if (avatarFile is not null)
            {
                if (avatarFile.Length > 5 * 1024 * 1024)
                    return Results.Json(new { error = "Avatar must be 5 MB or smaller." }, statusCode: 400);
                if (!FileSecurity.AllowedImageMimeTypes.Contains(avatarFile.ContentType))
                    return Results.Json(new { error = "Only JPG, PNG, WEBP or GIF images are allowed for profile photos!" }, statusCode: 400);

                avatarFileName = FileSecurity.UniqueFileName(avatarFile.FileName);
                savedPath = Path.Combine(Paths.UploadsDir, avatarFileName);
                await using (var stream = File.Create(savedPath)) await avatarFile.CopyToAsync(stream);

                if (!FileSecurity.FileStartsWith(savedPath, FileSecurity.ImageSignatures))
                {
                    RemoveUpload();
                    return Results.Json(new { error = "That file is not a valid image." }, statusCode: 400);
                }
            }

            using var db = Db.Open();
            try
            {
                var fields = new List<string> { "display_name = @displayName" };
                var parameters = new DynamicParameters();
                parameters.Add("displayName", displayName);

                if (newPassword != "")
                {
                    if (newPassword.Length < 8)
                    {
                        RemoveUpload();
                        return Results.Json(new { error = "New password must be at least 8 characters." }, statusCode: 400);
                    }

                    var row = await db.QueryFirstOrDefaultAsync("SELECT password_hash FROM users WHERE id = @id", new { id = user!.Id });
                    var matches = row is not null && BCrypt.Net.BCrypt.Verify(currentPassword, (string)row.password_hash);
                    if (!matches)
                    {
                        RemoveUpload();
                        return Results.Json(new { error = "Current password is incorrect." }, statusCode: 400);
                    }

                    fields.Add("password_hash = @passwordHash");
                    parameters.Add("passwordHash", BCrypt.Net.BCrypt.HashPassword(newPassword));
                }

                if (avatarFileName is not null)
                {
                    fields.Add("avatar_url = @avatarUrl");
                    parameters.Add("avatarUrl", avatarFileName);
                }

                parameters.Add("id", user!.Id);
                await db.ExecuteAsync($"UPDATE users SET {string.Join(", ", fields)} WHERE id = @id", parameters);

                var updated = await db.QueryFirstOrDefaultAsync(
                    "SELECT id, email, display_name, role, avatar_url FROM users WHERE id = @id", new { id = user.Id });

                return Results.Json(new
                {
                    success = true,
                    user = new
                    {
                        displayName = updated?.display_name ?? displayName,
                        avatar = UploadHelper.UploadUrl(updated?.avatar_url)
                    }
                });
            }
            catch
            {
                RemoveUpload();
                return Results.Json(new { error = "Failed to update settings." }, statusCode: 500);
            }
        }).DisableAntiforgery();

        app.MapPost("/api/forgot-password", async (HttpContext ctx, ForgotBody body) =>
        {
            var email = (body.Email ?? "").Trim().ToLowerInvariant();
            if (!email.EndsWith("@cvsu.edu.ph"))
                return Results.Json(new { error = "Only @cvsu.edu.ph emails are allowed." }, statusCode: 400);

            if (!Config.MailConfigured)
                return Results.Json(new { error = "Email service is not configured yet (set MAIL_USER and MAIL_PASS in .env)." }, statusCode: 500);

            var ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var wait = Math.Max(RateLimiters.ForgotByIp.Hit(ip), RateLimiters.ForgotByEmail.Hit(email));
            if (wait > 0)
                return Results.Json(new { error = $"Too many recovery requests. Please try again in {Math.Ceiling(wait / 60.0)} minute(s)." }, statusCode: 429);

            var genericReply = new { success = true, message = $"If an account exists for {email}, a recovery code has been sent. It expires in 10 minutes." };

            using var db = Db.Open();
            var exists = await db.QueryFirstOrDefaultAsync("SELECT id FROM users WHERE email = @email", new { email });
            if (exists is null) return Results.Json(genericReply);

            var code = RecoveryCodes.Issue(email);
            if (code is null) return Results.Json(genericReply); // resend cooldown

            if (Config.DebugRecoveryCodes) Console.WriteLine($"[DEBUG] Recovery code for {email}: {code}");

            try
            {
                await Mailer.SendAsync(email, "S.U.A.V.E. Password Recovery Code",
                    $"Your S.U.A.V.E. password recovery code is: {code}. It expires in 10 minutes. If you did not request this, you can ignore this email.");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Recovery email failed: {ex.Message}");
            }

            return Results.Json(genericReply);
        });

        app.MapPost("/api/reset-password", async (HttpContext ctx, ResetBody body) =>
        {
            var email = (body.Email ?? "").Trim().ToLowerInvariant();
            var code = (body.Code ?? "").Trim();
            var newPassword = (body.NewPassword ?? "").Trim();

            if (string.IsNullOrEmpty(email) || string.IsNullOrEmpty(code) || string.IsNullOrEmpty(newPassword))
                return Results.Json(new { error = "Email, recovery code, and new password are required." }, statusCode: 400);
            if (newPassword.Length < 8)
                return Results.Json(new { error = "Password must be at least 8 characters." }, statusCode: 400);

            var ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var wait = RateLimiters.ResetByIp.Hit(ip);
            if (wait > 0)
                return Results.Json(new { error = $"Too many attempts. Please try again in {Math.Ceiling(wait / 60.0)} minute(s)." }, statusCode: 429);

            var result = RecoveryCodes.Check(email, code);
            if (!result.Ok)
            {
                if (result.Reason == "locked") return Results.Json(new { error = "Too many incorrect codes. Please request a new recovery code." }, statusCode: 400);
                if (result.Reason == "wrong") return Results.Json(new { error = $"Incorrect code. {result.Remaining} attempt{(result.Remaining == 1 ? "" : "s")} left." }, statusCode: 400);
                return Results.Json(new { error = "Invalid or expired recovery code. Please request a new one." }, statusCode: 400);
            }

            using var db = Db.Open();
            var hashedPassword = BCrypt.Net.BCrypt.HashPassword(newPassword);
            var affected = await db.ExecuteAsync(
                "UPDATE users SET password_hash = @hashedPassword, token_version = token_version + 1 WHERE email = @email",
                new { hashedPassword, email });

            if (affected == 0) return Results.Json(new { error = "User account not found." }, statusCode: 404);

            return Results.Json(new { success = true, message = "Password has been successfully reset! You can now log in." });
        });
    }

    private static async Task IssueVerificationEmailAsync(HttpContext ctx, int userId, string email)
    {
        var tokenBytes = RandomNumberGenerator.GetBytes(32);
        var token = Convert.ToHexString(tokenBytes).ToLowerInvariant();
        var tokenHash = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

        using var db = Db.Open();
        await db.ExecuteAsync(
            "UPDATE users SET email_verify_hash = @hash, email_verify_expires = DATE_ADD(NOW(), INTERVAL 24 HOUR) WHERE id = @id",
            new { hash = tokenHash, id = userId });

        var scheme = ctx.Request.Scheme;
        var host = ctx.Request.Host;
        var link = $"{scheme}://{host}/api/verify-email?email={Uri.EscapeDataString(email)}&token={token}";

        await Mailer.SendAsync(email, "S.U.A.V.E. - Verify your email",
            $"Welcome to S.U.A.V.E.! Please verify your email by opening this link:\n\n{link}\n\nThis link expires in 24 hours. If you did not create this account, you can ignore this email.");
    }
}

public record LoginBody(string? Email, string? Password);
public record SignupBody(string? Email, string? DisplayName, string? Password, string? Role, string? StaffCode, string? OrgCode);
public record ResendBody(string? Email);
public record ForgotBody(string? Email);
public record ResetBody(string? Email, string? Code, string? NewPassword);
