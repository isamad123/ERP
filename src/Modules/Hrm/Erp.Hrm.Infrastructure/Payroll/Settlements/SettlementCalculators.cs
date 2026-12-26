using System.Globalization;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Leave;
using Erp.Hrm.Application.Payroll;
using Erp.Kernel.Contracts.Attendance;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Contracts.Policies;
using Erp.Hrm.Contracts.Separations;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Leave;
using Erp.Hrm.Infrastructure.Policies;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Payroll.Settlements;

/// <summary>The <c>final_settlement</c> policy of a person on a day: its code and version and the rule read from it, or why there is none.</summary>
internal sealed record SettlementPolicyAt(string? Code, Guid? VersionId, SettlementRule? Rule, string? Problem);

/// <summary>
/// What the settlement calculators read (slice S1.43, CR-099 S1.43 detail c): the separation a settlement settles, the <c>final_settlement</c> policy in force on the last working
/// day by the S1.23 assignments, and the wage parts (the compensation in force on that day, each line with its component's kind and flags of the version in force). Reads
/// through the HR context it is given; no permission (in-process).
/// </summary>
internal sealed class SettlementFacts(HrmDbContext db, IPolicyResolver policies)
{
    /// <summary>The accepted or completed separation of the employment (the latest), or null.</summary>
    public Task<Separation?> SeparationAsync(Guid employmentId, CancellationToken ct) =>
        db.Set<Separation>().AsNoTracking()
            .Where(s => s.EmploymentId == employmentId && (s.Status == SeparationStatuses.Accepted || s.Status == SeparationStatuses.Completed) && s.LastWorkingDay != null)
            .OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id).FirstOrDefaultAsync(ct);

    public async Task<SettlementPolicyAt> PolicyAsync(Guid employmentId, DateOnly day, CancellationToken ct)
    {
        var resolution = await policies.ResolveAsync(employmentId, FinalSettlementPolicy.PolicyType, day, ct).ConfigureAwait(false);
        if (resolution?.Policy is not { } match)
        {
            return new SettlementPolicyAt(null, null, null, SettlementCalculation.NoRule);
        }

        try
        {
            return new SettlementPolicyAt(match.PolicyCode, match.VersionId, FinalSettlementPolicy.Read(match.Parameters), null);
        }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return new SettlementPolicyAt(match.PolicyCode, match.VersionId, null, SettlementCalculation.RuleInvalid);
        }
    }

    /// <summary>The compensation in force on the day: each line with its component's kind and the flags set on its version in force; the currency.</summary>
    public async Task<(string? Currency, IReadOnlyList<SettlementWagePart> Parts)> WageAsync(Guid employmentId, DateOnly day, CancellationToken ct)
    {
        var assignment = await db.Set<CompensationAssignment>().AsNoTracking()
            .Where(a => a.EmploymentId == employmentId && a.ValidFrom <= day && (a.ValidTo == null || a.ValidTo > day))
            .OrderByDescending(a => a.ValidFrom).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (assignment is null)
        {
            return (null, []);
        }

        var lines = await (from l in db.Set<CompensationLine>().AsNoTracking()
                           join c in db.Set<PayComponent>().AsNoTracking() on l.ComponentId equals c.Id
                           where l.AssignmentId == assignment.Id
                           select new { c.Id, c.Code, c.Kind, l.Amount }).ToListAsync(ct).ConfigureAwait(false);
        var ids = lines.Select(l => l.Id).ToList();
        var versions = await db.Set<PayComponentVersion>().AsNoTracking()
            .Where(v => ids.Contains(v.ComponentId) && v.ValidFrom <= day && (v.ValidTo == null || v.ValidTo > day))
            .Select(v => new { v.ComponentId, v.ValidFrom, v.StatutoryFlags }).ToListAsync(ct).ConfigureAwait(false);
        var flags = versions.GroupBy(v => v.ComponentId).ToDictionary(g => g.Key, g =>
        {
            var root = g.OrderByDescending(v => v.ValidFrom).First().StatutoryFlags.RootElement;
            IReadOnlyList<string> set = root.ValueKind == JsonValueKind.Object
                ? [.. root.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.True).Select(p => p.Name).Order(StringComparer.Ordinal)]
                : [];
            return set;
        });
        return (assignment.CurrencyCode, [.. lines.OrderBy(l => l.Code, StringComparer.Ordinal).Select(l => new SettlementWagePart(l.Code, l.Kind, flags.GetValueOrDefault(l.Id, []), l.Amount))]);
    }
}

