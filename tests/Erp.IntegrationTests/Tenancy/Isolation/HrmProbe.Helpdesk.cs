using System.Text.Json;

namespace Erp.IntegrationTests.Tenancy.Isolation;

/// <summary>
/// The isolation material of the HR helpdesk routes (slice S1.72c): A's queue with the token user and a colleague as agents, a category, a canned response, tickets raised by the
/// token user, a published article. The other customer's calls name A's ids and get "not found" or an empty answer (a ticket's existence is never revealed).
/// </summary>
public sealed partial class HrmProbe
{
    private static bool HelpdeskRoute(string pattern) => pattern.StartsWith("/api/hrm/helpdesk", StringComparison.Ordinal);

    private async Task<(string Path, string? Body, List<string> Markers)> HelpdeskSetupAsync(Material a, ApiEndpoint endpoint, string tokenA, CancellationToken ct)
    {
        var markers = new List<string>();
        await using var c = await fx.OpenAdminAsync(fx.CodeA, ct);
        var company = await Recruitment.CareersSupport.ScalarAsync<Guid>(c, "select company_id from hrm.employments where id = $1", ct, a.Punching);
        var me = await Recruitment.CareersSupport.ScalarAsync<Guid>(c, "select user_ref from hrm.employments where id = $1", ct, a.Punching);
        var colleague = await Recruitment.CareersSupport.ScalarAsync<Guid>(c, "select user_ref from hrm.employments where id = $1", ct, a.Employment);
        const string Base = "/api/hrm/helpdesk";

        async Task<JsonElement> CallAsync(HttpMethod method, string path, object? body = null)
        {
            var reply = await SendAsync(fx.HostA, tokenA, method, path, body is null ? null : Json(body), hints: false, ct);
            Assert.True((int)reply.Status is >= 200 and < 300, path + ": " + reply.Body);
            return reply.Body.Length == 0 ? default : JsonDocument.Parse(reply.Body).RootElement.Clone();
        }

        string Code() => "p" + Guid.NewGuid().ToString("N")[..10];

        async Task<Guid> QueueAsync(bool members = false)
        {
            var made = await CallAsync(HttpMethod.Post, Base + "/queues", new { companyId = company, code = Code(), name = new { en = "Probe queue", ur = "جانچ" } });
            var id = made.GetProperty("id").GetGuid();
            markers.Add(id.ToString());
            if (members)
            {
                await CallAsync(HttpMethod.Post, $"{Base}/queues/{id}/members/{me}", new { });
            }

            return id;
        }

        async Task<Guid> CategoryAsync()
        {
            var made = await CallAsync(HttpMethod.Post, Base + "/categories", new
            {
                companyId = company, code = Code(), name = new { en = "Probe category", ur = "جانچ" }, queueId = await QueueAsync(members: true),
                responseHours = 8, resolutionHours = 48, hoursBasis = "calendar", routing = Array.Empty<object>(),
            });
            var id = made.GetProperty("id").GetGuid();
            markers.Add(id.ToString());
            return id;
        }

        async Task<Guid> TicketAsync(string status = "open")
        {
            var made = await CallAsync(HttpMethod.Post, Base + "/tickets", new { categoryId = await CategoryAsync(), subject = "Probe ticket", body = "Probe request" });
            var id = made.GetProperty("id").GetGuid();
            markers.Add(id.ToString());
            if (status == "resolved")
            {
                await CallAsync(HttpMethod.Post, $"{Base}/tickets/{id}/status", new { status = "resolved" });
            }

            return id;
        }

        async Task<(Guid Id, string Code)> ArticleAsync(bool publish)
        {
            var code = Code();
            var made = await CallAsync(HttpMethod.Post, Base + "/kb", new { companyId = company, code, language = "en", title = "Probe article", body = "<p>Probe text</p>", audienceRule = new { } });
            var id = made.GetProperty("id").GetGuid();
            markers.Add(id.ToString());
            markers.Add(code);
            if (publish)
            {
                await CallAsync(HttpMethod.Post, $"{Base}/kb/{id}/publish", new { });
            }

            return (id, code);
        }

        var key = endpoint.Method + " " + endpoint.Pattern;
        switch (key)
        {
            case "GET /api/hrm/helpdesk/queues":
                await QueueAsync();
                return ($"{Base}/queues?companyId={company}", null, markers);
            case "POST /api/hrm/helpdesk/queues":
                return (Base + "/queues", Json(new { companyId = company, code = Code(), name = new { en = "Probe", ur = "جانچ" } }), markers);
            case "POST /api/hrm/helpdesk/queues/{id:guid}/members/{userId:guid}":
                return ($"{Base}/queues/{await QueueAsync()}/members/{colleague}", Json(new { }), markers);
            case "DELETE /api/hrm/helpdesk/queues/{id:guid}/members/{userId:guid}":
            {
                var queue = await QueueAsync();
                await CallAsync(HttpMethod.Post, $"{Base}/queues/{queue}/members/{colleague}", new { });
                return ($"{Base}/queues/{queue}/members/{colleague}", null, markers);
            }

            case "GET /api/hrm/helpdesk/categories":
                await CategoryAsync();
                return ($"{Base}/categories?companyId={company}", null, markers);
            case "POST /api/hrm/helpdesk/categories":
                return (Base + "/categories", Json(new
                {
                    companyId = company, code = Code(), name = new { en = "Probe", ur = "جانچ" }, queueId = await QueueAsync(), responseHours = 4, resolutionHours = 24, hoursBasis = "working",
                }), markers);
            case "PUT /api/hrm/helpdesk/categories/{id:guid}":
            {
                var queue = await QueueAsync();
                return ($"{Base}/categories/{await CategoryAsync()}", Json(new { name = new { en = "Probe 2", ur = "جانچ" }, queueId = queue, responseHours = 4, resolutionHours = 24, hoursBasis = "calendar" }), markers);
            }

            case "POST /api/hrm/helpdesk/categories/{id:guid}/retire":
                return ($"{Base}/categories/{await CategoryAsync()}/retire", Json(new { }), markers);
            case "GET /api/hrm/helpdesk/canned":
            case "POST /api/hrm/helpdesk/canned/{id:guid}/retire":
            {
                var made = await CallAsync(HttpMethod.Post, Base + "/canned", new { companyId = company, code = Code(), title = new { en = "Probe", ur = "جانچ" }, body = new { en = "Thanks" } });
                var id = made.GetProperty("id").GetGuid();
                markers.Add(id.ToString());
                return endpoint.Method == "GET" ? (Base + "/canned", null, markers) : ($"{Base}/canned/{id}/retire", Json(new { }), markers);
            }

            case "POST /api/hrm/helpdesk/canned":
                return (Base + "/canned", Json(new { companyId = company, code = Code(), title = new { en = "Probe", ur = "جانچ" }, body = new { en = "Thanks" } }), markers);
            case "GET /api/hrm/helpdesk/suggestions":
                await ArticleAsync(publish: true);
                return (Base + "/suggestions?subject=probe%20article", null, markers);
            case "POST /api/hrm/helpdesk/tickets":
                return (Base + "/tickets", Json(new { categoryId = await CategoryAsync(), subject = "Probe ticket", body = "Probe request" }), markers);
            case "GET /api/hrm/helpdesk/my-tickets":
                await TicketAsync();
                return (Base + "/my-tickets", null, markers);
            case "POST /api/hrm/helpdesk/tickets/{id:guid}/rating":
                return ($"{Base}/tickets/{await TicketAsync("resolved")}/rating", Json(new { score = 4 }), markers);
            case "GET /api/hrm/helpdesk/tickets/{id:guid}":
                return ($"{Base}/tickets/{await TicketAsync()}", null, markers);
            case "POST /api/hrm/helpdesk/tickets/{id:guid}/messages":
                return ($"{Base}/tickets/{await TicketAsync()}/messages", Json(new { body = "Probe answer" }), markers);
            case "GET /api/hrm/helpdesk/queue-tickets":
                await TicketAsync();
                return (Base + "/queue-tickets", null, markers);
            case "POST /api/hrm/helpdesk/tickets/{id:guid}/assign":
                return ($"{Base}/tickets/{await TicketAsync()}/assign", Json(new { userId = me }), markers);
            case "POST /api/hrm/helpdesk/tickets/{id:guid}/status":
                return ($"{Base}/tickets/{await TicketAsync()}/status", Json(new { status = "resolved" }), markers);
            case "POST /api/hrm/helpdesk/tickets/{id:guid}/merge":
            {
                var first = await TicketAsync();
                return ($"{Base}/tickets/{first}/merge", Json(new { intoId = await TicketAsync() }), markers);
            }

            case "POST /api/hrm/helpdesk/tickets/{id:guid}/links":
            {
                var first = await TicketAsync();
                return ($"{Base}/tickets/{first}/links", Json(new { linkedId = await TicketAsync() }), markers);
            }

            case "GET /api/hrm/helpdesk/report":
                await TicketAsync();
                return ($"{Base}/report?companyId={company}", null, markers);
            case "GET /api/hrm/helpdesk/kb":
                await ArticleAsync(publish: true);
                return ($"{Base}/kb?companyId={company}", null, markers);
            case "GET /api/hrm/helpdesk/kb/by-code/{code}":
                return ($"{Base}/kb/by-code/{(await ArticleAsync(publish: true)).Code}", null, markers);
            case "POST /api/hrm/helpdesk/kb/by-code/{code}/vote":
                return ($"{Base}/kb/by-code/{(await ArticleAsync(publish: true)).Code}/vote", Json(new { helpful = true }), markers);
            case "POST /api/hrm/helpdesk/kb":
                return (Base + "/kb", Json(new { companyId = company, code = Code(), language = "en", title = "Probe", body = "<p>Probe</p>" }), markers);
            case "POST /api/hrm/helpdesk/kb/{id:guid}/versions":
                return ($"{Base}/kb/{(await ArticleAsync(publish: false)).Id}/versions", Json(new { language = "en", title = "Probe v2", body = "<p>Probe v2</p>" }), markers);
            case "POST /api/hrm/helpdesk/kb/{id:guid}/publish":
                return ($"{Base}/kb/{(await ArticleAsync(publish: false)).Id}/publish", Json(new { }), markers);
            case "POST /api/hrm/helpdesk/kb/{id:guid}/retire":
                return ($"{Base}/kb/{(await ArticleAsync(publish: false)).Id}/retire", Json(new { }), markers);
            default:
                throw new InvalidOperationException($"No probe target for helpdesk endpoint {key}; extend HrmProbe.Helpdesk.");
        }
    }
}
