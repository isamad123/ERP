#pragma warning disable CA1861 // literal test data arrays, each used once
using Erp.Hrm.Contracts.Policies;
using Erp.Hrm.Application.Trails;
using Erp.Kernel.Application.Geo;
using Erp.Kernel.Contracts.Geo;

namespace Erp.UnitTests.Trails;

/// <summary>The pure rules of work-time trails (slice S1.81b, CR-199 Part B; R-1930 to R-1941), by hand-worked cases and by thousands of drawn ones.</summary>
[Trait("Requirement", "CR-199")]
public sealed class TrailUnitTests
{
    private static readonly DateTimeOffset Noon = new(2027, 1, 12, 7, 0, 0, TimeSpan.Zero); // 12:00 in Karachi
    private static readonly TimeZoneInfo Karachi = TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi");
    private static readonly TrailRecording Rules = new(5, 20, 100, 60, 600, 30, 30, 15, 15, true, 2, 30, 5);
    private static readonly Dictionary<Guid, IReadOnlySet<Guid>> NoUnits = [];

    private static DateTimeOffset At(double minutes) => Noon.AddMinutes(minutes);

    private static GeoPoint North(decimal metres) => new(Math.Round(24.8607m + (metres / 111_194.93m), 6), 67.0011m);

    private static TrailCapture Point(double minutes, decimal metres = 0m, decimal accuracy = 10m) => new(At(minutes), North(metres), accuracy, false);

    private static TrailBatchFacts Facts(TrailRecording? rules = null, TrailSpan? session = null, int stored = 0, TrailCapture? last = null, bool expired = false) =>
        new(session ?? new TrailSpan(At(0), At(300)), At(400), [new TrailSpan(At(-1000), At(1000))], [new TrailSpan(At(-1000), At(1000))], [new TrailSpan(At(-1000), At(1000))], [], [], rules ?? Rules, stored, last is null ? [] : [last.At], last, expired);

    private static string Of(TrailBatchVerdict v) => v.Stored.Count + ":" + string.Join(",", v.Refused.Select(r => r.Key + "=" + r.Value));

    private static TrailBatchVerdict Judge(TrailBatchFacts facts, params TrailCapture[] points) => TrailPointRules.Judge(points, facts, GeoRules.Distance);

    [Fact]
    public void CR_199_R_1938_each_reason_refuses_and_only_an_allowed_point_is_stored()
    {
        Assert.Equal("1:", Of(Judge(Facts(), Point(10))));
        Assert.Equal("0:future=1", Of(Judge(Facts(session: new TrailSpan(At(0), At(900))), Point(401))));
        Assert.Equal("0:outside_session=2", Of(Judge(Facts(), Point(-1), Point(300)))); // the session's end is not in it
        Assert.Equal("0:not_allowed=1", Of(Judge(Facts() with { Assigned = [new TrailSpan(At(20), At(30))] }, Point(10))));
        Assert.Equal("0:not_allowed=1", Of(Judge(Facts() with { Consented = [] }, Point(10))));
        Assert.Equal("2:off=2", Of(Judge(Facts() with { SwitchedOn = [new TrailSpan(At(0), At(20)), new TrailSpan(At(60), At(1000))] }, Point(10), Point(20, 300m), Point(59, 600m), Point(60, 900m)))); // R-2150: off from 20 to 60
        Assert.Equal("0:break=1", Of(Judge(Facts() with { Breaks = [new TrailSpan(At(5), At(15))] }, Point(10))));
        Assert.Equal("0:pause=1", Of(Judge(Facts() with { Pauses = [new TrailSpan(At(5), At(15))] }, Point(10))));
        Assert.Equal("0:expired=1", Of(Judge(Facts(expired: true), Point(10))));
        Assert.Equal("0:accuracy=1", Of(Judge(Facts(), Point(10, accuracy: 100.01m))));
        Assert.Equal("1:duplicate=1", Of(Judge(Facts(), Point(10), Point(10))));
        Assert.Equal("2:too_soon=1", Of(Judge(Facts(), Point(10), Point(14.9, 500m), Point(15, 900m))));
        Assert.Equal("1:not_moved=1", Of(Judge(Facts(), Point(10), Point(20, 19m))));
        Assert.Equal("0:not_moved=1", Of(Judge(Facts(last: Point(2)), Point(10, 5m))));
        Assert.Equal("1:daily_limit=1", Of(Judge(Facts(stored: 59), Point(10), Point(20, 500m))));
        Assert.Equal("2:", Of(Judge(Facts(Rules with { MinMovementM = 0 }), Point(10), Point(20)))); // no movement rule: standing still counts
    }

