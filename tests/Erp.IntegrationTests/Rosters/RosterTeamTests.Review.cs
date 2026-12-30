#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Policies;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;

namespace Erp.IntegrationTests.Rosters;

/// <summary>
/// The review of gap part G25 (<c>docs/reviews/G25-review.md</c>, R-3807 to R-3816): who joins later, the version of a roster, whoever left the team, approved leave, the notice, days that wait to be worked
/// out again, and the rules no test noticed before.
/// </summary>
public sealed partial class RosterTeamTests
{
    private static int Int(Answer a, string name) => a.Json.GetProperty(name).GetInt32();

    private async Task<string[]> DaysOfAsync(Guid roster, Guid employment, string where) =>
        await _h.ScalarAsync<string[]>($"select coalesce(array_agg(work_date::text order by work_date), array[]::text[]) from hrm.roster_lines where roster_id = $1 and employment_id = $2 and {where}", Ct, roster, employment);

    private async Task<JsonElement[]> FindingsAsync(Guid user, Guid roster) => [.. Ok(await _h.GetAsync(user, $"{Rosters}/{roster}/checks", Ct)).Json.GetProperty("messages").EnumerateArray()];

    private static string Code(JsonElement m) => m.GetProperty("code").GetString()!;

    /// <summary>The person's place from <paramref name="from"/> on: another department or manager.</summary>
    private async Task MoveAsync(Guid employment, DateOnly from, object place)
    {
        await _h.ExecAsync("update hrm.employment_assignments set valid_to = $2 where employment_id = $1", Ct, employment, from);
        await _h.ExecAsync("""
            insert into hrm.employment_assignments select (jsonb_populate_record(a, $3::jsonb || jsonb_build_object('id', gen_random_uuid(), 'valid_from', $2::date, 'valid_to', null))).*
            from hrm.employment_assignments a where a.employment_id = $1
            """, Ct, employment, from, JsonSerializer.Serialize(place));
    }

    private async Task ApprovedLeaveAsync(Guid company, Guid employment, DateOnly from, DateOnly to) =>
        await _h.RowAsync("hrm.leave_requests", company, new Dictionary<string, object?> { ["employment_id"] = employment, ["status"] = "approved", ["start_date"] = from, ["end_date"] = to }, Ct);

    [Trait("Requirement", "FR-HRM-ATT-07")]
    [Fact]
    public async Task G25_R_3807_FR_HRM_ATT_07_a_copied_month_repeats_only_days_that_differ_from_the_persons_rule()
    {
        var t = await TeamAsync();
        var o = t.Org;
        var start = o.Today.AddDays(-30);
        var (policy, _) = await _h.ActivePolicyAsync(o.Hr, o.Company, "shift", new { weeklyOffKind = "fixed", offDays = new[] { 7 } }, start, Ct);
        Ok(await _h.ActivateSetAsync(o.Hr, o.Company, "shift", start, Ct, (policy, 1, [new { attribute = "employee_type", @operator = "in", values = new[] { "permanent" } }])));
        DateOnly April(int day) => new(2031, 4, day);
        var april = await DraftAsync(o.Hr, o.Company, April(1), April(30), "April");
        Ok(await _h.PostAsync(o.Hr, $"{Rosters}/{april}/assign", new { shiftId = t.Shift, employmentIds = new[] { t.First } }, Ct));
        Ok(await DaysAsync(o.Hr, april, t.First, "Exchange", (April(9), "weekly_off", null), (April(24), "weekly_off", null))); // a Wednesday and a Thursday, set by hand
        Ok(await PublishAsync(o.Hr, april));
        Ok(await _h.PostAsync(o.Hr, $"{Rosters}/{april}/assign", new { shiftId = t.Shift, employmentIds = new[] { t.Second }, reason = "Joined the team" }, Ct));
        Assert.Equal(30, (await DaysOfAsync(april, t.Second, "reason = 'Joined the team'")).Length);

        // In May the person who came later has the Sundays off like everybody else, and the reason of April stays in April.
        var may = Ok(await _h.PostAsync(o.Hr, $"{Rosters}/{april}/copy-forward", new { }, Ct), HttpStatusCode.Created).Json.GetProperty("id").GetGuid();
        string[] sundays = ["2031-05-04", "2031-05-11", "2031-05-18", "2031-05-25"];
        Assert.Equal(sundays, await DaysOfAsync(may, t.Second, "day_type = 'weekly_off'"));
        Assert.Equal((31, 0), ((await DaysOfAsync(may, t.Second, "true")).Length, (await DaysOfAsync(may, t.Second, "reason is not null")).Length));

        // What somebody set by hand is repeated with its reason, once: the 31st takes the plan of the 24th by the rule and without the reason.
        Assert.Equal(sundays.Append("2031-05-09").Append("2031-05-24").Order(), await DaysOfAsync(may, t.First, "day_type = 'weekly_off'"));
        Assert.Equal(["2031-05-09", "2031-05-24"], await DaysOfAsync(may, t.First, "reason = 'Exchange'"));
    }

