namespace Erp.Hrm.Application.Payroll;

/// <summary>The kinds of loan change an employee may ask for (slice S1.75c, FR-HRM-LON-04).</summary>
public static class LoanChangeKinds
{
    public const string Skip = "skip";
    public const string Restructure = "restructure";
    public const string EarlySettlement = "early_settlement";

    public static IReadOnlyList<string> All { get; } = [Skip, Restructure, EarlySettlement];
}

/// <summary>An installment of a loan that is not yet recovered, as the planner needs it. <c>Used</c> is true when a pay run holds its result line.</summary>
public sealed record OpenInstallment(Guid Id, int Seq, decimal Principal, decimal Interest, string Status, bool Used);

/// <summary>An installment the change creates; the periods are chosen by the caller in order.</summary>
public sealed record NewInstallment(decimal Principal, decimal Interest);

/// <summary>What an approved change does: the installments it replaces (kept as superseded) and the ones it makes; or the key of the reason it cannot be done now.</summary>
public sealed record LoanChangePlan(IReadOnlyList<Guid> Superseded, IReadOnlyList<NewInstallment> Created, string? Problem)
{
    public static LoanChangePlan Refused(string key) => new([], [], key);
}

/// <summary>
/// The plan of a change of a loan's schedule (slice S1.75c item 6, FR-HRM-LON-04). Pure: the open installments in, the replaced and the new ones out. The principal always
/// stays the loan's: what is still to be repaid before equals what is to be repaid after. A skip moves the next installments to the end with their own amounts; a restructure spreads
/// the rest of the principal over a new count by the loan's own method (the caller builds the schedule with <see cref="LoanSchedule"/>); an early settlement makes one installment of
/// the rest of the principal, without interest (R-1532). No number is built in: counts and limits are the loan policy's.
/// </summary>
public static class LoanChangeRules
{
    public const string RunOpen = "errors.hrm.loan.change.run_open";
    public const string Held = "errors.hrm.loan.change.held";
    public const string NothingLeft = "errors.hrm.loan.change.nothing_left";
    public const string SkipTooMany = "errors.hrm.loan.change.skip_too_many";
    public const string NotOffered = "errors.hrm.loan.change.not_offered";
    public const string CountAbove = "errors.hrm.loan.change.count_above";
    public const string CountRequired = "errors.hrm.loan.change.count_required";
    public const string Pending = "errors.hrm.loan.change.pending";

    /// <summary>Whether the policy offers the kind and what the request asks is within it: skips used so far and the new count against the policy's longest repayment.</summary>
    public static string? Offered(LoanPolicyRules rules, string kind, int? skipCount, int skippedBefore, int? newInstallments)
    {
        ArgumentNullException.ThrowIfNull(rules);
        switch (kind)
        {
            case LoanChangeKinds.Skip:
                if (rules.MaxSkips is not { } most || most < 1)
                {
                    return NotOffered;
                }

                if (skipCount is not { } n || n < 1)
                {
                    return CountRequired;
                }

                return skippedBefore + n > most ? SkipTooMany : null;
            case LoanChangeKinds.Restructure:
                if (!rules.AllowRestructure)
                {
                    return NotOffered;
                }

                if (newInstallments is not { } m || m < 1)
                {
                    return CountRequired;
                }

                return m > rules.MaxInstallments ? CountAbove : null;
            case LoanChangeKinds.EarlySettlement:
                return rules.AllowEarlySettlement ? null : NotOffered;
            default:
                return NotOffered;
        }
    }

    /// <summary>The installments a change works on: refused while a calculated run holds one or HR holds one, and when nothing is left.</summary>
    private static (IReadOnlyList<OpenInstallment> Open, string? Problem) Working(IReadOnlyList<OpenInstallment> open)
    {
        ArgumentNullException.ThrowIfNull(open);
        if (open.Count == 0)
        {
            return ([], NothingLeft);
        }

        if (open.Any(i => i.Used))
        {
            return ([], RunOpen);
        }

        return open.Any(i => i.Status == "held") ? ([], Held) : ([.. open.OrderBy(i => i.Seq)], null);
    }

    public static LoanChangePlan Skip(IReadOnlyList<OpenInstallment> open, int count)
    {
        var (rows, problem) = Working(open);
        if (problem is not null)
        {
            return LoanChangePlan.Refused(problem);
        }

        if (count < 1 || count > rows.Count)
        {
            return LoanChangePlan.Refused(SkipTooMany);
        }

        var moved = rows.Take(count).ToList();
        return new LoanChangePlan([.. moved.Select(i => i.Id)], [.. moved.Select(i => new NewInstallment(i.Principal, i.Interest))], null);
    }

    /// <summary>Early settlement: every open installment is replaced by one of the rest of the principal with no interest.</summary>
    public static LoanChangePlan Settle(IReadOnlyList<OpenInstallment> open)
    {
        var (rows, problem) = Working(open);
        return problem is not null
            ? LoanChangePlan.Refused(problem)
            : new LoanChangePlan([.. rows.Select(i => i.Id)], [new NewInstallment(rows.Sum(i => i.Principal), 0m)], null);
    }

    /// <summary>Restructure: every open installment is replaced by the installments <paramref name="schedule"/> gives for the rest of the principal (the caller builds it from <see cref="RemainingPrincipal"/>).</summary>
    public static LoanChangePlan Restructure(IReadOnlyList<OpenInstallment> open, IReadOnlyList<LoanInstallmentPlan> schedule)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        var (rows, problem) = Working(open);
        if (problem is not null)
        {
            return LoanChangePlan.Refused(problem);
        }

        return schedule.Sum(s => s.Principal) != rows.Sum(i => i.Principal)
            ? LoanChangePlan.Refused(NothingLeft)
            : new LoanChangePlan([.. rows.Select(i => i.Id)], [.. schedule.Select(s => new NewInstallment(s.Principal, s.Interest))], null);
    }

    /// <summary>The principal still to be repaid: what a restructure spreads.</summary>
    public static decimal RemainingPrincipal(IReadOnlyList<OpenInstallment> open) => open.Sum(i => i.Principal);
}
