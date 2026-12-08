using System.Text.Json;

namespace SuaveApi.Helpers;

public static class Roles
{
    public static readonly string[] OsasRoles = { "admin", "osas" };     // stage 1 reviewers ("OSAS")
    public static readonly string[] FinalRoles = { "adviser" };           // stage 2 final approvers ("Admin")
    public static readonly string[] StaffRoles = { "admin", "osas", "adviser" };

    public static bool IsStaff(string role) => StaffRoles.Contains(role);

    /// <summary>Which status changes each role may make, based on the proposal's CURRENT stage.</summary>
    public static bool CanChangeStatus(string? currentStatus, string newStatus, string role)
    {
        var stage = (string.IsNullOrEmpty(currentStatus) || currentStatus is "Under Review" or "Pending")
            ? "Under Review - OSAS"
            : currentStatus;

        if (stage == "Under Review - OSAS")
            return OsasRoles.Contains(role) && (newStatus is "Under Review - Adviser" or "Rejected");

        if (stage == "Under Review - Adviser")
            return FinalRoles.Contains(role) && (newStatus is "Approved" or "Rejected");

        return false; // Approved / Rejected proposals are final
    }
}

public static class UploadHelper
{
    public const int MaxCompliancePhotos = 10;

    public static string? UploadUrl(string? name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        if (name.StartsWith("http") || name.StartsWith("/")) return name;
        return $"/uploads/{Uri.EscapeDataString(name)}";
    }

    /// <summary>Reads a column as a JSON array of filenames; tolerates a legacy plain filename.</summary>
    public static List<string> ParseFilenameArray(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return new List<string>();
        try
        {
            var parsed = JsonSerializer.Deserialize<List<string?>>(raw);
            return parsed?.Where(x => !string.IsNullOrEmpty(x)).Select(x => x!).ToList() ?? new List<string>();
        }
        catch
        {
            return new List<string> { raw };
        }
    }

    /// <summary>Deletes uploaded files from disk by filename, ignoring missing files.</summary>
    public static void DeleteUploadedFiles(IEnumerable<string?> filenames)
    {
        foreach (var raw in filenames)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var safeName = Path.GetFileName(raw);
            if (string.IsNullOrEmpty(safeName)) continue;
            var path = Path.Combine(Paths.UploadsDir, safeName);
            if (File.Exists(path)) File.Delete(path);
        }
    }
}

public static class ResourceItems
{
    // Must match the equivalent list in script.js exactly, or the two sides could disagree on
    // how many checklist items a booking has.
    private static readonly HashSet<string> NoResourcesPhrases = new(StringComparer.OrdinalIgnoreCase)
    {
        "none", "none.", "n/a", "na", "n.a", "n.a.", "nil", "nil.", "null", "-", "--", "—",
        "none needed", "no resources", "no resources needed", "no equipment", "no equipment needed",
        "not applicable", "wala", "wala po"
    };

    public static readonly string[] ValidStatuses = { "Returned", "Damaged", "Missing" };

    public static List<string> Parse(string? text)
    {
        if (string.IsNullOrEmpty(text)) return new List<string>();
        return text.Split(new[] { '\n', ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim())
            .Where(t => t.Length > 0 && !NoResourcesPhrases.Contains(t))
            .Take(30)
            .ToList();
    }
}
