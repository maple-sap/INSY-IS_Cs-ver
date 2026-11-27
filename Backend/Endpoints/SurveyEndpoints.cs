using System.Text.Json;
using Dapper;
using SuaveApi.Data;
using SuaveApi.Helpers;

namespace SuaveApi.Endpoints;

public static class SurveyEndpoints
{
    private static bool ValidAnswers(List<int>? answers, int count) =>
        answers is not null && answers.Count == count && answers.All(a => a is >= 1 and <= 5);

    // Standard SUS scoring: odd items contribute (answer - 1), even items (5 - answer), total x 2.5 -> 0..100
    private static double ComputeSus(List<int> answers) =>
        answers.Select((a, i) => i % 2 == 0 ? a - 1 : 5 - a).Sum() * 2.5;

    // Functional suitability: mean rating as a percentage of the maximum (5)
    private static double ComputeFunctional(List<int> answers) => (answers.Average() / 5.0) * 100;

    public static void MapSurveyEndpoints(this WebApplication app)
    {
        app.MapGet("/api/survey/metrics", async (HttpContext ctx) =>
        {
            using var db = Db.Open();
            var r = await db.QueryFirstAsync(
                "SELECT COUNT(*) AS responses, AVG(sus_score) AS sus, AVG(functional_score) AS functional FROM survey_responses");

            double Round1(object? v) => v is null ? 0 : Math.Round(Convert.ToDouble(v), 1);

            var user = await SessionResolver.ResolveAsync(ctx);
            var hasResponded = false;
            if (user is not null)
            {
                var mine = await db.QueryFirstOrDefaultAsync("SELECT id FROM survey_responses WHERE user_id = @id", new { id = user.Id });
                hasResponded = mine is not null;
            }

            return Results.Json(new
            {
                responses = Convert.ToInt32(r.responses),
                sus = Round1(r.sus),
                functional = Round1(r.functional),
                hasResponded
            });
        });

        app.MapPost("/api/survey", async (HttpContext ctx, SurveyBody body) =>
        {
            var (err, user) = await AuthFilters.RequireAuthAsync(ctx);
            if (err is not null) return err;

            if (!ValidAnswers(body.SusAnswers, 10) || !ValidAnswers(body.FsAnswers, 4))
                return Results.Json(new { error = "Please answer every survey question (ratings 1 to 5)." }, statusCode: 400);

            using var db = Db.Open();
            await db.ExecuteAsync(@"
                INSERT INTO survey_responses (user_id, sus_answers, fs_answers, sus_score, functional_score)
                VALUES (@userId, @susAnswers, @fsAnswers, @susScore, @functionalScore)
                ON DUPLICATE KEY UPDATE
                    sus_answers = VALUES(sus_answers), fs_answers = VALUES(fs_answers),
                    sus_score = VALUES(sus_score), functional_score = VALUES(functional_score),
                    updated_at = NOW()",
                new
                {
                    userId = user!.Id,
                    susAnswers = JsonSerializer.Serialize(body.SusAnswers),
                    fsAnswers = JsonSerializer.Serialize(body.FsAnswers),
                    susScore = ComputeSus(body.SusAnswers!),
                    functionalScore = ComputeFunctional(body.FsAnswers!)
                });

            return Results.Json(new { success = true });
        });
    }
}

public record SurveyBody(List<int>? SusAnswers, List<int>? FsAnswers);
