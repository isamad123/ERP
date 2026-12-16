using System.Net;
using Erp.IntegrationTests.Recruitment;
using Microsoft.AspNetCore.Builder;

namespace Erp.IntegrationTests.Tenancy.Isolation;

/// <summary>
/// The cross-customer probe of the public careers endpoints (slice S1.66a; D-02, finding 3). Both customers open their careers page and publish a posting; customer A
/// also gets a candidate who applied through A's own careers API and is signed in. Then, for the endpoint under test:
/// <list type="number">
/// <item>B's host (with and without headers and query naming A) aimed at A's material: A's posting public id is "not found", A's form token is refused, A's candidate
/// session is "signed out" (401), A's application cannot be withdrawn; B's lists and site answer B's own; nothing of A's appears in any answer; never 5xx.</item>
/// <item>An unknown host: 404.</item>
/// <item>A's database is unchanged by all of the above; then a positive control on A's own host shows the endpoint works for A.</item>
/// </list>
/// </summary>
public sealed class CareersProbe(IsolationFixture fx, WebApplication app)
{
    private const string Address = "203.0.113.77";

    private sealed record Material(CareersPosting Posting, string Email, string Session, Guid Application, string AccountToken, string PostingToken, string OfferToken = "");

    public async Task<IReadOnlyList<string>> RunAsync(ApiEndpoint endpoint, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (endpoint.Pattern.StartsWith("/api/public/id-cards/", StringComparison.Ordinal))
        {
            return await RunIdCardAsync(endpoint, ct); // S1.73a: the public ID card check shares the careers page's reviewed list and its kind of probe
        }

        var failures = new List<string>();
        var a = await MaterialAsync(fx.CodeA, fx.HostA, ct);
        await MaterialAsync(fx.CodeB, fx.HostB, ct);
        var markers = new[] { a.Posting.PublicId, a.Posting.Title, a.Email, a.Application.ToString(), a.Posting.Posting.ToString(), a.Posting.Requisition.ToString() };
        var method = new HttpMethod(endpoint.Method);
        var (path, body, form, session, expected) = Crossed(endpoint, a);
        var before = await fx.FingerprintAsync(fx.CodeA, ct);
        foreach (var hints in new[] { false, true })
        {
            var label = hints ? "B host + headers/query naming A" : "B host";
            var target = hints ? path + (path.Contains('?', StringComparison.Ordinal) ? "&" : "?") + "tenant=" + fx.CodeA + "&tenantCode=" + fx.CodeA : path;
            var reply = await CareersSupport.SendAsync(app, fx.HostB, method, target, body, form?.Invoke(), Address, session,
                headers: hints ? [("X-Tenant", fx.CodeA), ("X-Tenant-Code", fx.CodeA), ("X-Forwarded-Host", fx.HostA), ("Forwarded", "host=" + fx.HostA)] : null, ct: ct);
            if ((int)reply.Status >= 500)
            {
                failures.Add($"{endpoint} [{label}]: server error {(int)reply.Status}. {Short(reply.Body)}");
            }
            else if (reply.Status != expected)
            {
                failures.Add($"{endpoint} [{label}]: expected {(int)expected}, got {(int)reply.Status}. {Short(reply.Body)}");
            }

            var found = markers.Where(m => reply.Body.Contains(m, StringComparison.OrdinalIgnoreCase)).ToList();
            if (found.Count > 0)
            {
                failures.Add($"{endpoint} [{label}]: LEAK: the answer contains customer A's data {string.Join(", ", found)}. {Short(reply.Body)}");
            }
        }

        var unknown = await CareersSupport.SendAsync(app, "unknown-" + fx.Tenancy.Suffix + ".erp.test", method, path, body, form?.Invoke(), Address, session, ct: ct);
        if (unknown.Status != HttpStatusCode.NotFound)
        {
            failures.Add($"{endpoint} [unknown host]: expected 404, got {(int)unknown.Status}.");
        }

        var changed = IsolationFixture.Changed(before, await fx.FingerprintAsync(fx.CodeA, ct));
        if (changed.Count > 0)
        {
            failures.Add($"{endpoint}: customer A's database changed during the cross-customer calls: {string.Join(", ", changed)}");
        }

        var own = await PositiveControlAsync(endpoint, a, ct);
        if (own is not null)
        {
            failures.Add($"{endpoint}: positive control failed: {own}");
        }

        return failures;
    }