/// <summary>
/// Notice money as two settlement calculators (slice S1.43 Build item 3, ruling Q7, CR-099): <c>notice_pay</c> (the employer pays the notice it did not give) and
/// <c>notice_recovery</c> (the leaver pays the shortfall), each by the <c>final_settlement</c> policy's notice rule for the separation's kind. The days come from the
/// separation itself (S1.25b: submission plus the notice days, against the last working day); a waived shortfall gives nothing. No number is in this code (AS-4).
/// </summary>
internal sealed class NoticeCalculator(SettlementFacts facts, HrmDbContext db, string code) : ISettlementCalculator
{
    public string Code => code;

    public async Task<SettlementLineOutcome?> CalculateAsync(SettlementCalculationRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await db.Set<Employment>().AsNoTracking().AnyAsync(e => e.Id == request.EmploymentId, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var separation = await facts.SeparationAsync(request.EmploymentId, cancellationToken).ConfigureAwait(false);
        if (separation is null)
        {
            return new SettlementLineOutcome(code, SettlementLineOutcome.Incomplete, null, null, SettlementCalculation.NoticeKindMissing, null, null, ["no accepted separation"]);
        }

        var policy = await facts.PolicyAsync(request.EmploymentId, request.LastWorkingDay, cancellationToken).ConfigureAwait(false);
        var (currency, parts) = await facts.WageAsync(request.EmploymentId, request.LastWorkingDay, cancellationToken).ConfigureAwait(false);
        var frozen = new NoticeFrozen(policy.Code, policy.VersionId, policy.Rule, policy.Problem, request.SeparationKind ?? separation.Kind, separation.SubmittedOn,
            separation.NoticePeriodDays, request.LastWorkingDay, separation.ShortfallWaivedReason, currency, parts);
        return SettlementCalculation.Notice(code, frozen);
    }
}

/// <summary>
/// Leave encashment at separation as a settlement calculator (slice S1.43 Build item 3; FR-HRM-PAY-26, CR-099 S1.43 detail d): for each leave type the leave policy
/// pays out (its <c>encashment</c> section, capped by its cap; a type without one lapses, ruling of the detail), the balance of the leave year on the last working day; the
/// amount is the <c>final_settlement</c> policy's leave formula on the units and the wage. The balance is final only once the separation is completed (the leaver
/// correction of a yearly grant is posted then, R-146): before that the line is incomplete and the settlement waits. Before reading, the accruals the leave policies call
/// for up to the last day are posted for the employment (the monthly job's work, done now so the payout is never short, R-146).
/// </summary>
internal sealed class LeaveEncashmentCalculator(SettlementFacts facts, HrmDbContext db, IServiceProvider services, IClock clock, ICurrentActor actor) : ISettlementCalculator
{
    public const string LineKind = "leave_encashment";

    public string Code => LineKind;

    public async Task<SettlementLineOutcome?> CalculateAsync(SettlementCalculationRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var ct = cancellationToken;
        var employment = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == request.EmploymentId, ct).ConfigureAwait(false);
        if (employment is null)
        {
            return null;
        }

        var policy = await facts.PolicyAsync(employment.Id, request.LastWorkingDay, ct).ConfigureAwait(false);
        var (currency, parts) = await facts.WageAsync(employment.Id, request.LastWorkingDay, ct).ConfigureAwait(false);
        if (employment.SeparationDate is not { } separated || separated != request.LastWorkingDay)
        {
            var waiting = new LeaveEncashmentFrozen(policy.Code, policy.VersionId, policy.Rule, policy.Problem, [],
                string.Create(CultureInfo.InvariantCulture, $"the separation takes effect after the last working day {request.LastWorkingDay:yyyy-MM-dd}; the leave balance is final then"), currency, parts);
            return SettlementCalculation.LeaveEncashment(waiting);
        }

