using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Policies;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Payroll.Engine;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Audit;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Contracts.Org;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Payroll.Stages;

/// <summary>
/// The stages of a calculated payroll run before its lock (slice S1.38a Build items 1 to 5; FR-HRM-PAY-10 to -13, BR-10, FR-XM-32, GHR-06). Every stage move
/// holds the run row (<c>for update</c>), checks the run's status again under it, appends {stage, by, at, facts} to the stage log (never an amount) and keeps
/// the employees' copy of the run status in step. Flags are worked out from the saved results and the data the run was calculated from; nothing here
/// changes a result except an exclusion, which removes the employee's result as S1.35b's exclusion of an employee no longer eligible does.
/// </summary>
internal sealed partial class PayRunStageService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    ISettings settings,
    IJobRequests jobs,
    IAuditEvents audit,
    ISensitiveAccessLog accessLog,
    IWorkflowService workflow,
    PaySnapshotBuilder builder,
    PayVarianceReader variance,
    IEnumerable<IPayInputProvider> providers,
    IOrgStructure org,
    EmploymentApplier applier,
    PolicyTypeCatalog policyTypes,
    IServiceProvider services) : IPayRunStageService
{
    public const string NotValidatable = "errors.hrm.pay.run.not_validatable";
    public const string NotResolvable = "errors.hrm.pay.run.not_resolvable";
    public const string NotReviewable = "errors.hrm.pay.run.not_reviewable";
    public const string NotReviewed = "errors.hrm.pay.run.not_reviewed";
    public const string BlockingNotAccepted = "errors.hrm.pay.flags.blocking_not_accepted";
    public const string FlagNotRaised = "errors.hrm.pay.flags.not_raised";
    public const string FlagUnknown = "errors.hrm.pay.flags.unknown";
    public const string ActionUnknown = "errors.hrm.pay.flags.action_unknown";
    public const string TooMany = "errors.hrm.pay.flags.too_many";
    public const string ReasonLong = "errors.hrm.pay.flags.reason_long";
    public const string AlreadyExcluded = "errors.hrm.pay.flags.already_excluded";
    public const string NotExcluded = "errors.hrm.pay.flags.not_excluded";
    public const string NotEligible = "errors.hrm.pay.flags.not_eligible";
    public const string OwnPay = "errors.hrm.pay.flags.own_pay";
    public const string VarianceSalaryClass = "errors.hrm.pay.variance.salary_class";
    public const string CompareToInvalid = "errors.hrm.pay.variance.compare_to";
    public const string WithdrawReturnedFirst = "errors.hrm.pay.run.withdraw_returned_first";
    public const string CommentLong = "errors.hrm.pay.run.comment_long";
    public const string WorkflowBusy = "errors.workflow.busy";

    /// <summary>The stage-log stages whose user prepared the run: they never approve it (FR-XM-32).</summary>
    public static readonly string[] PreparingStages = ["created", "calculation_requested", "recalculation_requested", "validated", "validation_failed", "flags_resolved"];

    /// <summary>How many of the largest changes the review document lists.</summary>
    private const int ReviewTop = 10;

    /// <summary>How many flagged employees the flags list shows (the counts cover all).</summary>
    private const int FlagsShown = 2000;

    private static readonly string[] Validatable = ["calculated", "validated"];
    private static readonly string[] Excludable = ["created", "inputs_imported", "calculated", "validated"];

    private DbContextScopeSource Source => new(db);

    // ================================================================== validation (Build item 1)

    public async Task<PeopleResult> ValidateAsync(Guid runId, CancellationToken cancellationToken)
    {
        var (probe, refusal) = await RunAsync(runId, PayRunPermissions.Run, cancellationToken).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        if (!Validatable.Contains(probe!.Status))
        {
            return PeopleResult.Conflict(NotValidatable, new Dictionary<string, object?> { ["status"] = probe.Status });
        }

        var user = actor.UserId;
        var now = clock.UtcNow;
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var run = await LockAsync(runId, cancellationToken).ConfigureAwait(false);
        if (!Validatable.Contains(run.Status))
        {
            return PeopleResult.Conflict(NotValidatable, new Dictionary<string, object?> { ["status"] = run.Status });
        }

        // Review S1.39b finding 7: a held employee is validated with the run (the result is paid unchanged after the release), so a blocking flag of theirs blocks it too.
        var rows = await db.Set<PayRunEmployee>().Where(e => e.PayRunId == runId && e.Status != "excluded").ToListAsync(cancellationToken).ConfigureAwait(false);
        var computed = await FlagsOfAsync(run, rows, cancellationToken).ConfigureAwait(false);
        var changed = 0;
        foreach (var row in rows)
        {
            var merged = PayFlags.Merge(computed.GetValueOrDefault(row.EmploymentId) ?? [], row.ValidationFlags);
            if (!merged.SequenceEqual(row.ValidationFlags, StringComparer.Ordinal))
            {
                row.ValidationFlags = merged;
                EmploymentApplier.Bump(row, now, user);
                changed++;
            }
        }

        var counts = Counts(rows.Select(r => r.ValidationFlags));
        var blocking = rows.Count(r => PayFlags.Open(r.ValidationFlags).Any(PayFlags.Stops));
        var passed = blocking == 0;
        var stage = passed ? "validated" : "validation_failed";
        var facts = new Dictionary<string, object?>
        {
            ["employees"] = rows.Count,
            ["blocking"] = blocking,
            ["warningsOpen"] = rows.Count(r => PayFlags.Open(r.ValidationFlags).Any(PayFlags.IsWarning)),
            ["accepted"] = rows.Sum(r => PayFlags.AcceptedOf(r.ValidationFlags).Count),
            ["flags"] = counts,
        };
        run.Status = passed ? "validated" : "calculated";
        run.StageLog = PayCalculator.Stage(run.StageLog, stage, now, user, facts);
        EmploymentApplier.Bump(run, now, user);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await MirrorAsync(run, now, user, cancellationToken).ConfigureAwait(false);
        if (passed)
        {
            await PublishAsync(run, PayRunEvents.Validated, now, user, new Dictionary<string, object?>
            {
                ["warnings"] = facts["warningsOpen"],
                ["accepted"] = facts["accepted"],
                ["validated_by"] = user,
            }, cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        var outside = run.Kind == PayRunKinds.Regular ? (await OutsidePayGroups.ToNameAsync(db, run, cancellationToken).ConfigureAwait(false)).Count : 0;
        return new PeopleResult(PeopleOutcome.Done, Body: new Dictionary<string, object?>
        {
            ["id"] = run.Id,
            ["runNo"] = run.RunNo,
            ["status"] = run.Status,
            ["passed"] = passed,
            ["notInPayGroup"] = outside, // G6 B27: employed, in no pay group and so in no run
            ["employees"] = rows.Count,
            ["changed"] = changed,
            ["blocking"] = blocking,
            ["warningsOpen"] = facts["warningsOpen"],
            ["accepted"] = facts["accepted"],
            ["flags"] = counts,
            ["claimsLeftOut"] = await Expenses.ClaimInputProvider.LeftOutAsync(db, scope, Source, run, cancellationToken).ConfigureAwait(false),
            ["rowVersion"] = run.RowVersion,
        });
    }

    /// <summary>
    /// The validation flags of each employee (FR-HRM-PAY-11): from the saved results (negative net, BR-10), the employee's row (incomplete), the payout accounts
    /// and person identifiers and statutory registrations in force on the employee's last day of the run, the run's one-time inputs and the other runs of the
    /// period, the comparison run (variance, only with the company's threshold set) and the attendance results in the stored snapshot.
    /// </summary>
    internal async Task<Dictionary<Guid, List<string>>> FlagsOfAsync(PayRun run, List<PayRunEmployee> rows, CancellationToken ct)
    {
        var flags = rows.ToDictionary(r => r.EmploymentId, _ => new List<string>());
        var ids = rows.Select(r => r.EmploymentId).ToList();
        var lastDay = rows.ToDictionary(r => r.EmploymentId, r => r.PeriodEnd);
        var latest = rows.Count == 0 ? DateOnly.MinValue : rows.Max(r => r.PeriodEnd);
        var earliest = rows.Count == 0 ? DateOnly.MinValue : rows.Min(r => r.PeriodEnd);

        foreach (var row in rows.Where(r => r.Status == "error"))
        {
            flags[row.EmploymentId].Add(PayFlags.Incomplete);
        }

        // The lines of every result, read once for all the checks that look at them.
        var lines = (await (from l in db.Set<PayResultLine>().AsNoTracking()
                            join r in db.Set<PayResult>().AsNoTracking() on l.ResultId equals r.Id
                            join c in db.Set<PayComponent>().AsNoTracking() on l.ComponentId equals c.Id
                            where r.PayRunId == run.Id
                            select new { r.EmploymentId, l.ComponentId, c.Code, c.Kind, l.Amount, l.PeriodStart }).ToListAsync(ct).ConfigureAwait(false))
            .GroupBy(l => l.EmploymentId, l => new SetupLine(l.ComponentId, l.Code, l.Kind, l.Amount, l.PeriodStart)).ToDictionary(g => g.Key, g => g.ToList());

        var nets = await db.Set<PayResult>().AsNoTracking().Where(r => r.PayRunId == run.Id).Select(r => new { r.EmploymentId, r.Net }).ToListAsync(ct).ConfigureAwait(false);
        foreach (var r in nets.Where(r => r.Net < 0m && flags.ContainsKey(r.EmploymentId)))
        {
            flags[r.EmploymentId].Add(PayFlags.NegativeNet);
        }

        // Payout accounts in force on the employee's last day in the run (S1.20d); a bank or wallet account shared by two employees is a duplicate (ruling Q4).
        var accounts = await db.Set<EmployeeBankAccount>().AsNoTracking()
            .Where(b => ids.Contains(b.EmploymentId) && b.ValidFrom <= latest && (b.ValidTo == null || b.ValidTo > earliest))
            .Select(b => new { b.EmploymentId, b.PaymentMode, b.ValidFrom, b.ValidTo, b.AccountNumberHmac, b.IbanHmac }).ToListAsync(ct).ConfigureAwait(false);
        var inForce = accounts.Where(b => b.ValidFrom <= lastDay[b.EmploymentId] && (b.ValidTo is null || b.ValidTo > lastDay[b.EmploymentId])).ToList();
        var paid = inForce.Select(b => b.EmploymentId).ToHashSet();
        foreach (var id in ids.Where(id => !paid.Contains(id)))
        {
            flags[id].Add(PayFlags.MissingBank);
        }

        var duplicates = new HashSet<Guid>();
        foreach (var shared in inForce.Where(b => b.PaymentMode is "bank_transfer" or "mobile_wallet")
                     .SelectMany(b => new[] { b.AccountNumberHmac, b.IbanHmac }.Where(h => h is not null).Select(h => (Key: Convert.ToHexString(h!), b.EmploymentId)))
                     .GroupBy(x => x.Key).Where(g => g.Select(x => x.EmploymentId).Distinct().Count() > 1))
        {
            duplicates.UnionWith(shared.Select(x => x.EmploymentId));
        }

        // The same employee and one-time component paid by another run of the period that is not cancelled (ruling Q4; one-time inputs only). A reversed result paid nothing: what it used was given back for the
        // correction run to pay (S1.39b), which this flag would stop for good (S1.83b, R-2143).
        // Two different claims are two debts, each paid once by its own rule (FR-XM-27): one paid by a payment run and another that comes with the salary through the same component are no duplicate (G8, re-check N4).
        var used = await db.Set<PayInput>().AsNoTracking().Where(i => i.ConsumedByRunId == run.Id && i.Status == "consumed")
            .Select(i => new { i.EmploymentId, i.ComponentId, i.SourceType, i.SourceId }).ToListAsync(ct).ConfigureAwait(false);
        var oneTime = used.Select(i => new { i.EmploymentId, i.ComponentId }).Distinct().ToList();
        if (oneTime.Count > 0)
        {
            var employments = oneTime.Select(o => o.EmploymentId).Distinct().ToList();
            var componentIds = oneTime.Select(o => o.ComponentId).Distinct().ToList();
            var elsewhere = await (from l in db.Set<PayResultLine>().AsNoTracking()
                                   join r in db.Set<PayResult>().AsNoTracking() on l.ResultId equals r.Id
                                   join other in db.Set<PayRun>().AsNoTracking() on r.PayRunId equals other.Id
                                   where other.Id != run.Id && other.PayPeriodId == run.PayPeriodId && other.Status != "cancelled"
                                         && employments.Contains(r.EmploymentId) && componentIds.Contains(l.ComponentId) && l.Amount != 0m
                                         && !db.Set<PayResultReversal>().Any(v => v.ResultId == r.Id)
                                   select new { r.EmploymentId, l.ComponentId, RunId = other.Id }).Distinct().ToListAsync(ct).ConfigureAwait(false);
            var pairs = oneTime.Select(o => (o.EmploymentId, o.ComponentId)).ToHashSet();
            elsewhere.RemoveAll(e => !pairs.Contains((e.EmploymentId, e.ComponentId)));
            if (elsewhere.Count > 0)
            {
                var (runs, people) = (elsewhere.Select(e => e.RunId).Distinct().ToList(), elsewhere.Select(e => e.EmploymentId).Distinct().ToList());
                var theirs = await db.Set<PayInput>().AsNoTracking().Where(i => i.ConsumedByRunId != null && runs.Contains(i.ConsumedByRunId.Value) && i.Status == "consumed" && people.Contains(i.EmploymentId))
                    .Select(i => new { RunId = i.ConsumedByRunId!.Value, i.EmploymentId, i.ComponentId, i.SourceType, i.SourceId }).ToListAsync(ct).ConfigureAwait(false);
                duplicates.UnionWith(elsewhere.Where(e => !PayFlags.DifferentClaims(
                    [.. used.Where(i => i.EmploymentId == e.EmploymentId && i.ComponentId == e.ComponentId).Select(i => (i.SourceType, i.SourceId))],
                    [.. theirs.Where(i => i.RunId == e.RunId && i.EmploymentId == e.EmploymentId && i.ComponentId == e.ComponentId).Select(i => (i.SourceType, i.SourceId))],
                    Expenses.ClaimInputProvider.Sources)).Select(e => e.EmploymentId));
            }
        }

        foreach (var id in duplicates.Where(flags.ContainsKey))
        {
            flags[id].Add(PayFlags.Duplicate);
        }

        // A tax identifier: an identifier of a kind the company lists (no product list: a statutory question, R-245); not set means no check.
        var kinds = await ListSettingAsync(HrmSettingKeys.HrmPayTaxIdKinds, run.CompanyId, ct).ConfigureAwait(false);
        if (kinds.Count > 0)
        {
            var persons = await db.Set<Employment>().AsNoTracking().Where(e => ids.Contains(e.Id)).Select(e => new { e.Id, e.PersonId }).ToListAsync(ct).ConfigureAwait(false);
            var personIds = persons.Select(p => p.PersonId).Distinct().ToList();
            var holding = (await db.Set<PersonIdentifier>().AsNoTracking().Where(i => personIds.Contains(i.PersonId) && kinds.Contains(i.Kind)).Select(i => i.PersonId).Distinct()
                .ToListAsync(ct).ConfigureAwait(false)).ToHashSet();
            foreach (var p in persons.Where(p => !holding.Contains(p.PersonId)))
            {
                flags[p.Id].Add(PayFlags.MissingTaxId);
            }
        }

        // Contribution schemes of the company in force during the run (S1.37a, contribution_scheme policies; the code is the registration scheme code).
        var schemeRows = await (from p in db.Set<Policy>().AsNoTracking()
                                join v in db.Set<PolicyVersion>().AsNoTracking() on p.Id equals v.PolicyId
                                where p.CompanyId == run.CompanyId && p.PolicyType == ContributionSchemePolicy.PolicyType && v.Status != "draft"
                                      && v.ValidFrom <= latest && (v.ValidTo == null || v.ValidTo > earliest)
                                select new { p.Code, v.ValidFrom, v.ValidTo, v.Parameters }).ToListAsync(ct).ConfigureAwait(false);
        var schemes = new List<(string Code, DateOnly From, DateOnly? To, ContributionScheme? Scheme)>();
        foreach (var d in schemeRows)
        {
            try
            {
                schemes.Add((d.Code, d.ValidFrom, d.ValidTo, ContributionSchemePolicy.Read(d.Parameters.RootElement)));
            }
            catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException)
            {
                schemes.Add((d.Code, d.ValidFrom, d.ValidTo, null)); // unreadable: the calculation already makes the employee incomplete
            }
        }

        ContributionScheme? SchemeOn(string code, DateOnly day, out bool known)
        {
            var match = schemes.Where(x => string.Equals(x.Code, code, StringComparison.OrdinalIgnoreCase) && x.From <= day && (x.To is null || x.To > day)).ToList();
            known = match.Count > 0;
            return match.Select(x => x.Scheme).FirstOrDefault();
        }

        // The registrations in force on each employee's last day in the run (S1.20d).
        var registrations = (await db.Set<EmploymentStatutoryRegistration>().AsNoTracking()
                .Where(s => ids.Contains(s.EmploymentId) && s.ValidFrom <= latest && (s.ValidTo == null || s.ValidTo > earliest))
                .Select(s => new { s.EmploymentId, s.Scheme, s.IsApplicable, s.RegistrationNoHmac, s.ValidFrom, s.ValidTo }).ToListAsync(ct).ConfigureAwait(false))
            .Where(s => s.ValidFrom <= lastDay[s.EmploymentId] && (s.ValidTo is null || s.ValidTo > lastDay[s.EmploymentId])).ToList();

        // A registration that applies but has no number, unless the scheme's definition in force says no number is required (S1.37a ruling h; a scheme with no
        // readable definition keeps the flag).
        foreach (var id in registrations.Where(s => s.IsApplicable && s.RegistrationNoHmac == null)
                     .Where(s => SchemeOn(s.Scheme, lastDay[s.EmploymentId], out _) is not { RegistrationNumberRequired: false })
                     .Select(s => s.EmploymentId).Distinct())
        {
            flags[id].Add(PayFlags.MissingStatutoryId);
        }

        // S1.37a review finding 1: the registration and the pay must agree. A scheme that applies to the employee whose paid share's component is not in their
        // result (the pay structure does not carry it: nothing was contributed), and a contribution component in their result of a scheme they have no
        // registration row of (a zero line; an exempt row is a decision, not a gap). Both are warnings the approver sees and may accept with a reason.
        if (schemes.Count > 0)
        {
            var paidBy = lines.ToDictionary(g => g.Key, g => g.Value.Select(x => x.Code).ToHashSet(StringComparer.OrdinalIgnoreCase));
            foreach (var id in ids.Where(paidBy.ContainsKey))
            {
                var day = lastDay[id];
                var parts = paidBy[id];
                var mine = registrations.Where(s => s.EmploymentId == id).ToList();
                foreach (var code in schemes.Select(x => x.Code).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (SchemeOn(code, day, out _) is not { } scheme)
                    {
                        continue;
                    }

                    var row = mine.FirstOrDefault(s => string.Equals(s.Scheme, code, StringComparison.OrdinalIgnoreCase));
                    var shares = scheme.Components().ToList();
                    if (row is { IsApplicable: true } && shares.Any(c => !parts.Contains(c)))
                    {
                        flags[id].Add(PayFlags.ContributionComponentMissing);
                    }
                    else if (row is null && shares.Any(parts.Contains))
                    {
                        flags[id].Add(PayFlags.ContributionNotRegistered);
                    }
                }
            }
        }

        // Net or any component changed against the comparison run by more than the company's threshold (ruling Q2: not set means no check).
        var threshold = await DecimalSettingAsync(HrmSettingKeys.HrmPayVarianceThresholdPercent, run.CompanyId, ct).ConfigureAwait(false);
        if (threshold > 0m && await variance.BaselineAsync(run, ct).ConfigureAwait(false) is { } baseline)
        {
            foreach (var e in await variance.CompareAsync(run.Id, baseline.Id, ids, ct).ConfigureAwait(false))
            {
                if (e.InCurrent && e.InPrevious && flags.TryGetValue(e.EmploymentId, out var raised)
                    && (PayVarianceRules.Above(e.Net, e.PreviousNet, threshold) || e.Components.Any(c => PayVarianceRules.Above(c.Current, c.Previous, threshold))))
                {
                    raised.Add(PayFlags.VarianceAboveThreshold);
                }
            }
        }

        // No processed attendance day in the frozen attendance results of the employee's snapshot (an off-cycle employee is paid no attendance, S1.39b).
        var snapshots = rows.Where(r => r.Status == "calculated" && r.SnapshotHash.Length > 0).ToDictionary(r => r.EmploymentId, r => PaySnapshotCodec.Read(PaySnapshotCodec.Unpack(r.Snapshot)));
        foreach (var (id, snapshot) in snapshots)
        {
            if (!snapshot.InputsOnly && PayVarianceRules.NoAttendance(snapshot))
            {
                flags[id].Add(PayFlags.NoAttendance);
            }
        }

        // S1.75b (R-2064): the rate each employee was converted at is still the period's approved one; a correction approved since needs a new calculation.
        var foreign = snapshots.Values.SelectMany(s => s.Compensation).Select(c => c.CurrencyCode).Where(c => c != run.CurrencyCode).Distinct().ToList();
        if (foreign.Count > 0)
        {
            var live = await PeriodRates.InForceAsync(db, run.PayPeriodId, run.CurrencyCode, foreign, ct).ConfigureAwait(false);
            foreach (var (id, snapshot) in snapshots)
            {
                var needed = snapshot.Compensation.Select(c => c.CurrencyCode).ToHashSet(StringComparer.Ordinal);
                if (!live.Where(r => needed.Contains(r.FromCurrency)).Select(r => r.RateId).ToHashSet().SetEquals((snapshot.Rates ?? []).Select(r => r.RateId)))
                {
                    flags[id].Add(PayFlags.ExchangeRateChanged);
                }
            }
        }

        // S1.39b (CR-112 S1.39a detail m): pending retroactive adjustments the run leaves out (it cannot pay them, or they were deferred from it) are a warning: they wait.
        if (run.Kind is PayRunKinds.Regular or PayRunKinds.Correction or PayRunKinds.FinalSettlement && snapshots.Count > 0)
        {
            var start = await db.Set<PayPeriod>().AsNoTracking().Where(p => p.Id == run.PayPeriodId).Select(p => p.StartDate).FirstAsync(ct).ConfigureAwait(false);
            var waiting = await Retro.RetroInputProvider.WaitingAsync(db, run.CompanyId, run.CurrencyCode, start, [.. snapshots.Keys], ct).ConfigureAwait(false);
            foreach (var group in waiting.GroupBy(w => w.EmploymentId))
            {
                var taken = snapshots[group.Key].Inputs.Where(i => i.Provider == RetroCodes.Provider && i.SourceId is not null).Select(i => i.SourceId!.Value).ToHashSet();
                if (group.Any(w => !taken.Contains(w.Id)))
                {
                    flags[group.Key].Add(PayFlags.RetroWaiting);
                }
            }
        }

        // S1.82a (R-2171, R-2172): an early payment the run leaves out is never silent: it is in another currency, or its own month is not final yet.
        if (run.Kind is PayRunKinds.Regular or PayRunKinds.Correction or PayRunKinds.EarlySalary && snapshots.Values.Any(s => !s.InputsOnly))
        {
            var span = await db.Set<PayPeriod>().AsNoTracking().Where(p => p.Id == run.PayPeriodId).Select(p => new { p.StartDate, p.EndDate }).FirstAsync(ct).ConfigureAwait(false);
            var early = await EarlySalary.EarlySalaryLedger.BalancesAsync(db, [.. snapshots.Where(x => !x.Value.InputsOnly).Select(x => x.Key)], span.StartDate, span.EndDate, run.CurrencyCode, ct).ConfigureAwait(false);
            foreach (var (people, flag) in new[] { (early.OtherCurrency, PayFlags.EarlyOtherCurrency), (early.MonthOpen, PayFlags.EarlyMonthOpen) })
            {
                foreach (var id in people)
                {
                    flags[id].Add(flag);
                }
            }

            foreach (var id in run.Kind == PayRunKinds.EarlySalary ? [] : await EarlySalary.EarlySalaryLedger.LeftAfterMoveAsync(db, run, [.. snapshots.Where(x => !x.Value.InputsOnly).Select(x => x.Key)], ct).ConfigureAwait(false))
            {
                flags[id].Add(PayFlags.EarlyAfterMove);
            }
        }

        // S1.87 (R-2547): a month payroll locked without the employee is paid by nobody; somebody enters it as a one-time input, or accepts that nothing is owed.
        foreach (var month in await LockedMonths.ToNameAsync(db, run, ids, ct).ConfigureAwait(false))
        {
            flags[month.EmploymentId].AddRange([PayFlags.LockedMonthUnpaid, PayFlags.LockedMonth(month.RunId)]);
        }

        // R-3612: what still waits for a payroll manager is in no result, and after the lock no run could pay it.
        foreach (var id in await PayInputsHeld.OfRunAsync(db, services, run, ids, ct).ConfigureAwait(false))
        {
            flags[id].Add(PayFlags.InputWaiting);
        }

        // S1.39b: the contribution checks compare a scheme with the period's pay; an off-cycle employee is paid none.
        foreach (var (id, snapshot) in snapshots.Where(x => x.Value.InputsOnly))
        {
            flags[id].RemoveAll(f => f is PayFlags.ContributionComponentMissing or PayFlags.ContributionNotRegistered);
        }

        // Review S1.54b finding 9: the calculated rows' snapshots were decoded once already; only those of held employees are decoded here.
        var withHeld = rows.Where(r => r.Status is "calculated" or "held" && r.SnapshotHash.Length > 0)
            .ToDictionary(r => r.EmploymentId, r => snapshots.TryGetValue(r.EmploymentId, out var known) ? known : PaySnapshotCodec.Read(PaySnapshotCodec.Unpack(r.Snapshot)));
        var frequency = await db.Set<PayGroup>().AsNoTracking().Where(g => g.Id == run.PayGroupId).Select(g => g.Frequency).FirstAsync(ct).ConfigureAwait(false);
        await SetupFlagsAsync(run, flags, withHeld, lines, frequency, ct).ConfigureAwait(false);
        await LimitFlagsAsync(run, flags, lastDay, withHeld, lines, frequency, ct).ConfigureAwait(false);
        return flags;
    }

    /// <summary>
    /// S1.54b (CR-126 S1.54b detail; gaps G1, G8, G9; FR-HRM-PAY-11): the flags read from the saved results and their snapshots. <b>G1</b>: unpaid absent days in the
    /// result's inputs ask for the payroll officer's approval (<see cref="PayFlags.AbsentDeduction"/>). <b>G8</b>: counted deductions above the company's share of gross
    /// earnings (<c>hrm.pay.max_deduction_*</c>). <b>G9</b>: a wage below the minimum of the work location's region on the employee's last day in the run, read from the
    /// statutory table the company names (<c>hrm.pay.minimum_wage_*</c>). G8 and G9 are a warning or a blocking flag as each setting says; off or unset checks nothing.
    /// </summary>
    private async Task LimitFlagsAsync(PayRun run, Dictionary<Guid, List<string>> flags, Dictionary<Guid, DateOnly> lastDay, Dictionary<Guid, PaySnapshot> snapshots, Dictionary<Guid, List<SetupLine>> resultLines, string frequency, CancellationToken ct)
    {
        if (snapshots.Count == 0)
        {
            return;
        }

        foreach (var (id, snapshot) in snapshots)
        {
            // S1.82a: an early release only projects such a deduction; the officer approves it in the regular run that takes it. G6 A7: with no part of the salary that deducts it there is nothing to approve, whether that is named or right (R-3491).
            if (snapshot.EarlySalary is null && snapshot.Inputs.Where(i => i.Name == PayInputNames.UnpaidAbsentDays && i.Value is not null).Sum(i => i.Value!.Value) > 0m && PaySetupChecks.DeductsAbsence(snapshot))
            {
                flags[id].Add(PayFlags.AbsentDeduction);
            }
        }

        // Review S1.54b finding 3 (ruling: the recommendation recorded in CR-126 S1.54b detail h): the deduction limit and the minimum wage check a regular run only, as the
        // recovery cap applies to regular runs; a final settlement recovers what the leaver owes and an off-cycle or correction run pays part of a month.
        if (!PayLimitRules.AppliesTo(run.Kind))
        {
            return;
        }

        var deductionCheck = await TextSettingAsync(HrmSettingKeys.HrmPayMaxDeductionCheck, run.CompanyId, ct).ConfigureAwait(false);
        var wageCheck = await TextSettingAsync(HrmSettingKeys.HrmPayMinimumWageCheck, run.CompanyId, ct).ConfigureAwait(false);
        var deductionOn = deductionCheck is PayLimitRules.Warn or PayLimitRules.Block;
        var wageOn = wageCheck is PayLimitRules.Warn or PayLimitRules.Block;
        if (!deductionOn && !wageOn)
        {
            return;
        }

        var ids = snapshots.Keys.ToList();
        var paidDays = await db.Set<PayResult>().AsNoTracking().Where(r => r.PayRunId == run.Id && ids.Contains(r.EmploymentId))
            .ToDictionaryAsync(r => r.EmploymentId, r => r.PaidDays, ct).ConfigureAwait(false);
        Dictionary<Guid, List<LimitLine>> linesOf = [];
        foreach (var (employee, own) in resultLines.Where(l => snapshots.ContainsKey(l.Key)))
        {
            var snapshot = snapshots[employee];
            var versions = snapshot.Components.ToDictionary(c => c.ComponentId, c => c.Versions.LastOrDefault(v => v.ValidFrom <= snapshot.Run.PeriodEnd)?.Flags ?? new Dictionary<string, bool>());
            linesOf[employee] = [.. own.Select(l => new LimitLine(l.Code, l.Kind, l.Amount, l.PeriodStart is not null, versions.GetValueOrDefault(l.ComponentId) ?? new Dictionary<string, bool>()))];
        }

        if (deductionOn)
        {
            var percent = await DecimalSettingAsync(HrmSettingKeys.HrmPayMaxDeductionPercent, run.CompanyId, ct).ConfigureAwait(false);
            var higherPercent = await DecimalSettingAsync(HrmSettingKeys.HrmPayMaxDeductionHigherPercent, run.CompanyId, ct).ConfigureAwait(false);
            var higher = await ListSettingAsync(HrmSettingKeys.HrmPayMaxDeductionHigherComponents, run.CompanyId, ct).ConfigureAwait(false);
            var excluded = await ListSettingAsync(HrmSettingKeys.HrmPayMaxDeductionExcludedComponents, run.CompanyId, ct).ConfigureAwait(false);
            foreach (var (id, lines) in linesOf.Where(x => !snapshots[x.Key].InputsOnly))
            {
                // S1.82a (R-2105): this month's "already paid" line is pay received early, not a deduction from it; a balance carried from an earlier month counts.
                var received = snapshots[id].Inputs.Where(i => i.Provider == EarlySalaryRules.Provider && i.PeriodStart is null && i.ComponentId is not null).Select(i => i.ComponentId!.Value).ToHashSet();
                var codes = snapshots[id].Components.Where(c => received.Contains(c.ComponentId)).Select(c => c.Code).ToHashSet(StringComparer.Ordinal);
                if (PayLimitRules.DeductionLimit([.. lines.Where(l => l.Arrears || !codes.Contains(l.Code))], excluded, higher, percent, higherPercent) is { Above: true })
                {
                    flags[id].Add(deductionCheck == PayLimitRules.Block ? PayFlags.DeductionAboveLimitBlocking : PayFlags.DeductionAboveLimit);
                }
            }
        }

        if (wageOn)
        {
            var tableCode = await TextSettingAsync(HrmSettingKeys.HrmPayMinimumWageTable, run.CompanyId, ct).ConfigureAwait(false);
            var componentFlag = await TextSettingAsync(HrmSettingKeys.HrmPayMinimumWageComponentFlag, run.CompanyId, ct).ConfigureAwait(false);
            var proration = await TextSettingAsync(HrmSettingKeys.HrmPayMinimumWageProration, run.CompanyId, ct).ConfigureAwait(false) ?? PayLimitRules.ProrationPaidDays;
            var full = snapshots.Where(x => !x.Value.InputsOnly).ToList();
            var locationOf = full.ToDictionary(x => x.Key, x => x.Value.Assignments
                .Where(a => a.ValidFrom <= lastDay[x.Key] && (a.ValidTo is null || a.ValidTo > lastDay[x.Key])).OrderByDescending(a => a.ValidFrom).Select(a => a.LocationId).FirstOrDefault());
            var regions = await org.RegionsAsync([.. locationOf.Values.Where(l => l is not null).Select(l => l!.Value).Distinct()], ct).ConfigureAwait(false);
            var tables = new Dictionary<DateOnly, FrozenStatutoryTable?>();
            foreach (var (id, snapshot) in full)
            {
                if (snapshot.Rates is not null || frequency != PayPeriodRules.Monthly)
                {
                    // S1.75b (R-2066): converted pay is not compared with a statutory minimum. G6 A8 (R-3283): nor is the pay of a week or half a month with the minimum of a month.
                    flags[id].Add(PayFlags.MinimumWageUnknown);
                    continue;
                }

                var day = lastDay[id];
                if (!tables.TryGetValue(day, out var table))
                {
                    table = string.IsNullOrWhiteSpace(tableCode) ? null : await StatutoryTableReader.InForceAsync(db, run.CompanyId, tableCode.Trim(), day, ct).ConfigureAwait(false);
                    tables[day] = table;
                }

                var region = locationOf[id] is { } location && regions.TryGetValue(location, out var code) && !string.IsNullOrWhiteSpace(code) ? code : null;
                var (minimum, _, problem) = table is null ? (null, string.Empty, "missing") : ContributionTables.At(table.Table, region, rate: false);
                if (problem is not null || minimum is not { } monthly)
                {
                    flags[id].Add(PayFlags.MinimumWageUnknown);
                    continue;
                }

                var periodDays = snapshot.Run.PeriodEnd.DayNumber - snapshot.Run.PeriodStart.DayNumber + 1;
                if (PayLimitRules.MinimumWage(linesOf.GetValueOrDefault(id) ?? [], componentFlag, monthly, proration, paidDays.GetValueOrDefault(id), periodDays) is { Below: true })
                {
                    flags[id].Add(wageCheck == PayLimitRules.Block ? PayFlags.BelowMinimumWageBlocking : PayFlags.BelowMinimumWage);
                }
            }
        }
    }

    // ================================================================== flags list and resolution (Build item 2)

    public async Task<PeopleResult> FlagsAsync(Guid runId, string? flag, CancellationToken cancellationToken)
    {
        var (run, refusal) = await RunAsync(runId, PayRunPermissions.RunsRead, cancellationToken).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        if (flag is not null && !PayFlags.All.Contains(flag, StringComparer.Ordinal))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["flag"] = [FlagUnknown] });
        }

        var query = await scope.ApplyAsync(db.Set<PayRunEmployee>().AsNoTracking().Where(e => e.PayRunId == runId && (e.ValidationFlags.Length > 0 || e.Status == "excluded")),
            PayRunEmployeeAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var rows = await query.Select(e => new { e.EmploymentId, e.Status, e.ValidationFlags }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var listed = rows.Where(r => flag is null || r.ValidationFlags.Contains(flag)).OrderBy(r => r.EmploymentId).ToList();
        var shownIds = listed.Take(FlagsShown).Select(r => r.EmploymentId).ToList();
        var numbers = await db.Set<Employment>().AsNoTracking().Where(e => shownIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, e => e.EmployeeNo, cancellationToken).ConfigureAwait(false);
        // The months the last validation named: exactly what an acceptance covers (review S1.87 M1).
        var months = await LockedMonths.DaysAsync(db, [.. listed.Take(FlagsShown).SelectMany(r => PayFlags.LockedMonthsOf(r.ValidationFlags)).Distinct()], cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new Dictionary<string, object?>
        {
            ["runId"] = run!.Id,
            ["runNo"] = run.RunNo,
            ["status"] = run.Status,
            ["counts"] = Counts(rows.Where(r => r.Status != "excluded").Select(r => r.ValidationFlags)),
            ["blocking"] = rows.Count(r => r.Status != "excluded" && PayFlags.Open(r.ValidationFlags).Any(PayFlags.Stops)),
            ["excluded"] = rows.Count(r => r.Status == "excluded"),
            ["claimsLeftOut"] = await Expenses.ClaimInputProvider.LeftOutAsync(db, scope, Source, run, cancellationToken).ConfigureAwait(false), // R-3539: claims no run of this month will pay
            ["total"] = listed.Count,
            ["outside"] = await OutsideAsync(run, cancellationToken).ConfigureAwait(false), // G6 B27: people no run holds
            ["items"] = listed.Take(FlagsShown).Select(r => new Dictionary<string, object?>
            {
                ["employmentId"] = r.EmploymentId,
                ["employeeNo"] = numbers.GetValueOrDefault(r.EmploymentId),
                ["status"] = r.Status,
                ["flags"] = PayFlags.Raised(r.ValidationFlags),
                ["open"] = PayFlags.Open(r.ValidationFlags),
                ["accepted"] = PayFlags.AcceptedOf(r.ValidationFlags),
                ["approved"] = PayFlags.ApprovedOf(r.ValidationFlags),
                ["blocking"] = PayFlags.Open(r.ValidationFlags).Any(PayFlags.Stops),
                ["lockedMonths"] = PayFlags.LockedMonthsOf(r.ValidationFlags).Select(m => months[m]).OrderBy(m => m.End).Select(m => new { start = m.Start, end = m.End }).ToList(), // S1.87: the months behind the flag locked_month_unpaid
                ["taxWordParts"] = PayFlags.TaxWordParts(r.ValidationFlags), // G6 A9: the pay parts behind the flag tax_word_missing
                ["excludedAs"] = r.Status == "excluded" ? r.ValidationFlags.FirstOrDefault(f => f is PayFlags.Excluded or PayFlags.NotEligible) : null,
            }).ToList(),
        });
    }

    public async Task<PeopleResult> ResolveAsync(Guid runId, PayFlagResolveRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var action = request.Action?.Trim();
        if (action is null || !PayFlagActions.All.Contains(action, StringComparer.Ordinal))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["action"] = [action is null ? PersonService.Required : ActionUnknown] });
        }

        // S1.54b: an approval flag is approved with its own permission (the payroll officer's monthly approval of absent-day deductions), never with the override's.
        var permission = action != PayFlagActions.Accept ? PayRunPermissions.Run : PayFlags.ApprovalPermission(request.Flag?.Trim() ?? string.Empty) ?? PayRunPermissions.FlagsAccept;
        var (probe, refusal) = await RunAsync(runId, permission, cancellationToken).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        var listed = (request.EmploymentIds ?? []).Distinct().ToList();
        var reason = request.Reason?.Trim();
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (listed.Count == 0)
        {
            errors["employmentIds"] = [PersonService.Required];
        }
        else if (listed.Count > PayFlagResolveRequest.MaxEmployees)
        {
            errors["employmentIds"] = [TooMany];
        }

        if (action != PayFlagActions.Include && string.IsNullOrEmpty(reason))
        {
            errors["reason"] = [PersonService.Required];
        }
        else if (reason is { Length: > PayFlagResolveRequest.MaxReason })
        {
            errors["reason"] = [ReasonLong];
        }

        var flag = request.Flag?.Trim();
        if (action == PayFlagActions.Accept)
        {
            if (flag is null)
            {
                errors["flag"] = [PersonService.Required];
            }
            else if (flag != PayFlags.NotInPayGroup && !PayFlags.All.Contains(flag, StringComparer.Ordinal))
            {
                errors["flag"] = [FlagUnknown];
            }
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        if (action == PayFlagActions.Accept && PayFlags.IsBlocking(flag!))
        {
            return PeopleResult.Conflict(BlockingNotAccepted, new Dictionary<string, object?> { ["flag"] = flag });
        }

        var allowed = action == PayFlagActions.Accept ? Validatable : Excludable;
        if (!allowed.Contains(probe!.Status))
        {
            return PeopleResult.Conflict(NotResolvable, new Dictionary<string, object?> { ["status"] = probe.Status });
        }

        if (await RunningAsync(probe, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Conflict(PayRunService.Calculating);
        }

        var user = actor.UserId;
        var now = clock.UtcNow;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var run = await LockAsync(runId, cancellationToken).ConfigureAwait(false);
            if (!allowed.Contains(run.Status) || run.RowVersion != probe.RowVersion)
            {
                return PeopleResult.Conflict(run.RowVersion != probe.RowVersion ? PayRunService.Calculating : NotResolvable, new Dictionary<string, object?> { ["status"] = run.Status });
            }

            var outside = action == PayFlagActions.Accept && flag == PayFlags.NotInPayGroup; // G6 B27: these people have no row in the run
            var query = await scope.ApplyAsync(db.Set<PayRunEmployee>().Where(e => e.PayRunId == runId && listed.Contains(e.EmploymentId)), PayRunEmployeeAccess.Scope, "read", Source, cancellationToken)
                .ConfigureAwait(false);
            var rows = outside ? [] : await query.ToListAsync(cancellationToken).ConfigureAwait(false);
            if (!outside && rows.Count != listed.Count)
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["employmentIds"] = [PayRunService.NotInRun] });
            }

            var outcome = action switch
            {
                _ when outside => await AcceptOutsideAsync(run, listed, reason!, tx.GetDbTransaction(), cancellationToken).ConfigureAwait(false),
                PayFlagActions.Exclude => await ExcludeAsync(run, rows, reason!, now, user, cancellationToken).ConfigureAwait(false),
                PayFlagActions.Include => await IncludeAsync(run, rows, now, user, cancellationToken).ConfigureAwait(false),
                _ => await AcceptAsync(run, rows, flag!, reason!, now, user, tx.GetDbTransaction(), cancellationToken).ConfigureAwait(false),
            };
            if (outcome is not null)
            {
                return outcome;
            }

            var facts = new Dictionary<string, object?> { ["action"] = action, ["flag"] = flag, ["employees"] = listed.Count, ["reason"] = reason };
            if (outside)
            {
                facts["employmentIds"] = listed; // read again by every later run (OutsidePayGroups)
            }

            run.StageLog = PayCalculator.Stage(run.StageLog, "flags_resolved", now, user, facts);
            EmploymentApplier.Bump(run, now, user);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await MirrorAsync(run, now, user, cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: new Dictionary<string, object?>
            {
                ["id"] = run.Id,
                ["status"] = run.Status,
                ["action"] = action,
                ["flag"] = flag,
                ["employees"] = listed.Count,
                ["employeeCount"] = run.EmployeeCount,
                ["rowVersion"] = run.RowVersion,
            });
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.ExclusionViolation })
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(PayRunService.EmployeeConflict);
        }
    }

    /// <summary>
    /// Takes the employees out of the run with the reason: their results are removed as for an employee no longer eligible (S1.35b) and the run's totals follow
    /// the employees left; a validated run is calculated again (it must pass validation again). The reason is in the audit log.
    /// </summary>
    private async Task<PeopleResult?> ExcludeAsync(PayRun run, List<PayRunEmployee> rows, string reason, DateTimeOffset now, Guid user, CancellationToken ct)
    {
        if (rows.FirstOrDefault(r => r.Status is "excluded" or "held") is { } done)
        {
            return PeopleResult.Conflict(AlreadyExcluded, new Dictionary<string, object?> { ["employmentId"] = done.EmploymentId, ["status"] = done.Status });
        }

        await PayCalculator.RemoveResultsAsync(db, providers, run.Id, rows, PayFlags.Excluded, now, user, ct).ConfigureAwait(false);
        await OffCycle.PaymentRunSources.ReleaseAsync(db, run, [.. rows.Select(r => r.EmploymentId)], now, user, ct).ConfigureAwait(false); // S1.62b: their claims and holds wait for another run
        await EarlySalary.EarlySalaryLedger.CancelAsync(db, run, [.. rows.Select(r => r.EmploymentId)], now, user, ct).ConfigureAwait(false); // S1.82a: their reservations are let go
        await Expenses.ExpenseSettlement.RetryLateAsync(db, [.. rows.Select(r => r.EmploymentId)], await applier.TodayAsync(run.CompanyId, now, ct).ConfigureAwait(false), now, user, ct).ConfigureAwait(false);
        await audit.RecordAsync("hrm.pay_run.employees_excluded", PayRunEvents.AggregateType, run.Id,
            new { pay_run_id = run.Id, run_no = run.RunNo, employment_ids = rows.Select(r => r.EmploymentId).ToList(), reason }, db.Database.CurrentTransaction!.GetDbTransaction(), ct).ConfigureAwait(false);
        if (run.Status is "calculated" or "validated")
        {
            await TotalsAsync(run, ct).ConfigureAwait(false);
            run.Status = "calculated";
        }

        return null;
    }

    /// <summary>
    /// Puts excluded employees back (review S1.35b finding 5: an employee excluded as not eligible who is eligible again): they must be eligible for the run now;
    /// their row waits to be calculated, so a calculated or validated run returns to <c>created</c> (its totals and every employee's flags are cleared) and is
    /// calculated again with them.
    /// </summary>
    private async Task<PeopleResult?> IncludeAsync(PayRun run, List<PayRunEmployee> rows, DateTimeOffset now, Guid user, CancellationToken ct)
    {
        if (rows.FirstOrDefault(r => r.Status != "excluded") is { } notOut)
        {
            return PeopleResult.Conflict(NotExcluded, new Dictionary<string, object?> { ["employmentId"] = notOut.EmploymentId, ["status"] = notOut.Status });
        }

        var eligible = (await builder.EligibleAsync(await builder.ContextAsync(run, ct).ConfigureAwait(false), ct).ConfigureAwait(false)).ToHashSet();
        var outside = rows.Where(r => !eligible.Contains(r.EmploymentId)).Select(r => r.EmploymentId).ToList();
        if (outside.Count > 0)
        {
            return PeopleResult.Conflict(NotEligible, new Dictionary<string, object?> { ["employmentIds"] = outside });
        }

        foreach (var row in rows)
        {
            row.Status = "included";
            row.RunStatus = "created";
            row.ValidationFlags = [];
            EmploymentApplier.Bump(row, now, user);
        }

        if (run.Status is "calculated" or "validated")
        {
            run.Status = "created";
            run.TotalGross = null;
            run.TotalNet = null;
            run.TotalEmployer = null;
            run.EmployeeCount = null;
            foreach (var other in await db.Set<PayRunEmployee>().Where(e => e.PayRunId == run.Id && e.Status != "excluded" && e.ValidationFlags.Length > 0).ToListAsync(ct).ConfigureAwait(false))
            {
                other.ValidationFlags = [];
                EmploymentApplier.Bump(other, now, user);
            }
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return null;
    }

    /// <summary>
    /// Accepts a warning of each listed employee with the reason (an override): each acceptance is a security event of kind <c>override</c> for the FR-XM-32
    /// exception report, with the permission, the run, the employment, the flag and the reason.
    /// </summary>
    private async Task<PeopleResult?> AcceptAsync(PayRun run, List<PayRunEmployee> rows, string flag, string reason, DateTimeOffset now, Guid user, System.Data.Common.DbTransaction tx, CancellationToken ct)
    {
        if (rows.FirstOrDefault(r => !PayFlags.Open(r.ValidationFlags).Contains(flag, StringComparer.Ordinal)) is { } notRaised)
        {
            return PeopleResult.Conflict(FlagNotRaised, new Dictionary<string, object?> { ["employmentId"] = notRaised.EmploymentId, ["flag"] = flag });
        }

        // S1.54b: an approval is never given for one's own pay (FR-XM-32).
        var approval = PayFlags.ApprovalPermission(flag);
        if (approval is not null)
        {
            var ids = rows.Select(r => r.EmploymentId).ToList();
            if (await Access.OwnRows.OfPerson(db, user).Where(e => ids.Contains(e.Id)).Select(e => (Guid?)e.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false) is { } own)
            {
                return PeopleResult.Conflict(OwnPay, new Dictionary<string, object?> { ["employmentId"] = own, ["flag"] = flag });
            }
        }

        foreach (var row in rows)
        {
            row.ValidationFlags = [.. row.ValidationFlags, PayFlags.AcceptedPrefix + flag];
            EmploymentApplier.Bump(row, now, user);
            await audit.RecordAsync(approval is null ? "hrm.pay_run.flag_accepted" : "hrm.pay_run.flag_approved", "hrm.pay_run_employee", row.Id, new
            {
                kind = approval is null ? "override" : "approval",
                permission = approval ?? PayRunPermissions.FlagsAccept,
                pay_run_id = run.Id,
                run_no = run.RunNo,
                employment_id = row.EmploymentId,
                flag,
                reason,
            }, tx, ct).ConfigureAwait(false);
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return null;
    }

    // ================================================================== variance report (Build item 3)

    public async Task<PeopleResult> VarianceAsync(Guid runId, Guid? compareTo, Guid? employmentId, int? limit, CancellationToken cancellationToken)
    {
        var (found, refusal) = await RunAsync(runId, PayRunPermissions.ResultsRead, cancellationToken).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        var run = found!;

        PayRun? baseline;
        if (compareTo is { } other)
        {
            baseline = await db.Set<PayRun>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == other, cancellationToken).ConfigureAwait(false);
            if (baseline is null || baseline.Id == run.Id || baseline.CompanyId != run.CompanyId || !PayVarianceReader.Final.Contains(baseline.Status)
                || !await scope.AllowsAsync(baseline, PayRunAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["compareTo"] = [CompareToInvalid] });
            }
        }
        else
        {
            baseline = await variance.BaselineAsync(run, cancellationToken).ConfigureAwait(false);
        }

        var take = Math.Clamp(limit ?? 200, 1, 1000);
        var view = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["runId"] = run.Id,
            ["runNo"] = run.RunNo,
            ["status"] = run.Status,
            ["currencyCode"] = run.CurrencyCode,
            ["compareTo"] = baseline is null ? null : new Dictionary<string, object?> { ["id"] = baseline.Id, ["runNo"] = baseline.RunNo, ["payPeriodId"] = baseline.PayPeriodId, ["status"] = baseline.Status },
        };
        if (baseline is null)
        {
            view["employees"] = Array.Empty<object>();
            view["total"] = 0;
            await AddEarlyPaidAsync(view, run, employmentId, take, cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: view);
        }

        // Every amount of the report is salary-class data of the results (GHR-06), decided per row (review S1.38a finding 2): an employee is in the report only
        // when the caller's data scope covers their results in both runs and the salary class is readable on each; none readable is a refusal, as for the trace.
        var visible = await (await scope.ApplyAsync(db.Set<PayResult>().AsNoTracking().Where(r => r.PayRunId == run.Id || r.PayRunId == baseline.Id), PayResultAccess.Scope, "read", Source, cancellationToken)
            .ConfigureAwait(false)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var plan = await fields.PlanAsync(PayResultAccess.Fields, PayResultAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var access = await plan.ResolveAsync(visible, Source, cancellationToken).ConfigureAwait(false);
        var hidden = visible.Where((r, i) => access[i].Of("net") < FieldAccessLevel.ReadOnly).Select(r => r.EmploymentId).ToHashSet();
        var scoped = visible.Select(r => r.EmploymentId).ToHashSet();
        var everyResult = await db.Set<PayResult>().AsNoTracking().Where(r => r.PayRunId == run.Id || r.PayRunId == baseline.Id).Select(r => r.EmploymentId).ToListAsync(cancellationToken).ConfigureAwait(false);
        var outside = everyResult.Where(id => !scoped.Contains(id)).ToHashSet(); // an employee with one result outside the scope is left out whole
        var readable = scoped.Where(id => !hidden.Contains(id) && !outside.Contains(id)).ToList();
        if (everyResult.Count > 0 && readable.Count == 0)
        {
            return PeopleResult.Forbidden(VarianceSalaryClass);
        }
        var all = (await variance.CompareAsync(run.Id, baseline.Id, readable, cancellationToken).ConfigureAwait(false))
            .Where(e => employmentId is null || e.EmploymentId == employmentId).ToList();
        var page = all.OrderByDescending(e => Math.Abs(e.NetDifference)).ThenBy(e => e.EmploymentId).Take(take).ToList();
        var causes = await variance.CausesAsync(run.Id, baseline.Id, page, cancellationToken).ConfigureAwait(false);
        var pageIds = page.Select(e => e.EmploymentId).ToList();
        var numbers = await db.Set<Employment>().AsNoTracking().Where(e => pageIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, e => e.EmployeeNo, cancellationToken).ConfigureAwait(false);
        var current = all.Sum(e => e.Net);
        var previous = all.Sum(e => e.PreviousNet);
        view["totals"] = new Dictionary<string, object?>
        {
            ["net"] = current,
            ["previousNet"] = previous,
            ["alreadyPaid"] = all.Sum(e => e.AlreadyPaid), // S1.82a (R-2177): the nets are compared before it
            ["previousAlreadyPaid"] = all.Sum(e => e.PreviousAlreadyPaid),
            ["difference"] = current - previous,
            ["percent"] = PayVarianceRules.Percent(current, previous),
            ["gross"] = all.Sum(e => e.Gross),
            ["previousGross"] = all.Sum(e => e.PreviousGross),
        };
        view["total"] = all.Count;
        view["changed"] = all.Count(e => e.NetDifference != 0m || e.Components.Any(c => c.Current != c.Previous));
        view["employees"] = page.Select(e => new Dictionary<string, object?>
        {
            ["employmentId"] = e.EmploymentId,
            ["employeeNo"] = numbers.GetValueOrDefault(e.EmploymentId),
            ["resultId"] = e.ResultId,
            ["previousResultId"] = e.PreviousResultId,
            ["trace"] = e.ResultId is { } id ? $"/api/hrm/pay-results/{id}/trace" : null,
            ["previousTrace"] = e.PreviousResultId is { } before ? $"/api/hrm/pay-results/{before}/trace" : null,
            ["gross"] = e.Gross,
            ["previousGross"] = e.PreviousGross,
            ["net"] = e.Net,
            ["previousNet"] = e.PreviousNet,
            ["alreadyPaid"] = e.AlreadyPaid,
            ["previousAlreadyPaid"] = e.PreviousAlreadyPaid,
            ["difference"] = e.NetDifference,
            ["percent"] = PayVarianceRules.Percent(e.Net, e.PreviousNet),
            ["causes"] = causes[e.EmploymentId].Causes,
            ["components"] = e.Components.Select(c => new Dictionary<string, object?>
            {
                ["componentId"] = c.ComponentId,
                ["code"] = c.Code,
                ["kind"] = c.Kind,
                ["current"] = c.Current,
                ["previous"] = c.Previous,
                ["difference"] = c.Current - c.Previous,
                ["percent"] = PayVarianceRules.Percent(c.Current, c.Previous),
                ["cause"] = causes[e.EmploymentId].Components.GetValueOrDefault(c.ComponentId),
            }).ToList(),
        }).ToList();
        if (page.Count > 0)
        {
            await accessLog.RecordAsync("hrm.pay_results", employmentId is null ? null : page[0].ResultId ?? page[0].PreviousResultId, ["gross", "net", "lines.amount"], "view", page.Count, cancellationToken)
                .ConfigureAwait(false); // before the answer (FR-KRN-AUD-02)
        }

        return new PeopleResult(PeopleOutcome.Done, Body: view);
    }

    /// <summary>
    /// S1.82b (R-2302): with no earlier run to compare with, the report still says per person what the run takes off for early payments. The same rows and fields as the report itself: the caller's
    /// data scope, the salary class on each result, and an access log entry. Nothing is added when the run takes nothing off, or the caller may read the amounts of nobody.
    /// </summary>
    private async Task AddEarlyPaidAsync(Dictionary<string, object?> view, PayRun run, Guid? employmentId, int take, CancellationToken ct)
    {
        var taken = await EarlySalary.EarlySalaryLedger.LinesByRunsAsync(db, [run.Id], ct).ConfigureAwait(false);
        if (taken.Count == 0)
        {
            return;
        }

        var ids = taken.Keys.ToList();
        var visible = await (await scope.ApplyAsync(db.Set<PayResult>().AsNoTracking().Where(r => ids.Contains(r.Id)), PayResultAccess.Scope, "read", Source, ct).ConfigureAwait(false))
            .ToListAsync(ct).ConfigureAwait(false);
        var plan = await fields.PlanAsync(PayResultAccess.Fields, PayResultAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        var access = await plan.ResolveAsync(visible, Source, ct).ConfigureAwait(false);
        var readable = visible.Where((r, i) => access[i].Of("net") >= FieldAccessLevel.ReadOnly && (employmentId is null || r.EmploymentId == employmentId))
            .Select(r => (Result: r, Paid: taken[r.Id].Sum(l => l.Amount))).OrderByDescending(x => x.Paid).ThenBy(x => x.Result.EmploymentId).ToList();
        if (readable.Count == 0)
        {
            return;
        }

        var page = readable.Take(take).ToList();
        var pageIds = page.Select(x => x.Result.EmploymentId).ToList();
        var numbers = await db.Set<Employment>().AsNoTracking().Where(e => pageIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, e => e.EmployeeNo, ct).ConfigureAwait(false);
        view["earlyPaid"] = new Dictionary<string, object?>
        {
            ["total"] = readable.Count,
            ["alreadyPaid"] = readable.Sum(x => x.Paid),
            ["employees"] = page.Select(x => new Dictionary<string, object?>
            {
                ["employmentId"] = x.Result.EmploymentId, ["employeeNo"] = numbers.GetValueOrDefault(x.Result.EmploymentId), ["resultId"] = x.Result.Id, ["alreadyPaid"] = x.Paid,
            }).ToList(),
        };
        await accessLog.RecordAsync("hrm.pay_results", employmentId is null ? null : page[0].Result.Id, ["lines.amount"], "view", page.Count, ct).ConfigureAwait(false); // before the answer (FR-KRN-AUD-02)
    }

    // ================================================================== review and the approval request (Build items 4 and 5)

    public async Task<PeopleResult> ReviewAsync(Guid runId, PayRunReviewRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var comment = request.Comment?.Trim();
        if (comment is { Length: > PayFlagResolveRequest.MaxReason })
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["comment"] = [CommentLong] });
        }

        var (probe, refusal) = await RunAsync(runId, PayRunPermissions.Run, cancellationToken).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        if (probe!.Status != "validated")
        {
            return PeopleResult.Conflict(NotReviewable, new Dictionary<string, object?> { ["status"] = probe.Status });
        }

        var user = actor.UserId;
        var now = clock.UtcNow;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var run = await LockAsync(runId, cancellationToken).ConfigureAwait(false);
            if (run.Status != "validated" || run.RowVersion != probe.RowVersion)
            {
                return PeopleResult.Conflict(NotReviewable, new Dictionary<string, object?> { ["status"] = run.Status });
            }

            var preparers = await SubjectsAsync(db, run, cancellationToken).ConfigureAwait(false);
            var (document, dual, values, leftOut) = await ReviewDocumentOfAsync(run, preparers, user, now, comment, cancellationToken).ConfigureAwait(false);
            var hash = Convert.ToHexStringLower(SHA256.HashData(PaySnapshotCodec.Canonical(JsonSerializer.SerializeToElement(document, JsonSerializerOptions.Web))));
            WorkflowStarted started;
            var resubmitted = false;
            if (run.WorkflowInstanceId is { } returned)
            {
                // A returned request goes back on its own route; it keeps its excluded people, so somebody who prepared the run since cannot be added (FR-XM-32).
                var earlier = LastEntry(run.StageLog, "in_review")?["subjects"] as JsonArray;
                var known = (earlier ?? []).Select(n => Guid.TryParse(n?.GetValue<string>(), out var g) ? g : Guid.Empty).ToHashSet();
                if (preparers.Any(p => !known.Contains(p)))
                {
                    return PeopleResult.Conflict(WithdrawReturnedFirst, new Dictionary<string, object?> { ["instanceId"] = returned });
                }

                started = await workflow.ResubmitAsync(PayRunEvents.ApprovalDocumentType, run.Id, values, leftOut, tx.GetDbTransaction(), cancellationToken).ConfigureAwait(false);
                resubmitted = true;
            }
            else
            {
                started = await workflow.StartAsync(new WorkflowStartRequest(PayRunEvents.ApprovalDocumentType, run.Id, run.CompanyId, preparers, values) { RouteOnly = leftOut }, tx.GetDbTransaction(), cancellationToken)
                    .ConfigureAwait(false);
            }

            // S1.82a (R-2175, FR-XM-32): a request nobody may decide would only wait and escalate. The transaction is dropped, so the run stays validated and no request is left behind.
            if (run.Kind == PayRunKinds.EarlySalary && started.CannotAssign == WorkflowStarted.OnlyExcluded)
            {
                db.ChangeTracker.Clear();
                return PeopleResult.Conflict(EarlySalary.EarlySalaryRuns.NobodyToApprove);
            }

            run.Status = "in_review";
            run.WorkflowInstanceId = started.InstanceId;
            run.StageLog = PayCalculator.Stage(run.StageLog, "in_review", now, user, new Dictionary<string, object?>
            {
                ["instanceId"] = started.InstanceId,
                ["resubmitted"] = resubmitted,
                ["dualApproval"] = dual,
                ["subjects"] = preparers,
                ["documentHash"] = hash,
                ["document"] = document,
            });
            EmploymentApplier.Bump(run, now, user);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await MirrorAsync(run, now, user, cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Pending, Body: new Dictionary<string, object?>
            {
                ["id"] = run.Id,
                ["status"] = run.Status,
                ["instanceId"] = started.InstanceId,
                ["openTaskIds"] = started.OpenTaskIds,
                ["dualApproval"] = dual,
                ["documentHash"] = hash,
                ["rowVersion"] = run.RowVersion,
            });
        }
        catch (WorkflowException ex)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(ex.ErrorKey, ex.Details.Count == 0 ? null : new Dictionary<string, object?> { ["details"] = ex.Details });
        }
        catch (Exception ex) when ((ex as PostgresException ?? ex.InnerException as PostgresException) is { SqlState: PostgresErrorCodes.DeadlockDetected })
        {
            // A withdraw of the same returned request took the locks the other way round (review S1.38a finding 9; R-050): the caller tries again.
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(WorkflowBusy);
        }
    }

    /// <summary>
    /// The review document (Build item 4): totals, counts, flags, the comparison and its largest changes (employee numbers, percent and causes, never an
    /// employee's amount: those stay salary-class data of the variance report), whether two approvers are needed, the fingerprint of the results and who
    /// prepared the run; and the values the approval route may test.
    /// </summary>
    private async Task<(Dictionary<string, object?> Document, bool Dual, Dictionary<string, JsonElement> Values, IReadOnlyList<string> LeftOut)> ReviewDocumentOfAsync(PayRun run, List<Guid> preparers, Guid user, DateTimeOffset now, string? comment, CancellationToken ct)
    {
        var group = await db.Set<PayGroup>().AsNoTracking().FirstAsync(g => g.Id == run.PayGroupId, ct).ConfigureAwait(false);
        var period = await db.Set<PayPeriod>().AsNoTracking().FirstAsync(p => p.Id == run.PayPeriodId, ct).ConfigureAwait(false);
        var rows = await db.Set<PayRunEmployee>().AsNoTracking().Where(e => e.PayRunId == run.Id).Select(e => new { e.Status, e.ValidationFlags }).ToListAsync(ct).ConfigureAwait(false);
        var active = rows.Where(r => r.Status is not ("excluded" or "held")).ToList();
        var baseline = await variance.BaselineAsync(run, ct).ConfigureAwait(false);
        var totalNet = run.TotalNet ?? 0m;
        decimal? previousNet = null;
        decimal? percent = null;
        // S1.82a (R-2177): the month's net before "already paid" is what the approval threshold and the comparison look at, with or without a comparison run.
        var early = (await EarlySalary.EarlySalaryLedger.LinesByRunsAsync(db, [run.Id], ct).ConfigureAwait(false)).Values.Select(own => own.Sum(l => l.Amount)).ToList();
        var alreadyPaid = early.Sum();
        int? previouslyPaid = null;
        var top = new List<Dictionary<string, object?>>();
        if (baseline is not null)
        {
            var all = await variance.CompareAsync(run.Id, baseline.Id, null, ct).ConfigureAwait(false);
            previousNet = all.Sum(e => e.PreviousNet);
            previouslyPaid = all.Count(e => e.PreviousNet != 0m);
            percent = PayVarianceRules.Percent(totalNet + alreadyPaid, previousNet.Value);
            var largest = all.Where(e => e.NetDifference != 0m).OrderByDescending(e => Math.Abs(e.NetDifference)).ThenBy(e => e.EmploymentId).Take(ReviewTop).ToList();
            var causes = await variance.CausesAsync(run.Id, baseline.Id, largest, ct).ConfigureAwait(false);
            var ids = largest.Select(e => e.EmploymentId).ToList();
            var numbers = await db.Set<Employment>().AsNoTracking().Where(e => ids.Contains(e.Id)).ToDictionaryAsync(e => e.Id, e => e.EmployeeNo, ct).ConfigureAwait(false);
            top.AddRange(largest.Select(e => new Dictionary<string, object?>
            {
                ["employmentId"] = e.EmploymentId,
                ["employeeNo"] = numbers.GetValueOrDefault(e.EmploymentId),
                ["causes"] = causes[e.EmploymentId].Causes, // no amount or percent of one person here (review S1.38a finding 5): those are in the variance report
            }));
        }

        var dualPercent = await DecimalSettingAsync(HrmSettingKeys.HrmPayDualApprovalVariancePercent, run.CompanyId, ct).ConfigureAwait(false);
        var aboveThreshold = group.ApprovalThreshold is { } threshold && totalNet + alreadyPaid > threshold;
        var dual = PayVarianceRules.DualRequired(totalNet, group.ApprovalThreshold, previousNet, dualPercent, alreadyPaid);
        var paidPreparers = run.Kind == PayRunKinds.EarlySalary ? await PaidPreparersAsync(db, run, user, ct).ConfigureAwait(false) : []; // S1.82a (R-2175)
        var warningsOpen = active.Count(r => PayFlags.Open(r.ValidationFlags).Any(PayFlags.IsWarning));
        var accepted = active.Sum(r => PayFlags.AcceptedOf(r.ValidationFlags).Count);
        var fingerprint = await FingerprintAsync(run.Id, ct).ConfigureAwait(false);
        var document = new Dictionary<string, object?>
        {
            ["format"] = "pay-review-v1",
            ["runId"] = run.Id,
            ["runNo"] = run.RunNo,
            ["companyId"] = run.CompanyId,
            ["payGroupId"] = group.Id,
            ["payGroupCode"] = group.Code,
            ["payPeriodId"] = period.Id,
            ["periodNo"] = period.PeriodNo,
            ["periodStart"] = period.StartDate,
            ["periodEnd"] = period.EndDate,
            ["currencyCode"] = run.CurrencyCode,
            ["totals"] = new Dictionary<string, object?> { ["gross"] = run.TotalGross, ["net"] = run.TotalNet, ["employer"] = run.TotalEmployer },
            ["employees"] = new Dictionary<string, object?>
            {
                ["paid"] = run.EmployeeCount,
                ["excluded"] = rows.Count(r => r.Status == "excluded"),
                ["held"] = rows.Count(r => r.Status == "held"),
            },
            ["flags"] = Counts(active.Select(r => r.ValidationFlags)),
            ["warningsOpen"] = warningsOpen,
            ["accepted"] = accepted,
            ["comparison"] = baseline is null ? null : new Dictionary<string, object?>
            {
                ["runId"] = baseline.Id,
                ["runNo"] = baseline.RunNo,
                ["totalNet"] = previousNet,
                ["percent"] = percent,
                ["alreadyPaid"] = alreadyPaid,
                ["largest"] = top,
            },
            ["aboveApprovalThreshold"] = aboveThreshold,
            ["dualApproval"] = dual,
            ["resultsFingerprint"] = fingerprint,
            ["preparedBy"] = preparers,
            ["preparersPaid"] = paidPreparers,
            ["alreadyPaid"] = alreadyPaid,
            ["reviewedBy"] = user,
            ["reviewedAt"] = now.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            ["comment"] = comment,
        };

        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["company"] = Json(run.CompanyId.ToString()),
            ["run_no"] = Json(run.RunNo),
            ["pay_group"] = Json(group.Code),
            ["period_no"] = Json(period.PeriodNo),
            ["period_start"] = Json(period.StartDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            ["period_end"] = Json(period.EndDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            ["currency"] = Json(run.CurrencyCode),
            ["employee_count"] = Json(run.EmployeeCount ?? 0),
            ["total_net"] = Json(totalNet),
            ["dual_approval"] = Json(dual),
            ["warnings_open"] = Json(warningsOpen),
            ["flags_accepted"] = Json(accepted),
            ["excluded"] = Json(rows.Count(r => r.Status == "excluded")),
            ["results_fingerprint"] = Json(fingerprint),
        };
        if (run.Kind == PayRunKinds.EarlySalary)
        {
            values["preparer_paid"] = Json(paidPreparers.Count > 0);
        }

        if (alreadyPaid > 0m)
        {
            values["already_paid"] = Json(alreadyPaid);
        }

        if (previousNet is { } before)
        {
            values["previous_total_net"] = Json(before);
        }

        if (percent is { } change)
        {
            values["variance_percent"] = Json(change);
        }

        // R-2690: a total of one person is that person's pay; the request leaves it out and the run's page, which asks a phone, shows it.
        var paid = await db.Set<PayResult>().AsNoTracking().CountAsync(r => r.PayRunId == run.Id && r.Net != 0m, ct).ConfigureAwait(false);
        return (document, dual, values, PayVarianceRules.LeftOut(paid, previouslyPaid, early.Count(e => e != 0m)));
    }

    public async Task<PeopleResult> ReviewDocumentAsync(Guid runId, CancellationToken cancellationToken)
    {
        var (run, refusal) = await RunAsync(runId, PayRunPermissions.RunsRead, cancellationToken).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        if (LastEntry(run!.StageLog, "in_review") is not { } entry)
        {
            return PeopleResult.Conflict(NotReviewed, new Dictionary<string, object?> { ["status"] = run.Status });
        }

        // The totals of the reviewed run follow the rule of the run's own page (S1.93, R-2841).
        var amounts = await PayRunAmounts.TotalsAsync(fields, db, run, cancellationToken).ConfigureAwait(false);
        if (amounts)
        {
            await accessLog.RecordAsync("hrm.pay_runs", run.Id, ["total_gross", "total_net", "total_employer"], "view", 1, cancellationToken).ConfigureAwait(false);
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new Dictionary<string, object?>
        {
            ["runId"] = run.Id,
            ["status"] = run.Status,
            ["instanceId"] = run.WorkflowInstanceId,
            ["reviewedAt"] = entry["at"]?.GetValue<string>(),
            ["reviewedBy"] = entry["by"]?.GetValue<string>(),
            ["dualApproval"] = entry["dualApproval"]?.GetValue<bool>(),
            ["documentHash"] = entry["documentHash"]?.GetValue<string>(),
            ["document"] = JsonSerializer.Deserialize<JsonElement>((amounts ? entry["document"] : PayRunAmounts.WithoutAmounts(entry["document"]))?.ToJsonString() ?? "null"),
        });
    }

    // ================================================================== shared

    /// <summary>The run (permission, then the caller's data scope); a refusal otherwise.</summary>
    private async Task<(PayRun? Run, PeopleResult? Refusal)> RunAsync(Guid runId, string permission, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(permission, ct).ConfigureAwait(false))
        {
            return (null, PeopleResult.Forbidden());
        }

        var run = await db.Set<PayRun>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == runId, ct).ConfigureAwait(false);
        if (run is null || !await scope.AllowsActionAsync(run, PayRunAccess.Scope, permission, Source, ct).ConfigureAwait(false))
        {
            return (null, PeopleResult.NotFound);
        }

        return (run, null); // S1.39b: every kind of run goes through the same stages (FR-HRM-PAY-15)
    }

    /// <summary>The run row held for this transaction (every stage move holds it, as the calculation does).</summary>
    private async Task<PayRun> LockAsync(Guid runId, CancellationToken ct)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.pay_runs where id = {runId} for update", ct).ConfigureAwait(false);
        return await db.Set<PayRun>().FirstAsync(r => r.Id == runId, ct).ConfigureAwait(false);
    }

    /// <summary>Whether a lane of the run's last calculation request is still queued or running.</summary>
    private async Task<bool> RunningAsync(PayRun run, CancellationToken ct) =>
        PayCalculator.LastRequest(run.StageLog) is { } last
        && (await jobs.StatesAsync(last.JobRunIds, ct).ConfigureAwait(false)).Any(j => j.Status is "queued" or "running");

    /// <summary>The run's totals from its saved results (after an exclusion).</summary>
    private async Task TotalsAsync(PayRun run, CancellationToken ct)
    {
        var totals = await db.Set<PayResult>().AsNoTracking().Where(r => r.PayRunId == run.Id)
            .GroupBy(_ => 1).Select(g => new { Gross = g.Sum(r => r.Gross), Net = g.Sum(r => r.Net), Employer = g.Sum(r => r.EmployerCost), Count = g.Count() })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        run.TotalGross = totals?.Gross ?? 0m;
        run.TotalNet = totals?.Net ?? 0m;
        run.TotalEmployer = totals?.Employer ?? 0m;
        run.EmployeeCount = totals?.Count ?? 0;
    }

    /// <summary>Keeps the employees' copy of the run's status in step (excluded rows keep <c>cancelled</c>, so the exclusion constraint ignores them).</summary>
    public static Task MirrorAsync(HrmDbContext db, PayRun run, DateTimeOffset now, Guid user, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync(
            $"update hrm.pay_run_employees set run_status = {run.Status}, updated_at = {now}, updated_by = {user}, row_version = row_version + 1 where pay_run_id = {run.Id} and status <> 'excluded' and run_status <> {run.Status}",
            ct);

    private Task MirrorAsync(PayRun run, DateTimeOffset now, Guid user, CancellationToken ct) => MirrorAsync(db, run, now, user, ct);

    /// <summary>
    /// A fingerprint of the run's results (SHA-256 of every result id with its row version, its gross, deductions, net and employer cost, and the count and sum of
    /// its lines, in id order; review S1.38b finding 5): the review document and the approval check that no result changed between review and approval, and
    /// S1.38b's lock, that none changed after approval, also when a change did not touch the row version.
    /// </summary>
    public static async Task<string> FingerprintAsync(HrmDbContext db, Guid runId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var rows = await db.Database.SqlQuery<FingerprintRow>($"""
            select r.id as "Id", r.row_version as "RowVersion", r.gross as "Gross", r.deductions as "Deductions", r.net as "Net", r.employer_cost as "Employer",
                   l.lines as "Lines", l.total as "Total"
            from hrm.pay_results r
            cross join lateral (select count(*)::bigint as lines, coalesce(sum(x.amount), 0) as total from hrm.pay_result_lines x
                                where x.company_id = r.company_id and x.result_id = r.id) l
            where r.pay_run_id = {runId}
            order by r.id
            """).ToListAsync(ct).ConfigureAwait(false);
        var text = string.Join('\n', rows.Select(r => string.Join(':', r.Id.ToString("D"), r.RowVersion.ToString(CultureInfo.InvariantCulture), Money(r.Gross), Money(r.Deductions),
            Money(r.Net), Money(r.Employer), r.Lines.ToString(CultureInfo.InvariantCulture), Money(r.Total))));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

        static string Money(decimal d) => d.ToString("0.0000", CultureInfo.InvariantCulture);
    }

    /// <summary>A result as the fingerprint reads it.</summary>
    private sealed record FingerprintRow(Guid Id, long RowVersion, decimal Gross, decimal Deductions, decimal Net, decimal Employer, long Lines, decimal Total);

    private Task<string> FingerprintAsync(Guid runId, CancellationToken ct) => FingerprintAsync(db, runId, ct);

    /// <summary>Everybody who created, calculated, validated or resolved flags of the run (they never approve it, FR-XM-32).</summary>
    public static List<Guid> Preparers(JsonDocument log) =>
        [.. PayCalculator.Entries(log).Where(e => PreparingStages.Contains(e["stage"]?.GetValue<string>()))
            .Select(e => Guid.TryParse(e["by"]?.GetValue<string>(), out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).Distinct().Order()];

    /// <summary>
    /// The people the run's approval request is about (FR-XM-32; review S1.38a finding 6): its preparers and whoever entered a one-time input the run pays
    /// (a bonus keyed for a colleague is never approved by the person who keyed it); S1.62b: and the employees an expense payment or held-salary release run pays.
    /// </summary>
    public static async Task<List<Guid>> SubjectsAsync(HrmDbContext db, PayRun run, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(run);
        var keyedBy = await db.Set<PayInput>().AsNoTracking().Where(i => i.ConsumedByRunId == run.Id && i.Status == "consumed").Select(i => i.CreatedBy).Distinct().ToListAsync(ct).ConfigureAwait(false);
        // S1.62b (FR-XM-32): nobody approves the run that pays their own claim or released salary; S1.82a: nor their own early salary.
        // By the person: whatever employment of theirs the run pays (X4, R-3892).
        var paid = OffCycle.PaymentRunSources.Reserves(run) || run.Kind == PayRunKinds.EarlySalary
            ? await (from e in db.Set<PayRunEmployee>().AsNoTracking()
                     join p in db.Set<Employment>().AsNoTracking() on e.EmploymentId equals p.Id
                     join m in db.Set<Employment>().AsNoTracking() on p.PersonId equals m.PersonId
                     where e.PayRunId == run.Id && e.Status != "excluded" && m.UserRef != null
                     select m.UserRef!.Value).Distinct().ToListAsync(ct).ConfigureAwait(false)
            : [];
        return [.. Preparers(run.StageLog).Concat(keyedBy).Concat(paid).Distinct().Order()];
    }

    /// <summary>S1.82a (R-2175): the people who prepared or send the early run and are paid by it. They may be (as in a regular run, somebody else approves), but the approver is told.</summary>
    private static async Task<List<Guid>> PaidPreparersAsync(HrmDbContext db, PayRun run, Guid user, CancellationToken ct)
    {
        var makers = Preparers(run.StageLog).Append(user).Distinct().ToList();
        return await (from e in db.Set<PayRunEmployee>().AsNoTracking()
                      join p in db.Set<Employment>().AsNoTracking() on e.EmploymentId equals p.Id
                      join m in db.Set<Employment>().AsNoTracking() on p.PersonId equals m.PersonId
                      where e.PayRunId == run.Id && e.Status != "excluded" && m.UserRef != null && makers.Contains(m.UserRef.Value)
                      select m.UserRef!.Value).Distinct().OrderBy(id => id).ToListAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The last stage-log entry of a stage.</summary>
    public static JsonObject? LastEntry(JsonDocument log, string stage) => PayCalculator.Entries(log).LastOrDefault(e => e["stage"]?.GetValue<string>() == stage);

    /// <summary>Counts by flag: raised and accepted.</summary>
    private static Dictionary<string, object?> Counts(IEnumerable<string[]> flagSets)
    {
        var sets = flagSets.ToList();
        return PayFlags.All.ToDictionary(f => f, f => (object?)new Dictionary<string, int>
        {
            ["raised"] = sets.Count(s => s.Contains(f)),
            ["accepted"] = sets.Count(s => s.Contains(PayFlags.AcceptedPrefix + f)),
        });
    }

    /// <summary>Writes an event of the run to the outbox (snake_case fields, so the notification catalogue can name them; never an amount).</summary>
    private async Task PublishAsync(PayRun run, string eventType, DateTimeOffset now, Guid user, Dictionary<string, object?> extra, CancellationToken ct)
    {
        await PublishAsync(db, run, eventType, now, user, extra, ct).ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Adds an event of the run to the outbox of the context (saved with the caller's next save).</summary>
    public static async Task PublishAsync(HrmDbContext db, PayRun run, string eventType, DateTimeOffset now, Guid user, Dictionary<string, object?> extra, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(run);
        var group = await db.Set<PayGroup>().AsNoTracking().Where(g => g.Id == run.PayGroupId).Select(g => g.Code).FirstAsync(ct).ConfigureAwait(false);
        var periodNo = await db.Set<PayPeriod>().AsNoTracking().Where(p => p.Id == run.PayPeriodId).Select(p => p.PeriodNo).FirstAsync(ct).ConfigureAwait(false);
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["pay_run_id"] = run.Id,
            ["run_no"] = run.RunNo,
            ["company_id"] = run.CompanyId,
            ["pay_group_id"] = run.PayGroupId,
            ["pay_group_code"] = group,
            ["pay_period_id"] = run.PayPeriodId,
            ["period_no"] = periodNo,
            ["employee_count"] = run.EmployeeCount,
            ["link"] = "/payroll/runs/" + run.Id.ToString("D"),
        };
        foreach (var (key, value) in extra)
        {
            payload[key] = value;
        }

        db.Add(new OutboxMessage
        {
            Id = Guid.CreateVersion7(now),
            OccurredAt = now,
            EventType = eventType,
            AggregateType = PayRunEvents.AggregateType,
            AggregateId = run.Id,
            Payload = JsonSerializer.SerializeToDocument(payload),
            Headers = JsonSerializer.SerializeToDocument(new { actor = user }, JsonSerializerOptions.Web),
        });
    }

    private async Task<decimal> DecimalSettingAsync(string key, Guid companyId, CancellationToken ct)
    {
        var value = (await settings.GetAsync(key, new SettingContext(companyId, null), ct).ConfigureAwait(false)).Value;
        return value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var d) && d > 0m ? d : 0m;
    }

    private async Task<string?> TextSettingAsync(string key, Guid companyId, CancellationToken ct)
    {
        var value = (await settings.GetAsync(key, new SettingContext(companyId, null), ct).ConfigureAwait(false)).Value;
        return value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text ? text.Trim() : null;
    }

    private async Task<List<string>> ListSettingAsync(string key, Guid companyId, CancellationToken ct)
    {
        var value = (await settings.GetAsync(key, new SettingContext(companyId, null), ct).ConfigureAwait(false)).Value;
        return value.ValueKind == JsonValueKind.Array
            ? [.. value.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!.Trim()).Where(v => v.Length > 0).Distinct(StringComparer.Ordinal)]
            : [];
    }

    private static JsonElement Json<T>(T value) => JsonSerializer.SerializeToElement(value);
}
