using Erp.Hrm.Application.Tasks;

namespace Erp.UnitTests.Tasks;

/// <summary>On which days a repeating task is made (G11; FR-HRM-TFA-08, R-3296, R-3297).</summary>
public sealed class TaskRecurrenceRulesTests
{
    private static DateOnly D(int month, int day) => new(2026, month, day);

    [Trait("Requirement", "FR-HRM-TFA-08")]
    [Fact]
    public void FR_HRM_TFA_08_daily_weekly_and_monthly_days_and_the_end()
    {
        Assert.Equal(D(12, 5), TaskRecurrenceRules.Next("daily", [], null, D(12, 5), null));
        // 2026-12-05 is a Saturday: the next Monday or Thursday is the 7th.
        Assert.Equal(D(12, 7), TaskRecurrenceRules.Next("weekly", [1, 4], null, D(12, 5), null));
        Assert.Equal(D(12, 10), TaskRecurrenceRules.Next("weekly", [1, 4], null, D(12, 8), null));
        Assert.Null(TaskRecurrenceRules.Next("weekly", [], null, D(12, 5), null));
        Assert.Equal(D(12, 31), TaskRecurrenceRules.Next("monthly", [], 31, D(12, 5), null));
        Assert.Equal(new DateOnly(2027, 2, 28), TaskRecurrenceRules.Next("monthly", [], 31, new DateOnly(2027, 2, 1), null)); // a shorter month takes its last day
        Assert.Equal(new DateOnly(2027, 1, 3), TaskRecurrenceRules.Next("monthly", [], 3, D(12, 5), null));
        Assert.Null(TaskRecurrenceRules.Next("daily", [], null, D(12, 5), D(12, 4)));
    }

    [Trait("Requirement", "FR-HRM-TFA-08")]
    [Fact]
    public void FR_HRM_TFA_08_days_missed_while_nothing_ran_are_not_made_up()
    {
        Assert.Equal(D(12, 9), TaskRecurrenceRules.Latest("daily", [], null, D(12, 1), D(12, 9), null));
        Assert.Equal(D(12, 7), TaskRecurrenceRules.Latest("weekly", [1], null, D(11, 30), D(12, 9), null));
        Assert.Equal(D(12, 3), TaskRecurrenceRules.Latest("daily", [], null, D(12, 1), D(12, 9), D(12, 3)));
        Assert.Equal(new TimeOnly(17, 0), TaskRecurrenceRules.Time("17:00"));
        Assert.Null(TaskRecurrenceRules.Time("5 pm"));
    }
}