    [Fact]
    public void CR_199_R_1938_no_drawn_batch_ever_breaks_the_company_s_rules_whatever_its_order_or_split()
    {
        var random = new Random(81);
        for (var round = 0; round < 3000; round++)
        {
            var rules = Rules with { SampleIntervalMinutes = random.Next(1, 30), MinMovementM = random.Next(0, 3) * 50, MaxPointsPerDay = random.Next(1, 12) };
            var facts = Facts(rules) with
            {
                Breaks = [new TrailSpan(At(50), At(50 + random.Next(0, 60)))], Pauses = [new TrailSpan(At(150), At(150 + random.Next(0, 30)))],
                Consented = [new TrailSpan(At(random.Next(0, 40)), At(random.Next(200, 320)))],
            };
            var points = Enumerable.Range(0, random.Next(1, 40)).Select(_ => Point(random.Next(-20, 420), random.Next(0, 2000), random.Next(1, 130))).ToArray();
            var verdict = Judge(facts, points);
            Assert.Equal(points.Length, verdict.Stored.Count + verdict.Refused.Values.Sum()); // every point is stored or counted
            Assert.True(verdict.Stored.Count <= rules.MaxPointsPerDay);
            Assert.All(verdict.Stored, p => Assert.True(facts.Session.Holds(p.At) && p.At <= facts.ReceivedAt && facts.Consented[0].Holds(p.At) && !facts.Breaks[0].Holds(p.At) && !facts.Pauses[0].Holds(p.At)
                && p.AccuracyM <= rules.AccuracyCeilingM));
            Assert.All(verdict.Stored.Zip(verdict.Stored.Skip(1)), pair => Assert.True(pair.Second.At - pair.First.At >= TimeSpan.FromMinutes(rules.SampleIntervalMinutes)
                && GeoRules.Distance(pair.First.Position, pair.Second.Position) >= rules.MinMovementM));

            // The same points sent again as another batch add nothing.
            var again = Judge(facts with { StoredToday = verdict.Stored.Count, StoredTimes = [.. verdict.Stored.Select(p => p.At)] }, [.. verdict.Stored]);
            Assert.Empty(again.Stored);
        }
    }

    [Fact]
    public void CR_199_R_1939_gaps_are_cut_to_the_session_and_a_pause_that_is_not_allowed_is_only_a_gap()
    {
        var session = new TrailSpan(At(0), At(100));
        var verdict = TrailPointRules.Gaps(
            [new("pause", At(-10), At(10)), new("pause", At(20), At(51)), new("pause", At(60), At(70)), new("pause", At(75), At(80)), new("no_signal", At(90), At(200)), new("battery", At(120), At(130))], session, At(95), Rules, 0);
        Assert.Equal([("pause", At(0), At(10)), ("app_stopped", At(20), At(51)), ("pause", At(60), At(70)), ("app_stopped", At(75), At(80)), ("no_signal", At(90), At(95))], verdict.Stored.Select(g => (g.Kind, g.From, g.To)));
        Assert.Equal((2, 1), (verdict.Refused["pause_not_allowed"], verdict.Refused["outside_session"])); // longer than 30 minutes; the third of two
        Assert.Null(verdict.PermissionLostAt);
        Assert.Equal(At(30), TrailPointRules.Gaps([new("permission_off", At(30), At(31))], session, At(95), Rules, 0).PermissionLostAt);
        Assert.Equal("app_stopped", TrailPointRules.Gaps([new("pause", At(10), At(12))], session, At(95), Rules with { PauseAllowed = false, PausesPerDay = null, PauseMaxMinutes = null }, 0).Stored.Single().Kind);
    }

