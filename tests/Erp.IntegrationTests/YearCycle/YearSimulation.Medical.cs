using System.Net;
using Erp.Hrm.Contracts.Payroll;

namespace Erp.IntegrationTests.YearCycle;

/// <summary>The actions of the medical claims (G8, CR-236; FR-HRM-CMP-05): the person sends the bill, HR decides, payroll or a payment run pays.</summary>
internal sealed partial class YearSimulation
{
    private const string BenefitClaims = "/api/hrm/comp/benefit-claims";
    private readonly Dictionary<(string Person, bool ThroughPayroll), Guid> _enrolments = [];
    private readonly Dictionary<(string Person, DateOnly On), Guid> _treatments = [];

    private async Task TreatmentAsync(Story s, Treatment t)
    {
        if (!_enrolments.TryGetValue((s.Key, t.ThroughPayroll), out var enrolment))
        {
            enrolment = await y.CreatedAsync("/api/hrm/comp/benefit-enrollments", new { planId = y.MedicalPlans[t.ThroughPayroll], employmentId = Of(s).Employment, validFrom = Iso(YearScript.First) }, y.SecondHr);
            _enrolments[(s.Key, t.ThroughPayroll)] = enrolment;
        }

        var id = await y.CreatedAsync(BenefitClaims, new { enrollmentId = enrolment, claimDate = Iso(t.On), amountClaimed = t.Billed }, Of(s).User);
        _treatments[(s.Key, t.On)] = id;
        var decided = await y.PostAsync(y.SecondHr, $"{BenefitClaims}/{id}/decide", new { decision = "approve", amountApproved = t.Billed }, Ct);
        if (decided.Status == HttpStatusCode.Conflict)
        {
            // More than the yearly limit leaves: HR approves what the server says is left, with the reason.
            Assert.Contains("over_yearly_limit", decided.Body, StringComparison.Ordinal);
            var left = decided.Json.GetProperty("limit").GetProperty("left").GetDecimal();
            decided = await y.PostAsync(y.SecondHr, $"{BenefitClaims}/{id}/decide", new { decision = "approve", amountApproved = left, reason = "TEST the yearly limit" }, Ct);
        }

        Assert.True(decided.Status == HttpStatusCode.OK, decided.Body);
    }

    private async Task PayTreatmentsAsync(DateOnly month, string name)
    {
        foreach (var (s, t) in y.Script.People.SelectMany(s => s.Treatments.Where(t => !t.ThroughPayroll && t.On >= month && t.On <= YearScript.MonthEnd(month)).Select(t => (s, t))))
        {
            await DoAsync($"{name}: payment run of a medical claim", async () =>
                await FinishAsync(await MakeAsync(month, Runs.Expense, new { kind = PayRunKinds.ExpensePayment, claimIds = new[] { _treatments[(s.Key, t.On)] } }, y.Asker)));
        }
    }
}
