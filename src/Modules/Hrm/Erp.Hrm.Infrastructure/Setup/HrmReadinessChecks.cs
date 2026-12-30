using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Setup;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Setup;

/// <summary>
/// The readiness checks of human resources and payroll (gap part G16, B83; FR-ADM-ONB-03; R-3847): read-only questions about the company's own records, asked every time the checklist
/// opens and again at go-live. They answer with counts and codes only.
/// </summary>
internal abstract class CompanyCheck(EmploymentApplier applier, IClock clock) : IReadinessCheck
{
    public abstract string Name { get; }

    public async Task<ReadinessResult> CheckAsync(Guid? companyId, CancellationToken cancellationToken) =>
        companyId is { } company
            ? await AskAsync(company, await applier.TodayAsync(company, clock.UtcNow, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false)
            : ReadinessResult.Open("setup.messages.company_needed");

    protected abstract Task<ReadinessResult> AskAsync(Guid companyId, DateOnly today, CancellationToken cancellationToken);
}

internal sealed class PayGroupCheck(HrmDbContext db, EmploymentApplier applier, IClock clock) : CompanyCheck(applier, clock)
{
    public override string Name => "hrm.pay_group";

    protected override async Task<ReadinessResult> AskAsync(Guid companyId, DateOnly today, CancellationToken cancellationToken) =>
        await db.Set<PayGroup>().AsNoTracking().AnyAsync(g => g.CompanyId == companyId && g.IsActive && !g.IsDeleted, cancellationToken).ConfigureAwait(false)
            ? ReadinessResult.Ok
            : ReadinessResult.Open("setup.messages.pay_group_missing");
}

/// <summary>Every active pay group has a pay period that has not ended.</summary>
internal sealed class PayCalendarCheck(HrmDbContext db, EmploymentApplier applier, IClock clock) : CompanyCheck(applier, clock)
{
    public override string Name => "hrm.pay_calendar";

    protected override async Task<ReadinessResult> AskAsync(Guid companyId, DateOnly today, CancellationToken cancellationToken)
    {
        var groups = db.Set<PayGroup>().AsNoTracking().Where(g => g.CompanyId == companyId && g.IsActive && !g.IsDeleted);
        if (!await groups.AnyAsync(cancellationToken).ConfigureAwait(false))
        {
            return ReadinessResult.Open("setup.messages.pay_group_missing");
        }

        var periods = db.Set<PayPeriod>().AsNoTracking();
        var without = await groups.Where(g => !periods.Any(p => p.PayGroupId == g.Id && p.EndDate >= today)).OrderBy(g => g.Code).Select(g => g.Code).ToListAsync(cancellationToken).ConfigureAwait(false);
        return without.Count == 0
            ? ReadinessResult.Ok
            : ReadinessResult.Open("setup.messages.pay_calendar_missing", new Dictionary<string, string> { ["groups"] = string.Join(", ", without) });
    }
}

internal sealed class SalaryStructureCheck(HrmDbContext db, EmploymentApplier applier, IClock clock) : CompanyCheck(applier, clock)
{
    public override string Name => "hrm.salary_structure";

    protected override async Task<ReadinessResult> AskAsync(Guid companyId, DateOnly today, CancellationToken cancellationToken) =>
        await db.Set<SalaryStructure>().AsNoTracking().AnyAsync(s => s.CompanyId == companyId && s.IsActive && !s.IsDeleted, cancellationToken).ConfigureAwait(false)
            ? ReadinessResult.Ok
            : ReadinessResult.Open("setup.messages.salary_structure_missing");
}

/// <summary>Every step of an approval route of human resources that only roles can decide has somebody holding one of them.</summary>
internal sealed class ApproversCheck(IApproverDirectory approvers, EmploymentApplier applier, IClock clock) : CompanyCheck(applier, clock)
{
    public override string Name => "hrm.approvers";

    protected override async Task<ReadinessResult> AskAsync(Guid companyId, DateOnly today, CancellationToken cancellationToken)
    {
        var missing = await approvers.RolesNobodyHoldsAsync("hrm.", companyId, cancellationToken).ConfigureAwait(false);
        return missing.Count == 0
            ? ReadinessResult.Ok
            : ReadinessResult.Open("setup.messages.approvers_missing", new Dictionary<string, string> { ["roles"] = string.Join(", ", missing) });
    }
}

/// <summary>Payroll needs two different people: whoever prepares a run never approves it (FR-XM-32).</summary>
internal sealed class PayrollSecondPersonCheck(IApproverDirectory approvers, EmploymentApplier applier, IClock clock) : CompanyCheck(applier, clock)
{
    private static readonly string[] Approving = ["payroll_approver", "payroll_manager"];
    private static readonly string[] Payroll = ["payroll_officer", "payroll_approver", "payroll_manager"];