    [Fact]
    public void CR_199_R_1937_the_session_ends_at_the_first_of_shift_and_grace_daily_minutes_and_assignment()
    {
        var far = At(10_000);
        Assert.Equal(new TrailOpening(true, At(330), "shift_end"), TrailRules.Opening(At(0), "working", false, At(300), Rules, TimeSpan.Zero, far));
        Assert.Equal(new TrailOpening(true, At(600), "daily_limit"), TrailRules.Opening(At(0), "none", false, null, Rules, TimeSpan.Zero, far));
        Assert.Equal(new TrailOpening(true, At(100), "daily_limit"), TrailRules.Opening(At(0), "working", false, At(300), Rules, TimeSpan.FromMinutes(500), far));
        Assert.Equal(new TrailOpening(true, At(200), "assignment_ended"), TrailRules.Opening(At(0), "working", false, At(300), Rules, TimeSpan.Zero, At(200)));
        Assert.False(TrailRules.Opening(At(331), "working", false, At(300), Rules, TimeSpan.Zero, far).Opens);
        Assert.False(TrailRules.Opening(At(0), "working", false, At(300), Rules, TimeSpan.FromMinutes(600), far).Opens);
        Assert.False(TrailRules.Opening(At(0), "working", true, At(300), Rules, TimeSpan.Zero, far).Opens);
        Assert.All(new[] { "weekly_off", "holiday" }, d => Assert.False(TrailRules.Opening(At(0), d, false, null, Rules, TimeSpan.Zero, far).Opens));
    }

    [Fact]
    public void CR_199_R_1941_nobody_else_sees_a_running_session_or_one_inside_its_delay()
    {
        Assert.False(TrailRules.Shown(null, At(100), 15, At(99)));
        Assert.False(TrailRules.Shown(null, At(100), 15, At(114)));
        Assert.True(TrailRules.Shown(null, At(100), 15, At(115))); // forgotten: over at its latest end, whether or not the job has run
        Assert.False(TrailRules.Shown(At(50), At(100), 15, At(64)));
        Assert.True(TrailRules.Shown(At(50), At(100), 15, At(65)));
    }

    [Fact]
    public void CR_199_R_1949_the_line_beside_the_times_is_rounded_and_breaks_at_every_gap()
    {
        var line = TrailPointRules.Line([(At(0), North(0)), (At(5), North(1)), (At(10), North(300)), (At(20), North(600)), (At(30), North(900))], [new TrailSpan(At(12), At(14)), new TrailSpan(At(40), At(50))]);
        Assert.Equal([2, 2], line.Select(s => s.Count)); // the first two points stand still at four decimals
        Assert.All(line.SelectMany(s => s), p => Assert.Equal((Math.Round(p.Latitude, 4), Math.Round(p.Longitude, 4)), (p.Latitude, p.Longitude)));
        Assert.Empty(TrailPointRules.Line([], []));
    }

    [Fact]
    public void CR_199_R_1949_a_route_without_times_is_drawn_again_at_even_distances_and_cannot_be_paired_with_the_times()
    {
        // The reviewer's day (P01): 45 points, one gap. As recorded the line fits the list of times one by one; as shown it does not.
        var random = new Random(1949);
        var (points, metres) = (new List<(DateTimeOffset At, GeoPoint Position)>(), 0);
        for (var i = 0; i < 45; i++)
        {
            points.Add((At(i * 6), North(metres)));
            metres += random.Next(25, 700);
        }

        TrailSpan[] gap = [new(At(122), At(124))];
        var recorded = TrailPointRules.Line(points, gap).SelectMany(s => s).ToList();
        Assert.Equal(45, recorded.Count);
        var route = TrailPointRules.Route(points, gap, GeoRules.Distance);
        Assert.Equal(2, route.Count); // still broken where nothing was recorded
        foreach (var stretch in route)
        {
            var steps = stretch.Zip(stretch.Skip(1), GeoRules.Distance).ToList();
            Assert.All(steps.SkipLast(1), s => Assert.InRange(s, 85m, 115m)); // 100 m, give or take the rounding of about 11 m
            Assert.True(steps[^1] <= 115m);
        }

        var shown = route.SelectMany(s => s).ToList();
        Assert.NotEqual(45, shown.Count);
        var hits = shown.Zip(points).Count(p => GeoRules.Distance(p.First, p.Second.Position) < 20m);
        Assert.True(hits <= 4, $"{hits} of 45 places sit at the same place in the list as their time");
        Assert.Equal((TrailPointRules.Rounded(points[0].Position), TrailPointRules.Rounded(points[^1].Position)), (shown[0], shown[^1])); // where the day began and ended stays
        Assert.Single(TrailPointRules.Route([(At(0), North(0))], [], GeoRules.Distance).Single());
        Assert.Empty(TrailPointRules.Route([], [], GeoRules.Distance));
    }

