using System.Data.Common;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Contracts.Policies;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Numbering;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Payroll.OffCycle;

/// <summary>Bonus batches (slice S1.39b Build item 7; see <see cref="IBonusBatchService"/>).</summary>
internal sealed class BonusBatchService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    IHeldChanges held,
    IFieldEncryptorProvider keys,
    IPolicyResolver resolver,
    ISettings settings,
    ISensitiveAccessLog accessLog) : IBonusBatchService
{
    private const string P = "errors.hrm.pay.bonus.";
    public const string PolicyRequired = P + "policy_required";
    public const string PolicyNotBonus = P + "policy_not_bonus";
    public const string NoVersion = P + "no_version";
    public const string ComponentUnknown = P + "component_unknown";
    public const string TaxTreatmentMismatch = P + "tax_treatment_mismatch";
    public const string RegularRunFinal = P + "regular_run_final";
    public const string NobodyToPay = P + "nobody";
    public const string SalaryClass = P + "salary_class";
    public const string ApproverInBatch = P + "approver_in_batch";
    public const string TooMany = P + "too_many";
    public const string Kind = "hrm.bonus_batch.release";
    public const string StageEntry = "bonus_batch";

    /// <summary>The most employees one batch may pay (one request, one transaction).</summary>
    public const int MaxLines = 20_000;

    private static readonly string[] Final = ["locked", "paid", "posted", "closed"];
    private static readonly string[] ListRights = [OffCyclePermissions.BonusManage, OffCyclePermissions.BonusApprove];

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> PreviewAsync(BonusBatchInput input, CancellationToken cancellationToken)
    {
        var (plan, refusal) = await PlanAsync(input, cancellationToken).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        var p = plan!;
        await accessLog.RecordAsync("hrm.pay_inputs", null, ["amount"], "view", p.Lines.Count, cancellationToken).ConfigureAwait(false); // FR-KRN-AUD-02
        return new PeopleResult(PeopleOutcome.Done, Body: View(p));
    }

    public async Task<PeopleResult> SubmitAsync(BonusBatchInput input, CancellationToken cancellationToken)
    {
        var (plan, refusal) = await PlanAsync(input, cancellationToken).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        var p = plan!;
        if (!p.Lines.Any(l => l.Amount is > 0m))
        {
            return PeopleResult.Conflict(NobodyToPay);
        }

        var sealedPlan = new BonusBatchPlan(
            Guid.CreateVersion7(clock.UtcNow), p.CompanyId, p.PolicyId, p.PolicyVersionId, p.PolicyCode, p.PayGroupId, p.PayPeriodId, p.AsOf, p.Target, p.ComponentId, p.CurrencyCode,
            [.. p.Lines.Where(l => l.Amount is > 0m).Select(l => new BonusBatchLine(l.EmploymentId, l.Amount!.Value))]);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var payload = PayHeldChanges.Seal(await keys.GetAsync(cancellationToken).ConfigureAwait(false), sealedPlan);
        var requestId = await held.SubmitAsync(new HeldChangeRequest(Kind, "hrm.pay_periods", p.PayPeriodId, payload, p.PolicyCode), tx.GetDbTransaction(), cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        var view = View(p);
        view["batchId"] = sealedPlan.BatchId;
        view["requestId"] = requestId;
        return new PeopleResult(PeopleOutcome.Pending, Body: view);
    }

    public async Task<PeopleResult> ListAsync(Guid? payPeriodId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(OffCyclePermissions.BonusManage, cancellationToken).ConfigureAwait(false)
            && !await permissions.HasPermissionAsync(OffCyclePermissions.BonusApprove, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (payPeriodId is null)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["payPeriodId"] = [PersonService.Required] });
        }

        var rows = new List<PayInput>(); // whoever makes the batches of this company, and whoever approves them (S1.84c, R-2600)
        foreach (var right in ListRights)
        {
            var inputs = await scope.ApplyActionAsync(db.Set<PayInput>().AsNoTracking().Where(i => i.PayPeriodId == payPeriodId && i.BatchId != null), PayInputAccess.Scope, right, Source, cancellationToken).ConfigureAwait(false);
            rows.AddRange(await inputs.ToListAsync(cancellationToken).ConfigureAwait(false));
        }

        rows = [.. rows.DistinctBy(r => r.Id)];
        var plan = await fields.PlanAsync(PayInputAccess.Fields, PayInputAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var access = await plan.ResolveAsync(rows, Source, cancellationToken).ConfigureAwait(false);
        var amounts = rows.Count > 0 && access.All(a => a.Of("amount") >= FieldAccessLevel.ReadOnly);
        var runs = await db.Set<PayRun>().AsNoTracking().Where(r => r.PayPeriodId == payPeriodId).ToListAsync(cancellationToken).ConfigureAwait(false);
        var entries = runs.SelectMany(r => Engine.PayCalculator.Entries(r.StageLog).Where(e => e["stage"]?.GetValue<string>() == StageEntry).Select(e => (Run: r, Entry: e))).ToList();
        var componentIds = rows.Select(r => r.ComponentId).Distinct().ToList();
        var codes = await db.Set<PayComponent>().AsNoTracking().Where(c => componentIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => c.Code, cancellationToken).ConfigureAwait(false);
        var items = rows.GroupBy(r => r.BatchId!.Value).OrderBy(g => g.Key).Select(g =>
        {
            var entry = entries.FirstOrDefault(e => e.Entry["batchId"]?.GetValue<string>() == g.Key.ToString());
            var item = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["batchId"] = g.Key,
                ["policyCode"] = entry.Entry?["policyCode"]?.GetValue<string>(),
                ["target"] = g.First().ForRunId is null ? BonusPolicy.Regular : PayRunKinds.Bonus,
                ["payRunId"] = g.First().ForRunId ?? entry.Run?.Id,
                ["runNo"] = runs.FirstOrDefault(r => r.Id == (g.First().ForRunId ?? entry.Run?.Id))?.RunNo,
                ["componentCode"] = codes.GetValueOrDefault(g.First().ComponentId),
                ["currencyCode"] = g.First().CurrencyCode,
                ["employees"] = g.Count(),
                ["pending"] = g.Count(i => i.Status == "pending"),
                ["consumed"] = g.Count(i => i.Status == "consumed"),
                ["cancelled"] = g.Count(i => i.Status == "cancelled"),
                ["releasedAt"] = g.Min(i => i.CreatedAt),
                ["approvedBy"] = g.First().CreatedBy,
            };
            if (amounts)
            {
                item["total"] = g.Where(i => i.Status != "cancelled").Sum(i => i.Amount ?? 0m);
            }

            return item;
        }).ToList();
        if (amounts && items.Count > 0)
        {
            await accessLog.RecordAsync("hrm.pay_inputs", null, ["amount"], "view", rows.Count, cancellationToken).ConfigureAwait(false);
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { items });
    }

    internal sealed record WorkedOut(
        Guid CompanyId, Guid PolicyId, Guid PolicyVersionId, string PolicyCode, Guid PayGroupId, Guid PayPeriodId, DateOnly AsOf, string Target, Guid ComponentId, string ComponentCode,
        string CurrencyCode, BonusPolicy Policy, List<(BonusLine Line, string EmployeeNo)> Worked)
    {
        public List<BonusLine> Lines => [.. Worked.Select(w => w.Line)];
    }

    /// <summary>Works the batch out (no write): the policy version on the day, the component, the employees covered in the caller's scope and each amount.</summary>
    private async Task<(WorkedOut? Plan, PeopleResult? Refusal)> PlanAsync(BonusBatchInput input, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (input.PolicyId is null)
        {
            errors["policyId"] = [PolicyRequired];
        }

        if (input.PayPeriodId is null)
        {
            errors["payPeriodId"] = [PersonService.Required];
        }

        if (input.AsOf is null)
        {
            errors["asOf"] = [PersonService.Required];
        }

        if (errors.Count > 0)
        {
            return (null, PeopleResult.Fields(errors));
        }

        if (!await permissions.HasPermissionAsync(OffCyclePermissions.BonusManage, ct).ConfigureAwait(false))
        {
            return (null, PeopleResult.Forbidden());
        }

        var period = await db.Set<PayPeriod>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == input.PayPeriodId, ct).ConfigureAwait(false);
        var payGroup = period is null ? null : await db.Set<PayGroup>().AsNoTracking().FirstOrDefaultAsync(g => g.Id == period.PayGroupId, ct).ConfigureAwait(false);
        var policy = await db.Set<Policy>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == input.PolicyId && !x.IsDeleted, ct).ConfigureAwait(false);
        if (period is null || payGroup is null)
        {
            return (null, PeopleResult.Fields(new Dictionary<string, string[]> { ["payPeriodId"] = ["errors.data.not_found"] }));
        }

        if (policy is null || policy.CompanyId != payGroup.CompanyId)
        {
            return (null, PeopleResult.Fields(new Dictionary<string, string[]> { ["policyId"] = ["errors.data.not_found"] }));
        }

        var probe = new PayRun { CompanyId = payGroup.CompanyId, RunNo = string.Empty, Kind = PayRunKinds.Bonus, CurrencyCode = payGroup.CurrencyCode, Status = "created", StageLog = JsonDocument.Parse("[]") };
        if (!await scope.AllowsActionAsync(probe, PayRunAccess.Scope, OffCyclePermissions.BonusManage, Source, ct).ConfigureAwait(false))
        {
            return (null, PeopleResult.NotFound);
        }

        if (policy.PolicyType != BonusPolicy.PolicyType)
        {
            return (null, PeopleResult.Fields(new Dictionary<string, string[]> { ["policyId"] = [PolicyNotBonus] }));
        }

        if (period.Status == "closed")
        {
            return (null, PeopleResult.Conflict(Engine.PayRunService.PeriodClosed));
        }

        var asOf = input.AsOf!.Value;
        var version = await db.Set<PolicyVersion>().AsNoTracking()
            .Where(v => v.PolicyId == policy.Id && v.Status != "draft" && v.ValidFrom <= asOf && (v.ValidTo == null || v.ValidTo > asOf)).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (version is null)
        {
            return (null, PeopleResult.Conflict(NoVersion, new Dictionary<string, object?> { ["asOf"] = asOf }));
        }

        if (BonusPolicy.Read(version.Parameters.RootElement) is not { } rules)
        {
            return (null, PeopleResult.Conflict(BonusRules.PolicyInvalid));
        }

        var component = await db.Set<PayComponent>().AsNoTracking().FirstOrDefaultAsync(c => c.CompanyId == payGroup.CompanyId && c.Code == rules.ComponentCode && !c.IsDeleted, ct).ConfigureAwait(false);
        var componentVersion = component is null ? null : await db.Set<PayComponentVersion>().AsNoTracking()
            .Where(v => v.ComponentId == component.Id && v.ValidFrom <= period.EndDate && (v.ValidTo == null || v.ValidTo > period.EndDate)).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (component is null || componentVersion is null || (componentVersion.StatutoryFlags.RootElement.TryGetProperty("statutory", out var st) && st.ValueKind == JsonValueKind.True))
        {
            return (null, PeopleResult.Conflict(ComponentUnknown, new Dictionary<string, object?> { ["componentCode"] = rules.ComponentCode }));
        }

        // The tax treatment the policy names must be the component's own (the tax calculator reads the component's, S1.36b); no default either way (AS-4, R-247).
        if (rules.TaxTreatment is { Length: > 0 } treatment && !string.Equals(treatment, componentVersion.TaxTreatment, StringComparison.Ordinal))
        {
            return (null, PeopleResult.Conflict(TaxTreatmentMismatch, new Dictionary<string, object?> { ["policy"] = treatment, ["component"] = componentVersion.TaxTreatment }));
        }

        var target = rules.RunKind == BonusPolicy.OffCycle ? PayRunKinds.Bonus : BonusPolicy.Regular;
        if (target == BonusPolicy.Regular && await db.Set<PayRun>().AsNoTracking().AnyAsync(r => r.PayPeriodId == period.Id && r.Kind == PayRunKinds.Regular && Final.Contains(r.Status), ct).ConfigureAwait(false))
        {
            return (null, PeopleResult.Conflict(RegularRunFinal));
        }

        // The employees: in the period's pay group, employed on the day, in the caller's scope.
        var employments = db.Set<Employment>().AsNoTracking().Where(e => e.CompanyId == payGroup.CompanyId && e.Status != "cancelled" && e.JoiningDate <= asOf && (e.SeparationDate == null || e.SeparationDate >= asOf)
            && db.Set<EmploymentAssignment>().Any(a => a.EmploymentId == e.Id && a.PayGroupId == payGroup.Id && a.ValidFrom <= period.EndDate && (a.ValidTo == null || a.ValidTo > period.StartDate)));
        employments = await scope.ApplyAsync(employments, EmploymentAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        var people = await employments.OrderBy(e => e.EmployeeNo).Take(MaxLines + 1).ToListAsync(ct).ConfigureAwait(false);
        if (people.Count > MaxLines)
        {
            // Never a silent cut: a batch larger than one request can carry is refused with the limit (split it by policy rule or pay group).
            return (null, PeopleResult.Conflict(TooMany, new Dictionary<string, object?> { ["max"] = MaxLines }));
        }

        // Amounts are salary-class data (GHR-06): the caller must read them on one-time inputs.
        if (people.Count > 0)
        {
            var amountProbe = new PayInput { CompanyId = payGroup.CompanyId, EmploymentId = people[0].Id, CurrencyCode = payGroup.CurrencyCode, SourceType = "bonus", Status = "pending" };
            var fieldPlan = await fields.PlanAsync(PayInputAccess.Fields, PayInputAccess.Scope, "read", Source, ct).ConfigureAwait(false);
            if ((await fieldPlan.ResolveAsync([amountProbe], Source, ct).ConfigureAwait(false))[0].Of("amount") < FieldAccessLevel.ReadOnly)
            {
                return (null, PeopleResult.Forbidden(SalaryClass));
            }
        }

        var decimals = (await db.Database.SqlQuery<int>($"select decimals as \"Value\" from ref.currencies where code = {payGroup.CurrencyCode}").ToListAsync(ct).ConfigureAwait(false)).FirstOrDefault(2);
        var modeValue = (await settings.GetAsync(HrmSettingKeys.HrmPayRoundingMode, new SettingContext(payGroup.CompanyId, null), ct).ConfigureAwait(false)).Value;
        var mode = payGroup.RoundingMode ?? (modeValue.ValueKind == JsonValueKind.String ? modeValue.GetString()! : PayRounding.HalfAwayFromZero);
        var basis = await BasisAsync(people.Select(e => e.Id).ToList(), payGroup.CompanyId, rules.BasisComponentCode, asOf, ct).ConfigureAwait(false);
        var excluded = (input.ExcludedEmploymentIds ?? []).ToHashSet();
        var me = actor.UserId;
        var worked = new List<(BonusLine, string)>();
        foreach (var e in people)
        {
            BonusLine line;
            if (excluded.Contains(e.Id))
            {
                line = new BonusLine(e.Id, null, null, BonusRules.Excluded, "left out by HR");
            }
            else if (e.UserRef is { } own && own == me)
            {
                line = new BonusLine(e.Id, null, null, BonusRules.OwnPay, "nobody enters their own pay"); // FR-XM-32, as one-time inputs (S1.35a)
            }
            else
            {
                var resolution = await resolver.ResolveAsync(e.Id, BonusPolicy.PolicyType, asOf, ct).ConfigureAwait(false);
                if (resolution is null || !resolution.Matches.Any(m => m.PolicyId == policy.Id))
                {
                    line = new BonusLine(e.Id, null, null, BonusRules.NotCovered, "the policy's assignment rules do not cover the employee on the day");
                }
                else
                {
                    var (amount, isPercent, currency) = basis.GetValueOrDefault(e.Id);
                    line = BonusRules.Line(e.Id, rules, e.JoiningDate, asOf, amount, isPercent, decimals, mode);
                    if (line.BasisAmount is not null && currency != payGroup.CurrencyCode)
                    {
                        line = new BonusLine(e.Id, null, null, BonusRules.BasisCurrency, $"{rules.BasisComponentCode} is agreed in {currency}, the pay group pays in {payGroup.CurrencyCode}"); // R-2066
                    }
                }
            }

            worked.Add((line, e.EmployeeNo));
        }

        return (new WorkedOut(payGroup.CompanyId, policy.Id, version.Id, policy.Code, payGroup.Id, period.Id, asOf, target, component.Id, component.Code, payGroup.CurrencyCode, rules, worked), null);
    }

    /// <summary>The monthly amount of the basis component in each employee's pay in force on the day: the employee's own line, else the structure's default; or a percent.</summary>
    private async Task<Dictionary<Guid, (decimal? Amount, bool IsPercent, string? Currency)>> BasisAsync(List<Guid> ids, Guid companyId, string? code, DateOnly on, CancellationToken ct)
    {
        var answer = new Dictionary<Guid, (decimal?, bool, string?)>();
        if (string.IsNullOrEmpty(code) || ids.Count == 0)
        {
            return answer;
        }

        var component = await db.Set<PayComponent>().AsNoTracking().Where(c => c.CompanyId == companyId && c.Code == code && !c.IsDeleted).Select(c => (Guid?)c.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (component is not { } componentId)
        {
            return answer;
        }

        var assignments = await db.Set<CompensationAssignment>().AsNoTracking()
            .Where(c => ids.Contains(c.EmploymentId) && c.ValidFrom <= on && (c.ValidTo == null || c.ValidTo > on)).ToListAsync(ct).ConfigureAwait(false);
        var assignmentIds = assignments.Select(a => a.Id).ToList();
        var lines = await db.Set<CompensationLine>().AsNoTracking().Where(l => assignmentIds.Contains(l.AssignmentId) && l.ComponentId == componentId).ToListAsync(ct).ConfigureAwait(false);
        var structureIds = assignments.Select(a => a.StructureId).Distinct().ToList();
        var rows = await db.Set<SalaryStructureComponent>().AsNoTracking()
            .Where(r => structureIds.Contains(r.StructureId) && r.ComponentId == componentId && r.ValidFrom <= on && (r.ValidTo == null || r.ValidTo > on)).ToListAsync(ct).ConfigureAwait(false);
        foreach (var a in assignments)
        {
            var line = lines.FirstOrDefault(l => l.AssignmentId == a.Id);
            var row = rows.FirstOrDefault(r => r.StructureId == a.StructureId);
            answer[a.EmploymentId] = line?.Amount is { } amount ? (amount, false, a.CurrencyCode)
                : line?.Percent is not null ? (null, true, a.CurrencyCode)
                : row?.DefaultAmount is { } fallback ? (fallback, false, a.CurrencyCode)
                : row?.DefaultPercent is not null ? (null, true, a.CurrencyCode)
                : (null, false, a.CurrencyCode);
        }

        return answer;
    }

    private static Dictionary<string, object?> View(WorkedOut p) => new(StringComparer.Ordinal)
    {
        ["policyId"] = p.PolicyId,
        ["policyVersionId"] = p.PolicyVersionId,
        ["policyCode"] = p.PolicyCode,
        ["payPeriodId"] = p.PayPeriodId,
        ["asOf"] = p.AsOf,
        ["target"] = p.Target,
        ["componentCode"] = p.ComponentCode,
        ["currencyCode"] = p.CurrencyCode,
        ["basis"] = p.Policy.Basis,
        ["employees"] = p.Worked.Count(w => w.Line.Amount is > 0m),
        ["total"] = p.Worked.Sum(w => w.Line.Amount ?? 0m),
        ["lines"] = p.Worked.Select(w => new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["employmentId"] = w.Line.EmploymentId,
            ["employeeNo"] = w.EmployeeNo,
            ["amount"] = w.Line.Amount,
            ["basisAmount"] = w.Line.BasisAmount,
            ["problem"] = w.Line.Problem,
            ["explanation"] = w.Line.Explanation,
        }).ToList(),
    };

    internal sealed record BonusBatchLine(Guid EmploymentId, decimal Amount);

    internal sealed record BonusBatchPlan(
        Guid BatchId, Guid CompanyId, Guid PolicyId, Guid PolicyVersionId, string PolicyCode, Guid PayGroupId, Guid PayPeriodId, DateOnly AsOf, string Target, Guid ComponentId,
        string CurrencyCode, IReadOnlyList<BonusBatchLine> Lines);

    /// <summary>
    /// Releases an approved batch in the decision's transaction (HR's review, FR-XM-32: never by a person the batch pays): the one-time inputs (source <c>bonus</c>, the batch
    /// in <c>batch_id</c>); for an off-cycle policy a new <c>bonus</c> run of the period with the batch's employees, its inputs reserved for it (<c>for_run_id</c>); the batch
    /// entry in the target run's stage log (ids and counts only) and <c>hrm.pay.bonus_batch.released</c>.
    /// </summary>
    internal static async Task<HeldChangeProblem?> ReleaseAsync(HrmDbContext db, IServiceProvider services, BonusBatchPlan plan, HeldChange change, Guid approver, DateTimeOffset now, bool apply, CancellationToken ct)
    {
        var period = await db.Set<PayPeriod>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == plan.PayPeriodId, ct).ConfigureAwait(false);
        if (period is null || period.Status == "closed")
        {
            return new HeldChangeProblem(Engine.PayRunService.PeriodClosed);
        }

        if (plan.Target == BonusPolicy.Regular && await db.Set<PayRun>().AsNoTracking().AnyAsync(r => r.PayPeriodId == period.Id && r.Kind == PayRunKinds.Regular && Final.Contains(r.Status), ct).ConfigureAwait(false))
        {
            return new HeldChangeProblem(RegularRunFinal);
        }

        var ids = plan.Lines.Select(l => l.EmploymentId).ToList();
        if (await db.Set<Employment>().AsNoTracking().AnyAsync(e => ids.Contains(e.Id) && e.UserRef == approver, ct).ConfigureAwait(false))
        {
            return new HeldChangeProblem(ApproverInBatch, Forbidden: true);
        }

        if (await db.Set<PayInput>().AsNoTracking().AnyAsync(i => i.BatchId == plan.BatchId, ct).ConfigureAwait(false))
        {
            return new HeldChangeProblem("errors.data.conflict");
        }

        if (!apply)
        {
            return null;
        }

        Guid? runId = null;
        if (plan.Target == PayRunKinds.Bonus)
        {
            var creator = new OffCycleRunCreator(db, services.GetRequiredService<IClock>(), services.GetRequiredService<ICurrentActor>(), services.GetRequiredService<INumberAllocator>());
            var made = await creator.CreateAsync(new OffCycleRunCreate(plan.PayGroupId, plan.PayPeriodId, PayRunKinds.Bonus, ids), allowBonus: true, ct).ConfigureAwait(false);
            if (made.ErrorKey is { } refused)
            {
                return new HeldChangeProblem(refused);
            }

            runId = made.RunId;
        }

        foreach (var line in plan.Lines)
        {
            db.Add(new PayInput
            {
                Id = Guid.CreateVersion7(now),
                CompanyId = plan.CompanyId,
                EmploymentId = line.EmploymentId,
                PayPeriodId = plan.PayPeriodId,
                ComponentId = plan.ComponentId,
                Amount = line.Amount,
                CurrencyCode = plan.CurrencyCode,
                SourceType = "bonus",
                SourceId = Guid.CreateVersion7(now),
                BatchId = plan.BatchId,
                ForRunId = runId,
                Status = "pending",
                CreatedAt = now,
                CreatedBy = approver,
                UpdatedAt = now,
                UpdatedBy = approver,
            });
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        var recordOn = runId is { } rid
            ? await db.Set<PayRun>().FirstAsync(r => r.Id == rid, ct).ConfigureAwait(false)
            : await db.Set<PayRun>().FirstOrDefaultAsync(r => r.PayPeriodId == plan.PayPeriodId && r.Kind == PayRunKinds.Regular && r.Status != "cancelled", ct).ConfigureAwait(false);
        if (recordOn is not null)
        {
            recordOn.StageLog = Engine.PayCalculator.Stage(recordOn.StageLog, StageEntry, now, approver, new Dictionary<string, object?>
            {
                ["batchId"] = plan.BatchId,
                ["policyCode"] = plan.PolicyCode,
                ["policyVersionId"] = plan.PolicyVersionId,
                ["asOf"] = plan.AsOf.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                ["employees"] = plan.Lines.Count,
                ["requestedBy"] = change.RequestedBy,
                ["requestId"] = change.RequestId,
            });
            EmploymentApplier.Bump(recordOn, now, approver);
        }

        db.Add(new OutboxMessage
        {
            Id = Guid.CreateVersion7(now),
            OccurredAt = now,
            EventType = OffCycleEvents.BonusBatchReleased,
            AggregateType = "hrm.pay_period",
            AggregateId = plan.PayPeriodId,
            Payload = JsonSerializer.SerializeToDocument(new Dictionary<string, object?>
            {
                ["batch_id"] = plan.BatchId,
                ["company_id"] = plan.CompanyId,
                ["policy_code"] = plan.PolicyCode,
                ["pay_period_id"] = plan.PayPeriodId,
                ["target"] = plan.Target,
                ["pay_run_id"] = runId ?? recordOn?.Id,
                ["employees"] = plan.Lines.Count,
                ["requested_by"] = change.RequestedBy,
                ["approved_by"] = approver,
            }, JsonSerializerOptions.Web),
            Headers = JsonSerializer.SerializeToDocument(new { actor = approver }, JsonSerializerOptions.Web),
        });
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return null;
    }
}

