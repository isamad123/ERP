namespace Erp.IntegrationTests.YearCycle;

/// <summary>The checks of the medical claims broken on purpose (G8, CR-236).</summary>
internal static partial class YearProofs
{
    /// <summary>Made when asked for: the months above it stand in another file, and which file is initialised first is not said anywhere.</summary>
    public static IReadOnlyList<Proof> OfMedical =>
    [
        new("10", "a medical claim approved a rupee beyond its yearly limit", "MEDICAL", February, "medical claim of 2032-02-11 approved",
            y => [("update hrm.benefit_claims set amount_approved = amount_approved + 1 where claim_date = '2032-02-11' and company_id = $1", [y.Company])]),
        new("10", "a medical claim paid with the salary that still waits for its payment", "MEDICAL", September, "medical claim finished",
            y => [("update hrm.benefit_claims set status = 'approved', payment_status = 'pending', paid_at = null where claim_date = '2031-09-10' and company_id = $1", [y.Company])]),
        new("10", "a medical claim paid a rupee too much by its payment run", "MEDICAL", April, "medical claims: paid to the person",
            y => [("update hrm.pay_result_lines l set amount = amount + 1 from hrm.pay_results x, hrm.pay_periods p where x.id = l.result_id and p.id = x.pay_period_id and x.employment_id = $1 and p.start_date = $2 and l.component_id = $3", [Id(y, "MEDICAL"), April, y.Components[Parts.Medical].Id])]),
        new("7", "a medical claim that is missing in the journal", "MEDICAL", April, "journal: medical claims approved",
            y => [("delete from itg.accounting_events where source_type = 'hrm.benefit_claim.approved' and event_date between $1 and $2 and company_id = $3", [April, YearScript.MonthEnd(April), y.Company])]),
        new("11", "a medical claim booked with another amount", "the company", September, "tie-out, medical claims approved", y => Booked(y, "hrm.benefit_claim.approved", "YEAR-OPD", September)),
    ];
}