        var payouts = await PayoutsAsync(employment, request.LastWorkingDay, ct).ConfigureAwait(false);
        return SettlementCalculation.LeaveEncashment(new LeaveEncashmentFrozen(policy.Code, policy.VersionId, policy.Rule, policy.Problem, payouts, null, currency, parts));
    }

    /// <summary>The payout of each leave type on the last working day (the accruals due posted first). Also read by the posting at the run's lock.</summary>
    public async Task<IReadOnlyList<LeavePayout>> PayoutsAsync(Employment employment, DateOnly lastDay, CancellationToken ct)
    {
        var settings = services.GetRequiredService<ISettings>();
        var resolver = PolicyResolver.For(db, services);
        var leavePolicies = new LeavePolicyReader(resolver);
        var years = new LeaveYearSetting(settings);
        var types = await db.Set<LeaveType>().AsNoTracking().Where(t => t.CompanyId == employment.CompanyId && !t.IsDeleted).OrderBy(t => t.Code).ToListAsync(ct).ConfigureAwait(false);

        // R-146: the leaver correction of a yearly grant and the last month's accrual are posted by the monthly job after the last day; post them now for this employment.
        var planner = new EntitlementPlanner(db, leavePolicies, years, services.GetRequiredService<IAttendancePeriodLock>(), new WorkedTimeReader(db));
        var today = await new Employments.EmploymentApplier(db, settings, resolver).TodayAsync(employment.CompanyId, clock.UtcNow, ct).ConfigureAwait(false);
        var plan = await planner.PlanAsync(employment, [.. types.Where(t => t.IsActive)], today, ct).ConfigureAwait(false);
        await AccrualPoster.PostAsync(db, employment, plan, clock.UtcNow, actor.UserId, ct).ConfigureAwait(false);

        return await LeaverPayouts.ForAsync(db, leavePolicies, years, employment, types, lastDay, ct).ConfigureAwait(false);
    }
}

/// <summary>What a leaver is owed for each leave type on the last working day (<see cref="LeaverLeave"/>), read from the leave ledger; the settlement's own entries never count.</summary>
internal static class LeaverPayouts
{
    public static async Task<IReadOnlyList<LeavePayout>> ForAsync(HrmDbContext db, LeavePolicyReader policies, LeaveYearSetting years, Employment employment, IReadOnlyList<LeaveType> types, DateOnly lastDay, CancellationToken ct)
    {
        var leave = await policies.AtAsync(employment.Id, lastDay, ct).ConfigureAwait(false);
        // An entry of the year end that was reversed by hand, and its reversal, are as if never made.
        var entries = await db.Set<LeaveLedger>().AsNoTracking()
            .Where(x => x.EmploymentId == employment.Id && x.SourceType != SettlementEvents.SourceType
                        && !(x.SourceType == LeaveYearEndPosting.Source && db.Set<LeaveLedger>().Any(r => r.ReversesEntryId == x.Id))
                        && !db.Set<LeaveLedger>().Any(o => o.Id == x.ReversesEntryId && o.SourceType == LeaveYearEndPosting.Source))
            .Select(x => new { x.LeaveTypeId, Entry = new LeaverEntry(x.LeaveYear, x.EntryDate, x.Kind, x.Quantity, x.SourceType == LeaveYearEndPosting.Source && x.Reason != LeaveYearEndPosting.CarriedIn) })
            .ToListAsync(ct).ConfigureAwait(false);
        var closed = (await db.Set<LeaveYearEndRun>().AsNoTracking().Where(r => r.CompanyId == employment.CompanyId && r.Status == "applied").Select(r => r.LeaveYear).ToListAsync(ct).ConfigureAwait(false)).ToHashSet();
        var payouts = new List<LeavePayout>();
        foreach (var type in types)
        {
            var rules = leave?.For(type.Code);
            var year = await years.YearAsync(employment.CompanyId, rules, lastDay, ct).ConfigureAwait(false);
            payouts.AddRange(LeaverLeave.Payouts(type.Id, type.Code, type.Unit, rules, year.Year, lastDay, [.. entries.Where(e => e.LeaveTypeId == type.Id).Select(e => e.Entry)], closed));
        }

        return payouts;
    }
}
