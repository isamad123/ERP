using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Policies;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Payroll.OffCycle;
using Erp.Hrm.Infrastructure.Policies;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.EarlySalary;

/// <summary>
/// Makes an <c>early_salary</c> run (slice S1.82a Build items 1 and 2; CR-201, R-2099 to R-2104; FR-HRM-PAY-15): the pay group's switch is on, the period has begun, is open and its regular run was not
/// calculated, the release date lies from today to the period's last day (R-2173), the terms are complete (nothing has a default), the two components enter no base, and the people are named, matched by an S1.23 rule on the release date, or in the named units and
/// their sub-units. Each person's release is reserved in the run's transaction; the database refuses a second live release of the same days (R-2171). The caller checked the permission and the scope.
/// </summary>
internal sealed class EarlySalaryRuns(HrmDbContext db, OffCycleRunCreator creator, IOrgStructure org, EmploymentApplier applier, IClock clock, ICurrentActor actor)
{
    private const string P = "errors.hrm.pay.early.";
    public const string SwitchedOff = P + "switched_off";
    public const string RegularCalculated = P + "regular_calculated";
    public const string PeriodNotBegun = P + "period_not_begun";
    public const string PeriodFinal = P + "period_final";
    public const string AlreadyReleased = P + "already_released";
    public const string AlreadyPaid = P + "already_paid";
    public const string InSettlement = P + "in_settlement";
    public const string Moving = P + "moving";
    public const string Changed = P + "release_changed";
    public const string NoReopen = P + "no_reopen";
    public const string Recovered = P + "recovered";

    /// <summary>R-2175: everybody who may approve the run is paid by it (or prepared it), so its review is refused; never approved by itself (FR-XM-32).</summary>
    public const string NobodyToApprove = P + "nobody_to_approve";

    /// <summary>R-2108: a preview, a what-if or a comparison of an early run would show provisional figures as if they were the month's.</summary>
    public const string Provisional = P + "provisional";

