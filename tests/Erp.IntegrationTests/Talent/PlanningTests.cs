#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Globalization;
using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Performance;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Talent;

/// <summary>
/// Headcount plans, succession and the training budget report of slice S1.73d through the real API pipeline, the real access engine and a real PostgreSQL (FR-HRM-WFP-01, WFP-02, FR-HRM-LND-09, FR-XM-32).
/// Amounts, bands and readiness codes are test entries; none is built into the product (AS-4).
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class PlanningTests(TenancyFixture fx) : IAsyncLifetime
{
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _h = await AccessHarness.ForAsync(fx);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private async Task<Guid> PositionAsync(ReviewRig rig, string code)
    {
        var made = await _h.PostAsync(rig.Hr, "/api/hrm/positions", new { companyId = rig.Company, positionCode = code, title = "Title " + code, orgUnitId = rig.PlaceB.OrgUnit, budgetedFte = 3m, validFrom = Iso(rig.Today.AddDays(-365)) }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return made.Json.GetProperty("id").GetGuid();
    }

    [Fact]
    public async Task FR_HRM_WFP_01_a_headcount_plan_is_a_draft_with_scenarios_and_a_second_person_approves_it_and_supersedes_the_earlier_one()
    {
        var rig = await ReviewRig.CreateAsync(_h, 2, 0); // two people sit in the unit of the plan
        await _h.ExecAsync("update org.org_units set is_active = true where id = $1", Ct, rig.PlaceB.OrgUnit); // the test helper's units are made inactive
        var position = await PositionAsync(rig, "WFP-" + Guid.NewGuid().ToString("N")[..6]);
        var today = rig.Today;
        object Draft(string scenario, string? budget = "1000000.0000") => new { orgUnitId = rig.PlaceB.OrgUnit, name = "Plan " + scenario, scenario, periodStart = Iso(today), periodEnd = Iso(today.AddDays(364)), growthPercent = 5, budgetAmount = budget, currencyCode = budget is null ? null : "PKR", assumptions = "Two new hires" };

        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(rig.Peers[0].User, "/api/hrm/planning/headcount-plans", Draft("base"), Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(rig.Hr, "/api/hrm/planning/headcount-plans", new { orgUnitId = rig.PlaceB.OrgUnit, name = "x", scenario = "x", periodStart = Iso(today), periodEnd = Iso(today.AddDays(-1)) }, Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(rig.Hr, "/api/hrm/planning/headcount-plans", new { orgUnitId = rig.PlaceB.OrgUnit, name = "x", scenario = "x", periodStart = Iso(today), periodEnd = Iso(today.AddDays(10)), budgetAmount = "10.5" }, Ct)).Status); // a budget needs its currency
        var made = await _h.PostAsync(rig.Hr, "/api/hrm/planning/headcount-plans", Draft("base"), Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var plan = made.Json.GetProperty("planId").GetGuid();
        // Gap part G16 (B14, R-3852): a line links a vacancy request of the plan's company only; an unknown one or another company's is refused.
        var requisition = (Guid)(await _h.RowAsync("hrm.requisitions", rig.Company, null, Ct))["id"]!;
        var foreign = (Guid)(await _h.RowAsync("hrm.requisitions", await _h.CompanyAsync(Ct), null, Ct))["id"]!;
        foreach (var other in new[] { Guid.NewGuid(), foreign })
        {
            var refused = await _h.PutAsync(rig.Hr, $"/api/hrm/planning/headcount-plans/{plan}/lines", new[] { new { positionId = (Guid?)position, gradeId = (Guid?)null, plannedHeadcount = 4, lineBudget = (string?)null, requisitionId = (Guid?)other, note = (string?)null } }, Ct);
            Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
        }

        var lines = await _h.PutAsync(rig.Hr, $"/api/hrm/planning/headcount-plans/{plan}/lines", new[] { new { positionId = (Guid?)position, gradeId = (Guid?)null, plannedHeadcount = 4, lineBudget = "400.0000", requisitionId = (Guid?)requisition, note = "Two on top" } }, Ct);
        Assert.True(lines.Status == HttpStatusCode.OK, lines.Body);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PutAsync(rig.Hr, $"/api/hrm/planning/headcount-plans/{plan}/lines", new[] { new { positionId = (Guid?)null, gradeId = (Guid?)null, plannedHeadcount = 1, lineBudget = (string?)null, requisitionId = (Guid?)null, note = (string?)null } }, Ct)).Status); // a line names a position or a grade

        // X2 (R-3488): a post is planned once, whatever request the second line names.
        object Line(Guid? request) => new { positionId = (Guid?)position, gradeId = (Guid?)null, plannedHeadcount = 1, requisitionId = request };
        var twice = await _h.PutAsync(rig.Hr, $"/api/hrm/planning/headcount-plans/{plan}/lines", new[] { Line(requisition), Line(null) }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, twice.Status);
        Assert.Contains("errors.hrm.talent.post_twice", twice.Body, StringComparison.Ordinal);

        var detail = await _h.GetAsync(rig.Hr, $"/api/hrm/planning/headcount-plans/{plan}", Ct);
        Assert.True(detail.Status == HttpStatusCode.OK, detail.Body);
        var comparison = detail.Json.GetProperty("comparison");
        Assert.Equal((2, 4, 2), (comparison.GetProperty("currentHeadcount").GetInt32(), comparison.GetProperty("plannedHeadcount").GetInt32(), comparison.GetProperty("difference").GetInt32()));
        Assert.Equal("1000000.0000", detail.Json.GetProperty("budgetAmount").GetString());
        Assert.Equal(requisition, detail.Json.GetProperty("lines")[0].GetProperty("requisitionId").GetGuid());

        // The drafter never approves; a second HR administrator does, and then the plan no longer changes.
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(rig.Hr, $"/api/hrm/planning/headcount-plans/{plan}/approve", new { }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(rig.Peers[0].User, $"/api/hrm/planning/headcount-plans/{plan}/approve", new { }, Ct)).Status);
        var approved = await _h.PostAsync(rig.Approver, $"/api/hrm/planning/headcount-plans/{plan}/approve", new { }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PutAsync(rig.Hr, $"/api/hrm/planning/headcount-plans/{plan}/lines", Array.Empty<object>(), Ct)).Status);
        Assert.Equal(1, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.headcount_plan.approved' and aggregate_id = $1", Ct, plan));

        // A second scenario for the same unit and period, approved, supersedes the first: one approved plan at a time.
        var second = (await _h.PostAsync(rig.Hr, "/api/hrm/planning/headcount-plans", Draft("growth", null), Ct)).Json.GetProperty("planId").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.Approver, $"/api/hrm/planning/headcount-plans/{second}/approve", new { }, Ct)).Status);
        Assert.Equal("superseded", await _h.ScalarAsync<string>("select status from hrm.headcount_plans where id = $1", Ct, plan));
        Assert.Equal(1, await _h.ScalarAsync<long>("select count(*) from hrm.headcount_plans where org_unit_id = $1 and status = 'approved'", Ct, rig.PlaceB.OrgUnit));
        var listed = await _h.GetAsync(rig.Hr, $"/api/hrm/planning/headcount-plans?orgUnitId={rig.PlaceB.OrgUnit}", Ct);
        Assert.Equal(2, listed.Json.GetProperty("items").GetArrayLength());
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(rig.Peers[0].User, "/api/hrm/planning/headcount-plans", Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.Hr, $"/api/hrm/planning/headcount-plans/{second}/cancel", new { }, Ct)).Status);
    }

    [Fact]
    public async Task FR_HRM_WFP_02_succession_names_successors_with_the_customers_readiness_and_shows_vacancy_risk_with_its_reasons()
    {
        var rig = await ReviewRig.CreateAsync(_h, 1, 0);
        var position = await PositionAsync(rig, "CRIT-" + Guid.NewGuid().ToString("N")[..6]);
        var role = await _h.PostAsync(rig.Hr, "/api/hrm/critical-roles", new { companyId = rig.Company, code = "crit-" + Guid.NewGuid().ToString("N")[..6], nameI18n = new { en = "Head of unit" }, positionId = position, rationale = "Only one person knows the clients", isActive = true }, Ct);
        Assert.True(role.Status == HttpStatusCode.Created, role.Body);
        var roleId = role.Json.GetProperty("id").GetGuid();

        // No readiness list is shipped: a successor cannot be named until the customer has its own ratings.
        var named = new { criticalRoleId = roleId, employmentId = rig.Peers[0].Employment, readiness = "ready_now", note = "Strong", reviewedOn = Iso(rig.Today) };
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(rig.Hr, "/api/hrm/planning/succession/successors", named, Ct)).Status);
        var list = await _h.ScalarAsync<Guid>("select id from cfg.option_lists where code = 'hrm.succession_readiness'", Ct);
        Assert.Equal(0, await _h.ScalarAsync<long>("select count(*) from cfg.option_list_items where list_id = $1", Ct, list));
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(rig.Admin, $"/api/cfg/option-lists/{list}/items", new { code = "ready_now", label = new { en = "Ready now" } }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(rig.Admin, $"/api/cfg/option-lists/{list}/items", new { code = "two_years", label = new { en = "Ready in two years" } }, Ct)).Status);

        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(rig.Admin, "/api/cfg/settings/hrm.wfp.ready_readiness", new { layer = "company", scopeId = rig.Company, value = new[] { "ready_now" }, reason = "test" }, Ct)).Status);

        // R-3263 (gap B54): HR gets the ratings with their labels from the page's own answer; it may not read the option lists.
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(rig.Hr, "/api/cfg/option-lists", Ct)).Status);
        var ratings = (await _h.GetAsync(rig.Hr, "/api/hrm/planning/succession", Ct)).Json.GetProperty("readiness").EnumerateArray().ToList();
        Assert.Equal(["ready_now", "two_years"], ratings.Select(x => x.GetProperty("code").GetString()).Order(StringComparer.Ordinal));
        Assert.Contains(ratings, x => x.GetProperty("label").GetProperty("en").GetString() == "Ready in two years" && x.GetProperty("isActive").GetBoolean());

        // With nobody named the role is at risk for that reason; the position has no holder either.
        var before = (await _h.GetAsync(rig.Hr, "/api/hrm/planning/succession", Ct)).Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == roleId);
        Assert.Equal(["vacant", "no_ready_successor"], before.GetProperty("vacancyRisk").EnumerateArray().Select(r => r.GetString()!));

        var slow = await _h.PostAsync(rig.Hr, "/api/hrm/planning/succession/successors", new { criticalRoleId = roleId, employmentId = rig.Peers[0].Employment, readiness = "two_years", reviewedOn = Iso(rig.Today) }, Ct);
        Assert.True(slow.Status == HttpStatusCode.Created, slow.Body);
        Assert.Contains("no_ready_successor", (await _h.GetAsync(rig.Hr, "/api/hrm/planning/succession", Ct)).Body, StringComparison.Ordinal);
        // Re-rating the same person changes the one active row; the rating is now a ready one and the risk drops that reason.
        var again = await _h.PostAsync(rig.Hr, "/api/hrm/planning/succession/successors", named, Ct);
        Assert.Equal(HttpStatusCode.OK, again.Status);
        Assert.Equal(1, await _h.ScalarAsync<long>("select count(*) from hrm.succession_candidates where critical_role_id = $1 and status = 'active'", Ct, roleId));
        var afterAnswer = await _h.GetAsync(rig.Hr, "/api/hrm/planning/succession", Ct);
        var after = afterAnswer.Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == roleId);
        Assert.True(after.GetProperty("vacancyRisk").GetArrayLength() == 1, afterAnswer.Body);
        Assert.Equal(["vacant"], after.GetProperty("vacancyRisk").EnumerateArray().Select(r => r.GetString()!));
        Assert.True(after.GetProperty("successors")[0].GetProperty("ready").GetBoolean());

        // Nobody without the permission reads or names a successor; a withdrawn successor leaves the list.
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(rig.Peers[0].User, "/api/hrm/planning/succession", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(rig.Manager.User, "/api/hrm/planning/succession/successors", named, Ct)).Status);
        var id = again.Json.GetProperty("successorId").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.Hr, $"/api/hrm/planning/succession/successors/{id}/withdraw", new { }, Ct)).Status);
        Assert.Equal(0, (await _h.GetAsync(rig.Hr, "/api/hrm/planning/succession", Ct)).Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == roleId).GetProperty("successors").GetArrayLength());
    }

    [Fact]
    public async Task FR_HRM_LND_09_the_training_cost_report_compares_the_customers_budget_with_the_cost_of_seats_by_unit_course_and_month()
    {
        var rig = await ReviewRig.CreateAsync(_h, 0, 0);
        var year = rig.Today.Year;
        var path = $"/api/hrm/learning/reports/budget-actual?year={year}";

        // No cost yet: no rows. The report needs the learning read permissions.
        Assert.Empty((await _h.GetAsync(rig.Hr, path, Ct)).Json.GetProperty("rows").EnumerateArray());
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.GetAsync(rig.Hr, "/api/hrm/learning/reports/budget-actual?year=1", Ct)).Status);

        // One course, one session this year, one seat costing 250 and one costing 150, the unit's budget 1000 (test figures).
        var set = await _h.PutAsync(rig.Admin, "/api/cfg/settings/hrm.lnd.budget_per_unit", new { layer = "company", scopeId = rig.Company, value = 1000, reason = "test" }, Ct);
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);
        var course = await _h.PostAsync(rig.Hr, "/api/hrm/courses", new { companyId = rig.Company, code = "bud-" + Guid.NewGuid().ToString("N")[..6], nameI18n = new { en = "Budget course" }, delivery = "classroom", isActive = true }, Ct);
        Assert.True(course.Status == HttpStatusCode.Created, course.Body);
        var courseId = course.Json.GetProperty("id").GetGuid();
        var session = Guid.CreateVersion7();
        var start = new DateTimeOffset(year, 3, 10, 9, 0, 0, TimeSpan.Zero);
        await _h.ExecAsync("insert into hrm.course_sessions (id, company_id, course_id, start_at, end_at, capacity, status, created_at, created_by, updated_at, updated_by, row_version) values ($1, $2, $3, $4, $5, 10, 'completed', now(), $6, now(), $6, 1)", Ct, session, rig.Company, courseId, start, start.AddHours(8), rig.Hr);
        foreach (var (employment, cost) in new[] { (rig.Subject.Employment, 250m), (rig.Manager.Employment, 150m) })
        {
            await _h.ExecAsync("insert into hrm.session_enrollments (id, company_id, session_id, employment_id, status, cost_amount, currency_code, created_at, created_by, updated_at, updated_by, row_version) values ($1, $2, $3, $4, 'completed', $5, 'PKR', now(), $6, now(), $6, 1)", Ct, Guid.CreateVersion7(), rig.Company, session, employment, cost, rig.Hr);
        }

        var report = await _h.GetAsync(rig.Hr, path, Ct);
        Assert.True(report.Status == HttpStatusCode.OK, report.Body);
        var row = report.Json.GetProperty("rows").EnumerateArray().Single();
        Assert.Equal("1000", row.GetProperty("budget").GetString());
        Assert.Equal("400", row.GetProperty("actual")[0].GetProperty("amount").GetString());
        Assert.Equal("600", row.GetProperty("remaining").GetString());
        Assert.True(row.GetProperty("comparable").GetBoolean());
        Assert.Equal("03", row.GetProperty("byMonth")[0].GetProperty("month").GetString());
        Assert.Equal("400", row.GetProperty("byCourse")[0].GetProperty("cost")[0].GetProperty("amount").GetString());
        // A person who may read learning only for themself sees only their own seat (the data scope applies).
        var own = (await _h.GetAsync(rig.Subject.User, path, Ct)).Json.GetProperty("rows").EnumerateArray().Single();
        Assert.Equal("250", own.GetProperty("actual")[0].GetProperty("amount").GetString());
        // Another year has no cost.
        Assert.Empty((await _h.GetAsync(rig.Hr, $"/api/hrm/learning/reports/budget-actual?year={year - 1}", Ct)).Json.GetProperty("rows").EnumerateArray());
    }
}