    [Fact]
    public void CR_199_R_1949_each_role_sees_exactly_its_line_the_narrower_of_then_and_now_and_only_whom_it_reaches()
    {
        TrailViewer manager = new("line_manager", "direct", true, true, true), area = new("area_head", "below", true, false, false), route = new("planner", "below", false, true, false);
        TrailViewer[] all = [manager, area, route];
        static string See(TrailSight s) => string.Join("+", s.Names);
        Assert.Equal("periods+route+times", See(TrailViewerRules.Sight(["line_manager"], 1, all, all)));
        Assert.Equal("", See(TrailViewerRules.Sight(["line_manager"], 2, all, all))); // direct reports only
        Assert.Equal("periods", See(TrailViewerRules.Sight(["area_head"], 1, all, all)));
        Assert.Equal("periods", See(TrailViewerRules.Sight(["area_head"], 3, all, all)));
        Assert.Equal("route", See(TrailViewerRules.Sight(["planner"], 2, all, all)));
        Assert.Equal("", See(TrailViewerRules.Sight(["area_head", "line_manager"], null, all, all))); // not below them
        Assert.Equal("", See(TrailViewerRules.Sight(["somebody"], 1, all, all))); // the permission without a line
        Assert.Equal("", See(TrailViewerRules.Sight([], 1, all, all)));
        Assert.Equal("periods", See(TrailViewerRules.Sight(["area_head", "line_manager"], 2, all, all))); // one role's reach never carries another role's sight

        // Less applies at once; more never reaches back.
        Assert.Equal("periods", See(TrailViewerRules.Sight(["line_manager"], 1, [manager with { Route = false, Times = false }], all)));
        Assert.Equal("route", See(TrailViewerRules.Sight(["planner"], 1, [route with { Periods = true, Times = true }], all)));
        Assert.Equal("", See(TrailViewerRules.Sight(["line_manager"], 2, [manager with { Reach = "below" }], all)));
        Assert.Equal("", See(TrailViewerRules.Sight(["line_manager"], 1, [], all)));
        Assert.Equal("", See(TrailViewerRules.Sight(["line_manager"], 1, all, [])));

        // What is more, what is not.
        Assert.False(TrailViewerRules.ShowsMore(all, all));
        Assert.False(TrailViewerRules.ShowsMore(all, [manager with { Times = false }, route with { Reach = "direct" }]));
        Assert.True(TrailViewerRules.ShowsMore([manager], all));
        Assert.True(TrailViewerRules.ShowsMore([manager], [manager with { Reach = "below" }]));
        Assert.True(TrailViewerRules.ShowsMore([area], [area with { Route = true }]));
        Assert.True(TrailViewerRules.ShowsMore([manager], [manager with { Role = "team_lead" }])); // another role is another audience
        Assert.Equal([new TrailViewer("line_manager", "direct", true, true, true)], TrailViewerRules.Start);

        // The lines as written: each once, known words, something shown, the times never without the route they contain.
        static string? Error(params TrailViewerWrite?[] lines) => TrailViewerRules.Check(lines).Values.FirstOrDefault()?[0]["errors.hrm.trail.viewers.".Length..];
        Assert.Null(Error(new TrailViewerWrite("line_manager", "direct", true, true, true), new TrailViewerWrite("area_head", "below", null, true, null)));
        Assert.Equal("role_unknown", Error(new TrailViewerWrite(" ", "direct", true, true, true)));
        Assert.Equal("role_unknown", Error([null]));
        Assert.Equal("role_twice", Error(new TrailViewerWrite("a", "direct", true, null, null), new TrailViewerWrite("a", "below", true, null, null)));
        Assert.Equal("reach", Error(new TrailViewerWrite("a", "everybody", true, null, null)));
        Assert.Equal("times_need_route", Error(new TrailViewerWrite("a", "direct", true, false, true)));
        Assert.Equal("nothing", Error(new TrailViewerWrite("a", "direct", false, false, false)));
        Assert.Equal("too_many", Error([.. Enumerable.Range(0, 21).Select(i => new TrailViewerWrite("r" + i, "direct", true, null, null))]));
        Assert.All(new[] { "executive", "payroll_officer", "payroll_manager", "payroll_approver", "finance_approver", "auditor" }, r => Assert.True(TrailViewerRules.IsBarred(r, null) && TrailViewerRules.IsBarred("copy", r)));
        Assert.False(TrailViewerRules.IsBarred("line_manager", null));
    }

