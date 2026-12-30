namespace Erp.IntegrationTests.YearCycle;

/// <summary>The checks of claims beside the salary broken on purpose (G29, R-3931).</summary>
internal static partial class YearProofs
{
    public static IReadOnlyList<Proof> OfLeftOut =>
    [
        new("10", "a claim of somebody left out that was lost with the month", "LEFT-OUT", February, "claims: paid to the person",
            y => [("delete from hrm.pay_result_lines l using hrm.pay_results x, hrm.pay_periods p where x.id = l.result_id and p.id = x.pay_period_id and x.employment_id = $1 and p.start_date = $2 and l.component_id = $3", [Id(y, "LEFT-OUT"), February, y.Components[Parts.Claim].Id])]),
        new("10", "one of two claims of a month that still waits for its payment", "TWO-CLAIMS", March, "claim finished",
            y => [("update hrm.expense_claims set status = 'approved', payment_status = 'pending' where employment_id = $1 and approved_total = 2222.50", [Id(y, "TWO-CLAIMS")])]),
    ];
}
