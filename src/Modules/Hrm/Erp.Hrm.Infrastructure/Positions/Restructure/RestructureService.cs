using System.Globalization;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Employments;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Positions;
using Erp.Hrm.Contracts.Positions;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Positions.Restructure;

/// <summary>
/// The restructure tool (slice S1.73a instalment 2; FR-HRM-POS-05, R-959, FR-XM-28, FR-XM-32): a draft of steps over positions and the people in them, its impact on the effective date
/// (strength before and after, reporting lines that would break, people whose position would end), approval by a second person under document type <c>hrm.restructure</c>, and one
/// atomic publish: every step runs through the position service and the employment service inside one transaction (each joins it as a savepoint), so a refused step leaves nothing
/// written. Kernel organization units are never written here (the organization contract is read only). A date in the past is refused, at the draft and at publication; the kind of
/// event the people are moved with must not need its own approval per person (FR-XM-32: a restructure never bypasses it).
/// </summary>
internal sealed class RestructureService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IWorkflowService workflow,
    IPositionService positions,
    IEmploymentService employments,
    EmploymentApplier applier,
    BatchApproval batchApproval,
    Erp.Kernel.Contracts.Metadata.IOwnFieldDemand ownFields,
    Erp.Kernel.Contracts.Metadata.IOptionListReader optionLists) : IRestructureService
{
    private const int NameLength = 200;
    private const int ReasonLength = 500;
    private static readonly string[] CurrentStatuses = ["pre_joining", "active", "on_notice"];

    private DbContextScopeSource Source => new(db);

    // ================================================================== draft

    public async Task<PeopleResult> CreateAsync(RestructureCreateRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(PositionPermissions.RestructuresCreate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (request.CompanyId is null)
        {
            errors["companyId"] = [PersonService.Required];
        }

        var name = request.Name?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            errors["name"] = [PersonService.Required];
        }
        else if (name.Length > NameLength)
        {
            errors["name"] = [PersonService.TooLong];
        }

        if (request.EffectiveDate is null)
        {
            errors["effectiveDate"] = [PersonService.Required];
        }

        if (!await EmploymentKinds.IsReasonAsync(optionLists, RestructureRules.PeopleEventKind, request.ReasonCode, cancellationToken).ConfigureAwait(false))
        {
            errors["reasonCode"] = [request.ReasonCode is null ? PersonService.Required : PersonService.UnknownCode];
        }

        var reason = request.Reason?.Trim();
        if (reason is { Length: > ReasonLength })
        {
            errors["reason"] = [PersonService.TooLong];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var now = clock.UtcNow;
        var company = request.CompanyId!.Value;
        var today = await applier.TodayAsync(company, now, cancellationToken).ConfigureAwait(false);
        if (request.EffectiveDate!.Value < today)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["effectiveDate"] = [RestructureRules.DateInPast] });
        }

        var row = new Domain.Generated.Restructure
        {
            Id = Guid.CreateVersion7(now),
            CompanyId = company,
            Name = name!,
            EffectiveDate = request.EffectiveDate.Value,
            ReasonCode = request.ReasonCode!,
            Reason = string.IsNullOrEmpty(reason) ? null : reason,
            Status = RestructureRules.StatusDraft,
            CreatedAt = now,
            CreatedBy = actor.UserId,
            UpdatedAt = now,
            UpdatedBy = actor.UserId,
            RowVersion = 1,
        };
        if (!await scope.AllowsAsync(row, RestructureAccess.Scope, "create", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(AccessDeniedException.OutOfScope);
        }

        try
        {
            db.Add(row);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return PersonService.Refusal(pg);
        }

        return new PeopleResult(PeopleOutcome.Created, Body: View(row, 0));
    }

    public async Task<PeopleResult> ReplaceStepsAsync(Guid id, RestructureStepsRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(PositionPermissions.RestructuresCreate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<Domain.Generated.Restructure>().FirstOrDefaultAsync(r => r.Id == id, cancellationToken).ConfigureAwait(false);
        if (row is null || !await scope.AllowsActionAsync(row, RestructureAccess.Scope, PositionPermissions.RestructuresCreate, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (!await scope.AllowsAsync(row, RestructureAccess.Scope, "create", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(AccessDeniedException.OutOfScope);
        }

        if (row.Status != RestructureRules.StatusDraft)
        {
            return PeopleResult.Conflict(RestructureRules.NotDraft);
        }

        var inputs = request.Steps ?? [];
        if (inputs.Count > RestructureRules.MaxSteps)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["steps"] = [RestructureRules.TooManySteps] });
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var now = clock.UtcNow;
        var rows = new List<RestructureStep>(inputs.Count);
        for (var i = 0; i < inputs.Count; i++)
        {
            var (step, error) = RestructureRules.Parse(inputs[i].Kind, inputs[i].Plan);
            if (step is null)
            {
                errors[$"steps[{i}]"] = [error ?? RestructureRules.BadPlan];
                continue;
            }

            rows.Add(new RestructureStep
            {
                Id = Guid.CreateVersion7(now),
                CompanyId = row.CompanyId,
                RestructureId = row.Id,
                StepNo = i + 1,
                Kind = inputs[i].Kind!,
                Plan = JsonSerializer.SerializeToDocument(inputs[i].Plan),
                CreatedAt = now,
                CreatedBy = actor.UserId,
                UpdatedAt = now,
                UpdatedBy = actor.UserId,
                RowVersion = 1,
            });
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var old = await db.Set<RestructureStep>().Where(s => s.RestructureId == id).ToListAsync(cancellationToken).ConfigureAwait(false);
            if (old.Count > 0 && (await db.UnseenAsync("hrm.restructure_steps", cancellationToken).ConfigureAwait(false)).Contains("plan")
                && !(old.Count == rows.Count && old.OrderBy(s => s.StepNo).Zip(rows).All(p => p.First.Kind == p.Second.Kind && JsonElement.DeepEquals(p.First.Plan.RootElement, p.Second.Plan.RootElement))))
            {
                return PeopleResult.Forbidden(FieldShaping.NotEditable); // the steps in place hold what the person was not shown (R-3198)
            }

            db.RemoveRange(old);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            db.AddRange(rows);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return PersonService.Refusal(pg);
        }

        var impact = await ComputeAsync(row.CompanyId, row.EffectiveDate, await ParsedAsync(id, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { id = row.Id, steps = rows.Count, impact = ImpactView(impact.Impact) });
    }

    // ================================================================== impact

    public async Task<PeopleResult> ImpactAsync(Guid id, CancellationToken cancellationToken)
    {
        // A draft's impact is the restructure's own data: it needs the restructure read permission as well as the positions one (review S1.73a L2).
        if (!await permissions.HasPermissionAsync(PositionPermissions.PositionsRead, cancellationToken).ConfigureAwait(false)
            || !await permissions.HasPermissionAsync(RestructuresRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<Domain.Generated.Restructure>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, cancellationToken).ConfigureAwait(false);
        if (row is null || !await scope.AllowsActionAsync(row, RestructureAccess.Scope, PositionPermissions.PositionsRead, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var computed = await ComputeAsync(row.CompanyId, row.EffectiveDate, await ParsedAsync(id, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { id = row.Id, effectiveDate = row.EffectiveDate, impact = ImpactView(computed.Impact), peopleMoved = computed.Affected.Count });
    }

    // ================================================================== submit, cancel

    public async Task<PeopleResult> SubmitAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(PositionPermissions.RestructuresCreate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<Domain.Generated.Restructure>().FirstOrDefaultAsync(r => r.Id == id, cancellationToken).ConfigureAwait(false);
        if (row is null || !await scope.AllowsActionAsync(row, RestructureAccess.Scope, PositionPermissions.RestructuresCreate, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (row.Status != RestructureRules.StatusDraft)
        {
            return PeopleResult.Conflict(RestructureRules.NotDraft);
        }

        var refusal = await ReadinessAsync(row, cancellationToken).ConfigureAwait(false);
        if (refusal.Refusal is not null)
        {
            return refusal.Refusal;
        }

        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            // The people moved and whoever drafted it are subjects: none of them approves it (FR-XM-32; review S1.73a L8).
            var subjects = await db.Set<Employment>().AsNoTracking().Where(e => refusal.Affected.Contains(e.Id) && e.UserRef != null).Select(e => e.UserRef!.Value).Distinct().ToListAsync(cancellationToken).ConfigureAwait(false);
            if (!subjects.Contains(row.CreatedBy))
            {
                subjects.Add(row.CreatedBy);
            }

            var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            {
                ["company"] = JsonSerializer.SerializeToElement(row.CompanyId.ToString()),
                ["effective_date"] = JsonSerializer.SerializeToElement(row.EffectiveDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                ["name"] = JsonSerializer.SerializeToElement(row.Name),
                ["steps"] = JsonSerializer.SerializeToElement(refusal.Steps.ToString(CultureInfo.InvariantCulture)),
            };
            var started = await workflow.StartAsync(new WorkflowStartRequest(RestructureRules.DocumentType, row.Id, row.CompanyId, subjects, values), db.Database.CurrentTransaction!.GetDbTransaction(), cancellationToken).ConfigureAwait(false);
            PersonMerger.Touch(db, row, row.RowVersion, clock.UtcNow, actor.UserId);
            row.Status = RestructureRules.StatusPending;
            row.WorkflowInstanceId = started.InstanceId;

            // The approval fixes who is moved (review S1.73a M4): publication moves exactly these people or refuses.
            row.ApprovedPeople = JsonSerializer.SerializeToDocument(refusal.Affected.Order().ToList());
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Pending, Body: new { id = row.Id, status = row.Status, instanceId = started.InstanceId, rowVersion = row.RowVersion });
        }
        catch (WorkflowException ex)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(ex.ErrorKey, ex.Details.Count == 0 ? null : new Dictionary<string, object?> { ["details"] = ex.Details });
        }
    }

    public async Task<PeopleResult> CancelAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(PositionPermissions.RestructuresCreate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<Domain.Generated.Restructure>().FirstOrDefaultAsync(r => r.Id == id, cancellationToken).ConfigureAwait(false);
        if (row is null || !await scope.AllowsActionAsync(row, RestructureAccess.Scope, PositionPermissions.RestructuresCreate, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (row.Status is not (RestructureRules.StatusDraft or RestructureRules.StatusApproved))
        {
            return PeopleResult.Conflict(RestructureRules.NotDraft);
        }

        PersonMerger.Touch(db, row, row.RowVersion, clock.UtcNow, actor.UserId);
        row.Status = RestructureRules.StatusCancelled;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: View(row, 0));
    }

    // ================================================================== publish

    public async Task<PeopleResult> PublishAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(PositionPermissions.RestructuresPublish, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<Domain.Generated.Restructure>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, cancellationToken).ConfigureAwait(false);
        if (row is null || !await scope.AllowsActionAsync(row, RestructureAccess.Scope, PositionPermissions.RestructuresPublish, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (row.Status != RestructureRules.StatusApproved || row.WorkflowInstanceId is not { } approval)
        {
            return PeopleResult.Conflict(RestructureRules.NotApproved);
        }

        // One publication at a time (review S1.73a L1): a second call answers 409 instead of failing half way.
        var held = await BatchLock.TakeAsync(db, RestructureRules.DocumentType, id, cancellationToken).ConfigureAwait(false);
        if (held is null)
        {
            return PeopleResult.Conflict(BatchLock.Busy);
        }

        await using (held)
        {
            try
            {
                return await PublishHeldAsync(id, approval, cancellationToken).ConfigureAwait(false);
            }
            catch (DbUpdateConcurrencyException)
            {
                db.ChangeTracker.Clear();
                return PeopleResult.Conflict(BatchLock.Busy);
            }
        }
    }

    private async Task<PeopleResult> PublishHeldAsync(Guid id, Guid approval, CancellationToken cancellationToken)
    {
        db.ChangeTracker.Clear();
        var row = await db.Set<Domain.Generated.Restructure>().AsNoTracking().FirstAsync(r => r.Id == id, cancellationToken).ConfigureAwait(false);
        if (row.Status != RestructureRules.StatusApproved)
        {
            return PeopleResult.Conflict(RestructureRules.NotApproved);
        }

        var ready = await ReadinessAsync(row, cancellationToken).ConfigureAwait(false);
        if (ready.Refusal is not null)
        {
            return ready.Refusal;
        }

        // The people moved now must be the people the approver saw (review S1.73a M4): anybody placed in or taken out of a position since is a reason to resubmit.
        var approvedPeople = ApprovedPeople(row);
        var (added, removed) = RestructureRules.Differences(approvedPeople, ready.Affected);
        if (added.Count > 0 || removed.Count > 0)
        {
            return PeopleResult.Conflict(RestructureRules.ChangedSinceApproval, new Dictionary<string, object?> { ["added"] = added, ["removed"] = removed });
        }

        var steps = await ParsedAsync(id, cancellationToken).ConfigureAwait(false);
        var fixedPeople = (approvedPeople ?? []).ToHashSet();
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        using var notTyped = ownFields.Suppress(); // the positions a step makes have nobody to type their own fields (R-3848, R-3851)
        try
        {
            for (var i = 0; i < steps.Count; i++)
            {
                var failure = await RunAsync(row, steps[i], fixedPeople, approval, cancellationToken).ConfigureAwait(false);
                if (failure is not null)
                {
                    await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                    db.ChangeTracker.Clear();
                    return PeopleResult.Conflict(RestructureRules.StepFailed, new Dictionary<string, object?> { ["step"] = i + 1, ["error"] = failure.Value.Error, ["subject"] = failure.Value.Subject });
                }
            }

            db.ChangeTracker.Clear();
            var fresh = await db.Set<Domain.Generated.Restructure>().FirstAsync(r => r.Id == id, cancellationToken).ConfigureAwait(false);
            var now = clock.UtcNow;
            PersonMerger.Touch(db, fresh, fresh.RowVersion, now, actor.UserId);
            fresh.Status = RestructureRules.StatusPublished;
            fresh.PublishedAt = now;
            applier.RaiseFor("hrm.restructure.published", "hrm.restructure", fresh.Id, now, actor.UserId, new { restructureId = fresh.Id, companyId = fresh.CompanyId, effectiveDate = fresh.EffectiveDate, steps = steps.Count });
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: View(fresh, steps.Count));
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            db.ChangeTracker.Clear();
            return PersonService.Refusal(pg);
        }
    }

    /// <summary>One step through the position and employment services; the key of the refusal and what it was about, or null when it ran.</summary>
    private async Task<(string Error, string? Subject)?> RunAsync(Domain.Generated.Restructure r, PlanStep step, HashSet<Guid> fixedPeople, Guid approval, CancellationToken ct)
    {
        var date = r.EffectiveDate;
        switch (step)
        {
            case MoveStep move:
            {
                db.ChangeTracker.Clear();
                var row = await LatestAsync(r.CompanyId, move.Position, ct).ConfigureAwait(false);
                if (row is null)
                {
                    return (RestructureRules.UnknownPosition, move.Position);
                }

                var reportsTo = move.ReportsTo is null ? null : await LatestAsync(r.CompanyId, move.ReportsTo, ct).ConfigureAwait(false);
                if (move.ReportsTo is not null && reportsTo is null)
                {
                    return (RestructureRules.UnknownPosition, move.ReportsTo);
                }

                var holders = move.MoveHolders && move.OrgUnitId is not null ? await HoldersAsync(r.CompanyId, move.Position, date, ct).ConfigureAwait(false) : [];
                if (Failed(await positions.ChangeAsync(row.Id, new PositionChangeRequest
                {
                    EffectiveDate = date,
                    OrgUnitId = move.OrgUnitId,
                    ReportsToPositionId = reportsTo?.Id,
                    Clear = move.ClearReportsTo ? ["reportsToPositionId"] : null,
                    RowVersion = row.RowVersion,
                }, ct).ConfigureAwait(false)) is { } error)
                {
                    return (error, move.Position);
                }

                foreach (var person in holders)
                {
                    if (await MovePersonAsync(r, fixedPeople, approval, person, new AssignmentInput { OrgUnitId = move.OrgUnitId }, ct).ConfigureAwait(false) is { } e)
                    {
                        return (e, person.ToString("D"));
                    }
                }

                return null;
            }

            case MergeStep merge:
            {
                db.ChangeTracker.Clear();
                var from = await LatestAsync(r.CompanyId, merge.From, ct).ConfigureAwait(false);
                var into = await LatestAsync(r.CompanyId, merge.Into, ct).ConfigureAwait(false);
                if (from is null || into is null)
                {
                    return (RestructureRules.UnknownPosition, from is null ? merge.From : merge.Into);
                }

                if (merge.AddBudget && Failed(await positions.ChangeAsync(into.Id, new PositionChangeRequest { EffectiveDate = date, BudgetedFte = into.BudgetedFte + from.BudgetedFte, RowVersion = into.RowVersion }, ct).ConfigureAwait(false)) is { } budget)
                {
                    return (budget, merge.Into);
                }

                foreach (var person in await HoldersAsync(r.CompanyId, merge.From, date, ct).ConfigureAwait(false))
                {
                    if (await MovePersonAsync(r, fixedPeople, approval, person, new AssignmentInput { PositionId = into.Id }, ct).ConfigureAwait(false) is { } e)
                    {
                        return (e, person.ToString("D"));
                    }
                }

                db.ChangeTracker.Clear();
                from = await LatestAsync(r.CompanyId, merge.From, ct).ConfigureAwait(false);
                return from is null ? (RestructureRules.UnknownPosition, merge.From)
                    : Failed(await positions.CloseAsync(from.Id, new PositionCloseRequest { EffectiveDate = date, RowVersion = from.RowVersion }, ct).ConfigureAwait(false)) is { } closed ? (closed, merge.From) : null;
            }

            case SplitStep split:
            {
                db.ChangeTracker.Clear();
                var from = await LatestAsync(r.CompanyId, split.From, ct).ConfigureAwait(false);
                if (from is null)
                {
                    return (RestructureRules.UnknownPosition, split.From);
                }

                foreach (var part in split.Parts)
                {
                    var made = await positions.CreateAsync(new PositionCreateRequest
                    {
                        CompanyId = r.CompanyId,
                        PositionCode = part.Code,
                        Title = part.Title ?? from.Title,
                        OrgUnitId = part.OrgUnitId ?? from.OrgUnitId,
                        GradeId = from.GradeId,
                        ReportsToPositionId = from.ReportsToPositionId,
                        LocationId = from.LocationId,
                        BudgetedFte = part.BudgetedFte,
                        JobId = from.JobId,
                        ValidFrom = date,
                    }, ct).ConfigureAwait(false);
                    if (Failed(made) is { } createError)
                    {
                        return (createError, part.Code);
                    }

                    var newId = IdOf(made);
                    foreach (var person in part.Holders)
                    {
                        if (await MovePersonAsync(r, fixedPeople, approval, person, new AssignmentInput { PositionId = newId, OrgUnitId = part.OrgUnitId }, ct).ConfigureAwait(false) is { } e)
                        {
                            return (e, person.ToString("D"));
                        }
                    }
                }

                db.ChangeTracker.Clear();
                from = await LatestAsync(r.CompanyId, split.From, ct).ConfigureAwait(false);
                if (from is null)
                {
                    return (RestructureRules.UnknownPosition, split.From);
                }

                var rest = split.RemainingFte == 0m
                    ? await positions.CloseAsync(from.Id, new PositionCloseRequest { EffectiveDate = date, RowVersion = from.RowVersion }, ct).ConfigureAwait(false)
                    : split.RemainingFte == from.BudgetedFte ? null
                    : await positions.ChangeAsync(from.Id, new PositionChangeRequest { EffectiveDate = date, BudgetedFte = split.RemainingFte, RowVersion = from.RowVersion }, ct).ConfigureAwait(false);
                return rest is not null && Failed(rest) is { } restError ? (restError, split.From) : null;
            }

            case ReassignStep reassign:
            {
                db.ChangeTracker.Clear();
                var to = await LatestAsync(r.CompanyId, reassign.To, ct).ConfigureAwait(false);
                if (to is null)
                {
                    return (RestructureRules.UnknownPosition, reassign.To);
                }

                foreach (var person in reassign.EmploymentIds.Distinct())
                {
                    if (await MovePersonAsync(r, fixedPeople, approval, person, new AssignmentInput { PositionId = to.Id, OrgUnitId = reassign.OrgUnitId }, ct).ConfigureAwait(false) is { } e)
                    {
                        return (e, person.ToString("D"));
                    }
                }

                return null;
            }

            default:
                return (RestructureRules.BadKind, null);
        }
    }

    /// <summary>A transfer event of one person on the effective date, with the restructure's reason and a note naming it; the key of the refusal or null.</summary>
    private async Task<string?> MovePersonAsync(Domain.Generated.Restructure r, HashSet<Guid> fixedPeople, Guid approval, Guid employmentId, AssignmentInput assignment, CancellationToken ct)
    {
        // Only a person the approval fixed is moved (review S1.73a M4): one found in a position on publication but not fixed refuses the whole publication.
        if (!fixedPeople.Contains(employmentId))
        {
            return RestructureRules.ChangedSinceApproval;
        }

        db.ChangeTracker.Clear();
        var employment = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == employmentId && e.CompanyId == r.CompanyId, ct).ConfigureAwait(false);
        if (employment is null)
        {
            return "errors.data.not_found";
        }

        PeopleResult result;
        using (batchApproval.Begin(RestructureRules.PeopleEventKind, employmentId, approval))
        {
            result = await employments.RecordChangeAsync(employmentId, new EmploymentChangeRequest
            {
                Kind = RestructureRules.PeopleEventKind,
                ReasonCode = r.ReasonCode,
                EffectiveDate = r.EffectiveDate,
                Notes = "restructure:" + r.Id.ToString("N"),
                Assignment = assignment,
                RowVersion = employment.RowVersion,
            }, ct).ConfigureAwait(false);
        }

        db.ChangeTracker.Clear();
        return result.Outcome is PeopleOutcome.Created or PeopleOutcome.Done ? null : result.Outcome == PeopleOutcome.Pending ? "errors.hrm.restructure.event_waiting_approval" : MessageOf(result);
    }

    // ================================================================== readiness and impact data

    private sealed record Ready(PeopleResult? Refusal, int Steps, HashSet<Guid> Affected);

    /// <summary>The checks before submitting and before publishing: steps exist, the date is not past and the impact allows it.</summary>
    private async Task<Ready> ReadinessAsync(Domain.Generated.Restructure row, CancellationToken ct)
    {
        var none = new HashSet<Guid>();
        var steps = await ParsedAsync(row.Id, ct).ConfigureAwait(false);
        if (steps.Count == 0)
        {
            return new Ready(PeopleResult.Conflict(RestructureRules.NoSteps), 0, none);
        }

        var today = await applier.TodayAsync(row.CompanyId, clock.UtcNow, ct).ConfigureAwait(false);
        if (row.EffectiveDate < today)
        {
            return new Ready(PeopleResult.Fields(new Dictionary<string, string[]> { ["effectiveDate"] = [RestructureRules.DateInPast] }), steps.Count, none);
        }

        var computed = await ComputeAsync(row.CompanyId, row.EffectiveDate, steps, ct).ConfigureAwait(false);
        if (!computed.Impact.CanPublish)
        {
            return new Ready(PeopleResult.Conflict(RestructureRules.Blocked, new Dictionary<string, object?> { ["impact"] = ImpactView(computed.Impact) }), steps.Count, none);
        }

        return new Ready(null, steps.Count, computed.Affected);
    }

    /// <summary>The generated read permission of restructures (review S1.73a L2).</summary>
    private const string RestructuresRead = "hrm.restructures.read";

    /// <summary>The people the approval fixed (null for an approval made before review S1.73a M4).</summary>
    private static List<Guid>? ApprovedPeople(Domain.Generated.Restructure r) =>
        r.ApprovedPeople is { RootElement.ValueKind: JsonValueKind.Array } doc ? [.. doc.RootElement.EnumerateArray().Select(e => e.GetGuid())] : null;

    private async Task<List<PlanStep>> ParsedAsync(Guid id, CancellationToken ct)
    {
        var rows = await db.Set<RestructureStep>().AsNoTracking().Where(s => s.RestructureId == id).OrderBy(s => s.StepNo).ToListAsync(ct).ConfigureAwait(false);
        var steps = new List<PlanStep>(rows.Count);
        foreach (var r in rows)
        {
            var (step, _) = RestructureRules.Parse(r.Kind, r.Plan.RootElement);
            if (step is not null)
            {
                steps.Add(step);
            }
        }

        return steps;
    }

    private sealed record Computed(RestructureImpact Impact, HashSet<Guid> Affected);

    /// <summary>The impact on the date, from the positions in force then and the people in them; also the people the steps move.</summary>
    private async Task<Computed> ComputeAsync(Guid company, DateOnly date, List<PlanStep> steps, CancellationToken ct)
    {
        var named = new HashSet<string>(StringComparer.Ordinal);
        var newCodes = new HashSet<string>(StringComparer.Ordinal);
        var people = new HashSet<Guid>();
        foreach (var step in steps)
        {
            switch (step)
            {
                case MoveStep m:
                    named.Add(Lower(m.Position));
                    if (m.ReportsTo is not null)
                    {
                        named.Add(Lower(m.ReportsTo));
                    }

                    break;
                case MergeStep m:
                    named.Add(Lower(m.From));
                    named.Add(Lower(m.Into));
                    break;
                case SplitStep s:
                    named.Add(Lower(s.From));
                    foreach (var p in s.Parts)
                    {
                        newCodes.Add(Lower(p.Code));
                        foreach (var h in p.Holders)
                        {
                            people.Add(h);
                        }
                    }

                    break;
                case ReassignStep a:
                    named.Add(Lower(a.To));
                    foreach (var h in a.EmploymentIds)
                    {
                        people.Add(h);
                    }

                    break;
            }
        }

        var inForce = await db.Set<Position>().AsNoTracking().Where(p => p.CompanyId == company && p.ValidFrom <= date && (p.ValidTo == null || p.ValidTo > date) && p.Status != PositionRules.Closed).ToListAsync(ct).ConfigureAwait(false);
        var byCode = inForce.ToDictionary(p => p.PositionCodeLower, p => p, StringComparer.Ordinal);
        var allRows = await db.Set<Position>().AsNoTracking().Where(p => p.CompanyId == company && (named.Contains(p.PositionCodeLower) || inForce.Select(i => i.ReportsToPositionId).Contains(p.Id))).Select(p => new { p.Id, p.PositionCodeLower }).ToListAsync(ct).ConfigureAwait(false);
        var codeOfRow = allRows.ToDictionary(r => r.Id, r => r.PositionCodeLower);
        var rowsOfNamed = allRows.Where(r => named.Contains(r.PositionCodeLower)).GroupBy(r => r.PositionCodeLower).ToDictionary(g => g.Key, g => g.Select(r => r.Id).ToList(), StringComparer.Ordinal);
        var allIds = rowsOfNamed.Values.SelectMany(v => v).ToList();
        var assignments = await (from a in db.Set<EmploymentAssignment>().AsNoTracking()
                                 join e in db.Set<Employment>().AsNoTracking() on a.EmploymentId equals e.Id
                                 where a.CompanyId == company && a.PositionId != null && allIds.Contains(a.PositionId.Value) && a.ValidFrom <= date && (a.ValidTo == null || a.ValidTo > date) && CurrentStatuses.Contains(e.Status)
                                 select new { a.EmploymentId, a.PositionId, a.Fte }).ToListAsync(ct).ConfigureAwait(false);
        var facts = new List<PositionFact>();
        foreach (var (code, p) in byCode)
        {
            var isNamed = named.Contains(code);
            var reports = p.ReportsToPositionId is { } rid && codeOfRow.TryGetValue(rid, out var rc) ? rc : null;
            if (!isNamed && (reports is null || !named.Contains(reports)))
            {
                continue;
            }

            var holders = isNamed && rowsOfNamed.TryGetValue(code, out var ids)
                ? assignments.Where(a => ids.Contains(a.PositionId!.Value)).Select(a => new HolderFact(a.EmploymentId, a.Fte)).DistinctBy(h => h.EmploymentId).ToList()
                : [];
            facts.Add(new PositionFact(p.PositionCode, p.Title, p.OrgUnitId, reports, p.BudgetedFte, holders));
        }

        // New codes that exist already (any version, closed ones too) are taken.
        var used = (await db.Set<Position>().AsNoTracking().Where(p => p.CompanyId == company && newCodes.Contains(p.PositionCodeLower)).Select(p => p.PositionCodeLower).Distinct().ToListAsync(ct).ConfigureAwait(false)).ToHashSet(StringComparer.Ordinal);
        var impact = RestructureRules.Impact(steps, facts, used);

        // People named by a step must be current employees of the company.
        var problems = impact.Problems.ToList();
        if (people.Count > 0)
        {
            var current = (await db.Set<Employment>().AsNoTracking().Where(e => e.CompanyId == company && people.Contains(e.Id) && CurrentStatuses.Contains(e.Status)).Select(e => e.Id).ToListAsync(ct).ConfigureAwait(false)).ToHashSet();
            for (var i = 0; i < steps.Count; i++)
            {
                IEnumerable<Guid> named2 = steps[i] switch { ReassignStep a => a.EmploymentIds, SplitStep s => s.Parts.SelectMany(p => p.Holders), _ => [] };
                foreach (var person in named2.Where(p => !current.Contains(p)))
                {
                    problems.Add((i + 1, "errors.hrm.restructure.person_not_current", person.ToString("D")));
                }
            }
        }

        var affected = new HashSet<Guid>(people);
        foreach (var step in steps)
        {
            switch (step)
            {
                case MergeStep m when facts.FirstOrDefault(f => Lower(f.Code) == Lower(m.From)) is { } f:
                    foreach (var h in f.Holders)
                    {
                        affected.Add(h.EmploymentId);
                    }

                    break;
                case MoveStep { MoveHolders: true, OrgUnitId: not null } m when facts.FirstOrDefault(f => Lower(f.Code) == Lower(m.Position)) is { } f:
                    foreach (var h in f.Holders)
                    {
                        affected.Add(h.EmploymentId);
                    }

                    break;
            }
        }

        return new Computed(problems.Count == impact.Problems.Count ? impact : impact with { Problems = problems }, affected);
    }

    private static string Lower(string code) => code.Trim().ToLowerInvariant();

    private Task<Position?> LatestAsync(Guid company, string code, CancellationToken ct)
    {
        var lower = Lower(code);
        return db.Set<Position>().AsNoTracking().Where(p => p.CompanyId == company && p.PositionCodeLower == lower && p.ValidTo == null).OrderByDescending(p => p.ValidFrom).FirstOrDefaultAsync(ct);
    }

    /// <summary>The people holding the position (any of its rows) on the date, current employments only.</summary>
    private async Task<List<Guid>> HoldersAsync(Guid company, string code, DateOnly date, CancellationToken ct)
    {
        var lower = Lower(code);
        var ids = await db.Set<Position>().AsNoTracking().Where(p => p.CompanyId == company && p.PositionCodeLower == lower).Select(p => p.Id).ToListAsync(ct).ConfigureAwait(false);
        return await (from a in db.Set<EmploymentAssignment>().AsNoTracking()
                      join e in db.Set<Employment>().AsNoTracking() on a.EmploymentId equals e.Id
                      where a.CompanyId == company && a.PositionId != null && ids.Contains(a.PositionId.Value) && a.ValidFrom <= date && (a.ValidTo == null || a.ValidTo > date) && CurrentStatuses.Contains(e.Status)
                      select a.EmploymentId).Distinct().ToListAsync(ct).ConfigureAwait(false);
    }

    // ================================================================== helpers

    private static string? Failed(PeopleResult result) =>
        result.Outcome is PeopleOutcome.Created or PeopleOutcome.Done ? null : MessageOf(result);

    private static string MessageOf(PeopleResult result) => result.FieldErrors is { Count: > 0 } fields ? fields.Values.First()[0] : result.Error ?? "errors.data.rejected";

    private static Guid IdOf(PeopleResult result) => JsonSerializer.SerializeToElement(result.Body, JsonSerializerOptions.Web).GetProperty("id").GetGuid();

    private static object View(Domain.Generated.Restructure r, int steps) => new
    {
        id = r.Id,
        companyId = r.CompanyId,
        name = r.Name,
        effectiveDate = r.EffectiveDate,
        reasonCode = r.ReasonCode,
        status = r.Status,
        steps,
        publishedAt = r.PublishedAt,
        rowVersion = r.RowVersion,
    };

    private static object ImpactView(RestructureImpact i) => new
    {
        positions = i.Positions.Select(p => new { code = p.Code, title = p.Title, budgetBefore = p.BudgetBefore, filledBefore = p.FilledBefore, budgetAfter = p.BudgetAfter, filledAfter = p.FilledAfter, closed = p.Closed, isNew = p.IsNew }).ToList(),
        brokenLines = i.BrokenLines.Select(b => new { position = b.Position, reportsTo = b.ReportsTo }).ToList(),
        endedWithPeople = i.EndedWithPeople.Select(e => new { position = e.Position, people = e.People }).ToList(),
        overBudget = i.OverBudget,
        problems = i.Problems.Select(p => new { step = p.Step, error = p.Error, subject = p.Subject }).ToList(),
        canPublish = i.CanPublish,
    };
}

/// <summary>The end of an approval of a restructure (document type <c>hrm.restructure</c>), on the deciding transaction: approved lets it be published; rejected, returned or cancelled ends it.</summary>
internal sealed class RestructureHandler(IServiceProvider services, IClock clock, ICurrentActor actor) : IWorkflowOutcomeHandler
{
    public string DocumentType => RestructureRules.DocumentType;

    public async Task OnOutcomeAsync(WorkflowOutcome outcome, System.Data.Common.DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(transaction);
        await using var db = new HrmDbContext(Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<DbContextOptions<HrmDbContext>>(services));
        db.Database.SetDbConnection(transaction.Connection, contextOwnsConnection: false);
        await db.Database.UseTransactionAsync(transaction, cancellationToken).ConfigureAwait(false);
        var row = await db.Set<Domain.Generated.Restructure>().FirstOrDefaultAsync(x => x.Id == outcome.DocumentId && x.CompanyId == outcome.CompanyId, cancellationToken).ConfigureAwait(false)
            ?? throw new WorkflowException("errors.hrm.restructure.not_found");
        if (!ReturnedRequests.GoesOn(outcome, row.Status == RestructureRules.StatusPending, false, "errors.hrm.restructure.not_pending"))
        {
            return;
        }

        PersonMerger.Touch(db, row, row.RowVersion, clock.UtcNow, actor.UserId);
        row.Status = outcome.Outcome switch
        {
            WorkflowOutcomes.Approved => RestructureRules.StatusApproved,
            WorkflowOutcomes.Rejected => RestructureRules.StatusRejected,
            _ => RestructureRules.StatusCancelled,
        };
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}
