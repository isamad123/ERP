namespace Erp.IntegrationTests.YearCycle;

/// <summary>A late day whose deduction comes back after its month was closed: which late day of the month (the first is 0), the day it is put right, and whether the day is corrected or its deduction waived.</summary>
internal sealed record LateBack(DateOnly Month, int LateDay, DateOnly On, bool Waived);

/// <summary>
/// Mistakes noticed after a month was paid (gap part G7; R-3760, R-3761, R-3767, R-3768): a salary typed wrong and corrected from its first day, the contributions of the difference, and deductions for
/// lateness given back.
/// </summary>
internal sealed partial class YearScript
{
    public static IEnumerable<Story> Corrections()
    {
        var old = Day(2029, 1, 15);
        yield return new Story("RETYPED", "A raise typed too high and corrected from its first day after two paid months; later a raise entered late, both with fund and social contribution", old,
        [
            Since(old, 68_000m),
            new PayFrom(Day(2031, 9, 1), 97_000m, Day(2031, 8, 25)),
            new PayFrom(Day(2031, 9, 1), 79_000m, Day(2031, 11, 10)) { Corrects = true }, // September and October were paid with 97,000
            new PayFrom(Day(2032, 2, 1), 85_000m, Day(2032, 4, 12)), // February and March were paid with 79,000
        ])
        {
            Contributes = true,
        };
    }

    /// <summary>
    /// CLOCK: October has three late days, one more than is free. Its first late day was a fault of the reader: corrected in November, the third day's deduction comes back. November has four; the deduction
    /// of its last one is waived in December. The corrected day's own month is counted again; the waived day still counts among the late ones.
    /// </summary>
    public static IReadOnlyList<LateBack> GivenBack { get; } = [new(Day(2031, 10, 1), 0, Day(2031, 11, 17), false), new(Day(2031, 11, 1), 3, Day(2031, 12, 15), true)];
}
