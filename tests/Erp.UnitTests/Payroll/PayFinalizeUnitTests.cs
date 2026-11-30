using Erp.Hrm.Application.Payroll;

namespace Erp.UnitTests.Payroll;

/// <summary>
/// The pure rules of slice S1.38b: the totals of the finalized event by component and cost allocation (FR-HRM-PAY-30, FR-XM-27: a component's total equals its lines
/// exactly, the split by shares never loses a fraction of money) and when a run is paid, posted and may close (ruling Q5). Amounts are test values.
/// </summary>
public sealed class PayFinalizeUnitTests
{
    private static readonly Guid Unit = Guid.CreateVersion7();
    private static readonly Guid Sales = Guid.CreateVersion7();
    private static readonly Guid Basic = Guid.CreateVersion7();
    private static readonly Guid Tax = Guid.CreateVersion7();

    private static string Allocation(params string[] shares) =>
        $"{{\"assignmentId\":\"{Guid.CreateVersion7()}\",\"orgUnitId\":\"{Unit}\",\"split\":[{string.Join(',', shares)}]}}";

    [Fact]
    public void FR_HRM_PAY_30_a_split_by_shares_sums_to_the_amount_exactly_and_the_last_share_takes_what_rounding_left()
    {
        var shares = PayAllocationRules.SharesOf(Allocation($"{{\"department\":\"{Sales}\",\"pct\":0.3333}}", "{\"cost_center_ref\":\"CC-9\",\"pct\":0.3333}", $"{{\"department\":\"{Unit}\",\"pct\":0.3334}}"));
        Assert.Equal(3, shares.Count);
        Assert.Equal(new PayAllocationShare(Sales, null, null, 0.3333m), shares[0]);
        Assert.Equal(new PayAllocationShare(Unit, "CC-9", null, 0.3333m), shares[1]); // a cost-centre share keeps the employee's unit as its department
        var parts = PayAllocationRules.Split(100_000.0001m, shares);
        Assert.Equal([33_330.0000m, 33_330.0000m, 33_340.0001m], parts);
        Assert.Equal(100_000.0001m, parts.Sum());

        // A negative amount (a deduction written negative) splits the same way; one share takes all.
        Assert.Equal(-1_000m, PayAllocationRules.Split(-1_000m, shares).Sum());
        Assert.Equal([7.5m], PayAllocationRules.Split(7.5m, [new PayAllocationShare(Unit, null, null, 1m)]));
    }

    [Fact]
    public void FR_HRM_PAY_30_a_line_without_a_usable_split_goes_whole_to_the_employees_unit_and_nothing_is_guessed()
    {
        static void Whole(string allocation, Guid? unit)
        {
            var share = Assert.Single(PayAllocationRules.SharesOf(allocation));
            Assert.Equal(new PayAllocationShare(unit, null, null, 1m), share);
        }

        Whole("{}", null);
        Whole("not json", null);
        Whole(string.Empty, null);
        Whole($"{{\"orgUnitId\":\"{Unit}\"}}", Unit);
        Whole(Allocation("{\"department\":\"x\",\"pct\":0.5}"), Unit); // shares that do not sum to 1
        Whole(Allocation("{\"cost_center_ref\":\"CC\",\"pct\":0}", "{\"cost_center_ref\":\"CC2\",\"pct\":1}"), Unit); // a zero share
        Whole(Allocation("{\"cost_center_ref\":\"CC\"}"), Unit); // no fraction
        Assert.Equal(new PayAllocationShare(Unit, null, "P-7", 1m), Assert.Single(PayAllocationRules.SharesOf(Allocation("{\"pct\":\"1\",\"project\":\"P-7\"}"))));
    }

    [Fact]
    public void FR_HRM_PAY_30_FR_XM_27_totals_by_component_and_cost_allocation_equal_the_lines_and_leave_out_zero()
    {
        var half = Allocation($"{{\"department\":\"{Sales}\",\"pct\":0.5}}", "{\"cost_center_ref\":\"CC-1\",\"pct\":0.5}");
        var whole = Allocation($"{{\"department\":\"{Sales}\",\"pct\":1}}");
        PayAllocatedSum[] sums =
        [
            new(Basic, half, 100_000.0003m),
            new(Basic, whole, 50_000m),
            new(Tax, half, -3_000m),
            new(Tax, whole, 0m),
        ];
        var totals = PayAllocationRules.Totals(sums);
        Assert.Equal(150_000.0003m, totals.Where(t => t.ComponentId == Basic).Sum(t => t.Amount));
        Assert.Equal(-3_000m, totals.Where(t => t.ComponentId == Tax).Sum(t => t.Amount));
        Assert.Equal(100_000.0002m, totals.Single(t => t.ComponentId == Basic && t.CostCenterRef is null && t.DepartmentId == Sales).Amount); // 50,000.0002 + 50,000
        Assert.Equal(50_000.0001m, totals.Single(t => t.ComponentId == Basic && t.CostCenterRef == "CC-1").Amount);
        Assert.DoesNotContain(totals, t => t.Amount == 0m);
        Assert.Equal(totals, PayAllocationRules.Totals(sums.Reverse())); // the order of the database's groups changes nothing
    }

    [Fact]
    public void FR_HRM_PAY_10_a_run_moves_forward_only_and_closes_when_paid_and_posted_or_without_the_journal_setting_paid()
    {
        Assert.Equal(PayCloseRules.Paid, PayCloseRules.AfterPaid("locked"));
        Assert.Equal(PayCloseRules.Posted, PayCloseRules.AfterPaid(PayCloseRules.Posted)); // posted first: stays posted, the log records the payment
        Assert.Equal(PayCloseRules.Posted, PayCloseRules.AfterPosted("locked"));
        Assert.Equal(PayCloseRules.Posted, PayCloseRules.AfterPosted(PayCloseRules.Paid));
        Assert.True(PayCloseRules.Closable(paid: true, posted: true, journalRequired: true));
        Assert.False(PayCloseRules.Closable(paid: true, posted: false, journalRequired: true));
        Assert.True(PayCloseRules.Closable(paid: true, posted: false, journalRequired: false));
        Assert.False(PayCloseRules.Closable(paid: false, posted: true, journalRequired: false));
    }
}