    [Trait("Requirement", "FR-HRM-ATT-07")]
    [Fact]
    public async Task G25_R_3808_R_3814_FR_HRM_ATT_07_a_group_takes_whoever_belongs_to_it_later_from_that_day_and_tells_the_manager()
    {
        var t = await TeamAsync();
        var o = t.Org;
        var (from, to) = (o.Today.AddDays(-4), o.Today.AddDays(3));
        var roster = await DraftAsync(o.Hr, o.Company, from, to);
        Ok(await _h.PostAsync(o.Hr, $"{Rosters}/{roster}/assign", new { shiftId = t.Shift, employmentIds = new[] { t.First } }, Ct));
        Ok(await PublishAsync(o.Hr, roster));
        var (joiner, _) = await o.HireAsync("employee", t.Manager);
        await _h.ExecAsync("update hrm.employments set joining_date = $2 where id = $1", Ct, joiner, o.Today);
        await _h.ExecAsync("update hrm.employment_assignments set valid_from = $2 where employment_id = $1", Ct, joiner, o.Today);

        // "Everyone" on the published roster: the person who joined after its first day is taken, from the first day of work.
        var everyone = Ok(await _h.PostAsync(o.Hr, $"{Rosters}/{roster}/assign", new { shiftId = t.Shift, everyone = true, reason = "Joined the team" }, Ct));
        Assert.Equal(await CountAsync("select count(*) from hrm.employments where company_id = $1 and user_ref is distinct from $2", o.Company, o.Hr), Int(everyone, "people"));
        Assert.Equal(4, Int(everyone, "outsideEmployment"));
        Assert.Equal([Iso(o.Today), Iso(o.Today.AddDays(1)), Iso(o.Today.AddDays(2)), Iso(to)], await DaysOfAsync(roster, joiner, "true"));

        // The line manager had nothing to do with the person on the first day of the roster and is told all the same.
        Assert.Equal(t.ManagerUser.ToString(), await _h.ScalarAsync<string>(
            "select payload->>'manager_user_id' from hrm.outbox_messages where event_type = 'hrm.roster.published' and aggregate_id = $1 and payload->>'employment_id' = $2", Ct, roster, joiner.ToString()));

        // A department: who comes into a section of it on the third day of the stretch is planned from that day, and the days before are said to be left out.
        var department = await o.SectionAsync();
        var section = await o.SectionAsync(department.OrgUnit);
        var next = await DraftAsync(o.Hr, o.Company, to.AddDays(1), to.AddDays(4), "Department");
        await MoveAsync(t.Second, to.AddDays(3), new { org_unit_id = section.OrgUnit });
        var moved = Ok(await _h.PostAsync(o.Hr, $"{Rosters}/{next}/assign", new { shiftId = t.Shift, orgUnitId = department.OrgUnit }, Ct));
        Assert.Equal((1, 2, 2), (Int(moved, "people"), Int(moved, "created"), Int(moved, "beforeGroup")));
        Assert.Equal([Iso(to.AddDays(3)), Iso(to.AddDays(4))], await DaysOfAsync(next, t.Second, "true"));
        Assert.Equal(0, Int(Ok(await _h.PostAsync(o.Hr, $"{Rosters}/{next}/assign", new { shiftId = t.Shift, orgUnitId = department.OrgUnit, subUnits = false }, Ct)), "people"));
    }

