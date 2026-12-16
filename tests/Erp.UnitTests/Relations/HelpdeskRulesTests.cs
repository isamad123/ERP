using Erp.Hrm.Application.Relations;

namespace Erp.UnitTests.Relations;

/// <summary>Slice S1.72c (CR-174; FR-HRM-ERL-05): ticket moves, service-level clocks on the company calendar, exact figures and the knowledge-base keyword match.</summary>
public sealed class HelpdeskRulesTests
{
    private static readonly TimeZoneInfo Karachi = TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi");
    private static readonly IReadOnlySet<DayOfWeek> Weekend = new HashSet<DayOfWeek> { DayOfWeek.Saturday, DayOfWeek.Sunday };
    private static readonly IReadOnlySet<DateOnly> None = new HashSet<DateOnly>();

    private static DateTimeOffset Local(int y, int m, int d, int h, int min = 0) =>
        new(TimeZoneInfo.ConvertTimeToUtc(new DateTime(y, m, d, h, min, 0, DateTimeKind.Unspecified), Karachi), TimeSpan.Zero);

    [Theory]
    [InlineData("open", "pending_requester", true)]
    [InlineData("pending_requester", "open", true)]
    [InlineData("open", "resolved", true)]
    [InlineData("resolved", "closed", true)]
    [InlineData("resolved", "open", true)]
    [InlineData("closed", "open", false)]
    [InlineData("merged", "open", false)]
    [InlineData("open", "closed", false)]
    public void FR_HRM_ERL_05_a_ticket_moves_only_along_the_allowed_steps(string from, string to, bool allowed) =>
        Assert.Equal(allowed, HelpdeskTransitions.Allowed(from, to));

    [Fact]
    public void FR_HRM_ERL_05_a_calendar_clock_runs_round_the_clock()
    {
        var friday = Local(2027, 1, 8, 18);
        Assert.Equal(friday.AddHours(24), HelpdeskSla.DueAt(friday, 24, working: false, Karachi, Weekend, None));
    }

    [Fact]
    public void FR_HRM_ERL_05_a_working_clock_stands_still_on_days_off()
    {
        // Friday 8 January 2027, 18:00 local, 24 working hours: six hours of Friday, then Saturday and Sunday stand still, then 18 hours of Monday.
        var friday = Local(2027, 1, 8, 18);
        Assert.Equal(Local(2027, 1, 11, 18), HelpdeskSla.DueAt(friday, 24, working: true, Karachi, Weekend, None));
    }

    [Fact]
    public void FR_HRM_ERL_05_a_holiday_stands_still_like_a_weekend()
    {
        var thursday = Local(2027, 1, 7, 12);
        var holidays = new HashSet<DateOnly> { new(2027, 1, 8) };
        Assert.Equal(Local(2027, 1, 11, 12), HelpdeskSla.DueAt(thursday, 24, working: true, Karachi, Weekend, holidays));
    }

    [Fact]
    public void FR_HRM_ERL_05_a_calendar_of_only_days_off_gives_no_deadline_instead_of_looping()
    {
        var all = Enum.GetValues<DayOfWeek>().ToHashSet();
        Assert.Null(HelpdeskSla.DueAt(Local(2027, 1, 7, 12), 24, working: true, Karachi, all, None));
        Assert.Null(HelpdeskSla.DueAt(Local(2027, 1, 7, 12), 0, working: false, Karachi, Weekend, None));
    }

    [Fact]
    public void FR_HRM_ERL_05_a_deadline_is_missed_when_answered_late_or_still_open_after_it()
    {
        var due = Local(2027, 1, 8, 12);
        Assert.False(HelpdeskSla.Missed(due, due.AddMinutes(-1), due.AddDays(3)));
        Assert.True(HelpdeskSla.Missed(due, due.AddMinutes(1), due.AddDays(3)));
        Assert.False(HelpdeskSla.Missed(due, null, due.AddMinutes(-1)));
        Assert.True(HelpdeskSla.Missed(due, null, due.AddMinutes(1)));
    }

    [Fact]
    public void FR_HRM_ERL_05_figures_are_exact_text_with_four_places()
    {
        Assert.Equal("66.6667", HelpdeskFigures.Rate(2, 3));
        Assert.Equal("100.0000", HelpdeskFigures.Rate(5, 5));
        Assert.Equal("0.0000", HelpdeskFigures.Rate(0, 0));
        Assert.Equal("4.3333", HelpdeskFigures.Average(13, 3));
        Assert.Equal("0-1", HelpdeskFigures.Band(0));
        Assert.Equal("2-3", HelpdeskFigures.Band(3));
        Assert.Equal("4-7", HelpdeskFigures.Band(7));
        Assert.Equal("8+", HelpdeskFigures.Band(40));
    }

    [Fact]
    public void FR_HRM_ERL_05_the_knowledge_base_suggests_by_shared_words_most_helpful_first()
    {
        var found = KbMatch.Suggest("How do I reset my payslip password", new[]
        {
            new KbMatch.Candidate("leave", "Applying for leave", "annual casual", 9),
            new KbMatch.Candidate("slip-b", "Payslip password", null, 1),
            new KbMatch.Candidate("slip-a", "Your payslip", "password reset", 7),
        }, 2);
        Assert.Equal(["slip-a", "slip-b"], found);
        Assert.Empty(KbMatch.Suggest("a an of", new[] { new KbMatch.Candidate("x", "A an of", null, 0) }, 3));
        Assert.Empty(KbMatch.Suggest("payslip", Array.Empty<KbMatch.Candidate>(), 3));
    }
}