/// <summary>HR's review and release of a bonus batch (kind <c>hrm.bonus_batch.release</c>; approver needs <see cref="OffCyclePermissions.BonusApprove"/> and the salary class).</summary>
internal sealed class BonusBatchHandler(IServiceProvider services, IDataScopeFilter scope, IClock clock, ICurrentActor actor, IFieldEncryptorProvider keys) : IHeldChangeHandler
{
    public string Kind => BonusBatchService.Kind;

    public string ApprovePermission => OffCyclePermissions.BonusApprove;

    public async Task<bool> VisibleAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (await ReadAsync(change, cancellationToken).ConfigureAwait(false) is not { } plan)
        {
            return false;
        }

        // HR reviews the batch: it is theirs to see when every employee it pays is in their data scope (they need not read pay runs).
        await using var db = await PayHeldChanges.OnAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        var ids = plan.Lines.Select(l => l.EmploymentId).Distinct().ToList();
        var visible = await scope.ApplyActionAsync(db.Set<Employment>().AsNoTracking().Where(e => ids.Contains(e.Id) && e.CompanyId == plan.CompanyId), EmploymentAccess.Scope, ApprovePermission,
            new DbContextScopeSource(db), cancellationToken).ConfigureAwait(false);
        return ids.Count > 0 && await visible.CountAsync(cancellationToken).ConfigureAwait(false) == ids.Count;
    }

    public Task<HeldChangeProblem?> CheckAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) => RunAsync(change, transaction, false, cancellationToken);

    public Task<HeldChangeProblem?> ApplyAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) => RunAsync(change, transaction, true, cancellationToken);

    private async Task<HeldChangeProblem?> RunAsync(HeldChange change, DbTransaction transaction, bool apply, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (await ReadAsync(change, ct).ConfigureAwait(false) is not { } plan)
        {
            return new HeldChangeProblem("errors.data.invalid_request");
        }

        await using var db = await PayHeldChanges.OnAsync(services, transaction, ct).ConfigureAwait(false);
        return await BonusBatchService.ReleaseAsync(db, services, plan, change, actor.UserId, clock.UtcNow, apply, ct).ConfigureAwait(false);
    }

    public async Task<HeldChangeDescription> DescribeAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (await ReadAsync(change, cancellationToken).ConfigureAwait(false) is not { } plan)
        {
            return new HeldChangeDescription(null, []);
        }

        var subject = new Dictionary<string, string>(StringComparer.Ordinal) { ["en"] = plan.PolicyCode, ["ur"] = plan.PolicyCode };
        return new HeldChangeDescription(subject,
        [
            new HeldChangeDetail("hrm.pay.bonus.detail.target", "key", Text: "hrm.pay.bonus.target." + plan.Target),
            new HeldChangeDetail("hrm.pay.bonus.detail.as_of", "date", Date: plan.AsOf),
            new HeldChangeDetail("hrm.pay.bonus.detail.employees", "text", Text: plan.Lines.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        ]);
    }

    private async Task<BonusBatchService.BonusBatchPlan?> ReadAsync(HeldChange change, CancellationToken ct) =>
        PayHeldChanges.Open<BonusBatchService.BonusBatchPlan>(await keys.GetAsync(ct).ConfigureAwait(false), change.Payload);
}