    [Fact]
    public void CR_199_R_2150_R_2153_the_switch_by_its_changes_and_a_position_only_inside_its_time()
    {
        Assert.Equal([new TrailSpan(At(0), At(10)), new TrailSpan(At(30), DateTimeOffset.MaxValue)], TrailRules.OnSpans([(At(0), true), (At(10), false), (At(20), false), (At(30), true)]));
        Assert.Empty(TrailRules.OnSpans([(At(0), false)]));
        var day = new DateOnly(2027, 1, 12);
        Assert.True(TrailRules.Kept(day, day.AddDays(30), 30, day.AddDays(30))); // its last day
        Assert.False(TrailRules.Kept(day, day.AddDays(30), 60, day.AddDays(31))); // a longer time later never lengthens it
        Assert.False(TrailRules.Kept(day, day.AddDays(30), 5, day.AddDays(6))); // a shorter one counts at once
    }

    [Fact]
    public void CR_199_R_1936_consent_holds_from_its_acceptance_to_the_next_answer_the_next_notice_or_wider_rules()
    {
        (int, DateTimeOffset)[] notices = [(1, At(0)), (2, At(100))];
        Assert.Equal([new TrailSpan(At(10), At(100))], TrailRules.Consent(notices, [(1, "accepted", At(10))], [At(0)]));
        Assert.Equal([new TrailSpan(At(10), At(20)), new TrailSpan(At(30), At(100))], TrailRules.Consent(notices, [(1, "accepted", At(10)), (1, "withdrawn", At(20)), (1, "accepted", At(30))], [At(0)]));
        Assert.Equal([new TrailSpan(At(10), At(60))], TrailRules.Consent(notices, [(1, "accepted", At(10))], [At(60)]));
        Assert.Equal([new TrailSpan(At(110), DateTimeOffset.MaxValue)], TrailRules.Consent(notices, [(1, "declined", At(10)), (2, "accepted", At(110))], [At(60)]));
        Assert.Empty(TrailRules.Consent(notices, [(3, "accepted", At(10))], [At(0)]));
        Assert.Empty(TrailRules.Consent(notices, [], [At(0)]));

        // R-2150: rules widened twice: consent ends at the first time that asked again, not at the last.
        Assert.Equal([new TrailSpan(At(10), At(60)), new TrailSpan(At(110), At(120))], TrailRules.Consent(notices, [(1, "accepted", At(10)), (2, "accepted", At(110))], [At(0), At(60), At(120)]));
    }

    [Fact]
    public void CR_199_R_1932_R_1933_a_version_never_covers_its_maker_its_approver_or_a_protected_person_nobody_approved()
    {
        var (person, maker, approver) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var who = new PolicyAttributes(person, Guid.NewGuid(), "permanent", "active", true, null, null, null, null, default, null);
        TrailVersion Version(Guid? approvedBy) => new(Guid.NewGuid(), null, new HashSet<Guid> { person }, new DateOnly(2027, 1, 11), new DateOnly(2027, 2, 1), null, maker, approvedBy);

        Assert.True(TrailRules.Covers(Version(null), who, Guid.NewGuid(), false, NoUnits));
        Assert.True(TrailRules.Covers(Version(null), who, null, false, NoUnits));
        Assert.False(TrailRules.Covers(Version(null), who, maker, false, NoUnits));
        Assert.False(TrailRules.Covers(Version(approver), who, approver, false, NoUnits));
        Assert.False(TrailRules.Covers(Version(null), who, Guid.NewGuid(), true, NoUnits));
        Assert.True(TrailRules.Covers(Version(approver), who, Guid.NewGuid(), true, NoUnits));
        Assert.False(TrailRules.Covers(Version(approver) with { Members = new HashSet<Guid>() }, who, Guid.NewGuid(), false, NoUnits));

        Assert.True(TrailRules.NeedsSecondPerson(1, null, false));
        Assert.False(TrailRules.NeedsSecondPerson(5, 5, false));
        Assert.True(TrailRules.NeedsSecondPerson(6, 5, false));
        Assert.True(TrailRules.NeedsSecondPerson(1, 5, true));
    }

