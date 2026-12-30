#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.Jobs;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.IntegrationTests.Rosters;

/// <summary>
/// Gap part G25 through the real API, access engine, dispatcher and PostgreSQL: line managers with the shipped role plan the roster of their direct team and HR publishes it (FR-HRM-ATT-07, R-3418,
/// R-3780, FR-XM-32); a draft is thrown away and its days taken out (B102); people come onto a published roster (A19); a changed day that is over is worked out again and a locked one is refused (A21,
/// FR-HRM-ATT-10, FR-XM-26); whole months are copied to whole months (B108); everybody reads their own planned shifts, a manager those of the team (B104). Dates are relative to the company's today.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed partial class RosterTeamTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Rosters = "/api/hrm/rosters";
    private const string Planned = "/api/hrm/shifts/planned";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Iso(DateOnly d) => ReportOrg.Iso(d);

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        ReportOrg.AvoidMidnight(_h);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private Task<long> CountAsync(string sql, params object?[] values) => _h.ScalarAsync<long>(sql, Ct, values);

    private Task<long> VersionAsync(Guid roster) => _h.ScalarAsync<long>("select row_version from hrm.rosters where id = $1", Ct, roster);

    private static string Title(Answer a) => a.Json.GetProperty("title").GetString()!;

    private static string FieldError(Answer a, string field) => a.Json.GetProperty("errors").GetProperty(field)[0].GetString()!;

    private static Answer Ok(Answer a, HttpStatusCode status = HttpStatusCode.OK)
    {
        Assert.True(a.Status == status, $"{a.Status}: {a.Body}");
        return a;
    }

    /// <summary>A line manager and a second one, each with the shipped roles of a manager and an employee; two people under the first, one under the second.</summary>
    private sealed record Team(ReportOrg Org, Guid Shift, Guid Manager, Guid ManagerUser, Guid OtherManagerUser, Guid First, Guid FirstUser, Guid Second, Guid Outside);

    private async Task<Team> TeamAsync()
    {
        var o = await ReportOrg.CreateAsync(_h);
        async Task<(Guid Employment, Guid User)> ManagerAsync()
        {
            var made = await o.HireAsync("line_manager");
            await _h.AssignAsync(made.User, await _h.RoleIdAsync("employee", Ct), null, _h.Today.AddDays(-1), null, Ct);
            return made;
        }

        var (manager, managerUser) = await ManagerAsync();
        var (other, otherUser) = await ManagerAsync();
        var (first, firstUser) = await o.HireAsync("employee", manager);
        var (second, _) = await o.HireAsync("employee", manager);
        var (outside, _) = await o.HireAsync("employee", other);
        return new Team(o, await o.ShiftAsync("09:00", "17:00"), manager, managerUser, otherUser, first, firstUser, second, outside);
    }

    private async Task<Guid> DraftAsync(Guid user, Guid company, DateOnly from, DateOnly to, string name = "Team week") =>
        Ok(await _h.PostAsync(user, Rosters, new { companyId = company, name, periodStart = Iso(from), periodEnd = Iso(to) }, Ct), HttpStatusCode.Created).Json.GetProperty("id").GetGuid();

    private async Task<Answer> PublishAsync(Guid user, Guid roster) => await _h.PostAsync(user, $"{Rosters}/{roster}/publish", new { rowVersion = await VersionAsync(roster) }, Ct);

    private Task<Answer> DaysAsync(Guid user, Guid roster, Guid employment, string? reason, params (DateOnly Day, string Type, Guid? Shift)[] days) =>
        _h.PutAsync(user, $"{Rosters}/{roster}/days", new { reason, changes = days.Select(d => new { employmentId = employment, workDate = Iso(d.Day), dayType = d.Type, shiftId = d.Shift }).ToArray() }, Ct);

    /// <summary>The result that stands for the day; empty while it was never worked out.</summary>
    private Task<string> ResultAsync(Guid employment, DateOnly day) =>
        _h.ScalarAsync<string>("select coalesce((select result from hrm.attendance_days where employment_id = $1 and work_date = $2 and superseded_at is null), '')", Ct, employment, day);

    private async Task DispatchUntilAsync(Func<Task<bool>> done)
    {
        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var dispatcher = rig.Provider().GetRequiredService<EventDispatcher>();
        for (var pass = 0; pass < 60 && !await done(); pass++)
        {
            await dispatcher.DispatchOnceAsync(_h.Code, Ct);
        }

        Assert.True(await done(), "the events of the change were handled");
    }

    [Trait("Requirement", "FR-HRM-ATT-07")]
    [Trait("Requirement", "FR-XM-32")]
    [Fact]
    public async Task G25_FR_HRM_ATT_07_FR_XM_32_a_line_manager_plans_the_direct_team_only_never_themselves_and_HR_publishes()
    {
        var t = await TeamAsync();
        var (from, to) = (t.Org.Today.AddDays(7), t.Org.Today.AddDays(9));
        var roster = await DraftAsync(t.ManagerUser, t.Org.Company, from, to);

        // "Everyone" of the company is the manager's direct team, whatever else the employee's role lets them read; they themselves are left out.
        var everyone = Ok(await _h.PostAsync(t.ManagerUser, $"{Rosters}/{roster}/assign", new { shiftId = t.Shift, everyone = true }, Ct));
        Assert.Equal((2, 6), (everyone.Json.GetProperty("people").GetInt32(), everyone.Json.GetProperty("created").GetInt32()));
        Assert.Equal(2L, await CountAsync("select count(distinct employment_id) from hrm.roster_lines where roster_id = $1 and employment_id = any($2)", roster, new[] { t.First, t.Second }));

        // Nobody outside the team and not themselves, by any of the ways a person gets a day.
        Assert.Equal("errors.hrm.roster.people_unknown", FieldError(await _h.PostAsync(t.ManagerUser, $"{Rosters}/{roster}/assign", new { shiftId = t.Shift, employmentIds = new[] { t.Outside } }, Ct), "employmentIds"));
        Assert.Equal("errors.hrm.roster.people_unknown", FieldError(await DaysAsync(t.ManagerUser, roster, t.Outside, null, (from, "working", t.Shift)), "changes[0].employmentId"));
        Assert.Equal("errors.hrm.roster.own_days", Title(await DaysAsync(t.ManagerUser, roster, t.Manager, null, (from, "weekly_off", null))));
        Assert.Equal("errors.hrm.roster.own_days", Title(await _h.PostAsync(t.ManagerUser, $"{Rosters}/{roster}/assign", new { shiftId = t.Shift, employmentIds = new[] { t.Manager } }, Ct)));

        // The other manager sees neither the roster nor its days, and HR's rosters are not the manager's to see or change.
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(t.OtherManagerUser, $"{Rosters}/{roster}", Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await DaysAsync(t.OtherManagerUser, roster, t.Outside, null, (from, "working", t.Shift))).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.DeleteAsync(t.OtherManagerUser, $"{Rosters}/{roster}?rowVersion={await VersionAsync(roster)}", Ct)).Status);
        var ofHr = await DraftAsync(t.Org.Hr, t.Org.Company, from, to, "HR week");
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(t.ManagerUser, $"{Rosters}/{ofHr}", Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(t.ManagerUser, $"{Rosters}/{ofHr}/assign", new { shiftId = t.Shift, everyone = true }, Ct)).Status);
        var listed = Ok(await _h.GetAsync(t.ManagerUser, $"{Rosters}?companyId={t.Org.Company}", Ct)).Json.GetProperty("items").EnumerateArray().Select(r => r.GetProperty("id").GetGuid());
        Assert.Equal([roster], listed);

        // Ready: HR is told once and sees the mark; a change takes it back; the manager never publishes.
        Assert.Equal(HttpStatusCode.Forbidden, (await PublishAsync(t.ManagerUser, roster)).Status);
        var ready = Ok(await _h.PostAsync(t.ManagerUser, $"{Rosters}/{roster}/ready", new { rowVersion = await VersionAsync(roster) }, Ct));
        Assert.Equal(t.ManagerUser, ready.Json.GetProperty("readyBy").GetGuid());
        Ok(await _h.PostAsync(t.ManagerUser, $"{Rosters}/{roster}/ready", new { rowVersion = await VersionAsync(roster) }, Ct));
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.outbox_messages where event_type = 'hrm.roster.ready' and aggregate_id = $1", roster));
        Ok(await DaysAsync(t.ManagerUser, roster, t.First, null, (to, "weekly_off", null)));
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.rosters where id = $1 and ready_at is not null", roster));
        var published = Ok(await PublishAsync(t.Org.Hr, roster));
        Assert.Equal(2, published.Json.GetProperty("people").GetInt32());

        // Published, it is HR's: the manager reads it and changes nothing.
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(t.ManagerUser, $"{Rosters}/{roster}", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await DaysAsync(t.ManagerUser, roster, t.First, "Swap", (from, "weekly_off", null))).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(t.ManagerUser, $"{Rosters}/{roster}/assign", new { shiftId = t.Shift, everyone = true, reason = "More" }, Ct)).Status);
        Assert.Equal("errors.hrm.roster.not_draft", Title(await _h.PostAsync(t.ManagerUser, $"{Rosters}/{roster}/ready", new { rowVersion = await VersionAsync(roster) }, Ct)));
    }

    [Trait("Requirement", "FR-HRM-ATT-07")]
    [Fact]
    public async Task G25_FR_HRM_ATT_07_each_step_asks_the_right_for_the_roster_in_hand()
    {
        var t = await TeamAsync();
        var roster = await DraftAsync(t.ManagerUser, t.Org.Company, t.Org.Today.AddDays(7), t.Org.Today.AddDays(7));
        Ok(await _h.PostAsync(t.ManagerUser, $"{Rosters}/{roster}/assign", new { shiftId = t.Shift, everyone = true }, Ct));

        var elsewhere = await _h.CompanyAsync(Ct);
        var publisher = await _h.RoleAsync(Ct, ["hrm.rosters.read", "hrm.rosters.publish", "hrm.rosters.amend", "hrm.roster_lines.read", "hrm.employments.read"], [("*", "all")]);
        await _h.AssignAsync(t.ManagerUser, publisher, elsewhere, _h.Today.AddDays(-1), null, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, (await PublishAsync(t.ManagerUser, roster)).Status);
        Ok(await PublishAsync(t.Org.Hr, roster));
        Assert.Equal(HttpStatusCode.Forbidden, (await DaysAsync(t.ManagerUser, roster, t.First, "Swap", (t.Org.Today.AddDays(7), "weekly_off", null))).Status);
    }

    [Trait("Requirement", "FR-HRM-ATT-07")]
    [Fact]
    public async Task G25_FR_HRM_ATT_07_a_draft_is_thrown_away_or_emptied_and_stops_nobody_any_more()
    {
        var t = await TeamAsync();
        var (from, to) = (t.Org.Today.AddDays(14), t.Org.Today.AddDays(16));
        var forgotten = await DraftAsync(t.ManagerUser, t.Org.Company, from, to, "Forgotten");
        Ok(await _h.PostAsync(t.ManagerUser, $"{Rosters}/{forgotten}/assign", new { shiftId = t.Shift, everyone = true }, Ct));
        var wanted = await DraftAsync(t.Org.Hr, t.Org.Company, from, to, "Wanted");
        Ok(await _h.PostAsync(t.Org.Hr, $"{Rosters}/{wanted}/assign", new { shiftId = t.Shift, employmentIds = new[] { t.First } }, Ct));
        Assert.Equal("errors.hrm.roster.checks_failed", Title(await PublishAsync(t.Org.Hr, wanted)));
        var copy = Ok(await _h.PostAsync(t.ManagerUser, $"{Rosters}/{forgotten}/copy-forward", new { }, Ct), HttpStatusCode.Created).Json.GetProperty("id").GetGuid();

        // Days are taken out of a draft for one person; what is left still stands in the way of nobody else.
        var taken = Ok(await _h.PutAsync(t.ManagerUser, $"{Rosters}/{forgotten}/days", new { changes = new[] { from, to }.Select(d => new { employmentId = t.Second, workDate = Iso(d), remove = true }).ToArray() }, Ct));
        Assert.Equal(2, taken.Json.GetProperty("removed").GetInt32());

        // HR throws the manager's draft away, with the version it read; the copy stays and forgets where it came from.
        Assert.Equal("errors.data.concurrency_conflict", Title(await _h.DeleteAsync(t.Org.Hr, $"{Rosters}/{forgotten}?rowVersion=99", Ct)));
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.DeleteAsync(t.Org.Hr, $"{Rosters}/{forgotten}", Ct)).Status);
        Ok(await _h.DeleteAsync(t.Org.Hr, $"{Rosters}/{forgotten}?rowVersion={await VersionAsync(forgotten)}", Ct));
        Assert.Equal(0L, await CountAsync("select (select count(*) from hrm.rosters where id = $1) + (select count(*) from hrm.roster_lines where roster_id = $1)", forgotten));
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.rosters where id = $1 and copied_from_roster_id is null", copy));
        Ok(await PublishAsync(t.Org.Hr, wanted));
        Assert.Equal("errors.hrm.roster.delete_published", Title(await _h.DeleteAsync(t.Org.Hr, $"{Rosters}/{wanted}?rowVersion={await VersionAsync(wanted)}", Ct)));

        // A day off in a draft where the person has a published day is named by the checks, not only refused by the database.
        var late = await DraftAsync(t.Org.Hr, t.Org.Company, from, from, "Late");
        Ok(await DaysAsync(t.Org.Hr, late, t.First, null, (from, "weekly_off", null)));
        var message = Assert.Single(Ok(await _h.GetAsync(t.Org.Hr, $"{Rosters}/{late}/checks", Ct)).Json.GetProperty("messages").EnumerateArray());
        Assert.Equal(("planned_elsewhere", wanted), (message.GetProperty("code").GetString(), message.GetProperty("detail").GetProperty("otherRosterId").GetGuid()));
    }

    [Trait("Requirement", "FR-HRM-ATT-07")]
    [Fact]
    public async Task G25_FR_HRM_ATT_07_somebody_who_joins_later_comes_onto_the_published_roster_with_a_reason()
    {
        var t = await TeamAsync();
        var (from, to) = (t.Org.Today.AddDays(7), t.Org.Today.AddDays(10));
        var roster = await DraftAsync(t.Org.Hr, t.Org.Company, from, to);
        Ok(await _h.PostAsync(t.Org.Hr, $"{Rosters}/{roster}/assign", new { shiftId = t.Shift, employmentIds = new[] { t.First } }, Ct));
        Ok(await PublishAsync(t.Org.Hr, roster));
        var other = await DraftAsync(t.Org.Hr, t.Org.Company, from, from, "Other");
        Ok(await DaysAsync(t.Org.Hr, other, t.Second, null, (from, "working", t.Shift)));
        Ok(await PublishAsync(t.Org.Hr, other));

        Assert.Equal("errors.hrm.roster.reason_required", FieldError(await _h.PostAsync(t.Org.Hr, $"{Rosters}/{roster}/assign", new { shiftId = t.Shift, employmentIds = new[] { t.Second } }, Ct), "reason"));
        var events = await CountAsync("select count(*) from hrm.outbox_messages where event_type = 'hrm.roster.published' and aggregate_id = $1", roster);
        var added = Ok(await _h.PostAsync(t.Org.Hr, $"{Rosters}/{roster}/assign", new { shiftId = t.Shift, employmentIds = new[] { t.First, t.Second }, reason = "Joined the team" }, Ct));
        Assert.Equal((3, 4, 1), (added.Json.GetProperty("created").GetInt32(), added.Json.GetProperty("kept").GetInt32(), added.Json.GetProperty("plannedElsewhere").GetInt32()));
        Assert.Equal(3L, await CountAsync("select count(*) from hrm.roster_lines where roster_id = $1 and employment_id = $2 and roster_status = 'published' and reason = 'Joined the team'", roster, t.Second));

        // Only the person who got days is told, and the notice opens their own shifts from the first day concerned (B104).
        Assert.Equal(events + 1, await CountAsync("select count(*) from hrm.outbox_messages where event_type = 'hrm.roster.published' and aggregate_id = $1", roster));
        Assert.Equal($"/me/shifts/{t.Second}/{Iso(from.AddDays(1))}", await _h.ScalarAsync<string>(
            "select payload->>'link' from hrm.outbox_messages where event_type = 'hrm.roster.published' and aggregate_id = $1 and payload->>'employment_id' = $2", Ct, roster, t.Second.ToString()));
    }

    [Trait("Requirement", "FR-HRM-ATT-07")]
    [Trait("Requirement", "FR-ADM-SEC-05")]
    [Fact]
    public async Task G25_FR_HRM_ATT_07_FR_ADM_SEC_05_a_grade_or_an_extra_field_names_a_group_only_for_a_planner_who_reads_it()
    {
        var t = await TeamAsync();
        var (from, to) = (t.Org.Today.AddDays(7), t.Org.Today.AddDays(7));
        var grade = (Guid)(await _h.RowAsync("hrm.grades", t.Org.Company, null, Ct))["id"]!;
        await _h.ExecAsync("update hrm.employment_assignments set grade_id = $1 where employment_id = $2", Ct, grade, t.First);
        await _h.ExecAsync("""update hrm.employments set custom = '{"line":"north"}' where id = $1""", Ct, t.First);
        string[] permissions = ["hrm.rosters.create", "hrm.rosters.update", "hrm.rosters.read", "hrm.shifts.read", "hrm.employments.read", "hrm.employment_assignments.read"];
        async Task<(int Grade, int Field)> FoundAsync(params (string Resource, string Field, string Access)[] rules)
        {
            var planner = await _h.UserAsync(Ct);
            await _h.AssignAsync(planner, await _h.RoleAsync(Ct, permissions, [("*", "all")], rules), t.Org.Company, _h.Today.AddDays(-1), null, Ct);
            async Task<int> PeopleAsync(object group)
            {
                var roster = await DraftAsync(planner, t.Org.Company, from, to);
                return Ok(await _h.PostAsync(planner, $"{Rosters}/{roster}/assign", group, Ct)).Json.GetProperty("people").GetInt32();
            }

            return (await PeopleAsync(new { shiftId = t.Shift, gradeId = grade }), await PeopleAsync(new { shiftId = t.Shift, customField = new { key = "line", value = "north" } }));
        }

        Assert.Equal((1, 1), await FoundAsync());
        Assert.Equal((0, 1), await FoundAsync(("hrm.employment_assignments", "grade_id", "hidden")));
        Assert.Equal((1, 0), await FoundAsync(("hrm.employments", "custom.line", "hidden")));
    }

    [Trait("Requirement", "FR-HRM-ATT-07")]
    [Trait("Requirement", "FR-HRM-ATT-10")]
    [Trait("Requirement", "FR-XM-26")]
    [Fact]
    public async Task G25_FR_HRM_ATT_10_FR_XM_26_a_changed_day_that_is_over_is_worked_out_again_by_itself_and_a_locked_one_is_refused()
    {
        var t = await TeamAsync();
        var (o, late) = (t.Org, await t.Org.ShiftAsync("11:00", "19:00"));
        var day = o.Today.AddDays(-3);
        var roster = await DraftAsync(o.Hr, o.Company, day, day.AddDays(1));
        Ok(await DaysAsync(o.Hr, roster, t.First, null, (day, "working", t.Shift), (day.AddDays(1), "working", t.Shift)));
        await o.PunchAsync(t.First, (ReportOrg.At(day, "11:00"), "in"), (ReportOrg.At(day, "19:00"), "out"));

        // Published after the days are over: the days get their results without anybody asking for them.
        Ok(await PublishAsync(o.Hr, roster));
        await DispatchUntilAsync(async () => (await ResultAsync(t.First, day.AddDays(1))).Length > 0);
        Assert.Equal(("late", "absent"), (await ResultAsync(t.First, day), await ResultAsync(t.First, day.AddDays(1))));

        // The plan was wrong: with the late shift the person was on time, and the free day is no absence.
        Ok(await DaysAsync(o.Hr, roster, t.First, "The plan was wrong", (day, "working", late), (day.AddDays(1), "weekly_off", null)));
        await DispatchUntilAsync(async () => await ResultAsync(t.First, day.AddDays(1)) == "weekly_off");
        Assert.Equal("present", await ResultAsync(t.First, day));

        // Locked for payroll: refused with the reason, for a changed day and for a new one, and nothing is asked of the engine.
        await _h.ExecAsync("update hrm.attendance_periods set status = 'locked', locked_at = now(), lock_kind = 'manual', locked_by = created_by where pay_group_id = $1", Ct, o.PayGroup);
        var asked = await CountAsync("select count(*) from hrm.outbox_messages where event_type = 'hrm.attendance.days_requeued' and aggregate_id = any($1)", new[] { t.First, t.Second });
        Assert.Equal("errors.hrm.roster.period_locked", FieldError(await DaysAsync(o.Hr, roster, t.First, "Too late", (day, "weekly_off", null)), "changes[0].workDate"));
        Assert.Equal("errors.hrm.roster.period_locked", FieldError(await DaysAsync(o.Hr, roster, t.Second, "Too late", (day, "weekly_off", null)), "changes[0].workDate"));
        var assigned = Ok(await _h.PostAsync(o.Hr, $"{Rosters}/{roster}/assign", new { shiftId = t.Shift, employmentIds = new[] { t.Second }, reason = "Too late" }, Ct));
        Assert.Equal((0, 2), (assigned.Json.GetProperty("created").GetInt32(), assigned.Json.GetProperty("lockedDays").GetInt32()));
        Assert.Equal(asked, await CountAsync("select count(*) from hrm.outbox_messages where event_type = 'hrm.attendance.days_requeued' and aggregate_id = any($1)", new[] { t.First, t.Second }));

        // A draft over a locked day is stopped before it is published, and the checks name the day.
        var second = await DraftAsync(o.Hr, o.Company, day, day);
        Ok(await DaysAsync(o.Hr, second, t.Second, null, (day, "working", t.Shift)));
        var checks = Ok(await _h.GetAsync(o.Hr, $"{Rosters}/{second}/checks", Ct)).Json.GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("code").GetString());
        Assert.Contains("period_locked", checks);
        Assert.Equal("errors.hrm.roster.checks_failed", Title(await PublishAsync(o.Hr, second)));
    }

    [Trait("Requirement", "FR-HRM-ATT-07")]
    [Fact]
    public async Task G25_FR_HRM_ATT_07_a_month_is_copied_to_the_whole_next_month_and_whoever_left_the_team_is_left_out()
    {
        var t = await TeamAsync();
        var from = new DateOnly(2031, 1, 1);
        var january = await DraftAsync(t.ManagerUser, t.Org.Company, from, new DateOnly(2031, 1, 31), "January");
        Ok(await _h.PostAsync(t.ManagerUser, $"{Rosters}/{january}/assign", new { shiftId = t.Shift, everyone = true }, Ct));
        Ok(await DaysAsync(t.ManagerUser, january, t.First, null, (new DateOnly(2031, 1, 24), "weekly_off", null)));

        async Task<(string Start, string End, Guid Id, (int People, int Days) LeftOut)> CopyAsync(Guid roster, object body)
        {
            var copy = Ok(await _h.PostAsync(t.ManagerUser, $"{Rosters}/{roster}/copy-forward", body, Ct), HttpStatusCode.Created).Json;
            return (copy.GetProperty("periodStart").GetString()!, copy.GetProperty("periodEnd").GetString()!, copy.GetProperty("id").GetGuid(),
                (copy.GetProperty("peopleLeftOut").GetInt32(), copy.GetProperty("skipped").GetInt32()));
        }

        var february = await CopyAsync(january, new { });
        Assert.Equal(("2031-02-01", "2031-02-28"), (february.Start, february.End));
        Assert.Equal(56L, await CountAsync("select count(*) from hrm.roster_lines where roster_id = $1", february.Id));

        // February to March: 1 to 28 as they were, 29 to 31 as the 22nd to 24th; the 24th of January was off, so the 24th of February and the 24th and 31st of March are.
        var march = await CopyAsync(february.Id, new { });
        Assert.Equal(("2031-03-01", "2031-03-31"), (march.Start, march.End));
        Assert.Equal(["2031-03-24", "2031-03-31"], await _h.ScalarAsync<string[]>("select array_agg(work_date::text order by work_date) from hrm.roster_lines where roster_id = $1 and employment_id = $2 and day_type = 'weekly_off'", Ct, march.Id, t.First));
        Assert.Equal(62L, await CountAsync("select count(*) from hrm.roster_lines where roster_id = $1", march.Id));

        // The planner names both dates, and the second person has another manager now.
        await _h.ExecAsync("update hrm.employment_assignments set manager_employment_id = (select a.manager_employment_id from hrm.employment_assignments a where a.employment_id = $2 limit 1) where employment_id = $1", Ct, t.Second, t.Outside);
        var part = await CopyAsync(march.Id, new { periodStart = "2031-04-07", periodEnd = "2031-04-11" });
        Assert.Equal(("2031-04-07", "2031-04-11"), (part.Start, part.End));
        Assert.Equal((1, 0), part.LeftOut); // said, not only done (R-3812)
        Assert.Equal([t.First], await _h.ScalarAsync<Guid[]>("select array_agg(distinct employment_id) from hrm.roster_lines where roster_id = $1", Ct, part.Id));
        Assert.Equal("errors.hrm.roster.period_order", FieldError(await _h.PostAsync(t.ManagerUser, $"{Rosters}/{march.Id}/copy-forward", new { periodStart = "2031-04-07", periodEnd = "2031-04-06" }, Ct), "periodEnd"));
        Assert.Equal("errors.hrm.roster.period_too_long", FieldError(await _h.PostAsync(t.ManagerUser, $"{Rosters}/{march.Id}/copy-forward", new { periodStart = "2031-04-01", periodEnd = "2031-08-06" }, Ct), "periodEnd"));
    }

    [Trait("Requirement", "FR-HRM-ATT-07")]
    [Trait("Requirement", "FR-HRM-ATT-16")]
    [Fact]
    public async Task G25_FR_HRM_ATT_07_everybody_reads_their_own_planned_shifts_and_a_manager_those_of_the_team()
    {
        var t = await TeamAsync();
        var (from, to) = (t.Org.Today.AddDays(1), t.Org.Today.AddDays(3));
        var roster = await DraftAsync(t.Org.Hr, t.Org.Company, from, to);
        Ok(await DaysAsync(t.Org.Hr, roster, t.First, null, (from, "working", t.Shift), (from.AddDays(1), "weekly_off", null)));

        // A draft is nobody's plan yet.
        var before = Ok(await _h.GetAsync(t.FirstUser, $"{Planned}?from={Iso(from)}&to={Iso(to)}", Ct)).Json;
        Assert.All(before.GetProperty("days").EnumerateArray(), d => Assert.Equal("none", d.GetProperty("source").GetString()));
        Ok(await PublishAsync(t.Org.Hr, roster));
        var mine = Ok(await _h.GetAsync(t.FirstUser, $"{Planned}?from={Iso(from)}&to={Iso(to)}", Ct)).Json;
        Assert.True(mine.GetProperty("own").GetBoolean());
        Assert.Equal([("working", "roster"), ("weekly_off", "roster"), ("none", "none")], mine.GetProperty("days").EnumerateArray().Select(d => (d.GetProperty("dayType").GetString()!, d.GetProperty("source").GetString()!)));
        Assert.StartsWith("09:00", mine.GetProperty("days")[0].GetProperty("start").GetString(), StringComparison.Ordinal);
        Web.WebAnswers.Same("planned-shifts", mine, "dayType", "source");

        // The manager reads the person of the team and nobody else's; a stretch has an end.
        var ofTeam = Ok(await _h.GetAsync(t.ManagerUser, $"{Planned}?employment={t.First}&from={Iso(from)}&to={Iso(to)}", Ct)).Json;
        Assert.Equal((false, t.First), (ofTeam.GetProperty("own").GetBoolean(), ofTeam.GetProperty("employmentId").GetGuid()));
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(t.ManagerUser, $"{Planned}?employment={t.Outside}", Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(t.FirstUser, $"{Planned}?employment={t.Second}", Ct)).Status);
        Assert.Equal("errors.hrm.shift.planned_range", FieldError(await _h.GetAsync(t.FirstUser, $"{Planned}?from={Iso(from)}&to={Iso(from.AddDays(62))}", Ct), "to"));
        Assert.Equal(28, Ok(await _h.GetAsync(t.FirstUser, Planned, Ct)).Json.GetProperty("days").GetArrayLength());
    }
}
