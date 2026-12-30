using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Location;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Trails;

/// <summary>
/// X1 (CR-247, R-3336 to R-3338): a trail lasts as long as its cover. A person who has joined a unit one person assigned alone is recorded while that person has assigned no more people than one person
/// may; whatever takes that away ends the running session at that time, every point is judged by its own time, and the list of a day names whoever was covered on it.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class TrailCoverTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Assignments = TrailRig.Root + "/assignments";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _h = await TrailRig.HarnessAsync(fx);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    internal static async Task<Guid> UnitAsync(AccessHarness h, TrailRig r)
    {
        var unit = Guid.CreateVersion7();
        await h.ExecAsync("""
            insert into org.org_units (id, company_id, code, name_i18n, unit_type_id, created_at, created_by, updated_at, updated_by)
            select $1, company_id, $2, '{"en":"Meter unit","ur":"میٹر یونٹ"}', unit_type_id, now(), created_by, now(), updated_by from org.org_units where id = $3
            """, Ct, unit, "U" + Guid.NewGuid().ToString("N")[..8], r.Org.Place.OrgUnit);
        return unit;
    }

    private async Task MoveAsync(TrailRig r, Guid employment, Guid unit)
    {
        var moved = await _h.PostAsync(r.Org.Hr, $"/api/hrm/employments/{employment}/events", new
        {
            kind = "transfer", reasonCode = "business_need", effectiveDate = TrailRig.Iso(r.Org.Today), assignment = new { orgUnitId = unit },
            rowVersion = await _h.ScalarAsync<long>("select row_version from hrm.employments where id = $1", Ct, employment),
        }, Ct);
        Assert.True((int)moved.Status is 200 or 201, moved.Body);
    }

    private async Task MoveUnitAsync(TrailRig r, Guid unit)
    {
        var moved = await _h.PostAsync(r.Location.Admin, $"/api/org/org-units/{unit}/move", new
        {
            hierarchyId = await _h.ScalarAsync<Guid>("select hierarchy_id from org.org_unit_links where unit_id = $1", Ct, unit), newParentId = r.Org.Place.OrgUnit, effectiveFrom = TrailRig.Iso(r.Org.Today), reason = "TEST reorganisation",
        }, Ct);
        Assert.True(moved.Status == HttpStatusCode.Created, moved.Body);
    }

    private async Task<List<Guid>> CoveredAsync(TrailRig r, DateOnly day) =>
        [.. (await _h.GetAsync(r.Org.Hr, $"{TrailRig.Root}/people?companyId={r.Org.Company}&date={TrailRig.Iso(day)}", Ct)).Json.GetProperty("people").EnumerateArray().Select(p => p.GetProperty("employmentId").GetGuid())];

    /// <summary>
    /// One person may assign two alone. HR assigned a unit of one person with its sections; the employee with the phone has joined it since, or a section of it, accepted the notice and is on shift at
    /// 08:00 of its first day.
    /// </summary>
    private async Task<(TrailRig Rig, Guid Unit, Guid One, Guid Joined)> JoinedAsync(bool section = false)
    {
        var r = await TrailRig.BareAsync(_h);
        await r.RulesAsync(TrailRig.Rules(r.Org.Company));
        await r.NoticeAsync();
        await r.LegalReviewAsync();
        await r.SwitchOnAsync();
        var day = await r.EarliestAsync();
        await r.RosterAsync(r.Location.Employment);
        var unit = await UnitAsync(_h, r);
        var (one, _) = await r.Org.HireAsync(place: (unit, r.Org.Place.Branch));
        var target = r.Named(day, null);
        target.Remove("employmentIds");
        (target["targetKind"], target["orgUnitId"], target["includeSubUnits"]) = ("unit", unit, true);
        await r.AssignAsync(target);
        var kinds = await r.SettingAsync(r.Location.Admin, "hrm.employment_events.approval_kinds", Array.Empty<string>()); // a move is in force when HR enters it
        Assert.True(kinds.Status == HttpStatusCode.Accepted, kinds.Body);
        var changed = await r.ApproveAsync(await _h.UserAsync(Ct, null, "tenant_admin"), kinds.Json.GetProperty("requestId").GetGuid());
        Assert.True(changed.Status == HttpStatusCode.OK, changed.Body);
        var joined = section ? (await r.Org.SectionAsync(unit)).OrgUnit : unit;
        await MoveAsync(r, r.Location.Employment, joined);
        await r.DispatchAsync(fx);
        r.Location.ClockTo(day.DayNumber - r.Location.FirstDay.DayNumber, "08:00");
        await r.DecideAsync("accepted");
        return (r, unit, one, joined);
    }

    [Trait("Requirement", "FR-XM-32")]
    [Theory]
    [InlineData("assignment")]
    [InlineData("number")]
    [InlineData("hire")]
    [InlineData("approved_number")]
    [InlineData("move")]
    [InlineData("leaves")]
    [InlineData("section")]
    public async Task CR_247_R_3336_a_trail_ends_when_its_cover_ends_and_every_point_is_judged_by_its_own_time(string cause)
    {
        var (r, unit, one, joined) = await JoinedAsync(cause == "section");
        var day = r.Org.Today;
        DateTimeOffset Today(string hhmm) => LocationRig.At(day, hhmm);
        void ClockTo(string hhmm) => r.Location.ClockTo(day.DayNumber - r.Location.FirstDay.DayNumber, hhmm);
        var session = await r.CheckInAsync();
        ClockTo("08:20");
        Assert.Equal((1, string.Empty), TrailRig.Verdict(await r.SendAsync(session, [TrailRig.Point(Today("08:10"), LocationRig.North(100m))])));

        ClockTo("09:00");
        switch (cause)
        {
            case "assignment": // a further assignment, approved by a second person and starting only in some days
                var held = await _h.PostAsync(r.Org.Hr, Assignments, r.Named(day.AddDays(5), null, r.Location.ManagerEmployment), Ct);
                Assert.True(held.Status == HttpStatusCode.Accepted, held.Body);
                Assert.Equal("open - 1/1", await r.StateAsync(session)); // asked for, not yet made
                var approved = await r.ApproveAsync(r.Second, held.Json.GetProperty("requestId").GetGuid());
                Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
                break;
            case "number":
                await r.RulesAsync(TrailRig.Rules(r.Org.Company, approvalAbove: 1, basedOn: 1));
                break;
            case "approved_number": // the rules' other change needs a second person, so the lower number comes with their approval
                var asked = await _h.PostAsync(r.Org.Hr, TrailRig.Root + "/policy", TrailRig.Rules(r.Org.Company, retentionDays: 400, approvalAbove: 1, basedOn: 1), Ct);
                Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
                Assert.Equal("open - 1/1", await r.StateAsync(session));
                var rules = await r.ApproveAsync(r.Second, asked.Json.GetProperty("requestId").GetGuid());
                Assert.True(rules.Status == HttpStatusCode.OK, rules.Body);
                break;
            case "hire":
                await r.Org.HireAsync(place: (unit, r.Org.Place.Branch));
                await r.DispatchAsync(fx);
                break;
            case "leaves": // the person themselves moves out of the unit
                await MoveAsync(r, r.Location.Employment, r.Org.Place.OrgUnit);
                await r.DispatchAsync(fx);
                break;
            case "section": // their section moves out of the unit
                await MoveUnitAsync(r, joined);
                await r.DispatchAsync(fx);
                break;
            default:
                await MoveAsync(r, r.Location.ManagerEmployment, unit);
                await r.DispatchAsync(fx);
                break;
        }

        Assert.Equal("assignment_ended 09:00 1/1", await r.StateAsync(session));
        if (cause == "approved_number")
        {
            return; // positions kept for longer ask everybody again: nothing is recorded until the next notice, whoever is covered
        }

        ClockTo("09:20");
        Assert.Equal((1, "outside_session=1"), TrailRig.Verdict(await r.SendAsync(session, [TrailRig.Point(Today("08:40"), LocationRig.North(300m)), TrailRig.Point(Today("09:10"), LocationRig.North(500m))])));
        var mine = await r.MineOnAsync(r.Location.PhoneToken);
        Assert.Equal((System.Text.Json.JsonValueKind.Null, "not_assigned", false), (mine.GetProperty("session").ValueKind, mine.GetProperty("why").GetString(), mine.GetProperty("recorded").GetBoolean()));

        // Who was covered that day stays on its list; the next check-in records nothing, and the people counted when the assignment was made go on.
        Assert.Contains(r.Location.Employment, await CoveredAsync(r, day));
        Assert.Equal(HttpStatusCode.Created, (await r.Location.PunchAsync("out", LocationRig.North(10m))).Status);
        ClockTo("09:40");
        await r.CheckInWithoutTrailAsync();
        r.Location.ClockTo(day.DayNumber - r.Location.FirstDay.DayNumber + 1, "08:00");
        Assert.Equal([one], await CoveredAsync(r, r.Org.Today));
        Assert.Contains(r.Location.Employment, await CoveredAsync(r, day));
    }

    [Trait("Requirement", "FR-XM-32")]
    [Theory]
    [InlineData("hire")]
    [InlineData("leaves")]
    [InlineData("section")]
    public async Task CR_247_R_3336_a_trail_checked_out_of_before_the_change_is_known_ends_at_the_change(string cause)
    {
        var (r, unit, _, joined) = await JoinedAsync(cause == "section");
        var day = r.Org.Today;
        void ClockTo(string hhmm) => r.Location.ClockTo(day.DayNumber - r.Location.FirstDay.DayNumber, hhmm);
        var session = await r.CheckInAsync();
        ClockTo("08:20");
        Assert.Equal((1, string.Empty), TrailRig.Verdict(await r.SendAsync(session, [TrailRig.Point(LocationRig.At(day, "08:10"), LocationRig.North(100m))])));
        ClockTo("09:00");
        await (cause switch
        {
            "hire" => r.Org.HireAsync(place: (unit, r.Org.Place.Branch)),
            "leaves" => MoveAsync(r, r.Location.Employment, r.Org.Place.OrgUnit),
            _ => MoveUnitAsync(r, joined),
        });
        ClockTo("09:20");
        Assert.Equal((1, string.Empty), TrailRig.Verdict(await r.SendAsync(session, [TrailRig.Point(LocationRig.At(day, "09:10"), LocationRig.North(500m))]))); // the change is not known to the trails yet
        Assert.Equal(HttpStatusCode.Created, (await r.Location.PunchAsync("out", LocationRig.North(10m))).Status);
        Assert.Equal("check_out 09:20 2/2", await r.StateAsync(session));

        ClockTo("09:30");
        await r.DispatchAsync(fx);
        Assert.Equal("assignment_ended 09:00 1/1", await r.StateAsync(session));
        Assert.Equal((1, "outside_session=1"), TrailRig.Verdict(await r.SendAsync(session, [TrailRig.Point(LocationRig.At(day, "08:40"), LocationRig.North(300m)), TrailRig.Point(LocationRig.At(day, "09:05"), LocationRig.North(700m))])));
        Assert.Contains(r.Location.Employment, await CoveredAsync(r, day));
    }

    [Trait("Requirement", "FR-XM-32")]
    [Fact]
    public async Task CR_247_R_3336_a_hire_or_a_move_elsewhere_ends_no_trail()
    {
        var (r, _, _, _) = await JoinedAsync();
        var session = await r.CheckInAsync();
        var elsewhere = await UnitAsync(_h, r);
        await r.Org.HireAsync(place: (elsewhere, r.Org.Place.Branch));
        await r.Org.HireAsync();
        await MoveAsync(r, r.Location.ManagerEmployment, elsewhere);
        await MoveUnitAsync(r, (await r.Org.SectionAsync(elsewhere)).OrgUnit);
        await r.DispatchAsync(fx);
        Assert.Equal("open - 0/0", await r.StateAsync(session));
    }

    [Trait("Requirement", "FR-XM-32")]
    [Theory]
    [InlineData("number")]
    [InlineData("assignment")]
    public async Task CR_247_R_3336_a_check_in_that_arrives_late_is_recorded_only_as_far_as_its_cover_went(string cause)
    {
        var (r, _, _, _) = await JoinedAsync();
        var day = r.Org.Today;
        void ClockTo(string hhmm) => r.Location.ClockTo(day.DayNumber - r.Location.FirstDay.DayNumber, hhmm);
        ClockTo("09:00");
        if (cause == "number")
        {
            await r.RulesAsync(TrailRig.Rules(r.Org.Company, approvalAbove: 1, basedOn: 1));
        }
        else
        {
            var held = await _h.PostAsync(r.Org.Hr, Assignments, r.Named(day.AddDays(5), null, r.Location.ManagerEmployment), Ct);
            Assert.True(held.Status == HttpStatusCode.Accepted, held.Body);
            Assert.Equal(HttpStatusCode.OK, (await r.ApproveAsync(r.Second, held.Json.GetProperty("requestId").GetGuid())).Status);
        }

        ClockTo("09:30");
        var punch = await r.Location.PunchAsync("in", LocationRig.North(10m), capturedAt: LocationRig.At(day, "08:05"), offline: true);
        Assert.True(punch.Status == HttpStatusCode.Created, punch.Body);
        Assert.True(punch.Json.TryGetProperty("trail", out var trail), punch.Body);
        var session = trail.GetProperty("sessionId").GetGuid();
        Assert.Equal((LocationRig.At(day, "09:00").UtcDateTime, "assignment_ended"), (await _h.ScalarAsync<DateTime>("select must_close_at from hrm.trail_sessions where id = $1", Ct, session),
            await _h.ScalarAsync<string>("select must_close_reason from hrm.trail_sessions where id = $1", Ct, session)));
        Assert.Equal((1, "outside_session=1"), TrailRig.Verdict(await r.SendAsync(session, [TrailRig.Point(LocationRig.At(day, "08:40"), LocationRig.North(300m)), TrailRig.Point(LocationRig.At(day, "09:10"), LocationRig.North(500m))])));
    }

    [Trait("Requirement", "FR-XM-32")]
    [Fact]
    public async Task CR_247_R_3334_trail_assignments_sent_together_are_counted_one_after_the_other()
    {
        var r = await TrailRig.BareAsync(_h);
        await r.RulesAsync(TrailRig.Rules(r.Org.Company));
        var day = await r.EarliestAsync();
        var people = new List<Guid>();
        for (var i = 0; i < 4; i++)
        {
            people.Add((await r.Org.HireAsync()).Employment);
        }

        var answers = await TogetherAsync(_h, "hrm.trail_assignments:" + r.Org.Company.ToString("D"), [.. people.Select(p => (Func<Task<Answer>>)(() => _h.PostAsync(r.Org.Hr, Assignments, r.Named(day, null, p), Ct)))]);
        Assert.Equal((2, 2), (answers.Count(a => a.Status == HttpStatusCode.Created), answers.Count(a => a.Status == HttpStatusCode.Accepted)));
    }

    /// <summary>
    /// Another session holds what every assignment of the company takes first; the calls all stand there before it lets go, so none can have counted before the others (the state itself, never a pause).
    /// </summary>
    internal static async Task<Answer[]> TogetherAsync(AccessHarness h, string held, IReadOnlyList<Func<Task<Answer>>> calls)
    {
        Task<Answer[]> running;
        await using (var holder = await h.OwnerAsync(null, Ct))
        {
            await using var tx = await holder.BeginTransactionAsync(Ct);
            await AccessHarness.ExecAsync(holder, "select pg_advisory_xact_lock(hashtextextended($1, 0))", Ct, held);
            running = Task.WhenAll(calls.Select(c => c()));
            while (await h.ScalarAsync<long>("""
                select count(*) from pg_locks w where not w.granted and w.locktype = 'advisory' and exists (
                    select 1 from pg_locks g where g.granted and g.locktype = 'advisory' and g.pid = $1 and (g.database, g.classid, g.objid, g.objsubid) = (w.database, w.classid, w.objid, w.objsubid))
                """, Ct, holder.ProcessID) < calls.Count)
            {
                Assert.False(running.IsCompleted, "the calls did not wait for each other");
            }

            await tx.CommitAsync(Ct);
        }

        return await running;
    }

    [Trait("Requirement", "FR-XM-32")]
    [Fact]
    public async Task CR_247_R_3337_an_assignment_without_its_first_people_stored_keeps_those_it_named_then_and_has_them_written_down()
    {
        var (r, _, one, _) = await JoinedAsync();
        await using (var owner = await _h.OwnerAsync(null, Ct))
        {
            await AccessHarness.ExecAsync(owner, "alter table hrm.trail_assignment_members disable trigger user", Ct); // as an assignment of before R-3335 stands in the database
            await AccessHarness.ExecAsync(owner, "delete from hrm.trail_assignment_members where company_id = $1", Ct, r.Org.Company);
            await AccessHarness.ExecAsync(owner, "alter table hrm.trail_assignment_members enable trigger user", Ct);
        }

        async Task<long> KeptAsync() => await _h.ScalarAsync<long>("select count(*) from hrm.trail_assignment_members where company_id = $1 and employment_id = $2", Ct, r.Org.Company, one);
        await r.Org.HireAsync(place: (await _h.ScalarAsync<Guid>("select org_unit_id from hrm.trail_assignments where company_id = $1", Ct, r.Org.Company), r.Org.Place.Branch));
        r.Location.ClockTo(r.Org.Today.DayNumber - r.Location.FirstDay.DayNumber + 1, "08:00");
        Assert.Contains(one, await CoveredAsync(r, r.Org.Today));
        Assert.Equal(0L, await KeptAsync());
        await r.RunJobAsync(fx, "hrm.trail_sessions_close");
        Assert.Equal(1L, await KeptAsync());
        Assert.Contains(one, await CoveredAsync(r, r.Org.Today));
    }
}
