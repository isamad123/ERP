using System.Text.Json;

namespace Erp.IntegrationTests.Tenancy.Isolation;

/// <summary>
/// The isolation material of the employee-relations routes (slice S1.72a Build item 7): A's case type and a case of A opened through A's API by the token user, who owns it
/// and declared no conflict (so membership, not the allow-all access double, lets the positive control in); the material's linked user is the second member (an
/// intake person, a decider), the material's unlinked employment the complainant. Statuses an action needs that only the workflow reaches are set by SQL in the order
/// the database rules allow. The other customer's calls name A's ids and get "not found" (a case's existence is never revealed).
/// </summary>
public sealed partial class HrmProbe
{
    private static bool CaseRoute(string pattern) =>
        pattern.StartsWith("/api/hrm/cases", StringComparison.Ordinal) || pattern.StartsWith("/api/hrm/case-types", StringComparison.Ordinal)
        || pattern == "/api/hrm/my/cases" || pattern == "/api/hrm/my/case-invitations";

    private async Task<(string Path, string? Body, List<string> Markers)> CaseSetupAsync(Material a, ApiEndpoint endpoint, string tokenA, CancellationToken ct)
    {
        var markers = new List<string>();
        await using var c = await fx.OpenAdminAsync(fx.CodeA, ct);
        var company = await Recruitment.CareersSupport.ScalarAsync<Guid>(c, "select company_id from hrm.employments where id = $1", ct, a.Punching);
        var me = await Recruitment.CareersSupport.ScalarAsync<Guid>(c, "select user_ref from hrm.employments where id = $1", ct, a.Punching);
        var colleague = await Recruitment.CareersSupport.ScalarAsync<Guid>(c, "select user_ref from hrm.employments where id = $1", ct, a.Employment);

        async Task<JsonElement> CallAsync(HttpMethod method, string path, object body)
        {
            var reply = await SendAsync(fx.HostA, tokenA, method, path, Json(body), hints: false, ct);
            Assert.True((int)reply.Status is >= 200 and < 300, path + ": " + reply.Body);
            return JsonDocument.Parse(reply.Body).RootElement.Clone();
        }

        async Task<Guid> TypeAsync(bool mayRaise = false, Guid[]? intake = null)
        {
            var made = await CallAsync(HttpMethod.Post, "/api/hrm/case-types", new
            {
                companyId = company, code = "pc" + Guid.NewGuid().ToString("N")[..10], name = new { en = "Probe case type", ur = "جانچ" }, kind = "grievance", confidentiality = "restricted",
                stages = new[] { new { code = "intake", name = new { en = "Intake", ur = "وصولی" } }, new { code = "review", name = new { en = "Review", ur = "جائزہ" } } },
                outcomes = new[] { new { code = "upheld", name = new { en = "Upheld", ur = "برقرار" } } },
                routing = new { intake = intake ?? [] },
                employeeMayRaise = mayRaise,
            });
            var id = made.GetProperty("id").GetGuid();
            markers.Add(id.ToString());
            return id;
        }

        async Task<Guid> CaseAsync()
        {
            var made = await CallAsync(HttpMethod.Post, "/api/hrm/cases", new
            {
                companyId = company, typeId = await TypeAsync(), complainantEmploymentId = a.Unlinked, summary = "Probe case", declareNoConflict = true,
            });
            var id = made.GetProperty("id").GetGuid();
            markers.Add(id.ToString());
            return id;
        }

        async Task<Guid> MemberAsync(Guid caseId, Guid user, string role, bool declared = true)
        {
            var made = await CallAsync(HttpMethod.Post, $"/api/hrm/cases/{caseId}/members", new { userId = user, role });
            var id = made.GetProperty("id").GetGuid();
            if (declared)
            {
                await Recruitment.CareersSupport.ExecAsync(c, "update hrm.case_members set declared_no_conflict_at = now() where id = $1", ct, id);
            }

            markers.Add(id.ToString());
            return id;
        }

        async Task<Guid> DecidedAsync()
        {
            var id = await CaseAsync();
            await Recruitment.CareersSupport.ExecAsync(c, "update hrm.cases set status = 'decision_pending' where id = $1", ct, id);
            await Recruitment.CareersSupport.ExecAsync(c, "update hrm.cases set status = 'decided', outcome = 'upheld', decided_at = now(), decided_by = $2 where id = $1", ct, id, colleague);
            return id;
        }

        var key = endpoint.Method + " " + endpoint.Pattern;
        switch (key)
        {
            case "GET /api/hrm/case-types":
                await TypeAsync();
                return ($"/api/hrm/case-types?companyId={company}", null, markers);
            case "POST /api/hrm/case-types":
                return ("/api/hrm/case-types", Json(new
                {
                    companyId = company, code = "pn" + Guid.NewGuid().ToString("N")[..10], name = new { en = "Probe", ur = "جانچ" }, kind = "complaint", confidentiality = "restricted",
                    stages = new[] { new { code = "intake", name = new { en = "Intake", ur = "وصولی" } } }, outcomes = new[] { new { code = "done", name = new { en = "Done", ur = "مکمل" } } }, routing = new { },
                }), markers);
            case "GET /api/hrm/case-types/raisable":
                await TypeAsync(mayRaise: true, intake: [colleague]);
                return ("/api/hrm/case-types/raisable", null, markers);
            case "GET /api/hrm/case-types/{id:guid}":
            case "POST /api/hrm/case-types/{id:guid}/retire":
                return (endpoint.Pattern.Replace("{id:guid}", (await TypeAsync()).ToString(), StringComparison.Ordinal), endpoint.Method == "POST" ? Json(new { }) : null, markers);
            case "POST /api/hrm/case-types/{id:guid}/versions":
                return ($"/api/hrm/case-types/{await TypeAsync()}/versions", Json(new
                {
                    name = new { en = "Probe v2", ur = "جانچ 2" }, kind = "grievance", confidentiality = "restricted",
                    stages = new[] { new { code = "intake", name = new { en = "Intake", ur = "وصولی" } } }, outcomes = new[] { new { code = "done", name = new { en = "Done", ur = "مکمل" } } }, routing = new { },
                }), markers);
            case "POST /api/hrm/cases":
                return ("/api/hrm/cases", Json(new { companyId = company, typeId = await TypeAsync(), complainantEmploymentId = a.Unlinked, summary = "Probe case" }), markers);
            case "POST /api/hrm/my/cases":
                return ("/api/hrm/my/cases", Json(new { typeId = await TypeAsync(mayRaise: true, intake: [colleague]), employmentId = a.Punching, summary = "Probe grievance" }), markers);
            case "GET /api/hrm/my/cases":
            {
                var raised = await CallAsync(HttpMethod.Post, "/api/hrm/my/cases", new { typeId = await TypeAsync(mayRaise: true, intake: [colleague]), employmentId = a.Punching, summary = "Probe grievance" });
                markers.Add(raised.GetProperty("id").GetGuid().ToString());
                return ("/api/hrm/my/cases", null, markers);
            }

            case "GET /api/hrm/my/case-invitations":
            {
                var id = await CaseAsync();
                await MemberAsync(id, me, "investigator", declared: false);
                return ("/api/hrm/my/case-invitations", null, markers);
            }

            case "POST /api/hrm/cases/{id:guid}/declaration":
            {
                var id = await CaseAsync();
                await MemberAsync(id, me, "investigator", declared: false);
                return ($"/api/hrm/cases/{id}/declaration", Json(new { noConflict = true }), markers);
            }

            case "GET /api/hrm/cases":
                await CaseAsync();
                return ($"/api/hrm/cases?companyId={company}", null, markers);
            case "GET /api/hrm/cases/{id:guid}":
            case "GET /api/hrm/cases/{id:guid}/notes":
            case "GET /api/hrm/cases/{id:guid}/members":
            case "GET /api/hrm/cases/{id:guid}/stage-log":
            case "GET /api/hrm/cases/{id:guid}/verify":
                return (endpoint.Pattern.Replace("{id:guid}", (await CaseAsync()).ToString(), StringComparison.Ordinal), null, markers);
            case "POST /api/hrm/cases/{id:guid}/notes":
                return ($"/api/hrm/cases/{await CaseAsync()}/notes", Json(new { text = "Probe note" }), markers);
            case "POST /api/hrm/cases/{id:guid}/members":
                return ($"/api/hrm/cases/{await CaseAsync()}/members", Json(new { userId = colleague, role = "investigator" }), markers);
            case "POST /api/hrm/cases/{id:guid}/members/{memberId:guid}/remove":
            {
                var id = await CaseAsync();
                var member = await MemberAsync(id, colleague, "investigator");
                return ($"/api/hrm/cases/{id}/members/{member}/remove", Json(new { reason = "Probe" }), markers);
            }

            case "POST /api/hrm/cases/{id:guid}/stage":
                return ($"/api/hrm/cases/{await CaseAsync()}/stage", Json(new { }), markers);
            case "POST /api/hrm/cases/{id:guid}/decision":
            {
                var id = await CaseAsync();
                await MemberAsync(id, colleague, "decider");
                return ($"/api/hrm/cases/{id}/decision", Json(new { outcome = "upheld", reasons = "Probe", deciderUserId = colleague }), markers);
            }

            case "POST /api/hrm/cases/{id:guid}/withdraw":
                return ($"/api/hrm/cases/{await CaseAsync()}/withdraw", Json(new { reason = "Probe" }), markers);
            case "POST /api/hrm/cases/{id:guid}/close":
                return ($"/api/hrm/cases/{await DecidedAsync()}/close", Json(new { reason = "Probe" }), markers);
            default:
                throw new InvalidOperationException($"No probe target for case endpoint {key}; extend HrmProbe.Cases.");
        }
    }
}
