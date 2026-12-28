#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Documents;
using Erp.IntegrationTests.Employments;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Access;

/// <summary>
/// R-3202 (FR-ADM-SEC-05): the pages that show a table as it is stored. Once a customer classes one of its fields, the page leaves the field and every figure worked out from it out for a caller who may not
/// read the class, in a browser too; it stays for whoever may, and showing it is logged. Until then everything is as before. In a customer of its own, because a class holds for the whole customer.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class ClosedPagesTests(TenancyFixture fx) : IAsyncLifetime
{
    private AccessHarness _h = null!;
    private Guid _admin;
    private Guid _plain;
    private Guid _reader;
    private Guid _writer;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForTenantAsync(fx, "cpg");
        _h.Clock.Reset();
        _admin = await _h.UserAsync(Ct, null, "tenant_admin");
        await using var c = await _h.OwnerAsync(null, Ct);
        var rights = await AccessHarness.ScalarAsync<string[]>(c, "select array_agg(code) from iam.permissions where (code like 'hrm.%' and code not like 'hrm.trails.%') or code = 'itg.exports.run'", Ct);
        // Two people with the same rights for every record; only the second may read what has the class salary.
        _plain = await UserAsync(await _h.RoleAsync(Ct, rights, [("*", "all")]));
        _writer = await UserAsync(await _h.RoleAsync(Ct, rights, [("*", "all")], [("*", "class:salary", "editable")])); // hires, whatever the other tests classed
        _reader = await UserAsync(await _h.RoleAsync(Ct, rights, [("*", "all")], [("*", "class:salary", "read_only")]));
    }

    public ValueTask DisposeAsync()
    {
        _h.Clock.Reset();
        return ValueTask.CompletedTask;
    }

    private async Task<Guid> UserAsync(Guid role)
    {
        var user = await _h.UserAsync(Ct);
        await _h.AssignAsync(user, role, null, _h.Today.AddDays(-1), null, Ct);
        return user;
    }

    private async Task ClassAsync(string table, params string[] fields)
    {
        foreach (var field in fields)
        {
            var given = await _h.PostAsync(_admin, "/api/cfg/field-classifications", new { resource = table, fieldKey = field, fieldClass = "salary", reason = "TEST" }, Ct);
            Assert.True(given.Status == HttpStatusCode.Created, table + "." + field + ": " + given.Body);
        }
    }

    private async Task<Guid> RowAsync(string table, Guid company, params (string Column, object? Value)[] values) =>
        (Guid)(await _h.RowAsync(table, company, values.ToDictionary(v => v.Column, v => v.Value, StringComparer.Ordinal), Ct))["id"]!;

    /// <summary>The names in the answer, at any depth, that hold a value.</summary>
    private static HashSet<string> Shown(JsonElement json)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        Walk(json);
        return names;

        void Walk(JsonElement e)
        {
            if (e.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in e.EnumerateArray()) { Walk(item); }
            }
            else if (e.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in e.EnumerateObject())
                {
                    if (p.Value.ValueKind != JsonValueKind.Null) { names.Add(p.Name); }
                    Walk(p.Value);
                }
            }
        }
    }

    private async Task<Answer> OkAsync(Guid user, string path)
    {
        var answer = await _h.GetAsync(user, path, Ct);
        Assert.True(answer.Status == HttpStatusCode.OK, path + ": " + answer.Body);
        return answer;
    }

    private async Task ShowsAsync(Guid user, string path, bool shows, params string[] names)
    {
        var shown = Shown((await OkAsync(user, path)).Json);
        Assert.True(names.All(n => shown.Contains(n) == shows), $"{path} {(shows ? "should show" : "should leave out")} {string.Join(", ", names)}; it shows {string.Join(", ", shown.Order(StringComparer.Ordinal))}");
    }

    private async Task<Guid> HireAsync(Guid company, (Guid OrgUnit, Guid Branch) place, object assignment)
    {
        var made = await _h.PostAsync(_writer, "/api/hrm/employments", new { personId = await RowAsync("hrm.persons", Guid.Empty), companyId = company, employeeType = "permanent", joiningDate = Iso(_h.Today.AddDays(-200)), assignment }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created && place.OrgUnit != Guid.Empty, made.Body);
        return made.Json.GetProperty("id").GetGuid();
    }

    [Fact]
    public async Task FR_ADM_SEC_05_FR_HRM_POS_03_FR_HRM_POS_04_R3202_the_chart_the_strength_report_and_the_holders_of_a_post_follow_the_class_a_customer_gives_the_working_share_the_title_and_the_grade()
    {
        var company = await _h.CompanyAsync(Ct);
        var model = await _h.PutAsync(_admin, "/api/cfg/settings/hrm.org.model", new { layer = "company", scopeId = company, value = "position", reason = "test" }, Ct);
        Assert.True(model.Status == HttpStatusCode.OK, model.Body);
        var place = await _h.PlaceAsync(company, Ct);
        var grade = await RowAsync("hrm.grades", company, ("code", "GRX9"));
        var made = await _h.PostAsync(_plain, "/api/hrm/positions", new { companyId = company, positionCode = "CP-1", title = "Headpost", orgUnitId = place.OrgUnit, budgetedFte = 2m, validFrom = Iso(_h.Today.AddDays(-300)), gradeId = grade }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var post = made.Json.GetProperty("id").GetGuid();
        var employment = await HireAsync(company, place, new { orgUnitId = place.OrgUnit, branchId = place.Branch, title = "Headperson", positionId = post, gradeId = grade, fte = 0.75m });

        var chart = $"/api/hrm/org-chart?companyId={company}";
        var strength = $"/api/hrm/strength-report?companyId={company}";
        var drill = $"/api/hrm/strength-report/drill?companyId={company}";
        var holders = $"/api/hrm/positions/{post}/holders";

        async Task<string> FileAsync(Guid user, HttpMethod method, string path, object? body)
        {
            using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(user));
            using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative)) { Content = body is null ? null : System.Net.Http.Json.JsonContent.Create(body) };
            using var file = await client.SendAsync(request, Ct);
            var text = await file.Content.ReadAsStringAsync(Ct);
            Assert.True(file.StatusCode == HttpStatusCode.OK, path + ": " + text);
            return text;
        }

        async Task CheckAsync(Guid user, bool sees)
        {
            await ShowsAsync(user, chart, sees, "fte", "filledFte", "budgetedFte", "vacant", "title", "gradeId");
            await ShowsAsync(user, strength, sees, "filled", "vacant", "over", "gradeCode");
            await ShowsAsync(user, drill, sees, "fte", "filledFte", "vacantFte", "overFte", "title", "gradeId");
            await ShowsAsync(user, holders, sees, "fte", "filledFte", "vacantFte", "overFte");
            Assert.Equal(sees ? 1 : 0, (await OkAsync(user, strength + "&gradeId=" + grade)).Json.GetProperty("rows").GetArrayLength()); // nobody is found by a grade the caller may not read
            Assert.Equal(sees ? 1 : 0, (await OkAsync(user, drill + "&gradeId=" + grade)).Json.GetProperty("positions").GetArrayLength());
            var lines = await FileAsync(user, HttpMethod.Post, "/api/hrm/org-chart/export", new { companyId = company, format = "csv" });
            Assert.True(lines.Contains("CP-1", StringComparison.Ordinal) && lines.Contains("Headpost", StringComparison.Ordinal) == sees && lines.Contains(",2,0.75,true,", StringComparison.Ordinal) == sees, lines);
            var report = await FileAsync(user, HttpMethod.Get, strength.Replace("report?", "report/export?", StringComparison.Ordinal), null);
            Assert.True(report.Contains(",0.75,1.25,", StringComparison.Ordinal) == sees && report.Contains("GRX9", StringComparison.Ordinal) == sees, report);
        }

        // A second person who would make the post hold more than its budget is refused; the refusal says the figures only to whoever may read them.
        var second = await HireAsync(company, place, new { orgUnitId = place.OrgUnit, branchId = place.Branch, title = "Other" });
        var small = await _h.PostAsync(_plain, "/api/hrm/positions", new { companyId = company, positionCode = "CP-2", title = "Smallpost", orgUnitId = place.OrgUnit, budgetedFte = 0.25m, validFrom = Iso(_h.Today.AddDays(-300)) }, Ct);
        Assert.True(small.Status == HttpStatusCode.Created, small.Body);

        async Task RefusalAsync(Guid user, bool says)
        {
            var refused = await _h.PostAsync(user, $"/api/hrm/employments/{second}/events/check", new { kind = "transfer", reasonCode = "business_need", effectiveDate = Iso(_h.Today), assignment = new { positionId = small.Json.GetProperty("id").GetGuid() } }, Ct);
            Assert.True(refused.Body.Contains("errors.hrm.strength.over_budget", StringComparison.Ordinal) && refused.Json.TryGetProperty("budgetedFte", out _) == says && refused.Json.TryGetProperty("filledFte", out _) == says, refused.Body);
        }

        // A restructure that moves the budget of one post to the other, and a staffing request for the first post.
        var plan = await _h.PostAsync(_plain, "/api/hrm/restructures", new { companyId = company, name = "TEST", effectiveDate = Iso(_h.Today), reasonCode = "business_need" }, Ct);
        Assert.True(plan.Status == HttpStatusCode.Created, plan.Body);
        var restructure = plan.Json.GetProperty("id").GetGuid();
        var steps = await _h.PutAsync(_plain, $"/api/hrm/restructures/{restructure}/steps", new { steps = new[] { new { kind = "merge", plan = new { from = "CP-2", into = "CP-1", addBudget = true } } } }, Ct);
        Assert.True(steps.Status == HttpStatusCode.OK, steps.Body);
        var impact = $"/api/hrm/restructures/{restructure}/impact";
        var request = await RowAsync("hrm.requisitions", company, ("position_id", post), ("org_unit_id", place.OrgUnit), ("status", "draft"), ("headcount", 1));
        var check = $"/api/hrm/recruitment/requisitions/{request}/check";

        object Bulk(string field, string value, object selection) => new { companyId = company, field, value, kind = "transfer", reasonCode = "business_need", effectiveDate = Iso(_h.Today), selection };
        await CheckAsync(_plain, sees: true);
        await RefusalAsync(_plain, says: true);
        await ShowsAsync(_plain, impact, true, "budgetBefore", "budgetAfter", "filledBefore", "filledAfter", "title");
        await ShowsAsync(_plain, check, true, "budget", "filled");
        var batch = await _h.PostAsync(_plain, "/api/hrm/bulk-updates", Bulk("fte", "0.5", new { mode = "list", ids = new[] { employment } }), Ct);
        Assert.True(batch.Status is HttpStatusCode.Created or HttpStatusCode.OK, batch.Body);
        var items = $"/api/hrm/bulk-update-items?bulkUpdateId={batch.Json.GetProperty("id").GetGuid()}";
        await ShowsAsync(_plain, items, true, "oldValue");

        await ClassAsync("hrm.employment_assignments", "fte", "title", "grade_id");

        await CheckAsync(_plain, sees: false);
        await CheckAsync(_reader, sees: true);
        await ShowsAsync(_plain, strength, true, "sanctioned"); // the budget of the post has no class: it stays
        await ShowsAsync(_plain, items, false, "oldValue", "newValue"); // the copy a bulk change keeps
        await ShowsAsync(_reader, items, true, "oldValue");
        await RefusalAsync(_plain, says: false);
        await RefusalAsync(_reader, says: true);
        await ShowsAsync(_plain, impact, false, "filledBefore", "filledAfter");
        await ShowsAsync(_plain, impact, true, "budgetBefore", "budgetAfter");
        await ShowsAsync(_reader, impact, true, "filledBefore", "filledAfter");
        await ShowsAsync(_plain, check, false, "filled");
        await ShowsAsync(_reader, check, true, "budget", "filled");
        Assert.True(await _h.ScalarAsync<long>("select count(*) from aud.access_log where entity_type = 'hrm.employment_assignments' and actor_user_id = $1", Ct, _reader) > 0); // showing it is logged

        // A bulk change that sets the field, or finds the people by it, would say what it holds.
        foreach (var refused in new[] { Bulk("fte", "0.5", new { mode = "list", ids = new[] { employment } }), Bulk("workSchedule", "day", new { mode = "filter", filter = new { gradeId = grade } }) })
        {
            var answer = await _h.PostAsync(_plain, "/api/hrm/bulk-updates", refused, Ct);
            Assert.True(answer.Status == HttpStatusCode.Forbidden && answer.Body.Contains("errors.access.field_not_editable", StringComparison.Ordinal), answer.Body);
        }

        await ClassAsync("hrm.positions", "budgeted_fte");
        await ShowsAsync(_plain, strength, false, "sanctioned", "vacant", "over", "frozen", "planned");
        await ShowsAsync(_reader, strength, true, "sanctioned", "vacant", "over");
        await ShowsAsync(_plain, holders, false, "budgetedFte", "vacantFte");
        await ShowsAsync(_plain, impact, false, "budgetBefore", "budgetAfter");
        await ShowsAsync(_plain, check, false, "budget", "filled");
    }

    [Fact]
    public async Task FR_ADM_SEC_05_R3202_the_other_pages_that_show_a_table_as_it_is_stored_follow_the_class_too()
    {
        var company = await _h.CompanyAsync(Ct);
        var goal = await RowAsync("hrm.goals", company, ("weight", 0.4m), ("progress_pct", 0.35m), ("status", "agreed"), ("superseded_at", null));
        await RowAsync("hrm.courses", company, ("cost_per_participant", 777m), ("duration_hours", 6m), ("is_active", true));
        var plan = await RowAsync("hrm.headcount_plans", company, ("growth_percent", 12m), ("status", "draft"));
        await RowAsync("hrm.headcount_plan_lines", company, ("plan_id", plan), ("planned_headcount", 9));
        var fund = await RowAsync("hrm.company_contributions", company, ("base_amount", 5000m), ("status", "draft"));
        var table = await RowAsync("hrm.statutory_tables", company, ("code", "cpgtable"));
        await RowAsync("hrm.statutory_table_rows", company, ("table_id", table), ("rate", 0.17m));
        var rate = await _h.RowAsync("hrm.pay_period_rates", company, new Dictionary<string, object?> { ["rate"] = 281.5m, ["superseded_at"] = null }, Ct);
        var place = await _h.PlaceAsync(company, Ct);
        var person = await HireAsync(company, place, new { orgUnitId = place.OrgUnit, branchId = place.Branch, title = "Officer" });
        var entry = await _h.RowAsync("hrm.leave_ledger", company, new Dictionary<string, object?> { ["employment_id"] = person, ["quantity"] = 4m }, Ct);

        var loan = await RowAsync("hrm.loans", company, ("interest_rate", 7.5m));

        (string Table, string Field, string Path, string[] Names)[] pages =
        [
            ("hrm.goals", "weight", $"/api/hrm/performance/goals/{goal}", ["weight"]),
            ("hrm.goals", "progress_pct", $"/api/hrm/performance/goals/{goal}", ["progress"]),
            ("hrm.courses", "cost_per_participant", "/api/hrm/learning/catalogue", ["costPerParticipant"]),
            ("hrm.courses", "duration_hours", "/api/hrm/learning/catalogue", ["durationHours"]),
            ("hrm.headcount_plans", "growth_percent", $"/api/hrm/planning/headcount-plans/{plan}", ["growthPercent"]),
            ("hrm.headcount_plan_lines", "planned_headcount", $"/api/hrm/planning/headcount-plans/{plan}", ["plannedHeadcount", "difference"]),
            ("hrm.company_contributions", "base_amount", $"/api/hrm/company-funds/{fund}", ["baseAmount"]),
            ("hrm.statutory_table_rows", "rate", "/api/hrm/pay/tax/tables?code=cpgtable", ["rate"]),
            ("hrm.pay_period_rates", "rate", $"/api/hrm/pay-periods/{rate["pay_period_id"]}/rates", ["rate"]),
            ("hrm.loans", "interest_rate", $"/api/hrm/loans/{loan}/detail", ["interestRate"]),
            ("hrm.leave_ledger", "quantity", $"/api/hrm/leave/reports/balance_summary?companyId={company}&leaveYear={entry["leave_year"]}", ["balance"]),
            ("hrm.leave_ledger", "quantity", $"/api/hrm/employments/{entry["employment_id"]}/leave-recompute", ["balance"]),
        ];
        foreach (var page in pages)
        {
            await ShowsAsync(_plain, page.Path, true, page.Names);
        }

        async Task<string> LeaveFileAsync(Guid user)
        {
            var asked = await _h.PostAsync(user, "/api/itg/exports", new
            {
                source = "hrm.rpt_leave_balance_summary", query = new { companyId = company, leaveYear = entry["leave_year"] }, format = "csv", companyId = company, language = "en", reason = "TEST",
                columns = new[] { new { field = "employeeNo", label = "employeeNo" }, new { field = "balance", label = "balance" } },
            }, Ct);
            Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
            await using (var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct))
            {
                await rig.RunUntilIdleAsync(rig.Worker(extra: x => DocumentTestServices.Register(x, _h.FilesRoot)), Ct);
            }

            using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(user));
            using var file = await client.GetAsync(new Uri($"/api/itg/exports/{asked.Json.GetProperty("id").GetGuid()}/download", UriKind.Relative), Ct);
            Assert.Equal(HttpStatusCode.OK, file.StatusCode);
            return System.Text.Encoding.UTF8.GetString(await file.Content.ReadAsByteArrayAsync(Ct)).TrimEnd();
        }

        Assert.EndsWith(",4.000000", await LeaveFileAsync(_plain), StringComparison.Ordinal);

        foreach (var (name, field) in pages.Select(p => (p.Table, p.Field)).Distinct())
        {
            await ClassAsync(name, field);
        }

        foreach (var page in pages)
        {
            await ShowsAsync(_plain, page.Path, false, page.Names);
            await ShowsAsync(_reader, page.Path, true, page.Names);
            Assert.True(await _h.ScalarAsync<long>("select count(*) from aud.access_log where entity_type = $1 and actor_user_id = $2", Ct, page.Table, _reader) > 0, page.Table);
        }

        // The executive figure of leave taken adds the same quantities up.
        async Task<string?> ReasonAsync(Guid user)
        {
            var board = await OkAsync(user, $"/api/hrm/executive/dashboard?companyId={company}&from={Iso(_h.Today.AddDays(-30))}&to={Iso(_h.Today)}&codes=leave_utilisation");
            var tile = Assert.Single(board.Json.GetProperty("tiles").EnumerateArray());
            return tile.TryGetProperty("reason", out var reason) ? reason.GetString() : null;
        }

        Assert.Equal("unavailable", await ReasonAsync(_plain));
        Assert.NotEqual("unavailable", await ReasonAsync(_reader));

        Assert.EndsWith(",", await LeaveFileAsync(_plain), StringComparison.Ordinal); // the file of a report leaves the column empty
        Assert.EndsWith(",4.000000", await LeaveFileAsync(_reader), StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR_ADM_SEC_05_R3202_a_value_a_page_leaves_out_is_not_changed_unseen()
    {
        var company = await _h.CompanyAsync(Ct);
        var cycle = await RowAsync("hrm.review_cycles", company, ("status", "goal_setting"));
        var goal = await RowAsync("hrm.goals", company, ("cycle_id", cycle), ("description", "Before"), ("status", "draft"), ("parent_goal_id", null), ("previous_goal_id", null), ("superseded_at", null), ("workflow_instance_id", null),
            ("perspective", null), ("framework", "kpi"), ("weight", 0.4m), ("target", new Infrastructure.RowFactory.Json("""{"value": 10, "unit": "x", "direction": "higher"}""")));

        async Task<Answer> ChangeAsync(Guid user, string description) =>
            await _h.PutAsync(user, $"/api/hrm/performance/goals/{goal}", new { description, rowVersion = await _h.ScalarAsync<long>("select row_version from hrm.goals where id = $1", Ct, goal) }, Ct);

        var before = await ChangeAsync(_plain, "First");
        Assert.True(before.Status == HttpStatusCode.OK, before.Body);

        await ClassAsync("hrm.goals", "description");

        var refused = await ChangeAsync(_plain, "Second");
        Assert.True(refused.Status == HttpStatusCode.Forbidden && refused.Body.Contains("errors.access.field_not_editable", StringComparison.Ordinal), refused.Body);
        Assert.Equal("First", await _h.ScalarAsync<string>("select description from hrm.goals where id = $1", Ct, goal));
        var changed = await ChangeAsync(_reader, "Third");
        Assert.True(changed.Status == HttpStatusCode.OK, changed.Body);
    }
}