    public async Task<PeopleResult> CreateAsync(PayGroup group, PayRunCreateRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(request);
        var period = await db.Set<PayPeriod>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == request.PayPeriodId, ct).ConfigureAwait(false);
        if (period is null || period.PayGroupId != group.Id)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["payPeriodId"] = [period is null ? "errors.data.not_found" : Engine.PayRunService.PeriodOfOtherGroup] });
        }

        if (!group.EarlyReleaseEnabled)
        {
            return PeopleResult.Conflict(SwitchedOff);
        }

        if (period.Status == "closed")
        {
            return PeopleResult.Conflict(Engine.PayRunService.PeriodClosed);
        }

        // R-2173: only a month that has begun on the company's calendar; before that nothing is known and the payment would be an advance.
        var today = await applier.TodayAsync(group.CompanyId, clock.UtcNow, ct).ConfigureAwait(false);
        if (period.StartDate > today)
        {
            return PeopleResult.Conflict(PeriodNotBegun);
        }

        // R-2104: once the month itself was calculated there is nothing to project; the regular run pays it.
        if (await db.Set<PayRun>().AsNoTracking().AnyAsync(r => r.PayPeriodId == period.Id && r.Kind == PayRunKinds.Regular && r.Status != "created" && r.Status != "inputs_imported" && r.Status != "cancelled", ct)
            .ConfigureAwait(false))
        {
            return PeopleResult.Conflict(RegularCalculated);
        }

        var input = request.EarlySalary ?? new EarlySalaryInput(null, null, null, null, null, null);
        var decimals = Math.Clamp((await db.Database.SqlQuery<int>($"select decimals as \"Value\" from ref.currencies where code = {group.CurrencyCode}").ToListAsync(ct).ConfigureAwait(false)).FirstOrDefault(2), 0, 4);
        var named = (request.EmploymentIds ?? []).Distinct().Order().ToList();
        var errors = EarlySalaryRules.Validate(input, named.Count > 0, today, period.StartDate, period.EndDate, decimals);
        if (input.PaymentComponentId is { } payment && !await creator.PlainComponentAsync(group.CompanyId, payment, period.EndDate, ct, "earning", "reimbursement").ConfigureAwait(false))
        {
            errors["earlySalary.paymentComponentId"] = [EarlySalaryRules.PaymentComponent];
        }

        if (input.RecoveryComponentId is { } recovery && !await creator.PlainComponentAsync(group.CompanyId, recovery, period.EndDate, ct, "deduction").ConfigureAwait(false))
        {
            errors["earlySalary.recoveryComponentId"] = [EarlySalaryRules.RecoveryComponent];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        if (named.Count > OffCycleRunCreator.MaxMembers)
        {
            return PeopleResult.Conflict(OffCycleRunCreator.TooManyMembers, new Dictionary<string, object?> { ["most"] = OffCycleRunCreator.MaxMembers });
        }

        // Who: in the pay group on some day of the period, as every off-cycle run.
        var inGroup = await creator.InGroupAsync(group, period, ct).ConfigureAwait(false);
        if (named.Where(id => !inGroup.Contains(id)).Take(50).ToList() is { Count: > 0 } outside)
        {
            return PeopleResult.Conflict(OffCycleRunCreator.NotInGroup, new Dictionary<string, object?> { ["employmentIds"] = outside });
        }

        var chosenBy = named.Count > 0 ? "list" : input.Rule is { ValueKind: System.Text.Json.JsonValueKind.Object } ? "rule" : "unit";
        List<Guid> members;
        if (named.Count > 0)
        {
            members = named;
        }
        else
        {
            var (matched, refusal) = await MatchedAsync(group.CompanyId, input, ct).ConfigureAwait(false);
            if (refusal is not null)
            {
                return refusal;
            }

            members = [.. matched!.Where(inGroup.Contains).Order()];
        }

        // A person with a live release of the same days, in a final-settlement run of them, already paid for them by a final run or about to move to another company is refused when named and left out (and counted) when matched.
        // Compared by dates (R-2171): the person may have moved here from a pay group with a period row of its own for the same month.
        var released = (await db.Set<EarlySalaryRelease>().AsNoTracking()
            .Where(r => r.CompanyId == group.CompanyId && r.PeriodStart <= period.EndDate && r.PeriodEnd >= period.StartDate && (r.Status == EarlySalaryCodes.Reserved || r.Status == EarlySalaryCodes.Released)).Select(r => r.EmploymentId).ToListAsync(ct).ConfigureAwait(false)).ToHashSet();
        var settling = (await (from e in db.Set<PayRunEmployee>().AsNoTracking()
                               join r in db.Set<PayRun>().AsNoTracking() on e.PayRunId equals r.Id
                               join p in db.Set<PayPeriod>().AsNoTracking() on r.PayPeriodId equals p.Id
                               where r.CompanyId == period.CompanyId && p.StartDate <= period.EndDate && p.EndDate >= period.StartDate && r.Kind == PayRunKinds.FinalSettlement && r.Status != "cancelled" && e.Status != "excluded"
                               select e.EmploymentId).ToListAsync(ct).ConfigureAwait(false)).ToHashSet();
        var paid = (await EarlySalaryLedger.PaidForDaysOf(db, period.StartDate, period.EndDate).Where(id => members.Contains(id)).Distinct().ToListAsync(ct).ConfigureAwait(false)).ToHashSet();

        // R-2179c: what is left of an early payment could never be taken back once the person is in another company. The people are held before anything is written, as a move holds them: a move
        // that was first is seen here, a later one waits and then sees the reservation.
        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var ids = members.ToArray();
        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.employments where id = any({ids}) order by id for key share", ct).ConfigureAwait(false);
        var moving = await EarlySalaryLedger.MovingAsync(db, members, ct).ConfigureAwait(false);
        if (named.Count > 0)
        {
            foreach (var (set, key) in new[] { (released, AlreadyReleased), (settling, InSettlement), (paid, AlreadyPaid), (moving, Moving) })
            {
                if (named.Where(set.Contains).Take(50).ToList() is { Count: > 0 } refused)
                {
                    return PeopleResult.Conflict(key, new Dictionary<string, object?> { ["employmentIds"] = refused });
                }
            }
        }

        var leftOut = members.RemoveAll(id => released.Contains(id) || settling.Contains(id) || paid.Contains(id) || moving.Contains(id));
        if (members.Count == 0)
        {
            return PeopleResult.Conflict(OffCycleRunCreator.NoMembers, new Dictionary<string, object?> { ["kind"] = PayRunKinds.EarlySalary, ["leftOut"] = leftOut });
        }

        // The stage log keeps the reason and the dates, never the share or an amount (it is not salary-class data); the terms are on the releases.
        var facts = new Dictionary<string, object?>
        {
            ["kind"] = PayRunKinds.EarlySalary, ["members"] = members.Count, ["chosenBy"] = chosenBy, ["leftOut"] = leftOut, ["releaseDate"] = input.ReleaseDate, ["reason"] = input.Reason!.Trim(),
        };
        var made = await creator.MakeAsync(group, period, PayRunKinds.EarlySalary, members, facts, async run =>
        {
            var now = clock.UtcNow;
            db.AddRange(members.Select(id => EarlySalaryLedger.New(run, period, id, input.ReleaseDate!.Value, input.SharePercent, input.CapAmount, input.PaymentComponentId!.Value, input.RecoveryComponentId!.Value, now, actor.UserId)));
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return null;
        }, ct).ConfigureAwait(false);
        if (made.ErrorKey is { } problem)
        {
            return PeopleResult.Conflict(problem, made.Facts);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Created, Body: made.RunId);
    }

    /// <summary>The company's people an S1.23 rule matches on the release date, or whose unit is one of the named units or below it.</summary>
    private async Task<(HashSet<Guid>? Matched, PeopleResult? Refusal)> MatchedAsync(Guid companyId, EarlySalaryInput input, CancellationToken ct)
    {
        var day = input.ReleaseDate!.Value;
        PolicyRule? rule = null;
        if (input.Rule is { ValueKind: System.Text.Json.JsonValueKind.Object } json)
        {
            (rule, var error) = PolicyRules.Parse(json, PolicyRules.Attributes);
            if (rule is null)
            {
                return (null, PeopleResult.Fields(new Dictionary<string, string[]> { ["earlySalary.rule"] = [error ?? EarlySalaryRules.RuleInvalid] }));
            }
        }

        var units = (input.UnitIds ?? []).Distinct().ToList();
        if (units.Count > 0 && (await org.FindAsync(OrgRecordKind.OrgUnit, units, ct).ConfigureAwait(false)).Count(u => u.CompanyId == companyId) != units.Count)
        {
            return (null, PeopleResult.Fields(new Dictionary<string, string[]> { ["earlySalary.unitIds"] = [EarlySalaryRules.UnitUnknown] }));
        }

        var roots = rule is null ? units : [.. PolicyRules.SubtreeRoots(rule).Distinct()];
        var subtrees = roots.Count == 0 ? new Dictionary<Guid, IReadOnlySet<Guid>>() : await org.SubtreesAsync(roots, day, ct).ConfigureAwait(false);
        var below = subtrees.Values.SelectMany(s => s).ToHashSet();
        var everyone = await PolicyAttributeReader.CompanyAttributesAsync(db, companyId, ["pre_joining", "active", "on_notice"], day, ct).ConfigureAwait(false);
        return ([.. everyone.Where(p => rule is null ? p.Value.OrgUnitId is { } unit && below.Contains(unit) : PolicyRules.Evaluate(rule, p.Value, subtrees).Met).Select(p => p.Key)], null);
    }
}

