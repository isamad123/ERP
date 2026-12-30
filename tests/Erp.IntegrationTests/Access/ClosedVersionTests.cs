#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using Erp.IntegrationTests.Employments;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Access;

/// <summary>
/// R-3198 (FR-ADM-SEC-05): a save that writes a new version of a record keeps what the person was not shown, and refuses a change of it. R-3251: the values of a bulk change are judged by the field it sets.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class ClosedVersionTests(TenancyFixture fx) : ClosedPagesRig(fx, "cpv")
{
    private const string NotEditable = "errors.access.field_not_editable";

    private static void Refused(Answer answer) => Assert.True(answer.Status == HttpStatusCode.Forbidden && answer.Body.Contains(NotEditable, StringComparison.Ordinal), answer.Body);

    private static void Saved(Answer answer) => Assert.True(answer.Status is HttpStatusCode.OK or HttpStatusCode.Created or HttpStatusCode.Accepted, answer.Body);

    /// <summary>The company's date (Asia/Karachi): from 19:00 UTC on it is a day ahead of the harness's own <c>Today</c>.</summary>
    private DateOnly CompanyToday => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_h.Clock.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi")).DateTime);

    [Fact]
    public async Task FR_ADM_SEC_05_FR_HRM_POS_02_R3198_a_new_version_of_a_post_a_job_or_a_restructure_keeps_what_the_person_was_not_shown()
    {
        var company = await _h.CompanyAsync(Ct);
        Saved(await _h.PutAsync(_admin, "/api/cfg/settings/hrm.org.model", new { layer = "company", scopeId = company, value = "position", reason = "test" }, Ct));
        var place = await _h.PlaceAsync(company, Ct);
        var grade = await RowAsync("hrm.grades", company);
        var made = await _h.PostAsync(_plain, "/api/hrm/positions", new { companyId = company, positionCode = "CV-1", title = "Headpost", orgUnitId = place.OrgUnit, budgetedFte = 2m, validFrom = Iso(CompanyToday.AddDays(-300)), gradeId = grade }, Ct);
        Saved(made);
        Saved(await _h.PostAsync(_plain, "/api/hrm/positions", new { companyId = company, positionCode = "CV-2", title = "Other", orgUnitId = place.OrgUnit, budgetedFte = 1m, validFrom = Iso(CompanyToday.AddDays(-300)) }, Ct));
        var job = await _h.PostAsync(_plain, "/api/hrm/jobs", new { companyId = company, jobCode = "CVJ", title = "Headjob", validFrom = Iso(CompanyToday.AddDays(-300)) }, Ct);
        Saved(job);
        var draft = await _h.PostAsync(_plain, "/api/hrm/restructures", new { companyId = company, name = "TEST", effectiveDate = Iso(CompanyToday), reasonCode = "business_need" }, Ct);
        Saved(draft);
        var steps = $"/api/hrm/restructures/{draft.Json.GetProperty("id").GetGuid()}/steps";
        object Merge(bool addBudget) => new { steps = new[] { new { kind = "merge", plan = new { from = "CV-2", into = "CV-1", addBudget } } } };
        Saved(await _h.PutAsync(_plain, steps, Merge(true), Ct));

        await ClassAsync("hrm.positions", "budgeted_fte", "title", "grade_id");
        await ClassAsync("hrm.job_versions", "title");

        var post = made.Json.GetProperty("id").GetGuid();
        async Task<Answer> ChangeAsync(Guid user, int day, Func<long, object> body)
        {
            _ = day;
            return await _h.PostAsync(user, $"/api/hrm/positions/{post}/changes", body(await _h.ScalarAsync<long>("select row_version from hrm.positions where id = $1", Ct, post)), Ct);
        }

        var on = Iso(CompanyToday.AddDays(-20));
        Refused(await ChangeAsync(_plain, 0, v => new { effectiveDate = on, budgetedFte = 1m, rowVersion = v }));
        Refused(await ChangeAsync(_plain, 0, v => new { effectiveDate = on, title = "Guessed", rowVersion = v }));
        Refused(await ChangeAsync(_plain, 0, v => new { effectiveDate = on, clear = new[] { "gradeId" }, rowVersion = v }));
        Assert.Equal(1, await _h.ScalarAsync<long>("select count(*) from hrm.positions where company_id = $1 and position_code = 'CV-1'", Ct, company));
        var frozen = await ChangeAsync(_plain, 0, v => new { effectiveDate = on, status = "frozen", rowVersion = v });
        Saved(frozen);
        Assert.Equal("Headpost|2|" + grade, await _h.ScalarAsync<string>("select title || '|' || trunc(budgeted_fte)::text || '|' || grade_id::text from hrm.positions where id = $1", Ct, frozen.Json.GetProperty("id").GetGuid()));
        post = frozen.Json.GetProperty("id").GetGuid();
        Saved(await ChangeAsync(_reader, 0, v => new { effectiveDate = Iso(CompanyToday.AddDays(-10)), budgetedFte = 1m, rowVersion = v })); // whoever is shown the budget still changes it

        var versions = $"/api/hrm/jobs/{job.Json.GetProperty("id").GetGuid()}/versions";
        Refused(await _h.PostAsync(_plain, versions, new { effectiveDate = Iso(CompanyToday.AddDays(3)), expectedVersionNo = 1, title = "Guessed", reason = "TEST" }, Ct));
        Saved(await _h.PostAsync(_plain, versions, new { effectiveDate = Iso(CompanyToday.AddDays(3)), expectedVersionNo = 1, description = "More", reason = "TEST" }, Ct));
        Assert.Equal(2, await _h.ScalarAsync<long>("select count(*) from hrm.job_versions where company_id = $1 and title = 'Headjob'", Ct, company));

        Refused(await _h.PutAsync(_plain, steps, Merge(false), Ct));
        Saved(await _h.PutAsync(_reader, steps, Merge(false), Ct));
    }

    [Fact]
    public async Task FR_ADM_SEC_05_FR_HRM_LND_03_R3198_a_corrected_record_a_new_goal_and_the_lines_of_a_plan_keep_what_the_person_was_not_shown()
    {
        var company = await _h.CompanyAsync(Ct);
        var record = await RowAsync("hrm.learning_records", company, ("title", "Course"), ("hours", 5m), ("score", 3m), ("attendance_pct", 0.9m), ("outcome", "completed"), ("completed_on", CompanyToday.AddDays(-30)), ("expires_on", null),
            ("corrects_record_id", null), ("certificate_file_id", null));
        var cycle = await RowAsync("hrm.review_cycles", company, ("status", "goal_setting"));
        var goal = await RowAsync("hrm.goals", company, ("cycle_id", cycle), ("status", "agreed"), ("parent_goal_id", null), ("previous_goal_id", null), ("superseded_at", null), ("workflow_instance_id", null), ("perspective", null),
            ("framework", "kpi"), ("weight", 0.4m), ("target", new Infrastructure.RowFactory.Json("""{"value": 10, "unit": "x", "direction": "higher"}""")));
        var position = await RowAsync("hrm.positions", company);
        var plan = await RowAsync("hrm.headcount_plans", company, ("status", "draft"));
        await RowAsync("hrm.headcount_plan_lines", company, ("plan_id", plan), ("position_id", position), ("grade_id", null), ("requisition_id", null), ("planned_headcount", 9));
        var rate = await _h.RowAsync("hrm.pay_period_rates", company, new Dictionary<string, object?> { ["rate"] = 281.5m, ["superseded_at"] = null }, Ct);

        await ClassAsync("hrm.learning_records", "hours", "score", "attendance_pct");
        await ClassAsync("hrm.goals", "weight");
        await ClassAsync("hrm.headcount_plan_lines", "planned_headcount");
        await ClassAsync("hrm.pay_period_rates", "rate");

        var correct = $"/api/hrm/learning/records/{record}/correct";
        Refused(await _h.PostAsync(_plain, correct, new { title = "Course", completedOn = Iso(CompanyToday.AddDays(-30)), outcome = "completed", hours = 9m }, Ct));
        var corrected = await _h.PostAsync(_plain, correct, new { title = "Course, corrected", completedOn = Iso(CompanyToday.AddDays(-30)), outcome = "completed" }, Ct);
        Saved(corrected);
        Assert.Equal("Course, corrected|5|3|0.9", await _h.ScalarAsync<string>("select title || '|' || trim_scale(hours) || '|' || trim_scale(score) || '|' || trim_scale(attendance_pct) from hrm.learning_records where id = $1", Ct,
            corrected.Json.GetProperty("id").GetGuid()));

        Refused(await _h.PostAsync(_plain, $"/api/hrm/performance/goals/{goal}/versions", new { weight = 0.9m }, Ct));
        Assert.Equal(1, await _h.ScalarAsync<long>("select count(*) from hrm.goals where cycle_id = $1", Ct, cycle));

        var lines = $"/api/hrm/planning/headcount-plans/{plan}/lines";
        object[] Line(int? planned) => [new { positionId = position, plannedHeadcount = planned, note = "TEST" }];
        Refused(await _h.PutAsync(_plain, lines, Line(3), Ct));
        Saved(await _h.PutAsync(_plain, lines, Line(null), Ct));
        Assert.Equal(9, await _h.ScalarAsync<int>("select planned_headcount from hrm.headcount_plan_lines where plan_id = $1 and note = 'TEST'", Ct, plan));
        Saved(await _h.PutAsync(_reader, lines, Line(3), Ct));

        await _h.ExecAsync("update hrm.pay_periods set status = 'open' where id = $1", Ct, rate["pay_period_id"]);
        Refused(await _h.PostAsync(_plain, $"/api/hrm/pay-periods/{rate["pay_period_id"]}/rates", new { fromCurrency = rate["from_currency"], rate = 300m, rateDate = Iso(CompanyToday), source = "TEST" }, Ct));
    }

    [Fact]
    public async Task FR_ADM_SEC_05_FR_HRM_EMP_12_R3251_the_values_of_a_bulk_change_are_closed_by_the_field_it_sets_and_by_no_other()
    {
        var company = await _h.CompanyAsync(Ct);
        var place = await _h.PlaceAsync(company, Ct);
        var other = await _h.PlaceAsync(company, Ct);
        var grade = await RowAsync("hrm.grades", company);
        var person = await HireAsync(company, place, new { orgUnitId = place.OrgUnit, branchId = place.Branch, title = "Officer", gradeId = await RowAsync("hrm.grades", company) });

        async Task<(string Batch, string Items)> BulkAsync(string field, Guid value)
        {
            var batch = await _h.PostAsync(_plain, "/api/hrm/bulk-updates", new { companyId = company, field, value, kind = "transfer", reasonCode = "business_need", effectiveDate = Iso(CompanyToday), selection = new { mode = "list", ids = new[] { person } } }, Ct);
            Saved(batch);
            var id = batch.Json.GetProperty("id").GetGuid();
            return ($"/api/hrm/bulk-updates/{id}", $"/api/hrm/bulk-update-items?bulkUpdateId={id}");
        }

        var unit = await BulkAsync("orgUnitId", other.OrgUnit);
        var graded = await BulkAsync("gradeId", grade);
        await ShowsAsync(_plain, graded.Items, true, "oldValue", "newValue");

        await ClassAsync("hrm.employment_assignments", "grade_id");

        await ShowsAsync(_plain, unit.Items, true, "oldValue", "newValue"); // who approves a change of the unit sees it
        await ShowsAsync(_plain, unit.Batch, true, "newValue");
        await ShowsAsync(_plain, graded.Items, false, "oldValue", "newValue");
        await ShowsAsync(_plain, graded.Batch, false, "newValue");
        await ShowsAsync(_reader, graded.Items, true, "oldValue", "newValue");
        await ShowsAsync(_reader, graded.Batch, true, "newValue");
    }
}
