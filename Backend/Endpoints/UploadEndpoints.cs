using Dapper;
using SuaveApi.Data;
using SuaveApi.Helpers;

namespace SuaveApi.Endpoints;

public static class UploadEndpoints
{
    private static IResult LoginRequiredPage() => Results.Content(
        "<!doctype html><html><head><meta charset=\"utf-8\"><title>Login required</title></head>" +
        "<body style=\"font-family: sans-serif; text-align: center; padding: 60px 20px;\">" +
        "<h2>Please log in to view this file</h2><p><a href=\"/\">Go to S.U.A.V.E.</a></p></body></html>",
        "text/html", statusCode: 401);

    public static void MapUploadEndpoints(this WebApplication app)
    {
        app.MapGet("/uploads/{filename}", async (HttpContext ctx, string filename) =>
        {
            var user = await SessionResolver.ResolveAsync(ctx);
            if (user is null) return LoginRequiredPage();

            // Path.GetFileName strips any directory segments, which blocks "../" path traversal
            var safeName = Path.GetFileName(filename);
            var filePath = Path.Combine(Paths.UploadsDir, safeName);
            var fullUploadsDir = Path.GetFullPath(Paths.UploadsDir) + Path.DirectorySeparatorChar;

            if (!Path.GetFullPath(filePath).StartsWith(fullUploadsDir) || !File.Exists(filePath))
                return Results.Text("File not found.", statusCode: 404);

            // Being logged in is not, by itself, a reason to see every file: a proposal PDF or
            // compliance photo for someone else's unapproved/rejected event is private to its owner
            // and to staff. Profile avatars are not booking-specific, so they fall through and stay
            // visible to any logged-in user (consistent with avatars being shown throughout the UI).
            if (!Roles.IsStaff(user.Role))
            {
                using var db = Db.Open();
                var booking = await db.QueryFirstOrDefaultAsync(
                    @"SELECT user_id, status FROM bookings
                      WHERE proposal_file = @name OR cleanliness_proof = @name OR LOCATE(@quoted, cleanliness_photos) > 0
                      LIMIT 1",
                    new { name = safeName, quoted = $"\"{safeName}\"" });

                if (booking is not null)
                {
                    dynamic b = booking; // plain dynamic copy: avoids the compiler's "possibly null" warning
                    if (Convert.ToInt32(b.user_id) != user.Id && (string)b.status != "Approved")
                        return Results.Text("Access denied.", statusCode: 403);
                }
            }

            ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";

            // Browsers render PDFs inline by default; a PDF can carry embedded actions/JavaScript,
            // so uploaded proposal documents are forced to download rather than render in the page's origin.
            if (safeName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
            {
                ctx.Response.Headers["Content-Disposition"] = $"attachment; filename=\"{Uri.EscapeDataString(safeName)}\"";
                return Results.File(filePath, "application/pdf");
            }

            var contentType = Path.GetExtension(safeName).ToLowerInvariant() switch
            {
                ".jpg" or ".jpeg" => "image/jpeg",
                ".png" => "image/png",
                ".gif" => "image/gif",
                ".webp" => "image/webp",
                _ => "application/octet-stream"
            };
            return Results.File(filePath, contentType);
        });
    }
}