/// <summary>The early salary releases of a run (slice S1.82a Build item 13): rows in the caller's results scope, amounts only with the salary class of the person's result (GHR-06), every view logged.</summary>
internal sealed class EarlySalaryService(HrmDbContext db, IPermissionChecker permissions, IDataScopeFilter scope, IFieldAccess fields, ISensitiveAccessLog accessLog) : IEarlySalaryService
{
    private const int Most = 500;

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> ListAsync(Guid runId, int? limit, int? offset, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(PayRunPermissions.ResultsRead, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var run = await db.Set<PayRun>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == runId, ct).ConfigureAwait(false);
        if (run is null || run.Kind != PayRunKinds.EarlySalary || !await scope.AllowsActionAsync(run, PayRunAccess.Scope, PayRunPermissions.ResultsRead, Source, ct).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        // A release is shown with its result: before the first calculation there is nothing to preview.
        var results = await scope.ApplyAsync(db.Set<PayResult>().AsNoTracking().Where(r => r.PayRunId == runId), PayResultAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        var query = from r in results
                    join e in db.Set<EarlySalaryRelease>().AsNoTracking() on new { r.PayRunId, r.EmploymentId } equals new { e.PayRunId, e.EmploymentId }
                    join m in db.Set<Employment>().AsNoTracking() on r.EmploymentId equals m.Id
                    where e.Status != EarlySalaryCodes.Cancelled
                    select new { Result = r, Release = e, m.EmployeeNo, Balance = db.Set<EarlySalaryTransaction>().Where(t => t.ReleaseId == e.Id).Sum(t => (decimal?)t.Amount) };
        var total = await query.CountAsync(ct).ConfigureAwait(false);
        var rows = await query.OrderBy(x => EF.Functions.Collate(x.EmployeeNo, "C")).ThenBy(x => x.Release.Id).Skip(Math.Max(0, offset ?? 0)).Take(Math.Clamp(limit ?? 200, 1, Most)).ToListAsync(ct).ConfigureAwait(false);
        var plan = await fields.PlanAsync(PayResultAccess.Fields, PayResultAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        var access = await plan.ResolveAsync([.. rows.Select(x => x.Result)], Source, ct).ConfigureAwait(false);
        var shown = 0;
        var items = rows.Select((x, i) =>
        {
            var view = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = x.Release.Id, ["employmentId"] = x.Release.EmploymentId, ["employeeNo"] = x.EmployeeNo, ["resultId"] = x.Result.Id, ["status"] = x.Release.Status,
                ["releaseDate"] = x.Release.ReleaseDate, ["provisional"] = true,
            };
            if (access[i].Of("net") >= FieldAccessLevel.ReadOnly)
            {
                shown++;
                view["sharePercent"] = x.Release.SharePercent;
                view["capAmount"] = x.Release.CapAmount;
                view["projectedGross"] = x.Release.ProjectedGross;
                view["projectedDeductions"] = x.Release.ProjectedDeductions;
                view["projectedNet"] = x.Release.ProjectedNet;
                view["provisionalTax"] = x.Release.ProvisionalTax;
                view["provisionalContributions"] = x.Release.ProvisionalContributions;
                view["amount"] = x.Release.PaidAmount;
                view["balance"] = x.Release.Status == EarlySalaryCodes.Released ? x.Balance ?? 0m : null;
            }

            return view;
        }).ToList();
        if (shown > 0)
        {
            await accessLog.RecordAsync("hrm.early_salary_releases", null, ["projected_net", "provisional_tax", "provisional_contributions", "paid_amount"], "view", shown, ct).ConfigureAwait(false); // before the answer (FR-KRN-AUD-02)
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { runId, runNo = run.RunNo, status = run.Status, currencyCode = run.CurrencyCode, total, items });
    }
}
