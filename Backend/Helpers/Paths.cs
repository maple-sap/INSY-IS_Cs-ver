namespace SuaveApi.Helpers;

/// <summary>
/// Mirrors the Node layout, where __dirname always pointed to the Backend folder regardless of how
/// the server was launched. Program.cs calls Init() once at startup with the host's ContentRootPath
/// (the folder containing SuaveApi.csproj), which is the reliable .NET equivalent of __dirname.
/// </summary>
public static class Paths
{
    private static string _contentRoot = Directory.GetCurrentDirectory();

    public static void Init(string contentRoot) => _contentRoot = contentRoot;

    // Backend/ (this API, = content root) and Frontend/ (index.html, script.js, style.css, assets/) as sibling folders
    public static string FrontendDir => Path.GetFullPath(Path.Combine(_contentRoot, "..", "Frontend"));
    public static string UploadsDir => Path.Combine(_contentRoot, "uploads");

    public static void EnsureUploadsDirExists() => Directory.CreateDirectory(UploadsDir);
}
