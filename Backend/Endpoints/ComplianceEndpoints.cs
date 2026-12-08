using System.Text.Json;
using Dapper;
using SuaveApi.Data;
using SuaveApi.Helpers;

namespace SuaveApi.Endpoints;

public static class ComplianceEndpoints
{
    private static readonly string[] ComplianceReviewRoles = { "admin", "adviser" };

    public static void MapComplianceEndpoints(this WebApplication app)
    {
        // 5b. Student submits post-event compliance (photos + equipment checklist + remarks + certification)
        app.MapPost("/api/compliance", async (HttpContext ctx) =>
        {
            var (err, user) = await AuthFilters.RequireAuthAsync(ctx);
            if (err is not null) return err;

            if (!ctx.Request.HasFormContentType) return Results.Json(new { error = "Invalid request." }, statusCode: 400);
            var form = await ctx.Request.ReadFormAsync();
            var files = form.Files.GetFiles("proofFiles");

            var savedFiles = new List<(string Filename, string Path)>();
            void RemoveUploads() { foreach (var f in savedFiles) if (File.Exists(f.Path)) File.Delete(f.Path); }

            if (files.Count > UploadHelper.MaxCompliancePhotos)
                return Results.Json(new { error = $"You can upload up to {UploadHelper.MaxCompliancePhotos} photos." }, statusCode: 400);

            foreach (var file in files)
            {
                if (file.Length > 10 * 1024 * 1024)
                    return Results.Json(new { error = "Each photo must be 10 MB or smaller." }, statusCode: 400);
                if (!FileSecurity.AllowedImageMimeTypes.Contains(file.ContentType))
                {
                    RemoveUploads();
                    return Results.Json(new { error = "One of the files is not a valid image." }, statusCode: 400);
                }

                var fname = FileSecurity.UniqueFileName(file.FileName);
                var savedPath = Path.Combine(Paths.UploadsDir, fname);
                await using (var stream = File.Create(savedPath)) await file.CopyToAsync(stream);
                savedFiles.Add((fname, savedPath));
            }

            if (savedFiles.Any(f => !FileSecurity.FileStartsWith(f.Path, FileSecurity.ImageSignatures)))
            {
                RemoveUploads();
                return Results.Json(new { error = "One of the files is not a valid image." }, statusCode: 400);
            }

            var bookingId = form["bookingId"].ToString();
            var certified = form["certified"].ToString();
            var remarks = (form["remarks"].ToString() ?? "").Trim();
            if (remarks.Length > 500) remarks = remarks[..500];

            if (savedFiles.Count == 0)
                return Results.Json(new { error = "At least one venue cleanliness photo is required." }, statusCode: 400);

            if (certified != "true")
            {
                RemoveUploads();
                return Results.Json(new { error = "You must tick the certification statement." }, statusCode: 400);
            }

            List<string>? statuses;
            try { statuses = JsonSerializer.Deserialize<List<string>>(form["checklist"].ToString() ?? "[]"); }
            catch { statuses = null; }

            using var db = Db.Open();
            var booking = await db.QueryFirstOrDefaultAsync(
                "SELECT id, user_id, status, cleanliness_proof, cleanliness_photos, compliance_status, resources_needed FROM bookings WHERE id = @id",
                new { id = bookingId });

            if (booking is null)
            {
                RemoveUploads();
                return Results.Json(new { error = "Event not found." }, statusCode: 404);
            }
            if (Convert.ToInt32(booking.user_id) != user!.Id)
            {
                RemoveUploads();
                return Results.Json(new { error = "You can only submit compliance for your own events." }, statusCode: 403);
            }
            if ((string)booking.status != "Approved")
            {
                RemoveUploads();
                return Results.Json(new { error = "Compliance can only be submitted for approved events." }, statusCode: 400);
            }

            var hasExistingProof = booking.cleanliness_proof is not null;
            var complianceStatus = (string?)booking.compliance_status;
            if (hasExistingProof && complianceStatus != "Rejected")
            {
                RemoveUploads();
                return Results.Json(new { error = "Compliance was already submitted for this event." }, statusCode: 409);
            }

            var items = ResourceItems.Parse((string?)booking.resources_needed);
            if (statuses is null || statuses.Count != items.Count || statuses.Any(s => !ResourceItems.ValidStatuses.Contains(s)))
            {
                RemoveUploads();
                return Results.Json(new { error = "Set the condition of every item on the equipment checklist." }, statusCode: 400);
            }

            var checklist = items.Select((item, i) => new { item, status = statuses[i] }).ToList();
            var allReturned = checklist.All(c => c.status == "Returned");

            var oldPhotos = new List<string>();
            if (hasExistingProof)
            {
                oldPhotos = UploadHelper.ParseFilenameArray((string?)booking.cleanliness_photos);
                if (oldPhotos.Count == 0) oldPhotos.Add((string)booking.cleanliness_proof);
            }

            var newFilenames = savedFiles.Select(f => f.Filename).ToList();

            await db.ExecuteAsync(@"
                UPDATE bookings
                SET cleanliness_proof = @firstFile, cleanliness_photos = @allFiles, equipment_checklist = @checklist,
                    compliance_remarks = @remarks, resources_returned = @returned, compliance_status = 'Submitted',
                    compliance_submitted_at = NOW(), compliance_rejection_reason = NULL,
                    compliance_verified_by = NULL, compliance_verified_at = NULL
                WHERE id = @id",
                new
                {
                    firstFile = newFilenames[0],
                    allFiles = JsonSerializer.Serialize(newFilenames),
                    checklist = JsonSerializer.Serialize(checklist),
                    remarks,
                    returned = allReturned ? 1 : 0,
                    id = bookingId
                });

            foreach (var name in oldPhotos)
            {
                var p = Path.Combine(Paths.UploadsDir, Path.GetFileName(name));
                if (File.Exists(p)) File.Delete(p);
            }

            return Results.Json(new { success = true });
        }).DisableAntiforgery();

        // 5c. Admin / Adviser verifies (signs off) a compliance submission
        app.MapPut("/api/compliance/{id}/verify", async (HttpContext ctx, int id) =>
        {
            var (err, user) = await AuthFilters.RequireRoleAsync(ctx, ComplianceReviewRoles);
            if (err is not null) return err;

            using var db = Db.Open();
            var booking = await db.QueryFirstOrDefaultAsync(
                "SELECT id, cleanliness_proof, compliance_status FROM bookings WHERE id = @id", new { id });

            if (booking is null) return Results.Json(new { error = "Event not found." }, statusCode: 404);
            if (booking.cleanliness_proof is null) return Results.Json(new { error = "No compliance submission to verify yet." }, statusCode: 400);
            if ((string)booking.compliance_status == "Verified") return Results.Json(new { error = "This submission is already verified." }, statusCode: 409);
            if ((string)booking.compliance_status == "Rejected") return Results.Json(new { error = "This submission was rejected. Waiting for the student to resubmit." }, statusCode: 409);

            await db.ExecuteAsync(@"
                UPDATE bookings
                SET compliance_status = 'Verified', compliance_verified_by = @userId, compliance_verified_at = NOW(),
                    compliance_rejection_reason = NULL
                WHERE id = @id",
                new { userId = user!.Id, id });

            return Results.Json(new { success = true });
        });

        // 5d. Admin / Adviser rejects a compliance submission (e.g. unclear photo, wrong/missing equipment entries)
        app.MapPut("/api/compliance/{id}/reject", async (HttpContext ctx, int id, RejectBody body) =>
        {
            var (err, user) = await AuthFilters.RequireRoleAsync(ctx, ComplianceReviewRoles);
            if (err is not null) return err;

            var reason = (body.Reason ?? "").Trim();
            if (reason.Length > 1000) reason = reason[..1000];
            if (string.IsNullOrEmpty(reason))
                return Results.Json(new { error = "Please state what needs to be corrected." }, statusCode: 400);

            using var db = Db.Open();
            var booking = await db.QueryFirstOrDefaultAsync(
                "SELECT id, cleanliness_proof, compliance_status FROM bookings WHERE id = @id", new { id });

            if (booking is null) return Results.Json(new { error = "Event not found." }, statusCode: 404);
            if (booking.cleanliness_proof is null) return Results.Json(new { error = "No compliance submission to reject yet." }, statusCode: 400);
            if ((string)booking.compliance_status == "Verified")
                return Results.Json(new { error = "This submission is already verified and can no longer be rejected." }, statusCode: 409);

            await db.ExecuteAsync(@"
                UPDATE bookings
                SET compliance_status = 'Rejected', compliance_rejection_reason = @reason,
                    compliance_verified_by = @userId, compliance_verified_at = NOW()
                WHERE id = @id",
                new { reason, userId = user!.Id, id });

            return Results.Json(new { success = true });
        });

        // 5e. Delete a single compliance archive record (clears compliance fields & proof files; OSAS, Admin, or Adviser only)
        app.MapDelete("/api/compliance/{id:int}", async (HttpContext ctx, int id) =>
        {
            var (err, _) = await AuthFilters.RequireRoleAsync(ctx, Roles.StaffRoles);
            if (err is not null) return err;

            using var db = Db.Open();
            var booking = await db.QueryFirstOrDefaultAsync(
                "SELECT id, cleanliness_proof, cleanliness_photos FROM bookings WHERE id = @id AND cleanliness_proof IS NOT NULL",
                new { id });

            if (booking is null)
                return Results.Json(new { error = $"No compliance record found with ID {id}." }, statusCode: 404);

            var filesToDelete = new List<string?> { (string?)booking.cleanliness_proof };
            filesToDelete.AddRange(UploadHelper.ParseFilenameArray((string?)booking.cleanliness_photos));

            var affected = await db.ExecuteAsync(@"
                UPDATE bookings
                SET compliance_status = 'Pending',
                    cleanliness_proof = NULL,
                    cleanliness_photos = NULL,
                    resources_returned = 0,
                    compliance_submitted_at = NULL,
                    equipment_checklist = NULL,
                    compliance_remarks = NULL,
                    compliance_verified_by = NULL,
                    compliance_verified_at = NULL,
                    compliance_rejection_reason = NULL
                WHERE id = @id AND cleanliness_proof IS NOT NULL",
                new { id });

            if (affected == 0)
                return Results.Json(new { error = $"No compliance record found with ID {id}." }, statusCode: 404);

            UploadHelper.DeleteUploadedFiles(filesToDelete);

            return Results.Json(new { success = true, deletedId = id });
        });
    }
}

public record RejectBody(string? Reason);
