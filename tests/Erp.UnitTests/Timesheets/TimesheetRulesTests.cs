using System.Text.Json;
using Erp.Hrm.Application.Timesheets;
using Erp.Hrm.Contracts.Attendance;

namespace Erp.UnitTests.Timesheets;

/// <summary>The pure rules of project timesheets (slice S1.90, FR-HRM-ATT-22, R-2726 to R-2729, R-2734): the week of a day, every check of the hours entered and the billable share.</summary>
[Trait("Requirement", "FR-HRM-ATT-22")]
public sealed class TimesheetRulesTests
{
    private static readonly DateOnly Monday = new(2026, 12, 21);
    private static readonly Guid Open = Guid.CreateVersion7();
    private static readonly Guid Closed = Guid.CreateVersion7();
    private static readonly Guid NotMine = Guid.CreateVersion7();
    private static readonly Guid Ended = Guid.CreateVersion7();
    private static readonly Guid Task = Guid.CreateVersion7();
    private static readonly Guid ClosedTask = Guid.CreateVersion7();

    private static TimesheetEntryInput E(int day, int? minutes = 60, Guid? project = null, Guid? task = null, bool billable = true, string? note = null) =>
        new(Monday.AddDays(day), project ?? Open, task, billable, minutes, note);

    private static TimesheetFrame Frame(bool submit = false, int? dayLimit = null, int? weekLimit = null, bool correction = false, DateOnly? from = null, DateOnly? to = null, DateOnly? today = null,
        Dictionary<TimesheetPlace, int>? standing = null, Dictionary<DateOnly, int>? approved = null) =>
        new(new TimesheetWeek(Monday, Monday.AddDays(6)), from ?? Monday.AddYears(-1), to, today ?? Monday.AddDays(6), dayLimit, weekLimit, submit, correction,
            new Dictionary<Guid, TimesheetProjectFacts>
            {
                [Open] = new(true, null, null, true, new Dictionary<Guid, bool> { [Task] = true, [ClosedTask] = false }),
                [Closed] = new(false, null, null, true, new Dictionary<Guid, bool>()),
                [NotMine] = new(true, null, null, false, new Dictionary<Guid, bool>()),
                [Ended] = new(true, Monday.AddDays(1), Monday.AddDays(2), true, new Dictionary<Guid, bool>()),
            },
            standing ?? [], approved ?? []);

    private static string Only(IReadOnlyDictionary<string, string[]> errors) => $"{Assert.Single(errors).Key}={errors.Values.Single()[0]}";

