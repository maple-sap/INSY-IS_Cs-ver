using System.Security.Cryptography;

namespace SuaveApi.Helpers;

/// <summary>Checks a file's real bytes instead of trusting the browser-supplied content type.</summary>
public static class FileSecurity
{
    public static readonly byte[][] PdfSignature = { new byte[] { 0x25, 0x50, 0x44, 0x46 } }; // %PDF

    public static readonly byte[][] ImageSignatures =
    {
        new byte[] { 0xFF, 0xD8, 0xFF },                                           // JPEG
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A },             // PNG
        new byte[] { 0x47, 0x49, 0x46, 0x38 },                                     // GIF
        new byte[] { 0x52, 0x49, 0x46, 0x46 },                                     // WEBP (RIFF container)
    };

    public static readonly HashSet<string> AllowedImageMimeTypes = new()
    {
        "image/jpeg", "image/png", "image/webp", "image/gif"
    };

    public static bool FileStartsWith(string filePath, byte[][] signatures)
    {
        using var fs = File.OpenRead(filePath);
        var buf = new byte[12];
        var read = fs.Read(buf, 0, 12);
        foreach (var sig in signatures)
        {
            if (read >= sig.Length && buf.AsSpan(0, sig.Length).SequenceEqual(sig))
                return true;
        }
        return false;
    }

    /// <summary>Strips any directory segments and disallowed characters (matches path.basename + the Node sanitizer).</summary>
    public static string SanitizeFileName(string originalName)
    {
        var baseName = Path.GetFileName(originalName);
        var chars = baseName.Select(c => char.IsLetterOrDigit(c) || c is '.' or '_' or '-' ? c : '_').ToArray();
        var safe = new string(chars);
        return safe.Length > 100 ? safe[^100..] : safe;
    }

    public static string UniqueFileName(string originalName)
    {
        var safe = SanitizeFileName(originalName);
        var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var rand = Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
        return $"{ts}-{rand}-{safe}";
    }
}