    [Fact]
    public void CR_199_R_1931_the_first_day_is_the_next_working_day_and_an_end_cuts_at_its_instant()
    {
        var friday = new DateOnly(2027, 1, 15);
        HashSet<DayOfWeek> weekend = [DayOfWeek.Saturday, DayOfWeek.Sunday];
        Assert.Equal(new DateOnly(2027, 1, 18), TrailRules.NextWorkingDay(friday, weekend, new HashSet<DateOnly>()));
        Assert.Equal(new DateOnly(2027, 1, 19), TrailRules.NextWorkingDay(friday, weekend, new HashSet<DateOnly> { new(2027, 1, 18) }));
        Assert.Equal(friday.AddDays(1), TrailRules.NextWorkingDay(friday, Enum.GetValues<DayOfWeek>().ToHashSet(), new HashSet<DateOnly>()));

        var version = new TrailVersion(Guid.NewGuid(), null, new HashSet<Guid>(), new DateOnly(2027, 1, 12), new DateOnly(2027, 1, 14), null, Guid.NewGuid(), null);
        Assert.Equal(new TrailSpan(new(2027, 1, 11, 19, 0, 0, TimeSpan.Zero), new(2027, 1, 13, 19, 0, 0, TimeSpan.Zero)), TrailRules.InForce(version, Karachi));
        Assert.Equal(Noon, TrailRules.InForce(version with { EndedAt = Noon }, Karachi).To);
        Assert.Equal(TrailEffect.Withdraw, TrailRules.EffectOn(new(2027, 1, 20), new(2027, 2, 1), false, new(2027, 1, 20)));
        Assert.Equal(TrailEffect.End, TrailRules.EffectOn(new(2027, 1, 12), new(2027, 2, 1), false, new(2027, 1, 20)));
        Assert.Equal(TrailEffect.None, TrailRules.EffectOn(new(2027, 1, 12), new(2027, 1, 20), false, new(2027, 1, 20)));
    }

    [Fact]
    public void CR_199_R_1911_R_1934_wider_rules_ask_again_and_looser_safeguards_need_a_second_person()
    {
        Assert.True(TrailRules.AsksAgain(null, Rules));
        Assert.False(TrailRules.AsksAgain(Rules, Rules with { RetentionDays = 10, SampleIntervalMinutes = 10, PausesPerDay = 5, DisplayDelayMinutes = 60, ApprovalAbove = 50 }));
        Assert.All(new[]
        {
            Rules with { SampleIntervalMinutes = 4 }, Rules with { MinMovementM = 10 }, Rules with { AccuracyCeilingM = 101 }, Rules with { MaxPointsPerDay = 61 }, Rules with { MaxMinutesPerDay = 601 },
            Rules with { GraceMinutes = 31 }, Rules with { RetentionDays = 31 }, Rules with { BatteryFloorPercent = null }, Rules with { PausesPerDay = 1 }, Rules with { PauseMaxMinutes = 29 },
            Rules with { PauseAllowed = false, PausesPerDay = null, PauseMaxMinutes = null },
        }, wider => Assert.True(TrailRules.AsksAgain(Rules, wider), wider.ToString()));
        Assert.True(TrailRules.AsksAgain(Rules with { DisplayDelayMinutes = 60 }, Rules));

        Assert.False(TrailRules.RulesNeedSecondPerson(null, Rules with { RetentionDays = 365, ApprovalAbove = null }, false));
        Assert.True(TrailRules.RulesNeedSecondPerson(null, Rules with { RetentionDays = 366, ApprovalAbove = null }, false));
        Assert.True(TrailRules.RulesNeedSecondPerson(null, Rules with { ApprovalAbove = 1 }, false));
        Assert.False(TrailRules.RulesNeedSecondPerson(Rules, Rules with { ApprovalAbove = null }, false));
        Assert.True(TrailRules.RulesNeedSecondPerson(Rules, Rules, true));
    }

    [Fact]
    public void CR_199_R_1939_breaks_pair_up_and_an_unfinished_one_runs_to_the_end()
    {
        Assert.Equal([new TrailSpan(At(10), At(20)), new TrailSpan(At(40), At(100))], TrailRules.Breaks([(At(40), true), (At(10), true), (At(20), false), (At(25), false)], At(100)));
        Assert.Empty(TrailRules.Breaks([], At(100)));
    }
}
