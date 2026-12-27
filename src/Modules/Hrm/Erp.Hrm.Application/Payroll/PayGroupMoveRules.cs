namespace Erp.Hrm.Application.Payroll;

/// <summary>The pay group of an employment over days: from <see cref="From"/> to <see cref="To"/> (exclusive, open when null).</summary>
public sealed record PayGroupSpan(DateOnly From, DateOnly? To, Guid? Group);

/// <summary>Days of an employment a regular or final-settlement run covers (both included), and the run's pay group.</summary>
public sealed record PaidDays(Guid EmploymentId, DateOnly Start, DateOnly End, Guid Group);

/// <summary>
/// Whether an employment may be in another pay group from a day (R-2632; FR-HRM-PAY-01): not on days a run of another group already covers. The new group's run of those days would count the person too, and the
/// database lets nobody be in two such runs for a day, so its calculation would stop for everybody in the group. Pure.
/// </summary>
public static class PayGroupMoveRules
{
    /// <summary>The refusal, and the name of its first possible day in an answer.</summary>
    public const string PaidElsewhere = "errors.hrm.pay.group_paid_elsewhere";

    public const string PossibleFrom = "possibleFrom";

    /// <summary>
    /// The first day the change is possible, or null when it is possible as asked. Only days on which the pay group becomes another one count: a change of anything else is never stopped by it, nor is one to no pay
    /// group, which no run pays.
    /// </summary>
    public static DateOnly? FirstPossible(IReadOnlyList<PayGroupSpan> stored, IReadOnlyList<PayGroupSpan> planned, IReadOnlyList<PaidDays> paid)
    {
        ArgumentNullException.ThrowIfNull(stored);
        ArgumentNullException.ThrowIfNull(planned);
        ArgumentNullException.ThrowIfNull(paid);
        DateOnly? first = null;
        foreach (var plan in planned.Where(p => p.Group is not null))
        {
            foreach (var run in paid.Where(r => r.Group != plan.Group && r.End >= plan.From && (plan.To is null || r.Start < plan.To)))
            {
                var from = run.Start > plan.From ? run.Start : plan.From;
                var last = plan.To is { } end && end <= run.End ? end.AddDays(-1) : run.End;
                foreach (var same in stored.Where(s => s.Group == plan.Group).OrderBy(s => s.From))
                {
                    if (same.From <= from && (same.To is null || same.To > from))
                    {
                        from = same.To ?? last.AddDays(1); // in the group already on these days
                    }
                }

                if (from <= last && (first is null || run.End >= first))
                {
                    first = run.End.AddDays(1);
                }
            }
        }

        return first;
    }
}
