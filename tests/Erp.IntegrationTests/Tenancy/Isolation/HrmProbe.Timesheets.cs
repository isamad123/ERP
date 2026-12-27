using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;

namespace Erp.IntegrationTests.Tenancy.Isolation;

/// <summary>
/// The isolation material of project timesheets (slice S1.90): a client, a project and a week of the token user's own employment in the state the route needs, made by SQL in A's company. The other
/// customer's calls name A's ids; nothing of A's comes back and nothing is written there. The three lists have generated addresses, which the suite probes by itself.
/// </summary>
public sealed partial class HrmProbe
{
    private const string MyWeeks = "/api/hrm/my/timesheets/{day}";

    private static bool TimesheetRoute(string pattern) =>
        pattern.StartsWith("/api/hrm/my/timesheets", StringComparison.Ordinal) || pattern.StartsWith("/api/hrm/timesheets", StringComparison.Ordinal)
        || pattern.StartsWith("/api/hrm/timesheet-reports", StringComparison.Ordinal) || pattern == "/api/hrm/timesheet-projects/{id:guid}/members";

    private async Task<(string Path, string? Body, List<string> Markers)> TimesheetSetupAsync(Material a, ApiEndpoint endpoint, CancellationToken ct)
    {
        var by = BaselineSeed.SystemUserId;
        foreach (var code in new[] { fx.CodeA, fx.CodeB })
        {
            await using var db = await fx.OpenAdminAsync(code, ct); // on in both, so the other customer is refused for the ids and not for the switch
            await Recruitment.CareersSupport.ExecAsync(db, """
                insert into cfg.setting_values (id, setting_key, layer, scope_id, value, created_at, created_by, updated_at, updated_by)
                select gen_random_uuid(), 'hrm.att.timesheets_enabled', 'company', id, 'true', now(), $1, now(), $1 from org.companies on conflict (setting_key, layer, scope_id) do update set value = excluded.value
                """, ct, by);
        }

        await using var c = await fx.OpenAdminAsync(fx.CodeA, ct);
        Task Exec(string sql, params object?[] values) => Recruitment.CareersSupport.ExecAsync(c, sql, ct, values);
        var company = await Recruitment.CareersSupport.ScalarAsync<Guid>(c, "select company_id from hrm.employments where id = $1", ct, a.Punching);
        var other = await Recruitment.CareersSupport.ScalarAsync<Guid>(c,
            "select id from hrm.employments where company_id = $1 and id <> $2 and status in ('active', 'on_notice') order by employee_no limit 1", ct, company, a.Punching);
        var joined = await Recruitment.CareersSupport.ScalarAsync<DateOnly>(c, "select joining_date from hrm.employments where id = $1", ct, a.Punching);
        var weeks = await Recruitment.CareersSupport.ScalarAsync<long>(c, "select count(distinct week_start) from hrm.timesheets where employment_id = $1", ct, a.Punching);
        var monday = joined.AddDays((7 - (((int)joined.DayOfWeek + 6) % 7)) % 7).AddDays(7 * (int)weeks); // every probe has a week of its own; hours to come may be saved
        var project = Guid.CreateVersion7();
        var tag = "TS" + project.ToString("N")[^10..];
        await Exec("""
            insert into hrm.timesheet_projects (id, company_id, code, name_i18n, is_active, open_to, billable_default, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, jsonb_build_object('en', $3::text), true, 'everyone', true, now(), $4, now(), $4)
            """, project, company, tag, by);
        var markers = new List<string> { project.ToString(), tag };

        async Task<Guid> SheetAsync(int version, Guid? previous, string status)
        {
            var id = Guid.CreateVersion7();
            await Exec("""
                insert into hrm.timesheets (id, company_id, employment_id, week_start, week_end, version_no, previous_id, correction_reason, status, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $3, $4, $5, $6, $7, case when $6 > 1 then 'Probe' end, 'draft', now(), $8, now(), $8)
                """, id, company, a.Punching, monday, monday.AddDays(6), version, previous, by);
            await Exec("""
                insert into hrm.timesheet_entries (id, company_id, timesheet_id, employment_id, work_date, project_id, billable, minutes, note, created_at, created_by, updated_at, updated_by)
                values (gen_random_uuid(), $1, $2, $3, $4, $5, true, 60, $6, now(), $7, now(), $7)
                """, company, id, a.Punching, monday, project, tag, by);
            if (status is "submitted" or "approved")
            {
                await Exec("update hrm.timesheets set status = 'submitted', submitted_at = now() where id = $1", id);
            }

            if (status == "approved")
            {
                await Exec("update hrm.timesheets set status = 'approved', approved_at = now(), approved_by = $2 where id = $1", id, Guid.CreateVersion7());
            }

            markers.Add(id.ToString());
            return id;
        }

        var day = $"{monday:yyyy-MM-dd}";
        switch (endpoint.Method + " " + endpoint.Pattern)
        {
            case "GET " + MyWeeks:
                await SheetAsync(1, null, "draft");
                return ($"/api/hrm/my/timesheets/{day}", null, markers);
            case "PUT " + MyWeeks:
                return ($"/api/hrm/my/timesheets/{day}", Json(new { employmentId = a.Punching, entries = new[] { new { date = day, projectId = project, billable = true, minutes = 60 } } }), markers);
            case "POST " + MyWeeks + "/correction":
                await SheetAsync(1, null, "approved");
                return ($"/api/hrm/my/timesheets/{day}/correction", Json(new { employmentId = a.Punching, reason = "Probe" }), markers);
            case "POST " + MyWeeks + "/give-up":
                await SheetAsync(2, await SheetAsync(1, null, "approved"), "draft");
                return ($"/api/hrm/my/timesheets/{day}/give-up", Json(new { employmentId = a.Punching }), markers);
            case "GET /api/hrm/timesheets":
                await SheetAsync(1, null, "approved");
                return ($"/api/hrm/timesheets?companyId={company}&employmentId={a.Punching}&limit=200", null, markers);
            case "GET /api/hrm/timesheets/{id:guid}":
                return ($"/api/hrm/timesheets/{await SheetAsync(1, null, "submitted")}", null, markers);
            case "GET /api/hrm/timesheet-reports/{code}":
                await SheetAsync(1, null, "approved");
                return ($"/api/hrm/timesheet-reports/entries?companyId={company}&from={day}&to={day}", null, markers);
            case "GET /api/hrm/timesheet-projects/{id:guid}/members":
                return ($"/api/hrm/timesheet-projects/{project}/members", null, markers);
            case "PUT /api/hrm/timesheet-projects/{id:guid}/members":
                return ($"/api/hrm/timesheet-projects/{project}/members", Json(new { employmentIds = new[] { other }, rowVersion = 1 }), markers);
            default:
                throw new InvalidOperationException($"no timesheet material for {endpoint}");
        }
    }
}