    /// <summary>
    /// The public ID card check (slice S1.73a, FR-HRM-EMP-14, R-957): both customers have an employee with a card in force and the check open. B's host asked for A's card
    /// reference (with and without headers and query naming A) answers "not found" (404) and never the reference or "valid"; an unknown host answers 404; A's database is
    /// unchanged; on A's own host the same reference answers "valid" with nothing else.
    /// </summary>
    private async Task<IReadOnlyList<string>> RunIdCardAsync(ApiEndpoint endpoint, CancellationToken ct)
    {
        var failures = new List<string>();
        var hr = new HrmProbe(fx, app);
        var reference = await hr.CardReferenceAsync(fx.CodeA, fx.HostA, ct);
        await hr.CardReferenceAsync(fx.CodeB, fx.HostB, ct);
        var path = "/api/public/id-cards/" + reference;
        var before = await fx.FingerprintAsync(fx.CodeA, ct);
        foreach (var hints in new[] { false, true })
        {
            var label = hints ? "B host + headers/query naming A" : "B host";
            var target = hints ? path + "?tenant=" + fx.CodeA + "&tenantCode=" + fx.CodeA : path;
            var reply = await CareersSupport.SendAsync(app, fx.HostB, HttpMethod.Get, target, null, null, Address, null,
                headers: hints ? [("X-Tenant", fx.CodeA), ("X-Tenant-Code", fx.CodeA), ("X-Forwarded-Host", fx.HostA), ("Forwarded", "host=" + fx.HostA)] : null, ct: ct);
            if (reply.Status != HttpStatusCode.NotFound)
            {
                failures.Add($"{endpoint} [{label}]: expected 404, got {(int)reply.Status}. {Short(reply.Body)}");
            }

            if (reply.Body.Contains(reference, StringComparison.Ordinal) || reply.Body.Contains("\"valid\"", StringComparison.Ordinal))
            {
                failures.Add($"{endpoint} [{label}]: LEAK: the answer says customer A's card is valid or names its reference. {Short(reply.Body)}");
            }
        }

        var unknown = await CareersSupport.SendAsync(app, "unknown-" + fx.Tenancy.Suffix + ".erp.test", HttpMethod.Get, path, null, null, Address, null, ct: ct);
        if (unknown.Status != HttpStatusCode.NotFound)
        {
            failures.Add($"{endpoint} [unknown host]: expected 404, got {(int)unknown.Status}.");
        }

        var changed = IsolationFixture.Changed(before, await fx.FingerprintAsync(fx.CodeA, ct));
        if (changed.Count > 0)
        {
            failures.Add($"{endpoint}: customer A's database changed during the cross-customer calls: {string.Join(", ", changed)}");
        }

        var own = await CareersSupport.SendAsync(app, fx.HostA, HttpMethod.Get, path, address: Address, ct: ct);
        if (own.Status != HttpStatusCode.OK || own.Body != "{\"status\":\"valid\"}")
        {
            failures.Add($"{endpoint}: positive control failed: expected the card valid on A's own host, got {(int)own.Status}. {Short(own.Body)}");
        }

        return failures;
    }

