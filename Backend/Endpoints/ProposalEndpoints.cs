using System.Text.RegularExpressions;
using Dapper;
using SuaveApi.Data;
using SuaveApi.Helpers;

namespace SuaveApi.Endpoints;

public static class ProposalEndpoints
{
    private static readonly Regex TimePattern = new(@"^([01]\d|2[0-3]):[0-5]\d$");
    private static readonly Regex DatePattern = new(@"^\d{4}-\d{2}-\d{2}$");

    public static void MapProposalEndpoints(this WebApplication app)
    {
        // 3. Get event proposals/bookings. Guests only receive approved events and public fields.
        app.MapGet("/api/proposals", async (HttpContext ctx) =>
        {
            var user = await SessionResolver.ResolveAsync(ctx);
            using var db = Db.Open();

            if (user is null)
            {
                var publicRows = await db.QueryAsync(@"
                    SELECT b.id, b.title, b.description, b.organization_name, b.event_date, b.start_time, b.end_time,
                           b.venue, b.status, b.google_form_url, b.max_participants, b.current_registered, b.resources_needed,
                           u.display_name AS submitted_by
                    FROM bookings b
                    LEFT JOIN users u ON u.id = b.user_id
                    WHERE b.status = 'Approved'
                    ORDER BY b.event_date ASC");
                return Results.Json(JsonHelpers.ToDictList(publicRows));
            }

            var isStaff = Roles.IsStaff(user.Role);
            var baseQuery = @"
                SELECT b.*, u.display_name AS submitted_by, v.display_name AS verified_by_name
                FROM bookings b
                LEFT JOIN users u ON u.id = b.user_id
                LEFT JOIN users v ON v.id = b.compliance_verified_by";

            var rows = isStaff
                ? await db.QueryAsync($"{baseQuery} ORDER BY b.event_date ASC")
                : await db.QueryAsync($"{baseQuery} WHERE b.status = 'Approved' OR b.user_id = @userId ORDER BY b.event_date ASC", new { userId = user.Id });

            return Results.Json(JsonHelpers.ToDictList(rows));
        });

        // 4. Submit a new event proposal with required PDF upload (starts as Under Review - OSAS)
        app.MapPost("/api/proposals", async (HttpContext ctx) =>
        {
            var (err, user) = await AuthFilters.RequireAuthAsync(ctx);
            if (err is not null) return err;

            if (!ctx.Request.HasFormContentType) return Results.Json(new { error = "Invalid request." }, statusCode: 400);
            var form = await ctx.Request.ReadFormAsync();

            string Field(string name) => form[name].ToString() ?? "";
            var title = Field("title");
            var description = Field("description");
            var organizationName = Field("organizationName");
            var eventDate = Field("eventDate");
            var startTime = Field("startTime");
            var endTime = Field("endTime");
            var venue = Field("venue");
            var resourcesNeeded = Field("resourcesNeeded");

            var pdfFile = form.Files["pdfFile"];
            if (pdfFile is null) return Results.Json(new { error = "A PDF proposal document is required." }, statusCode: 400);

            if (pdfFile.Length > 15 * 1024 * 1024)
                return Results.Json(new { error = "File too large. PDF must be 15 MB or smaller." }, statusCode: 400);
            if (pdfFile.ContentType != "application/pdf" || !Path.GetExtension(pdfFile.FileName).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
                return Results.Json(new { error = "Only PDF files are allowed!" }, statusCode: 400);

            var pdfFilename = FileSecurity.UniqueFileName(pdfFile.FileName);
            var savedPath = Path.Combine(Paths.UploadsDir, pdfFilename);
            await using (var stream = File.Create(savedPath)) await pdfFile.CopyToAsync(stream);

            void RemoveUpload() { if (File.Exists(savedPath)) File.Delete(savedPath); }

            if (!FileSecurity.FileStartsWith(savedPath, FileSecurity.PdfSignature))
            {
                RemoveUpload();
                return Results.Json(new { error = "That file is not a valid PDF." }, statusCode: 400);
            }

            if (!TimePattern.IsMatch(startTime) || !TimePattern.IsMatch(endTime))
            {
                RemoveUpload();
                return Results.Json(new { error = "A valid start time and end time are required." }, statusCode: 400);
            }
            if (string.Compare(endTime, startTime, StringComparison.Ordinal) <= 0)
            {
                RemoveUpload();
                return Results.Json(new { error = "End time must be later than the start time." }, statusCode: 400);
            }

            // Proposals need lead time, and can't be scheduled unreasonably far out (must match script.js)
            const int minLeadDays = 7;
            const int maxLeadDays = 365;
            string DateOnly(int daysFromToday) => DateTime.Now.Date.AddDays(daysFromToday).ToString("yyyy-MM-dd");
            var minDate = DateOnly(minLeadDays);
            var maxDate = DateOnly(maxLeadDays);

            if (!DatePattern.IsMatch(eventDate) || string.Compare(eventDate, minDate, StringComparison.Ordinal) < 0)
            {
                RemoveUpload();
                return Results.Json(new { error = $"Events must be proposed at least {minLeadDays} days in advance." }, statusCode: 400);
            }
            if (string.Compare(eventDate, maxDate, StringComparison.Ordinal) > 0)
            {
                RemoveUpload();
                return Results.Json(new { error = $"Events can't be scheduled more than {maxLeadDays} days ahead." }, statusCode: 400);
            }

            using var db = Db.Open();
            try
            {
                if (!venue.StartsWith("Online"))
                {
                    var clash = await db.QueryFirstOrDefaultAsync(@"
                        SELECT id FROM bookings
                        WHERE event_date = @eventDate AND venue = @venue
                          AND status IN ('Under Review - OSAS', 'Under Review - Adviser', 'Approved')
                          AND (start_time IS NULL OR end_time IS NULL OR (start_time < @endTime AND end_time > @startTime))
                        LIMIT 1",
                        new { eventDate, venue, endTime, startTime });

                    if (clash is not null)
                    {
                        RemoveUpload();
                        return Results.Json(new { error = "This venue is already requested or booked for an overlapping time on that date." }, statusCode: 409);
                    }
                }

                var insertedId = await db.ExecuteScalarAsync<int>(@"
                    INSERT INTO bookings (title, description, organization_name, event_date, start_time, end_time, venue, resources_needed, user_id, proposal_file, status)
                    VALUES (@title, @description, @organizationName, @eventDate, @startTime, @endTime, @venue, @resourcesNeeded, @userId, @pdfFilename, 'Under Review - OSAS');
                    SELECT LAST_INSERT_ID();",
                    new { title, description, organizationName, eventDate, startTime, endTime, venue, resourcesNeeded, userId = user!.Id, pdfFilename });

                return Results.Json(new { success = true, proposalId = insertedId });
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Error creating proposal with file: {ex.Message}");
                RemoveUpload();
                return Results.Json(new { error = "Failed to submit proposal." }, statusCode: 500);
            }
        }).DisableAntiforgery();

        // 5. Update proposal status (OSAS then Admin) - role and workflow stage are enforced here
        app.MapPut("/api/proposals/{id}", async (HttpContext ctx, int id, StatusBody body) =>
        {
            var (err, user) = await AuthFilters.RequireAuthAsync(ctx);
            if (err is not null) return err;

            var status = body.Status ?? "";
            var rejectionReason = (body.RejectionReason ?? "").Trim();
            if (rejectionReason.Length > 1000) rejectionReason = rejectionReason[..1000];

            using var db = Db.Open();
            var booking = await db.QueryFirstOrDefaultAsync("SELECT id, status FROM bookings WHERE id = @id", new { id });
            if (booking is null) return Results.Json(new { error = $"No booking found with ID {id}." }, statusCode: 404);

            if (!Roles.CanChangeStatus((string)booking.status, status, user!.Role))
                return Results.Json(new { error = "Your account cannot make that change at this stage of the approval workflow." }, statusCode: 403);

            var affected = await db.ExecuteAsync(
                "UPDATE bookings SET status = @status, rejection_reason = @reason WHERE id = @id AND status = @currentStatus",
                new { status, reason = status == "Rejected" ? rejectionReason : "", id, currentStatus = (string)booking.status });

            if (affected == 0)
                return Results.Json(new { error = "This proposal was just updated by someone else. Please refresh." }, statusCode: 409);

            return Results.Json(new { success = true, status, message = "Proposal status updated successfully in database." });
        });

        // 5a. Delete a single proposal/booking row (OSAS, Admin, or Adviser only)
        app.MapDelete("/api/proposals/{id:int}", async (HttpContext ctx, int id) =>
        {
            var (err, _) = await AuthFilters.RequireRoleAsync(ctx, Roles.StaffRoles);
            if (err is not null) return err;

            using var db = Db.Open();
            var booking = await db.QueryFirstOrDefaultAsync(
                "SELECT id, proposal_file, cleanliness_proof, cleanliness_photos FROM bookings WHERE id = @id",
                new { id });

            if (booking is null)
                return Results.Json(new { error = $"No booking found with ID {id}." }, statusCode: 404);

            var filesToDelete = new List<string?>
            {
                (string?)booking.proposal_file,
                (string?)booking.cleanliness_proof
            };
            filesToDelete.AddRange(UploadHelper.ParseFilenameArray((string?)booking.cleanliness_photos));

            var affected = await db.ExecuteAsync("DELETE FROM bookings WHERE id = @id", new { id });
            if (affected == 0)
                return Results.Json(new { error = $"No booking found with ID {id}." }, statusCode: 404);

            UploadHelper.DeleteUploadedFiles(filesToDelete);

            return Results.Json(new { success = true, deletedId = id });
        });
    }
}

public record StatusBody(string? Status, string? RejectionReason);
