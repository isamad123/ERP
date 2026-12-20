#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Text.Json;

namespace Erp.IntegrationTests.Tenancy.Isolation;

/// <summary>
/// The isolation material of the routes of slices S1.73c and S1.73d (calibration, talent grid, feedback, one-on-ones, improvement plans, headcount plans, succession, training budget report): A's
/// own people, signed-off participant, plans and successors made through A's API or, where a rule keeps the token user away from their own rows, by SQL; the other customer's calls name A's ids
/// and must never reach them. Every route of the parts is matched here so the suite never meets an unprobed endpoint.
/// </summary>
public sealed partial class HrmProbe
{
    private static bool TalentRoute(string p) =>
        (p.StartsWith("/api/hrm/performance/cycles/", StringComparison.Ordinal) && (p.Contains("/calibration", StringComparison.Ordinal) || p.Contains("/talent-grid", StringComparison.Ordinal)))
        || p == "/api/hrm/feedback" || p == "/api/hrm/my/feedback" || (p.StartsWith("/api/hrm/employments/", StringComparison.Ordinal) && p.EndsWith("/feedback", StringComparison.Ordinal))
        || p.StartsWith("/api/hrm/check-ins", StringComparison.Ordinal) || p == "/api/hrm/my/check-ins"
        || p.StartsWith("/api/hrm/improvement-plans", StringComparison.Ordinal) || p == "/api/hrm/my/improvement-plans"
        || p.StartsWith("/api/hrm/planning/", StringComparison.Ordinal) || p == "/api/hrm/learning/reports/budget-actual";

