using System.Text.Json;

namespace Erp.IntegrationTests.Tenancy.Isolation;

/// <summary>
/// The isolation material of announcements, polls, surveys and the directory (slice S1.72c instalment 2): A's announcement, poll and survey made through A's own API by the token
/// user (who is in the audience of each), so the other customer's calls name A's ids and get "not found" (an item's existence is never revealed).
/// </summary>
public sealed partial class HrmProbe
{
    private static readonly string[] YesOnly = ["yes"];

    private static readonly object[] SurveyQuestions = [new { code = "q1", text = "How are you?", type = "rating" }];

    private static bool EngagementRoute(string pattern) =>
        pattern.StartsWith("/api/hrm/engagement", StringComparison.Ordinal) || pattern.StartsWith("/api/hrm/directory", StringComparison.Ordinal);

    private async Task<(string Path, string? Body, List<string> Markers)> EngagementSetupAsync(Material a, ApiEndpoint endpoint, string tokenA, CancellationToken ct)
    {
        var markers = new List<string>();
        await using var c = await fx.OpenAdminAsync(fx.CodeA, ct);
        var company = await Recruitment.CareersSupport.ScalarAsync<Guid>(c, "select company_id from hrm.employments where id = $1", ct, a.Punching);
        const string Base = "/api/hrm/engagement";
        var companyToday = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi")).DateTime); // the company date (Asia/Karachi), as the other probes
        var yesterday = companyToday.AddDays(-1);
        var later = companyToday.AddDays(30);

        async Task<JsonElement> CallAsync(HttpMethod method, string path, object? body = null)
        {
            var reply = await SendAsync(fx.HostA, tokenA, method, path, body is null ? null : Json(body), hints: false, ct);
            Assert.True((int)reply.Status is >= 200 and < 300, path + ": " + reply.Body);
            return reply.Body.Length == 0 ? default : JsonDocument.Parse(reply.Body).RootElement.Clone();
        }

        async Task<Guid> AnnouncementAsync(bool publish)
        {
            var made = await CallAsync(HttpMethod.Post, Base + "/announcements", new { companyId = company, title = "Probe announcement", body = "<p>Probe</p>", audienceRule = new { }, requiresAck = true });
            var id = made.GetProperty("id").GetGuid();
            markers.Add(id.ToString());
            if (publish)
            {
                await CallAsync(HttpMethod.Post, $"{Base}/announcements/{id}/publish", new { });
            }

            return id;
        }

        async Task<Guid> PollAsync(bool open)
        {
            var made = await CallAsync(HttpMethod.Post, Base + "/polls", new
            {
                companyId = company, question = "Probe poll?", options = new[] { new { code = "yes", text = "Yes" }, new { code = "no", text = "No" } }, anonymous = true, audienceRule = new { }, closesOn = later,
            });
            var id = made.GetProperty("id").GetGuid();
            markers.Add(id.ToString());
            if (open)
            {
                await CallAsync(HttpMethod.Post, $"{Base}/polls/{id}/open?rowVersion=1", new { });
            }

            return id;
        }

        async Task<Guid> SurveyAsync(bool open)
        {
            var made = await CallAsync(HttpMethod.Post, Base + "/surveys", new
            {
                companyId = company, kind = "pulse", title = "Probe survey", anonymous = true, segmentRule = new { }, opensOn = yesterday, closesOn = later,
                questions = SurveyQuestions,
            });
            var id = made.GetProperty("id").GetGuid();
            markers.Add(id.ToString());
            if (open)
            {
                await CallAsync(HttpMethod.Post, $"{Base}/surveys/{id}/open?rowVersion=1", new { });
            }

            return id;
        }

        var key = endpoint.Method + " " + endpoint.Pattern;
        switch (key)
        {
            case "GET /api/hrm/engagement/announcements":
                await AnnouncementAsync(publish: false);
                return ($"{Base}/announcements?companyId={company}", null, markers);
            case "POST /api/hrm/engagement/announcements":
                return (Base + "/announcements", Json(new { companyId = company, title = "Probe", body = "<p>Probe</p>", audienceRule = new { } }), markers);
            case "PUT /api/hrm/engagement/announcements/{id:guid}":
                return ($"{Base}/announcements/{await AnnouncementAsync(publish: false)}", Json(new { title = "Probe 2", body = "<p>Probe 2</p>", audienceRule = new { } }), markers);
            case "POST /api/hrm/engagement/announcements/{id:guid}/publish":
                return ($"{Base}/announcements/{await AnnouncementAsync(publish: false)}/publish", Json(new { }), markers);
            case "POST /api/hrm/engagement/announcements/{id:guid}/withdraw":
                return ($"{Base}/announcements/{await AnnouncementAsync(publish: true)}/withdraw", Json(new { }), markers);
            case "GET /api/hrm/engagement/announcements/{id:guid}/tracking":
                return ($"{Base}/announcements/{await AnnouncementAsync(publish: true)}/tracking", null, markers);
            case "GET /api/hrm/engagement/my/announcements":
                await AnnouncementAsync(publish: true);
                return (Base + "/my/announcements", null, markers);
            case "POST /api/hrm/engagement/my/announcements/{id:guid}/acknowledge":
                return ($"{Base}/my/announcements/{await AnnouncementAsync(publish: true)}/acknowledge", Json(new { }), markers);
            case "GET /api/hrm/engagement/polls":
                await PollAsync(open: false);
                return ($"{Base}/polls?companyId={company}", null, markers);
            case "POST /api/hrm/engagement/polls":
                return (Base + "/polls", Json(new { companyId = company, question = "Probe?", options = new[] { new { code = "a", text = "A" }, new { code = "b", text = "B" } }, audienceRule = new { }, closesOn = later }), markers);
            case "PUT /api/hrm/engagement/polls/{id:guid}":
                return ($"{Base}/polls/{await PollAsync(open: false)}", Json(new { question = "Probe 2?", options = new[] { new { code = "a", text = "A" }, new { code = "b", text = "B" } }, audienceRule = new { }, closesOn = later, rowVersion = 1 }), markers);
            case "DELETE /api/hrm/engagement/polls/{id:guid}":
                return ($"{Base}/polls/{await PollAsync(open: false)}?rowVersion=1", null, markers);
            case "POST /api/hrm/engagement/polls/{id:guid}/open":
                return ($"{Base}/polls/{await PollAsync(open: false)}/open?rowVersion=1", Json(new { }), markers);
            case "POST /api/hrm/engagement/polls/{id:guid}/close":
                return ($"{Base}/polls/{await PollAsync(open: true)}/close", Json(new { }), markers);
            case "GET /api/hrm/engagement/polls/{id:guid}/results":
            {
                var id = await PollAsync(open: true);
                await CallAsync(HttpMethod.Post, $"{Base}/polls/{id}/close", new { });
                return ($"{Base}/polls/{id}/results", null, markers);
            }

            case "GET /api/hrm/engagement/my/polls":
                await PollAsync(open: true);
                return (Base + "/my/polls", null, markers);
            case "POST /api/hrm/engagement/my/polls/{id:guid}/vote":
                return ($"{Base}/my/polls/{await PollAsync(open: true)}/vote", Json(new { choices = YesOnly }), markers);
            case "GET /api/hrm/engagement/surveys":
                await SurveyAsync(open: false);
                return ($"{Base}/surveys?companyId={company}", null, markers);
            case "POST /api/hrm/engagement/surveys":
                return (Base + "/surveys", Json(new
                {
                    companyId = company, kind = "pulse", title = "Probe", segmentRule = new { }, opensOn = yesterday, closesOn = later, questions = SurveyQuestions,
                }), markers);
            case "PUT /api/hrm/engagement/surveys/{id:guid}":
                return ($"{Base}/surveys/{await SurveyAsync(open: false)}", Json(new { kind = "pulse", title = "Probe 2", segmentRule = new { }, opensOn = yesterday, closesOn = later, questions = SurveyQuestions, rowVersion = 1 }), markers);
            case "DELETE /api/hrm/engagement/surveys/{id:guid}":
                return ($"{Base}/surveys/{await SurveyAsync(open: false)}?rowVersion=1", null, markers);
            case "POST /api/hrm/engagement/surveys/{id:guid}/open":
                return ($"{Base}/surveys/{await SurveyAsync(open: false)}/open?rowVersion=1", Json(new { }), markers);
            case "POST /api/hrm/engagement/surveys/{id:guid}/close":
                return ($"{Base}/surveys/{await SurveyAsync(open: true)}/close", Json(new { }), markers);
            case "GET /api/hrm/engagement/surveys/{id:guid}/results":
            {
                var id = await SurveyAsync(open: true);
                await CallAsync(HttpMethod.Post, $"{Base}/surveys/{id}/close", new { });
                return ($"{Base}/surveys/{id}/results", null, markers);
            }

            case "GET /api/hrm/engagement/my/surveys":
                await SurveyAsync(open: true);
                return (Base + "/my/surveys", null, markers);
            case "POST /api/hrm/engagement/my/surveys/{id:guid}/respond":
                return ($"{Base}/my/surveys/{await SurveyAsync(open: true)}/respond", Json(new { answers = new Dictionary<string, int> { ["q1"] = 4 } }), markers);
            case "GET /api/hrm/directory":
                return ($"/api/hrm/directory?companyId={company}", null, markers);
            default:
                throw new InvalidOperationException($"No probe target for engagement endpoint {key}; extend HrmProbe.Engagement.");
        }
    }
}
