namespace Erp.IntegrationTests.YearCycle;

/// <summary>The checks of the medical claims (G8, CR-236; FR-HRM-CMP-05, FR-XM-27), parts of check 7 and check 10.</summary>
internal sealed partial class YearInvariants
{
    /// <summary>10: every medical bill of the month stands once, approved as the book says, was paid the way its plan says, and reached the person once.</summary>
    private void MedicalClaims(MonthCheck c, YearFacts f)
    {
        foreach (var s in script.People.Where(p => p.Treatments.Count > 0))
        {
            static string Way(bool throughPayroll) => throughPayroll ? "payroll" : "payment_run";
            var expected = book.TreatmentsOf(c.Month).Where(t => t.Person == s.Key).ToList();
            var stored = f.PartTwo.Treatments.Where(t => t.Person == s.Key && In(t.On, c.Month)).ToList();
            c.Same(s.Key, "medical claims of the month", expected.Count, stored.Count);
            c.SameAll(expected.ToDictionary(t => (t.On, Way: Way(t.ThroughPayroll)), t => t.Approved), stored.GroupBy(t => (t.On, t.Way)).ToDictionary(g => g.Key, g => g.Sum(t => t.Approved)), k => (s.Key, $"medical claim of {k.On:yyyy-MM-dd} approved"));
            c.Same(s.Key, "medical claims: paid to the person", expected.Sum(t => t.Approved), f.Results.Where(r => r.Person == s.Key && r.Month == c.Month && !r.Reversed).SelectMany(r => r.Lines).Where(l => l.Part == Parts.Medical).Sum(l => l.Amount));
            foreach (var claim in stored)
            {
                c.Same(s.Key, "medical claim finished", "paid paid", $"{claim.Status} {claim.Payment}");
            }
        }
    }

    /// <summary>7: each medical claim's own entry, recorded at its approval: once, and with what was approved.</summary>
    private void MedicalJournal(MonthCheck c, YearFacts f, List<StoredEvent> ofMonth) =>
        c.SameAll(book.TreatmentsOf(c.Month).GroupBy(t => t.Person).ToDictionary(g => g.Key, g => g.Sum(t => t.Approved)),
            ofMonth.Where(e => e.Source == "hrm.benefit_claim.approved").GroupBy(e => f.PartTwo.Treatments.FirstOrDefault(t => t.Id == e.SourceId)?.Person ?? "(nobody)").ToDictionary(g => g.Key, g => g.SelectMany(e => e.Facts).Sum(x => x.Amount)),
            k => (k, "journal: medical claims approved"));
}
