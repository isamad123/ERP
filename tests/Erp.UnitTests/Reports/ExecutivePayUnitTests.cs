using Erp.Hrm.Application.Reports;

namespace Erp.UnitTests.Reports;

/// <summary>Which payrolls the pay totals of the executive dashboard add up (slice G33, line A42; FR-HRM-WSP-33).</summary>
[Trait("Requirement", "FR-HRM-WSP-33")]
public sealed class ExecutivePayUnitTests
{
    private static readonly Guid Company = Guid.NewGuid();
    private static readonly Guid Monthly = Guid.NewGuid();
    private static readonly Guid Weekly = Guid.NewGuid();
    private static readonly Guid Old = Guid.NewGuid();

    private static ExecutivePayRun Run(Guid group, string start, string end, int made = 0, Guid? company = null) =>
        new(Guid.NewGuid(), company ?? Company, group, DateOnly.Parse(start, System.Globalization.CultureInfo.InvariantCulture), DateOnly.Parse(end, System.Globalization.CultureInfo.InvariantCulture), "PKR", DateTimeOffset.UnixEpoch.AddDays(made));

    [Fact]
    public void G33_the_newest_finished_run_of_every_pay_group_counts_and_of_two_of_one_month_the_later_made()
    {
        var monthly = Run(Monthly, "2026-11-01", "2026-11-30", 2);
        var weekly = Run(Weekly, "2026-12-07", "2026-12-13");
        var other = Run(Guid.NewGuid(), "2026-09-01", "2026-09-30", company: Guid.NewGuid());
        var runs = ExecutivePayRules.Newest([Run(Monthly, "2026-10-01", "2026-10-31"), Run(Monthly, "2026-11-01", "2026-11-30", 1), monthly, Run(Weekly, "2026-11-30", "2026-12-06"), weekly, other], new HashSet<Guid> { Monthly, Weekly, other.PayGroup });
        Assert.Equal(new[] { monthly, weekly, other }.ToHashSet(), runs.ToHashSet());
    }

    [Fact]
    public void G33_a_pay_group_nobody_belongs_to_any_more_counts_only_in_the_newest_pay_period()
    {
        var monthly = Run(Monthly, "2026-11-01", "2026-11-30");
        var left = Run(Old, "2024-11-01", "2024-11-30");
        Assert.Equal([monthly], ExecutivePayRules.Newest([monthly, left], new HashSet<Guid> { Monthly }));

        var justClosed = Run(Old, "2026-11-16", "2026-11-30"); // everybody moved on 1 December: their November pay is still in the total
        Assert.Equal(2, ExecutivePayRules.Newest([monthly, justClosed], new HashSet<Guid> { Monthly }).Count);
        Assert.Equal([left], ExecutivePayRules.Newest([left], new HashSet<Guid>())); // the only payroll a company ever had
    }

    [Fact]
    public void G33_somebody_who_moved_between_pay_groups_counts_once_with_the_later_payroll()
    {
        var before = Run(Weekly, "2026-11-23", "2026-11-29");
        var after = Run(Monthly, "2026-12-01", "2026-12-31");
        var moved = Guid.NewGuid();
        var stayed = Guid.NewGuid();
        var counted = ExecutivePayRules.OncePerPerson([(Person: moved, In: before), (Person: stayed, In: before), (Person: moved, In: after)], r => r.Person, r => r.In);
        Assert.Equal(new[] { (moved, after), (stayed, before) }.ToHashSet(), counted.ToHashSet());
    }

    [Fact]
    public void G33_a_pay_group_without_a_payroll_is_named_from_the_smallest_group_on_and_a_smaller_one_only_counted()
    {
        var large = new ExecutiveUnpaidGroup(Company, Monthly, 5);
        var (named, smaller) = ExecutivePayRules.Unpaid([large, new(Company, Weekly, 4), new(Company, Old, 0)], 5);
        Assert.Equal([large], named);
        Assert.Equal(1, smaller);
    }
}