    private async Task<(string Path, string? Body, List<string> Markers)> TalentSetupAsync(Material a, ApiEndpoint endpoint, string tokenA, CancellationToken ct)
    {
        var markers = new List<string>();
        var pattern = endpoint.Pattern;
        var org = a.Org;
        await using var c = await fx.OpenAdminAsync(fx.CodeA, ct);
        var sys = Guid.CreateVersion7(); // somebody else than the token user
        var itemOf = Guid.Empty;

        async Task<JsonElement> CallAsync(HttpMethod method, string path, object body)
        {
            var reply = await SendAsync(fx.HostA, tokenA, method, path, Json(body), hints: false, ct);
            Assert.True((int)reply.Status is >= 200 and < 300, path + ": " + reply.Body);
            return JsonDocument.Parse(reply.Body).RootElement.Clone();
        }

        // A colleague of the token user's own employment who reports to it (so the token user may plan a one-on-one with them and draft a plan about them).
        var hired = await CallAsync(HttpMethod.Post, "/api/hrm/employments", new
        {
            person = new { firstName = "Talent" + Guid.NewGuid().ToString("N")[..8], gender = "unspecified" }, companyId = org.Company, employeeType = "permanent", joiningDate = "2024-01-01",
            assignment = new { orgUnitId = org.OrgUnit, branchId = org.Branch, title = "Probe officer", managerEmploymentId = a.Punching },
        });
        var report = hired.GetProperty("employment").GetProperty("id").GetGuid();
        markers.Add(report.ToString());
        string Iso(int days) => DateTime.UtcNow.AddDays(days).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

        // The signed-off participant of A's review cycle for the report (a participant of the token user's own would be refused: nobody calibrates themself).
        async Task<Guid> SignedParticipantAsync()
        {
            var cycle = a.RvCycle;
            var id = Guid.CreateVersion7();
            await Recruitment.CareersSupport.ExecAsync(c, """
                insert into hrm.review_participants (id, company_id, cycle_id, employment_id, status, final_rating, final_score, signed_off_at, source, created_at, created_by, updated_at, updated_by, row_version)
                values ($1, $2, $3, $4, 'signed_off', '4', 4.25, now(), 'manual', now(), $5, now(), $5, 1)
                """, ct, id, org.Company, cycle, report, sys);
            markers.Add(id.ToString());
            return id;
        }

        async Task<Guid> PlanAsync(string state)
        {
            var made = await CallAsync(HttpMethod.Post, "/api/hrm/improvement-plans", new { employmentId = report, reason = "Probe plan", startDate = Iso(-1), endDate = Iso(60) });
            var plan = made.GetProperty("planId").GetGuid();
            markers.Add(plan.ToString());
            if (state != "draft")
            {
                var item = (await CallAsync(HttpMethod.Post, $"/api/hrm/improvement-plans/{plan}/items", new { kind = "objective", title = "Probe objective", dueDate = Iso(30) })).GetProperty("itemId").GetGuid();
                markers.Add(item.ToString());
                if (state is "active" or "met")
                {
                    await CallAsync(HttpMethod.Post, $"/api/hrm/improvement-plans/{plan}/activate", new { });
                }

                if (state == "met")
                {
                    await CallAsync(HttpMethod.Post, $"/api/hrm/improvement-plans/items/{item}/result", new { status = "met" });
                }

                itemOf = item;
            }

            return plan;
        }

        async Task<Guid> HeadcountPlanAsync(bool bySomeoneElse)
        {
            await Recruitment.CareersSupport.ExecAsync(c, "update org.org_units set is_active = true where id = $1", ct, org.OrgUnit);
            if (!bySomeoneElse)
            {
                var made = await CallAsync(HttpMethod.Post, "/api/hrm/planning/headcount-plans", new { orgUnitId = org.OrgUnit, name = "Probe plan", scenario = "base", periodStart = Iso(0), periodEnd = Iso(364) });
                return made.GetProperty("planId").GetGuid();
            }

            var id = Guid.CreateVersion7();
            await Recruitment.CareersSupport.ExecAsync(c, """
                insert into hrm.headcount_plans (id, company_id, org_unit_id, name, scenario, period_start, period_end, status, created_at, created_by, updated_at, updated_by, row_version)
                values ($1, $2, $3, 'Other plan', 'other', current_date, current_date + 364, 'draft', now(), $4, now(), $4, 1)
                """, ct, id, org.Company, org.OrgUnit, sys);
            return id;
        }

        async Task<(Guid Role, string Readiness)> RoleAsync()
        {
            var position = (await CallAsync(HttpMethod.Post, "/api/hrm/positions", new { companyId = org.Company, positionCode = "TP-" + Guid.NewGuid().ToString("N")[..8], title = "Probe position", orgUnitId = org.OrgUnit, budgetedFte = 1, validFrom = "2024-01-01" })).GetProperty("id").GetGuid();
            var role = (await CallAsync(HttpMethod.Post, "/api/hrm/critical-roles", new { companyId = org.Company, code = "cr-" + Guid.NewGuid().ToString("N")[..8], nameI18n = new { en = "Probe role" }, positionId = position, isActive = true })).GetProperty("id").GetGuid();
            var list = await Recruitment.CareersSupport.ScalarAsync<Guid>(c, "select id from cfg.option_lists where code = 'hrm.succession_readiness'", ct);
            var code = "probe_ready_" + Guid.NewGuid().ToString("N")[..6];
            await Recruitment.CareersSupport.ExecAsync(c, """
                insert into cfg.option_list_items (id, list_id, code, label_i18n, seq, is_active, attributes, created_at, created_by, updated_at, updated_by, row_version)
                values ($1, $2, $3, '{"en": "Probe"}'::jsonb, 10, true, '{}'::jsonb, now(), $4, now(), $4, 1)
                """, ct, Guid.CreateVersion7(), list, code, sys);
            markers.Add(role.ToString());
            return (role, code);
        }

        var rules = new { rules = new { performanceBands = new[] { new { code = "high", minScore = 4 }, new { code = "low", minScore = 0 } }, potentialBands = new[] { "low", "high" } } };
        var cal = $"/api/hrm/performance/cycles/{a.RvCycle}";
        switch (endpoint.Method + " " + pattern)
        {
            case "GET /api/hrm/performance/cycles/{id:guid}/calibration":
                await SignedParticipantAsync();
                return (cal + "/calibration", null, markers);
            case "PUT /api/hrm/performance/cycles/{id:guid}/calibration/guideline":
                return (cal + "/calibration/guideline", Json(new { guideline = new { enforce = false, ratings = new[] { new { rating = "5", maxPercent = 50 } } } }), markers);
            case "POST /api/hrm/performance/cycles/{id:guid}/calibration/adjustments":
                var participant = await SignedParticipantAsync();
                return (cal + "/calibration/adjustments", Json(new { participantId = participant, newRating = "5", reason = "Probe calibration" }), markers);
            case "PUT /api/hrm/performance/cycles/{id:guid}/talent-grid/rules":
                return (cal + "/talent-grid/rules", Json(rules), markers);
            case "GET /api/hrm/performance/cycles/{id:guid}/talent-grid":
                await SignedParticipantAsync();
                await CallAsync(HttpMethod.Put, cal + "/talent-grid/rules", rules);
                return (cal + "/talent-grid", null, markers);
            case "PUT /api/hrm/performance/cycles/{id:guid}/talent-grid/{employmentId:guid}":
                await SignedParticipantAsync();
                await CallAsync(HttpMethod.Put, cal + "/talent-grid/rules", rules);
                return ($"{cal}/talent-grid/{report}", Json(new { potentialBand = "high" }), markers);
            case "POST /api/hrm/feedback":
                return (pattern, Json(new { toEmploymentId = report, kind = "feedback", body = "Probe feedback", visibility = "private" }), markers);
            case "GET /api/hrm/my/feedback":
                return (pattern, null, markers);
            case "GET /api/hrm/employments/{id:guid}/feedback":
                return ($"/api/hrm/employments/{report}/feedback", null, markers);
            case "POST /api/hrm/check-ins":
                return ("/api/hrm/check-ins", Json(new { employeeEmploymentId = report, meetingDate = Iso(3), agenda = new[] { "Probe agenda" } }), markers);
            case "POST /api/hrm/check-ins/{id:guid}/change":
                var checkIn = (await CallAsync(HttpMethod.Post, "/api/hrm/check-ins", new { employeeEmploymentId = report, meetingDate = Iso(3), agenda = new[] { "Probe agenda" } })).GetProperty("checkInId").GetGuid();
                markers.Add(checkIn.ToString());
                return ($"/api/hrm/check-ins/{checkIn}/change", Json(new { addAgenda = new[] { "More" } }), markers);
            case "GET /api/hrm/my/check-ins":
                return ("/api/hrm/my/check-ins", null, markers);
            case "POST /api/hrm/improvement-plans":
                return ("/api/hrm/improvement-plans", Json(new { employmentId = report, reason = "Probe plan", startDate = Iso(-1), endDate = Iso(60) }), markers);
            case "GET /api/hrm/improvement-plans":
            case "GET /api/hrm/my/improvement-plans":
                return (pattern, null, markers);
            case "POST /api/hrm/improvement-plans/{id:guid}/items":
                return ($"/api/hrm/improvement-plans/{await PlanAsync("draft")}/items", Json(new { kind = "objective", title = "Probe", dueDate = Iso(10) }), markers);
            case "POST /api/hrm/improvement-plans/{id:guid}/activate":
                return ($"/api/hrm/improvement-plans/{await PlanAsync("objective")}/activate", Json(new { }), markers);
            case "POST /api/hrm/improvement-plans/items/{id:guid}/result":
                await PlanAsync("active");
                return ($"/api/hrm/improvement-plans/items/{itemOf}/result", Json(new { status = "met", note = "Probe" }), markers);
            case "POST /api/hrm/improvement-plans/{id:guid}/close":
                return ($"/api/hrm/improvement-plans/{await PlanAsync("met")}/close", Json(new { outcome = "successful" }), markers);
            case "POST /api/hrm/improvement-plans/{id:guid}/cancel":
                return ($"/api/hrm/improvement-plans/{await PlanAsync("draft")}/cancel", Json(new { }), markers);
            case "GET /api/hrm/planning/headcount-plans":
                return ("/api/hrm/planning/headcount-plans", null, markers);
            case "POST /api/hrm/planning/headcount-plans":
                await Recruitment.CareersSupport.ExecAsync(c, "update org.org_units set is_active = true where id = $1", ct, org.OrgUnit);
                return ("/api/hrm/planning/headcount-plans", Json(new { orgUnitId = org.OrgUnit, name = "Probe", scenario = "probe", periodStart = Iso(0), periodEnd = Iso(30) }), markers);
            case "GET /api/hrm/planning/headcount-plans/{id:guid}":
                return ($"/api/hrm/planning/headcount-plans/{await MarkedAsync(await HeadcountPlanAsync(false))}", null, markers);
            case "PUT /api/hrm/planning/headcount-plans/{id:guid}/lines":
                return ($"/api/hrm/planning/headcount-plans/{await MarkedAsync(await HeadcountPlanAsync(false))}/lines", "[]", markers);
            case "POST /api/hrm/planning/headcount-plans/{id:guid}/approve":
                return ($"/api/hrm/planning/headcount-plans/{await MarkedAsync(await HeadcountPlanAsync(true))}/approve", Json(new { }), markers);
            case "POST /api/hrm/planning/headcount-plans/{id:guid}/cancel":
                return ($"/api/hrm/planning/headcount-plans/{await MarkedAsync(await HeadcountPlanAsync(false))}/cancel", Json(new { }), markers);
            case "GET /api/hrm/planning/succession":
                return ("/api/hrm/planning/succession", null, markers);
            case "POST /api/hrm/planning/succession/successors":
                var (role, readiness) = await RoleAsync();
                return ("/api/hrm/planning/succession/successors", Json(new { criticalRoleId = role, employmentId = report, readiness, note = "Probe", reviewedOn = Iso(0) }), markers);
            case "POST /api/hrm/planning/succession/successors/{id:guid}/withdraw":
                var made = await RoleAsync();
                var successor = (await CallAsync(HttpMethod.Post, "/api/hrm/planning/succession/successors", new { criticalRoleId = made.Role, employmentId = report, readiness = made.Readiness, reviewedOn = Iso(0) })).GetProperty("successorId").GetGuid();
                markers.Add(successor.ToString());
                return ($"/api/hrm/planning/succession/successors/{successor}/withdraw", Json(new { }), markers);
            case "GET /api/hrm/learning/reports/budget-actual":
                return ("/api/hrm/learning/reports/budget-actual", null, markers);
            default:
                throw new InvalidOperationException($"No isolation material for {endpoint.Method} {pattern}; extend HrmProbe.TalentSetupAsync.");
        }

        Task<Guid> MarkedAsync(Guid id)
        {
            markers.Add(id.ToString());
            return Task.FromResult(id);
        }
    }
}