    /// <summary>B's call aimed at A's material and the answer it must get.</summary>
    private static (string Path, object? Body, Func<HttpContent>? Form, string? Session, HttpStatusCode Expected) Crossed(ApiEndpoint endpoint, Material a)
    {
        var b = CareersSupport.Base;
        return (endpoint.Method + " " + endpoint.Pattern) switch
        {
            "GET /api/public/careers" => (b, null, null, null, HttpStatusCode.OK),
            "GET /api/public/careers/postings" => (b + "/postings?search=" + Uri.EscapeDataString(a.Posting.Title), null, null, null, HttpStatusCode.OK),
            "GET /api/public/careers/feed" => ($"{b}/feed", null, null, null, HttpStatusCode.OK),
            "GET /api/public/careers/postings/{publicId}" => ($"{b}/postings/{a.Posting.PublicId}", null, null, null, HttpStatusCode.NotFound),
            "GET /api/public/careers/postings/{publicId}/form" => ($"{b}/postings/{a.Posting.PublicId}/form", null, null, null, HttpStatusCode.NotFound),
            "POST /api/public/careers/codes" => ($"{b}/codes", new { email = a.Email, purpose = "apply", @for = a.Posting.PublicId, formToken = a.PostingToken }, null, null, HttpStatusCode.BadRequest),
            "POST /api/public/careers/postings/{publicId}/applications" => ($"{b}/postings/{a.Posting.PublicId}/applications", null, () => ApplyForm(a, a.Email, "000000"), null, HttpStatusCode.NotFound),
            "POST /api/public/careers/session" => ($"{b}/session", new { email = a.Email, code = "000000", formToken = a.AccountToken }, null, null, HttpStatusCode.BadRequest),
            "DELETE /api/public/careers/session" => ($"{b}/session", null, null, a.Session, HttpStatusCode.NoContent),
            "GET /api/public/careers/me" => ($"{b}/me", null, null, a.Session, HttpStatusCode.Unauthorized),
            "POST /api/public/careers/me/applications/{id:guid}/withdraw" => ($"{b}/me/applications/{a.Application}/withdraw", new { }, null, a.Session, HttpStatusCode.Unauthorized),
            "POST /api/public/careers/me/talent-pool" => ($"{b}/me/talent-pool", new { action = "give", noticeVersion = CareersSupport.NoticeVersion }, null, a.Session, HttpStatusCode.Unauthorized),
            "GET /api/public/careers/offers/{token}" => ($"{b}/offers/{a.OfferToken}", null, null, null, HttpStatusCode.NotFound),
            "POST /api/public/careers/offers/{token}/code" => ($"{b}/offers/{a.OfferToken}/code", new { }, null, null, HttpStatusCode.Accepted),
            "POST /api/public/careers/offers/{token}/read" => ($"{b}/offers/{a.OfferToken}/read", new { code = "000000" }, null, null, HttpStatusCode.NotFound),
            "POST /api/public/careers/offers/{token}/decision" => ($"{b}/offers/{a.OfferToken}/decision", new { decision = "accept", code = "000000", consent = "I accept" }, null, null, HttpStatusCode.NotFound),
            "POST /api/public/careers/me/reference-consent" => ($"{b}/me/reference-consent", new { action = "give", noticeVersion = CareersSupport.NoticeVersion }, null, a.Session, HttpStatusCode.Unauthorized),
            "GET /api/public/careers/me/data" => ($"{b}/me/data", null, null, a.Session, HttpStatusCode.Unauthorized),
            "POST /api/public/careers/me/erasure" => ($"{b}/me/erasure", new { confirm = "erase" }, null, a.Session, HttpStatusCode.Unauthorized),
            var key => throw new InvalidOperationException($"No probe target for careers endpoint {key}; extend CareersProbe."),
        };
    }

