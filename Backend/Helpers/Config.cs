namespace SuaveApi.Helpers;

/// <summary>Reads the same environment variables the Node .env file used, with the same defaults.</summary>
public static class Config
{
    private static string Get(string key, string fallback = "") =>
        Environment.GetEnvironmentVariable(key) ?? fallback;

    public static string DbHost => Get("DB_HOST", "localhost");
    public static string DbUser => Get("DB_USER", "root");
    public static string DbPassword => Get("DB_PASSWORD", "");
    public static string DbName => Get("DB_NAME", "suave_db");
    public static int Port => int.TryParse(Get("PORT", "3000"), out var p) ? p : 3000;

    // Computed once and cached: if this were recomputed on every access, Sign() and Verify() would
    // each get a different fallback value and no token would ever validate.
    private static readonly Lazy<string> _jwtSecret = new(() =>
    {
        var v = Get("JWT_SECRET", "");
        if (!string.IsNullOrEmpty(v)) return v;

        Console.WriteLine("[Auth] JWT_SECRET is not set in .env - everyone is logged out whenever the server restarts.");
        return Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"); // random fallback for this process's lifetime
    });

    public static string JwtSecret => _jwtSecret.Value;

    public static string StaffSignupCode => Get("STAFF_SIGNUP_CODE", "");
    public static string OrgSignupCode => Get("ORG_SIGNUP_CODE", "");
    public static bool CookieSecure => Get("COOKIE_SECURE", "false") == "true" || IsProduction;
    public static bool TrustProxy => Get("TRUST_PROXY", "false") == "true";
    public static bool DebugRecoveryCodes => Get("DEBUG_RECOVERY_CODES", "false") == "true" && !IsProduction;
    public static bool IsProduction => Get("ASPNETCORE_ENVIRONMENT", "Development") == "Production";

    public static string MailHost => Get("MAIL_HOST", "smtp.gmail.com");
    public static int MailPort => int.TryParse(Get("MAIL_PORT", "587"), out var p) ? p : 587;
    public static bool MailSecure => Get("MAIL_SECURE", "false") == "true";
    public static string MailUser => Get("MAIL_USER", "");
    public static string MailPass => Get("MAIL_PASS", "").Replace(" ", "");
    public static string MailFrom => Get("MAIL_FROM", MailUser);
    public static bool MailConfigured => !string.IsNullOrEmpty(MailUser) && !string.IsNullOrEmpty(MailPass);
}
