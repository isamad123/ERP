using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Letters;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Letters;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Contracts.Separations;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Payroll.Settlements;

/// <summary>
/// The final settlement (slice S1.43, CR-099 S1.43 detail; FR-HRM-PAY-26, -27, FR-XM-29, FR-XM-05, FR-XM-06, FR-XM-32, FR-HRM-ONB-17). One settlement per employment (not
/// cancelled): opened from an accepted separation with its final-settlement run (the S1.39b hook), calculated from the settlement calculators, the recovered open items and
/// HR's own lines, sent for approval only when every open item of the leaver is resolved (recovered, written off with approval, or reassigned) and every line can complete,
/// approved by a person other than its maker, the people who worked on it and the leaver, paid by its run and then final. Every call checks the permission, the data scope of
/// <c>hrm.final_settlements</c> and the salary class of amounts (GHR-06); nobody works on their own settlement.
/// </summary>
internal sealed partial class SettlementService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    ISensitiveAccessLog accessLog,
    EmploymentApplier applier,
    ISeparationClearance clearance,
    IEnumerable<ISettlementCalculator> calculators,
    IOutstandingLoans loans,
    IOffCycleRuns offCycle,
    IWorkflowService workflow,
    IWorkflowTaskHandover handover,
    ISettings settings,
    SettlementFacts facts,
    ILetterService letters,
    Erp.Hrm.Contracts.Compensation.IProvidentFundBalances funds,
    Erp.Kernel.Contracts.Identity.IUserDirectory users,
    IEnumerable<IPayInputProvider> providers,
    Erp.Kernel.Contracts.Jobs.IJobRequests jobs,
    Attendance.AttendanceClosings closings) : ISettlementService
{
    private const string P = "errors.hrm.settlement.";
    public const string SeparationNotAccepted = P + "separation_not_accepted";
    public const string AlreadyOpen = P + "already_open";
    public const string OwnSettlement = P + "own_settlement";
    public const string NoPayGroup = P + "no_pay_group";
    public const string NoPeriod = P + "no_period";
    public const string AlreadySettled = P + "already_settled";
    public const string InRegularRun = P + "in_regular_run";
    public const string NotDrafting = P + "not_drafting";
    public const string Stale = P + "stale";
    public const string KindNotManual = P + "kind_not_manual";
    public const string AmountPositive = P + "amount_positive";
    public const string ComponentUnknown = P + "component_unknown";
    public const string ComponentMissing = P + "component_missing";
    public const string ComponentKind = P + "component_kind";
    public const string NotManualLine = P + "not_manual_line";
    public const string NoteRequired = P + "note_required";
    public const string TooLong = P + "too_long";
    public const string ItemResolved = P + "item_resolved";

    /// <summary>S1.82a (R-2174): more is owed now than the write-off that was asked for; it is rejected or withdrawn and asked again with the right amount and route.</summary>
    public const string WriteOffGrew = P + "writeoff_grew";
    public const string ResolutionUnknown = P + "resolution_unknown";
    public const string ReasonRequired = P + "reason_required";
    public const string PersonRequired = P + "person_required";
    public const string NothingToRecover = P + "nothing_to_recover";
    public const string ValueRequired = P + "value_required";
    public const string RunNotCalculated = P + "run_not_calculated";
    public const string RunStale = SettlementReadiness.RunStale;
    public const string CancelNeedsChecker = P + "cancel_needs_checker";
    public const string CancelLettersFirst = P + "cancel_letters_first";

    /// <summary>G24 (R-3860): closed attendance is opened by a checker (the right to approve settlements) who did not work on this one, as an approved settlement is undone.</summary>
    public const string OpenNeedsChecker = P + "open_needs_checker";

    /// <summary>G24 (R-3860): the run is in its own approval or pays somebody else too, so it is not cancelled from here.</summary>
    public const string RunNotOurs = P + "run_not_cancellable";
    public const string RunLocked = P + "run_locked";
    public const string NotApproved = P + "not_approved";
    public const string DocumentsIssued = P + "documents_issued";
    public const string DocumentsMissing = P + "documents_missing";
    public const string AlreadyAcknowledged = P + "already_acknowledged";
    public const string NotYours = P + "not_yours";
    public const string ReassignFailed = P + "reassign_failed";
    public const string WaitsForWithdrawal = P + "waits_for_withdrawal";

    /// <summary>The run statuses from which a run's results are final (FR-XM-05).</summary>
    public static readonly string[] FinalRun = ["locked", "paid", "posted", "closed"];

    /// <summary>The run statuses in which a settlement may be sent: calculated and not yet locked.</summary>
    public static readonly string[] CalculatedRun = ["calculated", "validated", "in_review", "approved"];

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> ListAsync(SettlementQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(SettlementPermissions.Read, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var rows = await scope.ApplyAsync(db.Set<FinalSettlement>().AsNoTracking(), FinalSettlementAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(query.Status))
        {
            rows = rows.Where(s => s.Status == query.Status);
        }

        if (query.EmploymentId is { } employment)
        {
            rows = rows.Where(s => s.EmploymentId == employment);
        }

        // Review S1.43 finding 7 (FR-HRM-ONB-17, GHR-06): HR's list never shows a person their own settlement; they see it through /api/hrm/me/settlement only.
        var own = Access.OwnRows.OfPerson(db, actor.UserId);
        rows = rows.Where(s => !own.Any(e => e.Id == s.EmploymentId));

        var joined = from s in rows
                     join e in db.Set<Employment>().AsNoTracking() on s.EmploymentId equals e.Id
                     join p in db.Set<Person>().AsNoTracking() on e.PersonId equals p.Id
                     select new { S = s, e.EmployeeNo, Person = p };
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var term = query.Search.Trim();
            var like = global::Erp.BuildingBlocks.Infrastructure.Persistence.ListSearch.Pattern(term);
            joined = joined.Where(x => EF.Functions.ILike(x.EmployeeNo, like) || EF.Functions.ILike(global::Erp.Hrm.Infrastructure.Generated.HrmDbContext.SearchFold(x.Person.FirstName + " " + x.Person.LastName), like));
        }

        var size = Math.Clamp(query.PageSize <= 0 ? 50 : query.PageSize, 1, 200);
        var page = Math.Max(query.Page, 1);
        var total = await joined.CountAsync(ct).ConfigureAwait(false);
        var items = await joined.OrderByDescending(x => x.S.CreatedAt).ThenBy(x => x.S.Id).Skip((page - 1) * size).Take(size).ToListAsync(ct).ConfigureAwait(false);
        var salary = await SalaryOfAsync([.. items.Select(x => x.S)], ct).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            total,
            items = items.Select(x => new
            {
                id = x.S.Id, companyId = x.S.CompanyId, employmentId = x.S.EmploymentId, employeeNo = x.EmployeeNo, employeeName = PersonService.DisplayName(x.Person),
                status = x.S.Status, clearanceStatus = x.S.ClearanceStatus, lastWorkingDay = x.S.LastWorkingDay, separationKind = x.S.SeparationKind, payRunId = x.S.PayRunId,
                currencyCode = x.S.CurrencyCode, netAmount = salary.Contains(x.S.Id) ? x.S.NetAmount : null, amountsShown = salary.Contains(x.S.Id), rowVersion = x.S.RowVersion,
            }).ToList(),
        });
    }

    public async Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(SettlementPermissions.Read, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<FinalSettlement>().AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct).ConfigureAwait(false);
        if (row is null || await OwnAsync(row.EmploymentId, ct).ConfigureAwait(false) || !await scope.AllowsAsync(row, FinalSettlementAccess.Scope, "read", Source, ct).ConfigureAwait(false))
        {
            return PeopleResult.NotFound; // review S1.43 finding 7: a person's own settlement is read through /api/hrm/me/settlement only
        }

        return new PeopleResult(PeopleOutcome.Done, Body: await DetailAsync(row, (await SalaryOfAsync([row], ct).ConfigureAwait(false)).Contains(row.Id), ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Ruling Q3: a settlement opens once the separation is accepted (it may be drafted before the last working day). The final-settlement run of the pay period holding the
    /// last working day is made with it (S1.39b hook), before that period's regular run is calculated, so the regular run leaves the leaver out; an existing settlement run of the
    /// leaver that is not locked is taken over (a cancelled settlement redone, ruling Q6). Unreturned assets recorded on a cancelled settlement of the employment are carried over.
    /// </summary>
    public async Task<PeopleResult> OpenAsync(SettlementOpen request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var ct = cancellationToken;
        if (request.SeparationId is null)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["separationId"] = [PersonService.Required] });
        }

        if (!await permissions.HasPermissionAsync(SettlementPermissions.Manage, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var separation = await db.Set<Separation>().AsNoTracking().FirstOrDefaultAsync(s => s.Id == request.SeparationId, ct).ConfigureAwait(false);
        var employment = separation is null ? null : await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == separation.EmploymentId, ct).ConfigureAwait(false);
        var probe = employment is null ? null : new FinalSettlement { CompanyId = employment.CompanyId, EmploymentId = employment.Id };
        if (separation is null || employment is null || !await scope.AllowsActionAsync(probe!, FinalSettlementAccess.Scope, SettlementPermissions.Manage, Source, ct).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (await OwnEmployment.IsAsync(db, employment, actor.UserId, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(OwnSettlement);
        }

        if (separation.Status is not (SeparationStatuses.Accepted or SeparationStatuses.Completed) || separation.LastWorkingDay is not { } lastDay)
        {
            return PeopleResult.Conflict(SeparationNotAccepted, new Dictionary<string, object?> { ["status"] = separation.Status });
        }

        var payGroupId = await db.Set<EmploymentAssignment>().AsNoTracking()
            .Where(a => a.EmploymentId == employment.Id && a.ValidFrom <= lastDay && (a.ValidTo == null || a.ValidTo > lastDay))
            .OrderByDescending(a => a.ValidFrom).Select(a => a.PayGroupId).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (payGroupId is not { } groupId)
        {
            return PeopleResult.Conflict(NoPayGroup);
        }

        var group = await db.Set<PayGroup>().AsNoTracking().FirstAsync(g => g.Id == groupId, ct).ConfigureAwait(false);
        var period = await db.Set<PayPeriod>().AsNoTracking().FirstOrDefaultAsync(p => p.PayGroupId == groupId && p.StartDate <= lastDay && p.EndDate >= lastDay, ct).ConfigureAwait(false);
        if (period is null)
        {
            return PeopleResult.Conflict(NoPeriod, new Dictionary<string, object?> { ["lastWorkingDay"] = lastDay });
        }

        var now = clock.UtcNow;
        var user = actor.UserId;
        PeopleResult? result = null;
        try
        {
            await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
                await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.employments where id = {employment.Id} for update", ct).ConfigureAwait(false);
                if (await db.Set<FinalSettlement>().AsNoTracking().AnyAsync(s => s.EmploymentId == employment.Id && s.Status != SettlementStatuses.Cancelled, ct).ConfigureAwait(false))
                {
                    result = PeopleResult.Conflict(AlreadyOpen);
                    return;
                }

                // The leaver's final-settlement run: one not yet final is taken over (a redo), a final one means the leaver is settled; otherwise a new one (S1.39b).
                var runs = await (from e in db.Set<PayRunEmployee>().AsNoTracking()
                                  join r in db.Set<PayRun>().AsNoTracking() on e.PayRunId equals r.Id
                                  where e.EmploymentId == employment.Id && r.Kind == PayRunKinds.FinalSettlement && r.Status != "cancelled"
                                  select new { r.Id, r.Status, r.PayPeriodId }).ToListAsync(ct).ConfigureAwait(false);
                if (runs.Any(r => FinalRun.Contains(r.Status)))
                {
                    result = PeopleResult.Conflict(AlreadySettled);
                    return;
                }

                Guid runId;
                if (runs.FirstOrDefault() is { } existing)
                {
                    runId = existing.Id;
                }
                else
                {
                    var made = await offCycle.CreateAsync(new OffCycleRunCreate(groupId, period.Id, PayRunKinds.FinalSettlement, [employment.Id]), ct).ConfigureAwait(false);
                    if (made.RunId is not { } created)
                    {
                        result = made.ErrorKey == Engine.PayRunService.EmployeeConflict
                            ? PeopleResult.Conflict(InRegularRun, new Dictionary<string, object?> { ["payPeriodId"] = period.Id, ["periodEnd"] = period.EndDate })
                            : PeopleResult.Conflict(made.ErrorKey ?? "errors.data.invalid_request", made.Facts);
                        return;
                    }

                    runId = created;
                }

                var before = await clearance.OpenItemsAsync(employment.Id, ct).ConfigureAwait(false);
                var row = new FinalSettlement
                {
                    Id = Guid.CreateVersion7(now), CompanyId = employment.CompanyId, EmploymentId = employment.Id, SeparationId = separation.Id, PayRunId = runId, PayPeriodId = period.Id,
                    ClearanceStatus = "pending", OpenItems = OpenItemsJson(before), CurrencyCode = group.CurrencyCode, LastWorkingDay = lastDay, SeparationKind = separation.Kind,
                    Status = SettlementStatuses.Draft, CreatedAt = now, CreatedBy = user, UpdatedAt = now, UpdatedBy = user, RowVersion = 1,
                };
                db.Add(row);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                await CarryAssetsAsync(row, now, user, ct).ConfigureAwait(false);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                // Read again now the settlement and its carried assets exist (review S1.43 finding 9: a cancelled settlement's assets are owed only until the redo carries them).
                var open = await clearance.OpenItemsAsync(employment.Id, ct).ConfigureAwait(false);
                row.OpenItems = OpenItemsJson(open);
                await SyncItemsAsync(row, open, now, user, ct).ConfigureAwait(false);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                result = new PeopleResult(PeopleOutcome.Created, Body: new { id = row.Id, status = row.Status, payRunId = runId, payPeriodId = period.Id, rowVersion = row.RowVersion });
            }).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(AlreadyOpen);
        }

        return result!;
    }

    /// <summary>
    /// Ruling Q6: before its run is locked a settlement is cancelled and redone (a later settlement takes the same run over); after that, a mistake is corrected by an
    /// adjustment (FR-XM-27). A settlement waiting for approval is withdrawn through its request first. A run that was never calculated is cancelled with it. With <c>openAttendance</c> (G24, R-3860) a
    /// calculated run is cancelled too, by a checker who did not work on the settlement: the leaver's closed days open again and are worked out anew.
    /// </summary>
    public async Task<PeopleResult> CancelAsync(Guid id, SettlementCancel request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var reason = request.Reason?.Trim();
        if (string.IsNullOrEmpty(reason))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [ReasonRequired] });
        }

        if (reason.Length > SettlementResolve.MaxReason)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [TooLong] });
        }

        return await WriteAsync(id, request.RowVersion, SettlementPermissions.Manage, async (row, now, user, ct) =>
        {
            // Review S1.43 finding 10: the run row is held, so a cancel never races the run's lock (which holds it too).
            if (row.PayRunId is { } held)
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.pay_runs where id = {held} for update", ct).ConfigureAwait(false);
            }

            var run = row.PayRunId is { } r ? await db.Set<PayRun>().FirstOrDefaultAsync(x => x.Id == r, ct).ConfigureAwait(false) : null;
            if (row.Status == SettlementStatuses.Submitted)
            {
                return PeopleResult.Conflict(WaitsForWithdrawal);
            }

            var opens = request.OpenAttendance == true;
            if (opens && (!await scope.AllowsActionAsync(row, FinalSettlementAccess.Scope, SettlementPermissions.Approve, Source, ct).ConfigureAwait(false) || (await WorkedOnAsync(row, run, ct).ConfigureAwait(false)).Contains(user)))
            {
                return PeopleResult.Forbidden(OpenNeedsChecker);
            }

            // Review S1.43 finding 10 (FR-XM-32, ruling of CR-099 S1.43 detail i): an approved settlement is undone only by a checker (the approve right) who did not shape it,
            // and only once its statement and letter are cancelled (S1.24b), so no issued document keeps figures that no longer hold.
            if (row.Status == SettlementStatuses.Approved)
            {
                if (!await scope.AllowsActionAsync(row, FinalSettlementAccess.Scope, SettlementPermissions.Approve, Source, ct).ConfigureAwait(false) || (await SubjectsAsync(row, ct).ConfigureAwait(false)).Contains(user))
                {
                    return PeopleResult.Forbidden(CancelNeedsChecker);
                }

                var letterIds = new[] { row.StatementLetterId, row.FinalLetterId }.OfType<Guid>().ToList();
                if (await db.Set<EmployeeLetter>().AsNoTracking().AnyAsync(l => (letterIds.Contains(l.Id) || (l.SourceType == SettlementEvents.SourceType && l.SourceId == row.Id)) && l.Status != "cancelled", ct).ConfigureAwait(false))
                {
                    return PeopleResult.Conflict(CancelLettersFirst, new Dictionary<string, object?> { ["letterIds"] = letterIds });
                }
            }

            // A write-off waiting for its decision is decided or withdrawn first (its item is carried to a redo as open).
            if (await db.Set<FinalSettlementItem>().AsNoTracking().AnyAsync(i => i.SettlementId == row.Id && i.Status == "pending", ct).ConfigureAwait(false))
            {
                return PeopleResult.Conflict(SettlementRules.WriteOffWaiting);
            }

            if (row.Status is SettlementStatuses.Paid or SettlementStatuses.Cancelled || (run is not null && FinalRun.Contains(run.Status)))
            {
                return PeopleResult.Conflict(RunLocked, new Dictionary<string, object?> { ["status"] = row.Status, ["runStatus"] = run?.Status });
            }

            var others = run is not null && await db.Set<PayRunEmployee>().AsNoTracking().AnyAsync(e => e.PayRunId == run.Id && e.EmploymentId != row.EmploymentId, ct).ConfigureAwait(false);
            if (opens && run is not null && (others || run.Status is not ("created" or "inputs_imported" or "calculated" or "validated") || await CalculatingAsync(run, ct).ConfigureAwait(false)))
            {
                return PeopleResult.Conflict(RunNotOurs, new Dictionary<string, object?> { ["runStatus"] = run.Status });
            }

            // R-3910, R-3911: before anything is cancelled, whether the days really open.
            if (opens && run is not null && await db.Set<PayRunEmployee>().AsNoTracking().FirstOrDefaultAsync(e => e.PayRunId == run.Id && e.EmploymentId == row.EmploymentId, ct).ConfigureAwait(false) is { } closed
                && await closings.OpenRefusalAsync(closed, user, ct).ConfigureAwait(false) is { } stays)
            {
                return PeopleResult.Conflict(stays);
            }

            row.Status = SettlementStatuses.Cancelled;
            row.CancelledAt = now;
            row.CancelReason = reason;
            EmploymentApplier.Bump(row, now, user);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            if (opens && run is not null)
            {
                var members = await db.Set<PayRunEmployee>().Where(e => e.PayRunId == run.Id).ToListAsync(ct).ConfigureAwait(false);
                await OffCycle.OffCycleRunService.CancelRunAsync(db, providers, applier, run, members, reason, now, user, ct).ConfigureAwait(false);
                Attendance.AttendanceClosings.WorkOutAgain(db, members, now, user);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }
            else if (run is not null && !others && run.Status is "created" or "inputs_imported"
                && !await db.Set<PayRunEmployee>().AsNoTracking().AnyAsync(e => e.PayRunId == run.Id && e.AttendanceClosedThrough != null, ct).ConfigureAwait(false))
            {
                // Never calculated: nothing is locked and nothing paid, so the run is cancelled with its number kept (FR-XM-06) and the period is free for the regular run.
                run.Status = "cancelled";
                run.StageLog = Engine.PayCalculator.Stage(run.StageLog, "cancelled", now, user, new Dictionary<string, object?> { ["reason"] = reason, ["settlementId"] = row.Id });
                EmploymentApplier.Bump(run, now, user);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                await db.Database.ExecuteSqlInterpolatedAsync($"update hrm.pay_run_employees set run_status = 'cancelled', updated_at = {now}, updated_by = {user}, row_version = row_version + 1 where pay_run_id = {run.Id}", ct).ConfigureAwait(false);
            }

            return new PeopleResult(PeopleOutcome.Done, Body: new { id = row.Id, status = row.Status, runCancelled = run?.Status == "cancelled", rowVersion = row.RowVersion });
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Whether a calculation of the run is under way.</summary>
    private async Task<bool> CalculatingAsync(PayRun run, CancellationToken ct) =>
        Engine.PayCalculator.LastRequest(run.StageLog) is { } last && (await jobs.StatesAsync(last.JobRunIds, ct).ConfigureAwait(false)).Any(j => j.Status is "queued" or "running");

    /// <summary>The caller's own settlements (FR-HRM-ONB-17): status, last working day, their own net once approved, and the documents to acknowledge.</summary>
    public async Task<PeopleResult> MineAsync(CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        // Review S1.43 finding 7: the employee's right is the acknowledgement's, not HR's read of the table (which would show a draft with its amounts).
        if (!await permissions.HasPermissionAsync(SettlementPermissions.Acknowledge, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        // Every employment of the person, one without a sign-in of its own too: HR's pages never show it to them (R-3892).
        var rows = await (from s in db.Set<FinalSettlement>().AsNoTracking()
                          join e in Access.OwnRows.OfPerson(db, actor.UserId) on s.EmploymentId equals e.Id
                          where s.Status != SettlementStatuses.Cancelled
                          orderby s.CreatedAt descending
                          select new { S = s, e.EmployeeNo }).ToListAsync(ct).ConfigureAwait(false);
        var letterIds = rows.SelectMany(x => new[] { x.S.StatementLetterId, x.S.FinalLetterId }).OfType<Guid>().ToList();
        var issued = await db.Set<EmployeeLetter>().AsNoTracking().Where(l => letterIds.Contains(l.Id) && l.Status != LetterStatuses.Cancelled)
            .Select(l => new { l.Id, l.LetterNo, l.Status, l.LetterType, l.AcknowledgedAt }).ToDictionaryAsync(l => l.Id, ct).ConfigureAwait(false);
        var items = rows.Select(x =>
        {
            var final = x.S.Status is SettlementStatuses.Approved or SettlementStatuses.Paid;
            return new
            {
                id = x.S.Id, employmentId = x.S.EmploymentId, employeeNo = x.EmployeeNo, status = x.S.Status, lastWorkingDay = x.S.LastWorkingDay, currencyCode = x.S.CurrencyCode,
                netAmount = final ? x.S.NetAmount : null, approvedAt = x.S.ApprovedAt, paidAt = x.S.PaidAt, acknowledgedAt = x.S.AcknowledgedAt,
                documents = new[] { x.S.StatementLetterId, x.S.FinalLetterId }.OfType<Guid>().Where(issued.ContainsKey).Select(l => new
                {
                    letterId = l, letterNo = issued[l].LetterNo, letterType = issued[l].LetterType, status = issued[l].Status, acknowledgedAt = issued[l].AcknowledgedAt,
                }).ToList(),
                canAcknowledge = final && x.S.AcknowledgedAt is null && x.S is { StatementLetterId: { } statement, FinalLetterId: { } letter } && issued.ContainsKey(statement) && issued.ContainsKey(letter),
                rowVersion = x.S.RowVersion,
            };
        }).ToList();
        foreach (var shown in items.Where(i => i.netAmount is not null))
        {
            await accessLog.RecordAsync("hrm.final_settlements", shown.id, ["net_amount"], "view", 1, ct).ConfigureAwait(false); // review finding 19: one entry per settlement shown
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { items });
    }

    public async Task<PeopleResult> OwnDocumentAsync(Guid id, Guid letterId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(SettlementPermissions.Acknowledge, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var user = actor.UserId;
        var named = await (from s in db.Set<FinalSettlement>().AsNoTracking()
                           join e in db.Set<Employment>().AsNoTracking() on s.EmploymentId equals e.Id
                           join l in db.Set<EmployeeLetter>().AsNoTracking() on letterId equals l.Id
                           where s.Id == id && e.UserRef == user && s.Status != SettlementStatuses.Cancelled && (s.StatementLetterId == letterId || s.FinalLetterId == letterId)
                                 && (l.Status == LetterStatuses.Issued || l.Status == LetterStatuses.Acknowledged)
                           select l.LetterNo).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (named.Count == 0)
        {
            return PeopleResult.NotFound; // only the two letters of one's own settlement
        }

        var file = await letters.PreviewAsync(letterId, cancellationToken).ConfigureAwait(false); // an issued letter is the file that was issued, read under the letters' own rules and logged
        return file.Body is byte[] content ? new PeopleResult(PeopleOutcome.Done, Body: new PayslipFile($"{named[0]}.pdf", content, false)) : file;
    }

    /// <summary>The employee acknowledges their own statement and full-and-final letter (FR-HRM-PAY-27): both letters are acknowledged and the date is kept on the settlement.</summary>
    public async Task<PeopleResult> AcknowledgeAsync(Guid id, SettlementAction request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(SettlementPermissions.Acknowledge, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var user = actor.UserId;
        var row = await (from s in db.Set<FinalSettlement>().AsNoTracking()
                         join e in Access.OwnRows.OfPerson(db, user) on s.EmploymentId equals e.Id
                         where s.Id == id
                         select s).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (row is null)
        {
            return PeopleResult.NotFound; // only one's own settlement is acknowledged
        }

        if (row.Status is not (SettlementStatuses.Approved or SettlementStatuses.Paid) || row.FinalLetterId is null || row.StatementLetterId is null)
        {
            return PeopleResult.Conflict(DocumentsMissing);
        }

        if (row.AcknowledgedAt is not null)
        {
            return PeopleResult.Conflict(AlreadyAcknowledged);
        }

        foreach (var letterId in new[] { row.StatementLetterId.Value, row.FinalLetterId.Value })
        {
            var letter = await db.Set<EmployeeLetter>().AsNoTracking().FirstAsync(l => l.Id == letterId, ct).ConfigureAwait(false);
            if (letter.Status == LetterStatuses.Acknowledged)
            {
                continue;
            }

            var done = await letters.AcknowledgeAsync(letterId, letter.RowVersion, ct).ConfigureAwait(false);
            if (done.Outcome is not PeopleOutcome.Done)
            {
                return done;
            }
        }

        var now = clock.UtcNow;
        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var tracked = await HoldAsync(id, ct).ConfigureAwait(false);
        if (request.RowVersion is { } version && version != tracked.RowVersion)
        {
            return PeopleResult.Conflict(Stale);
        }

        if (tracked.StatementLetterId != row.StatementLetterId || tracked.FinalLetterId != row.FinalLetterId)
        {
            return PeopleResult.Conflict(DocumentsMissing); // one of them was cancelled in the meantime (R-3521)
        }

        if (tracked.AcknowledgedAt is null)
        {
            tracked.AcknowledgedAt = now;
            tracked.AcknowledgedBy = user;
            EmploymentApplier.Bump(tracked, now, user);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { id = tracked.Id, acknowledgedAt = tracked.AcknowledgedAt, rowVersion = tracked.RowVersion });
    }

    /// <summary>
    /// A write on one settlement in its own transaction: the permission, the data scope, never one's own, the row held for update and the version the caller read.
    /// </summary>
    private async Task<PeopleResult> WriteAsync(Guid id, long? rowVersion, string permission, Func<FinalSettlement, DateTimeOffset, Guid, CancellationToken, Task<PeopleResult>> work, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(permission, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var probe = await db.Set<FinalSettlement>().AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct).ConfigureAwait(false);
        if (probe is null || !await scope.AllowsActionAsync(probe, FinalSettlementAccess.Scope, permission, Source, ct).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (await OwnAsync(probe.EmploymentId, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(OwnSettlement);
        }

        PeopleResult? result = null;
        try
        {
            await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
                var row = await HoldAsync(id, ct).ConfigureAwait(false);
                if (rowVersion is { } version && version != row.RowVersion)
                {
                    result = PeopleResult.Conflict(Stale, new Dictionary<string, object?> { ["rowVersion"] = row.RowVersion });
                    return;
                }

                result = await work(row, clock.UtcNow, actor.UserId, ct).ConfigureAwait(false);
                if (result.Outcome is PeopleOutcome.Done or PeopleOutcome.Created or PeopleOutcome.Pending)
                {
                    await tx.CommitAsync(ct).ConfigureAwait(false);
                }
            }).ConfigureAwait(false);
        }
        catch (WorkflowException ex)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(ex.ErrorKey, ex.Details.Count == 0 ? null : new Dictionary<string, object?> { ["details"] = ex.Details });
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return PersonService.Refusal(pg);
        }

        return result!;
    }

    private async Task<FinalSettlement> HoldAsync(Guid id, CancellationToken ct)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.final_settlements where id = {id} for update", ct).ConfigureAwait(false);
        return await db.Set<FinalSettlement>().FirstAsync(s => s.Id == id, ct).ConfigureAwait(false);
    }

    /// <summary>FR-XM-32: whether the employment is the caller's own.</summary>
    private Task<bool> OwnAsync(Guid employmentId, CancellationToken ct) =>
        OwnEmployment.IsAsync(db, employmentId, actor.UserId, ct);

    /// <summary>The settlements whose amounts the caller may read (the salary class of <c>net_amount</c> under their data scope; GHR-06).</summary>
    private async Task<HashSet<Guid>> SalaryOfAsync(IReadOnlyList<FinalSettlement> rows, CancellationToken ct)
    {
        if (rows.Count == 0)
        {
            return [];
        }

        var plan = await fields.PlanAsync(FinalSettlementAccess.Fields, FinalSettlementAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        var access = await plan.ResolveAsync([.. rows], Source, ct).ConfigureAwait(false);
        return [.. rows.Where((r, i) => access[i].Of("net_amount") >= FieldAccessLevel.ReadOnly).Select(r => r.Id)];
    }

    private static JsonDocument OpenItemsJson(SeparationOpenItems open) => JsonSerializer.SerializeToDocument(new
    {
        separationId = open.SeparationId,
        lastWorkingDay = open.LastWorkingDay,
        complete = open.Complete,
        items = open.Items.Select(i => new { source = i.Source, key = i.Key, titleKey = i.TitleKey, title = i.Title, detail = i.Detail, link = i.Link, blocking = i.Blocking, dueDate = i.DueDate }),
    }, JsonSerializerOptions.Web);
}