    private async Task<string?> PositiveControlAsync(ApiEndpoint endpoint, Material a, CancellationToken ct)
    {
        var b = CareersSupport.Base;
        var host = fx.HostA;
        CareersReply reply;
        HttpStatusCode expected;
        switch (endpoint.Method + " " + endpoint.Pattern)
        {
            case "GET /api/public/careers":
                (reply, expected) = (await CareersSupport.SendAsync(app, host, HttpMethod.Get, b, address: Address, ct: ct), HttpStatusCode.OK);
                break;
            case "GET /api/public/careers/postings":
                reply = await CareersSupport.SendAsync(app, host, HttpMethod.Get, b + "/postings?search=" + Uri.EscapeDataString(a.Posting.Title), address: Address, ct: ct);
                return reply.Status == HttpStatusCode.OK && reply.Body.Contains(a.Posting.PublicId, StringComparison.Ordinal) ? null : $"A's posting is not listed on A's host ({(int)reply.Status}). {Short(reply.Body)}";
            case "GET /api/public/careers/postings/{publicId}":
                (reply, expected) = (await CareersSupport.SendAsync(app, host, HttpMethod.Get, $"{b}/postings/{a.Posting.PublicId}", address: Address, ct: ct), HttpStatusCode.OK);
                break;
            case "GET /api/public/careers/postings/{publicId}/form":
                (reply, expected) = (await CareersSupport.SendAsync(app, host, HttpMethod.Get, $"{b}/postings/{a.Posting.PublicId}/form", address: Address, ct: ct), HttpStatusCode.OK);
                break;
            case "POST /api/public/careers/codes":
                (reply, expected) = (await CareersSupport.SendAsync(app, host, HttpMethod.Post, $"{b}/codes", new { email = "other-" + a.Email, purpose = "apply", @for = a.Posting.PublicId, formToken = a.PostingToken }, address: Address, ct: ct), HttpStatusCode.Accepted);
                break;
            case "POST /api/public/careers/postings/{publicId}/applications":
                var email = "control-" + Guid.NewGuid().ToString("N")[..10] + "@probe.test";
                var code = await CodeAsync(fx.CodeA, host, email, "apply", a.Posting.PublicId, a.PostingToken, ct);
                (reply, expected) = (await CareersSupport.SendAsync(app, host, HttpMethod.Post, $"{b}/postings/{a.Posting.PublicId}/applications", content: ApplyForm(a, email, code), address: Address, ct: ct), HttpStatusCode.Accepted);
                break;
            case "POST /api/public/careers/session":
                var signIn = await CodeAsync(fx.CodeA, host, a.Email, "sign_in", "account", a.AccountToken, ct);
                (reply, expected) = (await CareersSupport.SendAsync(app, host, HttpMethod.Post, $"{b}/session", new { email = a.Email, code = signIn, formToken = a.AccountToken }, address: Address, ct: ct), HttpStatusCode.OK);
                break;
            case "DELETE /api/public/careers/session":
                reply = await CareersSupport.SendAsync(app, host, HttpMethod.Delete, $"{b}/session", address: Address, session: a.Session, ct: ct);
                var after = await CareersSupport.SendAsync(app, host, HttpMethod.Get, $"{b}/me", address: Address, session: a.Session, ct: ct);
                return reply.Status == HttpStatusCode.NoContent && after.Status == HttpStatusCode.Unauthorized ? null : $"A's sign-out did not end A's session ({(int)reply.Status}, then {(int)after.Status}).";
            case "GET /api/public/careers/me":
                reply = await CareersSupport.SendAsync(app, host, HttpMethod.Get, $"{b}/me", address: Address, session: a.Session, ct: ct);
                return reply.Status == HttpStatusCode.OK && reply.Body.Contains(a.Application.ToString(), StringComparison.Ordinal) ? null : $"A's candidate does not see their application ({(int)reply.Status}). {Short(reply.Body)}";
            case "POST /api/public/careers/me/applications/{id:guid}/withdraw":
                (reply, expected) = (await CareersSupport.SendAsync(app, host, HttpMethod.Post, $"{b}/me/applications/{a.Application}/withdraw", new { }, address: Address, session: a.Session, ct: ct), HttpStatusCode.OK);
                break;
            case "POST /api/public/careers/me/talent-pool":
                (reply, expected) = (await CareersSupport.SendAsync(app, host, HttpMethod.Post, $"{b}/me/talent-pool", new { action = "give", noticeVersion = CareersSupport.NoticeVersion }, address: Address, session: a.Session, ct: ct), HttpStatusCode.OK);
                break;
            case "GET /api/public/careers/feed":
                reply = await CareersSupport.SendAsync(app, host, HttpMethod.Get, $"{b}/feed", address: Address, ct: ct);
                return reply.Status == HttpStatusCode.OK && reply.Body.Contains(a.Posting.PublicId, StringComparison.Ordinal) ? null : $"A's own posting is not in A's feed ({(int)reply.Status}). {Short(reply.Body)}";
            case "POST /api/public/careers/offers/{token}/read":
                await CareersSupport.SendAsync(app, host, HttpMethod.Post, $"{b}/offers/{a.OfferToken}/code", new { }, address: Address, ct: ct);
                string readCode;
                await using (var c = await fx.OpenAdminAsync(fx.CodeA, ct))
                {
                    readCode = await CareersSupport.SecretAsync(fx.Tenancy, c, fx.CodeA, a.Email, "hrm.candidate.offer_code", "code", ct);
                }

                (reply, expected) = (await CareersSupport.SendAsync(app, host, HttpMethod.Post, $"{b}/offers/{a.OfferToken}/read", new { code = readCode }, address: Address, ct: ct), HttpStatusCode.OK);
                break;
            case "GET /api/public/careers/offers/{token}":
                (reply, expected) = (await CareersSupport.SendAsync(app, host, HttpMethod.Get, $"{b}/offers/{a.OfferToken}", address: Address, ct: ct), HttpStatusCode.OK);
                break;
            case "POST /api/public/careers/offers/{token}/code":
                reply = await CareersSupport.SendAsync(app, host, HttpMethod.Post, $"{b}/offers/{a.OfferToken}/code", new { }, address: Address, ct: ct);
                await using (var c = await fx.OpenAdminAsync(fx.CodeA, ct))
                {
                    var sent = await CareersSupport.ScalarAsync<long>(c, "select count(*) from ntf.outbound_messages where recipient = $1 and event_code = 'hrm.candidate.offer_code'", ct, a.Email);
                    return reply.Status == HttpStatusCode.Accepted && sent >= 1 ? null : $"A's own offer code was not sent ({(int)reply.Status}, {sent} e-mails).";
                }

            case "POST /api/public/careers/offers/{token}/decision":
                await CareersSupport.SendAsync(app, host, HttpMethod.Post, $"{b}/offers/{a.OfferToken}/code", new { }, address: Address, ct: ct);
                string offerCode;
                await using (var c = await fx.OpenAdminAsync(fx.CodeA, ct))
                {
                    offerCode = await CareersSupport.SecretAsync(fx.Tenancy, c, fx.CodeA, a.Email, "hrm.candidate.offer_code", "code", ct);
                }

                (reply, expected) = (await CareersSupport.SendAsync(app, host, HttpMethod.Post, $"{b}/offers/{a.OfferToken}/decision", new { decision = "accept", code = offerCode, consent = "I accept" }, address: Address, ct: ct), HttpStatusCode.OK);
                break;
            case "POST /api/public/careers/me/reference-consent":
                (reply, expected) = (await CareersSupport.SendAsync(app, host, HttpMethod.Post, $"{b}/me/reference-consent", new { action = "give", noticeVersion = CareersSupport.NoticeVersion }, address: Address, session: a.Session, ct: ct), HttpStatusCode.OK);
                break;
            case "GET /api/public/careers/me/data":
                reply = await CareersSupport.SendAsync(app, host, HttpMethod.Get, $"{b}/me/data", address: Address, session: a.Session, ct: ct);
                return reply.Status == HttpStatusCode.OK && reply.Body.Contains("Probe post", StringComparison.Ordinal) ? null : $"A's candidate does not read their own data ({(int)reply.Status}). {Short(reply.Body)}";
            case "POST /api/public/careers/me/erasure":
                await using (var o = await fx.OpenAdminAsync(fx.CodeA, ct)) // an open offer stops an erasure: A's offer is withdrawn first
                {
                    await CareersSupport.ExecAsync(o, "update hrm.offers set status = 'withdrawn', end_reason = 'probe' where application_id = $1 and status = 'sent'", ct, a.Application);
                }

                (reply, expected) = (await CareersSupport.SendAsync(app, host, HttpMethod.Post, $"{b}/me/erasure", new { confirm = "erase" }, address: Address, session: a.Session, ct: ct), HttpStatusCode.OK);
                break;
            default:
                return "no positive control";
        }

        return reply.Status == expected ? null : $"expected {(int)expected} on A's own host, got {(int)reply.Status}. {Short(reply.Body)}";
    }