    [Trait("Requirement", "FR-HRM-ATT-07")]
    [Fact]
    public async Task G25_R_3809_FR_HRM_ATT_07_a_roster_is_thrown_away_or_published_only_with_the_days_that_were_read()
    {
        var t = await TeamAsync();
        var (from, to) = (t.Org.Today.AddDays(7), t.Org.Today.AddDays(9));
        const string changed = "errors.data.concurrency_conflict";
        var roster = await DraftAsync(t.ManagerUser, t.Org.Company, from, to);
        var empty = await VersionAsync(roster);

        // HR opened the empty draft; the manager plans it meanwhile: neither throwing away nor publishing goes through with the version read before.
        var assigned = Ok(await _h.PostAsync(t.ManagerUser, $"{Rosters}/{roster}/assign", new { shiftId = t.Shift, everyone = true }, Ct));
        Assert.Equal(await VersionAsync(roster), assigned.Json.GetProperty("rowVersion").GetInt64());
        Assert.Equal((HttpStatusCode.Conflict, changed), await _h.DeleteAsync(t.Org.Hr, $"{Rosters}/{roster}?rowVersion={empty}", Ct) is var gone ? (gone.Status, Title(gone)) : default);
        var planned = await VersionAsync(roster);
        Ok(await DaysAsync(t.ManagerUser, roster, t.First, null, (to, "weekly_off", null)));
        Assert.Equal((HttpStatusCode.Conflict, changed), await _h.PostAsync(t.Org.Hr, $"{Rosters}/{roster}/publish", new { rowVersion = planned }, Ct) is var early ? (early.Status, Title(early)) : default);
        Assert.Equal(6L, await CountAsync("select count(*) from hrm.roster_lines where roster_id = $1 and roster_status = 'draft'", roster));

        // Taking a day out counts as a change; asking for what is there already does not.
        var before = await VersionAsync(roster);
        Ok(await _h.PostAsync(t.ManagerUser, $"{Rosters}/{roster}/assign", new { shiftId = t.Shift, everyone = true }, Ct));
        Assert.Equal(before, await VersionAsync(roster));
        Ok(await _h.PutAsync(t.ManagerUser, $"{Rosters}/{roster}/days", new { changes = new[] { new { employmentId = t.First, workDate = Iso(to), remove = true } } }, Ct));
        Assert.True(await VersionAsync(roster) > before);

        // Giving a shift takes the mark "ready to publish" back, as changing a day does (R-3780).
        Ok(await _h.PostAsync(t.ManagerUser, $"{Rosters}/{roster}/ready", new { rowVersion = await VersionAsync(roster) }, Ct));
        Ok(await _h.PostAsync(t.ManagerUser, $"{Rosters}/{roster}/assign", new { shiftId = t.Shift, everyone = true }, Ct));
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.rosters where id = $1 and ready_at is null and ready_by is null", roster));
        Ok(await PublishAsync(t.Org.Hr, roster));
        var inForce = await VersionAsync(roster);
        Ok(await DaysAsync(t.Org.Hr, roster, t.First, "Swap", (to, "weekly_off", null)));
        Assert.True(await VersionAsync(roster) > inForce);
    }