    [Theory]
    [InlineData("monday", "2026-12-24", "2026-12-21")]
    [InlineData("sunday", "2026-12-24", "2026-12-20")]
    [InlineData("saturday", "2026-12-26", "2026-12-26")]
    [InlineData("nonsense", "2026-12-27", "2026-12-21")]
    [InlineData(null, "2026-12-21", "2026-12-21")]
    public void FR_HRM_ATT_22_a_week_starts_on_the_companys_first_day_of_the_week(string? setting, string day, string start)
    {
        var week = TimesheetRules.WeekOf(DateOnly.Parse(day, System.Globalization.CultureInfo.InvariantCulture), TimesheetRules.FirstDay(setting), []);
        Assert.Equal((start, 6), (week.Start.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), week.End.DayNumber - week.Start.DayNumber));
    }

    [Fact]
    public void FR_HRM_ATT_22_after_a_change_of_the_first_day_no_day_belongs_to_two_weeks_and_none_is_lost()
    {
        // Any mixture of first days, in any order of opening: every day lies in exactly one week, and asking again gives the same week.
        var random = new Random(20261227);
        for (var round = 0; round < 200; round++)
        {
            var stored = new List<TimesheetWeek>();
            foreach (var day in Enumerable.Range(0, 60).OrderBy(_ => random.Next()).Take(40).Select(n => Monday.AddDays(n)))
            {
                var week = TimesheetRules.WeekOf(day, (DayOfWeek)random.Next(7), stored);
                Assert.True(week.Holds(day) && week.End.DayNumber - week.Start.DayNumber <= 6);
                if (!stored.Contains(week))
                {
                    Assert.DoesNotContain(stored, s => s.Start <= week.End && week.Start <= s.End);
                    stored.Add(week);
                }

                Assert.Equal(week, TimesheetRules.WeekOf(day, (DayOfWeek)random.Next(7), stored));
            }
        }
    }

    [Fact]
    public void FR_HRM_ATT_22_a_whole_week_with_tasks_and_both_billable_marks_is_accepted()
    {
        Assert.Empty(TimesheetRules.Check([E(0), E(0, task: Task), E(0, billable: false), E(1, 1440, Ended), E(4, 1, note: new string('x', 500))], Frame(submit: true)));
    }

    [Fact]
    public void FR_HRM_ATT_22_every_wrong_entry_is_named_at_its_field()
    {
        Assert.Equal($"entries[0].date={TimesheetRules.DayOutside}", Only(TimesheetRules.Check([E(7)], Frame())));
        Assert.Equal($"entries[0].date={TimesheetRules.Required}", Only(TimesheetRules.Check([E(0) with { Date = null }], Frame())));
        Assert.Equal($"entries[0].date={TimesheetRules.DayClosed}", Only(TimesheetRules.Check([E(0)], Frame(from: Monday.AddDays(1)))));
        Assert.Equal($"entries[1].date={TimesheetRules.DayClosed}", Only(TimesheetRules.Check([E(1), E(2)], Frame(to: Monday.AddDays(1)))));
        Assert.Equal($"entries[0].minutes={TimesheetRules.Required}", Only(TimesheetRules.Check([E(0, null)], Frame())));
        Assert.Equal($"entries[0].minutes={TimesheetRules.MinutesInvalid}", Only(TimesheetRules.Check([E(0, 0)], Frame())));
        Assert.Equal($"entries[0].minutes={TimesheetRules.MinutesInvalid}", Only(TimesheetRules.Check([E(0, 1441)], Frame())));
        Assert.Equal($"entries[0].note={TimesheetRules.TextTooLong}", Only(TimesheetRules.Check([E(0, note: new string('x', 501))], Frame())));
        Assert.Equal($"entries[0].projectId={TimesheetRules.ProjectUnknown}", Only(TimesheetRules.Check([E(0, project: Guid.NewGuid())], Frame())));
        Assert.Equal($"entries[0].projectId={TimesheetRules.ProjectClosed}", Only(TimesheetRules.Check([E(0, project: Closed)], Frame())));
        Assert.Equal($"entries[0].projectId={TimesheetRules.ProjectNotYours}", Only(TimesheetRules.Check([E(0, project: NotMine)], Frame())));
        Assert.Equal($"entries[0].projectId={TimesheetRules.ProjectDay}", Only(TimesheetRules.Check([E(0, project: Ended)], Frame())));
        Assert.Equal($"entries[0].projectId={TimesheetRules.ProjectDay}", Only(TimesheetRules.Check([E(3, project: Ended)], Frame())));
        Assert.Equal($"entries[0].taskId={TimesheetRules.TaskUnknown}", Only(TimesheetRules.Check([E(1, project: Ended, task: Task)], Frame())));
        Assert.Equal($"entries[0].taskId={TimesheetRules.TaskClosed}", Only(TimesheetRules.Check([E(0, task: ClosedTask)], Frame())));
        Assert.Equal($"entries[1].projectId={TimesheetRules.Duplicate}", Only(TimesheetRules.Check([E(0), E(0)], Frame())));
        Assert.Equal($"week={TimesheetRules.TooMany}", Only(TimesheetRules.Check([.. Enumerable.Repeat(E(0), 501)], Frame())));
    }

    [Fact]
    public void FR_HRM_ATT_22_limits_apply_only_when_set_and_a_day_never_holds_more_than_24_hours()
    {
        TimesheetEntryInput[] ten = [E(0, 300), E(0, 300, billable: false)];
        Assert.Empty(TimesheetRules.Check(ten, Frame()));
        Assert.Empty(TimesheetRules.Check(ten, Frame(dayLimit: 600, weekLimit: 600)));
        Assert.Equal($"days.2026-12-21={TimesheetRules.DayLimit}", Only(TimesheetRules.Check(ten, Frame(dayLimit: 599))));
        Assert.Equal($"week={TimesheetRules.WeekLimit}", Only(TimesheetRules.Check(ten, Frame(weekLimit: 599))));
        Assert.Equal($"days.2026-12-21={TimesheetRules.DayFull}", Only(TimesheetRules.Check([E(0, 1440), E(0, 1, billable: false)], Frame())));
        Assert.Equal(((int?)null, (int?)480), (TimesheetRules.Limit(0), TimesheetRules.Limit(8)));
    }

    [Fact]
    public void FR_HRM_ATT_22_hours_on_a_day_to_come_may_be_saved_but_not_sent_and_an_empty_week_is_sent_only_as_a_correction()
    {
        Assert.Empty(TimesheetRules.Check([E(3)], Frame(today: Monday.AddDays(2))));
        Assert.Equal($"days.2026-12-24={TimesheetRules.NotYet}", Only(TimesheetRules.Check([E(3)], Frame(submit: true, today: Monday.AddDays(2)))));
        Assert.Empty(TimesheetRules.Check([], Frame()));
        Assert.Equal($"week={TimesheetRules.Empty}", Only(TimesheetRules.Check([], Frame(submit: true))));
        Assert.Empty(TimesheetRules.Check([], Frame(submit: true, correction: true)));
    }

    [Fact]
    public void FR_HRM_ATT_22_hours_that_stand_already_stay_or_shrink_on_a_closed_project_but_never_grow()
    {
        var standing = new Dictionary<TimesheetPlace, int> { [new(Monday, Closed, null)] = 60 };
        Assert.Empty(TimesheetRules.Check([E(0, 60, Closed)], Frame(standing: standing)));
        Assert.Empty(TimesheetRules.Check([E(0, 15, Closed)], Frame(standing: standing)));
        Assert.Equal($"entries[0].projectId={TimesheetRules.ProjectClosed}", Only(TimesheetRules.Check([E(0, 61, Closed)], Frame(standing: standing))));
        Assert.Equal($"entries[0].projectId={TimesheetRules.ProjectClosed}", Only(TimesheetRules.Check([E(1, 60, Closed)], Frame(standing: standing)))); // the same hours on another day are new

        // R-2797: the billable mark of hours that stand may be corrected, in whole or in part, but the two rows together never hold more than stood.
        Assert.Empty(TimesheetRules.Check([E(0, 60, Closed, billable: false)], Frame(standing: standing)));
        Assert.Empty(TimesheetRules.Check([E(0, 40, Closed), E(0, 20, Closed, billable: false)], Frame(standing: standing)));
        Assert.Equal([$"entries[0].projectId={TimesheetRules.ProjectClosed}", $"entries[1].projectId={TimesheetRules.ProjectClosed}"],
            TimesheetRules.Check([E(0, 60, Closed), E(0, 1, Closed, billable: false)], Frame(standing: standing)).Select(e => $"{e.Key}={e.Value[0]}"));
    }

    [Fact]
    public void FR_HRM_ATT_22_R_2797_a_correction_may_shrink_hours_above_a_limit_set_since_but_never_let_them_grow()
    {
        var approved = new Dictionary<DateOnly, int> { [Monday] = 600, [Monday.AddDays(1)] = 60 };
        Assert.Empty(TimesheetRules.Check([E(0, 540), E(1, 60)], Frame(dayLimit: 480, weekLimit: 500, correction: true, approved: approved)));
        Assert.Empty(TimesheetRules.Check([E(0, 600), E(1, 60)], Frame(dayLimit: 480, weekLimit: 500, correction: true, approved: approved)));
        Assert.Equal($"days.2026-12-21={TimesheetRules.DayLimit}", Only(TimesheetRules.Check([E(0, 601)], Frame(dayLimit: 480, correction: true, approved: approved))));
        Assert.Equal($"days.2026-12-22={TimesheetRules.DayLimit}", Only(TimesheetRules.Check([E(1, 481)], Frame(dayLimit: 480, correction: true, approved: approved)))); // each day by itself
        Assert.Equal($"week={TimesheetRules.WeekLimit}", Only(TimesheetRules.Check([E(0, 480), E(1, 181)], Frame(dayLimit: 480, weekLimit: 500, correction: true, approved: approved))));
    }

    [Fact]
    public void FR_HRM_ATT_22_R_2798_an_empty_element_and_a_day_no_week_can_be_worked_out_for_are_refused()
    {
        Assert.Equal($"entries[1]={TimesheetRules.Required}", Only(TimesheetRules.Check([E(0), null], Frame())));
        Assert.Equal([false, true, true, false], new[] { DateOnly.MinValue, new DateOnly(1900, 1, 1), new DateOnly(2199, 12, 31), DateOnly.MaxValue }.Select(TimesheetRules.Known));
    }

    [Fact]
    public void FR_HRM_ATT_22_the_billable_share_and_the_hours_of_a_file_are_exact_decimals()
    {
        Assert.Equal((0.6667m, 0m, null), (TimesheetRules.Share(40, 60), TimesheetRules.Share(0, 60), TimesheetRules.Share(0, 0)));
        Assert.Equal((0.33m, 7.5m), (TimesheetRules.Hours(20), TimesheetRules.Hours(450)));
    }

    [Fact]
    public void FR_HRM_ATT_22_every_key_and_permission_has_an_english_and_an_urdu_text_and_is_declared()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "Erp.sln")))
        {
            root = Path.GetDirectoryName(root)!;
        }

        Dictionary<string, string> Texts(string language) =>
            JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Contracts/Attendance/Localization", $"timesheets.{language}.json")))!;
        var (en, ur) = (Texts("en"), Texts("ur"));
        Assert.All(TimesheetRules.Keys.Concat(TimesheetPermissions.HandWritten.Select(p => "permissions." + p)), k => Assert.True(en.ContainsKey(k) && ur.ContainsKey(k), k));
        var declared = File.ReadAllText(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/permissions.json"));
        Assert.All(TimesheetPermissions.HandWritten, p => Assert.Contains($"\"{p}\"", declared, StringComparison.Ordinal));
    }
}
