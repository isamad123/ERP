using System.Text.Json;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.Engine;

/// <summary>The run being calculated with its pay group and period, the currency's minor unit and the rounding mode read when its snapshots are taken.</summary>
internal sealed record PayRunContext(PayRun Run, PayGroup Group, PayPeriod Period, int CurrencyDecimals, string RoundingMode)
{
    /// <summary>S1.54b G8: the company's loan recovery cap in percent of gross earnings (<c>hrm.loan.recovery_cap_percent</c>), null when not set.</summary>
    public decimal? RecoveryCapPercent { get; init; }
}

/// <summary>
/// Takes the snapshot of a batch of employees of a run (slice S1.35 Build item 3, FR-HRM-PAY-31, ruling Q4): reads every fact the calculation will use
/// with a few queries per batch (S1.35b's chunks call it per chunk) and asks each input provider and statutory calculator once per batch. Nothing it
/// reads is evaluated here; the engine (<see cref="PayEngine"/>) works from the snapshot only.
/// </summary>
internal sealed class PaySnapshotBuilder(
    HrmDbContext db,
    IEnumerable<IPayInputProvider> providers,
    IEnumerable<IStatutoryCalculator> calculators,
    IEffectiveShiftReader shifts,
    ISettings settings)
{
    /// <summary>The run's context: pay group, period, the currency's decimals (2 when the currency table does not say) and the rounding mode.</summary>
    public async Task<PayRunContext> ContextAsync(PayRun run, CancellationToken ct)
    {
        var group = await db.Set<PayGroup>().AsNoTracking().FirstAsync(g => g.Id == run.PayGroupId, ct).ConfigureAwait(false);
        var period = await db.Set<PayPeriod>().AsNoTracking().FirstAsync(p => p.Id == run.PayPeriodId, ct).ConfigureAwait(false);
        var decimals = (await db.Database.SqlQuery<int>($"select decimals as \"Value\" from ref.currencies where code = {run.CurrencyCode}").ToListAsync(ct).ConfigureAwait(false)).FirstOrDefault(2);
        var mode = (await settings.GetAsync(HrmSettingKeys.HrmPayRoundingMode, new SettingContext(run.CompanyId, null), ct).ConfigureAwait(false)).Value;
        var cap = (await settings.GetAsync(HrmSettingKeys.HrmLoanRecoveryCapPercent, new SettingContext(run.CompanyId, null), ct).ConfigureAwait(false)).Value;
        return new PayRunContext(run, group, period, decimals, group.RoundingMode ?? (mode.ValueKind == JsonValueKind.String ? mode.GetString()! : PayRounding.HalfAwayFromZero))
        {
            RecoveryCapPercent = cap.ValueKind == JsonValueKind.Number && cap.TryGetDecimal(out var percent) && percent > 0m ? percent : null,
        };
    }

    /// <summary>
    /// The employments the run pays: assigned to the run's pay group on some day of the period, joined by its end, not separated before its start and
    /// not cancelled; in id order.
    /// </summary>
    /// <remarks>S1.39b: an off-cycle run pays the employees chosen when it was created (its rows that are not excluded), never the pay group alone; a regular run leaves
    /// out a leaver whom a final-settlement run of the period pays.</remarks>
    public async Task<List<Guid>> EligibleAsync(PayRunContext ctx, CancellationToken ct)
    {
        if (ctx.Run.Kind != PayRunKinds.Regular)
        {
            var runId = ctx.Run.Id;
            return await db.Set<PayRunEmployee>().AsNoTracking().Where(e => e.PayRunId == runId && e.Status != "excluded")
                .Select(e => e.EmploymentId).OrderBy(id => id).ToListAsync(ct).ConfigureAwait(false);
        }

        var (start, end, groupId) = (ctx.Period.StartDate, ctx.Period.EndDate, ctx.Group.Id);
        return await (from a in db.Set<EmploymentAssignment>().AsNoTracking()
                      join e in db.Set<Employment>().AsNoTracking() on a.EmploymentId equals e.Id
                      where a.PayGroupId == groupId && a.ValidFrom <= end && (a.ValidTo == null || a.ValidTo > start)
                            && e.CompanyId == ctx.Run.CompanyId && e.Status != "cancelled" && e.JoiningDate <= end && (e.SeparationDate == null || e.SeparationDate >= start)
                            // S1.39b (review finding 2): a leaver in a final-settlement run of an overlapping period is that run's (the predicate of the exclusion constraint
                            // ex_pay_run_employees_employment_id_period), so the regular run leaves them out instead of failing on the constraint for everybody.
                            && !db.Set<PayRunEmployee>().Any(x => x.EmploymentId == e.Id && x.RunKind == PayRunKinds.FinalSettlement && x.RunStatus != "cancelled"
                                                                 && x.PeriodStart <= end && x.PeriodEnd >= start)
                      select e.Id).Distinct().OrderBy(id => id).ToListAsync(ct).ConfigureAwait(false);
    }

    public async Task<Dictionary<Guid, PaySnapshot>> BuildAsync(PayRunContext ctx, IReadOnlyList<Guid> employmentIds, CancellationToken ct)
    {
        var ids = employmentIds.ToList();
        var (start, end) = (ctx.Period.StartDate, ctx.Period.EndDate);
        var run = ctx.Run;
        var employments = await db.Set<Employment>().AsNoTracking().Where(e => ids.Contains(e.Id)).ToDictionaryAsync(e => e.Id, ct).ConfigureAwait(false);
        var assignments = await db.Set<EmploymentAssignment>().AsNoTracking()
            .Where(a => ids.Contains(a.EmploymentId) && a.ValidFrom <= end && (a.ValidTo == null || a.ValidTo > start))
            .OrderBy(a => a.ValidFrom).ThenBy(a => a.Id).ToListAsync(ct).ConfigureAwait(false);
        var compensation = await CompensationPlanner.Live(db.Set<CompensationAssignment>().AsNoTracking())
            .Where(c => ids.Contains(c.EmploymentId) && c.ValidFrom <= end && (c.ValidTo == null || c.ValidTo > start))
            .OrderBy(c => c.ValidFrom).ThenBy(c => c.Id).ToListAsync(ct).ConfigureAwait(false);
        var compensationIds = compensation.Select(c => c.Id).ToList();
        var lines = await db.Set<CompensationLine>().AsNoTracking().Where(l => compensationIds.Contains(l.AssignmentId)).ToListAsync(ct).ConfigureAwait(false);

        // S1.75b (R-2064): the period's approved rates, for the pay agreed in another currency than the run's.
        var foreign = compensation.Select(c => c.CurrencyCode).Where(c => c != run.CurrencyCode).Distinct().ToList();
        var rates = foreign.Count == 0 || PayRunKinds.PassThrough(run.Kind)
            ? []
            : await PeriodRates.InForceAsync(db, run.PayPeriodId, run.CurrencyCode, foreign, ct).ConfigureAwait(false);
        var structureIds = compensation.Select(c => c.StructureId).Distinct().ToList();
        var structureRows = await db.Set<SalaryStructureComponent>().AsNoTracking()
            .Where(r => structureIds.Contains(r.StructureId) && r.ValidFrom <= end && (r.ValidTo == null || r.ValidTo > start))
            .OrderBy(r => r.StructureId).ThenBy(r => r.ValidFrom).ThenBy(r => r.EvaluationOrder).ThenBy(r => r.Id).ToListAsync(ct).ConfigureAwait(false);

        // Inputs of every provider that serves the run's kind, asked once for the batch per scope (S1.39b: employees paid the period in full, and those paid only the
        // run's own inputs).
        // S1.82a (CR-201): an early salary run is projected: its people are asked for as the period's regular run would ask, and the days still unknown are assumed as the shift plan says.
        var early = run.Kind == PayRunKinds.EarlySalary
            ? await db.Set<EarlySalaryRelease>().AsNoTracking().Where(r => r.PayRunId == run.Id && ids.Contains(r.EmploymentId) && r.Status == EarlySalary.EarlySalaryCodes.Reserved)
                .ToDictionaryAsync(r => r.EmploymentId, ct).ConfigureAwait(false)
            : [];
        var asKind = run.Kind == PayRunKinds.EarlySalary ? PayRunKinds.Regular : run.Kind;
        var leaving = early.Count == 0 ? [] : await LastWorkingDaysAsync(ids, ct).ConfigureAwait(false);
        var full = run.Kind == PayRunKinds.EarlySalary ? [.. ids] : await FullMembersAsync(run, ids, ct).ConfigureAwait(false);
        var inputs = new List<PayInputItem>();
        foreach (var (scopeIds, isFull) in new[] { (ids.Where(full.Contains).ToList(), true), (ids.Where(id => !full.Contains(id)).ToList(), false) })
        {
            if (scopeIds.Count == 0)
            {
                continue;
            }

            var request = new PayInputRequest(run.CompanyId, run.Id, run.PayPeriodId, run.PayGroupId, start, end, scopeIds, asKind, isFull);
            foreach (var provider in providers.Where(p => p.Serves(asKind, isFull)).OrderBy(p => p.Code, StringComparer.Ordinal))
            {
                inputs.AddRange((await provider.ForAsync(request, ct).ConfigureAwait(false)).Where(i => employments.ContainsKey(i.EmploymentId) && scopeIds.Contains(i.EmploymentId)));
            }
        }

        // The components the structures, the lines and the inputs name, with every version in force during the period.
        var componentIds = structureRows.Select(r => r.ComponentId).Concat(lines.Select(l => l.ComponentId)).Concat(inputs.Where(i => i.ComponentId is not null).Select(i => i.ComponentId!.Value))
            .Concat(early.Values.Select(r => r.PaymentComponentId)).Distinct().ToList();
        var components = await db.Set<PayComponent>().AsNoTracking().Where(c => componentIds.Contains(c.Id) && c.CompanyId == run.CompanyId).ToListAsync(ct).ConfigureAwait(false);
        var versions = await db.Set<PayComponentVersion>().AsNoTracking()
            .Where(v => componentIds.Contains(v.ComponentId) && v.ValidFrom <= end && (v.ValidTo == null || v.ValidTo > start))
            .OrderBy(v => v.ValidFrom).ThenBy(v => v.Id).ToListAsync(ct).ConfigureAwait(false);
        var snapshotComponents = components.OrderBy(c => c.Code, StringComparer.Ordinal).Select(c => new SnapshotComponent(
            c.Id, c.Code, c.Kind, c.PayslipOrder, [.. versions.Where(v => v.ComponentId == c.Id).Select(Version)])).ToList();

        // Tables of the non-statutory lookups, in force at the period's end; the company's own version before the tenant-wide one.
        var tableCodes = snapshotComponents.SelectMany(c => c.Versions).Where(v => v.Method == "table_lookup" && !v.IsStatutory && v.TableCode is not null).Select(v => v.TableCode!).Distinct().ToList();
        var tables = new List<SnapshotTable>();
        if (tableCodes.Count > 0)
        {
            var heads = await db.Set<StatutoryTable>().AsNoTracking()
                .Where(t => tableCodes.Contains(t.Code) && (t.CompanyId == run.CompanyId || t.CompanyId == null) && t.ValidFrom <= end && (t.ValidTo == null || t.ValidTo > end))
                .ToListAsync(ct).ConfigureAwait(false);
            var chosen = heads.GroupBy(t => t.Code).Select(g => g.OrderBy(t => t.CompanyId == null ? 1 : 0).First()).ToList();
            var tableIds = chosen.Select(t => t.Id).ToList();
            var rows = await db.Set<StatutoryTableRow>().AsNoTracking().Where(r => tableIds.Contains(r.TableId)).ToListAsync(ct).ConfigureAwait(false);
            tables.AddRange(chosen.OrderBy(t => t.Code, StringComparer.Ordinal).Select(t => new SnapshotTable(t.Code, t.Id, t.ValidFrom, t.Kind,
                [.. rows.Where(r => r.TableId == t.Id).OrderBy(r => r.Seq).Select(r => new SnapshotTableRow(r.Seq, r.LowerBound, r.UpperBound, r.FixedAmount, r.Rate, r.Key))])));
        }

        // The day results of the period (their day types are the plan; their attendance policy versions are frozen).
        var days = await db.Set<AttendanceDay>().AsNoTracking()
            .Where(d => ids.Contains(d.EmploymentId) && d.WorkDate >= start && d.WorkDate <= end && d.SupersededAt == null)
            .Select(d => new { d.EmploymentId, d.WorkDate, d.DayType, d.PolicyVersionId }).ToListAsync(ct).ConfigureAwait(false);

        // What each statutory calculator needs, frozen once for the batch.
        var statutory = new Dictionary<string, IReadOnlyDictionary<Guid, JsonElement>>(StringComparer.Ordinal);
        var passThrough = PayRunKinds.PassThrough(run.Kind); // S1.62b: a held_release run asks no calculator and keeps no structure (the held run worked it all out)
        foreach (var calculator in calculators.Where(_ => !passThrough).OrderBy(c => c.Code, StringComparer.Ordinal))
        {
            statutory[calculator.Code] = await calculator.FreezeAsync(
                new StatutoryFreezeRequest(run.CompanyId, run.Id, run.PayPeriodId, ctx.Period.TaxYear, ctx.Period.PeriodNo, start, end, ids), ct).ConfigureAwait(false);
        }

        var runFacts = new SnapshotRun(run.Id, run.Kind, run.CompanyId, run.PayGroupId, run.PayPeriodId, ctx.Period.TaxYear, ctx.Period.PeriodNo, start, end, run.CurrencyCode, ctx.CurrencyDecimals, ctx.RoundingMode);
        var snapshots = new Dictionary<Guid, PaySnapshot>();
        foreach (var id in ids)
        {
            if (!employments.TryGetValue(id, out var e))
            {
                continue;
            }

            var own = assignments.Where(a => a.EmploymentId == id).ToList();
            var release = early.GetValueOrDefault(id);
            if (run.Kind == PayRunKinds.EarlySalary && release is null)
            {
                continue; // no reservation: nothing to pay early
            }

            var employed = Employed(e, own, ctx.Group.Id, start, release is not null && leaving.TryGetValue(id, out var lastDay) && lastDay < end ? lastDay : end);
            var comp = passThrough ? [] : compensation.Where(c => c.EmploymentId == id).ToList();
            var structures = comp.Select(c => c.StructureId).ToHashSet();
            var rowsOf = structureRows.Where(r => structures.Contains(r.StructureId)).ToList();
            var mine = inputs.Where(i => i.EmploymentId == id).OrderBy(i => i.Provider, StringComparer.Ordinal).ThenBy(i => i.Source, StringComparer.Ordinal)
                .ThenBy(i => i.SourceId).ThenBy(i => i.Name, StringComparer.Ordinal).ThenBy(i => i.Date).ThenBy(i => i.ComponentId).ToList();
            var used = rowsOf.Select(r => r.ComponentId).Concat(comp.SelectMany(c => lines.Where(l => l.AssignmentId == c.Id).Select(l => l.ComponentId)))
                .Concat(mine.Where(i => i.ComponentId is not null).Select(i => i.ComponentId!.Value)).ToHashSet();
            var ownComponents = snapshotComponents.Where(c => used.Contains(c.ComponentId)).ToList();
            var ownDays = days.Where(d => d.EmploymentId == id && (release is null || d.WorkDate <= release.ReleaseDate)).ToList();
            SnapshotEarlySalary? projected = null;
            IReadOnlyDictionary<DateOnly, EffectiveShift>? planned = null; // S1.82a (R-2179): the days of an early run are all still to come, so its shift plan is read once a person
            if (release is not null)
            {
                used.Add(release.PaymentComponentId);
                ownComponents = snapshotComponents.Where(c => used.Contains(c.ComponentId)).ToList();
                var processed = ownDays.Select(d => d.WorkDate).ToHashSet();
                List<DateOnly> assumed = [.. employed.SelectMany(r => Enumerable.Range(0, r.To.DayNumber - r.From.DayNumber + 1).Select(r.From.AddDays)).Where(d => !processed.Contains(d))];
                projected = new SnapshotEarlySalary(release.Id, release.ReleaseDate, assumed.Count > 0 ? assumed[0] : release.ReleaseDate.AddDays(1), assumed, release.SharePercent, release.CapAmount, release.PaymentComponentId);
                mine = [.. mine.Where(i => i.Date is not { } on || on <= release.ReleaseDate)];
                if (CountsWork(ownComponents) || PayEngine.NeedsPlan(ownComponents.SelectMany(c => c.Versions)))
                {
                    planned = await shifts.ReadRangeAsync(id, start, end, ct).ConfigureAwait(false);
                }

                mine = [.. mine, .. CountsWork(ownComponents) ? AssumedWork(id, assumed, mine, planned!) : []];
            }

            var plan = PayEngine.NeedsPlan(ownComponents.SelectMany(c => c.Versions))
                ? new SnapshotDays(true, await NonWorkingAsync(id, start, end, ownDays.ToDictionary(d => d.WorkDate, d => d.DayType), planned, ct).ConfigureAwait(false))
                : new SnapshotDays(false, []);
            var frozen = new SortedDictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var (code, answers) in statutory)
            {
                if (answers.TryGetValue(id, out var value))
                {
                    frozen[code] = value;
                }
            }

            snapshots[id] = new PaySnapshot(
                PayEngine.Version,
                runFacts,
                new SnapshotEmployment(e.Id, e.EmployeeType, e.JoiningDate, e.SeparationDate, employed),
                [.. own.Select(a => new SnapshotAssignment(a.Id, a.ValidFrom, a.ValidTo, a.OrgUnitId, a.BranchId, a.PositionId, a.GradeId, a.LocationId, a.PayGroupId, a.CostAllocation.RootElement.Clone()))],
                plan,
                [.. comp.Select(c => new SnapshotCompensation(c.Id, c.StructureId, c.ValidFrom, c.ValidTo, c.CurrencyCode,
                    [.. lines.Where(l => l.AssignmentId == c.Id).OrderBy(l => l.ComponentId).Select(l => new SnapshotCompensationLine(l.ComponentId, l.Amount, l.Percent, l.Units))]))],
                [.. rowsOf.Select(r => new SnapshotStructureRow(r.Id, r.StructureId, r.ComponentId, r.EvaluationOrder, r.DefaultAmount, r.DefaultPercent, r.IsMandatory, r.CurrencyCode, r.ValidFrom, r.ValidTo))],
                ownComponents,
                [.. tables.Where(t => ownComponents.SelectMany(c => c.Versions).Any(v => v.TableCode == t.Code))],
                mine,
                [.. ownDays.Where(d => d.PolicyVersionId is not null).Select(d => d.PolicyVersionId!.Value).Distinct().Order().Select(v => new SnapshotPolicy("attendance", v))],
                frozen)
            {
                Scope = passThrough ? PayMemberScopes.PassThrough : release is not null ? PayMemberScopes.EarlySalary : full.Contains(id) ? null : PayMemberScopes.Inputs,
                RecoveryCapPercent = full.Contains(id) ? ctx.RecoveryCapPercent : null,
                EarlySalary = projected,
                Rates = PeriodRates.Of(rates, comp),
            };
        }

        return snapshots;
    }

    /// <summary>
    /// S1.82a (R-2100): the last working day of each employee whose separation is accepted (the separation job writes the employment's own date only the day after it), so nobody is projected past it.
    /// </summary>
    private async Task<Dictionary<Guid, DateOnly>> LastWorkingDaysAsync(List<Guid> ids, CancellationToken ct) =>
        await db.Set<Separation>().AsNoTracking().Where(x => ids.Contains(x.EmploymentId) && (x.Status == "accepted" || x.Status == "completed") && x.LastWorkingDay != null)
            .GroupBy(x => x.EmploymentId).Select(g => new { g.Key, Day = g.Min(x => x.LastWorkingDay!.Value) }).ToDictionaryAsync(x => x.Key, x => x.Day, ct).ConfigureAwait(false);

    /// <summary>Whether a component's version counts worked days or hours.</summary>
    private static bool CountsWork(List<SnapshotComponent> components) => components.SelectMany(c => c.Versions).Any(v => v.Method is "attendance_linked" or "per_hour" || (v.Formula is { } f
        && (f.Contains("$" + PayInputNames.WorkedDays, StringComparison.Ordinal) || f.Contains("$" + PayInputNames.WorkedHours, StringComparison.Ordinal))));

    /// <summary>
    /// S1.82a (CR-201, R-2100): each assumed day that the plan makes a working day is one worked day with the shift's planned hours (none when no shift is planned), as if the person were present.
    /// Read only when a component counts worked days or hours (<see cref="CountsWork"/>); the pay by calendar days needs no plan.
    /// </summary>
    private static List<PayInputItem> AssumedWork(Guid employmentId, List<DateOnly> assumed, IReadOnlyList<PayInputItem> known, IReadOnlyDictionary<DateOnly, EffectiveShift> planned)
    {
        var items = new List<PayInputItem>();

        // A whole day of unpaid leave already approved up to the release date is a known fact: not a day worked.
        var away = known.Where(i => i.Name == PayInputNames.UnpaidLeaveDays && i.Value >= 1m && i.Date is not null).Select(i => i.Date!.Value).ToHashSet();
        foreach (var day in assumed)
        {
            var shift = planned.GetValueOrDefault(day);
            if (shift?.DayType is "weekly_off" or "holiday" || away.Contains(day))
            {
                continue;
            }

            items.Add(new PayInputItem(employmentId, EarlySalaryRules.ProjectionProvider, "hrm.shifts", shift?.ShiftId, PayInputNames.WorkedDays, 1m, day));
            if (shift is { Start: { } from, End: { } to })
            {
                var minutes = (int)(to.ToTimeSpan() - from.ToTimeSpan()).TotalMinutes + (shift.CrossesMidnight ? 1440 : 0) - (shift.BreakMinutes ?? 0);
                if (minutes > 0)
                {
                    items.Add(new PayInputItem(employmentId, EarlySalaryRules.ProjectionProvider, "hrm.shifts", shift.ShiftId, PayInputNames.WorkedHours, PayRounding.Internal(minutes / 60m), day));
                }
            }
        }

        return items;
    }

    /// <summary>
    /// The employees of the run paid the period in full (S1.39b): every employee of a regular or final-settlement run; in a correction run those whose result of the
    /// period was reversed and is not corrected by another run (FR-XM-27); nobody in a bonus or advance run.
    /// </summary>
    public async Task<HashSet<Guid>> FullMembersAsync(PayRun run, IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        if (PayRunKinds.PaysPeriod(run.Kind))
        {
            return [.. ids];
        }

        if (run.Kind != PayRunKinds.Correction || ids.Count == 0)
        {
            return [];
        }

        var reversed = await CorrectedResultsAsync(db, run, ids, ct).ConfigureAwait(false);
        return [.. reversed.Where(r => r.Value.Full).Select(r => r.Key)];
    }

    /// <summary>
    /// For a correction run: per employee, the result of the run's period that was reversed and that no other run (not cancelled) corrects yet: the result the
    /// correction's own result names in <c>corrects_result_id</c> (S1.39b, FR-XM-27), and whether the reversed result paid the period (a regular or final-settlement
    /// result, or a correction of one): then the correction pays the period in full, else only the inputs the reversal gave back.
    /// </summary>
    public static async Task<Dictionary<Guid, (Guid ResultId, bool Full)>> CorrectedResultsAsync(HrmDbContext db, PayRun run, IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        var list = ids.ToList();
        var rows = await (from v in db.Set<PayResultReversal>().AsNoTracking()
                          join x in db.Set<PayResult>().AsNoTracking() on v.ResultId equals x.Id
                          join xr in db.Set<PayRun>().AsNoTracking() on x.PayRunId equals xr.Id
                          join rows2 in db.Set<PayRunEmployee>().AsNoTracking() on new { RunId = xr.Id, x.EmploymentId } equals new { RunId = rows2.PayRunId, rows2.EmploymentId }
                          where x.CompanyId == run.CompanyId && x.PayPeriodId == run.PayPeriodId && list.Contains(x.EmploymentId)
                                && xr.Kind != PayRunKinds.EarlySalary // S1.82a (R-2103): a reversed early payment is not paid again; the regular run pays the month
                                && !(from c in db.Set<PayResult>()
                                     join r in db.Set<PayRun>() on c.PayRunId equals r.Id
                                     where c.CorrectsResultId == x.Id && r.Id != run.Id && r.Status != "cancelled"
                                     select c.Id).Any()
                          orderby v.ReversedAt
                          select new { x.EmploymentId, x.Id, xr.Kind, rows2.Snapshot }).ToListAsync(ct).ConfigureAwait(false);
        var answer = new Dictionary<Guid, (Guid, bool)>();
        foreach (var r in rows)
        {
            // The latest reversal wins (one result per employee and run is reversed at most once). A correction result paid the period when its snapshot did.
            var full = PayRunKinds.PaysPeriod(r.Kind) || (r.Kind == PayRunKinds.Correction && !PaySnapshotCodec.Read(PaySnapshotCodec.Unpack(r.Snapshot)).InputsOnly);
            answer[r.EmploymentId] = (r.Id, full);
        }

        return answer;
    }

    /// <summary>
    /// The facts of one employment for a period as they stand now (slice S1.39a, the what-if of a locked period; ruling Q1): the employment's days in the pay group, its
    /// assignments, the compensation rows with their lines, the rows of their structures and the components they name with every version in force during the period.
    /// Read the same way as <see cref="BuildAsync"/> reads them; no input provider and no statutory calculator is asked (the period's inputs stay as frozen).
    /// </summary>
    public static async Task<RetroFacts> FactsAsync(HrmDbContext db, Guid companyId, Guid payGroupId, Guid employmentId, DateOnly start, DateOnly end, CancellationToken ct)
    {
        var e = await db.Set<Employment>().AsNoTracking().FirstAsync(x => x.Id == employmentId, ct).ConfigureAwait(false);
        var own = await db.Set<EmploymentAssignment>().AsNoTracking()
            .Where(a => a.EmploymentId == employmentId && a.ValidFrom <= end && (a.ValidTo == null || a.ValidTo > start))
            .OrderBy(a => a.ValidFrom).ThenBy(a => a.Id).ToListAsync(ct).ConfigureAwait(false);
        var comp = await CompensationPlanner.Live(db.Set<CompensationAssignment>().AsNoTracking())
            .Where(c => c.EmploymentId == employmentId && c.ValidFrom <= end && (c.ValidTo == null || c.ValidTo > start))
            .OrderBy(c => c.ValidFrom).ThenBy(c => c.Id).ToListAsync(ct).ConfigureAwait(false);
        var compensationIds = comp.Select(c => c.Id).ToList();
        var lines = await db.Set<CompensationLine>().AsNoTracking().Where(l => compensationIds.Contains(l.AssignmentId)).ToListAsync(ct).ConfigureAwait(false);
        var structureIds = comp.Select(c => c.StructureId).Distinct().ToList();
        var rows = await db.Set<SalaryStructureComponent>().AsNoTracking()
            .Where(r => structureIds.Contains(r.StructureId) && r.ValidFrom <= end && (r.ValidTo == null || r.ValidTo > start))
            .OrderBy(r => r.StructureId).ThenBy(r => r.ValidFrom).ThenBy(r => r.EvaluationOrder).ThenBy(r => r.Id).ToListAsync(ct).ConfigureAwait(false);
        var componentIds = rows.Select(r => r.ComponentId).Concat(lines.Select(l => l.ComponentId)).Distinct().ToList();
        var components = await db.Set<PayComponent>().AsNoTracking().Where(c => componentIds.Contains(c.Id) && c.CompanyId == companyId).ToListAsync(ct).ConfigureAwait(false);
        var versions = await db.Set<PayComponentVersion>().AsNoTracking()
            .Where(v => componentIds.Contains(v.ComponentId) && v.ValidFrom <= end && (v.ValidTo == null || v.ValidTo > start))
            .OrderBy(v => v.ValidFrom).ThenBy(v => v.Id).ToListAsync(ct).ConfigureAwait(false);
        return new RetroFacts(
            [.. comp.Select(c => new SnapshotCompensation(c.Id, c.StructureId, c.ValidFrom, c.ValidTo, c.CurrencyCode,
                [.. lines.Where(l => l.AssignmentId == c.Id).OrderBy(l => l.ComponentId).Select(l => new SnapshotCompensationLine(l.ComponentId, l.Amount, l.Percent, l.Units))]))],
            [.. rows.Select(r => new SnapshotStructureRow(r.Id, r.StructureId, r.ComponentId, r.EvaluationOrder, r.DefaultAmount, r.DefaultPercent, r.IsMandatory, r.CurrencyCode, r.ValidFrom, r.ValidTo))],
            [.. components.OrderBy(c => c.Code, StringComparer.Ordinal).Select(c => new SnapshotComponent(c.Id, c.Code, c.Kind, c.PayslipOrder, [.. versions.Where(v => v.ComponentId == c.Id).Select(Version)]))],
            new SnapshotEmployment(e.Id, e.EmployeeType, e.JoiningDate, e.SeparationDate, Employed(e, own, payGroupId, start, end)),
            [.. own.Select(a => new SnapshotAssignment(a.Id, a.ValidFrom, a.ValidTo, a.OrgUnitId, a.BranchId, a.PositionId, a.GradeId, a.LocationId, a.PayGroupId, a.CostAllocation.RootElement.Clone()))],
            []);
    }

    /// <summary>The rows of one salary structure in force during a period and the components they name with their versions (the preview of a proposed revision, S1.39a).</summary>
    public static async Task<(List<SnapshotStructureRow> Rows, List<SnapshotComponent> Components)> StructureFactsAsync(HrmDbContext db, Guid companyId, Guid structureId, DateOnly start, DateOnly end, CancellationToken ct)
    {
        var rows = await db.Set<SalaryStructureComponent>().AsNoTracking()
            .Where(r => r.StructureId == structureId && r.ValidFrom <= end && (r.ValidTo == null || r.ValidTo > start))
            .OrderBy(r => r.ValidFrom).ThenBy(r => r.EvaluationOrder).ThenBy(r => r.Id).ToListAsync(ct).ConfigureAwait(false);
        var ids = rows.Select(r => r.ComponentId).Distinct().ToList();
        var components = await db.Set<PayComponent>().AsNoTracking().Where(c => ids.Contains(c.Id) && c.CompanyId == companyId).ToListAsync(ct).ConfigureAwait(false);
        var versions = await db.Set<PayComponentVersion>().AsNoTracking()
            .Where(v => ids.Contains(v.ComponentId) && v.ValidFrom <= end && (v.ValidTo == null || v.ValidTo > start))
            .OrderBy(v => v.ValidFrom).ThenBy(v => v.Id).ToListAsync(ct).ConfigureAwait(false);
        return (
            [.. rows.Select(r => new SnapshotStructureRow(r.Id, r.StructureId, r.ComponentId, r.EvaluationOrder, r.DefaultAmount, r.DefaultPercent, r.IsMandatory, r.CurrencyCode, r.ValidFrom, r.ValidTo))],
            [.. components.OrderBy(c => c.Code, StringComparer.Ordinal).Select(c => new SnapshotComponent(c.Id, c.Code, c.Kind, c.PayslipOrder, [.. versions.Where(v => v.ComponentId == c.Id).Select(Version)]))]);
    }

    /// <summary>The days of the period on which the employment is employed in the pay group, as inclusive ranges.</summary>
    private static List<DateRange> Employed(Employment e, List<EmploymentAssignment> assignments, Guid group, DateOnly start, DateOnly end)
    {
        var ranges = new List<DateRange>();
        DateOnly? open = null;
        for (var d = start; d <= end; d = d.AddDays(1))
        {
            var day = d;
            var on = day >= e.JoiningDate && (e.SeparationDate is null || day <= e.SeparationDate)
                     && assignments.Any(a => a.PayGroupId == group && a.ValidFrom <= day && (a.ValidTo is null || a.ValidTo > day));
            if (on && open is null)
            {
                open = day;
            }
            else if (!on && open is { } from)
            {
                ranges.Add(new DateRange(from, day.AddDays(-1)));
                open = null;
            }
        }

        if (open is { } last)
        {
            ranges.Add(new DateRange(last, end));
        }

        return ranges;
    }

    /// <summary>The planned weekly-off and holiday dates of the period: the processed day's type, else the effective shift (a day nothing plans is working).</summary>
    private async Task<List<DateOnly>> NonWorkingAsync(Guid employmentId, DateOnly start, DateOnly end, Dictionary<DateOnly, string> processed, IReadOnlyDictionary<DateOnly, EffectiveShift>? planned, CancellationToken ct)
    {
        var result = new List<DateOnly>();
        for (var d = start; d <= end; d = d.AddDays(1))
        {
            var type = processed.TryGetValue(d, out var t) ? t : planned is not null ? planned.GetValueOrDefault(d)?.DayType : (await shifts.ReadAsync(employmentId, d, ct).ConfigureAwait(false))?.DayType;
            if (type is "weekly_off" or "holiday")
            {
                result.Add(d);
            }
        }

        return result;
    }

    internal static SnapshotVersion Version(PayComponentVersion v)
    {
        var flags = new SortedDictionary<string, bool>(StringComparer.Ordinal);
        foreach (var p in v.StatutoryFlags.RootElement.EnumerateObject())
        {
            flags[p.Name] = p.Value.ValueKind == JsonValueKind.True;
        }

        int? divisor = null;
        string? count = null;
        if (v.ProRataParams is { } pp && pp.RootElement.ValueKind == JsonValueKind.Object)
        {
            divisor = pp.RootElement.TryGetProperty("divisor", out var dv) && dv.TryGetInt32(out var di) ? di : null;
            count = pp.RootElement.TryGetProperty("count", out var cv) ? cv.GetString() : null;
        }

        return new SnapshotVersion(v.Id, v.ValidFrom, v.ValidTo, v.Method, v.Formula, [.. v.BaseComponentIds], v.StatutoryTableCode, v.ProRataRule, divisor, count, flags, v.TaxTreatment);
    }
}