    /// <summary>A customer's careers page opened, a published posting, and (for A) a candidate who applied and signed in through the customer's own API.</summary>
    private async Task<Material> MaterialAsync(string tenant, string host, CancellationToken ct)
    {
        await using var c = await fx.OpenAdminAsync(tenant, ct);
        await CareersSupport.EnableAsync(c, ct);
        var company = await CareersSupport.ScalarAsync<Guid>(c, "select id from org.companies where not is_deleted order by created_at limit 1", ct);
        var posting = await CareersSupport.PostingAsync(c, company, ct, title: "Probe post " + tenant + " " + Guid.NewGuid().ToString("N")[..8]);
        var issued = DateTimeOffset.UtcNow.AddSeconds(-30);
        var postingToken = await CareersSupport.FormTokenAsync(fx.Tenancy, tenant, posting.PublicId, issued, ct);
        var accountToken = await CareersSupport.FormTokenAsync(fx.Tenancy, tenant, "account", issued, ct);
        var email = "cand-" + Guid.NewGuid().ToString("N")[..10] + "@probe.test";
        var material = new Material(posting, email, string.Empty, Guid.Empty, accountToken, postingToken);
        var code = await CodeAsync(tenant, host, email, "apply", posting.PublicId, postingToken, ct);
        var applied = await CareersSupport.SendAsync(app, host, HttpMethod.Post, $"{CareersSupport.Base}/postings/{posting.PublicId}/applications", content: ApplyForm(material, email, code), address: Address, ct: ct);
        Assert.True(applied.Status == HttpStatusCode.Accepted, $"{tenant}: apply {(int)applied.Status} {applied.Body}");
        var application = await CareersSupport.ScalarAsync<Guid>(c, "select a.id from hrm.applications a where a.posting_id = $1 order by a.created_at desc limit 1", ct, posting.Posting);
        var signIn = await CodeAsync(tenant, host, email, "sign_in", "account", accountToken, ct);
        var session = await CareersSupport.SendAsync(app, host, HttpMethod.Post, $"{CareersSupport.Base}/session", new { email, code = signIn, formToken = accountToken }, address: Address, ct: ct);
        Assert.True(session.Status == HttpStatusCode.OK, $"{tenant}: sign-in {(int)session.Status} {session.Body}");
        var offer = await CareersSupport.SentOfferAsync(fx.Tenancy, c, tenant, application, ct);
        return material with { Session = session.Json.GetProperty("session").GetString()!, Application = application, OfferToken = offer.Token };
    }

    private async Task<string> CodeAsync(string tenant, string host, string email, string purpose, string form, string token, CancellationToken ct)
    {
        var asked = await CareersSupport.SendAsync(app, host, HttpMethod.Post, $"{CareersSupport.Base}/codes", new { email, purpose, @for = form, formToken = token }, address: Address, ct: ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, $"{tenant}: code {(int)asked.Status} {asked.Body}");
        await using var c = await fx.OpenAdminAsync(tenant, ct);
        return await CareersSupport.CodeAsync(fx.Tenancy, c, tenant, email, ct);
    }

    private static MultipartFormDataContent ApplyForm(Material m, string email, string code) => CareersSupport.Form(new
    {
        firstName = "Probe", lastName = "Candidate", email, consentProcess = true, noticeVersion = CareersSupport.NoticeVersion, code, formToken = m.PostingToken,
        answers = new Dictionary<string, object> { [m.Posting.Question.ToString()] = true },
    }, ("resume", "cv.pdf", CareersSupport.Pdf()));

    private static string Short(string body) => body.Length <= 300 ? body : body[..300] + "…";
}
