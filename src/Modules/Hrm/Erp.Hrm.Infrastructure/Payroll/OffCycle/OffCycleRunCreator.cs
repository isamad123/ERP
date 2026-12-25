using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Payroll.Engine;
using Erp.Kernel.Contracts.Numbering;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Payroll.OffCycle;

/// <summary>
/// Creates off-cycle runs (slice S1.39b Build item 6; FR-HRM-PAY-15, FR-XM-06, ruling Q4): a <c>bonus</c>, <c>correction</c>, <c>advance</c> or <c>final_settlement</c>
/// run of a pay group's open period, numbered from the same scheme as regular runs, with its employees fixed when it is created (a row each, status <c>included</c>,
/// no snapshot yet): the listed employees (each assigned to the pay group on some day of the period) or the kind's rule. The regular run of the period is never
/// touched; several off-cycle runs of a period may exist; the exclusion constraint keeps an employee out of both the regular and a final-settlement run of a period.
/// The caller (the run service, a released bonus batch, S1.43's settlement) has checked the permission and the pay group's scope.
/// </summary>
internal sealed partial class OffCycleRunCreator(HrmDbContext db, IClock clock, ICurrentActor actor, INumberAllocator numbers) : IOffCycleRuns
{
    private const string P = "errors.hrm.pay.run.";
    public const string KindUnknown = P + "kind_unknown";
    public const string NoMembers = P + "no_members";
    public const string NotInGroup = P + "employment_not_in_group";
    public const string NotALeaver = P + "not_a_leaver";
    public const string AdvanceComponent = P + "advance_component";
    public const string TooManyMembers = P + "too_many_members";

    private const string Savepoint = "off_cycle_run";

    /// <summary>S1.82a (R-2171): one live early release a person and day, whatever the pay group.</summary>
    private const string ReleaseDays = "ex_early_salary_releases_employment_id_period";

    /// <summary>The most employees one off-cycle run may name.</summary>
    public const int MaxMembers = 50_000;

    /// <summary>The snapshot column of an employee chosen at the run's creation, before the first calculation (never read: the hash is empty).</summary>
    public static JsonDocument NoSnapshot() => JsonDocument.Parse("""{"format":"none"}""");

    public Task<OffCycleRunOutcome> CreateAsync(OffCycleRunCreate request, CancellationToken cancellationToken) => CreateAsync(request, allowBonus: true, cancellationToken);

    /// <summary>Creates the run (see <see cref="IOffCycleRuns"/>); a bonus run only when <paramref name="allowBonus"/> (its released batch makes it).</summary>
    /// <param name="request">The run to create.</param>
    /// <param name="allowBonus">Whether a bonus run may be made (only by its released batch).</param>
    /// <param name="ct">Cancellation.</param>
    /// <param name="refuseOwnPayOf">S1.62b (FR-XM-32): a user whose own claim or released salary the run would pay; such a run is refused (<see cref="OwnPay"/>).</param>
    public async Task<OffCycleRunOutcome> CreateAsync(OffCycleRunCreate request, bool allowBonus, CancellationToken ct, Guid? refuseOwnPayOf = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!PayRunKinds.OffCycle.Contains(request.Kind) || (request.Kind == PayRunKinds.Bonus && !allowBonus) || request.Kind == PayRunKinds.EarlySalary) // S1.82a: made with its terms by EarlySalaryRuns only
        {
            return Refused(KindUnknown, new() { ["kind"] = request.Kind });
        }