    [Trait("Requirement", "FR-HRM-ATT-07")]
    [Fact]
    public async Task G25_R_3812_R_3815_R_3816_FR_HRM_ATT_07_the_checks_name_whoever_left_the_team_approved_leave_and_a_day_another_roster_has()
    {
        var t = await TeamAsync();
        var (o, from, to) = (t.Org, t.Org.Today.AddDays(7), t.Org.Today.AddDays(9));
        var inForce = await DraftAsync(o.Hr, o.Company, from, from, "In force");
        Ok(await DaysAsync(o.Hr, inForce, t.First, null, (from, "weekly_off", null)));
        Ok(await PublishAsync(o.Hr, inForce));
        var roster = await DraftAsync(t.ManagerUser, o.Company, from, to);
        Ok(await _h.PostAsync(t.ManagerUser, $"{Rosters}/{roster}/assign", new { shiftId = t.Shift, everyone = true }, Ct));
        await ApprovedLeaveAsync(o.Company, t.First, to.AddDays(-1), to.AddDays(5));
        await _h.ExecAsync("update hrm.employment_assignments set manager_employment_id = (select a.manager_employment_id from hrm.employment_assignments a where a.employment_id = $2 limit 1) where employment_id = $1", Ct, t.Second, t.Outside);

        var answer = Ok(await _h.GetAsync(t.ManagerUser, $"{Rosters}/{roster}/checks", Ct));
        Web.WebAnswers.Same("roster-findings", answer.Json, "code", "severity");
        var found = answer.Json.GetProperty("messages").EnumerateArray().Select(m => (Code(m), m.GetProperty("severity").GetString()!, m.GetProperty("employmentId").GetGuid(), m.GetProperty("date").GetString()!)).ToList();
        Assert.Equal([("not_yours", "error", t.Second, Iso(from)), ("planned_elsewhere", "error", t.First, Iso(from)), ("approved_leave", "warning", t.First, Iso(to.AddDays(-1)))], found);
        Assert.Equal(Iso(to), answer.Json.GetProperty("messages")[2].GetProperty("detail").GetProperty("until").GetString()); // the last day in this roster, not the end of the leave

        // The draft is not handed over with them. Their days cannot be changed any more, only taken out; for HR, who reaches everybody, nothing is wrong with the person.
        Assert.Equal("errors.hrm.roster.checks_failed", Title(await _h.PostAsync(t.ManagerUser, $"{Rosters}/{roster}/ready", new { rowVersion = await VersionAsync(roster) }, Ct)));
        Assert.Equal("errors.hrm.roster.people_unknown", FieldError(await DaysAsync(t.ManagerUser, roster, t.Second, null, (from, "weekly_off", null)), "changes[0].employmentId"));
        Assert.DoesNotContain("not_yours", (await FindingsAsync(o.Hr, roster)).Select(Code));
        Task<Answer> TakeOutAsync(Guid employment, params DateOnly[] days) =>
            _h.PutAsync(t.ManagerUser, $"{Rosters}/{roster}/days", new { changes = days.Select(d => new { employmentId = employment, workDate = Iso(d), remove = true }).ToArray() }, Ct);
        Assert.Equal("errors.hrm.roster.people_unknown", FieldError(await TakeOutAsync(t.Outside, from), "changes[0].employmentId")); // a stranger is not even said to be missing
        Assert.Equal(3, Int(Ok(await TakeOutAsync(t.Second, from, from.AddDays(1), to)), "removed"));
        Assert.Equal(1, Int(Ok(await TakeOutAsync(t.First, from)), "removed"));
        Ok(await _h.PostAsync(t.ManagerUser, $"{Rosters}/{roster}/ready", new { rowVersion = await VersionAsync(roster) }, Ct));

        // Leave is named only to whoever may read it, in the checks and in the answer to a change.
        var planner = await _h.UserAsync(Ct);
        await _h.AssignAsync(planner, await _h.RoleAsync(Ct, ["hrm.rosters.read", "hrm.rosters.update", "hrm.roster_lines.read", "hrm.employments.read"], [("*", "all")]), o.Company, _h.Today.AddDays(-1), null, Ct);
        Assert.Empty(await FindingsAsync(planner, roster));
        Assert.Equal(0, Int(Ok(await DaysAsync(planner, roster, t.First, null, (to, "working", t.Shift))), "onLeave"));
        Assert.Equal(1, Int(Ok(await DaysAsync(t.ManagerUser, roster, t.First, null, (to.AddDays(-2), "working", t.Shift), (to, "weekly_off", null))), "onLeave"));
    }

