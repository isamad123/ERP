namespace Erp.IntegrationTests.YearCycle;

/// <summary>What must come of mistakes put right after their month was closed (gap part G7).</summary>
internal sealed partial class YearBook
{
    /// <summary>The month whose payroll is the first one made after a day.</summary>
    private DateOnly MonthPaying(DateOnly on) => _script.Months.FirstOrDefault(m => YearScript.PayrollOn(m) > on);

    /// <summary>
    /// What a day put right gives back: the deductions of the month as they were, less those that stay. A corrected day is no late day any more, so one less counts; a waived day still counts among the late
    /// ones and only its own deduction goes.
    /// </summary>
    private static decimal LateBackOf(LateBack back)
    {
        var late = YearScript.ClockMonth(back.Month).Late.Count;
        var deducted = Math.Max(0, late - TestRules.LateDaysFree);
        var stays = back.Waived ? deducted - (back.LateDay >= TestRules.LateDaysFree ? 1 : 0) : Math.Max(0, late - 1 - TestRules.LateDaysFree);
        return (deducted - stays) * TestRules.LatePerDay;
    }
}