        var payGroup = await db.Set<PayGroup>().AsNoTracking().FirstOrDefaultAsync(g => g.Id == request.PayGroupId && !g.IsDeleted, ct).ConfigureAwait(false);
        var period = await db.Set<PayPeriod>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == request.PayPeriodId, ct).ConfigureAwait(false);
        if (payGroup is null || period is null || period.PayGroupId != payGroup.Id)
        {
            return Refused(period is null ? "errors.data.not_found" : PayRunService.PeriodOfOtherGroup);
        }

        if (!payGroup.IsActive)
        {
            return Refused(PayRunService.GroupInactive);
        }

        if (period.Status == "closed")
        {
            return Refused(PayRunService.PeriodClosed);
        }

        if (request.EmploymentIds.Count > MaxMembers || (request.SourceIds?.Count ?? 0) > MaxMembers)
        {
            return Refused(TooManyMembers, new() { ["most"] = MaxMembers });
        }

        if (request.Kind is PayRunKinds.ExpensePayment or PayRunKinds.HeldRelease)
        {
            return await PaymentRunAsync(request, payGroup, period, refuseOwnPayOf, ct).ConfigureAwait(false); // S1.62b: members are the claims' or holds' employees
        }

        if (request.Kind == PayRunKinds.Advance)
        {
            var component = request.AdvanceComponentId is { } cid ? await AdvanceComponentAsync(payGroup.CompanyId, cid, period.EndDate, ct).ConfigureAwait(false) : false;
            if (!component)
            {
                return Refused(AdvanceComponent);
            }
        }

        var inGroup = await InGroupAsync(payGroup, period, ct).ConfigureAwait(false);
        List<Guid> members;
        if (request.EmploymentIds.Count > 0)
        {
            members = [.. request.EmploymentIds.Distinct().Order()];
            var outside = members.Where(id => !inGroup.Contains(id)).Take(50).ToList();
            if (outside.Count > 0)
            {
                return Refused(NotInGroup, new() { ["employmentIds"] = outside });
            }
        }
        else
        {
            members = await RuleAsync(request.Kind, payGroup, period, inGroup, ct).ConfigureAwait(false);
        }

        if (members.Count == 0)
        {
            return Refused(NoMembers, new() { ["kind"] = request.Kind });
        }

        if (request.Kind == PayRunKinds.FinalSettlement)
        {
            var leavers = await LeaversAsync(members, period.EndDate, ct).ConfigureAwait(false);
            var staying = members.Where(id => !leavers.Contains(id)).Take(50).ToList();
            if (staying.Count > 0)
            {
                return Refused(NotALeaver, new() { ["employmentIds"] = staying });
            }
        }

        var facts = new Dictionary<string, object?>
        {
            ["kind"] = request.Kind,
            ["members"] = members.Count,
            ["chosenBy"] = request.EmploymentIds.Count > 0 ? "list" : "rule",
            ["advanceComponentId"] = request.AdvanceComponentId,
        };
        return await MakeAsync(payGroup, period, request.Kind, members, facts, null, ct).ConfigureAwait(false);
    }

    /// <summary>The employees a run of the period may name: assigned to the pay group on some day of the period, not cancelled, joined by its end and not gone before its start (as a regular run).</summary>
    internal async Task<HashSet<Guid>> InGroupAsync(PayGroup payGroup, PayPeriod period, CancellationToken ct) =>
        (await (from a in db.Set<EmploymentAssignment>().AsNoTracking()
                join e in db.Set<Employment>().AsNoTracking() on a.EmploymentId equals e.Id
                where a.PayGroupId == payGroup.Id && a.ValidFrom <= period.EndDate && (a.ValidTo == null || a.ValidTo > period.StartDate)
                      && e.CompanyId == payGroup.CompanyId && e.Status != "cancelled" && e.JoiningDate <= period.EndDate
                      && (e.SeparationDate == null || e.SeparationDate >= period.StartDate)
                select e.Id).Distinct().ToListAsync(ct).ConfigureAwait(false)).ToHashSet();

    /// <summary>
    /// Makes the run, numbered from the regular scheme, with a row per member (status <c>included</c>, no snapshot yet), on the caller's transaction (under a savepoint, so a
    /// refusal takes everything back) or its own; <paramref name="after"/> writes what the kind reserves for the run in the same transaction (S1.62b: claim inputs, holds) and
    /// may refuse with a key and facts.
    /// </summary>
    internal async Task<OffCycleRunOutcome> MakeAsync(PayGroup payGroup, PayPeriod period, string kind, List<Guid> members, Dictionary<string, object?> stageFacts,
        Func<PayRun, Task<OffCycleRunOutcome?>>? after, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var user = actor.UserId;
        var own = db.Database.CurrentTransaction is null;
        var tx = own ? await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false) : db.Database.CurrentTransaction!;
        if (!own)
        {
            // Review S1.39b finding 12: on the caller's transaction a refusal takes back the run and its number too, never leaving an empty run behind.
            await tx.CreateSavepointAsync(Savepoint, ct).ConfigureAwait(false);
        }

        try
        {
            var run = new PayRun
            {
                Id = Guid.CreateVersion7(now),
                CompanyId = payGroup.CompanyId,
                RunNo = await numbers.AssignAsync(new NumberRequest(PayRunService.NumberType, payGroup.CompanyId, null, period.EndDate), tx.GetDbTransaction(), ct).ConfigureAwait(false),
                PayGroupId = payGroup.Id,
                PayPeriodId = period.Id,
                Kind = kind,
                CurrencyCode = payGroup.CurrencyCode,
                Status = "created",
                CreatedAt = now,
                CreatedBy = user,
                UpdatedAt = now,
                UpdatedBy = user,
            };
            run.StageLog = PayCalculator.Stage(null, "created", now, user, stageFacts);
            db.Add(run);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            foreach (var id in members)
            {
                db.Add(new PayRunEmployee
                {
                    Id = Guid.CreateVersion7(now),
                    CompanyId = run.CompanyId,
                    PayRunId = run.Id,
                    EmploymentId = id,
                    PeriodStart = period.StartDate,
                    PeriodEnd = period.EndDate,
                    RunKind = run.Kind,
                    RunStatus = "created",
                    Snapshot = NoSnapshot(),
                    SnapshotHash = [],
                    ValidationFlags = [],
                    Status = "included",
                    CreatedAt = now,
                    CreatedBy = user,
                    UpdatedAt = now,
                    UpdatedBy = user,
                });
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            if (after is not null && await after(run).ConfigureAwait(false) is { } refused)
            {
                await UndoAsync().ConfigureAwait(false);
                return refused;
            }

            if (own)
            {
                await tx.CommitAsync(ct).ConfigureAwait(false);
            }

            return new OffCycleRunOutcome(run.Id, run.RunNo, members);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.ExclusionViolation, ConstraintName: not ReleaseDays })
        {
            await UndoAsync().ConfigureAwait(false);
            return Refused(PayRunService.EmployeeConflict); // a leaver already in the period's regular run or another settlement run
        }
        catch (DbUpdateException e) when (kind == PayRunKinds.EarlySalary && e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.ExclusionViolation })
        {
            await UndoAsync().ConfigureAwait(false);
            return Refused(EarlySalary.EarlySalaryRuns.AlreadyReleased); // S1.82a: another early run of the same days reserved one of its people meanwhile (the keys of hrm.early_salary_releases)
        }
        catch (Exception e) when (kind is PayRunKinds.ExpensePayment or PayRunKinds.HeldRelease
                                  && (e as PostgresException ?? e.InnerException as PostgresException) is { SqlState: PostgresErrorCodes.CheckViolation or PostgresErrorCodes.UniqueViolation })
        {
            // S1.62b: a claim or hold taken by another run, paid or changed since it was read (the database rules ck_expense_claims_payment_run, ck_salary_holds_rules and
            // the live-input key): nothing is made.
            await UndoAsync().ConfigureAwait(false);
            return Refused(SourceChanged);
        }
        finally
        {
            if (own)
            {
                await tx.DisposeAsync().ConfigureAwait(false);
            }
        }

        async Task UndoAsync()
        {
            db.ChangeTracker.Clear();
            if (own)
            {
                await tx.RollbackAsync(ct).ConfigureAwait(false);
            }
            else
            {
                await tx.RollbackToSavepointAsync(Savepoint, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>The employees a kind's rule chooses (S1.39b Build item 6): a correction run the reversed and uncorrected results of the period and the pending adjustments; an advance run the approved advances not paid out.</summary>
    private async Task<List<Guid>> RuleAsync(string kind, PayGroup group, PayPeriod period, HashSet<Guid> inGroup, CancellationToken ct)
    {
        var ids = inGroup.ToList();
        switch (kind)
        {
            case PayRunKinds.Correction:
                var probe = new PayRun { Id = Guid.Empty, CompanyId = group.CompanyId, PayPeriodId = period.Id, Kind = PayRunKinds.Correction, RunNo = string.Empty, CurrencyCode = group.CurrencyCode, Status = "created", StageLog = JsonDocument.Parse("[]") };
                var reversed = (await PaySnapshotBuilder.CorrectedResultsAsync(db, probe, ids, ct).ConfigureAwait(false)).Keys;
                var waiting = (await Retro.RetroInputProvider.WaitingAsync(db, group.CompanyId, group.CurrencyCode, period.StartDate, ids, ct).ConfigureAwait(false)).Select(a => a.EmploymentId);
                return [.. reversed.Concat(waiting).Distinct().Order()];
            case PayRunKinds.Advance:
                return [.. (await AdvanceInputProvider.ApprovedAsync(db, group.CompanyId, group.CurrencyCode, ids, ct).ConfigureAwait(false)).Select(a => a.EmploymentId).Distinct().Order()];
            default:
                return []; // a bonus run is made by its batch, a final settlement names its leavers
        }
    }

    /// <summary>The employments that leave by the period's end: a separation date, or the last working day of an accepted or completed separation.</summary>
    private async Task<HashSet<Guid>> LeaversAsync(List<Guid> ids, DateOnly end, CancellationToken ct)
    {
        var dated = await db.Set<Employment>().AsNoTracking().Where(e => ids.Contains(e.Id) && e.SeparationDate != null && e.SeparationDate <= end).Select(e => e.Id).ToListAsync(ct).ConfigureAwait(false);
        var accepted = await db.Set<Separation>().AsNoTracking()
            .Where(x => ids.Contains(x.EmploymentId) && (x.Status == "accepted" || x.Status == "completed") && x.LastWorkingDay != null && x.LastWorkingDay <= end)
            .Select(x => x.EmploymentId).ToListAsync(ct).ConfigureAwait(false);
        return [.. dated.Concat(accepted)];
    }

    /// <summary>The component an advance run pays advances with: the company's, of kind earning or reimbursement, with a version in force at the period's end that is not statutory.</summary>
    private async Task<bool> AdvanceComponentAsync(Guid companyId, Guid componentId, DateOnly end, CancellationToken ct)
    {
        var component = await db.Set<PayComponent>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == componentId && c.CompanyId == companyId, ct).ConfigureAwait(false);
        if (component is null || component.Kind is not ("earning" or "reimbursement"))
        {
            return false;
        }

        var version = await db.Set<PayComponentVersion>().AsNoTracking().Where(v => v.ComponentId == componentId && v.ValidFrom <= end && (v.ValidTo == null || v.ValidTo > end))
            .Select(v => v.StatutoryFlags).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return version is not null && !(version.RootElement.TryGetProperty("statutory", out var f) && f.ValueKind == JsonValueKind.True);
    }

    private static OffCycleRunOutcome Refused(string key, Dictionary<string, object?>? facts = null) => new(null, null, [], key, facts);
}
