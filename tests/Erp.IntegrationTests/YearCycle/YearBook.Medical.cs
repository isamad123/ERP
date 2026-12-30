namespace Erp.IntegrationTests.YearCycle;

/// <summary>What the book expects of one medical claim: the bill and what the plan pays of it.</summary>
internal sealed record TreatmentFigures(string Person, DateOnly On, bool ThroughPayroll, decimal Billed, decimal Approved);

/// <summary>The book's page on medical claims (G8, CR-236; R-3310, R-3312): the plan that pays with the salary allows a TEST amount per benefit year; the other has no limit.</summary>
internal sealed partial class YearBook
{
    /// <summary>Every medical claim of a person in the order of the treatments, each with what is left of the limit on its day.</summary>
    private static List<TreatmentFigures> TreatmentsOf(Story s)
    {
        var used = new Dictionary<int, decimal>();
        var list = new List<TreatmentFigures>();
        foreach (var t in s.Treatments.OrderBy(t => t.On))
        {
            var approved = t.Billed;
            if (t.ThroughPayroll)
            {
                var year = t.On.Month >= TestRules.MedicalYearStartMonth ? t.On.Year : t.On.Year - 1;
                approved = Math.Min(t.Billed, TestRules.MedicalYearLimit - used.GetValueOrDefault(year));
                used[year] = used.GetValueOrDefault(year) + approved;
            }

            list.Add(new TreatmentFigures(s.Key, t.On, t.ThroughPayroll, t.Billed, approved));
        }

        return list;
    }

    /// <summary>Every medical claim of the treatments of a month.</summary>
    public IReadOnlyList<TreatmentFigures> TreatmentsOf(DateOnly month) => [.. _script.People.SelectMany(TreatmentsOf).Where(t => MonthOf(t.On) == month)];
}
