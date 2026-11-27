using DotNetEnv;
using Microsoft.AspNetCore.HttpOverrides;
using SuaveApi.Data;
using SuaveApi.Endpoints;
using SuaveApi.Helpers;

var builder = WebApplication.CreateBuilder(args);

// Loads .env the same way the Node server did (dotenv.config({ path: path.join(__dirname, '.env') })).
// Missing the file is not fatal, same as dotenv's own behavior - it just means defaults are used.
var envPath = Path.Combine(builder.Environment.ContentRootPath, ".env");
if (File.Exists(envPath))
{
    Env.Load(envPath);
}

Paths.Init(builder.Environment.ContentRootPath);
Paths.EnsureUploadsDirExists();

builder.WebHost.ConfigureKestrel(options => options.ListenAnyIP(Config.Port));

var app = builder.Build();

// VULN-08 fix: when this app sits behind a reverse proxy (Cloudflare Quick Tunnel, Nginx, a load
// balancer), the connection IP is the proxy's own address unless ASP.NET Core is told to trust the
// proxy's X-Forwarded-For header. TRUST_PROXY defaults to false: only turn it on when a proxy you
// control sits in front of this server.
if (Config.TrustProxy)
{
    app.UseForwardedHeaders(new ForwardedHeadersOptions
    {
        ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto
    });
}

// Basic hardening headers (the app is same-origin, so CORS is intentionally not enabled)
app.Use(async (ctx, next) =>
{
    ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
    ctx.Response.Headers["X-Frame-Options"] = "DENY";
    ctx.Response.Headers["Referrer-Policy"] = "same-origin";
    ctx.Response.Headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
    // unpkg/cdnjs host the two CDN scripts the page loads (lucide, qrcodejs); 'unsafe-inline' is
    // needed because the UI uses inline onclick="" handlers and inline style="" throughout.
    ctx.Response.Headers["Content-Security-Policy"] =
        "default-src 'self'; " +
        "script-src 'self' 'unsafe-inline' https://unpkg.com https://cdnjs.cloudflare.com; " +
        "style-src 'self' 'unsafe-inline'; " +
        "img-src 'self' data: https://via.placeholder.com; " +
        "font-src 'self'; " +
        "connect-src 'self'; " +
        "object-src 'none'; " +
        "base-uri 'self'; " +
        "frame-ancestors 'none'";
    // Only sent once the site is actually served over HTTPS, otherwise browsers would remember
    // this for a plain-HTTP localhost and make local development awkward.
    if (Config.CookieSecure)
    {
        ctx.Response.Headers["Strict-Transport-Security"] = "max-age=31536000; includeSubDomains";
    }
    await next();
});

// Rate limiting for the whole API: a generous cap on all calls, a tighter one on writes
app.Use(async (ctx, next) =>
{
    if (!ctx.Request.Path.StartsWithSegments("/api"))
    {
        await next();
        return;
    }

    var ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    var generalWait = RateLimiters.ApiByIp.Hit(ip);
    if (generalWait > 0)
    {
        ctx.Response.StatusCode = 429;
        await ctx.Response.WriteAsJsonAsync(new { error = "Too many requests. Please slow down and try again shortly." });
        return;
    }
    if (ctx.Request.Method != "GET")
    {
        var writeWait = RateLimiters.WriteByIp.Hit($"write:{ip}");
        if (writeWait > 0)
        {
            ctx.Response.StatusCode = 429;
            await ctx.Response.WriteAsJsonAsync(new { error = "Too many requests. Please slow down and try again shortly." });
            return;
        }
    }
    await next();
});

// Sweep expired rate-limit/recovery-code entries periodically (mirrors the Node setInterval housekeeping)
var sweepTimer = new System.Threading.Timer(_ => RateLimiters.SweepAll(), null, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(10));

// 1. Serve ONLY the front-end files (never this API's own source, .env, etc.)
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(Paths.FrontendDir),
    OnPrepareResponse = ctx => { } // no caching overrides needed; defaults are fine for this project size
});

app.MapGet("/", () => Results.File(Path.Combine(Paths.FrontendDir, "index.html"), "text/html"));

// Protected uploads, proposals, compliance, survey, and authentication routes
app.MapUploadEndpoints();
app.MapProposalEndpoints();
app.MapComplianceEndpoints();
app.MapSurveyEndpoints();
app.MapAuthEndpoints();

await Db.EnsureSchemaAsync();
Console.WriteLine("[DB] Schema check complete.");
if (!Config.MailConfigured)
{
    Console.WriteLine("[Auth] Email not configured (MAIL_USER/MAIL_PASS) - new accounts are auto-verified and logged in immediately.");
}

Console.WriteLine($"S.U.A.V.E. server running on port {Config.Port}");
app.Run();
