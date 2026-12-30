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
        pattern.StartsWith("/api/hrm/cases", StringComparison.Ordinal) || pattern == "/api/hrm/case-people" || pattern.StartsWith("/api/hrm/case-types", StringComparison.Ordinal)
        || pattern == "/api/hrm/my/cases" || pattern == "/api/hrm/my/cases/hr-people" || pattern == "/api/hrm/my/case-invitations";

    /// <summary>
    /// For the public anonymous-report probe (S1.72b, <see cref="RelationsPublicProbe"/>): in one customer, a fresh user with a current employment (a public report acts as
    /// the system, which is the probe's token user, and the requester never takes a case in) and a complaint type that takes anonymous reports with that user as its
    /// intake. Returns the type's id.
    /// </summary>
    internal async Task<Guid> AnonymousCaseTypeAsync(string code, string host, string name, CancellationToken ct)
    {
        var token = fx.Tenancy.Token(code);
        var (org, intake, _) = await HireSetupAsync(code, ct);
        var employment = (await PostAsync(host, token, "/api/hrm/employments", HireBody(org, "Intake"), ct)).GetProperty("employment").GetProperty("id").GetGuid();
        await using (var c = await fx.OpenAdminAsync(code, ct))
        {
            await Recruitment.CareersSupport.ExecAsync(c, "update hrm.employments set user_ref = $1, row_version = row_version + 1 where id = $2", ct, intake, employment);
        }

        var made = await PostAsync(host, token, "/api/hrm/case-types", new
        {
            companyId = org.Company, code = "pa" + Guid.NewGuid().ToString("N")[..10], name = new { en = name, ur = name }, kind = "complaint", confidentiality = "restricted",
            stages = new[] { new { code = "intake", name = new { en = "Intake", ur = "وصولی" } } },
            outcomes = new[] { new { code = "done", name = new { en = "Done", ur = "مکمل" } } },
            routing = new { intake = new[] { intake } },
            anonymousAllowed = true,
        }, ct);
        return made.GetProperty("id").GetGuid();
    }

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
                await Recruitment.CareersSupport.ExecAsync(c, "update hrm.case_members set declared_no_conflict_at = added_at where id = $1", ct, id);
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

        // S1.72b: a type with a decision and an appeal stage, the show-cause template at intake and an outcome that proposes a warning; a case of it owned by the token user.
        async Task<Guid> PartBTypeAsync(bool anonymous = false, Guid? intake = null)
        {
            var made = await CallAsync(HttpMethod.Post, "/api/hrm/case-types", new
            {
                companyId = company, code = "pd" + Guid.NewGuid().ToString("N")[..10], name = new { en = "Probe discipline", ur = "جانچ تادیب" }, kind = "complaint", confidentiality = "restricted",
                stages = new object[]
                {
                    new { code = "intake", name = new { en = "Intake", ur = "وصولی" } },
                    new { code = "decision", name = new { en = "Decision", ur = "فیصلہ" }, decision = true },
                    new { code = "appeal", name = new { en = "Appeal", ur = "اپیل" }, appeal = true },
                },
                outcomes = new[] { new { code = "upheld", name = new { en = "Upheld", ur = "برقرار" }, action = "warning" } },
                templates = new Dictionary<string, string[]> { ["intake"] = ["case_show_cause"] },
                routing = new { intake = new[] { intake ?? me } },
                anonymousAllowed = anonymous,
            });
            var id = made.GetProperty("id").GetGuid();
            markers.Add(id.ToString());
            return id;
        }

        async Task<Guid> PartBCaseAsync(bool decided = false)
        {
            var made = await CallAsync(HttpMethod.Post, "/api/hrm/cases", new
            {
                companyId = company, typeId = await PartBTypeAsync(), complainantEmploymentId = a.Unlinked, summary = "Probe discipline case", declareNoConflict = true,
            });
            var id = made.GetProperty("id").GetGuid();
            markers.Add(id.ToString());
            if (decided)
            {
                await CallAsync(HttpMethod.Post, $"/api/hrm/cases/{id}/notes", new { text = "Probe finding" });
                await Recruitment.CareersSupport.ExecAsync(c, "update hrm.cases set status = 'decision_pending' where id = $1", ct, id);
                await Recruitment.CareersSupport.ExecAsync(c, "update hrm.cases set status = 'decided', outcome = 'upheld', decided_at = now(), decided_by = $2 where id = $1", ct, id, colleague);
            }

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
            case "GET /api/hrm/case-people": // G1 (R-3268)
                return ($"/api/hrm/case-people?companyId={company}&search=an", null, markers);
            case "GET /api/hrm/case-types/openable": // S1.72e
                await TypeAsync();
                return ($"/api/hrm/case-types/openable?companyId={company}", null, markers);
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

            case "GET /api/hrm/my/cases/hr-people":
                return ($"/api/hrm/my/cases/hr-people?employmentId={a.Punching}", null, []);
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
            // S1.72b: disciplinary records and their documents, the appeal, proposed actions, legal hold, exports and the team's messages to an anonymous reporter.
            case "POST /api/hrm/cases/{id:guid}/records":
                return ($"/api/hrm/cases/{await PartBCaseAsync()}/records", Json(new { kind = "reply", from = "complainant", text = "Probe reply" }), markers);
            case "POST /api/hrm/cases/{id:guid}/notes/{noteId:guid}/documents":
            {
                var id = await PartBCaseAsync();
                var note = (await CallAsync(HttpMethod.Post, $"/api/hrm/cases/{id}/records", new { kind = "notice", to = "complainant", text = "Probe notice" })).GetProperty("note").GetProperty("id").GetGuid();
                markers.Add(note.ToString());
                return ($"/api/hrm/cases/{id}/notes/{note}/documents", Json(new { template = "case_show_cause", language = "en" }), markers);
            }

            case "POST /api/hrm/cases/{id:guid}/appeal":
                return ($"/api/hrm/cases/{await PartBCaseAsync(decided: true)}/appeal", Json(new { text = "Probe appeal" }), markers);
            case "GET /api/hrm/cases/{id:guid}/actions":
            case "GET /api/hrm/cases/{id:guid}/exports":
                return (endpoint.Pattern.Replace("{id:guid}", (await PartBCaseAsync()).ToString(), StringComparison.Ordinal), null, markers);
            case "POST /api/hrm/cases/{id:guid}/actions/{actionId:guid}/resolve":
            {
                var id = await PartBCaseAsync(decided: true);
                var note = await Recruitment.CareersSupport.ScalarAsync<Guid>(c, "select id from hrm.case_notes where case_id = $1 order by seq desc limit 1", ct, id);
                var action = Guid.CreateVersion7();
                await Recruitment.CareersSupport.ExecAsync(c, """
                    insert into hrm.case_actions (id, company_id, case_id, decision_note_id, outcome, action, employment_id, status, created_at, created_by, updated_at, updated_by)
                    values ($1, $2, $3, $4, 'upheld', 'warning', $5, 'proposed', now(), $6, now(), $6)
                    """, ct, action, company, id, note, a.Unlinked, colleague);
                markers.Add(action.ToString());
                return ($"/api/hrm/cases/{id}/actions/{action}/resolve", Json(new { status = "dismissed", note = "Probe" }), markers);
            }

            case "POST /api/hrm/cases/{id:guid}/legal-hold":
                return ($"/api/hrm/cases/{await PartBCaseAsync()}/legal-hold", Json(new { hold = true, reason = "Probe" }), markers);
            case "POST /api/hrm/cases/{id:guid}/exports":
                return ($"/api/hrm/cases/{await PartBCaseAsync()}/exports", Json(new { reason = "Probe" }), markers);
            case "POST /api/hrm/cases/{id:guid}/exports/{exportId:guid}/decide":
            {
                var id = await PartBCaseAsync();
                var export = Guid.CreateVersion7();
                await Recruitment.CareersSupport.ExecAsync(c, """
                    insert into hrm.case_exports (id, company_id, case_id, requested_by, requested_at, reason, status, created_at, created_by, updated_at, updated_by)
                    values ($1, $2, $3, $4, now(), 'Probe', 'awaiting_approval', now(), $4, now(), $4)
                    """, ct, export, company, id, colleague);
                markers.Add(export.ToString());
                return ($"/api/hrm/cases/{id}/exports/{export}/decide", Json(new { approve = false, note = "Probe" }), markers);
            }

            case "POST /api/hrm/cases/{id:guid}/reporter-messages":
            {
                // An anonymous report sent through A's own public page, taken in by the colleague (a public report acts as the system, the probe's token user, and the
                // requester never takes a case in); the token user is put on the team as a declared investigator directly.
                var type = await PartBTypeAsync(anonymous: true, intake: colleague);
                await Relations.RelationsSupport.EnableAsync(c, ct);
                var token = await Relations.RelationsSupport.FormTokenAsync(fx.Tenancy, fx.CodeA, DateTimeOffset.UtcNow.AddSeconds(-30), ct);
                var sent = await Recruitment.CareersSupport.SendAsync(app, fx.HostA, HttpMethod.Post, Relations.RelationsSupport.Base + "/reports",
                    new { typeId = type, summary = "Probe anonymous report", formToken = token }, address: "203.0.113.90", ct: ct);
                Assert.True(sent.Status == System.Net.HttpStatusCode.Accepted, sent.Body);
                var id = await Recruitment.CareersSupport.ScalarAsync<Guid>(c, "select id from hrm.cases where type_id = $1", ct, type);
                await Recruitment.CareersSupport.ExecAsync(c, """
                    insert into hrm.case_members (id, company_id, case_id, user_id, employment_id, role, added_by, added_at, declared_no_conflict_at, created_at, created_by, updated_at, updated_by)
                    values ($1, $2, $3, $4, $5, 'investigator', $6, now(), now(), now(), $6, now(), $6)
                    """, ct, Guid.CreateVersion7(), company, id, me, a.Punching, colleague);
                markers.Add(id.ToString());
                return ($"/api/hrm/cases/{id}/reporter-messages", Json(new { text = "Probe question" }), markers);
            }

            default:
                throw new InvalidOperationException($"No probe target for case endpoint {key}; extend HrmProbe.Cases.");
        }
    }
}