    [Trait("Requirement", "FR-HRM-ATT-07")]
    [Trait("Requirement", "FR-XM-32")]
    [Fact]
    public async Task G25_FR_HRM_ATT_07_FR_XM_32_reading_more_people_does_not_let_a_manager_plan_them()
    {
        var t = await TeamAsync();
        var reader = await _h.RoleAsync(Ct, ["hrm.employments.read", "hrm.employment_assignments.read"], [("*", "all")]);
        await _h.AssignAsync(t.ManagerUser, reader, t.Org.Company, _h.Today.AddDays(-1), null, Ct);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(t.ManagerUser, $"/api/hrm/employments/{t.Outside}", Ct)).Status);
        var day = t.Org.Today.AddDays(7);
        var roster = await DraftAsync(t.ManagerUser, t.Org.Company, day, day);
        Task<Answer> AssignAsync(object body) => _h.PostAsync(t.ManagerUser, $"{Rosters}/{roster}/assign", body, Ct);
        Assert.Equal("errors.hrm.roster.people_unknown", FieldError(await AssignAsync(new { shiftId = t.Shift, employmentIds = new[] { t.Outside } }), "employmentIds"));
        Assert.Equal("errors.hrm.roster.people_unknown", FieldError(await DaysAsync(t.ManagerUser, roster, t.Outside, null, (day, "working", t.Shift)), "changes[0].employmentId"));
        Assert.Equal(2, Int(Ok(await AssignAsync(new { shiftId = t.Shift, everyone = true })), "people"));
        Assert.Equal(2, Int(Ok(await AssignAsync(new { shiftId = t.Shift, orgUnitId = t.Org.Place.OrgUnit })), "people"));
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.roster_lines where roster_id = $1 and employment_id <> all($2)", roster, new[] { t.First, t.Second }));
    }

    [Trait("Requirement", "FR-HRM-ATT-10")]
    [Trait("Requirement", "FR-HRM-ATT-17")]
    [Trait("Requirement", "FR-XM-26")]
    [Fact]
    public async Task G25_R_3811_FR_HRM_ATT_10_FR_XM_26_a_changed_day_and_the_one_after_it_count_as_open_until_they_are_worked_out_again()
    {
        var t = await TeamAsync();
        var (o, day) = (t.Org, t.Org.Today.AddDays(-3));
        var roster = await DraftAsync(o.Hr, o.Company, day, day.AddDays(1));
        Ok(await DaysAsync(o.Hr, roster, t.First, null, (day, "working", t.Shift), (day.AddDays(1), "working", t.Shift)));
        Ok(await PublishAsync(o.Hr, roster));
        await DispatchUntilAsync(async () => (await ResultAsync(t.First, day.AddDays(1))).Length > 0);
        var period = await _h.ScalarAsync<Guid>("select id from hrm.attendance_periods where pay_group_id = $1 and period_start <= $2 and period_end >= $2", Ct, o.PayGroup, day);
        async Task<int> OpenAsync() => Ok(await _h.GetAsync(o.Hr, $"/api/hrm/attendance/periods/{period}", Ct)).Json.GetProperty("openItems").GetProperty("unprocessedDays").GetInt32();
        Task<long> WaitingAsync() => CountAsync("select count(*) from hrm.outbox_messages where event_type = 'hrm.attendance.days_requeued' and aggregate_id = $1 and published_at is null", t.First);
        await DispatchUntilAsync(async () => await WaitingAsync() == 0);
        var before = await OpenAsync();

        // One day changes: it is asked for with the day after it (a night shift owns punches of the next morning), and the lock would name both as open.
        Ok(await DaysAsync(o.Hr, roster, t.First, "The plan was wrong", (day, "weekly_off", null)));
        Assert.Equal($"{Iso(day)}|{Iso(day.AddDays(1))}|roster_changed", await _h.ScalarAsync<string>(
            "select (payload->>'from') || '|' || (payload->>'to') || '|' || (payload->>'reason') from hrm.outbox_messages where event_type = 'hrm.attendance.days_requeued' and aggregate_id = $1 and published_at is null", Ct, t.First));
        var sameMonth = await CountAsync("select count(*) from hrm.attendance_periods where id = $1 and period_end >= $2", period, day.AddDays(1));
        Assert.Equal(before + 1 + (int)sameMonth, await OpenAsync());
        await DispatchUntilAsync(async () => await WaitingAsync() == 0);
        Assert.Equal((before, "weekly_off"), (await OpenAsync(), await ResultAsync(t.First, day)));
    }

    [Trait("Requirement", "FR-HRM-ATT-07")]
    [Trait("Requirement", "FR-HRM-ATT-28")]
    [Fact]
    public async Task G25_FR_HRM_ATT_07_FR_HRM_ATT_28_the_place_of_a_day_in_a_draft_is_nobodys_plan()
    {
        var t = await TeamAsync();
        var (o, day) = (t.Org, t.Org.Today.AddDays(2));
        var location = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into org.locations (id, company_id, code, name_i18n, branch_id, address, region_code, time_zone, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, '{"en":"Warehouse"}', $4, '{}', 'SD', 'Asia/Karachi', now(), $5, now(), $5)
            """, Ct, location, o.Company, "LOC" + Guid.NewGuid().ToString("N")[..8], o.Place.Branch, BaselineSeed.SystemUserId);
        var site = Ok(await _h.PostAsync(o.Hr, "/api/hrm/attendance/sites", new { companyId = o.Company, locationId = location, kind = "factory" }, Ct), HttpStatusCode.Created).Json.GetProperty("id").GetGuid();
        Ok(await _h.PostAsync(o.Hr, $"/api/hrm/attendance/sites/{site}/fences", new { shape = "circle", center = new { latitude = 24.86m, longitude = 67.0m }, radiusM = 100m }, Ct), HttpStatusCode.Created);
        Ok(await _h.PostAsync(o.Hr, $"/api/hrm/attendance/sites/{site}/activate", new { rowVersion = 1 }, Ct));
        async Task<(string Source, JsonValueKind Place)> PlanAsync()
        {
            var plan = Ok(await _h.GetAsync(t.FirstUser, $"{Planned}?from={Iso(day)}&to={Iso(day)}", Ct)).Json.GetProperty("days")[0];
            return (plan.GetProperty("source").GetString()!, plan.GetProperty("place").ValueKind);
        }

        // A published day without a place, and a draft that would give the same day one: the plan names no place.
        await o.RosterAsync(t.First, t.Shift, day);
        var draft = await DraftAsync(o.Hr, o.Company, day, day, "Draft");
        Ok(await _h.PutAsync(o.Hr, $"{Rosters}/{draft}/days", new { changes = new[] { new { employmentId = t.First, workDate = Iso(day), dayType = "working", shiftId = t.Shift, siteId = site } } }, Ct));
        Assert.Equal(("roster", JsonValueKind.Null), await PlanAsync());
        await _h.ExecAsync("update hrm.roster_lines set site_id = $1 where employment_id = $2 and roster_status = 'published'", Ct, site, t.First);
        Assert.Equal(("roster", JsonValueKind.Object), await PlanAsync());
    }
}