    public override string Name => "hrm.payroll_second_person";

    protected override async Task<ReadinessResult> AskAsync(Guid companyId, DateOnly today, CancellationToken cancellationToken) =>
        await approvers.PeopleHoldingAsync(Approving, companyId, cancellationToken).ConfigureAwait(false) > 0
        && await approvers.PeopleHoldingAsync(Payroll, companyId, cancellationToken).ConfigureAwait(false) > 1
            ? ReadinessResult.Ok
            : ReadinessResult.Open("setup.messages.payroll_second_person_missing");
}

/// <summary>Leave can be asked for: the company has a leave type in use and a leave policy in force today.</summary>
internal sealed class LeaveCheck(HrmDbContext db, EmploymentApplier applier, IClock clock) : CompanyCheck(applier, clock)
{
    public override string Name => "hrm.leave";

    protected override async Task<ReadinessResult> AskAsync(Guid companyId, DateOnly today, CancellationToken cancellationToken)
    {
        if (!await db.Set<LeaveType>().AsNoTracking().AnyAsync(t => t.CompanyId == companyId && t.IsActive && !t.IsDeleted, cancellationToken).ConfigureAwait(false))
        {
            return ReadinessResult.Open("setup.messages.leave_type_missing");
        }

        return await PolicyInForce.ExistsAsync(db, companyId, "leave", today, cancellationToken).ConfigureAwait(false)
            ? ReadinessResult.Ok
            : ReadinessResult.Open("setup.messages.leave_policy_missing");
    }
}

internal sealed class ShiftCheck(HrmDbContext db, EmploymentApplier applier, IClock clock) : CompanyCheck(applier, clock)
{
    public override string Name => "hrm.shift";

    protected override async Task<ReadinessResult> AskAsync(Guid companyId, DateOnly today, CancellationToken cancellationToken) =>
        await db.Set<Shift>().AsNoTracking().AnyAsync(s => s.CompanyId == companyId && s.IsActive && !s.IsDeleted, cancellationToken).ConfigureAwait(false)
            ? ReadinessResult.Ok
            : ReadinessResult.Open("setup.messages.shift_missing");
}

/// <summary>One check per policy type a company may leave out: an assigned policy with a version in force today.</summary>
internal sealed class PolicyCheck(string name, string policyType, HrmDbContext db, EmploymentApplier applier, IClock clock) : CompanyCheck(applier, clock)
{
    public override string Name => name;

    protected override async Task<ReadinessResult> AskAsync(Guid companyId, DateOnly today, CancellationToken cancellationToken) =>
        await PolicyInForce.ExistsAsync(db, companyId, policyType, today, cancellationToken).ConfigureAwait(false)
            ? ReadinessResult.Ok
            : ReadinessResult.Open("setup.messages.policy_missing");
}

internal static class PolicyInForce
{
    public static Task<bool> ExistsAsync(HrmDbContext db, Guid companyId, string policyType, DateOnly today, CancellationToken cancellationToken) =>
        (from a in db.Set<PolicyAssignment>().AsNoTracking()
         join p in db.Set<Policy>().AsNoTracking() on a.PolicyId equals p.Id
         join v in db.Set<PolicyVersion>().AsNoTracking() on p.Id equals v.PolicyId
         where a.CompanyId == companyId && p.PolicyType == policyType && !p.IsDeleted && p.IsActive && a.ValidFrom <= today && (a.ValidTo == null || a.ValidTo > today)
             && v.Status != "draft" && v.ValidFrom <= today && (v.ValidTo == null || v.ValidTo > today)
         select a.Id).AnyAsync(cancellationToken);
}

public static class HrmReadinessServices
{
    /// <summary>The checks the items of HR's <c>setup-tasks.json</c> name (API host, where the checklist is asked).</summary>
    public static IServiceCollection AddHrmReadinessChecks(this IServiceCollection services)
    {
        services.AddScoped<IReadinessCheck, PayGroupCheck>();
        services.AddScoped<IReadinessCheck, PayCalendarCheck>();
        services.AddScoped<IReadinessCheck, SalaryStructureCheck>();
        services.AddScoped<IReadinessCheck, ApproversCheck>();
        services.AddScoped<IReadinessCheck, PayrollSecondPersonCheck>();
        services.AddScoped<IReadinessCheck, LeaveCheck>();
        services.AddScoped<IReadinessCheck, ShiftCheck>();
        foreach (var (name, type) in new[] { ("hrm.attendance_policy", "attendance"), ("hrm.probation_policy", "probation"), ("hrm.notice_policy", "notice_period") })
        {
            services.AddScoped<IReadinessCheck>(sp => new PolicyCheck(name, type, sp.GetRequiredService<HrmDbContext>(), sp.GetRequiredService<EmploymentApplier>(), sp.GetRequiredService<IClock>()));
        }

        return services;
    }
}
